using Dsh.Core;
using Dsh.Llm;
using Dsh.Runtime;
using Dsh.Runtime.Events;

namespace Dsh.Persistence;

/** Disk-only profile metadata record; session ownership is derived exclusively from `SessionLogHeader.AgentId`. */
internal sealed record PersistedAgentProfile(
    AgentId AgentId,
    string Name,
    string? Description,
    AgentBackendKind BackendKind,
    AgentLifecycleState State,
    string? TargetMachine = null,
    string? TargetUri = null,
    string? Cwd = null,
    AgentOptions? Options = null,
    string? AgentPreset = null,
    long CreatedAt = 0,
    long UpdatedAt = 0,
    IReadOnlyList<string>? Capabilities = null,
    IReadOnlyDictionary<string, string>? Metadata = null);

/**
 * Persists agent identity metadata under `<home>/agents/profiles.json`.
 * Session membership (`SessionIds`, `ActiveSessionId`) is derived from `SessionLogHeader.AgentId` rather than dual-written.
 */
public sealed class JsonAgentProfileStore : Service, IAgentDirectoryStore, IDisposable
{
    private const string ProfilesFileName = "profiles.json";

    private readonly Lock _gate = new();
    private readonly Lock _ownershipGate = new();
    private readonly StampedJsonFile<List<PersistedAgentProfile>> _file;
    private readonly Dictionary<AgentId, PersistedAgentProfile> _profiles = [];
    private readonly Dictionary<SessionId, (AgentId AgentId, long CreatedAt)> _sessionOwners = [];
    private readonly Dictionary<AgentId, HashSet<SessionId>> _sessionsByAgent = [];
    private readonly Func<bool> _unsubCreated;
    private readonly Func<bool> _unsubAssigned;
    private readonly Func<bool> _unsubDisposed;
    private readonly Func<bool> _unsubDeleted;
    private ISessionPersistence? _subscribedPersistence;
    private bool _ownershipSeeded;
    private bool _disposed;

    public JsonAgentProfileStore(Context ctx, string? agentsRootPath = null)
        : base(ctx, IAgentDirectoryStore.ServiceName)
    {
        var agentsRoot = agentsRootPath
            ?? DshPaths.FromContext(ctx)?.Path("agents")
            ?? throw new InvalidOperationException("dshPaths/dshHomePath is required for JsonAgentProfileStore");
        _file = new StampedJsonFile<List<PersistedAgentProfile>>(
            Path.Combine(agentsRoot, ProfilesFileName),
            DshPersistenceJsonContext.Default.ListPersistedAgentProfile,
            static () => []);
        _unsubCreated = ctx.On<SessionCreatedNotification>(OnSessionCreated);
        _unsubAssigned = ctx.On<SessionAgentAssignedNotification>(OnSessionAssigned);
        _unsubDisposed = ctx.On<SessionDisposedNotification>(OnSessionDisposed);
        _unsubDeleted = ctx.On<SessionDeletedNotification>(OnSessionDeleted);
        Load();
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
        ISessionPersistence? subscribed;
        lock (_ownershipGate)
        {
            subscribed = _subscribedPersistence;
            _subscribedPersistence = null;
        }
        if (subscribed is not null)
            subscribed.Deleted -= OnPersistenceDeleted;
    }

    /** Returns persisted agent metadata in O(1) without scanning session directories. */
    public AgentProfile? Get(AgentId id)
    {
        PersistedAgentProfile? entry;
        lock (_gate)
        {
            EnsureCurrentLocked();
            entry = _profiles.GetValueOrDefault(id);
        }
        return entry is null ? null : ToPublic(entry, []);
    }

    /** Returns agent metadata plus derived owned sessions using the incremental in-memory ownership index. */
    public AgentProfile? GetWithSessions(AgentId id)
    {
        PersistedAgentProfile? entry;
        lock (_gate)
        {
            EnsureCurrentLocked();
            entry = _profiles.GetValueOrDefault(id);
        }
        if (entry is null)
            return null;
        return ToPublic(entry, GetOwnedSessionsIndexed(id));
    }

    public AgentProfile? FindBySession(SessionId sessionId)
    {
        var sessions = Ctx.Get<SessionStore>(SessionStore.ServiceName, false);
        var owner = sessions?.Get(sessionId)?.Header.AgentId
            ?? Ctx.Get<ISessionPersistence>(ISessionPersistence.ServiceName, false)?.Stat(sessionId)?.Header.AgentId;
        return owner is { } agentId ? Get(agentId) : null;
    }

    public IReadOnlyList<AgentProfile> List()
    {
        List<PersistedAgentProfile> entries;
        lock (_gate)
        {
            EnsureCurrentLocked();
            entries = SnapshotSortedLocked();
        }
        var sessionsByAgent = GetAllOwnedSessionsIndexed();
        return
        [
            .. entries.Select(entry => ToPublic(
                entry,
                sessionsByAgent.TryGetValue(entry.AgentId, out var owned) ? owned : [])),
        ];
    }

    public void TrackSessionOwnership(AgentId agentId, SessionId sessionId, long createdAt)
    {
        lock (_ownershipGate)
        {
            if (!_ownershipSeeded)
                return;
            RecordSessionLocked(sessionId, agentId, createdAt);
        }
    }

    public void Save(AgentProfile profile)
    {
        ArgumentNullException.ThrowIfNull(profile);
        var persisted = ToPersisted(profile);
        lock (_gate)
        {
            using var fileLock = _file.AcquireLock();
            if (!_file.MatchesDiskStamp())
                ReloadLocked();
            _profiles[persisted.AgentId] = persisted;
            _file.Write(SnapshotSortedLocked());
        }
    }

    public bool Delete(AgentId id)
    {
        lock (_gate)
        {
            using var fileLock = _file.AcquireLock();
            if (!_file.MatchesDiskStamp())
                ReloadLocked();
            if (!_profiles.Remove(id))
                return false;
            _file.Write(SnapshotSortedLocked());
            return true;
        }
    }

    private void Load()
    {
        if (!_file.ReadDiskStamp().Exists)
        {
            lock (_gate)
                _file.MarkMissing();
            return;
        }
        lock (_gate)
        {
            using var fileLock = _file.AcquireLock();
            ReloadLocked();
        }
    }

    private void EnsureCurrentLocked()
    {
        var (changed, loaded) = _file.Refresh();
        if (changed)
            ApplyLoadedLocked(loaded);
    }

    private void ReloadLocked() => ApplyLoadedLocked(_file.ReloadFromDisk());

    private void ApplyLoadedLocked(List<PersistedAgentProfile> loaded)
    {
        _profiles.Clear();
        foreach (var profile in loaded)
            _profiles[profile.AgentId] = profile;
    }

    private List<PersistedAgentProfile> SnapshotSortedLocked()
        =>
        [
            .. _profiles.Values
                .OrderBy(profile => profile.CreatedAt)
                .ThenBy(profile => profile.AgentId.Value, StringComparer.Ordinal),
        ];

    private void OnSessionCreated(SessionCreatedNotification notification)
    {
        var session = notification.Session;
        if (session.Header.AgentId is not { } agentId)
            return;
        lock (_ownershipGate)
        {
            if (_ownershipSeeded)
                RecordSessionLocked(session.Id, agentId, session.Header.CreatedAt);
        }
    }

    private void OnSessionAssigned(SessionAgentAssignedNotification notification)
    {
        lock (_ownershipGate)
        {
            if (_ownershipSeeded)
                RecordSessionLocked(notification.Session.Id, notification.AgentId, notification.Session.Header.CreatedAt);
        }
    }

    private void OnSessionDisposed(SessionDisposedNotification notification)
    {
        var session = notification.Session;
        lock (_ownershipGate)
        {
            if (!_ownershipSeeded || !_sessionOwners.ContainsKey(session.Id))
                return;
        }
        if (Ctx.Get<ISessionPersistence>(ISessionPersistence.ServiceName, false)?.Stat(session.Id) is not null)
            return;
        RemoveIndexedSession(session.Id);
    }

    private void OnSessionDeleted(SessionDeletedNotification notification)
        => RemoveIndexedSession(notification.SessionId);

    private void OnPersistenceDeleted(SessionId sessionId)
        => RemoveIndexedSession(sessionId);

    private void RemoveIndexedSession(SessionId sessionId)
    {
        lock (_ownershipGate)
        {
            if (!_ownershipSeeded)
                return;
            RemoveSessionLocked(sessionId);
        }
    }

    private List<SessionId> GetOwnedSessionsIndexed(AgentId agentId)
    {
        lock (_ownershipGate)
        {
            EnsureOwnershipIndexLocked();
            if (!_sessionsByAgent.TryGetValue(agentId, out var ids) || ids.Count == 0)
                return [];
            return ids
                .OrderBy(id => _sessionOwners[id].CreatedAt)
                .ThenBy(id => id.Value, StringComparer.Ordinal)
                .ToList();
        }
    }

    private Dictionary<AgentId, List<SessionId>> GetAllOwnedSessionsIndexed()
    {
        lock (_ownershipGate)
        {
            EnsureOwnershipIndexLocked();
            var result = new Dictionary<AgentId, List<SessionId>>(_sessionsByAgent.Count);
            foreach (var (agentId, ids) in _sessionsByAgent)
            {
                result[agentId] = ids
                    .OrderBy(id => _sessionOwners[id].CreatedAt)
                    .ThenBy(id => id.Value, StringComparer.Ordinal)
                    .ToList();
            }
            return result;
        }
    }

    private void EnsureOwnershipIndexLocked()
    {
        if (_ownershipSeeded)
            return;
        _ownershipSeeded = true;
        if (Ctx.Get<ISessionPersistence>(ISessionPersistence.ServiceName, false) is { } persistence)
        {
            if (!ReferenceEquals(_subscribedPersistence, persistence))
            {
                if (_subscribedPersistence is not null)
                    _subscribedPersistence.Deleted -= OnPersistenceDeleted;
                persistence.Deleted += OnPersistenceDeleted;
                _subscribedPersistence = persistence;
            }
            foreach (var snapshot in persistence.List())
            {
                if (snapshot.Header.AgentId is { } owner)
                    RecordSessionLocked(snapshot.Header.Id, owner, snapshot.Header.CreatedAt);
            }
        }
        if (Ctx.Get<SessionStore>(SessionStore.ServiceName, false) is { } sessions)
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

    private static PersistedAgentProfile ToPersisted(AgentProfile profile)
        => new(
            profile.AgentId,
            profile.Name,
            profile.Description,
            profile.BackendKind,
            profile.State,
            profile.TargetMachine,
            profile.TargetUri,
            profile.Cwd,
            profile.Options,
            profile.AgentPreset,
            profile.CreatedAt,
            profile.UpdatedAt,
            profile.Capabilities,
            profile.Metadata);

    private static AgentProfile ToPublic(PersistedAgentProfile persisted, IReadOnlyList<SessionId> sessionIds)
        => new(
            persisted.AgentId,
            persisted.Name,
            persisted.Description,
            persisted.BackendKind,
            sessionIds.Count > 0 ? sessionIds[^1] : null,
            sessionIds,
            persisted.State,
            persisted.TargetMachine,
            persisted.TargetUri,
            persisted.Cwd,
            persisted.Options,
            persisted.AgentPreset,
            persisted.CreatedAt,
            persisted.UpdatedAt,
            persisted.Capabilities,
            persisted.Metadata);
}
