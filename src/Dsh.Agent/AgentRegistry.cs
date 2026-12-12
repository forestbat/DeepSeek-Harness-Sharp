using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.Diagnostics;
using Dsh.Runtime;
using Dsh.Llm;
using Dsh.Core;

namespace Dsh.Agent;

public sealed record CreateAgentOptions(
    SessionId? SessionId = null,
    string? Cwd = null,
    AgentOptions? AgentOptions = null,
    string? AgentPreset = null,
    IReadOnlyList<SessionEvent>? Seed = null,
    long? InheritedEventCount = null,
    Action<Context>? Setup = null,
    AgentId? AgentId = null,
    int? DelegationDepth = null)
{
    public CreateAgentOptions(
        SessionId? SessionId,
        string? Cwd,
        AgentOptions? AgentOptions,
        string? AgentPreset,
        IReadOnlyList<SessionEvent>? Seed,
        long? InheritedEventCount,
        Action<Context>? Setup)
        : this(SessionId, Cwd, AgentOptions, AgentPreset, Seed, InheritedEventCount, Setup, null, null) { }
}

public sealed record ResumeAgentOptions(
    SessionId SessionId,
    AgentOptions? AgentOptions = null,
    Action<Context>? Setup = null,
    AgentId? AgentId = null)
{
    public ResumeAgentOptions(
        SessionId SessionId,
        AgentOptions? AgentOptions,
        Action<Context>? Setup)
        : this(SessionId, AgentOptions, Setup, null) { }
}

public sealed record AgentHandle(IAgent Agent, IDisposable Dispose);

public sealed class AgentRegistry(Context ctx) : Service(ctx, ServiceName)
{
    public const string ServiceName = "agents";

    /** 打开路径的日志分类名: 一行一次打开, 便于按 "session open:" 直接 grep。 */
    private const string LogName = "session";

    private static readonly AsyncLocal<IAgent?> InitiatorSlot = new();

    private readonly Lock _gate = new();
    private readonly ConcurrentDictionary<SessionId, IAgent> _agents = [];
    private readonly ConcurrentDictionary<SessionId, IAgent> _owners = [];
    private readonly ConcurrentDictionary<AgentId, ImmutableArray<IAgent>> _byAgent = [];
    private IAgent[] _orderedAgents = [];
    private AgentLoop? _factory;

    public IAgent? CurrentInitiator() => InitiatorSlot.Value;

    public IAgent RequireInitiator()
        => InitiatorSlot.Value ?? throw new InvalidOperationException("no initiator agent on this async context");

    public T WithInitiator<T>(IAgent agent, Func<T> operation)
    {
        var prior = InitiatorSlot.Value;
        InitiatorSlot.Value = agent;
        try
        {
            return operation();
        }
        finally
        {
            InitiatorSlot.Value = prior;
        }
    }

    public async Task<T> WithInitiatorAsync<T>(IAgent agent, Func<Task<T>> operation)
    {
        var prior = InitiatorSlot.Value;
        InitiatorSlot.Value = agent;
        try
        {
            return await operation();
        }
        finally
        {
            InitiatorSlot.Value = prior;
        }
    }

    public IDisposable SetFactory(AgentLoop factory)
    {
        if (_factory is not null)
            throw new InvalidOperationException("an agent factory is already registered");
        _factory = factory;
        return new FactoryRegistration(() => _factory = null);
    }

    public async Task<AgentHandle> Create(CreateAgentOptions options, CancellationToken signal = default)
    {
        var factory = _factory ?? throw new InvalidOperationException("no agent factory registered");
        var agent = await factory.CreateAgent(Ctx, options, signal);
        Register(agent);
        return new AgentHandle(agent, new AgentDetach(() => Unregister(agent.Id)));
    }

    public async Task<AgentHandle> Resume(ResumeAgentOptions options, CancellationToken signal = default)
    {
        var factory = _factory ?? throw new InvalidOperationException("no agent factory registered");
        // 打开路径的唯一共享点: TUI 直连与 GUI 的宿主服务都从这里进来, 所以只在这一层记一次时间。
        var started = Stopwatch.GetTimestamp();
        var agent = await factory.Resume(Ctx, options, signal);
        Register(agent);
        var openMs = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
        // 注册完成时 agent 已 idle、可以接收回合: 这一层的 interactive 与 open 重合(用户可感知的那两个刻度在前端进程里)。
        Ctx.LoggerFor(LogName).Info(new SessionOpenReport(
            agent.Id,
            openMs,
            SessionOpenReport.UnknownMs,
            openMs,
            SessionOpenReport.UnknownMs,
            agent.Session.Seq,
            agent.Session.ResidentFrom > 0).Line);
        return new AgentHandle(agent, new AgentDetach(() => Unregister(agent.Id)));
    }

    public void Register(IAgent agent) => Enter(agent, null);

    public void Enter(IAgent agent, IAgent? owner)
    {
        lock (_gate)
        {
            if (!_agents.TryAdd(agent.Id, agent))
                throw new InvalidOperationException($"agent \"{agent.Id}\" is already registered");
            if (owner is not null)
                _owners[agent.Id] = owner;
            _byAgent.AddOrUpdate(
                agent.AgentId,
                static (_, added) => [added],
                static (_, existing, added) => existing.Add(added),
                agent);
            Volatile.Write(ref _orderedAgents, [.. _orderedAgents, agent]);
        }
        Ctx.Emit(new AgentCreatedNotification(agent));
    }

    public IAgent? Get(SessionId id)
        => _agents.GetValueOrDefault(id);

    public IAgent? GetByAgent(AgentId agentId)
        => _byAgent.TryGetValue(agentId, out var list) && list.Length > 0 ? list[^1] : null;

    public IReadOnlyList<IAgent> ListByAgent(AgentId agentId)
        => _byAgent.TryGetValue(agentId, out var list) ? list : [];

    public IReadOnlyList<IAgent> List()
        => Volatile.Read(ref _orderedAgents);

    public void Remove(SessionId id) => Unregister(id);

    public bool IsOwnedBy(SessionId id, IAgent owner)
        => _owners.TryGetValue(id, out var existing) && ReferenceEquals(existing, owner);

    public IReadOnlyList<IAgent> Roots()
        => [.. Volatile.Read(ref _orderedAgents).Where(agent => !_owners.ContainsKey(agent.Id))];

    private void Unregister(SessionId id)
    {
        IAgent? agent;
        lock (_gate)
        {
            if (!_agents.TryRemove(id, out agent))
                return;
            _owners.TryRemove(id, out _);
            if (_byAgent.TryGetValue(agent.AgentId, out var list))
            {
                var updated = list.Remove(agent);
                if (updated.IsEmpty)
                    _byAgent.TryRemove(agent.AgentId, out _);
                else
                    _byAgent[agent.AgentId] = updated;
            }
            var current = _orderedAgents;
            var removeIndex = -1;
            for (var index = 0; index < current.Length; index++)
            {
                if (ReferenceEquals(current[index], agent))
                {
                    removeIndex = index;
                    break;
                }
            }
            if (removeIndex >= 0)
            {
                if (current.Length == 1)
                {
                    Volatile.Write(ref _orderedAgents, []);
                }
                else
                {
                    var next = new IAgent[current.Length - 1];
                    if (removeIndex > 0)
                        Array.Copy(current, 0, next, 0, removeIndex);
                    if (removeIndex + 1 < current.Length)
                        Array.Copy(current, removeIndex + 1, next, removeIndex, current.Length - removeIndex - 1);
                    Volatile.Write(ref _orderedAgents, next);
                }
            }
        }
        Ctx.Emit(new AgentDisposedNotification(agent));
    }

    private sealed class FactoryRegistration(Action dispose) : IDisposable
    {
        private bool _disposed;

        public void Dispose()
        {
            if (_disposed)
                return;
            _disposed = true;
            dispose();
        }
    }

    private sealed class AgentDetach(Action detach) : IDisposable
    {
        private bool _disposed;

        public void Dispose()
        {
            if (_disposed)
                return;
            _disposed = true;
            detach();
        }
    }
}
