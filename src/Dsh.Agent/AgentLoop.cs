using Dsh.Runtime;
using Dsh.Llm;
using Dsh.Runtime.Events;
using Dsh.Core;

namespace Dsh.Agent;

public sealed class AgentLoopConfig
{
    public const int DefaultMaxParallelToolCalls = 10;

    public int MaxParallelToolCalls { get; init; } = DefaultMaxParallelToolCalls;

    public IReadOnlyList<ConfiguredAgent> Agents { get; init; } = [];
}

public sealed record ConfiguredAgent(
    string Id,
    SessionId? SessionId = null,
    SessionId? ResumeSessionId = null,
    string? Cwd = null,
    AgentOptions? Options = null);

public sealed class AgentLoop : Service
{
    public const string ServiceName = "agentLoop";

    private readonly Func<SessionId, ISessionPersistence>? _persistenceFor;

    public int MaxParallelToolCalls { get; }

    public AgentLoop(Context ctx, AgentLoopConfig? config = null, Func<SessionId, ISessionPersistence>? persistenceFor = null)
        : base(ctx, ServiceName)
    {
        var resolvedConfig = config ?? new AgentLoopConfig();
        _persistenceFor = persistenceFor;
        if (resolvedConfig.MaxParallelToolCalls < 1)
            throw new ArgumentException("maxParallelToolCalls must be a positive integer");
        MaxParallelToolCalls = resolvedConfig.MaxParallelToolCalls;
        var agents = ctx.Get<AgentRegistry>(AgentRegistry.ServiceName, false)
            ?? throw new InvalidOperationException("agent loop requires the agents service");
        agents.SetFactory(this);
        Ctx.Get<SessionProjectionRegistry>(SessionProjectionRegistry.ServiceName, false)
            ?.Register(TurnBoundaryProjectionDefinition.Instance);
        ctx.On<AgentDisposedNotification>(notification => Release(notification.Agent));
    }

    /** 注册表移除本工厂造出的 agent 时收尾:退订其投影并释放会话(连同子代理会话),持久化随之关闭写句柄。 */
    private void Release(IAgent agent)
    {
        if (agent is not AgentLoopAgent loopAgent)
            return;
        loopAgent.Dispose();
        Ctx.Get<SessionStore>(SessionStore.ServiceName, false)?.Release(loopAgent.Id);
    }

    public Task<IAgent> CreateAgent(Context owner, CreateAgentOptions options, CancellationToken signal = default)
    {
        var sessions = Ctx.Get<SessionStore>(SessionStore.ServiceName)
            ?? throw new InvalidOperationException("agent loop requires the sessions service");
        var sessionId = options.SessionId ?? SessionId.Create(Guid.NewGuid().ToString());
        var session = sessions.Create(
            sessionId,
            options.Seed,
            new SessionHeader
            {
                Version = SessionHeader.SessionFormatVersion,
                Id = sessionId,
                CreatedAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                AgentId = options.AgentId,
                Cwd = options.Cwd,
                IsSeeded = options.Seed is not null,
                DelegationDepth = options.DelegationDepth,
                AgentPreset = options.AgentPreset,
            },
            options.InheritedEventCount);
        var agent = new AgentLoopAgent(owner, session.Id, options.AgentOptions ?? new AgentOptions(), session, SessionRepair.LastTurnOf, options.AgentId);
        options.Setup?.Invoke(agent.Ctx);
        Ctx.Emit(new AgentSessionStartNotification(agent, "startup"));
        return Task.FromResult<IAgent>(agent);
    }

    public Task<IAgent> Resume(Context owner, ResumeAgentOptions options, CancellationToken signal = default)
    {
        var persistence = _persistenceFor?.Invoke(options.SessionId)
            ?? throw new InvalidOperationException("no session persistence backend configured for resume");
        // 只读取历史; 写入句柄由持久化接线在会话进入 store 后接管, 否则两处会争同一把写锁。
        using var handle = persistence.Open(options.SessionId, SessionAccess.Read);
        var session = Restore(options.SessionId, persistence, handle);
        var sessions = Ctx.Get<SessionStore>(SessionStore.ServiceName)!;
        // 与 Create 一致: 会话进入 store 后由 agent 生命周期持有, 不能在这里就解绑, 否则事件不再转发/落盘。
        sessions.Enter(session);
        var agent = new AgentLoopAgent(owner, session.Id, options.AgentOptions ?? new AgentOptions(), session, SessionRepair.LastTurnOf, options.AgentId ?? session.Header.AgentId);
        options.Setup?.Invoke(agent.Ctx);
        Ctx.Emit(new AgentSessionStartNotification(agent, "resume"));
        // 运行时上下文投影一构造就把整份表面折到了末尾(见 `RuntimeContextProjection.Rebuild`):
        // 既然这次恢复已经付过折叠, 就把检查点落下来, 下一次打开只补新事件、不再重折整条历史。
        SessionRestore.SaveFoldCheckpoint(persistence, session.Id, session);
        return Task.FromResult<IAgent>(agent);
    }

    /** 恢复策略与实现见 `SessionRestore`: 有检查点才窗口化, 否则整份恢复。 */
    private static Session Restore(SessionId id, ISessionPersistence persistence, ISessionHandle handle)
        => SessionRestore.Restore(id, persistence, handle);
}
