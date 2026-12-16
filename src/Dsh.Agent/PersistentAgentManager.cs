using System.Collections.Concurrent;
using Dsh.Boot;
using Dsh.Core;
using Dsh.Llm;
using Dsh.Runtime;
using Dsh.Runtime.Events;

namespace Dsh.Agent;

/** Manages persistent agent profile indexes (`<home>/agents/profiles.json`) while `SessionLogHeader.AgentId` remains the authoritative session-to-agent ownership record. */
public sealed class PersistentAgentManager : Service, IPersistentAgentManager, IDisposable
{
    private readonly Lock _fallbackGate = new();
    private readonly Dictionary<AgentId, AgentProfile> _fallbackProfiles = [];
    private readonly ConcurrentDictionary<AgentId, SemaphoreSlim> _agentLocks = [];
    private readonly ConcurrentDictionary<AgentId, SessionId> _activeSessions = [];
    private readonly ConcurrentDictionary<AgentId, byte> _suspending = [];
    private readonly Func<bool> _disposeSubscription;
    private readonly Func<bool> _disposeDeletedSubscription;

    public PersistentAgentManager(Context ctx) : base(ctx, IPersistentAgentManager.ServiceName)
    {
        _disposeSubscription = ctx.On<AgentDisposedNotification>(notification => OnAgentDisposed(notification));
        _disposeDeletedSubscription = ctx.On<SessionDeletedNotification>(notification => OnSessionDeleted(notification));
    }

    public void Dispose()
    {
        _disposeSubscription();
        _disposeDeletedSubscription();
    }

    public Task<AgentProfile> CreateAsync(AgentProfileRegistration registration, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(registration);
        ArgumentException.ThrowIfNullOrWhiteSpace(registration.Name);
        cancellationToken.ThrowIfCancellationRequested();

        var agentId = registration.AgentId ?? AgentId.New();
        if (Get(agentId) is not null)
            throw new InvalidOperationException($"agent profile \"{agentId}\" already exists");

        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var agents = Ctx.Get<AgentRegistry>(AgentRegistry.ServiceName, false);
        var state = AgentLifecycleState.Suspended;

        if (registration.InitialSessionId is { } initialSessionId)
        {
            AssignSessionOwner(agentId, initialSessionId);
            _activeSessions[agentId] = initialSessionId;
            if (agents?.Get(initialSessionId) is { } live)
            {
                state = live.Status == AgentStatus.Running
                    ? AgentLifecycleState.Active
                    : AgentLifecycleState.Idle;
            }
        }

        var profile = BuildProfile(registration, agentId, state, now);
        SaveProfile(profile);
        return Task.FromResult(GetWithSessions(agentId) ?? EnrichProfile(profile));
    }

    /** Returns agent profile metadata without deriving owned session lists. */
    public AgentProfile? Get(AgentId id)
    {
        if (Ctx.Get<IAgentDirectoryStore>(IAgentDirectoryStore.ServiceName, false) is { } store)
            return store.Get(id);
        lock (_fallbackGate)
            return _fallbackProfiles.GetValueOrDefault(id);
    }

    /** Returns agent profile metadata with owned sessions resolved from the directory store index. */
    public AgentProfile? GetWithSessions(AgentId id)
    {
        if (Ctx.Get<IAgentDirectoryStore>(IAgentDirectoryStore.ServiceName, false) is { } store)
            return store.GetWithSessions(id) is { } stored ? ApplyActiveOverride(stored) : null;
        AgentProfile? fallback;
        lock (_fallbackGate)
            fallback = _fallbackProfiles.GetValueOrDefault(id);
        return fallback is null ? null : EnrichProfile(fallback);
    }

    public SessionId? TryGetActiveSession(AgentId id)
        => _activeSessions.TryGetValue(id, out var active) ? active : null;

    internal AgentProfile? FindBySession(SessionId sessionId)
    {
        var owner = Ctx.Get<SessionStore>(SessionStore.ServiceName, false)?.Get(sessionId)?.Header.AgentId
            ?? Ctx.Get<ISessionPersistence>(ISessionPersistence.ServiceName, false)?.Stat(sessionId)?.Header.AgentId;
        if (owner is { } agentId)
            return Get(agentId);
        if (Ctx.Get<IAgentDirectoryStore>(IAgentDirectoryStore.ServiceName, false) is { } store)
            return store.FindBySession(sessionId) is { } found ? ApplyActiveOverride(found) : null;
        return null;
    }

    public IReadOnlyList<AgentProfile> List()
    {
        if (Ctx.Get<IAgentDirectoryStore>(IAgentDirectoryStore.ServiceName, false) is { } store)
            return [.. store.List().Select(ApplyActiveOverride)];
        List<AgentProfile> snapshots;
        lock (_fallbackGate)
            snapshots = [.. _fallbackProfiles.Values.OrderBy(profile => profile.CreatedAt)];
        return [.. snapshots.Select(EnrichProfile)];
    }

    public async Task<AgentExecutionSnapshot> SpawnAsync(
        AgentProfileRegistration registration,
        string? prompt = null,
        bool waitForCompletion = false,
        MessagePrincipal? sender = null,
        int? delegationDepth = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(registration);
        cancellationToken.ThrowIfCancellationRequested();

        var agents = Ctx.Get<AgentRegistry>(AgentRegistry.ServiceName, false)
            ?? throw new InvalidOperationException("persistent agent spawn requires the agents service");
        var resolvedName = string.IsNullOrWhiteSpace(registration.Name)
            ? (registration.AgentId?.Value ?? $"agent-{Guid.NewGuid():N}"[..14])
            : registration.Name;

        IAgent agent;
        if (registration.AgentId is { } explicitId)
        {
            if (agents.GetByAgent(explicitId) is { } live)
            {
                agent = live;
            }
            else if (Get(explicitId) is not null)
            {
                agent = await WakeAsync(explicitId, cancellationToken).ConfigureAwait(false);
            }
            else
            {
                agent = await CreateAndWakeAsync(
                    registration with { Name = resolvedName },
                    delegationDepth,
                    cancellationToken).ConfigureAwait(false);
            }
        }
        else
        {
            agent = await CreateAndWakeAsync(
                registration with { AgentId = AgentId.New(), Name = resolvedName },
                delegationDepth,
                cancellationToken).ConfigureAwait(false);
        }

        long? sinceSeq = null;
        if (prompt is { Length: > 0 })
        {
            sinceSeq = agent.Session.Seq;
            var bus = Ctx.Get<IAgentMessageBus>(IAgentMessageBus.ServiceName, false);
            if (bus is not null)
            {
                var trust = AgentEnvelopeFactory.ResolveAgentTrust(AgentTurnAttribution.Current);
                var envelope = AgentEnvelopeFactory.Create(
                    agent.AgentId,
                    sender ?? new MessagePrincipal(PrincipalKind.System, "persistent-agents", "PersistentAgentManager"),
                    trust,
                    AgentMessageIntent.Task,
                    prompt,
                    targetSessionId: agent.Id);
                await bus.SendAsync(envelope, cancellationToken).ConfigureAwait(false);
            }
            else
            {
                agent.Followup(MessageFactory.CreateUserText(prompt));
            }

            if (waitForCompletion)
            {
                try
                {
                    await agent.WhenIdle().WaitAsync(cancellationToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    agent.Cancel(new AgentCancelCause.User(), keepInbox: false);
                    try
                    {
                        await agent.WhenIdle().WaitAsync(CancellationToken.None).ConfigureAwait(false);
                    }
                    catch
                    {
                        // Best-effort cancellation when the caller cancels waiting.
                    }
                    throw;
                }
            }
        }

        var state = agent.Status == AgentStatus.Running ? AgentLifecycleState.Active : AgentLifecycleState.Idle;
        var turn = AgentTurnOutcomeReader.ReadTurnOutcome(agent.Session, sinceSeq);
        var completed = sinceSeq is not null
            ? agent.Status == AgentStatus.Idle && turn.TurnEnded
            : agent.Status == AgentStatus.Idle;
        var (outcome, _) = completed && turn.TurnEnded
            ? AgentTurnOutcomeReader.ClassifyTurnEnd(turn.Reason, includeStatusErrorText: false)
            : (null, null);
        return AgentExecutionSnapshotFactory.Create(
            agent.AgentId,
            agent.Id,
            state,
            completed: completed,
            output: turn.Output,
            error: turn.Error,
            outcome: outcome);
    }

    public Task<IAgent> WakeAsync(AgentId id, CancellationToken cancellationToken = default)
        => WakeCoreAsync(id, targetSessionId: null, cancellationToken);

    public Task<IAgent> WakeSessionAsync(AgentId id, SessionId sessionId, CancellationToken cancellationToken = default)
        => WakeCoreAsync(id, targetSessionId: sessionId, cancellationToken);

    internal async Task<IAgent> CreateAndWakeAsync(
        AgentProfileRegistration registration,
        int? delegationDepth = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(registration);
        ArgumentException.ThrowIfNullOrWhiteSpace(registration.Name);
        cancellationToken.ThrowIfCancellationRequested();

        var agentId = registration.AgentId ?? AgentId.New();
        IAgent woken;
        AgentProfile createdProfile;
        var gate = LockFor(agentId);
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (Get(agentId) is not null)
                throw new InvalidOperationException($"agent profile \"{agentId}\" already exists");
            var agents = Ctx.Get<AgentRegistry>(AgentRegistry.ServiceName, false)
                ?? throw new InvalidOperationException("persistent agent manager requires the agents service");
            woken = await OpenSessionAgentAsync(
                agents,
                agentId,
                registration.InitialSessionId,
                registration.Cwd,
                registration.Options,
                registration.AgentPreset,
                delegationDepth,
                allowCreateWithMissingTargetId: true,
                cancellationToken).ConfigureAwait(false);
            var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            var state = woken.Status == AgentStatus.Running ? AgentLifecycleState.Active : AgentLifecycleState.Idle;
            _activeSessions[agentId] = woken.Id;
            createdProfile = BuildProfile(registration, agentId, state, now);
            SaveProfile(createdProfile);
        }
        finally
        {
            gate.Release();
        }

        await FlushAndPublishWakeAsync(agentId, woken, createdProfile, cancellationToken).ConfigureAwait(false);
        return woken;
    }

    private async Task<IAgent> WakeCoreAsync(AgentId id, SessionId? targetSessionId, CancellationToken cancellationToken)
    {
        IAgent result;
        AgentProfile? wokenProfile = null;
        var gate = LockFor(id);
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var profile = GetWithSessions(id)
                ?? throw new InvalidOperationException($"agent profile \"{id}\" not found");
            if (profile.State == AgentLifecycleState.Disposed)
                throw new InvalidOperationException($"agent profile \"{id}\" is disposed");

            var agents = Ctx.Get<AgentRegistry>(AgentRegistry.ServiceName, false)
                ?? throw new InvalidOperationException("persistent agent manager requires the agents service");

            if (targetSessionId is { } explicitSessionId)
            {
                if (agents.Get(explicitSessionId) is { } liveSession)
                {
                    if (liveSession.AgentId != id)
                        throw new InvalidOperationException($"session \"{explicitSessionId}\" belongs to agent \"{liveSession.AgentId}\", not \"{id}\"");
                    UpdateProfileOnWake(profile, liveSession, preserveExistingActive: true, agents);
                    result = liveSession;
                }
                else
                {
                    var persistence = Ctx.Get<ISessionPersistence>(ISessionPersistence.ServiceName, false);
                    var stat = persistence?.Stat(explicitSessionId)
                        ?? throw new InvalidOperationException($"session \"{explicitSessionId}\" for agent \"{id}\" is not persisted");
                    var ownsSession = stat.Header.AgentId is { } owner
                        ? owner == id
                        : (profile.SessionIds.Contains(explicitSessionId) || profile.ActiveSessionId == explicitSessionId);
                    if (!ownsSession)
                        throw new InvalidOperationException($"session \"{explicitSessionId}\" does not belong to agent \"{id}\"");

                    var resolvedOptions = ResolveAgentOptions(profile.Options);
                    var resumed = await agents.Resume(
                        new ResumeAgentOptions(explicitSessionId, resolvedOptions, AgentId: profile.AgentId),
                        cancellationToken).ConfigureAwait(false);
                    var woken = resumed.Agent;
                    wokenProfile = UpdateProfileOnWake(profile, woken, preserveExistingActive: true, agents);
                    result = woken;
                }
            }
            else
            {
                var live = (profile.ActiveSessionId is { } activeSid ? agents.Get(activeSid) : null)
                    ?? agents.GetByAgent(id);
                if (live is not null)
                {
                    UpdateProfileOnWake(profile, live);
                    result = live;
                }
                else
                {
                    var woken = await OpenSessionAgentAsync(
                        agents,
                        profile.AgentId,
                        profile.ActiveSessionId,
                        profile.Cwd,
                        profile.Options,
                        profile.AgentPreset,
                        delegationDepth: null,
                        allowCreateWithMissingTargetId: false,
                        cancellationToken).ConfigureAwait(false);
                    wokenProfile = UpdateProfileOnWake(profile, woken);
                    result = woken;
                }
            }
        }
        finally
        {
            gate.Release();
        }

        await FlushAndPublishWakeAsync(id, result, wokenProfile, cancellationToken).ConfigureAwait(false);
        return result;
    }

    private async Task FlushAndPublishWakeAsync(AgentId id, IAgent woken, AgentProfile? wokenProfile, CancellationToken cancellationToken)
    {
        if (Ctx.Get<IAgentMessageBus>(IAgentMessageBus.ServiceName, false) is not { } bus)
            return;
        if (bus.PeekOffline(id).Count > 0)
            await bus.FlushOfflineAsync(id, cancellationToken).ConfigureAwait(false);
        if (wokenProfile is not null)
        {
            await bus.PublishEventAsync(
                new AgentRuntimeEvent(
                    $"evt-{Guid.NewGuid():N}",
                    id,
                    woken.Id,
                    AgentRuntimeEventKind.AgentWoken,
                    $"Agent '{wokenProfile.Name}' woken",
                    DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()),
                cancellationToken).ConfigureAwait(false);
        }
    }

    private static AgentProfile BuildProfile(
        AgentProfileRegistration registration,
        AgentId agentId,
        AgentLifecycleState state,
        long timestamp)
        => new(
            agentId,
            registration.Name,
            registration.Description,
            registration.BackendKind,
            ActiveSessionId: null,
            SessionIds: [],
            state,
            registration.TargetMachine,
            registration.TargetUri,
            registration.Cwd,
            registration.Options,
            registration.AgentPreset,
            timestamp,
            timestamp,
            registration.Capabilities,
            registration.Metadata);

    public async Task SuspendAsync(AgentId id, CancellationToken cancellationToken = default)
    {
        var currentAgents = Ctx.Get<AgentRegistry>(AgentRegistry.ServiceName, false);
        if (currentAgents?.CurrentInitiator() is { } initiator && initiator.AgentId == id)
            throw new InvalidOperationException($"agent \"{id}\" cannot suspend itself from within its own running turn");

        AgentProfile updated;
        long now;
        var gate = LockFor(id);
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var profile = GetWithSessions(id)
                ?? throw new InvalidOperationException($"agent profile \"{id}\" not found");
            var agents = Ctx.Get<AgentRegistry>(AgentRegistry.ServiceName, false);
            _suspending[id] = 0;
            try
            {
                if (agents is not null)
                {
                    foreach (var live in agents.ListByAgent(id))
                    {
                        if (live.Status == AgentStatus.Running)
                        {
                            live.Cancel(new AgentCancelCause.Disposed(), keepInbox: true);
                            await live.WhenIdle().WaitAsync(cancellationToken).ConfigureAwait(false);
                        }
                        agents.Remove(live.Id);
                    }
                }
            }
            finally
            {
                _suspending.TryRemove(id, out _);
            }

            now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            updated = profile with
            {
                State = AgentLifecycleState.Suspended,
                UpdatedAt = now,
            };
            SaveProfile(updated);
        }
        finally
        {
            gate.Release();
        }

        if (Ctx.Get<IAgentMessageBus>(IAgentMessageBus.ServiceName, false) is { } bus)
        {
            await bus.PublishEventAsync(
                new AgentRuntimeEvent(
                    $"evt-{Guid.NewGuid():N}",
                    id,
                    TryGetActiveSession(id) ?? updated.ActiveSessionId,
                    AgentRuntimeEventKind.AgentSuspended,
                    $"Agent '{updated.Name}' suspended",
                    now),
                cancellationToken).ConfigureAwait(false);
        }
    }

    public async Task<AgentProfile> AttachSessionAsync(AgentId id, SessionId sessionId, CancellationToken cancellationToken = default)
    {
        var gate = LockFor(id);
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var profile = GetWithSessions(id)
                ?? throw new InvalidOperationException($"agent profile \"{id}\" not found");
            AssignSessionOwner(id, sessionId);
            _activeSessions[id] = sessionId;

            var agents = Ctx.Get<AgentRegistry>(AgentRegistry.ServiceName, false);
            var live = agents?.Get(sessionId);
            var nextState = live is not null
                ? (live.Status == AgentStatus.Running ? AgentLifecycleState.Active : AgentLifecycleState.Idle)
                : profile.State;

            if (profile.State != nextState)
            {
                SaveProfile(profile with
                {
                    State = nextState,
                    UpdatedAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                });
            }
            return GetWithSessions(id)!;
        }
        finally
        {
            gate.Release();
        }
    }

    public async Task<bool> DeleteAsync(AgentId id, CancellationToken cancellationToken = default)
    {
        var currentAgents = Ctx.Get<AgentRegistry>(AgentRegistry.ServiceName, false);
        if (currentAgents?.CurrentInitiator() is { } initiator && initiator.AgentId == id)
            throw new InvalidOperationException($"agent \"{id}\" cannot delete itself from within its own running turn");

        var deleted = false;
        var gate = LockFor(id);
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (Get(id) is null)
                return false;
            var agents = Ctx.Get<AgentRegistry>(AgentRegistry.ServiceName, false);
            _suspending[id] = 0;
            try
            {
                if (agents is not null)
                {
                    foreach (var live in agents.ListByAgent(id))
                    {
                        if (live.Status == AgentStatus.Running)
                        {
                            live.Cancel(new AgentCancelCause.Disposed(), keepInbox: false);
                            await live.WhenIdle().WaitAsync(cancellationToken).ConfigureAwait(false);
                        }
                        agents.Remove(live.Id);
                    }
                }
            }
            finally
            {
                _suspending.TryRemove(id, out _);
            }

            _ = Ctx.Get<IOfflineMailboxStore>(IOfflineMailboxStore.ServiceName, false)?.Drain(id);
            deleted = DeleteProfile(id);
            return deleted;
        }
        finally
        {
            gate.Release();
            if (deleted)
            {
                _activeSessions.TryRemove(id, out _);
                _agentLocks.TryRemove(id, out _);
            }
        }
    }

    private async Task<IAgent> OpenSessionAgentAsync(
        AgentRegistry agents,
        AgentId agentId,
        SessionId? activeSessionId,
        string? cwd,
        AgentOptions? configuredOptions,
        string? agentPreset,
        int? delegationDepth,
        bool allowCreateWithMissingTargetId,
        CancellationToken cancellationToken)
    {
        var persistence = Ctx.Get<ISessionPersistence>(ISessionPersistence.ServiceName, false);
        var sessions = Ctx.Get<SessionStore>(SessionStore.ServiceName, false);
        var resolvedOptions = ResolveAgentOptions(configuredOptions);

        if (activeSessionId is { } targetSessionId)
        {
            if (agents.Get(targetSessionId) is { } liveSession)
                return liveSession;
            if (persistence?.Stat(targetSessionId) is not null)
            {
                var resumed = await agents.Resume(
                    new ResumeAgentOptions(targetSessionId, resolvedOptions, AgentId: agentId),
                    cancellationToken).ConfigureAwait(false);
                return resumed.Agent;
            }
            if (allowCreateWithMissingTargetId && sessions?.Get(targetSessionId) is null)
            {
                var createdWithId = await agents.Create(
                    new CreateAgentOptions(
                        SessionId: targetSessionId,
                        Cwd: cwd,
                        AgentOptions: resolvedOptions,
                        AgentPreset: agentPreset,
                        AgentId: agentId,
                        DelegationDepth: delegationDepth),
                    cancellationToken).ConfigureAwait(false);
                return createdWithId.Agent;
            }
        }

        var created = await agents.Create(
            new CreateAgentOptions(
                Cwd: cwd,
                AgentOptions: resolvedOptions,
                AgentPreset: agentPreset,
                AgentId: agentId,
                DelegationDepth: delegationDepth),
            cancellationToken).ConfigureAwait(false);
        return created.Agent;
    }

    private AgentOptions? ResolveAgentOptions(AgentOptions? configured)
    {
        if (configured is { Provider.Length: > 0, Model.Length: > 0 })
            return configured;
        var harnessOptions = Ctx.GetProp("harnessOptions") as HarnessOptions;
        var settingsDefault = harnessOptions is not null
            ? HarnessSettings.Load(harnessOptions.Home).ResolveDefaultModel()
            : null;
        var provider = !string.IsNullOrWhiteSpace(configured?.Provider)
            ? configured.Provider
            : harnessOptions?.Provider ?? settingsDefault?.Provider;
        var model = !string.IsNullOrWhiteSpace(configured?.Model)
            ? configured.Model
            : harnessOptions?.Model ?? settingsDefault?.Model;
        if (string.IsNullOrWhiteSpace(provider) && string.IsNullOrWhiteSpace(model))
            return configured;
        return new AgentOptions(provider, model, configured?.ReasoningEffort, configured?.MaxTokens);
    }

    private AgentProfile UpdateProfileOnWake(
        AgentProfile profile,
        IAgent agent,
        bool preserveExistingActive = false,
        AgentRegistry? agents = null)
    {
        if (!preserveExistingActive || !_activeSessions.ContainsKey(profile.AgentId))
            _activeSessions[profile.AgentId] = agent.Id;
        var isRunning = agents is not null
            ? agents.ListByAgent(profile.AgentId).Any(live => live.Status == AgentStatus.Running)
            : agent.Status == AgentStatus.Running;
        var nextState = isRunning ? AgentLifecycleState.Active : AgentLifecycleState.Idle;
        if (profile.State == nextState)
            return ApplyActiveOverride(profile);

        var updated = profile with
        {
            State = nextState,
            UpdatedAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
        };
        SaveProfile(updated);
        return GetWithSessions(profile.AgentId) ?? ApplyActiveOverride(updated);
    }

    private void AssignSessionOwner(AgentId id, SessionId sessionId)
    {
        var session = Ctx.Get<SessionStore>(SessionStore.ServiceName, false)?.Get(sessionId);
        session?.AssignAgent(id);
        var persistence = Ctx.Get<ISessionPersistence>(ISessionPersistence.ServiceName, false);
        persistence?.AssignAgent(sessionId, id);
        var createdAt = session?.Header.CreatedAt ?? persistence?.Stat(sessionId)?.Header.CreatedAt ?? 0;
        Ctx.Get<IAgentDirectoryStore>(IAgentDirectoryStore.ServiceName, false)?.TrackSessionOwnership(id, sessionId, createdAt);
    }

    private AgentProfile EnrichProfile(AgentProfile profile)
    {
        var headers = new Dictionary<SessionId, long>();
        if (Ctx.Get<ISessionPersistence>(ISessionPersistence.ServiceName, false) is { } persistence)
        {
            foreach (var snapshot in persistence.List())
            {
                if (snapshot.Header.AgentId == profile.AgentId)
                    headers[snapshot.Header.Id] = snapshot.Header.CreatedAt;
            }
        }
        if (Ctx.Get<SessionStore>(SessionStore.ServiceName, false) is { } sessions)
        {
            foreach (var session in sessions.List())
            {
                if (session.Header.AgentId == profile.AgentId)
                    headers[session.Id] = session.Header.CreatedAt;
            }
        }
        var sessionIds = headers
            .OrderBy(pair => pair.Value)
            .ThenBy(pair => pair.Key.Value, StringComparer.Ordinal)
            .Select(pair => pair.Key)
            .ToList();
        var enriched = profile with
        {
            SessionIds = sessionIds,
            ActiveSessionId = sessionIds.Count > 0 ? sessionIds[^1] : null,
        };
        return ApplyActiveOverride(enriched);
    }

    private AgentProfile ApplyActiveOverride(AgentProfile profile)
    {
        if (!_activeSessions.TryGetValue(profile.AgentId, out var activeSessionId))
            return profile;
        if (profile.SessionIds.Contains(activeSessionId)
            || Ctx.Get<AgentRegistry>(AgentRegistry.ServiceName, false)?.Get(activeSessionId)?.AgentId == profile.AgentId
            || Ctx.Get<SessionStore>(SessionStore.ServiceName, false)?.Get(activeSessionId)?.Header.AgentId == profile.AgentId
            || Ctx.Get<ISessionPersistence>(ISessionPersistence.ServiceName, false)?.Stat(activeSessionId)?.Header.AgentId == profile.AgentId)
        {
            return profile with { ActiveSessionId = activeSessionId };
        }
        return profile;
    }

    private void OnSessionDeleted(SessionDeletedNotification notification)
    {
        foreach (var (agentId, sessionId) in _activeSessions)
        {
            if (sessionId == notification.SessionId)
                _activeSessions.TryRemove(new KeyValuePair<AgentId, SessionId>(agentId, sessionId));
        }
    }

    private void OnAgentDisposed(AgentDisposedNotification notification)
    {
        var agent = notification.Agent;
        if (_suspending.ContainsKey(agent.AgentId))
            return;
        var agents = Ctx.Get<AgentRegistry>(AgentRegistry.ServiceName, false);
        if (agents?.ListByAgent(agent.AgentId).Count > 0)
            return;
        var profile = Get(agent.AgentId);
        if (profile is null || profile.State == AgentLifecycleState.Disposed)
        {
            _agentLocks.TryRemove(agent.AgentId, out _);
            return;
        }
        if (profile.State == AgentLifecycleState.Suspended)
            return;
        SaveProfile(profile with
        {
            State = AgentLifecycleState.Suspended,
            UpdatedAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
        });
    }

    private SemaphoreSlim LockFor(AgentId id) => _agentLocks.GetOrAdd(id, static _ => new SemaphoreSlim(1, 1));

    private void SaveProfile(AgentProfile profile)
    {
        if (Ctx.Get<IAgentDirectoryStore>(IAgentDirectoryStore.ServiceName, false) is { } store)
        {
            store.Save(profile);
            return;
        }
        lock (_fallbackGate)
            _fallbackProfiles[profile.AgentId] = profile;
    }

    private bool DeleteProfile(AgentId id)
    {
        if (Ctx.Get<IAgentDirectoryStore>(IAgentDirectoryStore.ServiceName, false) is { } store)
            return store.Delete(id);
        lock (_fallbackGate)
            return _fallbackProfiles.Remove(id);
    }
}
