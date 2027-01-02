using System.Text.Json;
using Dsh.Plugins;
using Dsh.Runtime;
using Dsh.Transport;
using static Dsh.Plugins.Sandbox.PluginSandboxWorkerWire;

namespace Dsh.Plugins.Sandbox;

/** Each package has callbacks and broker policy; the shared process is co-trusted. */
internal sealed class PluginSandboxWorkerHost(PluginSandboxWorker.Session session, string package, bool native)
    : IPluginHost, INativePluginHost, IPluginHostFactory, IPluginHostRemoteCalls
{
    private readonly Lock _gate = new();
    private readonly Dictionary<int, Tool> _tools = [];
    private readonly AsyncLocal<PluginSandboxWorker.Invocation?> _current = new();
    private readonly SemaphoreSlim _nativeGate = new(1, 1);
    private int _nextTool;
    private bool _stopped;
    private int _nativeThread;
    private PluginSandboxWorker.Invocation? _nativeInvocation;
    private int _activeCalls;
    private TaskCompletionSource? _drained;
    private Func<string, string, Task<string>>? _eventDispatcher;
    private Func<string, string, Task<string>>? _callbackDispatcher;

    internal CancellationTokenSource Lifetime { get; } = new();

    public IDisposable RegisterEventDispatcher(Func<string, string, Task<string>> dispatch)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_stopped, this);
            _eventDispatcher = dispatch;
        }
        return new ActionDisposable(() =>
        {
            lock (_gate)
                if (ReferenceEquals(_eventDispatcher, dispatch))
                    _eventDispatcher = null;
        });
    }

    public IDisposable RegisterCallbackDispatcher(Func<string, string, Task<string>> dispatch)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_stopped, this);
            _callbackDispatcher = dispatch;
        }
        return new ActionDisposable(() =>
        {
            lock (_gate)
                if (ReferenceEquals(_callbackDispatcher, dispatch))
                    _callbackDispatcher = null;
        });
    }

    internal Task<string> DispatchEventAsync(string eventName, string payloadJson)
    {
        Func<string, string, Task<string>>? dispatcher;
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_stopped, this);
            dispatcher = _eventDispatcher;
        }
        return dispatcher is null
            ? Task.FromException<string>(new InvalidOperationException("The isolated plugin has no event dispatcher."))
            : dispatcher(eventName, payloadJson);
    }

    internal Task<string> DispatchCallbackAsync(string operation, string payloadJson)
    {
        Func<string, string, Task<string>>? dispatcher;
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_stopped, this);
            dispatcher = _callbackDispatcher;
        }
        return dispatcher is null
            ? Task.FromException<string>(new InvalidOperationException("The isolated plugin has no callback dispatcher."))
            : dispatcher(operation, payloadJson);
    }

    public IPluginHost Create(string requestedPackage, Context context)
    {
        if (requestedPackage != package)
            throw new InvalidOperationException("The worker capability host belongs to a different plugin package.");
        return this;
    }

    public IDisposable RegisterTool(PluginToolDefinition definition)
    {
        ArgumentNullException.ThrowIfNull(definition);
        var id = Interlocked.Increment(ref _nextTool);
        if (id <= 0)
            throw new InvalidOperationException("Worker tool identifiers exhausted.");
        Add(id, definition);
        return new Registration(this, id);
    }

    public void RegisterTool(int handle, string name, string description, string parametersJson, Func<string, string?> invoke)
    {
        ArgumentNullException.ThrowIfNull(invoke);
        var schema = Parse(parametersJson);
        Add(handle, new PluginToolDefinition(name, description, schema, (arguments, cancellationToken) =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            var result = invoke(arguments.GetRawText())
                ?? throw new InvalidOperationException("Native plugin tool failed.");
            return ValueTask.FromResult(Parse(result));
        }));
    }

    private void Add(int id, PluginToolDefinition definition)
    {
        ArgumentNullException.ThrowIfNull(definition);
        if (definition.Parameters.ValueKind != JsonValueKind.Object)
            throw new InvalidOperationException("Plugin tool parameters must be a JSON object.");
        var schema = definition.Parameters.Clone();
        var request = new PluginSandboxToolRequest(package, id, definition.Name, definition.Description, schema,
            definition.OutputSchema, definition.TimeoutMs, definition.AgentId,
            definition.Render is not null, definition.PresentationMeta is not null,
            definition.IsConcurrencySafe is not null, definition.FinalizeContent is not null);
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_stopped, this);
            if (_tools.ContainsKey(id))
                throw new InvalidOperationException("Duplicate plugin tool identifier.");
            session.ReserveTool();
            _tools.Add(id, new Tool(definition));
            try
            {
                session.RegisterToolAsync(request, Lifetime.Token).GetAwaiter().GetResult();
            }
            catch
            {
                _tools.Remove(id);
                session.ReleaseTool();
                throw;
            }
        }
    }

    public bool UnregisterTool(int handle)
    {
        lock (_gate)
        {
            if (!_tools.Remove(handle))
                return false;
            session.ReleaseTool();
            session.UnregisterToolAsync(new PluginSandboxUnregisterTool(package, handle), CancellationToken.None)
                .GetAwaiter().GetResult();
            return true;
        }
    }

    public async ValueTask<JsonElement> CallAsync(string operation, JsonElement arguments,
        CancellationToken cancellationToken = default)
    {
        PluginSandboxWorker.Invocation? invocation;
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_stopped, this);
            // The optional native callback inherits only the synchronous invocation's context.
            // Background threads have no active tool execution.
            invocation = native
                ? _nativeThread == Environment.CurrentManagedThreadId ? _nativeInvocation : null
                : _current.Value;
        }
        if (invocation is { Active: false })
            invocation = null;
        using var linked = invocation is null
            ? CancellationTokenSource.CreateLinkedTokenSource(Lifetime.Token, cancellationToken)
            : CancellationTokenSource.CreateLinkedTokenSource(Lifetime.Token, cancellationToken, invocation.Cancellation.Token);
        var request = new PluginSandboxHostCall(package, invocation?.Token, operation, arguments.Clone());
        return await session.HostCallAsync(request, linked.Token).ConfigureAwait(false);
    }

    public string CallHost(string operation, string argumentsJson)
        => CallAsync(operation, Parse(argumentsJson)).AsTask().GetAwaiter().GetResult().GetRawText();

    public void Log(int level, string message)
    {
        lock (_gate)
            ObjectDisposedException.ThrowIf(_stopped, this);
        session.LogAsync(new PluginSandboxLog(package, level, message), Lifetime.Token).GetAwaiter().GetResult();
    }

    internal async Task<JsonElement> InvokeAsync(int id, JsonElement arguments, JsonElement? execution,
        PluginSandboxWorker.Invocation invocation)
    {
        if (native)
            await _nativeGate.WaitAsync(invocation.Cancellation.Token).ConfigureAwait(false);
        var admitted = false;
        try
        {
            Tool tool;
            lock (_gate)
            {
                ObjectDisposedException.ThrowIf(_stopped, this);
                if (!_tools.TryGetValue(id, out tool!))
                    throw new InvalidOperationException("Plugin tool is not registered.");
                _activeCalls++;
                admitted = true;
                if (native)
                {
                    _nativeThread = Environment.CurrentManagedThreadId;
                    _nativeInvocation = invocation;
                }
            }
            _current.Value = invocation;
            try
            {
                invocation.Cancellation.Token.ThrowIfCancellationRequested();
                var result = execution is { } context && tool.Definition.ExecuteWithContext is { } withContext
                    ? await withContext(arguments, context, invocation.Cancellation.Token).ConfigureAwait(false)
                    : await tool.Definition.Execute(arguments, invocation.Cancellation.Token).ConfigureAwait(false);
                invocation.Cancellation.Token.ThrowIfCancellationRequested();
                return result.Clone();
            }
            finally
            {
                _current.Value = null;
                lock (_gate)
                {
                    _nativeThread = 0;
                    _nativeInvocation = null;
                }
            }
        }
        finally
        {
            lock (_gate)
                if (admitted && --_activeCalls == 0)
                    _drained?.TrySetResult();
            if (native)
                _nativeGate.Release();
        }
    }

    internal async ValueTask<JsonElement> InvokeToolCallbackAsync(PluginSandboxToolCallbackRequest request)
    {
        Tool tool;
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_stopped, this);
            if (!_tools.TryGetValue(request.ToolId, out tool!))
                throw new InvalidOperationException("Plugin tool is not registered.");
        }
        var definition = tool.Definition;
        return request.Kind switch
        {
            "render" => JsonSerializer.SerializeToElement(definition.Render?.Invoke(request.Arguments, request.Value ?? default)),
            "presentation" => definition.PresentationMeta?.Invoke(request.Arguments, request.Value ?? default) is { ValueKind: not JsonValueKind.Undefined } presentation
                ? presentation
                : JsonSerializer.SerializeToElement<object?>(null),
            "concurrency" => JsonSerializer.SerializeToElement(definition.IsConcurrencySafe?.Invoke(request.Arguments) ?? false),
            "finalize" => JsonSerializer.SerializeToElement(definition.FinalizeContent?.Invoke(
                request.Execution ?? default, request.Result ?? default)),
            _ => throw new InvalidOperationException($"unknown tool callback: {request.Kind}"),
        };
    }

    internal void Stop()
    {
        lock (_gate)
            _stopped = true;
        Lifetime.Cancel();
    }

    internal Task StopAsync()
    {
        Stop();
        lock (_gate)
            return _activeCalls == 0 ? Task.CompletedTask
                : (_drained ??= new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)).Task;
    }

    internal void ReleaseTools()
    {
        KeyValuePair<int, Tool>[] tools;
        lock (_gate)
        {
            tools = [.. _tools];
            _tools.Clear();
        }
        foreach (var (id, _) in tools)
        {
            session.ReleaseTool();
            session.UnregisterToolAsync(new PluginSandboxUnregisterTool(package, id), CancellationToken.None)
                .GetAwaiter().GetResult();
        }
    }

    private sealed record Tool(PluginToolDefinition Definition);

    private sealed class Registration(PluginSandboxWorkerHost owner, int id) : IDisposable
    {
        private PluginSandboxWorkerHost? _owner = owner;
        public void Dispose() => Interlocked.Exchange(ref _owner, null)?.UnregisterTool(id);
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
