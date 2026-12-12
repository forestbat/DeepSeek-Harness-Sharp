using System.Reflection;
using System.Text.Json;
using Dsh.Runtime;
using Dsh.Runtime.Events;
using Dsh.Core;
using Dsh.Llm;
using Dsh.Agent;

namespace Dsh.Sdk;

public sealed class HarnessSdkServer
{
    private sealed record SessionRecord(AgentHandle Handle, IAgent Agent);

    private readonly Context _ctx;
    private readonly List<Func<bool>> _disposers = [];
    private readonly Dictionary<string, SessionRecord> _sessions = [];
    private readonly Dictionary<string, Task<SessionRecord>> _sessionCreations = [];
    private readonly Lock _shutdownGate = new();
    private Task<Dictionary<string, object?>>? _shutdownTask;
    private bool _initialized;
    private bool _shuttingDown;
    private string _cwd = "";
    private string _provider = "deepseek-official";
    private string _model = "deepseek-v4-flash";
    private string? _reasoningEffort;
    private int? _maxTokens;

    public HarnessSdkServer(Context ctx, IJsonRpcPeer transport)
    {
        _ctx = ctx;
        _disposers.Add(ctx.On<Dsh.Core.SessionEventNotification>(notification =>
            transport.Notify(SdkMethods.SessionEvent, new SessionEventNotification(notification.Session.Id.Value, notification.Event)),
            new EventOptions { Global = true }));
        _disposers.Add(ctx.On<AgentStatusNotification>(notification =>
            transport.Notify(
                SdkMethods.SessionStatus,
                new SessionStatusNotification(notification.Agent.Id.Value, notification.Status.ToString().ToLowerInvariant())),
            new EventOptions { Global = true }));
        _disposers.Add(ctx.On<SessionCreatedNotification>(notification =>
        {
            var session = notification.Session;
            if (session.Header.ParentSession is { } parentSession)
            {
                transport.Notify(SdkMethods.SubagentStarted, new SubagentStartedNotification(parentSession.Value, session.Id.Value));
            }
        }, new EventOptions { Global = true }));
    }

    public Task<InitializeResult> InitializeAsync(InitializeParams parameters)
    {
        if (parameters.ReasoningEffort is { Length: 0 })
            throw new ArgumentException("initialize reasoningEffort must be a non-empty string");
        if (parameters.MaxTokens is <= 0)
            throw new ArgumentException("initialize maxTokens must be a positive safe integer");

        var llm = _ctx.Get<LlmRuntime>(LlmRuntime.ServiceName)
            ?? throw new InvalidOperationException("SDK server requires the llm service");
        if (llm.ListProviders().All(provider => provider.Id != parameters.Provider))
            throw new InvalidOperationException($"no adapter registered for provider \"{parameters.Provider}\"");
        llm.ResolveModelInfo(parameters.Provider, parameters.Model);

        _cwd = Path.GetFullPath(parameters.Cwd);
        _provider = parameters.Provider;
        _model = parameters.Model;
        _reasoningEffort = parameters.ReasoningEffort;
        _maxTokens = parameters.MaxTokens;
        _initialized = true;
        return Task.FromResult(new InitializeResult(new ServerInfo("deepseek-harness-sdk-runtime", "0.0.1")));
    }

    public async Task<SessionPromptResult> PromptAsync(SessionPromptParams parameters)
    {
        if (!_initialized)
            throw new InvalidOperationException("SDK server is not initialized");
        var record = await GetOrCreateSessionAsync(parameters.SessionId);
        AssertLiveAgent(record, parameters.SessionId);
        var contentBlocks = DeserializeContentBlocks(parameters.ContentBlocks);
        AssertLiveAgent(record, parameters.SessionId);
        var message = MessageFactory.CreateUserMessage(contentBlocks);
        record.Agent.Followup(message);
        return new SessionPromptResult(message.Id.Value);
    }

    public async Task<Dictionary<string, object?>> ShutdownAsync()
    {
        TaskCompletionSource<Dictionary<string, object?>>? completion = null;
        Task<Dictionary<string, object?>> shutdown;
        lock (_shutdownGate)
        {
            if (_shutdownTask is null)
            {
                completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
                _shutdownTask = completion.Task;
                _shuttingDown = true;
            }
            shutdown = _shutdownTask;
        }
        if (completion is not null)
        {
            try
            {
                completion.SetResult(await ShutdownCoreAsync());
            }
            catch (OperationCanceledException error)
            {
                completion.SetCanceled(error.CancellationToken);
            }
            catch (Exception error)
            {
                completion.SetException(error);
            }
        }
        return await shutdown;
    }

    private async Task<Dictionary<string, object?>> ShutdownCoreAsync()
    {
        foreach (var pending in _sessionCreations.Values.ToList())
        {
            try
            {
                await pending;
            }
            catch (Exception error)
            {
                _ctx.Logger.Warn($"SDK shutdown ignored pending session creation failure: {error.Message}");
            }
        }
        _sessionCreations.Clear();
        foreach (var disposer in _disposers)
            disposer();
        _disposers.Clear();
        var sessions = _ctx.Get<SessionStore>(SessionStore.ServiceName);
        foreach (var record in _sessions.Values)
        {
            record.Agent.Cancel(new AgentCancelCause.Disposed());
        }
        foreach (var record in _sessions.Values)
        {
            // Prompt only queues work; cancellation does not finish the driver's final session-log writes.
            // Join that work before flushing and releasing the session's persistence handle.
            await record.Agent.WhenIdle();
            if (sessions is not null)
                await sessions.Flush(record.Agent.Session);
            record.Handle.Dispose.Dispose();
        }
        _sessions.Clear();
        return [];
    }

    public async Task<object?> HandleRequestAsync(string method, JsonElement? parameters)
    {
        switch (method)
        {
            case SdkMethods.Initialize:
                return await InitializeAsync(Deserialize<InitializeParams>(parameters));
            case SdkMethods.SessionPrompt:
                return await PromptAsync(Deserialize<SessionPromptParams>(parameters));
            case SdkMethods.Shutdown:
                return await ShutdownAsync();
            case SdkMethods.ServiceCall:
                return await ServiceCallAsync(Deserialize<ServiceCallParams>(parameters));
            default:
                throw new InvalidOperationException($"unknown DeepSeek Harness SDK runtime method: {method}");
        }
    }

    public async Task<object?> ServiceCallAsync(ServiceCallParams parameters)
    {
        var service = _ctx.Get(parameters.Service)
            ?? throw new InvalidOperationException($"no active service named \"{parameters.Service}\"");
        var method = ResolveRemoteCallable(service.GetType(), parameters);
        var arguments = ConvertArguments(method.GetParameters(), parameters.Args);
        var result = method.Invoke(service, arguments);
        result = await AwaitIfNeeded(result, method.ReturnType);
        return result is null ? null : DshJson.ToElementRuntime(result);
    }

    /** Only methods marked [RemoteCallable], directly or through a marked interface, are reachable from the SDK bridge. */
    private static MethodInfo ResolveRemoteCallable(Type serviceType, ServiceCallParams parameters)
    {
        var interfaceMethods = serviceType.GetInterfaces()
            .Where(contract => contract.IsDefined(typeof(RemoteCallableAttribute), inherit: false))
            .SelectMany(contract => serviceType.GetInterfaceMap(contract).TargetMethods);
        var candidates = serviceType.GetMethods(BindingFlags.Public | BindingFlags.Instance)
            .Where(candidate => candidate.IsDefined(typeof(RemoteCallableAttribute), inherit: false))
            .Concat(interfaceMethods)
            .Where(candidate => string.Equals(candidate.Name, parameters.Method, StringComparison.OrdinalIgnoreCase))
            .Distinct()
            .ToList();
        return candidates switch
        {
            [var single] => single,
            [] => throw new InvalidOperationException(
                $"service \"{parameters.Service}\" has no remote-callable method \"{parameters.Method}\""),
            _ => throw new InvalidOperationException(
                $"service \"{parameters.Service}\" has several remote-callable methods named \"{parameters.Method}\""),
        };
    }

    private static object?[] ConvertArguments(System.Reflection.ParameterInfo[] parameters, JsonElement[]? args)
    {
        var values = new object?[parameters.Length];
        for (var index = 0; index < parameters.Length; index++)
        {
            if (args is not null && index < args.Length)
            {
                values[index] = JsonSerializer.Deserialize(args[index], DshJson.Info(parameters[index].ParameterType));
            }
            else if (parameters[index].HasDefaultValue)
            {
                values[index] = parameters[index].DefaultValue;
            }
            else
            {
                throw new InvalidOperationException($"missing argument for parameter \"{parameters[index].Name}\"");
            }
        }
        return values;
    }

    private static async Task<object?> AwaitIfNeeded(object? result, Type declaredType)
    {
        var pending = result switch
        {
            Task task => task,
            ValueTask valueTask => valueTask.AsTask(),
            not null when IsConstructedFrom(declaredType, typeof(ValueTask<>))
                => (Task)declaredType.GetMethod(nameof(ValueTask.AsTask))!.Invoke(result, null)!,
            _ => null,
        };
        if (pending is null)
            return result;
        await pending;
        // The declared type decides whether there is a result: a plain async Task runs as Task<VoidTaskResult> at runtime.
        return IsConstructedFrom(declaredType, typeof(Task<>)) || IsConstructedFrom(declaredType, typeof(ValueTask<>))
            ? pending.GetType().GetProperty(nameof(Task<object>.Result))!.GetValue(pending)
            : null;
    }

    private static bool IsConstructedFrom(Type type, Type genericDefinition)
        => type.IsGenericType && type.GetGenericTypeDefinition() == genericDefinition;

    private static T Deserialize<T>(JsonElement? element) where T : class
        => element is { } value
            ? DshJson.Deserialize<T>(value) ?? throw new JsonException($"invalid {typeof(T).Name} params")
            : throw new JsonException($"missing {typeof(T).Name} params");

    private static IReadOnlyList<ContentBlock> DeserializeContentBlocks(JsonElement[] elements)
    {
        var blocks = new List<ContentBlock>(elements.Length);
        foreach (var element in elements)
        {
            try
            {
                blocks.Add(DshJson.Deserialize<ContentBlock>(element)
                    ?? throw new JsonException("content block is null"));
            }
            catch (JsonException)
            {
                throw new InvalidOperationException("SDK image prompt requires an attachment store");
            }
        }
        return blocks;
    }

    private async Task<SessionRecord> GetOrCreateSessionAsync(string sessionId)
    {
        if (_shuttingDown)
            throw new InvalidOperationException("SDK server is shutting down");
        if (_sessions.TryGetValue(sessionId, out var existing))
            return existing;
        if (_sessionCreations.TryGetValue(sessionId, out var pending))
            return await pending;
        var creation = CreateSessionAsync(sessionId);
        _sessionCreations[sessionId] = creation;
        try
        {
            var record = await creation;
            _sessions[sessionId] = record;
            return record;
        }
        finally
        {
            _sessionCreations.Remove(sessionId);
        }
    }

    private async Task<SessionRecord> CreateSessionAsync(string sessionId)
    {
        // 会话只能建在拥有它的进程里: UI/网关组合到本服务端时, 要么这个进程就是宿主, 要么先接上宿主。
        if (!SessionOwnership.Owns(_ctx))
            throw new InvalidOperationException(
                "the SDK server creates sessions, so it must run in the session owner (the host); this process composes without owning sessions");
        var agents = _ctx.Get<AgentRegistry>(AgentRegistry.ServiceName)
            ?? throw new InvalidOperationException("SDK server requires the agents service");
        var handle = await agents.Create(new CreateAgentOptions(
            SessionId.Create(sessionId),
            _cwd,
            new AgentOptions(_provider, _model, _reasoningEffort is null ? null : ReasoningEffortId.Create(_reasoningEffort), _maxTokens)));
        return new SessionRecord(handle, handle.Agent);
    }

    private void AssertLiveAgent(SessionRecord record, string sessionId)
    {
        var live = _ctx.Get<AgentRegistry>(AgentRegistry.ServiceName)?.Get(record.Agent.Id);
        if (live is null || !ReferenceEquals(live, record.Agent))
            throw new InvalidOperationException($"session agent was disposed outside the server: {sessionId}");
    }
}
