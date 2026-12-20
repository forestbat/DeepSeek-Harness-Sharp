using Dsh.Llm;
using Dsh.Runtime;
using Dsh.Runtime.Events;

namespace Dsh.Core;

/**
 * Maintains an incremental in-memory session-to-agent ownership index derived from `SessionLogHeader.AgentId`.
 * Seeds at most once from live and persisted headers, updates on session notifications, and prunes missing sessions during full listing outside locks.
 */
public sealed class SessionOwnershipIndex : IDisposable
{
    public const string ServiceName = "sessionOwnershipIndex";

    private readonly Context _ctx;
    private readonly Lock _gate = new();
    private readonly Dictionary<SessionId, (AgentId AgentId, long CreatedAt, long Sequence)> _sessionOwners = [];
    private readonly Dictionary<AgentId, HashSet<SessionId>> _sessionsByAgent = [];
    private long _nextSequence;
    private readonly Func<bool> _unsubCreated;
    private readonly Func<bool> _unsubAssigned;
    private readonly Func<bool> _unsubDisposed;
    private readonly Func<bool> _unsubDeleted;
    private readonly EffectHandle? _serviceHandle;
    private bool _seeded;
    private bool _disposed;

    public SessionOwnershipIndex(Context ctx, bool provideService = false)
    {
        ArgumentNullException.ThrowIfNull(ctx);
        _ctx = ctx;
        if (provideService && ctx.Get<SessionOwnershipIndex>(ServiceName, false) is null)
            _serviceHandle = ctx.Provide(ServiceName, this);
        _unsubCreated = ctx.On<SessionCreatedNotification>(OnSessionCreated);
        _unsubAssigned = ctx.On<SessionAgentAssignedNotification>(OnSessionAssigned);
        _unsubDisposed = ctx.On<SessionDisposedNotification>(OnSessionDisposed);
        _unsubDeleted = ctx.On<SessionDeletedNotification>(notification => RemoveIndexedSession(notification.SessionId));
    }

    public static SessionOwnershipIndex? ResolveShared(Context ctx)
        => ctx.Get<SessionOwnershipIndex>(ServiceName, false);

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        _unsubCreated();
        _unsubAssigned();
        _unsubDisposed();
        _unsubDeleted();
        _serviceHandle?.Dispose();
    }

    public void Track(AgentId agentId, SessionId sessionId, long createdAt)
    {
        lock (_gate)
        {
            if (!_seeded)
                return;
            RecordSessionLocked(sessionId, agentId, createdAt);
        }
    }

    /** Returns cached owned session IDs for one agent without performing any per-session disk Stat IO. */
    public List<SessionId> OwnedSessions(AgentId agentId)
    {
        lock (_gate)
        {
            EnsureSeededLocked();
            if (!_sessionsByAgent.TryGetValue(agentId, out var ids) || ids.Count == 0)
                return [];
            return SortIdsLocked(ids);
        }
    }

    /** Returns the cached owning agent for one session in O(1) without performing any per-session disk Stat IO. */
    public AgentId? TryGetOwner(SessionId sessionId)
    {
        lock (_gate)
        {
            EnsureSeededLocked();
            return _sessionOwners.TryGetValue(sessionId, out var entry) ? entry.AgentId : null;
        }
    }

    /** Enumerates owned sessions across all agents and prunes externally deleted persisted sessions outside the lock. */
    public Dictionary<AgentId, List<SessionId>> AllOwnedSessions()
    {
        var sessions = _ctx.Get<SessionStore>(SessionStore.ServiceName, false);
        var persistence = _ctx.Get<ISessionPersistence>(ISessionPersistence.ServiceName, false);
        List<(SessionId Id, long CreatedAt)> toVerify;
        lock (_gate)
        {
            EnsureSeededLocked();
            toVerify = persistence is null
                ? []
                :
                [
                    .. _sessionOwners
                        .Where(pair => sessions?.Get(pair.Key) is null)
                        .Select(pair => (pair.Key, pair.Value.CreatedAt)),
                ];
        }

        List<(SessionId Id, long CreatedAt)>? missing = null;
        if (persistence is not null && toVerify.Count > 0)
        {
            foreach (var (id, createdAt) in toVerify)
            {
                if (sessions?.Get(id) is null && persistence.Stat(id) is null)
                    (missing ??= []).Add((id, createdAt));
            }
        }

        lock (_gate)
        {
            if (missing is not null)
            {
                foreach (var (staleId, createdAt) in missing)
                {
                    if (_sessionOwners.TryGetValue(staleId, out var current) && current.CreatedAt == createdAt)
                        RemoveSessionLocked(staleId);
                }
            }

            var result = new Dictionary<AgentId, List<SessionId>>(_sessionsByAgent.Count);
            foreach (var (agentId, ids) in _sessionsByAgent)
            {
                if (ids.Count > 0)
                    result[agentId] = SortIdsLocked(ids);
            }
            return result;
        }
    }

    private List<SessionId> SortIdsLocked(HashSet<SessionId> ids)
        => ids
            .OrderBy(id => _sessionOwners[id].CreatedAt)
            .ThenBy(id => _sessionOwners[id].Sequence)
            .ThenBy(id => id.Value, StringComparer.Ordinal)
            .ToList();

    private void OnSessionCreated(SessionCreatedNotification notification)
    {
        var session = notification.Session;
        if (session.Header.AgentId is not { } agentId)
            return;
        lock (_gate)
        {
            if (_seeded)
                RecordSessionLocked(session.Id, agentId, session.Header.CreatedAt);
        }
    }

    private void OnSessionAssigned(SessionAgentAssignedNotification notification)
    {
        lock (_gate)
        {
            if (_seeded)
                RecordSessionLocked(notification.Session.Id, notification.AgentId, notification.Session.Header.CreatedAt);
        }
    }

    private void OnSessionDisposed(SessionDisposedNotification notification)
    {
        var session = notification.Session;
        lock (_gate)
        {
            if (!_seeded || !_sessionOwners.ContainsKey(session.Id))
                return;
        }
        if (_ctx.Get<ISessionPersistence>(ISessionPersistence.ServiceName, false)?.Stat(session.Id) is not null)
            return;
        RemoveIndexedSession(session.Id);
    }

    private void RemoveIndexedSession(SessionId sessionId)
    {
        lock (_gate)
        {
            if (_seeded)
                RemoveSessionLocked(sessionId);
        }
    }

    private void EnsureSeededLocked()
    {
        if (_seeded)
            return;
        _seeded = true;
        if (_ctx.Get<ISessionPersistence>(ISessionPersistence.ServiceName, false) is { } persistence)
        {
            foreach (var snapshot in persistence.List())
            {
                if (snapshot.Header.AgentId is { } owner)
                    RecordSessionLocked(snapshot.Header.Id, owner, snapshot.Header.CreatedAt);
            }
        }
        if (_ctx.Get<SessionStore>(SessionStore.ServiceName, false) is { } sessions)
        {
            foreach (var session in sessions.List())
            {
                if (session.Header.AgentId is { } owner)
                    RecordSessionLocked(session.Id, owner, session.Header.CreatedAt);
            }
        }
    }

    private void RecordSessionLocked(SessionId sessionId, AgentId agentId, long createdAt)
    {
        if (_sessionOwners.TryGetValue(sessionId, out var prior))
        {
            if (prior.AgentId != agentId)
                RemoveFromAgentLocked(prior.AgentId, sessionId);
            var sequence = prior.CreatedAt == createdAt ? prior.Sequence : ++_nextSequence;
            _sessionOwners[sessionId] = (agentId, createdAt, sequence);
        }
        else
        {
            _sessionOwners[sessionId] = (agentId, createdAt, ++_nextSequence);
        }
        if (!_sessionsByAgent.TryGetValue(agentId, out var set))
        {
            set = [];
            _sessionsByAgent[agentId] = set;
        }
        set.Add(sessionId);
    }

    private void RemoveSessionLocked(SessionId sessionId)
    {
        if (_sessionOwners.Remove(sessionId, out var prior))
            RemoveFromAgentLocked(prior.AgentId, sessionId);
    }

    private void RemoveFromAgentLocked(AgentId agentId, SessionId sessionId)
    {
        if (!_sessionsByAgent.TryGetValue(agentId, out var set))
            return;
        set.Remove(sessionId);
        if (set.Count == 0)
            _sessionsByAgent.Remove(agentId);
    }
}
