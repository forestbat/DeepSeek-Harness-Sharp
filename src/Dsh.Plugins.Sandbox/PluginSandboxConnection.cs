using System.Collections.Concurrent;
using System.Linq.Expressions;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization.Metadata;
using Dsh.Core;
using Dsh.Llm;
using Dsh.Plugins;
using Dsh.Runtime;
using Dsh.Sandbox;
using Dsh.Safety;
using Dsh.Transport;
using Dsh.Agent;
using StreamJsonRpc;
using StreamJsonRpc.Protocol;

namespace Dsh.Plugins.Sandbox;

/** Broker checks are per plugin; plugins sharing this process are co-trusted. */
internal sealed class PluginSandboxConnection : IAsyncDisposable
{
    private readonly PluginSandboxSupervisor _owner;
    private readonly PluginSandboxSupervisor.Domain _domain;
    private readonly Lock _sync = new();
    private readonly CancellationTokenSource _lifetime = new();
    private readonly SemaphoreSlim _inbound = new(PluginSandboxMethods.MaximumPendingRequests);
    private readonly SemaphoreSlim _outbound = new(PluginSandboxMethods.MaximumPendingRequests);
    private readonly Dictionary<(string Package, int Tool), IDisposable> _tools = [];
    private readonly Dictionary<(string Package, int Handle), IDisposable> _eventSubscriptions = [];
    private readonly Dictionary<(string Package, int Handle), IDisposable> _commandRegistrations = [];
    private readonly Dictionary<(string Package, int Handle), IDisposable> _llmAdapters = [];
    private readonly ConcurrentDictionary<string, EventSlot> _eventSlots = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, Invocation> _invocations = new(StringComparer.Ordinal);
    private int _nextEventHandle;
    private int _nextServiceHandle;
    private OwnedProcess? _process;
    private Task<OwnedProcess>? _launching;
    private JsonRpcChannel? _peer;
    private Task? _stderr;
    private Task? _cleanup;
    private int _aborted;
    private string? _startupDiagnostic;
    private const string StartupCancelledMessage = "The sandbox worker startup was cancelled.";

    private sealed class Invocation(PluginSandboxSupervisor.Binding binding, ToolRunContext? execution,
        CancellationTokenSource cancellation) : IDisposable
    {
        internal PluginSandboxSupervisor.Binding Binding { get; } = binding;
        internal ToolRunContext? Execution { get; } = execution;
        internal CancellationTokenSource Cancellation { get; } = cancellation;
        public void Dispose()
        {
            Cancellation.Cancel();
            Cancellation.Dispose();
        }
    }

    private PluginSandboxConnection(PluginSandboxSupervisor owner, PluginSandboxSupervisor.Domain domain)
        => (_owner, _domain) = (owner, domain);

    internal static async Task<PluginSandboxConnection> StartAsync(PluginSandboxSupervisor owner,
        PluginSandboxSupervisor.Domain domain, CancellationToken cancellationToken)
    {
        var connection = new PluginSandboxConnection(owner, domain);
        domain.Connection = connection;
        using var startup = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, connection._lifetime.Token);
        try
        {
            startup.CancelAfter(PluginSandboxLaunch.StartupBudget);
            var code = domain.Runtime.Append(domain.Directory).ToArray();
            var options = PluginSandboxLaunch.Options(code);
            var launching = connection._launching = Task.Run(() => SandboxedProcess.StartAsync(options, connection._lifetime.Token), CancellationToken.None);
            connection._process = await launching.WaitAsync(startup.Token).ConfigureAwait(false);
            var stream = new StandardIoDuplexStream(connection._process.StandardOutput,
                connection._process.StandardInput, ownsStreams: false);
            var channel = JsonRpcChannel.ServeMethods(stream, PluginSandboxWire.Formatter(), connection.Methods());
            connection._peer = channel;
            _ = connection.ObserveClosedAsync(channel);
            connection._stderr = connection.DrainStderrAsync();
            _ = connection.ObserveExitAsync();
            var ready = await channel.InvokeAsync<PluginSandboxReady>(PluginSandboxMethods.Ready, startup.Token, new PluginSandboxAck()).ConfigureAwait(false);
            if (ready is null || ready.Version != PluginSandboxMethods.Version || ready.Pid <= 0)
                throw new IOException("The isolated worker returned an incompatible handshake.");
            return connection;
        }
        catch (Exception error)
        {
            connection.Abort();
            try { await connection.DisposeAsync().ConfigureAwait(false); }
            catch (Exception cleanupError)
            {
                if (error is OperationCanceledException cancellation)
                    throw new OperationCanceledException(StartupCancelledMessage, new AggregateException(error, cleanupError), cancellation.CancellationToken);
                throw new AggregateException("The isolated worker startup and cleanup failed.", error, cleanupError);
            }
            if (error is OperationCanceledException cancelled)
                throw new OperationCanceledException(StartupCancelledMessage, cancelled, cancelled.CancellationToken);
            throw new IOException($"The isolated worker could not start: {connection._startupDiagnostic ?? error.Message}", error);
        }
    }

    private async Task ObserveClosedAsync(JsonRpcChannel channel)
    {
        try
        {
            await channel.Completion.ConfigureAwait(false);
        }
        catch (Exception)
        {
            // 断连本身由 Fault 统一收口, 这里只负责让 Fault 被触发一次。
        }
        Fault("The shared plugin worker connection closed.");
    }

    public async Task<PluginSandboxAck> RegisterToolAsync(PluginSandboxToolRequest request, CancellationToken cancellationToken)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _lifetime.Token);
        await _inbound.WaitAsync(linked.Token).ConfigureAwait(false);
        try
        {
            Register(request);
            return new PluginSandboxAck();
        }
        catch (Exception error)
        {
            throw Failed(error);
        }
        finally { _inbound.Release(); }
    }

    public async Task<PluginSandboxAck> UnregisterToolAsync(PluginSandboxUnregisterTool request, CancellationToken cancellationToken)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _lifetime.Token);
        await _inbound.WaitAsync(linked.Token).ConfigureAwait(false);
        try
        {
            Unregister(request);
            return new PluginSandboxAck();
        }
        catch (Exception error)
        {
            throw Failed(error);
        }
        finally { _inbound.Release(); }
    }

    public async Task<JsonElement> HostCallAsync(PluginSandboxHostCall request, CancellationToken cancellationToken)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _lifetime.Token);
        await _inbound.WaitAsync(linked.Token).ConfigureAwait(false);
        try
        {
            return await CallHostAsync(request, linked.Token).ConfigureAwait(false);
        }
        catch (Exception error)
        {
            throw Failed(error);
        }
        finally { _inbound.Release(); }
    }

    public async Task<PluginSandboxAck> LogAsync(PluginSandboxLog request, CancellationToken cancellationToken)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _lifetime.Token);
        await _inbound.WaitAsync(linked.Token).ConfigureAwait(false);
        try
        {
            Log(request);
            return new PluginSandboxAck();
        }
        catch (Exception error)
        {
            _owner.Diagnostic($"A plugin log was rejected: {error.Message}");
            throw Failed(error);
        }
        finally { _inbound.Release(); }
    }

    private static JsonRpcException Failed(Exception error)
        => error as JsonRpcException ?? new JsonRpcException((int)JsonRpcErrorCode.InternalError, error.Message);

    private PluginSandboxSupervisor.Binding Binding(string package, bool checkAuthority = true)
    {
        if (checkAuthority)
            _owner.CheckAuthority(_domain, package);
        return _domain.Bindings.GetValueOrDefault(package)
            ?? throw new UnauthorizedAccessException("The package is not bound to this worker.");
    }

    private void Register(PluginSandboxToolRequest request)
    {
        var binding = Binding(request.Package);
        lock (_sync)
        {
            if (Volatile.Read(ref _aborted) != 0)
                throw new IOException("The isolated worker is no longer active.");
            if (_tools.Count >= PluginSandboxMethods.MaximumTools
                || _tools.ContainsKey((request.Package, request.ToolId))
                || string.IsNullOrWhiteSpace(request.Name) || request.Parameters.ValueKind != JsonValueKind.Object)
                throw new ArgumentException("The isolated worker tool registration is invalid or exceeds the tool limit.");
            var definition = new PluginToolDefinition(request.Name, request.Description, request.Parameters,
                (arguments, signal) => InvokeAsync(binding, request.ToolId, arguments, null, signal))
            {
                OutputSchema = request.OutputSchema,
                TimeoutMs = request.TimeoutMs,
                AgentId = request.AgentId,
                Render = request.HasRender
                    ? (arguments, value) => ToolCallback(binding, request.ToolId, "render", arguments, value, null, null)
                    : null,
                PresentationMeta = request.HasPresentation
                    ? (arguments, value) =>
                    {
                        var result = ToolCallbackElement(binding, request.ToolId, "presentation", arguments, value, null, null);
                        return result.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined ? null : result;
                    }
                    : null,
                IsConcurrencySafe = request.HasConcurrencySafe
                    ? arguments => ToolCallbackElement(binding, request.ToolId, "concurrency", arguments, default, null, null).GetBoolean()
                    : null,
                FinalizeContent = request.HasFinalizeContent
                    ? (execution, result) =>
                    {
                        var value = ToolCallbackElement(binding, request.ToolId, "finalize", default, default,
                            execution, result);
                        return value.ValueKind == JsonValueKind.String ? value.GetString() : null;
                    }
                    : null,
            };
            var lease = binding.Host.RegisterTool(definition,
                (arguments, execution, signal) => InvokeAsync(binding, request.ToolId, arguments, execution, signal));
            _tools.Add((request.Package, request.ToolId), lease);
        }
    }

    private void Unregister(PluginSandboxUnregisterTool request)
    {
        _ = Binding(request.Package);
        IDisposable? registration;
        lock (_sync) _tools.Remove((request.Package, request.ToolId), out registration);
        registration?.Dispose();
    }

    internal void ReleasePackage(string package)
    {
        IDisposable[] registrations;
        IDisposable[] subscriptions;
        IDisposable[] commands;
        IDisposable[] llmAdapters;
        lock (_sync)
        {
            var keys = _tools.Keys.Where(key => key.Package == package).ToArray();
            registrations = keys.Select(key => _tools[key]).ToArray();
            foreach (var key in keys)
                _tools.Remove(key);
            var eventKeys = _eventSubscriptions.Keys.Where(key => key.Package == package).ToArray();
            subscriptions = eventKeys.Select(key => _eventSubscriptions[key]).ToArray();
            foreach (var key in eventKeys)
                _eventSubscriptions.Remove(key);
            var commandKeys = _commandRegistrations.Keys.Where(key => key.Package == package).ToArray();
            commands = commandKeys.Select(key => _commandRegistrations[key]).ToArray();
            foreach (var key in commandKeys)
                _commandRegistrations.Remove(key);
            var adapterKeys = _llmAdapters.Keys.Where(key => key.Package == package).ToArray();
            llmAdapters = adapterKeys.Select(key => _llmAdapters[key]).ToArray();
            foreach (var key in adapterKeys)
                _llmAdapters.Remove(key);
        }
        foreach (var registration in registrations)
            registration.Dispose();
        foreach (var subscription in subscriptions)
            subscription.Dispose();
        foreach (var command in commands)
            command.Dispose();
        foreach (var adapter in llmAdapters)
            adapter.Dispose();
    }

    private async ValueTask<JsonElement> InvokeAsync(PluginSandboxSupervisor.Binding binding, int tool,
        JsonElement arguments, ToolRunContext? execution, CancellationToken cancellationToken)
    {
        _owner.CheckAuthority(_domain, binding.Package);
        if (binding.Loading)
            throw new IOException("The isolated plugin has not completed initialization.");
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _lifetime.Token);
        var token = Guid.NewGuid().ToString("N");
        using var invocation = new Invocation(binding, execution, linked);
        if (!_invocations.TryAdd(token, invocation))
            throw new IOException("The isolated invocation token could not be allocated.");
        try
        {
            var result = await SendAsync<JsonElement>(PluginSandboxMethods.Invoke,
                new PluginSandboxInvokeRequest(binding.Package, tool, arguments, token,
                    execution is null ? null : PluginCapabilityHost.SerializeExecution(execution)), linked.Token).ConfigureAwait(false);
            _owner.CheckAuthority(_domain, binding.Package);
            return result;
        }
        finally { _invocations.TryRemove(token, out _); }
    }

    private async Task<JsonElement> CallHostAsync(PluginSandboxHostCall request, CancellationToken cancellationToken)
    {
        if (request.Operation == "events.subscribe")
            return SubscribeEvent(Binding(request.Package), request.Arguments);
        if (request.Operation == "events.unsubscribe")
            return UnsubscribeEvent(request.Package, request.Arguments);
        if (request.Operation == "events.next")
            return await NextEventAsync(request.Arguments).ConfigureAwait(false);
        var binding = Binding(request.Package);
        switch (request.Operation)
        {
            case "host.commands.register":
                return RegisterRemoteCommand(binding, request.Arguments);
            case "host.commands.unregister":
                return UnregisterRemoteCommand(request.Package, request.Arguments);
            case "host.llm.providers":
                return RemoteLlmProviders();
            case "host.llm.models":
                return RemoteLlmModels(request.Arguments);
            case "host.llm.resolve":
                return RemoteLlmResolve(request.Arguments);
            case "host.llm.registerAdapter":
                return RegisterRemoteLlmAdapter(binding, request.Arguments);
            case "host.llm.unregisterAdapter":
                return UnregisterRemoteLlmAdapter(request.Package, request.Arguments);
        }
        if (request.Invocation is not { } token)
            return await binding.Host.CallAsync(request.Operation, request.Arguments,
                null, cancellationToken).ConfigureAwait(false);
        if (!_invocations.TryGetValue(token, out var invocation) || !ReferenceEquals(invocation.Binding, binding))
            throw new UnauthorizedAccessException("The invocation token is stale or belongs to another package.");
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, invocation.Cancellation.Token);
        return await binding.Host.CallAsync(request.Operation, request.Arguments,
            invocation.Execution, linked.Token).ConfigureAwait(false);
    }

    private JsonElement RegisterRemoteCommand(PluginSandboxSupervisor.Binding binding, JsonElement arguments)
    {
        var lease = TypeScriptCommands.Register(_owner.Context, arguments, async (name, invocationJson) =>
        {
            var payload = new JsonObject
            {
                ["name"] = name,
                ["invocation"] = JsonNode.Parse(invocationJson),
            }.ToJsonString();
            return await SendAsync<string>(PluginSandboxMethods.Callback,
                new PluginSandboxCallbackRequest(binding.Package, "command.execute", payload),
                CancellationToken.None).ConfigureAwait(false);
        });
        int handle;
        try
        {
            lock (_sync)
            {
                if (Volatile.Read(ref _aborted) != 0)
                    throw new IOException("The isolated worker is no longer active.");
                handle = Interlocked.Increment(ref _nextServiceHandle);
                _commandRegistrations[(binding.Package, handle)] = lease;
            }
        }
        catch
        {
            lease.Dispose();
            throw;
        }
        return JsonSerializer.SerializeToElement(new JsonObject { ["ok"] = true, ["handle"] = handle });
    }

    private JsonElement UnregisterRemoteCommand(string package, JsonElement arguments)
    {
        var handle = arguments.TryGetProperty("handle", out var handleProperty) && handleProperty.TryGetInt32(out var value)
            ? value
            : throw new ArgumentException("host.commands.unregister requires a handle");
        IDisposable? registration;
        lock (_sync)
            registration = _commandRegistrations.Remove((package, handle), out var removed) ? removed : null;
        registration?.Dispose();
        return JsonSerializer.SerializeToElement(new JsonObject { ["ok"] = true });
    }

    private JsonElement RemoteLlmProviders()
    {
        var service = _owner.Context.Get<LlmRuntime>(LlmRuntime.ServiceName, false)
            ?? throw new InvalidOperationException("the llm service is not registered");
        return JsonSerializer.SerializeToElement(new JsonObject
        {
            ["ok"] = true,
            ["providers"] = TypeScriptPluginRuntime.SerializeHostValue(service.ListProviders()),
        });
    }

    private JsonElement RemoteLlmModels(JsonElement arguments)
    {
        var provider = arguments.TryGetProperty("provider", out var providerProperty)
            ? providerProperty.GetString()
            : null;
        if (string.IsNullOrWhiteSpace(provider))
            throw new ArgumentException("llm.models requires a provider");
        var sessionId = arguments.TryGetProperty("sessionId", out var sessionProperty)
            ? sessionProperty.GetString()
            : null;
        var service = _owner.Context.Get<LlmRuntime>(LlmRuntime.ServiceName, false)
            ?? throw new InvalidOperationException("the llm service is not registered");
        return JsonSerializer.SerializeToElement(new JsonObject
        {
            ["ok"] = true,
            ["models"] = TypeScriptPluginRuntime.SerializeHostValue(service.ListModels(provider, sessionId)),
        });
    }

    private JsonElement RemoteLlmResolve(JsonElement arguments)
    {
        var provider = arguments.TryGetProperty("provider", out var providerProperty)
            ? providerProperty.GetString()
            : null;
        var model = arguments.TryGetProperty("model", out var modelProperty)
            ? modelProperty.GetString()
            : null;
        if (string.IsNullOrWhiteSpace(provider) || string.IsNullOrWhiteSpace(model))
            throw new ArgumentException("llm.resolve requires provider and model");
        var sessionId = arguments.TryGetProperty("sessionId", out var sessionProperty)
            ? sessionProperty.GetString()
            : null;
        var service = _owner.Context.Get<LlmRuntime>(LlmRuntime.ServiceName, false)
            ?? throw new InvalidOperationException("the llm service is not registered");
        return JsonSerializer.SerializeToElement(new JsonObject
        {
            ["ok"] = true,
            ["info"] = TypeScriptPluginRuntime.SerializeHostValue(service.ResolveModelInfo(provider, model, sessionId)),
        });
    }

    private JsonElement RegisterRemoteLlmAdapter(PluginSandboxSupervisor.Binding binding, JsonElement arguments)
    {
        var lease = TypeScriptLlmRegistration.Register(_owner.Context, arguments,
            async (operation, payload) =>
            {
                var response = await SendAsync<string>(PluginSandboxMethods.Callback,
                    new PluginSandboxCallbackRequest(binding.Package, operation, payload.ToJsonString()),
                    CancellationToken.None).ConfigureAwait(false);
                return TypeScriptLlmRegistration.ParseResponse(response, operation);
            });
        int handle;
        try
        {
            lock (_sync)
            {
                if (Volatile.Read(ref _aborted) != 0)
                    throw new IOException("The isolated worker is no longer active.");
                handle = Interlocked.Increment(ref _nextServiceHandle);
                _llmAdapters[(binding.Package, handle)] = lease;
            }
        }
        catch
        {
            lease.Dispose();
            throw;
        }
        return JsonSerializer.SerializeToElement(new JsonObject { ["ok"] = true, ["handle"] = handle });
    }

    private JsonElement UnregisterRemoteLlmAdapter(string package, JsonElement arguments)
    {
        var handle = arguments.TryGetProperty("handle", out var handleProperty) && handleProperty.TryGetInt32(out var value)
            ? value
            : throw new ArgumentException("host.llm.unregisterAdapter requires a handle");
        IDisposable? registration;
        lock (_sync)
            registration = _llmAdapters.Remove((package, handle), out var removed) ? removed : null;
        registration?.Dispose();
        return JsonSerializer.SerializeToElement(new JsonObject { ["ok"] = true });
    }

    private JsonElement SubscribeEvent(PluginSandboxSupervisor.Binding binding, JsonElement arguments)
    {
        var eventName = arguments.TryGetProperty("event", out var nameProperty) ? nameProperty.GetString() : null;
        if (string.IsNullOrWhiteSpace(eventName))
            throw new ArgumentException("events.subscribe requires an event name");
        var notificationType = TypeScriptPluginRuntime.ResolveEventType(eventName)
            ?? throw new InvalidOperationException($"event type is not available in this host: {eventName}");
        var global = !(arguments.TryGetProperty("global", out var globalProperty)
            && globalProperty.ValueKind == JsonValueKind.False);
        var prepend = arguments.TryGetProperty("prepend", out var prependProperty)
            && prependProperty.ValueKind == JsonValueKind.True;
        var nextType = typeof(Func<ValueTask<object?>>);
        var delegateType = typeof(Func<,,>).MakeGenericType(notificationType, nextType, typeof(ValueTask<object?>));
        var notificationParameter = Expression.Parameter(notificationType, "notification");
        var nextParameter = Expression.Parameter(nextType, "next");
        var handler = typeof(PluginSandboxConnection).GetMethod(nameof(HandleRemoteEventAsync),
            BindingFlags.Instance | BindingFlags.NonPublic)!;
        var body = Expression.Call(Expression.Constant(this), handler,
            Expression.Constant(binding.Package), Expression.Constant(eventName), Expression.Constant(notificationType),
            Expression.Convert(notificationParameter, typeof(object)), nextParameter);
        var compiled = Expression.Lambda(delegateType, body, notificationParameter, nextParameter).Compile();
        var onWaterfall = typeof(Dsh.Runtime.Events.EventContextExtensions)
            .GetMethods(BindingFlags.Public | BindingFlags.Static)
            .Single(method => method.Name == "OnWaterfall" && method.GetParameters().Length == 3)
            .MakeGenericMethod(notificationType);
        var unsubscribe = (Func<bool>)onWaterfall.Invoke(null,
            [_owner.Context, compiled, new EventOptions { Global = global, Prepend = prepend }])!;
        int handle;
        lock (_sync)
        {
            handle = checked(++_nextEventHandle);
            _eventSubscriptions[(binding.Package, handle)] = new ActionDisposable(() => unsubscribe());
        }
        return JsonSerializer.SerializeToElement(new JsonObject { ["ok"] = true, ["handle"] = handle });
    }

    private JsonElement UnsubscribeEvent(string package, JsonElement arguments)
    {
        var handle = arguments.TryGetProperty("handle", out var handleProperty) && handleProperty.TryGetInt32(out var value)
            ? value
            : throw new ArgumentException("events.unsubscribe requires a handle");
        IDisposable? subscription;
        lock (_sync)
            subscription = _eventSubscriptions.Remove((package, handle), out var removed) ? removed : null;
        subscription?.Dispose();
        return JsonSerializer.SerializeToElement(new JsonObject { ["ok"] = true });
    }

    private async ValueTask<JsonElement> NextEventAsync(JsonElement arguments)
    {
        var id = arguments.TryGetProperty("id", out var idProperty) ? idProperty.GetString() : null;
        if (id is null || !_eventSlots.TryGetValue(id, out var slot))
            return JsonSerializer.SerializeToElement(new JsonObject { ["ok"] = false, ["error"] = "no pending event for next()" });
        try
        {
            var value = await slot.Next().ConfigureAwait(false);
            slot.NextResult = value;
            return JsonSerializer.SerializeToElement(new JsonObject
            {
                ["ok"] = true,
                ["value"] = TypeScriptPluginRuntime.SerializeWaterfallValue(slot.EventName, value),
            });
        }
        catch (Exception error)
        {
            return JsonSerializer.SerializeToElement(new JsonObject { ["ok"] = false, ["error"] = error.Message });
        }
    }

    private async ValueTask<object?> HandleRemoteEventAsync(string package, string eventName, Type notificationType,
        object notification, Func<ValueTask<object?>> next)
    {
        var id = $"eventw:{Guid.NewGuid():N}";
        var slot = new EventSlot(eventName, next);
        _eventSlots[id] = slot;
        try
        {
            var args = TypeScriptPluginRuntime.EventArguments(eventName, notificationType, notification);
            var payload = new JsonObject
            {
                ["event"] = eventName,
                ["args"] = args,
                ["eventId"] = id,
            }.ToJsonString();
            var responseJson = await SendAsync<string>(PluginSandboxMethods.Event,
                new PluginSandboxEventRequest(package, eventName, payload), CancellationToken.None).ConfigureAwait(false);
            using var response = JsonDocument.Parse(responseJson);
            var root = response.RootElement;
            if (!root.TryGetProperty("ok", out var ok) || !ok.GetBoolean())
                throw new InvalidOperationException(root.TryGetProperty("error", out var error)
                    ? error.GetString() ?? "TypeScript event handler failed"
                    : "TypeScript event handler failed");
            if (root.TryGetProperty("result", out var result)
                && result.ValueKind is not (JsonValueKind.Null or JsonValueKind.Undefined))
                return TypeScriptPluginRuntime.ConvertWaterfallResult(eventName, result, slot.NextResult, notification);
            return slot.NextResult;
        }
        catch (Exception error)
        {
            _owner.Diagnostic($"TypeScript event {eventName} delivery failed: {error.Message}");
            return null;
        }
        finally
        {
            _eventSlots.TryRemove(id, out _);
        }
    }

    private string? ToolCallback(PluginSandboxSupervisor.Binding binding, int tool, string kind,
        JsonElement arguments, JsonElement value, JsonElement? execution, JsonElement? result)
    {
        var response = ToolCallbackElement(binding, tool, kind, arguments, value, execution, result);
        return response.ValueKind == JsonValueKind.String ? response.GetString() : null;
    }

    private JsonElement ToolCallbackElement(PluginSandboxSupervisor.Binding binding, int tool, string kind,
        JsonElement arguments, JsonElement value, JsonElement? execution, JsonElement? result)
    {
        _owner.CheckAuthority(_domain, binding.Package);
        var request = new PluginSandboxToolCallbackRequest(binding.Package, tool, kind, arguments,
            value.ValueKind is JsonValueKind.Undefined ? null : value,
            execution, result);
        return SendAsync<JsonElement>(PluginSandboxMethods.ToolCallback, request, CancellationToken.None)
            .GetAwaiter().GetResult();
    }

    private void Log(PluginSandboxLog message)
        => Binding(message.Package, checkAuthority: false).Host.Log(message.Level, message.Message);

    /** 四条 broker 方法按线协议名登记, 不为此定义只实现一次的接口。 */
    private (string Method, Delegate Handler)[] Methods() =>
    [
        (PluginSandboxMethods.RegisterTool, (Func<PluginSandboxToolRequest, CancellationToken, Task<PluginSandboxAck>>)RegisterToolAsync),
        (PluginSandboxMethods.UnregisterTool, (Func<PluginSandboxUnregisterTool, CancellationToken, Task<PluginSandboxAck>>)UnregisterToolAsync),
        (PluginSandboxMethods.HostCall, (Func<PluginSandboxHostCall, CancellationToken, Task<JsonElement>>)HostCallAsync),
        (PluginSandboxMethods.Log, (Func<PluginSandboxLog, CancellationToken, Task<PluginSandboxAck>>)LogAsync),
    ];

    /** 单次出向调用: 受 16 并发上限约束, worker 已退役后不再发。 */
    private async Task<T> SendAsync<T>(string method, object request, CancellationToken cancellationToken)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _lifetime.Token);
        await _outbound.WaitAsync(linked.Token).ConfigureAwait(false);
        try
        {
            if (Volatile.Read(ref _aborted) != 0)
                throw new IOException("The isolated worker is no longer available.");
            using var cancellation = cancellationToken.Register(() => Fault("The shared plugin worker operation was cancelled or timed out."));
            return await (_peer ?? throw new IOException("The isolated protocol is unavailable.")).InvokeAsync<T>(method, linked.Token, request).ConfigureAwait(false);
        }
        finally { _outbound.Release(); }
    }

    internal Task<PluginSandboxAck> LoadAsync(PluginSandboxLoadRequest request, CancellationToken cancellationToken)
        => SendAsync<PluginSandboxAck>(PluginSandboxMethods.Load, request, cancellationToken);

    internal Task<PluginSandboxInspection> InspectAsync(PluginSandboxInspectRequest request, CancellationToken cancellationToken)
        => SendAsync<PluginSandboxInspection>(PluginSandboxMethods.Inspect, request, cancellationToken);

    internal Task<PluginSandboxAck> UnloadAsync(PluginSandboxUnloadRequest request, CancellationToken cancellationToken)
        => SendAsync<PluginSandboxAck>(PluginSandboxMethods.Unload, request, cancellationToken);

    private async Task DrainStderrAsync()
    {
        var buffer = new char[1024];
        try
        {
            using var reader = new StreamReader(_process!.StandardError, Encoding.UTF8, leaveOpen: true);
            while (true)
            {
                var count = await reader.ReadAsync(buffer, CancellationToken.None).ConfigureAwait(false);
                if (count == 0)
                    return;
                var text = new string(buffer, 0, count);
                _startupDiagnostic = text;
                _owner.Diagnostic(text);
            }
        }
        catch (Exception) when (_lifetime.IsCancellationRequested) { }
        catch (Exception) { Fault("The shared plugin worker stderr stream failed."); }
    }

    private async Task ObserveExitAsync()
    {
        try
        {
            if (_process is null)
                return;
            await _process.WaitForExitAsync().ConfigureAwait(false);
            Fault("The shared plugin worker exited without replaying any invocation.");
        }
        catch (Exception) { Fault("The shared plugin worker lifetime failed."); }
    }

    private static JsonElement Ack() => JsonSerializer.SerializeToElement(new PluginSandboxAck(), PluginSandboxJsonContext.Default.PluginSandboxAck);

    private void Fault(string reason)
    {
        Abort();
        _owner.Fault(_domain, reason);
    }

    internal void Abort()
    {
        if (Interlocked.Exchange(ref _aborted, 1) == 0)
        {
            _lifetime.Cancel();
            _process?.Kill();
        }
        lock (_sync) _cleanup ??= Task.Run(CleanupAsync);
    }

    internal Task ShutdownAsync()
    {
        Abort();
        lock (_sync) return _cleanup!;
    }

    public ValueTask DisposeAsync()
        => new(ShutdownAsync().WaitAsync(PluginSandboxLaunch.ShutdownBudget));

    private async Task CleanupAsync()
    {
        IDisposable[] registrations;
        IDisposable[] subscriptions;
        lock (_sync)
        {
            registrations = _tools.Values.ToArray();
            _tools.Clear();
            subscriptions = _eventSubscriptions.Values.ToArray();
            _eventSubscriptions.Clear();
        }
        foreach (var registration in registrations)
            registration.Dispose();
        foreach (var subscription in subscriptions)
            subscription.Dispose();
        var peerCleanup = Task.CompletedTask;
        _peer?.Dispose();
        var processCleanup = ReleaseProcessAsync();
        await Task.WhenAll(peerCleanup, processCleanup, _stderr ?? Task.CompletedTask).ConfigureAwait(false);
    }

    private async Task ReleaseProcessAsync()
    {
        var process = _process;
        if (process is null && _launching is not null)
        {
            try { process = await _launching.ConfigureAwait(false); }
            catch (Exception) { return; }
        }
        if (process is not null)
            await process.DisposeAsync().ConfigureAwait(false);
    }

    private sealed class EventSlot(string eventName, Func<ValueTask<object?>> next)
    {
        public string EventName { get; } = eventName;
        public Func<ValueTask<object?>> Next { get; } = next;
        public object? NextResult { get; set; }
    }

    private sealed class ActionDisposable(Action dispose) : IDisposable
    {
        private int _disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
                dispose();
        }
    }
}
