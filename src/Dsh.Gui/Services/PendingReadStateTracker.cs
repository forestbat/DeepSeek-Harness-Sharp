using Dsh.RemoteHost;

namespace Dsh.Gui.Services;

/** Coordinates in-flight read/unread updates with incoming Fleet snapshots using monotonic request versions and server epochs. */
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
        var baseline = _pending.TryGetValue(key, out var existing)
            && (fleetBaseline is null || SameEpoch(existing.Pending.ReadStateEpoch, fleetBaseline.ReadStateEpoch))
            ? existing.Baseline
            : fleetBaseline;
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
        var fleetBaseline = SelectEpochBaseline(key, merged, capturedBaseline, latestFleet);
        var pending = new PendingEntry(fleetBaseline, merged);
        var fleetSamePreEpoch = latestFleet is not null
            && !SameEpoch(latestFleet.ReadStateEpoch, merged.ReadStateEpoch)
            && (SameEpoch(latestFleet.ReadStateEpoch, current.ReadStateEpoch)
                || SameEpoch(latestFleet.ReadStateEpoch, capturedBaseline.ReadStateEpoch));
        var fleetCaughtUp = latestFleet is not null
            && !fleetSamePreEpoch
            && IsPendingResolved(pending, latestFleet);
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

    public void Clear()
    {
        _pending.Clear();
        _latestRequestSeq.Clear();
    }

    public void RemoveWhere(Func<TKey, bool> predicate)
    {
        foreach (var key in _pending.Keys.Where(predicate).ToList())
            _pending.Remove(key);
        foreach (var key in _latestRequestSeq.Keys.Where(predicate).ToList())
            _latestRequestSeq.Remove(key);
    }

    public static RemoteSessionSummary MergeReadState(RemoteSessionSummary current, RemoteSessionSummary readStateSource)
    {
        if (readStateSource.ReadStateEpoch is not null
            && !SameEpoch(current.ReadStateEpoch, readStateSource.ReadStateEpoch))
        {
            return current with
            {
                CompletedTurn = readStateSource.CompletedTurn,
                LastCompletionFailed = readStateSource.LastCompletionFailed,
                ReadTurn = readStateSource.ReadTurn,
                ManualUnread = readStateSource.ManualUnread,
                ReadStateVersion = readStateSource.ReadStateVersion,
                ReadStateEpoch = readStateSource.ReadStateEpoch,
            };
        }
        return current with
        {
            CompletedTurn = Math.Max(current.CompletedTurn, readStateSource.CompletedTurn),
            LastCompletionFailed = readStateSource.CompletedTurn > current.CompletedTurn
                ? readStateSource.LastCompletionFailed
                : current.LastCompletionFailed,
            ReadTurn = Math.Max(current.ReadTurn, readStateSource.ReadTurn),
            ManualUnread = readStateSource.ManualUnread,
            ReadStateVersion = Math.Max(current.ReadStateVersion, readStateSource.ReadStateVersion),
            ReadStateEpoch = readStateSource.ReadStateEpoch ?? current.ReadStateEpoch,
        };
    }

    private RemoteSessionSummary SelectEpochBaseline(
        TKey key,
        RemoteSessionSummary merged,
        RemoteSessionSummary capturedBaseline,
        RemoteSessionSummary? latestFleet)
    {
        if (_pending.TryGetValue(key, out var existing)
            && SameEpoch(existing.Pending.ReadStateEpoch, merged.ReadStateEpoch))
        {
            return existing.Baseline;
        }
        if (SameEpoch(capturedBaseline.ReadStateEpoch, merged.ReadStateEpoch))
            return capturedBaseline;
        if (latestFleet is not null && SameEpoch(latestFleet.ReadStateEpoch, merged.ReadStateEpoch))
            return latestFleet;
        return merged;
    }

    private static bool IsPendingResolved(PendingEntry entry, RemoteSessionSummary incoming)
    {
        if (!SameEpoch(entry.Pending.ReadStateEpoch, incoming.ReadStateEpoch))
            return true;
        if (entry.Pending.ReadStateVersion > 0 && incoming.ReadStateVersion > 0)
        {
            if (incoming.ReadStateVersion > entry.Pending.ReadStateVersion)
                return true;
            if (incoming.ReadStateVersion < entry.Pending.ReadStateVersion)
                return false;
            return ReachedPendingTurns(incoming, entry.Pending) && incoming.ManualUnread == entry.Pending.ManualUnread;
        }
        return !MatchesReadState(incoming, entry.Baseline)
            && ReachedPendingTurns(incoming, entry.Pending)
            && incoming.ManualUnread == entry.Pending.ManualUnread;
    }

    private static bool SameEpoch(string? left, string? right)
        => string.Equals(left, right, StringComparison.Ordinal);

    private static bool ReachedPendingTurns(RemoteSessionSummary incoming, RemoteSessionSummary target)
        => incoming.CompletedTurn >= target.CompletedTurn && incoming.ReadTurn >= target.ReadTurn;

    private static bool MatchesReadState(RemoteSessionSummary left, RemoteSessionSummary right)
        => left.CompletedTurn == right.CompletedTurn
            && left.ReadTurn == right.ReadTurn
            && left.ManualUnread == right.ManualUnread;
}
