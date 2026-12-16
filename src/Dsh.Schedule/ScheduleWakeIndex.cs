using Dsh.Core;
using Dsh.Llm;
using Dsh.Runtime;

namespace Dsh.Schedule;

public sealed record ScheduleWakeEntry(
    AgentId AgentId,
    SessionId SessionId,
    long DueAtMs,
    string? Cwd = null);

/**
 * Caches the earliest due reminder timestamp per agent/session at `<home>/schedules/wake-index.json` while each session's `ScheduleLedger` remains authoritative.
 * Mutations mark the index dirty and coalesce disk persistence over the 50 ms batch window, so an abnormal process termination before `Flush` or `Dispose` can lose the last un-flushed registration.
 */
public sealed class ScheduleWakeIndex : IDisposable
{
    public static readonly TimeSpan MaxRescanInterval = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan CoalesceFlushDelay = TimeSpan.FromMilliseconds(50);

    private readonly Lock _gate = new();
    private readonly StampedJsonFile<List<ScheduleWakeEntry>> _file;
    private readonly ITimer? _flushTimer;
    private readonly Dictionary<SessionId, ScheduleWakeEntry?> _pending = [];
    private List<ScheduleWakeEntry> _entries = [];
    private bool _dirty;
    private bool _disposed;

    public bool IsPersisted => _file.IsBacked;

    public ScheduleWakeIndex(string? indexFilePath = null, TimeProvider? time = null)
    {
        _file = new StampedJsonFile<List<ScheduleWakeEntry>>(
            indexFilePath,
            DshScheduleJsonContext.Default.ListScheduleWakeEntry,
            static () => []);
        if (_file.IsBacked)
        {
            var resolvedTime = time ?? TimeProvider.System;
            _flushTimer = resolvedTime.CreateTimer(_ => Flush(), null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        }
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
            ReloadIfPersistedLocked();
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
            MarkDirtyLocked(entry.SessionId, entry);
        }
    }

    public bool Remove(AgentId agentId, SessionId sessionId)
    {
        lock (_gate)
        {
            ReloadIfPersistedLocked();
            var removed = _entries.RemoveAll(item => item.AgentId == agentId && item.SessionId == sessionId);
            if (removed == 0)
                return false;
            MarkDirtyLocked(sessionId, null);
            return true;
        }
    }

    public bool RemoveBySession(SessionId sessionId)
    {
        lock (_gate)
        {
            ReloadIfPersistedLocked();
            var removed = _entries.RemoveAll(item => item.SessionId == sessionId);
            if (removed == 0)
                return false;
            MarkDirtyLocked(sessionId, null);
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

    /** Flushes any coalesced dirty mutations to disk in one atomic write. */
    public void Flush()
    {
        lock (_gate)
        {
            if (!_dirty || !_file.IsBacked)
                return;
            var snapshot = new Dictionary<SessionId, ScheduleWakeEntry?>(_pending);
            _pending.Clear();
            _dirty = false;
            try
            {
                using var fileLock = _file.AcquireLock();
                if (fileLock is not null && !_file.MatchesDiskStamp())
                {
                    _entries = _file.ReloadFromDisk();
                    ApplyPendingLocked(snapshot);
                }
                PersistLocked();
            }
            catch
            {
                foreach (var (sessionId, pendingEntry) in snapshot)
                    _pending.TryAdd(sessionId, pendingEntry);
                _dirty = true;
                throw;
            }
        }
    }

    public void Dispose()
    {
        ITimer? timer;
        lock (_gate)
        {
            if (_disposed)
                return;
            _disposed = true;
            timer = _flushTimer;
        }
        timer?.Dispose();
        Flush();
    }

    private void ReloadIfPersistedLocked()
    {
        var (changed, loaded) = _file.Refresh();
        if (!changed)
            return;
        _entries = loaded;
        if (_pending.Count > 0)
            ApplyPendingLocked(_pending);
    }

    private void MarkDirtyLocked(SessionId sessionId, ScheduleWakeEntry? entry)
    {
        _pending[sessionId] = entry;
        _dirty = true;
        if (_disposed || _flushTimer is null)
            return;
        _flushTimer.Change(CoalesceFlushDelay, Timeout.InfiniteTimeSpan);
    }

    private void ApplyPendingLocked(Dictionary<SessionId, ScheduleWakeEntry?> changes)
    {
        foreach (var (sessionId, pendingEntry) in changes)
        {
            _entries.RemoveAll(item => item.SessionId == sessionId);
            if (pendingEntry is not null)
                _entries.Add(pendingEntry);
        }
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
