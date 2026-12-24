using Dsh.RemoteHost;

namespace Dsh.Gui.Services;

/** Coordinates in-flight read/unread updates with incoming Fleet snapshots using monotonic request sequences. */
internal sealed class PendingReadStateTracker<TKey>(IEqualityComparer<TKey>? comparer = null)
    where TKey : notnull
{
    private sealed record PendingEntry(RemoteSessionSummary Baseline, RemoteSessionSummary Pending);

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
        var fleetCaughtUp = latestFleet is not null
            && !MatchesReadState(latestFleet, fleetBaseline)
            && latestFleet.CompletedTurn >= merged.CompletedTurn
            && latestFleet.ReadTurn >= merged.ReadTurn
            && latestFleet.ManualUnread == merged.ManualUnread;
        if (fleetCaughtUp || MatchesReadState(fleetBaseline, merged))
            _pending.Remove(key);
        else
            _pending[key] = new PendingEntry(fleetBaseline, merged);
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
        var reachedPendingState = incoming.CompletedTurn >= entry.Pending.CompletedTurn
            && incoming.ReadTurn >= entry.Pending.ReadTurn
            && incoming.ManualUnread == entry.Pending.ManualUnread;
        if (!MatchesReadState(incoming, entry.Baseline) && reachedPendingState)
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
        };

    private static bool MatchesReadState(RemoteSessionSummary left, RemoteSessionSummary right)
        => left.CompletedTurn == right.CompletedTurn
            && left.ReadTurn == right.ReadTurn
            && left.ManualUnread == right.ManualUnread;
}
