using Dsh.Core;
using Dsh.Llm;
using Dsh.Runtime;

namespace Dsh.Schedule;

public sealed record ScheduleWakeEntry(
    AgentId AgentId,
    SessionId SessionId,
    long DueAtMs,
    string? Cwd = null);

/** Persists the earliest due reminder timestamp per agent/session at `<home>/schedules/wake-index.json`. */
public sealed class ScheduleWakeIndex
{
    public static readonly TimeSpan MaxRescanInterval = TimeSpan.FromSeconds(60);

    private readonly Lock _gate = new();
    private readonly string? _indexFilePath;
    private readonly List<ScheduleWakeEntry> _entries = [];
    private FileStatStamp? _lastStamp;

    public bool IsPersisted => _indexFilePath is not null;

    public ScheduleWakeIndex(string? indexFilePath = null)
    {
        _indexFilePath = indexFilePath;
        lock (_gate)
            ReloadIfPersistedLocked();
    }

    private string? LockFilePath => _indexFilePath is null ? null : $"{_indexFilePath}.lock";

    public IReadOnlyList<ScheduleWakeEntry> List()
    {
        lock (_gate)
        {
            ReloadIfPersistedLocked();
            return [.. _entries.OrderBy(entry => entry.DueAtMs)];
        }
    }

    public ScheduleWakeEntry? Get(AgentId agentId, SessionId sessionId)
    {
        lock (_gate)
        {
            ReloadIfPersistedLocked();
            return _entries.Find(entry => entry.AgentId == agentId && entry.SessionId == sessionId);
        }
    }

    public void Upsert(ScheduleWakeEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        lock (_gate)
        {
            using var fileLock = AcquireFileLock(createDirectory: true);
            if (fileLock is not null && _lastStamp != OwnerOnlyAtomicFile.ReadStatStamp(_indexFilePath))
                LoadLocked();

            var index = _entries.FindIndex(item => item.SessionId == entry.SessionId);
            if (index >= 0)
            {
                if (_entries[index] == entry)
                    return;
                _entries[index] = entry;
            }
            else
            {
                _entries.Add(entry);
            }
            PersistLocked();
        }
    }

    public bool Remove(AgentId agentId, SessionId sessionId)
    {
        lock (_gate)
        {
            using var fileLock = AcquireFileLock(createDirectory: true);
            if (fileLock is not null && _lastStamp != OwnerOnlyAtomicFile.ReadStatStamp(_indexFilePath))
                LoadLocked();

            var removed = _entries.RemoveAll(item => item.AgentId == agentId && item.SessionId == sessionId);
            if (removed == 0)
                return false;
            PersistLocked();
            return true;
        }
    }

    public bool RemoveBySession(SessionId sessionId)
    {
        lock (_gate)
        {
            using var fileLock = AcquireFileLock(createDirectory: true);
            if (fileLock is not null && _lastStamp != OwnerOnlyAtomicFile.ReadStatStamp(_indexFilePath))
                LoadLocked();

            var removed = _entries.RemoveAll(item => item.SessionId == sessionId);
            if (removed == 0)
                return false;
            PersistLocked();
            return true;
        }
    }

    public ScheduleWakeEntry? NextDue()
    {
        lock (_gate)
        {
            ReloadIfPersistedLocked();
            return _entries.Count == 0 ? null : _entries.MinBy(entry => entry.DueAtMs);
        }
    }

    public IReadOnlyList<ScheduleWakeEntry> DueAt(long nowMs)
    {
        lock (_gate)
        {
            ReloadIfPersistedLocked();
            return
            [
                .. _entries
                    .Where(entry => entry.DueAtMs <= nowMs)
                    .OrderBy(entry => entry.DueAtMs),
            ];
        }
    }

    private void ReloadIfPersistedLocked()
    {
        if (_indexFilePath is null || LockFilePath is not { } lockPath)
            return;
        var current = OwnerOnlyAtomicFile.ReadStatStamp(_indexFilePath);
        if (_lastStamp == current)
            return;
        if (!current.Exists)
        {
            _entries.Clear();
            _lastStamp = FileStatStamp.Missing;
            return;
        }
        using var fileLock = AcquireFileLock(createDirectory: false);
        if (fileLock is null)
        {
            _entries.Clear();
            _lastStamp = FileStatStamp.Missing;
            return;
        }
        LoadLocked();
    }

    private void LoadLocked()
    {
        if (_indexFilePath is null)
            return;
        var (loaded, stamp) = OwnerOnlyAtomicFile.ReadJsonWithVerifiedStamp(_indexFilePath, DshScheduleJsonContext.Default.ListScheduleWakeEntry);
        _entries.Clear();
        if (loaded is not null)
            _entries.AddRange(loaded);
        _lastStamp = stamp;
    }

    private FileStream? AcquireFileLock(bool createDirectory)
        => OwnerOnlyAtomicFile.AcquireLockFile(LockFilePath, createDirectory);

    private void PersistLocked()
    {
        if (_indexFilePath is null)
            return;
        if (_entries.Count == 0)
        {
            OwnerOnlyAtomicFile.TryDelete(_indexFilePath);
            _lastStamp = FileStatStamp.Missing;
            return;
        }
        OwnerOnlyAtomicFile.WriteJson(_indexFilePath, _entries, DshScheduleJsonContext.Default.ListScheduleWakeEntry);
        _lastStamp = OwnerOnlyAtomicFile.ReadStatStamp(_indexFilePath);
    }
}
