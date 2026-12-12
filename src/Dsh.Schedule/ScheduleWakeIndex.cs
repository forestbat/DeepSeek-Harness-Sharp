using Dsh.Core;
using Dsh.Llm;
using Dsh.Runtime;

namespace Dsh.Schedule;

public sealed record ScheduleWakeEntry(
    AgentId AgentId,
    SessionId SessionId,
    long DueAtMs,
    string? Cwd = null);

/** Caches the earliest due reminder timestamp per agent/session at `<home>/schedules/wake-index.json` while each session's `ScheduleLedger` remains authoritative. */
public sealed class ScheduleWakeIndex
{
    public static readonly TimeSpan MaxRescanInterval = TimeSpan.FromSeconds(60);

    private readonly Lock _gate = new();
    private readonly StampedJsonFile<List<ScheduleWakeEntry>> _file;
    private List<ScheduleWakeEntry> _entries = [];

    public bool IsPersisted => _file.IsBacked;

    public ScheduleWakeIndex(string? indexFilePath = null)
    {
        _file = new StampedJsonFile<List<ScheduleWakeEntry>>(
            indexFilePath,
            DshScheduleJsonContext.Default.ListScheduleWakeEntry,
            static () => []);
        lock (_gate)
            ReloadIfPersistedLocked();
    }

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
            if ((!_file.IsBacked || _file.MatchesDiskStamp())
                && _entries.Find(item => item.SessionId == entry.SessionId) == entry)
            {
                return;
            }
            using var fileLock = _file.AcquireLock();
            if (fileLock is not null && !_file.MatchesDiskStamp())
                _entries = _file.ReloadFromDisk();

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
            if ((!_file.IsBacked || _file.MatchesDiskStamp())
                && !_entries.Exists(item => item.AgentId == agentId && item.SessionId == sessionId))
            {
                return false;
            }
            using var fileLock = _file.AcquireLock();
            if (fileLock is not null && !_file.MatchesDiskStamp())
                _entries = _file.ReloadFromDisk();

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
            if ((!_file.IsBacked || _file.MatchesDiskStamp())
                && !_entries.Exists(item => item.SessionId == sessionId))
            {
                return false;
            }
            using var fileLock = _file.AcquireLock();
            if (fileLock is not null && !_file.MatchesDiskStamp())
                _entries = _file.ReloadFromDisk();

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
        var (changed, loaded) = _file.Refresh();
        if (changed)
            _entries = loaded;
    }

    private void PersistLocked()
    {
        if (!_file.IsBacked)
            return;
        if (_entries.Count == 0)
        {
            _file.Delete();
            return;
        }
        _file.Write(_entries);
    }
}
