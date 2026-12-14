using Dsh.Core;
using Dsh.Llm;
using Dsh.Runtime;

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
public sealed class JsonAgentProfileStore : Service, IAgentDirectoryStore
{
    private const string ProfilesFileName = "profiles.json";

    private readonly Lock _gate = new();
    private readonly StampedJsonFile<List<PersistedAgentProfile>> _file;
    private readonly Dictionary<AgentId, PersistedAgentProfile> _profiles = [];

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
        Load();
    }

    public AgentProfile? Get(AgentId id)
    {
        PersistedAgentProfile? entry;
        lock (_gate)
        {
            EnsureCurrentLocked();
            entry = _profiles.GetValueOrDefault(id);
        }
        if (entry is null)
            return null;
        var owned = CollectOwnedSessions(id);
        return ToPublic(entry, owned);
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
        var sessionsByAgent = CollectAllOwnedSessions();
        return
        [
            .. entries.Select(entry => ToPublic(
                entry,
                sessionsByAgent.TryGetValue(entry.AgentId, out var owned) ? owned : [])),
        ];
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

    private List<SessionId> CollectOwnedSessions(AgentId agentId)
    {
        var headers = new Dictionary<SessionId, long>();
        if (Ctx.Get<ISessionPersistence>(ISessionPersistence.ServiceName, false) is { } persistence)
        {
            foreach (var snapshot in persistence.List())
            {
                if (snapshot.Header.AgentId == agentId)
                    headers[snapshot.Header.Id] = snapshot.Header.CreatedAt;
            }
        }
        if (Ctx.Get<SessionStore>(SessionStore.ServiceName, false) is { } sessions)
        {
            foreach (var session in sessions.List())
            {
                if (session.Header.AgentId == agentId)
                    headers[session.Id] = session.Header.CreatedAt;
            }
        }
        return headers
            .OrderBy(pair => pair.Value)
            .ThenBy(pair => pair.Key.Value, StringComparer.Ordinal)
            .Select(pair => pair.Key)
            .ToList();
    }

    private Dictionary<AgentId, List<SessionId>> CollectAllOwnedSessions()
    {
        var headers = new Dictionary<SessionId, (AgentId AgentId, long CreatedAt)>();
        if (Ctx.Get<ISessionPersistence>(ISessionPersistence.ServiceName, false) is { } persistence)
        {
            foreach (var snapshot in persistence.List())
            {
                if (snapshot.Header.AgentId is { } owner)
                    headers[snapshot.Header.Id] = (owner, snapshot.Header.CreatedAt);
            }
        }
        if (Ctx.Get<SessionStore>(SessionStore.ServiceName, false) is { } sessions)
        {
            foreach (var session in sessions.List())
            {
                if (session.Header.AgentId is { } owner)
                    headers[session.Id] = (owner, session.Header.CreatedAt);
            }
        }

        var grouped = new Dictionary<AgentId, List<(SessionId Id, long CreatedAt)>>();
        foreach (var (sessionId, (agentId, createdAt)) in headers)
        {
            if (!grouped.TryGetValue(agentId, out var list))
            {
                list = [];
                grouped[agentId] = list;
            }
            list.Add((sessionId, createdAt));
        }

        var result = new Dictionary<AgentId, List<SessionId>>(grouped.Count);
        foreach (var (agentId, list) in grouped)
        {
            result[agentId] = list
                .OrderBy(item => item.CreatedAt)
                .ThenBy(item => item.Id.Value, StringComparer.Ordinal)
                .Select(item => item.Id)
                .ToList();
        }
        return result;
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
