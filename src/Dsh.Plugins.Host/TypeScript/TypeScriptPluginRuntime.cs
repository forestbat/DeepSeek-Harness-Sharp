#pragma warning disable SHARPTS_HOSTING001

using System.Collections.Concurrent;
using System.Collections;
using System.Linq.Expressions;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Dsh.Llm;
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
    private const string ToolPresentationMetaOperation = "tool.presentationMeta";
    private const string ToolFinalizeOperation = "tool.finalize";
    private const string ToolConcurrencySafeOperation = "tool.isConcurrencySafe";
    private const string ToolCancelOperation = "tool.cancel";
    private const string SettingsChangedOperation = "settings.changed";
    private const string SystemPromptSectionOperation = "systemPrompt.section";
    private const string CommandsRegisterOperation = "commands.register";
    private const string CommandExecuteOperation = "command.execute";
    private const string EventsSubscribeOperation = "events.on";
    private const string EventsNextOperation = "events.next";
    private const string LlmProvidersOperation = "llm.providers";
    private const string LlmModelsOperation = "llm.models";
    private const string LlmResolveOperation = "llm.resolve";
    private const string LlmRegisterAdapterOperation = "llm.registerAdapter";
    private const string LlmAdapterListModelsOperation = "llm.adapter.listModels";
    private const string LlmAdapterResolveModelOperation = "llm.adapter.resolveModel";
    private const string LlmAdapterStreamOperation = "llm.adapter.stream";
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
        "Sections", "Contexts", "Variables", "Assembly", "Context", "Scope",
    };

    private readonly string _package;
    private readonly Context _context;
    private readonly Assembly _assembly;
    private readonly IPluginHost _host;
    private readonly IReadOnlyList<string> _directCapabilities;
    private readonly TypeScriptOwnerThread _dispatcher;
    private readonly TypeScriptHostLifetime _lifetime;
    private readonly TypeScriptErrorSink _errorSink;
    private readonly ConcurrentDictionary<string, TaskCompletionSource<string>> _pending = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, WaterfallSlot> _waterfallNext = new(StringComparer.Ordinal);
    private readonly Lock _sync = new();
    private readonly Dictionary<int, IDisposable> _tools = [];
    private readonly Dictionary<int, IDisposable> _services = [];
    private readonly List<SharpTSHostedError> _errors = [];
    private IDisposable? _settingsSchema;
    private IDisposable? _remoteEvents;
    private Func<bool>? _settingsChangedSubscription;
    private ISharpTSHostedRuntime? _runtime;
    private Func<string, string>? _dispatch;
    private int _nextCall;
    private int _nextTool;
    private int _nextService;
    private int _started;
    private int _stopped;

    public TypeScriptPluginRuntime(string package, Context context, Assembly assembly, IPluginHost host,
        IReadOnlyList<string>? directCapabilities = null)
    {
        _package = package;
        _context = context;
        _assembly = assembly;
        _host = host;
        _directCapabilities = directCapabilities ?? [];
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
            if (_assembly.GetCustomAttributes(typeof(SharpTSHostedProgramAttribute), inherit: false).Length > 0)
            {
                _runtime = SharpTSHostedAssembly.CreateRuntime(_assembly, _dispatcher, _lifetime, _errorSink);
                await _runtime.InitializeAsync(cancellationToken).ConfigureAwait(false);
                if (_runtime.State != SharpTSHostedRuntimeState.Running)
                    throw new RuntimeException("PLUGIN_TS_START_FAILED",
                        $"TypeScript plugin {_package} stopped during initialization: {_runtime.State}");
            }
            else
            {
                await _dispatcher.InvokeAsync(() =>
                {
                    InvokeFallbackMain();
                    return true;
                }, cancellationToken).ConfigureAwait(false);
            }
            if (Volatile.Read(ref _dispatch) is null)
                throw new RuntimeException("PLUGIN_TS_BRIDGE_MISSING",
                    $"TypeScript plugin {_package} did not call HostBridge.initialize; the bundle is not a DSH TypeScript plugin.");
            if (_host is IPluginHostRemoteEvents remote)
                _remoteEvents = remote.RegisterEventDispatcher(DispatchRemoteEventAsync);
            ThrowIfErrors("initialize");
            RequireDirectCapabilities();
            _settingsChangedSubscription = _context.OnAsync<PluginHostSettingsChangedNotification>(
                HandleHostSettingsChangedAsync);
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

    private void InvokeFallbackMain()
    {
        var program = _assembly.GetType("$Program")
            ?? throw new RuntimeException("PLUGIN_TS_ENTRY_MISSING", "The compiled TypeScript assembly has no $Program type.");
        var main = program.GetMethods(BindingFlags.Public | BindingFlags.Static)
            .FirstOrDefault(method => method.Name == "Main"
                && (method.GetParameters().Length == 0
                    || method.GetParameters() is [{ ParameterType: var parameter }] && parameter == typeof(string[])))
            ?? throw new RuntimeException("PLUGIN_TS_ENTRY_MISSING", "The compiled TypeScript assembly has no $Program.Main entry.");
        var result = main.Invoke(null, main.GetParameters().Length == 0 ? null : [Array.Empty<string>()]);
        if (result is Task task)
            task.GetAwaiter().GetResult();
    }

    private void RequireDirectCapabilities()
    {
        if (_directCapabilities.Count == 0)
            return;
        var payload = new JsonObject
        {
            ["capabilities"] = new JsonArray([.. _directCapabilities.Select(value => (JsonNode?)JsonValue.Create(value))]),
        }.ToJsonString();
        var response = ForwardHostCall(PluginHostOperations.RequireCapabilities, payload);
        using var document = JsonDocument.Parse(response);
        if (document.RootElement.TryGetProperty("ok", out var ok) && ok.GetBoolean())
            return;
        var error = document.RootElement.TryGetProperty("error", out var errorProperty)
            ? errorProperty.GetString() ?? "direct capability permission is denied"
            : "direct capability permission is denied";
        var code = document.RootElement.TryGetProperty("code", out var codeProperty)
            ? codeProperty.GetString()
            : null;
        throw new RuntimeException(code ?? "PLUGIN_PERMISSION_DENIED", error);
    }

    private void RegisterSettingsSchema(string startResponse)
    {
        try
        {
            using var document = JsonDocument.Parse(startResponse);
            var specs = ReadSettingsSchema(document.RootElement);
            if (specs.Count == 0)
                return;
            if (_context.GetProp("harnessOptions") is null && _context.GetProp("dshHomePath") is null)
            {
                var response = ForwardHostCall("host.settings.schema", startResponse);
                using var remote = JsonDocument.Parse(response);
                if (remote.RootElement.TryGetProperty("handle", out var handleProperty)
                    && handleProperty.TryGetInt32(out var remoteHandle))
                {
                    _settingsSchema = new DelegateDisposable(() =>
                        ForwardHostCall("host.release", new JsonObject { ["handle"] = remoteHandle }.ToJsonString()));
                }
                return;
            }
            _settingsSchema = DshPluginSettingsRegistry.RegisterScoped(_package, specs);
        }
        catch (Exception error)
        {
            _context.LoggerFor("plugin-ts").Warn("%s",
                $"TypeScript plugin {_package} settings schema could not be registered: {error.Message}");
        }
    }

    internal static IReadOnlyList<PluginSettingSpec> ReadSettingsSchema(JsonElement root)
    {
        if (!root.TryGetProperty("result", out var result)
            || result.ValueKind != JsonValueKind.Object
            || !result.TryGetProperty("schema", out var schema)
            || schema.ValueKind != JsonValueKind.Object)
            return [];
        if (!schema.TryGetProperty("kind", out var kind)
            || !string.Equals(kind.GetString(), "object", StringComparison.Ordinal))
            return [];
        var specs = new List<PluginSettingSpec>();
        if (schema.TryGetProperty("fields", out var fields) && fields.ValueKind == JsonValueKind.Object)
        {
            foreach (var field in fields.EnumerateObject())
            {
                if (SettingSpec(field.Name, field.Value) is { } spec)
                    specs.Add(spec);
            }
        }
        return specs;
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
            var entryPointDisplayClass = type.GetField("$entryPointDC",
                BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
            if (entryPointDisplayClass is { FieldType.IsValueType: false })
                entryPointDisplayClass.SetValue(null, null);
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
                if (Volatile.Read(ref _dispatch) is not { } dispatch)
                    throw new InvalidOperationException("The TypeScript plugin runtime is not running.");
                if (_runtime is { } runtime)
                {
                    if (runtime.State != SharpTSHostedRuntimeState.Running)
                        throw new InvalidOperationException("The TypeScript plugin runtime is not running.");
                    runtime.Invoke(() => dispatch(message));
                }
                else
                    dispatch(message);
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
                EventsNextOperation => InvokeEventNext(payloadJson),
                LlmProvidersOperation => ListLlmProviders(),
                LlmModelsOperation => ListLlmModels(payloadJson),
                LlmResolveOperation => ResolveLlmModel(payloadJson),
                LlmRegisterAdapterOperation => RegisterLlmAdapter(payloadJson),
                ServicesReleaseOperation => ReleaseService(payloadJson),
                _ when IsHostServiceOperation(operation) => ForwardHostCall(operation, payloadJson),
                _ => ErrorJson($"unsupported bridge operation: {operation}"),
            };
        }
        catch (Exception error)
        {
            return ErrorJson(error.Message, (error as RuntimeException)?.Code);
        }
    }

    private static bool IsHostServiceOperation(string operation)
        => operation.StartsWith("settings.", StringComparison.Ordinal)
            || operation.StartsWith("agents.", StringComparison.Ordinal)
            || operation.StartsWith("sessions.", StringComparison.Ordinal)
            || operation.StartsWith("credentials.", StringComparison.Ordinal)
            || operation.StartsWith("storage.", StringComparison.Ordinal)
            || operation.StartsWith("storageDomain.", StringComparison.Ordinal)
            || operation.StartsWith("fs.", StringComparison.Ordinal)
            || operation.StartsWith("subprocess.", StringComparison.Ordinal)
            || operation.StartsWith("skills.", StringComparison.Ordinal)
            || operation.StartsWith("compaction.", StringComparison.Ordinal)
            || operation.StartsWith("webServer.", StringComparison.Ordinal)
            || operation is "host.release" or "host.releasePackage" or "runtime.capabilities"
                or "host.systemPrompt.section"
                or PluginHostOperations.ReadFile or PluginHostOperations.WriteFile or PluginHostOperations.SendHttp;

    private string ForwardHostCall(string operation, string payloadJson)
    {
        using var document = JsonDocument.Parse(payloadJson);
        var arguments = document.RootElement.Clone();
        var result = _host.CallAsync(operation, arguments, CancellationToken.None)
            .AsTask().GetAwaiter().GetResult();
        return result.GetRawText();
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
        var hasPresentation = root.TryGetProperty("hasPresentation", out var presentationProperty)
            && presentationProperty.ValueKind == JsonValueKind.True;
        var hasConcurrency = root.TryGetProperty("hasIsConcurrencySafe", out var concurrencyProperty)
            && concurrencyProperty.ValueKind == JsonValueKind.True;
        var hasFinalize = root.TryGetProperty("hasFinalizeContent", out var finalizeProperty)
            && finalizeProperty.ValueKind == JsonValueKind.True;
        var agentId = root.TryGetProperty("agentId", out var agentProperty)
            && agentProperty.ValueKind == JsonValueKind.String
                ? agentProperty.GetString()
                : null;
        var handle = Interlocked.Increment(ref _nextTool);
        var definition = new PluginToolDefinition(
            name,
            description,
            parameters,
            (arguments, cancellationToken) => ExecuteToolAsync(name, arguments, null, cancellationToken))
        {
            OutputSchema = outputSchema,
            TimeoutMs = timeoutMs,
            AgentId = agentId,
            Render = hasRender ? (arguments, value) => RenderTool(name, arguments, value) : null,
            PresentationMeta = hasPresentation
                ? (arguments, value) => PresentationMeta(name, arguments, value)
                : null,
            IsConcurrencySafe = hasConcurrency ? arguments => IsConcurrencySafe(name, arguments) : null,
            FinalizeContent = hasFinalize
                ? (execution, result) => FinalizeContent(name, execution, result)
                : null,
            ExecuteWithContext = (arguments, execution, cancellationToken) =>
                ExecuteToolAsync(name, arguments, execution, cancellationToken),
        };
        var lease = _host.RegisterTool(definition);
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
        var service = _context.Get("tools", strict: false);
        if (service is null)
            return ForwardHostCall("host.tools.get", payloadJson);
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
        var service = _context.Get("tools", strict: false);
        if (service is null)
            return ForwardHostCall("host.tools.list", "{}");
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

    private string ListLlmProviders()
    {
        var service = _context.Get("llm", strict: false)
            ?? throw MissingService("llm");
        var method = service.GetType().GetMethods(BindingFlags.Public | BindingFlags.Instance)
            .SingleOrDefault(candidate => candidate.Name == "ListProviders"
                && candidate.GetParameters().Length == 0)
            ?? throw new RuntimeException("PLUGIN_TS_SERVICE_INCOMPATIBLE",
                "the llm service does not expose ListProviders()");
        var providers = method.Invoke(service, null);
        return new JsonObject
        {
            ["ok"] = true,
            ["providers"] = EventValue(providers, [], 0),
        }.ToJsonString();
    }

    private string ListLlmModels(string payloadJson)
    {
        using var document = JsonDocument.Parse(payloadJson);
        var provider = document.RootElement.TryGetProperty("provider", out var providerProperty)
            ? providerProperty.GetString()
            : null;
        if (string.IsNullOrWhiteSpace(provider))
            return ErrorJson("llm.models requires a provider");
        var sessionId = document.RootElement.TryGetProperty("sessionId", out var sessionProperty)
            ? sessionProperty.GetString()
            : null;
        var service = _context.Get("llm", strict: false)
            ?? throw MissingService("llm");
        var method = service.GetType().GetMethods(BindingFlags.Public | BindingFlags.Instance)
            .SingleOrDefault(candidate => candidate.Name == "ListModels"
                && candidate.GetParameters().Length == 2
                && candidate.GetParameters()[0].ParameterType == typeof(string))
            ?? throw new RuntimeException("PLUGIN_TS_SERVICE_INCOMPATIBLE",
                "the llm service does not expose ListModels(string, string?)");
        var models = method.Invoke(service, [provider, sessionId]);
        return new JsonObject
        {
            ["ok"] = true,
            ["models"] = EventValue(models, [], 0),
        }.ToJsonString();
    }

    private string ResolveLlmModel(string payloadJson)
    {
        using var document = JsonDocument.Parse(payloadJson);
        var provider = document.RootElement.TryGetProperty("provider", out var providerProperty)
            ? providerProperty.GetString()
            : null;
        var model = document.RootElement.TryGetProperty("model", out var modelProperty)
            ? modelProperty.GetString()
            : null;
        if (string.IsNullOrWhiteSpace(provider) || string.IsNullOrWhiteSpace(model))
            return ErrorJson("llm.resolve requires provider and model");
        var sessionId = document.RootElement.TryGetProperty("sessionId", out var sessionProperty)
            ? sessionProperty.GetString()
            : null;
        var service = _context.Get("llm", strict: false)
            ?? throw MissingService("llm");
        var method = service.GetType().GetMethods(BindingFlags.Public | BindingFlags.Instance)
            .SingleOrDefault(candidate => candidate.Name == "ResolveModelInfo"
                && candidate.GetParameters().Length == 3
                && candidate.GetParameters()[0].ParameterType == typeof(string)
                && candidate.GetParameters()[1].ParameterType == typeof(string))
            ?? throw new RuntimeException("PLUGIN_TS_SERVICE_INCOMPATIBLE",
                "the llm service does not expose ResolveModelInfo(string, string, string?)");
        var info = method.Invoke(service, [provider, model, sessionId]);
        return new JsonObject
        {
            ["ok"] = true,
            ["info"] = EventValue(info, [], 0),
        }.ToJsonString();
    }

    private string RegisterLlmAdapter(string payloadJson)
    {
        using var document = JsonDocument.Parse(payloadJson);
        var root = document.RootElement;
        if (!root.TryGetProperty("providers", out var providersProperty)
            || providersProperty.ValueKind != JsonValueKind.Array)
            return ErrorJson("llm.registerAdapter requires providers");
        var providers = providersProperty.EnumerateArray()
            .Where(item => item.ValueKind == JsonValueKind.String)
            .Select(item => item.GetString() ?? "")
            .Where(item => item.Length > 0)
            .ToList();
        if (providers.Count == 0)
            return ErrorJson("llm.registerAdapter requires at least one provider");
        var adapterId = root.TryGetProperty("adapterId", out var idProperty) ? idProperty.GetString() : null;
        if (string.IsNullOrWhiteSpace(adapterId))
            return ErrorJson("llm.registerAdapter requires an adapterId");
        var providerId = providers[0];
        var providerName = providerId;
        if (root.TryGetProperty("providerInfo", out var info) && info.ValueKind == JsonValueKind.Object)
        {
            providerId = StringProperty(info, "id") ?? providerId;
            providerName = StringProperty(info, "name") ?? providerName;
        }
        var service = _context.Get<LlmRuntime>(LlmRuntime.ServiceName, false)
            ?? throw MissingService("llm");
        var adapter = new TypeScriptLlmAdapter(this, adapterId, providerId,
            new LlmProviderInfo(providerId, providerName));
        var registration = service.RegisterAdapter(providers, adapter);
        var handle = Interlocked.Increment(ref _nextService);
        lock (_sync)
            _services[handle] = registration;
        return new JsonObject { ["ok"] = true, ["handle"] = handle }.ToJsonString();
    }

    private static string? StringProperty(JsonElement element, string name)
        => element.ValueKind == JsonValueKind.Object
            && element.TryGetProperty(name, out var property)
            && property.ValueKind == JsonValueKind.String
                ? property.GetString()
                : null;

    private async Task<JsonElement> SendGuestOperationAsync(string operation, JsonObject payload,
        CancellationToken cancellationToken)
    {
        var response = await SendRequestAsync(operation, payload.ToJsonString(), cancellationToken)
            .ConfigureAwait(false);
        using var document = JsonDocument.Parse(response);
        var root = document.RootElement;
        if (!root.TryGetProperty("ok", out var ok) || !ok.GetBoolean())
            throw new InvalidOperationException(root.TryGetProperty("error", out var error)
                ? error.GetString() ?? $"TypeScript {operation} failed"
                : $"TypeScript {operation} failed");
        return root.TryGetProperty("result", out var result)
            && result.ValueKind is not (JsonValueKind.Null or JsonValueKind.Undefined)
                ? result.Clone()
                : default;
    }

    private sealed class TypeScriptLlmAdapter(
        TypeScriptPluginRuntime runtime,
        string adapterId,
        string provider,
        LlmProviderInfo providerInfo) : LlmAdapter
    {
        public override LlmProviderInfo ProviderInfo => providerInfo;

        public override ResolvedRetryPolicy ProviderRetryPolicy
            => ResolvedRetryPolicy.Resolve(null, "plugin llm adapter");

        public override IReadOnlyList<LlmModelInfo> ListModels()
        {
            var result = runtime.CallGuestOperation(LlmAdapterListModelsOperation, new JsonObject
            {
                ["adapterId"] = adapterId,
                ["provider"] = provider,
            });
            var models = new List<LlmModelInfo>();
            if (result.ValueKind != JsonValueKind.Array)
                return models;
            foreach (var item in result.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object)
                    continue;
                var id = StringProperty(item, "id") ?? "";
                models.Add(new LlmModelInfo(
                    StringProperty(item, "provider") ?? provider,
                    id,
                    StringProperty(item, "name") ?? id,
                    StringProperty(item, "description"),
                    StringArray(item, "inputModalities")));
            }
            return models;
        }

        public override LlmResolvedModelInfo? ResolveModel(string model)
        {
            var result = runtime.CallGuestOperation(LlmAdapterResolveModelOperation, new JsonObject
            {
                ["adapterId"] = adapterId,
                ["provider"] = provider,
                ["model"] = model,
            });
            if (result.ValueKind != JsonValueKind.Object)
                return null;
            var id = StringProperty(result, "id") ?? model;
            var name = StringProperty(result, "name") ?? id;
            return new LlmResolvedModelInfo(
                StringProperty(result, "provider") ?? provider,
                id,
                name,
                StringProperty(result, "description"),
                StringArray(result, "inputModalities"),
                IntProperty(result, "contextWindow"),
                IntProperty(result, "defaultMaxTokens"),
                Reasoning(result),
                StringProperty(result, "systemPromptUpdate"),
                StringProperty(result, "toolUpdate"));
        }

        public override async IAsyncEnumerable<StreamChunk> Stream(GenerateOptions options,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken)
        {
            var payload = SerializeOptions(options);
            payload["adapterId"] = adapterId;
            var result = await runtime.SendGuestOperationAsync(LlmAdapterStreamOperation, payload, cancellationToken)
                .ConfigureAwait(false);
            if (result.ValueKind != JsonValueKind.Array)
                yield break;
            foreach (var item in result.EnumerateArray())
            {
                var chunk = DshJson.Deserialize<StreamChunk>(item);
                if (chunk is not null)
                    yield return chunk;
            }
        }

        private static JsonObject SerializeOptions(GenerateOptions options)
        {
            var payload = new JsonObject
            {
                ["provider"] = options.Provider,
                ["model"] = options.Model,
                ["messages"] = DshJson.ToNode(options.Messages),
            };
            if (options.ReasoningEffort is { } effort)
                payload["reasoningEffort"] = effort.Value;
            if (options.System is { } system)
                payload["system"] = system;
            if (options.Tools is { } tools)
                payload["tools"] = DshJson.ToNode(tools);
            if (options.Temperature is { } temperature)
                payload["temperature"] = temperature;
            if (options.MaxTokens is { } maxTokens)
                payload["maxTokens"] = maxTokens;
            if (options.Stop is { } stop)
                payload["stop"] = new JsonArray(stop.Select(value => (JsonNode?)JsonValue.Create(value)).ToArray());
            if (options.SessionId is { } sessionId)
                payload["sessionId"] = sessionId.Value;
            if (options.Purpose is { } purpose)
                payload["purpose"] = purpose.ToString();
            return payload;
        }

        private static IReadOnlyList<string>? StringArray(JsonElement element, string name)
        {
            if (!element.TryGetProperty(name, out var property) || property.ValueKind != JsonValueKind.Array)
                return null;
            return [.. property.EnumerateArray()
                .Where(item => item.ValueKind == JsonValueKind.String)
                .Select(item => item.GetString() ?? "")];
        }

        private static int? IntProperty(JsonElement element, string name)
            => element.TryGetProperty(name, out var property)
                && property.ValueKind == JsonValueKind.Number
                && property.TryGetInt32(out var value)
                    ? value
                    : null;

        private static LlmModelReasoningInfo? Reasoning(JsonElement element)
        {
            if (!element.TryGetProperty("reasoning", out var reasoning) || reasoning.ValueKind != JsonValueKind.Object)
                return null;
            var efforts = new List<LlmReasoningEffortInfo>();
            if (reasoning.TryGetProperty("efforts", out var list) && list.ValueKind == JsonValueKind.Array)
            {
                foreach (var effort in list.EnumerateArray())
                {
                    var id = StringProperty(effort, "id");
                    if (id is null)
                        continue;
                    efforts.Add(new LlmReasoningEffortInfo(
                        ReasoningEffortId.Create(id),
                        StringProperty(effort, "name") ?? id,
                        StringProperty(effort, "description")));
                }
            }
            if (efforts.Count == 0)
                return null;
            var defaultEffort = StringProperty(reasoning, "defaultEffort");
            return new LlmModelReasoningInfo(efforts,
                defaultEffort is null ? null : ReasoningEffortId.Create(defaultEffort));
        }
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
            ?? throw MissingService("commands");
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
            ?? throw MissingService("commands");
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
            ?? ForwardSystemPromptSection(payloadJson);
        if (service is string forwarded)
            return forwarded;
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

    private string ForwardSystemPromptSection(string payloadJson)
    {
        var response = ForwardHostCall("host.systemPrompt.section", payloadJson);
        using var document = JsonDocument.Parse(response);
        var root = document.RootElement;
        if (!root.TryGetProperty("ok", out var ok) || !ok.GetBoolean())
            return ErrorJson(root.TryGetProperty("error", out var error) ? error.GetString() ?? "systemPrompt.section failed" : "systemPrompt.section failed");
        var remoteHandle = root.GetProperty("handle").GetInt32();
        var handle = Interlocked.Increment(ref _nextService);
        lock (_sync)
        {
            _services[handle] = new DelegateDisposable(() =>
                ForwardHostCall("host.release", new JsonObject { ["handle"] = remoteHandle }.ToJsonString()));
        }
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
        if (_context.GetProp("harnessOptions") is null && _context.GetProp("dshHomePath") is null)
        {
            var response = ForwardHostCall("events.subscribe", payloadJson);
            using var remoteDocument = JsonDocument.Parse(response);
            var remoteRoot = remoteDocument.RootElement;
            if (!remoteRoot.TryGetProperty("ok", out var remoteOk) || !remoteOk.GetBoolean())
                return response;
            var remoteHandle = remoteRoot.GetProperty("handle").GetInt32();
            var localHandle = Interlocked.Increment(ref _nextService);
            lock (_sync)
                _services[localHandle] = new DelegateDisposable(() =>
                    ForwardHostCall("events.unsubscribe", new JsonObject { ["handle"] = remoteHandle }.ToJsonString()));
            return new JsonObject { ["ok"] = true, ["handle"] = localHandle }.ToJsonString();
        }
        var notificationType = EventTypes.GetOrAdd(eventName, ResolveEventType);
        if (notificationType is null)
            return ErrorJson($"event type is not available in this host: {eventName}");
        var global = !(document.RootElement.TryGetProperty("global", out var globalProperty)
            && globalProperty.ValueKind == JsonValueKind.False);
        var prepend = document.RootElement.TryGetProperty("prepend", out var prependProperty)
            && prependProperty.ValueKind == JsonValueKind.True;
        var unsubscribe = RegisterWaterfallSubscription(eventName, notificationType,
            new EventOptions { Global = global, Prepend = prepend });
        var handle = Interlocked.Increment(ref _nextService);
        lock (_sync)
            _services[handle] = new DelegateDisposable(() => unsubscribe());
        return new JsonObject { ["ok"] = true, ["handle"] = handle }.ToJsonString();
    }

    private Func<bool> RegisterWaterfallSubscription(string eventName, Type notificationType, EventOptions options)
    {
        var nextType = typeof(Func<ValueTask<object?>>);
        var delegateType = typeof(Func<,,>).MakeGenericType(notificationType, nextType, typeof(ValueTask<object?>));
        var notificationParameter = Expression.Parameter(notificationType, "notification");
        var nextParameter = Expression.Parameter(nextType, "next");
        var bridge = typeof(TypeScriptPluginRuntime).GetMethod(nameof(HandleWaterfallEventAsync),
            BindingFlags.Instance | BindingFlags.NonPublic)!;
        var body = Expression.Call(Expression.Constant(this), bridge, Expression.Constant(eventName),
            Expression.Convert(notificationParameter, typeof(object)), nextParameter);
        var handler = Expression.Lambda(delegateType, body, notificationParameter, nextParameter).Compile();
        var onWaterfall = typeof(Dsh.Runtime.Events.EventContextExtensions)
            .GetMethods(BindingFlags.Public | BindingFlags.Static)
            .Single(method => method.Name == "OnWaterfall" && method.GetParameters().Length == 3)
            .MakeGenericMethod(notificationType);
        return (Func<bool>)onWaterfall.Invoke(null, [_context, handler, options])!;
    }

    private async ValueTask<object?> HandleWaterfallEventAsync(string eventName, object notification,
        Func<ValueTask<object?>> next)
    {
        var id = NextId("eventw");
        var slot = new WaterfallSlot(eventName, next);
        _waterfallNext[id] = slot;
        var pending = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pending[id] = pending;
        try
        {
            var args = EventArguments(eventName, notification.GetType(), notification);
            var payload = new JsonObject
            {
                ["event"] = eventName,
                ["args"] = args,
            }.ToJsonString();
            var message = new JsonObject
            {
                ["id"] = id,
                ["op"] = "event.waterfall",
                ["payload"] = payload,
            }.ToJsonString();
            await DispatchToGuestAsync(message, id, pending, CancellationToken.None).ConfigureAwait(false);
            var response = await AwaitResponseAsync(pending, id, CancellationToken.None).ConfigureAwait(false);
            using var document = JsonDocument.Parse(response);
            var root = document.RootElement;
            if (!root.TryGetProperty("ok", out var ok) || !ok.GetBoolean())
                throw new InvalidOperationException(root.TryGetProperty("error", out var error)
                    ? error.GetString() ?? "TypeScript event handler failed"
                    : "TypeScript event handler failed");
            if (root.TryGetProperty("result", out var result)
                && result.ValueKind is not (JsonValueKind.Null or JsonValueKind.Undefined))
            return ConvertWaterfallResult(eventName, result, slot.NextResult, notification);
            return slot.NextResult;
        }
        catch (Exception error)
        {
            _context.LoggerFor("plugin-ts").Warn("%s",
                $"TypeScript plugin {_package} event {eventName} delivery failed: {error.Message}");
            return null;
        }
        finally
        {
            _waterfallNext.TryRemove(id, out _);
        }
    }

    private string InvokeEventNext(string payloadJson)
    {
        using var document = JsonDocument.Parse(payloadJson);
        var id = document.RootElement.TryGetProperty("id", out var idProperty) ? idProperty.GetString() : null;
        if (id is null || !_waterfallNext.TryGetValue(id, out var slot))
            return ErrorJson("no pending waterfall event for next()");
        try
        {
            var value = slot.Next().GetAwaiter().GetResult();
            slot.NextResult = value;
            var serialized = SerializeWaterfallValue(slot.EventName, value);
            return new JsonObject { ["ok"] = true, ["value"] = serialized }.ToJsonString();
        }
        catch (Exception error)
        {
            return ErrorJson(error.Message);
        }
    }

    internal static JsonNode? SerializeWaterfallValue(string eventName, object? value)
    {
        if (value is null)
            return null;
        var typeName = value.GetType().FullName;
        switch (eventName)
        {
            case "agent/pre-step":
                if (typeName == "Dsh.Agent.PreStepDecision+Reject")
                    return new JsonObject { ["kind"] = "reject" };
                if (typeName == "Dsh.Agent.PreStepDecision+Enter")
                {
                    var type = value.GetType();
                    var messages = type.GetProperty("Messages")?.GetValue(value);
                    var starts = type.GetProperty("StartsRequestSeries")?.GetValue(value);
                    return new JsonObject
                    {
                        ["kind"] = "enter",
                        ["messages"] = EventValue(messages, [], 0),
                        ["startsRequestSeries"] = starts is bool flag && flag,
                    };
                }
                break;
            case "tools/pre-execute":
                if (typeName == "Dsh.Agent.PreToolDecision+Allow")
                    return new JsonObject { ["kind"] = "allow" };
                if (typeName == "Dsh.Agent.PreToolDecision+Deny")
                    return new JsonObject
                    {
                        ["kind"] = "deny",
                        ["reason"] = value.GetType().GetProperty("Reason")?.GetValue(value) as string,
                    };
                if (typeName == "Dsh.Agent.PreToolDecision+Ask")
                    return new JsonObject
                    {
                        ["kind"] = "ask",
                        ["reason"] = value.GetType().GetProperty("Reason")?.GetValue(value) as string,
                    };
                break;
            case "tools/post-execute":
                if (typeName == "Dsh.Agent.PostToolDecision+Accept")
                {
                    var type = value.GetType();
                    var result = new JsonObject { ["kind"] = "accept" };
                    AddIfPresent(result, "content", type.GetProperty("Content")?.GetValue(value));
                    AddIfPresent(result, "value", type.GetProperty("Value")?.GetValue(value));
                    AddIfPresent(result, "additionalContexts", type.GetProperty("AdditionalContexts")?.GetValue(value));
                    return result;
                }
                if (typeName == "Dsh.Agent.PostToolDecision+Block")
                {
                    var type = value.GetType();
                    var result = new JsonObject { ["kind"] = "block" };
                    AddIfPresent(result, "feedback", type.GetProperty("Feedback")?.GetValue(value));
                    AddIfPresent(result, "additionalContexts", type.GetProperty("AdditionalContexts")?.GetValue(value));
                    return result;
                }
                break;
            case "agent/request":
                if (typeName == "Dsh.Llm.LlmCallConfig")
                {
                    var type = value.GetType();
                    var result = new JsonObject
                    {
                        ["provider"] = type.GetProperty("Provider")?.GetValue(value) as string,
                        ["model"] = type.GetProperty("Model")?.GetValue(value) as string,
                    };
                    AddIfPresent(result, "reasoningEffort", type.GetProperty("ReasoningEffort")?.GetValue(value));
                    AddIfPresent(result, "temperature", type.GetProperty("Temperature")?.GetValue(value));
                    AddIfPresent(result, "maxTokens", type.GetProperty("MaxTokens")?.GetValue(value));
                    AddIfPresent(result, "stop", type.GetProperty("Stop")?.GetValue(value));
                    return result;
                }
                break;
        }
        return EventValue(value, [], 0);
    }

    private static void AddIfPresent(JsonObject target, string key, object? value)
    {
        if (value is null || value is JsonElement { ValueKind: JsonValueKind.Undefined or JsonValueKind.Null })
            return;
        target[key] = EventValue(value, [], 0);
    }

    internal static object? ConvertWaterfallResult(string eventName, JsonElement result, object? nextResult,
        object notification)
    {
        return eventName switch
        {
            "agent/pre-step" => ConvertPreStepDecision(result, notification),
            "agent/request" => ConvertLlmCallConfig(result, nextResult),
            "agent/request-error" => ConvertRequestErrorAction(result),
            "system-prompt/assemble" => ConvertPromptAssembly(result, notification),
            "tools/pre-execute" => ConvertPreToolDecision(result),
            "tools/post-execute" => ConvertPostToolDecision(result),
            _ => nextResult,
        };
    }

    private static object? ConvertRequestErrorAction(JsonElement result)
    {
        if (result.ValueKind == JsonValueKind.Object
            && result.TryGetProperty("kind", out var kindProperty)
            && string.Equals(kindProperty.GetString(), "retry", StringComparison.Ordinal))
        {
            var retryType = FindLoadedType("Dsh.Agent.RequestErrorAction+Retry")
                ?? throw new RuntimeException("PLUGIN_TS_SERVICE_INCOMPATIBLE", "RequestErrorAction.Retry type was not found.");
            return Activator.CreateInstance(retryType);
        }
        return null;
    }

    private static object? ConvertPromptAssembly(JsonElement result, object notification)
    {
        if (result.ValueKind is not JsonValueKind.Object)
            return null;
        var assemblyType = FindLoadedType("Dsh.Agent.PromptAssembly")
            ?? (notification.GetType().GetProperty("Assembly")?.PropertyType)
            ?? throw new RuntimeException("PLUGIN_TS_SERVICE_INCOMPATIBLE", "PromptAssembly type was not found.");
        var method = FindDshJsonDeserialize(assemblyType);
        return method.Invoke(null, [result]);
    }

    private static object? ConvertLlmCallConfig(JsonElement result, object? nextResult)
    {
        var configType = FindLoadedType("Dsh.Llm.LlmCallConfig")
            ?? throw new RuntimeException("PLUGIN_TS_SERVICE_INCOMPATIBLE", "LlmCallConfig type was not found.");
        var merged = new JsonObject();
        if (nextResult is { } fallback
            && SerializeWaterfallValue("agent/request", fallback) is JsonObject fallbackObject)
        {
            foreach (var property in fallbackObject)
            {
                if (property.Value is not null)
                    merged[property.Key] = property.Value.DeepClone();
            }
        }
        if (result.ValueKind == JsonValueKind.Object)
        {
            foreach (var property in result.EnumerateObject())
            {
                if (property.Value.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null)
                    continue;
                merged[property.Name] = JsonNode.Parse(property.Value.GetRawText());
            }
        }
        using var document = JsonDocument.Parse(merged.ToJsonString());
        var deserialize = FindDshJsonDeserialize(configType);
        return deserialize.Invoke(null, [document.RootElement.Clone()]);
    }

    private static object ConvertPreToolDecision(JsonElement result)
    {
        var kind = result.ValueKind == JsonValueKind.Object
            && result.TryGetProperty("kind", out var kindProperty)
                ? kindProperty.GetString()
                : null;
        var reason = result.ValueKind == JsonValueKind.Object
            && result.TryGetProperty("reason", out var reasonProperty)
            && reasonProperty.ValueKind == JsonValueKind.String
                ? reasonProperty.GetString()
                : null;
        return new Dictionary<string, object?>
        {
            ["kind"] = kind ?? "allow",
            ["reason"] = reason,
        };
    }

    private static object? ConvertPreStepDecision(JsonElement result, object notification)
    {
        var decisionType = FindLoadedType("Dsh.Agent.PreStepDecision")
            ?? throw new RuntimeException("PLUGIN_TS_SERVICE_INCOMPATIBLE", "PreStepDecision type was not found.");
        var kind = result.ValueKind == JsonValueKind.Object
            && result.TryGetProperty("kind", out var kindProperty)
                ? kindProperty.GetString()
                : null;
        if (string.Equals(kind, "reject", StringComparison.Ordinal))
            return Activator.CreateInstance(decisionType.GetNestedType("Reject")!);
        if (!string.Equals(kind, "enter", StringComparison.Ordinal))
            return null;
        object? messages = null;
        if (result.TryGetProperty("messages", out var messagesProperty)
            && messagesProperty.ValueKind == JsonValueKind.Array)
            messages = ConvertUserMessages(messagesProperty);
        messages ??= OriginalPreStepMessages(notification);
        var starts = result.TryGetProperty("startsRequestSeries", out var startsProperty)
            && startsProperty.ValueKind == JsonValueKind.True;
        var enterType = decisionType.GetNestedType("Enter")!;
        var constructor = enterType.GetConstructors().Single(candidate => candidate.GetParameters().Length == 2);
        return constructor.Invoke([messages, starts]);
    }

    private static object? OriginalPreStepMessages(object notification)
    {
        var payload = notification.GetType().GetProperty("Payload")?.GetValue(notification);
        return payload?.GetType().GetProperty("Messages")?.GetValue(payload);
    }

    private static object? ConvertPostToolDecision(JsonElement result)
    {
        var decisionType = FindLoadedType("Dsh.Agent.PostToolDecision")
            ?? throw new RuntimeException("PLUGIN_TS_SERVICE_INCOMPATIBLE", "PostToolDecision type was not found.");
        var kind = result.ValueKind == JsonValueKind.Object
            && result.TryGetProperty("kind", out var kindProperty)
                ? kindProperty.GetString()
                : null;
        var additionalContexts = result.ValueKind == JsonValueKind.Object
            && result.TryGetProperty("additionalContexts", out var contextsProperty)
            && contextsProperty.ValueKind == JsonValueKind.Array
                ? ConvertUserMessages(contextsProperty)
                : null;
        if (string.Equals(kind, "block", StringComparison.Ordinal))
        {
            var feedback = result.TryGetProperty("feedback", out var feedbackProperty)
                && feedbackProperty.ValueKind == JsonValueKind.Array
                    ? ConvertContentBlocks(feedbackProperty)
                    : ConvertContentBlocks(default);
            var blockType = decisionType.GetNestedType("Block")!;
            var blockConstructor = blockType.GetConstructors().Single(candidate => candidate.GetParameters().Length == 2);
            return blockConstructor.Invoke([feedback, additionalContexts]);
        }
        object? content = null;
        if (result.ValueKind == JsonValueKind.Object
            && result.TryGetProperty("content", out var contentProperty)
            && contentProperty.ValueKind == JsonValueKind.Array)
            content = ConvertContentBlocks(contentProperty);
        JsonElement? value = null;
        if (result.ValueKind == JsonValueKind.Object
            && result.TryGetProperty("value", out var valueProperty)
            && valueProperty.ValueKind is not (JsonValueKind.Null or JsonValueKind.Undefined))
            value = valueProperty.Clone();
        var acceptType = decisionType.GetNestedType("Accept")!;
        var acceptConstructor = acceptType.GetConstructors().Single(candidate => candidate.GetParameters().Length == 3);
        return acceptConstructor.Invoke([content, value, additionalContexts]);
    }

    private static object? ConvertUserMessages(JsonElement array)
    {
        if (array.ValueKind != JsonValueKind.Array)
            return null;
        var messageType = FindLoadedType("Dsh.Llm.Message")
            ?? throw new RuntimeException("PLUGIN_TS_SERVICE_INCOMPATIBLE", "Message type was not found.");
        var userMessageType = FindLoadedType("Dsh.Llm.UserMessage")
            ?? throw new RuntimeException("PLUGIN_TS_SERVICE_INCOMPATIBLE", "UserMessage type was not found.");
        var deserialize = FindDshJsonDeserialize(messageType);
        var listType = typeof(List<>).MakeGenericType(userMessageType);
        var list = (IList)Activator.CreateInstance(listType)!;
        foreach (var element in array.EnumerateArray())
        {
            var message = deserialize.Invoke(null, [element])
                ?? throw new InvalidOperationException("TypeScript event message entry could not be decoded.");
            if (!userMessageType.IsInstanceOfType(message))
                throw new InvalidOperationException("TypeScript event message entry is not a user message.");
            list.Add(message);
        }
        return list;
    }

    private static object ConvertContentBlocks(JsonElement array)
    {
        var blockType = FindLoadedType("Dsh.Llm.ContentBlock")
            ?? throw new RuntimeException("PLUGIN_TS_SERVICE_INCOMPATIBLE", "ContentBlock type was not found.");
        var listType = typeof(List<>).MakeGenericType(blockType);
        if (array.ValueKind != JsonValueKind.Array)
            return Activator.CreateInstance(listType)!;
        var deserialize = FindDshJsonDeserialize(listType);
        return deserialize.Invoke(null, [array]) ?? Activator.CreateInstance(listType)!;
    }

    private static MethodInfo FindDshJsonDeserialize(Type valueType)
    {
        var jsonType = FindLoadedType("Dsh.Llm.DshJson")
            ?? throw new RuntimeException("PLUGIN_TS_SERVICE_INCOMPATIBLE", "DshJson type was not found.");
        var method = jsonType.GetMethods(BindingFlags.Public | BindingFlags.Static)
            .Single(candidate => candidate.Name == "Deserialize"
                && candidate.IsGenericMethodDefinition
                && candidate.GetParameters().Length == 1
                && candidate.GetParameters()[0].ParameterType == typeof(JsonElement));
        return method.MakeGenericMethod(valueType);
    }

    private static Type? FindLoadedType(string fullName)
    {
        foreach (var assembly in AppDomain.CurrentDomain.GetAssemblies())
        {
            var type = assembly.GetType(fullName, throwOnError: false);
            if (type is not null)
                return type;
        }
        return null;
    }

    internal static Type? ResolveEventType(string eventName)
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

    internal static JsonArray EventArguments(string eventName, Type notificationType, object notification)
    {
        var args = new JsonArray();
        var constructor = notificationType.GetConstructors()
            .OrderByDescending(candidate => candidate.GetParameters().Length)
            .FirstOrDefault();
        if (constructor is null)
            return args;
        var properties = notificationType.GetProperties(BindingFlags.Public | BindingFlags.Instance);
        if (eventName.StartsWith("agent/", StringComparison.Ordinal)
            && eventName is not ("agent/pre-step" or "agent/request" or "agent/request-error" or "agent/turn-stopping"))
        {
            var payload = new JsonObject();
            foreach (var parameter in constructor.GetParameters())
            {
                var property = properties.FirstOrDefault(candidate =>
                    string.Equals(candidate.Name, parameter.Name, StringComparison.OrdinalIgnoreCase));
                object? value = null;
                try { value = property?.GetValue(notification); }
                catch (Exception) { }
                payload[ToCamelCase(parameter.Name ?? "")] = EventValue(value, [], 0);
            }
            args.Add(payload);
            return args;
        }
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
        {
            var field = enumValue.GetType().GetField(enumValue.ToString());
            if (field?.GetCustomAttribute<JsonStringEnumMemberNameAttribute>() is { } memberName)
                return JsonValue.Create(memberName.Name);
            return JsonValue.Create(JsonNamingPolicy.CamelCase.ConvertName(enumValue.ToString()));
        }
        if (value is byte or sbyte or short or ushort or int or uint or long or ulong or float or double or decimal)
            return JsonSerializer.SerializeToNode(value);
        if (value is Type type)
            return JsonValue.Create(type.FullName);
        if (value is CancellationToken or Delegate or Stream)
            return null;
        if (depth >= MaximumEventProjectionDepth)
            return null;
        var valueType = value.GetType();
        if (valueType.IsValueType && valueType.Namespace?.StartsWith("Dsh.", StringComparison.Ordinal) == true)
        {
            var valueProperty = valueType.GetProperty("Value", BindingFlags.Public | BindingFlags.Instance);
            if (valueProperty is not null && valueProperty.PropertyType == typeof(string))
                return EventValue(valueProperty.GetValue(value), visited, depth + 1);
        }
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

    private sealed class WaterfallSlot(string eventName, Func<ValueTask<object?>> next)
    {
        public string EventName { get; } = eventName;
        public Func<ValueTask<object?>> Next { get; } = next;
        public object? NextResult { get; set; }
    }

    private async ValueTask<JsonElement> ExecuteToolAsync(string name, JsonElement arguments,
        JsonElement? execution, CancellationToken cancellationToken)
    {
        var callId = execution is { } context
            && context.TryGetProperty("callId", out var callProperty)
            && callProperty.ValueKind == JsonValueKind.String
                ? callProperty.GetString() ?? NextId("tool")
                : NextId("tool");
        var payload = new JsonObject
        {
            ["callId"] = callId,
            ["name"] = name,
            ["arguments"] = JsonNode.Parse(arguments.GetRawText()),
        };
        if (execution is { } hostContext)
            payload["execution"] = JsonNode.Parse(hostContext.GetRawText());
        using var watcherCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        _ = WatchToolCancellationAsync(callId, watcherCts.Token, cancellationToken);
        try
        {
            var response = await SendRequestAsync(ToolExecuteOperation, payload.ToJsonString(), cancellationToken)
                .ConfigureAwait(false);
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
        finally
        {
            watcherCts.Cancel();
        }
    }

    private async Task WatchToolCancellationAsync(string callId, CancellationToken watcherToken,
        CancellationToken executionToken)
    {
        try
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, watcherToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            if (executionToken.IsCancellationRequested)
                CancelGuestTool(callId);
        }
    }

    private void CancelGuestTool(string callId)
    {
        try
        {
            var payload = new JsonObject { ["callId"] = callId }.ToJsonString();
            SendRequestAsync(ToolCancelOperation, payload, CancellationToken.None)
                .ContinueWith(static task => _ = task.Exception,
                    CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);
        }
        catch (Exception)
        {
        }
    }

    private JsonElement CallGuestOperation(string operation, JsonObject payload)
        => SendGuestOperationAsync(operation, payload, CancellationToken.None).GetAwaiter().GetResult();

    private JsonElement? PresentationMeta(string name, JsonElement arguments, JsonElement value)
    {
        try
        {
            var result = CallGuestOperation(ToolPresentationMetaOperation, new JsonObject
            {
                ["name"] = name,
                ["arguments"] = JsonNode.Parse(arguments.GetRawText()),
                ["value"] = JsonNode.Parse(value.GetRawText()),
            });
            return result.ValueKind == JsonValueKind.Undefined ? null : result.Clone();
        }
        catch (Exception error)
        {
            _context.LoggerFor("plugin-ts").Warn("%s",
                $"TypeScript plugin {_package} tool presentation meta failed for {name}: {error.Message}");
            return null;
        }
    }

    private bool IsConcurrencySafe(string name, JsonElement arguments)
    {
        try
        {
            var result = CallGuestOperation(ToolConcurrencySafeOperation, new JsonObject
            {
                ["name"] = name,
                ["arguments"] = JsonNode.Parse(arguments.GetRawText()),
            });
            return result.ValueKind == JsonValueKind.True;
        }
        catch (Exception error)
        {
            _context.LoggerFor("plugin-ts").Warn("%s",
                $"TypeScript plugin {_package} tool concurrency check failed for {name}: {error.Message}");
            return false;
        }
    }

    private string? FinalizeContent(string name, JsonElement execution, JsonElement result)
    {
        var value = CallGuestOperation(ToolFinalizeOperation, new JsonObject
        {
            ["name"] = name,
            ["execution"] = JsonNode.Parse(execution.GetRawText()),
            ["result"] = JsonNode.Parse(result.GetRawText()),
        });
        return value.ValueKind == JsonValueKind.Undefined ? null : value.GetRawText();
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
                if (Volatile.Read(ref _dispatch) is not { } dispatch)
                    return "";
                if (_runtime is { } runtime)
                {
                    if (runtime.State != SharpTSHostedRuntimeState.Running)
                        return "";
                    return runtime.Invoke(() => dispatch(message))?.ToString() ?? "";
                }
                return dispatch(message)?.ToString() ?? "";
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
            _remoteEvents?.Dispose();
            _remoteEvents = null;
            _settingsChangedSubscription?.Invoke();
            _settingsChangedSubscription = null;
            _dispatcher.Dispose();
            _runtime = null;
            Volatile.Write(ref _dispatch, null);
        }
    }

    public async ValueTask DisposeAsync() => await StopAsync().ConfigureAwait(false);

    private async Task<string> DispatchRemoteEventAsync(string eventName, string payloadJson)
    {
        using var document = JsonDocument.Parse(payloadJson);
        var root = document.RootElement;
        var mainEventId = root.TryGetProperty("eventId", out var idProperty) ? idProperty.GetString() : null;
        var args = root.TryGetProperty("args", out var argsProperty) ? argsProperty.Clone() : default;
        var localId = NextId("eventw");
        var slot = new WaterfallSlot(eventName, () =>
        {
            if (mainEventId is null)
                return ValueTask.FromResult<object?>(null);
            var response = ForwardHostCall("events.next", new JsonObject { ["id"] = mainEventId }.ToJsonString());
            using var nextDocument = JsonDocument.Parse(response);
            var nextRoot = nextDocument.RootElement;
            if (!nextRoot.TryGetProperty("ok", out var ok) || !ok.GetBoolean())
                throw new InvalidOperationException(nextRoot.TryGetProperty("error", out var error)
                    ? error.GetString() ?? "event next failed"
                    : "event next failed");
            if (!nextRoot.TryGetProperty("value", out var value) || value.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
                return ValueTask.FromResult<object?>(null);
            return ValueTask.FromResult<object?>(JsonNode.Parse(value.GetRawText()));
        });
        _waterfallNext[localId] = slot;
        var pending = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pending[localId] = pending;
        try
        {
            var guestPayload = new JsonObject
            {
                ["event"] = eventName,
                ["args"] = args.ValueKind is JsonValueKind.Undefined ? new JsonArray() : JsonNode.Parse(args.GetRawText()),
            }.ToJsonString();
            var message = new JsonObject
            {
                ["id"] = localId,
                ["op"] = "event.waterfall",
                ["payload"] = guestPayload,
            }.ToJsonString();
            await DispatchToGuestAsync(message, localId, pending, CancellationToken.None).ConfigureAwait(false);
            return await AwaitResponseAsync(pending, localId, CancellationToken.None).ConfigureAwait(false);
        }
        finally
        {
            _pending.TryRemove(localId, out _);
            _waterfallNext.TryRemove(localId, out _);
        }
    }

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

    private async ValueTask HandleHostSettingsChangedAsync(PluginHostSettingsChangedNotification notification)
    {
        if (!string.Equals(notification.Package, _package, StringComparison.Ordinal))
            return;
        if (_runtime is not { State: SharpTSHostedRuntimeState.Running } || Volatile.Read(ref _dispatch) is null)
            return;
        try
        {
            var payload = new JsonObject
            {
                ["ns"] = notification.Namespace,
                ["revision"] = notification.Revision,
                ["valueJson"] = notification.ValueJson,
            }.ToJsonString();
            await SendRequestAsync(SettingsChangedOperation, payload, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception error)
        {
            _context.LoggerFor("plugin-ts").Warn("%s",
                $"TypeScript plugin {_package} settings change notification failed: {error.Message}");
        }
    }

    private static string ErrorJson(string message, string? code = null)
    {
        var error = new JsonObject { ["ok"] = false, ["error"] = message };
        if (!string.IsNullOrEmpty(code))
            error["code"] = code;
        return error.ToJsonString();
    }

    private RuntimeException MissingService(string service)
    {
        if (_context.GetProp("harnessOptions") is null && _context.GetProp("dshHomePath") is null)
            return new RuntimeException("PLUGIN_TS_SERVICE_MISSING",
                $"TypeScript plugin {_package} uses the {service} service, which is unavailable in the sandbox worker; set plugins.\"{_package}\".execution: host to run it in the host process.");
        return new RuntimeException("PLUGIN_TS_SERVICE_MISSING",
            $"TypeScript plugin {_package} requires the {service} service.");
    }

    private sealed class TypeScriptErrorSink(Action<SharpTSHostedError> report) : ISharpTSHostedErrorSink
    {
        public void Report(SharpTSHostedError error) => report(error);
    }

    private sealed class TypeScriptHostLifetime(Action<int> requestExit) : ISharpTSHostLifetime
    {
        public void RequestExit(int exitCode) => requestExit(exitCode);
    }
}
