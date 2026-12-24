using Dsh.RemoteHost;

namespace Dsh.Gui.Services;

/** Coordinates in-flight read/unread updates with incoming Fleet snapshots using monotonic request and server read-state versions. */
internal sealed class PendingReadStateTracker<TKey>(IEqualityComparer<TKey>? comparer = null, TimeSpan? pendingTimeout = null)
    where TKey : notnull
{
    private const long DefaultPendingTimeoutMs = 5000;
    private sealed record PendingEntry(RemoteSessionSummary Baseline, RemoteSessionSummary Pending, long CreatedAt);

    private readonly long _pendingTimeoutMs = Math.Max(0, (long)(pendingTimeout?.TotalMilliseconds ?? DefaultPendingTimeoutMs));
    private readonly Dictionary<TKey, long> _latestRequestSeq = new(comparer);
    private readonly Dictionary<TKey, PendingEntry> _pending = new(comparer);
    private long _nextSeq;

    public (long RequestSeq, RemoteSessionSummary? Baseline) BeginRequest(TKey key, RemoteSessionSummary? fleetBaseline)
    {
        var seq = ++_nextSeq;
        _latestRequestSeq[key] = seq;
        var baseline = _pending.TryGetValue(key, out var existing) ? existing.Baseline : fleetBaseline;
        return (seq, baseline);
    }

    public bool TryComplete(
        TKey key,
        long requestSeq,
        RemoteSessionSummary current,
        RemoteSessionSummary response,
        RemoteSessionSummary? capturedBaseline,
        RemoteSessionSummary? latestFleet,
        out RemoteSessionSummary merged)
    {
        if (_latestRequestSeq.TryGetValue(key, out var latest) && requestSeq < latest)
        {
            merged = current;
            return false;
        }
        merged = MergeReadState(current, response);
        if (capturedBaseline is null)
        {
            _pending.Remove(key);
            return true;
        }
        var fleetBaseline = _pending.TryGetValue(key, out var existing) ? existing.Baseline : capturedBaseline;
        var pending = new PendingEntry(fleetBaseline, merged, Environment.TickCount64);
        var fleetCaughtUp = latestFleet is not null && IsPendingResolved(pending, latestFleet);
        if (fleetCaughtUp || (merged.ReadStateVersion == 0 && MatchesReadState(fleetBaseline, merged)))
            _pending.Remove(key);
        else
            _pending[key] = pending;
        return true;
    }

    public void RecordExternal(TKey key, RemoteSessionSummary baseline, RemoteSessionSummary updated, RemoteSessionSummary? latestFleet)
    {
        var seq = ++_nextSeq;
        _latestRequestSeq[key] = seq;
        _ = TryComplete(key, seq, baseline, updated, baseline, latestFleet, out _);
    }

    public RemoteSessionSummary Resolve(TKey key, RemoteSessionSummary incoming)
    {
        if (!_pending.TryGetValue(key, out var entry))
            return incoming;
        if (IsPendingResolved(entry, incoming))
        {
            _pending.Remove(key);
            return incoming;
        }
        return MergeReadState(incoming, entry.Pending);
    }

    public void Remove(TKey key)
    {
        _pending.Remove(key);
        _latestRequestSeq.Remove(key);
    }

    public static RemoteSessionSummary MergeReadState(RemoteSessionSummary current, RemoteSessionSummary readStateSource)
        => current with
        {
            CompletedTurn = Math.Max(current.CompletedTurn, readStateSource.CompletedTurn),
            LastCompletionFailed = readStateSource.CompletedTurn > current.CompletedTurn
                ? readStateSource.LastCompletionFailed
                : current.LastCompletionFailed,
            ReadTurn = Math.Max(current.ReadTurn, readStateSource.ReadTurn),
            ManualUnread = readStateSource.ManualUnread,
            ReadStateVersion = Math.Max(current.ReadStateVersion, readStateSource.ReadStateVersion),
        };

    private bool IsPendingResolved(PendingEntry entry, RemoteSessionSummary incoming)
    {
        if (entry.Pending.ReadStateVersion > 0 && incoming.ReadStateVersion > 0)
        {
            if (incoming.ReadStateVersion > entry.Pending.ReadStateVersion)
                return true;
            if (incoming.ReadStateVersion < entry.Pending.ReadStateVersion)
                return false;
            return ReachedPendingTurns(incoming, entry.Pending) && incoming.ManualUnread == entry.Pending.ManualUnread;
        }
        if (Environment.TickCount64 - entry.CreatedAt >= _pendingTimeoutMs)
            return true;
        return !MatchesReadState(incoming, entry.Baseline)
            && ReachedPendingTurns(incoming, entry.Pending)
            && incoming.ManualUnread == entry.Pending.ManualUnread;
    }

    private static bool ReachedPendingTurns(RemoteSessionSummary incoming, RemoteSessionSummary target)
        => incoming.CompletedTurn >= target.CompletedTurn && incoming.ReadTurn >= target.ReadTurn;

    private static bool MatchesReadState(RemoteSessionSummary left, RemoteSessionSummary right)
        => left.CompletedTurn == right.CompletedTurn
            && left.ReadTurn == right.ReadTurn
            && left.ManualUnread == right.ManualUnread;
}
