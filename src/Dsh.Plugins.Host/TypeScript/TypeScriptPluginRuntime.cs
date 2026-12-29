#pragma warning disable SHARPTS_HOSTING001

using System.Collections.Concurrent;
using System.Collections;
using System.Linq.Expressions;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using Dsh.Plugins.TypeScript.Contracts;
using Dsh.Runtime;
using Dsh.Runtime.Events;
using SharpTS.Hosting;

namespace Dsh.Plugins;

/** Owns one hosted SharpTS runtime, its owner thread, and the JSON bridge for a single plugin activation. */
internal sealed class TypeScriptPluginRuntime : ITypeScriptPluginSession, IAsyncDisposable
{
    private const string ToolsRegisterOperation = "tools.register";
    private const string ToolsUnregisterOperation = "tools.unregister";
    private const string ToolsGetOperation = "tools.get";
    private const string ToolsListOperation = "tools.list";
    private const string ToolExecuteOperation = "tool.execute";
    private const string ToolRenderOperation = "tool.render";
    private const string SystemPromptSectionOperation = "systemPrompt.section";
    private const string CommandsRegisterOperation = "commands.register";
    private const string CommandExecuteOperation = "command.execute";
    private const string EventsSubscribeOperation = "events.on";
    private const string ServicesReleaseOperation = "services.release";
    /** System.Text.Json 的默认最大序列化深度为 64; 超过时停止投影, 避免事件载荷里的深链拖垮桥。 */
    private const int MaximumEventProjectionDepth = 64;
    private static readonly ConcurrentDictionary<string, Type?> EventTypes = new(StringComparer.Ordinal);
    private static readonly HashSet<string> ProjectedObjectProperties = new(StringComparer.OrdinalIgnoreCase)
    {
        "CallId", "RootCallId", "Agent", "Session", "Run", "Result", "Event", "Payload", "Error", "Content",
        "Value", "Arguments", "Message", "Messages", "Source", "Header", "Data", "Parent", "Options", "Status",
        "Reason", "Origin", "Request", "Response", "Failure", "RetryPolicy", "Usage", "Selection", "ModelSelection",
        "Tool", "Tools", "Entries", "Items", "Files", "Attachments", "Text", "Decision",
    };

    private readonly string _package;
    private readonly Context _context;
    private readonly Assembly _assembly;
    private readonly IPluginHost _host;
    private readonly TypeScriptOwnerThread _dispatcher;
    private readonly TypeScriptHostLifetime _lifetime;
    private readonly TypeScriptErrorSink _errorSink;
    private readonly ConcurrentDictionary<string, TaskCompletionSource<string>> _pending = new(StringComparer.Ordinal);
    private readonly Lock _sync = new();
    private readonly Dictionary<int, IDisposable> _tools = [];
    private readonly Dictionary<int, IDisposable> _services = [];
    private readonly List<SharpTSHostedError> _errors = [];
    private IDisposable? _settingsSchema;
    private ISharpTSHostedRuntime? _runtime;
    private Func<string, string>? _dispatch;
    private int _nextCall;
    private int _nextTool;
    private int _nextService;
    private int _started;
    private int _stopped;

    public TypeScriptPluginRuntime(string package, Context context, Assembly assembly, IPluginHost host)
    {
        _package = package;
        _context = context;
        _assembly = assembly;
        _host = host;
        _dispatcher = new TypeScriptOwnerThread($"dsh-ts:{package}", error =>
            context.LoggerFor("plugin-ts").Error("%s",
                $"TypeScript plugin {package} owner thread failed: {error.Message}"));
        _errorSink = new TypeScriptErrorSink(ReportError);
        _lifetime = new TypeScriptHostLifetime(exitCode =>
            context.LoggerFor("plugin-ts").Warn("%s",
                $"TypeScript plugin {package} requested host exit with code {exitCode}"));
    }

    public async Task StartAsync(object? config, CancellationToken cancellationToken)
    {
        if (Interlocked.Exchange(ref _started, 1) != 0)
            throw new InvalidOperationException("The TypeScript plugin runtime has already been started.");
        _dispatcher.Start();
        try
        {
            ResetGeneratedModuleInitialization(_assembly);
            await _dispatcher.InvokeAsync(() =>
            {
                HostBridge.Bind(this);
                return true;
            }, cancellationToken).ConfigureAwait(false);
            _runtime = SharpTSHostedAssembly.CreateRuntime(_assembly, _dispatcher, _lifetime, _errorSink);
            await _runtime.InitializeAsync(cancellationToken).ConfigureAwait(false);
            if (_runtime.State != SharpTSHostedRuntimeState.Running)
                throw new RuntimeException("PLUGIN_TS_START_FAILED",
                    $"TypeScript plugin {_package} stopped during initialization: {_runtime.State}");
            if (Volatile.Read(ref _dispatch) is null)
                throw new RuntimeException("PLUGIN_TS_BRIDGE_MISSING",
                    $"TypeScript plugin {_package} did not call HostBridge.initialize; the bundle is not a DSH TypeScript plugin.");
            ThrowIfErrors("initialize");
            var configJson = SerializeConfig(config);
            var response = await SendRequestAsync("start", configJson, cancellationToken).ConfigureAwait(false);
            ThrowIfFailedResponse(response, "activation");
            RegisterSettingsSchema(response);
        }
        catch
        {
            await StopAsync().ConfigureAwait(false);
            throw;
        }
    }

    private static string SerializeConfig(object? config)
        => ToNode(config)?.ToJsonString() ?? "{}";

    private void RegisterSettingsSchema(string startResponse)
    {
        try
        {
            using var document = JsonDocument.Parse(startResponse);
            if (!document.RootElement.TryGetProperty("result", out var result)
                || result.ValueKind != JsonValueKind.Object
                || !result.TryGetProperty("schema", out var schema)
                || schema.ValueKind != JsonValueKind.Object)
                return;
            if (!schema.TryGetProperty("kind", out var kind)
                || !string.Equals(kind.GetString(), "object", StringComparison.Ordinal))
                return;
            var specs = new List<PluginSettingSpec>();
            if (schema.TryGetProperty("fields", out var fields) && fields.ValueKind == JsonValueKind.Object)
            {
                foreach (var field in fields.EnumerateObject())
                {
                    if (SettingSpec(field.Name, field.Value) is { } spec)
                        specs.Add(spec);
                }
            }
            if (specs.Count > 0)
                _settingsSchema = DshPluginSettingsRegistry.RegisterScoped(_package, specs);
        }
        catch (Exception error)
        {
            _context.LoggerFor("plugin-ts").Warn("%s",
                $"TypeScript plugin {_package} settings schema could not be registered: {error.Message}");
        }
    }

    private static PluginSettingSpec? SettingSpec(string key, JsonElement schema)
    {
        if (schema.ValueKind != JsonValueKind.Object)
            return null;
        var kindText = schema.TryGetProperty("kind", out var kindProperty) ? kindProperty.GetString() : null;
        var kind = kindText switch
        {
            "string" or "const" or "literal" => PluginSettingKind.Text,
            "boolean" => PluginSettingKind.Boolean,
            "number" or "natural" => PluginSettingKind.Number,
            "array" or "tuple" => PluginSettingKind.List,
            "object" or "dict" => PluginSettingKind.Mapping,
            _ => PluginSettingKind.Unknown,
        };
        string? description = schema.TryGetProperty("description", out var descriptionProperty)
            && descriptionProperty.ValueKind == JsonValueKind.String
                ? descriptionProperty.GetString()
                : null;
        string? defaultLiteral = null;
        if (schema.TryGetProperty("hasDefault", out var hasDefault)
            && hasDefault.ValueKind == JsonValueKind.True
            && schema.TryGetProperty("defaultValue", out var defaultValue))
            defaultLiteral = defaultValue.GetRawText();
        List<PluginSettingSpec>? children = null;
        if (schema.TryGetProperty("fields", out var fields) && fields.ValueKind == JsonValueKind.Object)
        {
            children = [];
            foreach (var field in fields.EnumerateObject())
            {
                if (SettingSpec(field.Name, field.Value) is { } child)
                    children.Add(child);
            }
            if (children.Count == 0)
                children = null;
        }
        return new PluginSettingSpec(key, kind, defaultLiteral, description, children,
            DynamicKeys: kindText == "dict");
    }

    /**
     * Compiled hosted modules guard their top-level initialization with a static bool.
     * A second hosted runtime over the same assembly must rerun module initialization so the new
     * runtime receives its dispatch callback and fresh module state.
     */
    private static void ResetGeneratedModuleInitialization(Assembly assembly)
    {
        foreach (var type in assembly.GetTypes())
        {
            if (!type.Name.StartsWith("$Module_", StringComparison.Ordinal))
                continue;
            var field = type.GetField("_initialized",
                BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
            if (field is { FieldType: var fieldType } && fieldType == typeof(bool))
                field.SetValue(null, false);
        }
    }

    private static JsonNode? ToNode(object? value) => value switch
    {
        null => null,
        JsonNode node => node.DeepClone(),
        JsonElement element => JsonNode.Parse(element.GetRawText()),
        IDictionary<string, object?> map => new JsonObject(map.Select(entry =>
            KeyValuePair.Create(entry.Key, ToNode(entry.Value)))),
        IEnumerable<object?> sequence => new JsonArray(sequence.Select(ToNode).ToArray()),
        _ => JsonSerializer.SerializeToNode(value),
    };

    private async Task<string> SendRequestAsync(string operation, string payloadJson, CancellationToken cancellationToken)
    {
        var id = NextId("req");
        var pending = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pending[id] = pending;
        var message = new JsonObject
        {
            ["id"] = id,
            ["op"] = operation,
            ["payload"] = payloadJson,
        }.ToJsonString();
        await DispatchToGuestAsync(message, id, pending, cancellationToken).ConfigureAwait(false);
        return await AwaitResponseAsync(pending, id, cancellationToken).ConfigureAwait(false);
    }

    private async Task<string> AwaitResponseAsync(TaskCompletionSource<string> pending, string id,
        CancellationToken cancellationToken)
    {
        try
        {
            return await pending.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            _pending.TryRemove(id, out _);
            throw;
        }
    }

    private async Task DispatchToGuestAsync(string message, string id, TaskCompletionSource<string> pending,
        CancellationToken cancellationToken)
    {
        try
        {
            await _dispatcher.InvokeAsync(() =>
            {
                if (_runtime is not { State: SharpTSHostedRuntimeState.Running } runtime
                    || Volatile.Read(ref _dispatch) is not { } dispatch)
                    throw new InvalidOperationException("The TypeScript plugin runtime is not running.");
                runtime.Invoke(() => dispatch(message));
                return true;
            }, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception error)
        {
            if (_pending.TryRemove(id, out var removed))
                removed.TrySetException(error);
        }
    }

    public void AttachDispatch(Func<string, string> dispatch) => Volatile.Write(ref _dispatch, dispatch);

    public void Send(string messageJson)
    {
        try
        {
            using var document = JsonDocument.Parse(messageJson);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object
                || !root.TryGetProperty("id", out var idProperty)
                || idProperty.GetString() is not { } id
                || !_pending.TryRemove(id, out var pending))
            {
                _context.LoggerFor("plugin-ts").Warn("%s",
                    $"TypeScript plugin {_package} sent an unsolicited bridge message");
                return;
            }
            pending.TrySetResult(messageJson);
        }
        catch (JsonException error)
        {
            _context.LoggerFor("plugin-ts").Warn("%s",
                $"TypeScript plugin {_package} sent malformed bridge message: {error.Message}");
        }
    }

    public string Call(string operation, string payloadJson)
    {
        try
        {
            return operation switch
            {
                ToolsRegisterOperation => RegisterTool(payloadJson),
                ToolsUnregisterOperation => UnregisterTool(payloadJson),
                ToolsGetOperation => GetTool(payloadJson),
                ToolsListOperation => ListTools(),
                SystemPromptSectionOperation => RegisterSystemPromptSection(payloadJson),
                CommandsRegisterOperation => RegisterCommand(payloadJson),
                EventsSubscribeOperation => RegisterEventSubscription(payloadJson),
                ServicesReleaseOperation => ReleaseService(payloadJson),
                _ => ErrorJson($"unsupported bridge operation: {operation}"),
            };
        }
        catch (Exception error)
        {
            return ErrorJson(error.Message);
        }
    }

    public void Log(int level, string message) => _host.Log(level, message);

    private string RegisterTool(string definitionJson)
    {
        using var document = JsonDocument.Parse(definitionJson);
        var root = document.RootElement;
        var name = root.GetProperty("name").GetString() ?? throw new ArgumentException("tool name is required");
        var description = root.GetProperty("description").GetString() ?? "";
        var parameters = root.TryGetProperty("parameters", out var schema)
            ? schema.Clone()
            : JsonSerializer.SerializeToElement(new Dictionary<string, object?> { ["type"] = "object" });
        if (parameters.ValueKind != JsonValueKind.Object)
            throw new ArgumentException("tool parameters must be a JSON object");
        JsonElement? outputSchema = null;
        if (root.TryGetProperty("outputSchema", out var output) && output.ValueKind == JsonValueKind.Object)
            outputSchema = output.Clone();
        long? timeoutMs = null;
        if (root.TryGetProperty("timeoutMs", out var timeout) && timeout.ValueKind == JsonValueKind.Number
            && timeout.TryGetInt64(out var milliseconds))
            timeoutMs = milliseconds;
        var hasRender = root.TryGetProperty("hasRender", out var renderProperty)
            && renderProperty.ValueKind == JsonValueKind.True;
        var handle = Interlocked.Increment(ref _nextTool);
        var lease = _host.RegisterTool(new PluginToolDefinition(
            name,
            description,
            parameters,
            (arguments, cancellationToken) => ExecuteToolAsync(name, arguments, cancellationToken))
        {
            OutputSchema = outputSchema,
            TimeoutMs = timeoutMs,
            Render = hasRender ? (arguments, value) => RenderTool(name, arguments, value) : null,
        });
        lock (_sync)
            _tools[handle] = lease;
        return new JsonObject { ["ok"] = true, ["handle"] = handle }.ToJsonString();
    }

    private string UnregisterTool(string payloadJson)
    {
        if (!int.TryParse(payloadJson, System.Globalization.NumberStyles.Integer,
                System.Globalization.CultureInfo.InvariantCulture, out var handle))
            return ErrorJson("tool handle must be an integer");
        IDisposable? lease;
        lock (_sync)
            lease = _tools.Remove(handle, out var removed) ? removed : null;
        lease?.Dispose();
        return new JsonObject { ["ok"] = true }.ToJsonString();
    }

    private string GetTool(string payloadJson)
    {
        using var document = JsonDocument.Parse(payloadJson);
        var name = document.RootElement.TryGetProperty("name", out var nameProperty)
            ? nameProperty.GetString()
            : null;
        if (string.IsNullOrWhiteSpace(name))
            return ErrorJson("tools.get requires a tool name");
        var service = _context.Get("tools", strict: false)
            ?? throw new RuntimeException("PLUGIN_TS_SERVICE_MISSING",
                $"TypeScript plugin {_package} requires the tools service.");
        var get = service.GetType().GetMethods(BindingFlags.Public | BindingFlags.Instance)
            .SingleOrDefault(method => method.Name == "Get"
                && method.GetParameters().Length == 2
                && method.GetParameters()[0].ParameterType == typeof(string));
        if (get is null)
            return ErrorJson("the tools service does not expose Get(string, ScopeKey?)");
        var tool = get.Invoke(service, [name, null]);
        return new JsonObject { ["ok"] = true, ["tool"] = ToolJson(tool) }.ToJsonString();
    }

    private string ListTools()
    {
        var service = _context.Get("tools", strict: false)
            ?? throw new RuntimeException("PLUGIN_TS_SERVICE_MISSING",
                $"TypeScript plugin {_package} requires the tools service.");
        var all = service.GetType().GetMethods(BindingFlags.Public | BindingFlags.Instance)
            .SingleOrDefault(method => method.Name == "All"
                && method.GetParameters().Length == 1);
        if (all is null)
            return ErrorJson("the tools service does not expose All(ScopeKey?)");
        var tools = new JsonArray();
        if (all.Invoke(service, [null]) is IEnumerable sequence)
            foreach (var tool in sequence)
                tools.Add(ToolJson(tool));
        return new JsonObject { ["ok"] = true, ["tools"] = tools }.ToJsonString();
    }

    private static JsonNode? ToolJson(object? tool)
    {
        if (tool is null)
            return null;
        var type = tool.GetType();
        object? Read(string name) => type.GetProperty(name)?.GetValue(tool);
        var result = new JsonObject
        {
            ["name"] = Read("Name") as string ?? "",
            ["description"] = Read("Description") as string ?? "",
            ["parameters"] = ToNode(Read("Parameters")),
        };
        if (Read("Output") is { } output)
        {
            var schema = output.GetType().GetProperty("Schema")?.GetValue(output);
            if (schema is not null)
                result["outputSchema"] = ToNode(schema);
        }
        if (Read("TimeoutMs") is { } timeout)
            result["timeoutMs"] = ToNode(timeout);
        return result;
    }

    private string RegisterCommand(string payloadJson)
    {
        using var document = JsonDocument.Parse(payloadJson);
        var root = document.RootElement;
        var name = root.TryGetProperty("name", out var nameProperty) ? nameProperty.GetString() : null;
        var description = root.TryGetProperty("description", out var descriptionProperty)
            ? descriptionProperty.GetString() ?? ""
            : "";
        if (string.IsNullOrWhiteSpace(name))
            return ErrorJson("commands.register requires a name");
        if (string.IsNullOrWhiteSpace(description))
            return ErrorJson("commands.register requires a description");
        var service = _context.Get("commands", strict: false)
            ?? throw new RuntimeException("PLUGIN_TS_SERVICE_MISSING",
                $"TypeScript plugin {_package} requires the commands service.");
        var assembly = service.GetType().Assembly;
        var definitionType = assembly.GetType("Dsh.Interaction.CommandDefinition")
            ?? throw new RuntimeException("PLUGIN_TS_SERVICE_INCOMPATIBLE", "CommandDefinition type was not found.");
        var invocationType = assembly.GetType("Dsh.Interaction.CommandInvocation")
            ?? throw new RuntimeException("PLUGIN_TS_SERVICE_INCOMPATIBLE", "CommandInvocation type was not found.");
        var definition = Activator.CreateInstance(definitionType)
            ?? throw new RuntimeException("PLUGIN_TS_SERVICE_INCOMPATIBLE", "CommandDefinition could not be constructed.");
        definitionType.GetProperty("Name")!.SetValue(definition, name);
        definitionType.GetProperty("Description")!.SetValue(definition, description);
        var recordInput = !root.TryGetProperty("recordInput", out var recordProperty)
            || recordProperty.ValueKind != JsonValueKind.False;
        definitionType.GetProperty("RecordInput")!.SetValue(definition, recordInput);
        if (root.TryGetProperty("acceptsPrompt", out var acceptsProperty)
            && acceptsProperty.ValueKind == JsonValueKind.True)
            definitionType.GetProperty("AcceptsPrompt")!.SetValue(definition, true);
        if (root.TryGetProperty("input", out var inputProperty)
            && inputProperty.ValueKind == JsonValueKind.Object
            && inputProperty.TryGetProperty("hint", out var hintProperty)
            && hintProperty.GetString() is { Length: > 0 } hint)
        {
            var inputType = assembly.GetType("Dsh.Interaction.CommandInputDescriptor")
                ?? throw new RuntimeException("PLUGIN_TS_SERVICE_INCOMPATIBLE", "CommandInputDescriptor type was not found.");
            var images = inputProperty.TryGetProperty("images", out var imagesProperty)
                && imagesProperty.ValueKind == JsonValueKind.True;
            var input = Activator.CreateInstance(inputType, [hint, images]);
            definitionType.GetProperty("Input")!.SetValue(definition, input);
        }
        var handlerSlot = definitionType.GetProperty("Handler")!.PropertyType;
        var handlerReturn = handlerSlot.GetMethod("Invoke")?.ReturnType
            ?? throw new RuntimeException("PLUGIN_TS_SERVICE_INCOMPATIBLE", "CommandDefinition.Handler has no Invoke method.");
        var invocationParameter = Expression.Parameter(invocationType, "invocation");
        var execute = typeof(TypeScriptPluginRuntime).GetMethod(nameof(ExecuteCommandHandler),
            BindingFlags.Instance | BindingFlags.NonPublic)!;
        var handlerBody = Expression.Convert(
            Expression.Call(Expression.Constant(this), execute,
                Expression.Constant(name), Expression.Convert(invocationParameter, typeof(object))),
            handlerReturn);
        var handler = Expression.Lambda(handlerSlot, handlerBody, invocationParameter).Compile();
        definitionType.GetProperty("Handler")!.SetValue(definition, handler);
        var register = service.GetType().GetMethods(BindingFlags.Public | BindingFlags.Instance)
            .SingleOrDefault(method => method.Name == "Register"
                && method.GetParameters().Length == 2
                && method.GetParameters()[0].ParameterType == definitionType);
        if (register is null)
            return ErrorJson("the commands service does not expose Register(CommandDefinition, ScopeKey?)");
        var lease = (IDisposable)register.Invoke(service, [definition, null])!;
        var handle = Interlocked.Increment(ref _nextService);
        lock (_sync)
            _services[handle] = lease;
        return new JsonObject { ["ok"] = true, ["handle"] = handle }.ToJsonString();
    }

    private object ExecuteCommandHandler(string name, object invocation)
    {
        var invocationJson = SerializeCommandInvocation(invocation);
        var task = ExecuteCommandRequestAsync(name, invocationJson);
        var resultType = invocation.GetType().Assembly.GetType("Dsh.Interaction.CommandResult")!;
        var adapt = typeof(TypeScriptPluginRuntime)
            .GetMethod(nameof(AdaptTask), BindingFlags.Static | BindingFlags.NonPublic)!
            .MakeGenericMethod(resultType);
        return adapt.Invoke(null, [task])!;
    }

    private static async Task<T> AdaptTask<T>(Task<object> source)
        where T : class
        => (T)(await source.ConfigureAwait(false));

    private async Task<object> ExecuteCommandRequestAsync(string name, string invocationJson)
    {
        var payload = new JsonObject
        {
            ["name"] = name,
            ["invocation"] = JsonNode.Parse(invocationJson),
        }.ToJsonString();
        var response = await SendRequestAsync(CommandExecuteOperation, payload, CancellationToken.None)
            .ConfigureAwait(false);
        using var document = JsonDocument.Parse(response);
        var root = document.RootElement;
        if (!root.TryGetProperty("ok", out var ok) || !ok.GetBoolean())
            throw new InvalidOperationException(root.TryGetProperty("error", out var error)
                ? error.GetString() ?? "TypeScript command failed"
                : "TypeScript command failed");
        var result = root.TryGetProperty("result", out var resultProperty)
            ? resultProperty.Clone()
            : default;
        return BuildCommandResult(result);
    }

    private object BuildCommandResult(JsonElement result)
    {
        var commandsService = _context.Get("commands", strict: false)
            ?? throw new RuntimeException("PLUGIN_TS_SERVICE_MISSING",
                $"TypeScript plugin {_package} requires the commands service.");
        var resultType = commandsService.GetType().Assembly.GetType("Dsh.Interaction.CommandResult")
            ?? throw new RuntimeException("PLUGIN_TS_SERVICE_INCOMPATIBLE", "CommandResult type was not found.");
        string? kind = null;
        string? text = null;
        string? followup = null;
        if (result.ValueKind == JsonValueKind.Object)
        {
            if (result.TryGetProperty("kind", out var kindProperty) && kindProperty.ValueKind == JsonValueKind.String)
                kind = kindProperty.GetString();
            if (result.TryGetProperty("text", out var textProperty) && textProperty.ValueKind == JsonValueKind.String)
                text = textProperty.GetString();
            if (result.TryGetProperty("followupPrompt", out var followupProperty)
                && followupProperty.ValueKind == JsonValueKind.String)
                followup = followupProperty.GetString();
        }
        if (string.Equals(kind, "error", StringComparison.OrdinalIgnoreCase))
        {
            var errorType = resultType.GetNestedType("Error")
                ?? throw new RuntimeException("PLUGIN_TS_SERVICE_INCOMPATIBLE", "CommandResult.Error type was not found.");
            return Activator.CreateInstance(errorType, [text ?? "", followup])!;
        }
        var successType = resultType.GetNestedType("Success")
            ?? throw new RuntimeException("PLUGIN_TS_SERVICE_INCOMPATIBLE", "CommandResult.Success type was not found.");
        return Activator.CreateInstance(successType, [text, null, followup])!;
    }

    private static string SerializeCommandInvocation(object invocation)
    {
        var type = invocation.GetType();
        object? Read(string name) => type.GetProperty(name)?.GetValue(invocation);
        var payload = new JsonObject
        {
            ["commandId"] = Read("CommandId") as string ?? "",
            ["rawInput"] = Read("RawInput") as string ?? "",
        };
        if (Read("Agent") is { } agent)
        {
            var agentType = agent.GetType();
            object? ReadAgent(string name) => agentType.GetProperty(name)?.GetValue(agent);
            var id = ReadAgent("Id");
            if (id is not null)
                id = id.GetType().GetProperty("Value")?.GetValue(id) ?? id;
            var agentId = ReadAgent("AgentId");
            if (agentId is not null)
                agentId = agentId.GetType().GetProperty("Value")?.GetValue(agentId) ?? agentId;
            payload["agent"] = new JsonObject
            {
                ["id"] = id?.ToString(),
                ["agentId"] = agentId?.ToString(),
                ["status"] = ReadAgent("Status")?.ToString(),
            };
        }
        return payload.ToJsonString();
    }

    private string RegisterSystemPromptSection(string payloadJson)
    {
        using var document = JsonDocument.Parse(payloadJson);
        var root = document.RootElement;
        var name = root.TryGetProperty("name", out var nameProperty) ? nameProperty.GetString() : null;
        if (string.IsNullOrWhiteSpace(name))
            return ErrorJson("systemPrompt.section requires a name");
        var text = root.TryGetProperty("text", out var textProperty) && textProperty.ValueKind == JsonValueKind.String
            ? textProperty.GetString() ?? ""
            : "";
        var complete = root.TryGetProperty("complete", out var completeProperty)
            && completeProperty.ValueKind == JsonValueKind.True;
        var after = ReadStringList(root, "after");
        var before = ReadStringList(root, "before");
        var service = _context.Get("systemPrompt", strict: false)
            ?? throw new RuntimeException("PLUGIN_TS_SERVICE_MISSING",
                $"TypeScript plugin {_package} requires the systemPrompt service.");
        var serviceType = service.GetType();
        var sectionType = serviceType.Assembly.GetType("Dsh.Agent.PromptSection")
            ?? throw new RuntimeException("PLUGIN_TS_SERVICE_INCOMPATIBLE", "PromptSection type was not found.");
        var assembleType = serviceType.Assembly.GetType("Dsh.Agent.AssembleContext")
            ?? throw new RuntimeException("PLUGIN_TS_SERVICE_INCOMPATIBLE", "AssembleContext type was not found.");
        var textDelegateType = typeof(Func<,>).MakeGenericType(assembleType, typeof(string));
        var textDelegate = Expression.Lambda(textDelegateType, Expression.Constant(text),
            Expression.Parameter(assembleType, "context")).Compile();
        var constructor = sectionType.GetConstructors().Single(candidate => candidate.GetParameters().Length == 7);
        var section = constructor.Invoke([name, textDelegate, complete, false, after, before, null]);
        var sectionMethod = serviceType.GetMethods().Single(method => method.Name == "Section"
            && method.GetParameters().Length == 1 && method.GetParameters()[0].ParameterType == sectionType);
        var lease = (IDisposable)sectionMethod.Invoke(service, [section])!;
        var handle = Interlocked.Increment(ref _nextService);
        lock (_sync)
            _services[handle] = lease;
        return new JsonObject { ["ok"] = true, ["handle"] = handle }.ToJsonString();
    }

    private static string[]? ReadStringList(JsonElement root, string name)
    {
        if (!root.TryGetProperty(name, out var property) || property.ValueKind != JsonValueKind.Array)
            return null;
        var values = new List<string>();
        foreach (var item in property.EnumerateArray())
            if (item.ValueKind == JsonValueKind.String && item.GetString() is { Length: > 0 } value)
                values.Add(value);
        return [.. values];
    }

    private string ReleaseService(string payloadJson)
    {
        if (!int.TryParse(payloadJson, System.Globalization.NumberStyles.Integer,
                System.Globalization.CultureInfo.InvariantCulture, out var handle))
            return ErrorJson("service handle must be an integer");
        IDisposable? lease;
        lock (_sync)
            lease = _services.Remove(handle, out var removed) ? removed : null;
        lease?.Dispose();
        return new JsonObject { ["ok"] = true }.ToJsonString();
    }

    private string RegisterEventSubscription(string payloadJson)
    {
        using var document = JsonDocument.Parse(payloadJson);
        var eventName = document.RootElement.TryGetProperty("event", out var nameProperty)
            ? nameProperty.GetString()
            : null;
        if (string.IsNullOrWhiteSpace(eventName))
            return ErrorJson("events.on requires an event name");
        var notificationType = EventTypes.GetOrAdd(eventName, ResolveEventType);
        if (notificationType is null)
            return ErrorJson($"event type is not available in this host: {eventName}");
        var unsubscribe = _context.On(notificationType,
            notification => new ValueTask(DeliverEventAsync(eventName, notificationType, notification)),
            new EventOptions { Global = true });
        var handle = Interlocked.Increment(ref _nextService);
        lock (_sync)
            _services[handle] = new DelegateDisposable(() => unsubscribe());
        return new JsonObject { ["ok"] = true, ["handle"] = handle }.ToJsonString();
    }

    private static Type? ResolveEventType(string eventName)
    {
        foreach (var assembly in AppDomain.CurrentDomain.GetAssemblies())
        {
            Type?[] types;
            try
            {
                types = [.. assembly.GetTypes()];
            }
            catch (ReflectionTypeLoadException error)
            {
                types = error.Types ?? [];
            }
            catch (Exception)
            {
                continue;
            }
            foreach (var type in types)
            {
                if (type is null || type.IsAbstract || !typeof(INotification).IsAssignableFrom(type))
                    continue;
                var property = type.GetProperty("EventName", BindingFlags.Static | BindingFlags.Public);
                if (property is null)
                    continue;
                try
                {
                    if (string.Equals(property.GetValue(null) as string, eventName, StringComparison.Ordinal))
                        return type;
                }
                catch (Exception)
                {
                }
            }
        }
        return null;
    }

    private async Task DeliverEventAsync(string eventName, Type notificationType, object notification)
    {
        try
        {
            var args = EventArguments(notificationType, notification);
            var payload = new JsonObject
            {
                ["event"] = eventName,
                ["args"] = args,
            }.ToJsonString();
            var message = new JsonObject
            {
                ["id"] = NextId("event"),
                ["op"] = "event",
                ["payload"] = payload,
            }.ToJsonString();
            await _dispatcher.InvokeAsync(() =>
            {
                if (_runtime is { State: SharpTSHostedRuntimeState.Running } runtime
                    && Volatile.Read(ref _dispatch) is { } dispatch)
                    runtime.Invoke(() => dispatch(message));
                return true;
            }, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception error)
        {
            _context.LoggerFor("plugin-ts").Warn("%s",
                $"TypeScript plugin {_package} event {eventName} delivery failed: {error.Message}");
        }
    }

    private static JsonArray EventArguments(Type notificationType, object notification)
    {
        var args = new JsonArray();
        var constructor = notificationType.GetConstructors()
            .OrderByDescending(candidate => candidate.GetParameters().Length)
            .FirstOrDefault();
        if (constructor is null)
            return args;
        var properties = notificationType.GetProperties(BindingFlags.Public | BindingFlags.Instance);
        foreach (var parameter in constructor.GetParameters())
        {
            var property = properties.FirstOrDefault(candidate =>
                string.Equals(candidate.Name, parameter.Name, StringComparison.OrdinalIgnoreCase));
            object? value = null;
            try { value = property?.GetValue(notification); }
            catch (Exception) { }
            args.Add(EventValue(value, [], 0));
        }
        return args;
    }

    private static JsonNode? EventValue(object? value, HashSet<object> visited, int depth)
    {
        if (value is null)
            return null;
        if (value is JsonNode node)
            return node.DeepClone();
        if (value is JsonElement element)
            return JsonNode.Parse(element.GetRawText());
        if (value is string text)
            return JsonValue.Create(text);
        if (value is bool boolean)
            return JsonValue.Create(boolean);
        if (value is char character)
            return JsonValue.Create(character.ToString());
        if (value is Enum enumValue)
            return JsonValue.Create(enumValue.ToString());
        if (value is byte or sbyte or short or ushort or int or uint or long or ulong or float or double or decimal)
            return JsonSerializer.SerializeToNode(value);
        if (value is Type type)
            return JsonValue.Create(type.FullName);
        if (value is CancellationToken or Delegate or Stream)
            return null;
        if (depth >= MaximumEventProjectionDepth)
            return null;
        var valueType = value.GetType();
        if (valueType.FullName is "Dsh.Llm.SessionId" or "Dsh.Llm.ToolCallId")
        {
            var id = valueType.GetProperty("Value", BindingFlags.Public | BindingFlags.Instance)?.GetValue(value);
            return EventValue(id, visited, depth + 1);
        }
        if (value is IDictionary dictionary)
        {
            var fromDictionary = new JsonObject();
            foreach (DictionaryEntry entry in dictionary)
                fromDictionary[entry.Key.ToString() ?? ""] = EventValue(entry.Value, visited, depth + 1);
            return fromDictionary;
        }
        if (value is IEnumerable sequence)
        {
            if (!visited.Add(value))
                return null;
            try
            {
                var array = new JsonArray();
                foreach (var item in sequence)
                    array.Add(EventValue(item, visited, depth + 1));
                return array;
            }
            finally { visited.Remove(value); }
        }
        if (!visited.Add(value))
            return null;
        try
        {
            var result = new JsonObject();
            foreach (var property in valueType.GetProperties(BindingFlags.Public | BindingFlags.Instance))
            {
                if (!property.CanRead || property.GetIndexParameters().Length > 0)
                    continue;
                object? propertyValue;
                try { propertyValue = property.GetValue(value); }
                catch (Exception) { continue; }
                if (!ShouldProjectEventProperty(property.Name, propertyValue))
                    continue;
                result[ToCamelCase(property.Name)] = EventValue(propertyValue, visited, depth + 1);
            }
            return result;
        }
        finally { visited.Remove(value); }
    }

    private static bool ShouldProjectEventProperty(string name, object? value)
    {
        if (value is null or string or bool or char or Enum or JsonNode or JsonElement or Type or CancellationToken
            or Delegate or Stream or Task || value.GetType().IsPrimitive || value is decimal)
            return true;
        var valueType = value.GetType();
        if (valueType == typeof(object) || valueType.FullName == "Dsh.Runtime.Context")
            return false;
        if (valueType.IsValueType && valueType.Namespace?.StartsWith("Dsh.", StringComparison.Ordinal) == true)
            return true;
        return ProjectedObjectProperties.Contains(name);
    }

    private static string ToCamelCase(string name)
        => name.Length == 0 ? name : char.ToLowerInvariant(name[0]) + name[1..];

    private sealed class DelegateDisposable(Action dispose) : IDisposable
    {
        private int _disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
                dispose();
        }
    }

    private async ValueTask<JsonElement> ExecuteToolAsync(string name, JsonElement arguments,
        CancellationToken cancellationToken)
    {
        var payload = new JsonObject
        {
            ["name"] = name,
            ["arguments"] = JsonNode.Parse(arguments.GetRawText()),
        }.ToJsonString();
        var response = await SendRequestAsync(ToolExecuteOperation, payload, cancellationToken).ConfigureAwait(false);
        using var document = JsonDocument.Parse(response);
        var root = document.RootElement;
        if (!root.TryGetProperty("ok", out var ok) || !ok.GetBoolean())
            throw new InvalidOperationException(root.TryGetProperty("error", out var error)
                ? error.GetString() ?? "TypeScript tool failed"
                : "TypeScript tool failed");
        return root.TryGetProperty("result", out var result)
            ? result.Clone()
            : JsonSerializer.SerializeToElement<object?>(null);
    }

    private string? RenderTool(string name, JsonElement arguments, JsonElement value)
    {
        var payload = new JsonObject
        {
            ["name"] = name,
            ["arguments"] = JsonNode.Parse(arguments.GetRawText()),
            ["value"] = JsonNode.Parse(value.GetRawText()),
        }.ToJsonString();
        var message = new JsonObject
        {
            ["id"] = NextId("render"),
            ["op"] = ToolRenderOperation,
            ["payload"] = payload,
        }.ToJsonString();
        try
        {
            var rendered = _dispatcher.InvokeAsync(() =>
            {
                if (_runtime is not { State: SharpTSHostedRuntimeState.Running } runtime
                    || Volatile.Read(ref _dispatch) is not { } dispatch)
                    return "";
                return runtime.Invoke(() => dispatch(message))?.ToString() ?? "";
            }, CancellationToken.None).GetAwaiter().GetResult();
            return string.IsNullOrWhiteSpace(rendered) ? null : rendered;
        }
        catch (Exception error)
        {
            _context.LoggerFor("plugin-ts").Warn("%s",
                $"TypeScript plugin {_package} tool render failed for {name}: {error.Message}");
            return null;
        }
    }

    public async Task StopAsync()
    {
        if (Interlocked.Exchange(ref _stopped, 1) != 0)
            return;
        try
        {
            if (_runtime is { State: SharpTSHostedRuntimeState.Running } && Volatile.Read(ref _dispatch) is not null)
            {
                using var timeout = new CancellationTokenSource(PluginScheduler.DefaultUnloadTimeout);
                try
                {
                    var response = await SendRequestAsync("stop", "{}", timeout.Token).ConfigureAwait(false);
                    ThrowIfFailedResponse(response, "shutdown");
                }
                catch (Exception error)
                {
                    _context.LoggerFor("plugin-ts").Warn("%s",
                        $"TypeScript plugin {_package} stop handler failed: {error.Message}");
                }
            }
            if (_runtime is not null)
            {
                await _runtime.ShutdownAsync(SharpTSHostedShutdownReason.HostRequested).ConfigureAwait(false);
                await _runtime.DisposeAsync().ConfigureAwait(false);
            }
        }
        catch (Exception error)
        {
            _context.LoggerFor("plugin-ts").Warn("%s",
                $"TypeScript plugin {_package} runtime shutdown failed: {error.Message}");
        }
        finally
        {
            foreach (var pending in _pending.Values)
                pending.TrySetCanceled();
            _pending.Clear();
            IDisposable[] tools;
            lock (_sync)
            {
                tools = [.. _tools.Values];
                _tools.Clear();
            }
            foreach (var tool in tools)
                tool.Dispose();
            IDisposable[] services;
            lock (_sync)
            {
                services = [.. _services.Values];
                _services.Clear();
            }
            foreach (var service in services)
                service.Dispose();
            _settingsSchema?.Dispose();
            _settingsSchema = null;
            _dispatcher.Dispose();
            _runtime = null;
            Volatile.Write(ref _dispatch, null);
        }
    }

    public async ValueTask DisposeAsync() => await StopAsync().ConfigureAwait(false);

    private void ReportError(SharpTSHostedError error)
    {
        lock (_sync)
            _errors.Add(error);
        _context.LoggerFor("plugin-ts").Error("%s",
            $"TypeScript plugin {_package} error during {error.Phase}: {error.Exception.Message}");
    }

    private void ThrowIfErrors(string phase)
    {
        SharpTSHostedError[] errors;
        lock (_sync)
            errors = [.. _errors];
        if (errors.Length > 0)
            throw new RuntimeException("PLUGIN_TS_RUNTIME_ERROR",
                $"TypeScript plugin {_package} reported {errors.Length} error(s) during {phase}: {errors[0].Exception.Message}");
    }

    private void ThrowIfFailedResponse(string response, string phase)
    {
        using var document = JsonDocument.Parse(response);
        if (document.RootElement.TryGetProperty("ok", out var ok) && ok.GetBoolean())
            return;
        var message = document.RootElement.TryGetProperty("error", out var error)
            ? error.GetString() ?? "unknown error"
            : "unknown error";
        throw new RuntimeException("PLUGIN_TS_START_FAILED",
            $"TypeScript plugin {_package} failed during {phase}: {message}");
    }

    private string NextId(string prefix)
        => $"{prefix}:{Interlocked.Increment(ref _nextCall)}";

    private static string ErrorJson(string message)
        => new JsonObject { ["ok"] = false, ["error"] = message }.ToJsonString();

    private sealed class TypeScriptErrorSink(Action<SharpTSHostedError> report) : ISharpTSHostedErrorSink
    {
        public void Report(SharpTSHostedError error) => report(error);
    }

    private sealed class TypeScriptHostLifetime(Action<int> requestExit) : ISharpTSHostLifetime
    {
        public void RequestExit(int exitCode) => requestExit(exitCode);
    }
}
