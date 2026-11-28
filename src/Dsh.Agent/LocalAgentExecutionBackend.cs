using Dsh.Core;
using Dsh.Llm;
using Dsh.Runtime;

namespace Dsh.Agent;

/** Executes agent dispatches inside the local process via AgentRegistry and IPersistentAgentManager. */
public sealed class LocalAgentExecutionBackend(Context ctx) : IAgentExecutionBackend
{
    public const string LocalTargetId = "local";

    public AgentBackendKind Kind => AgentBackendKind.Local;

    public Task<IReadOnlyList<RemoteExecutionTarget>> ListTargetsAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        IReadOnlyList<RemoteExecutionTarget> targets =
        [
            new RemoteExecutionTarget(
                LocalTargetId,
                AgentBackendKind.Local,
                "Local Runtime",
                Environment.MachineName,
                Available: true),
        ];
        return Task.FromResult(targets);
    }

    public bool CanHandle(AgentDispatchRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.PreferredBackend is not (null or AgentBackendKind.Local))
            return false;
        return request.TargetId is null
            || string.Equals(request.TargetId, LocalTargetId, StringComparison.OrdinalIgnoreCase)
            || string.Equals(request.TargetId, Environment.MachineName, StringComparison.OrdinalIgnoreCase);
    }

    public async Task<IAgentExecutionHandle> DispatchAsync(AgentDispatchRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        cancellationToken.ThrowIfCancellationRequested();

        var agent = await ResolveOrCreateAgentAsync(request, cancellationToken).ConfigureAwait(false);
        var handle = new LocalAgentExecutionHandle(ctx, agent);

        if (request.Prompt is { Length: > 0 } prompt)
        {
            await handle.SendAsync(prompt, AgentMessageIntent.Task, request.Sender, cancellationToken).ConfigureAwait(false);
            if (request.WaitForCompletion)
            {
                try
                {
                    await agent.WhenIdle().WaitAsync(cancellationToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    try
                    {
                        await handle.CancelAsync(CancellationToken.None).ConfigureAwait(false);
                    }
                    catch
                    {
                        // Best-effort cancellation when the caller cancels waiting.
                    }
                    throw;
                }
            }
        }

        return handle;
    }

    public async Task<IAgentExecutionHandle?> AttachAsync(
        AgentId agentId,
        string? targetId = null,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (targetId is not null
            && !string.Equals(targetId, LocalTargetId, StringComparison.OrdinalIgnoreCase)
            && !string.Equals(targetId, Environment.MachineName, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var agents = ctx.Get<AgentRegistry>(AgentRegistry.ServiceName, false);
        var manager = ctx.Get<IPersistentAgentManager>(IPersistentAgentManager.ServiceName, false);

        var live = (manager?.Get(agentId)?.ActiveSessionId is { } activeSid ? agents?.Get(activeSid) : null)
            ?? agents?.GetByAgent(agentId);
        if (live is not null)
            return new LocalAgentExecutionHandle(ctx, live);

        if (manager?.Get(agentId) is { BackendKind: AgentBackendKind.Local, State: not AgentLifecycleState.Disposed })
        {
            var woken = await manager.WakeAsync(agentId, cancellationToken).ConfigureAwait(false);
            return new LocalAgentExecutionHandle(ctx, woken);
        }

        return null;
    }

    private async Task<IAgent> ResolveOrCreateAgentAsync(AgentDispatchRequest request, CancellationToken cancellationToken)
    {
        var agents = ctx.Get<AgentRegistry>(AgentRegistry.ServiceName, false)
            ?? throw new InvalidOperationException("local execution backend requires the agents service");
        var manager = ctx.Get<IPersistentAgentManager>(IPersistentAgentManager.ServiceName, false);
        var persistence = ctx.Get<ISessionPersistence>(ISessionPersistence.ServiceName, false);

        if (request.AgentId is { } explicitId)
        {
            if (agents.GetByAgent(explicitId) is { } existingLive)
                return existingLive;
            if (manager is not null)
            {
                if (manager.Get(explicitId) is null)
                {
                    if (ShouldPrecreateWithDepth(request, agents, persistence))
                    {
                        return await CreateManagedWithDepthAsync(
                            agents,
                            manager,
                            explicitId,
                            request.Name ?? explicitId.Value,
                            request,
                            cancellationToken).ConfigureAwait(false);
                    }
                    await manager.CreateAsync(
                        new AgentProfileRegistration(
                            request.Name ?? explicitId.Value,
                            BackendKind: AgentBackendKind.Local,
                            AgentId: explicitId,
                            InitialSessionId: request.SessionId,
                            Cwd: request.Cwd,
                            Options: request.AgentOptions,
                            AgentPreset: request.AgentPreset,
                            Metadata: request.Metadata),
                        cancellationToken).ConfigureAwait(false);
                }
                return await manager.WakeAsync(explicitId, cancellationToken).ConfigureAwait(false);
            }
            var createdWithId = await agents.Create(
                new CreateAgentOptions(
                    SessionId: request.SessionId,
                    Cwd: request.Cwd,
                    AgentOptions: request.AgentOptions,
                    AgentPreset: request.AgentPreset,
                    AgentId: explicitId,
                    DelegationDepth: request.DelegationDepth),
                cancellationToken).ConfigureAwait(false);
            return createdWithId.Agent;
        }

        if (manager is not null)
        {
            var generatedName = request.Name ?? $"agent-{Guid.NewGuid():N}"[..14];
            if (ShouldPrecreateWithDepth(request, agents, persistence))
            {
                return await CreateManagedWithDepthAsync(
                    agents,
                    manager,
                    AgentId.New(),
                    generatedName,
                    request,
                    cancellationToken).ConfigureAwait(false);
            }
            var profile = await manager.CreateAsync(
                new AgentProfileRegistration(
                    generatedName,
                    BackendKind: AgentBackendKind.Local,
                    InitialSessionId: request.SessionId,
                    Cwd: request.Cwd,
                    Options: request.AgentOptions,
                    AgentPreset: request.AgentPreset,
                    Metadata: request.Metadata),
                cancellationToken).ConfigureAwait(false);
            return await manager.WakeAsync(profile.AgentId, cancellationToken).ConfigureAwait(false);
        }

        var created = await agents.Create(
            new CreateAgentOptions(
                SessionId: request.SessionId,
                Cwd: request.Cwd,
                AgentOptions: request.AgentOptions,
                AgentPreset: request.AgentPreset,
                DelegationDepth: request.DelegationDepth),
            cancellationToken).ConfigureAwait(false);
        return created.Agent;
    }

    private static bool ShouldPrecreateWithDepth(
        AgentDispatchRequest request,
        AgentRegistry agents,
        ISessionPersistence? persistence)
        => request.DelegationDepth is not null
            && (request.SessionId is not { } sid || (agents.Get(sid) is null && persistence?.Stat(sid) is null));

    private static async Task<IAgent> CreateManagedWithDepthAsync(
        AgentRegistry agents,
        IPersistentAgentManager manager,
        AgentId agentId,
        string name,
        AgentDispatchRequest request,
        CancellationToken cancellationToken)
    {
        var created = await agents.Create(
            new CreateAgentOptions(
                SessionId: request.SessionId,
                Cwd: request.Cwd,
                AgentOptions: request.AgentOptions,
                AgentPreset: request.AgentPreset,
                AgentId: agentId,
                DelegationDepth: request.DelegationDepth),
            cancellationToken).ConfigureAwait(false);
        try
        {
            await manager.CreateAsync(
                new AgentProfileRegistration(
                    name,
                    BackendKind: AgentBackendKind.Local,
                    AgentId: created.Agent.AgentId,
                    InitialSessionId: created.Agent.Id,
                    Cwd: request.Cwd,
                    Options: request.AgentOptions,
                    AgentPreset: request.AgentPreset,
                    Metadata: request.Metadata),
                cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            created.Dispose.Dispose();
            throw;
        }
        return await manager.WakeAsync(created.Agent.AgentId, cancellationToken).ConfigureAwait(false);
    }

    private sealed class LocalAgentExecutionHandle(Context ctx, IAgent agent) : IAgentExecutionHandle
    {
        private readonly Lock _turnGate = new();
        private long? _submittedSinceSeq;
        private bool _submittedSteer;

        public AgentId AgentId => agent.AgentId;
        public SessionId? SessionId => agent.Id;
        public AgentBackendKind BackendKind => AgentBackendKind.Local;
        public string TargetId => LocalTargetId;

        public async Task<AgentExecutionSnapshot> SendAsync(
            string message,
            AgentMessageIntent intent = AgentMessageIntent.Task,
            MessagePrincipal? sender = null,
            CancellationToken cancellationToken = default)
        {
            long? priorSinceSeq;
            bool priorSteer;
            long capturedSinceSeq;
            bool capturedSteer;
            lock (_turnGate)
            {
                priorSinceSeq = _submittedSinceSeq;
                priorSteer = _submittedSteer;
                if (intent == AgentMessageIntent.Steer && agent.Status == AgentStatus.Running)
                {
                    capturedSinceSeq = FindOpenTurnStartSeq(agent.Session) ?? agent.Session.Seq;
                    capturedSteer = true;
                }
                else
                {
                    capturedSinceSeq = agent.Session.Seq;
                    capturedSteer = false;
                }
                _submittedSinceSeq = capturedSinceSeq;
                _submittedSteer = capturedSteer;
            }

            try
            {
                var bus = ctx.Get<IAgentMessageBus>(IAgentMessageBus.ServiceName, false);
                if (bus is not null)
                {
                    var trust = AgentTurnAttribution.Current?.TrustLevel == MessageTrustLevel.ExternalAgent
                        ? MessageTrustLevel.ExternalAgent
                        : MessageTrustLevel.TrustedPeerAgent;
                    var envelope = new AgentEnvelope(
                        $"env-{Guid.NewGuid():N}",
                        agent.AgentId,
                        agent.Id,
                        sender ?? new MessagePrincipal(PrincipalKind.System, "execution-router", "LocalAgentExecutionBackend"),
                        trust,
                        intent,
                        message,
                        CreatedAt: DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
                    await bus.SendAsync(envelope, cancellationToken).ConfigureAwait(false);
                }
                else
                {
                    var userMessage = MessageFactory.CreateUserText(message);
                    if (intent == AgentMessageIntent.Steer)
                        agent.Steer(userMessage);
                    else
                        agent.Followup(userMessage);
                }
            }
            catch
            {
                lock (_turnGate)
                {
                    if (_submittedSinceSeq == capturedSinceSeq && _submittedSteer == capturedSteer)
                    {
                        _submittedSinceSeq = priorSinceSeq;
                        _submittedSteer = priorSteer;
                    }
                }
                throw;
            }
            return await GetStatusAsync(cancellationToken).ConfigureAwait(false);
        }

        public Task<AgentExecutionSnapshot> GetStatusAsync(CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            long? sinceSeq;
            lock (_turnGate)
                sinceSeq = _submittedSinceSeq;
            var state = agent.Status == AgentStatus.Running ? AgentLifecycleState.Active : AgentLifecycleState.Idle;
            var turn = ReadTurnOutcome(agent.Session, sinceSeq);
            var completed = sinceSeq is not null
                ? agent.Status == AgentStatus.Idle && turn.TurnEnded
                : agent.Status == AgentStatus.Idle;
            var outcome = completed && turn.TurnEnded
                ? MapOutcome(turn.Reason)
                : null;
            var snapshot = new AgentExecutionSnapshot(
                agent.AgentId,
                agent.Id,
                AgentBackendKind.Local,
                LocalTargetId,
                state,
                Completed: completed,
                Output: turn.Output,
                Error: turn.Error,
                UpdatedAt: DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                Outcome: outcome);
            return Task.FromResult(snapshot);
        }

        public async Task CancelAsync(CancellationToken cancellationToken = default)
        {
            agent.Cancel(new AgentCancelCause.User(), keepInbox: false);
            await agent.WhenIdle().WaitAsync(cancellationToken).ConfigureAwait(false);
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;

        private readonly record struct TurnOutcomeInfo(
            string? Output,
            string? Error,
            bool TurnEnded,
            TurnEndReason? Reason);

        private static long? FindOpenTurnStartSeq(Session session)
        {
            var events = session.ResidentEvents();
            for (var index = events.Count - 1; index >= 0; index--)
            {
                var evt = events[index];
                if (session.IsReverted(evt.Seq))
                    continue;
                if (evt.Data is TurnEndPayload)
                    return null;
                if (evt.Data is TurnStartPayload)
                    return evt.Seq;
            }
            return null;
        }

        private static TurnOutcomeInfo ReadTurnOutcome(Session session, long? sinceSeq)
        {
            var fromSeq = sinceSeq is { } minSeq ? Math.Max(session.ResidentFrom, minSeq) : session.ResidentFrom;
            var events = session.SnapshotEvents(fromSeq);
            var hasTurn = sinceSeq is null;
            var seenTurnStart = false;
            string? output = null;
            bool turnEnded = false;
            TurnEndReason? reason = null;

            foreach (var evt in events)
            {
                if (session.IsReverted(evt.Seq))
                    continue;
                switch (evt.Data)
                {
                    case TurnStartPayload:
                        hasTurn = true;
                        seenTurnStart = true;
                        output = null;
                        turnEnded = false;
                        reason = null;
                        break;
                    case AssistantMessagePayload assistant when hasTurn:
                        output = string.Concat(assistant.Message.Content.OfType<TextBlock>().Select(block => block.Text));
                        break;
                    case TurnEndPayload end when hasTurn:
                        turnEnded = true;
                        reason = end.Reason;
                        break;
                }
            }

            if (sinceSeq is not null && !seenTurnStart)
                return new TurnOutcomeInfo(Output: null, Error: null, TurnEnded: false, Reason: null);

            var error = reason is TurnEndReason.Error turnError ? turnError.Failure.Message : null;
            return new TurnOutcomeInfo(output, error, turnEnded, reason);
        }

        private static AgentExecutionOutcome? MapOutcome(TurnEndReason? reason) => reason switch
        {
            TurnEndReason.Completed or TurnEndReason.MaxTokens => AgentExecutionOutcome.Completed,
            TurnEndReason.Aborted or TurnEndReason.Interrupted => AgentExecutionOutcome.Cancelled,
            TurnEndReason.Error or TurnEndReason.Blocked => AgentExecutionOutcome.Failed,
            _ => null,
        };
    }
}
