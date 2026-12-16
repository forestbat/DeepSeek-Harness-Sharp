using Dsh.Llm;
using Dsh.Runtime;
using Dsh.Runtime.Events;

namespace Dsh.Core;

/**
 * Maintains an incremental in-memory session-to-agent ownership index derived from `SessionLogHeader.AgentId`.
 * Seeds at most once from live and persisted headers, updates on session notifications, and prunes missing sessions on read.
 */
public sealed class SessionOwnershipIndex : IDisposable
{
    private readonly Context _ctx;
    private readonly Lock _gate = new();
    private readonly Dictionary<SessionId, (AgentId AgentId, long CreatedAt)> _sessionOwners = [];
    private readonly Dictionary<AgentId, HashSet<SessionId>> _sessionsByAgent = [];
    private readonly Func<bool> _unsubCreated;
    private readonly Func<bool> _unsubAssigned;
    private readonly Func<bool> _unsubDisposed;
    private readonly Func<bool> _unsubDeleted;
    private bool _seeded;
    private bool _disposed;

    public SessionOwnershipIndex(Context ctx)
    {
        ArgumentNullException.ThrowIfNull(ctx);
        _ctx = ctx;
        _unsubCreated = ctx.On<SessionCreatedNotification>(OnSessionCreated);
        _unsubAssigned = ctx.On<SessionAgentAssignedNotification>(OnSessionAssigned);
        _unsubDisposed = ctx.On<SessionDisposedNotification>(OnSessionDisposed);
        _unsubDeleted = ctx.On<SessionDeletedNotification>(notification => RemoveIndexedSession(notification.SessionId));
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        _unsubCreated();
        _unsubAssigned();
        _unsubDisposed();
        _unsubDeleted();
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

    public List<SessionId> OwnedSessions(AgentId agentId)
    {
        var sessions = _ctx.Get<SessionStore>(SessionStore.ServiceName, false);
        var persistence = _ctx.Get<ISessionPersistence>(ISessionPersistence.ServiceName, false);
        lock (_gate)
        {
            EnsureSeededLocked();
            if (!_sessionsByAgent.TryGetValue(agentId, out var ids) || ids.Count == 0)
                return [];
            return PruneAndSortLocked(ids, sessions, persistence);
        }
    }

    public Dictionary<AgentId, List<SessionId>> AllOwnedSessions()
    {
        var sessions = _ctx.Get<SessionStore>(SessionStore.ServiceName, false);
        var persistence = _ctx.Get<ISessionPersistence>(ISessionPersistence.ServiceName, false);
        lock (_gate)
        {
            EnsureSeededLocked();
            var result = new Dictionary<AgentId, List<SessionId>>(_sessionsByAgent.Count);
            foreach (var (agentId, ids) in _sessionsByAgent.ToList())
            {
                var sorted = PruneAndSortLocked(ids, sessions, persistence);
                if (sorted.Count > 0)
                    result[agentId] = sorted;
            }
            return result;
        }
    }

    private List<SessionId> PruneAndSortLocked(HashSet<SessionId> ids, SessionStore? sessions, ISessionPersistence? persistence)
    {
        List<SessionId>? missing = null;
        foreach (var id in ids)
        {
            var isLive = sessions?.Get(id) is not null;
            if (!isLive && persistence is not null && persistence.Stat(id) is null)
                (missing ??= []).Add(id);
        }
        if (missing is not null)
        {
            foreach (var staleId in missing)
                RemoveSessionLocked(staleId);
        }
        if (ids.Count == 0)
            return [];
        return ids
            .OrderBy(id => _sessionOwners[id].CreatedAt)
            .ThenBy(id => id.Value, StringComparer.Ordinal)
            .ToList();
    }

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
        if (_sessionOwners.TryGetValue(sessionId, out var prior) && prior.AgentId != agentId)
            RemoveFromAgentLocked(prior.AgentId, sessionId);
        _sessionOwners[sessionId] = (agentId, createdAt);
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
