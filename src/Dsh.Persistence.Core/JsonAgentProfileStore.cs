using Dsh.Core;
using Dsh.Llm;
using Dsh.Runtime;

namespace Dsh.Persistence;

/** Persists long-lived agent profile index entries under `<home>/agents/profiles.json` using atomic owner-only writes (`SessionLogHeader.AgentId` remains authoritative for session ownership). */
public sealed class JsonAgentProfileStore : Service, IAgentDirectoryStore
{
    private const string ProfilesFileName = "profiles.json";

    private readonly Lock _gate = new();
    private readonly StampedJsonFile<List<AgentProfile>> _file;
    private readonly Dictionary<AgentId, AgentProfile> _profiles = [];
    private readonly Dictionary<SessionId, AgentId> _bySession = [];

    public JsonAgentProfileStore(Context ctx, string? agentsRootPath = null)
        : base(ctx, IAgentDirectoryStore.ServiceName)
    {
        var agentsRoot = agentsRootPath
            ?? DshPaths.FromContext(ctx)?.Path("agents")
            ?? throw new InvalidOperationException("dshPaths/dshHomePath is required for JsonAgentProfileStore");
        _file = new StampedJsonFile<List<AgentProfile>>(
            Path.Combine(agentsRoot, ProfilesFileName),
            DshPersistenceJsonContext.Default.ListAgentProfile,
            static () => []);
        Load();
    }

    public AgentProfile? Get(AgentId id)
    {
        lock (_gate)
        {
            EnsureCurrentLocked();
            return _profiles.GetValueOrDefault(id);
        }
    }

    public AgentProfile? FindBySession(SessionId sessionId)
    {
        lock (_gate)
        {
            EnsureCurrentLocked();
            return _bySession.TryGetValue(sessionId, out var agentId)
                ? _profiles.GetValueOrDefault(agentId)
                : null;
        }
    }

    public IReadOnlyList<AgentProfile> List()
    {
        lock (_gate)
        {
            EnsureCurrentLocked();
            return SnapshotSortedLocked();
        }
    }

    public void Save(AgentProfile profile)
    {
        ArgumentNullException.ThrowIfNull(profile);
        lock (_gate)
        {
            using var fileLock = _file.AcquireLock();
            if (!_file.MatchesDiskStamp())
                ReloadLocked();
            IndexProfileLocked(profile);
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
            if (!_profiles.Remove(id, out var existing))
                return false;
            UnindexProfileLocked(existing);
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

    private void ApplyLoadedLocked(List<AgentProfile> loaded)
    {
        _profiles.Clear();
        _bySession.Clear();
        foreach (var profile in loaded)
            IndexProfileLocked(profile);
    }

    private void IndexProfileLocked(AgentProfile profile)
    {
        if (_profiles.TryGetValue(profile.AgentId, out var existing))
            UnindexProfileLocked(existing);
        _profiles[profile.AgentId] = profile;
        if (profile.ActiveSessionId is { } activeSid)
            _bySession[activeSid] = profile.AgentId;
        foreach (var sid in profile.SessionIds)
            _bySession[sid] = profile.AgentId;
    }

    private void UnindexProfileLocked(AgentProfile profile)
    {
        if (profile.ActiveSessionId is { } activeSid
            && _bySession.TryGetValue(activeSid, out var activeOwner)
            && activeOwner == profile.AgentId)
        {
            _bySession.Remove(activeSid);
        }
        foreach (var sid in profile.SessionIds)
        {
            if (_bySession.TryGetValue(sid, out var owner) && owner == profile.AgentId)
                _bySession.Remove(sid);
        }
    }

    private List<AgentProfile> SnapshotSortedLocked()
        =>
        [
            .. _profiles.Values
                .OrderBy(profile => profile.CreatedAt)
                .ThenBy(profile => profile.AgentId.Value, StringComparer.Ordinal),
        ];
}
