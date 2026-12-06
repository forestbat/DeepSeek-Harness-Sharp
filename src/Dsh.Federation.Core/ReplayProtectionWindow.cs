namespace Dsh.Federation.Core;

/** Bounded replay-deduplication window and sliding per-pubkey inbound rate limiter. */
public sealed class ReplayProtectionWindow(
    int maxTrackedIds = 10_000,
    long maxAgeMs = 300_000,
    int maxRequestsPerWindow = 60,
    long rateWindowMs = 60_000,
    TimeProvider? clock = null)
{
    private const long FutureClockSkewToleranceMs = 60_000;
    private const int MaxTrackedRateKeys = 10_000;

    private readonly TimeProvider _clock = clock ?? TimeProvider.System;
    private readonly Lock _gate = new();
    private readonly Queue<(string PubKey, string MessageId)> _seenOrder = new();
    private readonly HashSet<(string PubKey, string MessageId)> _seenIds = [];
    private readonly Dictionary<string, Queue<long>> _rateWindows = new(StringComparer.Ordinal);

    public InboundCheckResult TryAccept(string pubKey, string messageId, long timestampMs)
    {
        if (string.IsNullOrWhiteSpace(pubKey))
            return new(false, "Missing sender public key.");
        if (string.IsNullOrWhiteSpace(messageId))
            return new(false, "Missing message identifier.");
        if (timestampMs <= 0)
            return new(false, "Message timestamp is missing or invalid.");

        var now = _clock.GetUtcNow().ToUnixTimeMilliseconds();
        if (timestampMs < now - maxAgeMs)
            return new(false, "Message timestamp is outside the replay protection window.");
        if (timestampMs > now + FutureClockSkewToleranceMs)
            return new(false, "Message timestamp is too far in the future.");

        var dedupKey = (pubKey, messageId);
        lock (_gate)
        {
            // Deduplicate multi-relay repeats before consuming sender rate budget.
            if (_seenIds.Contains(dedupKey))
                return new(false, $"Duplicate message '{messageId}' rejected by replay window.");
            if (!TryReserveRateSlotLocked(pubKey, now))
                return new(false, $"Inbound rate limit exceeded for '{pubKey}'.");

            _seenIds.Add(dedupKey);
            _seenOrder.Enqueue(dedupKey);
            while (_seenOrder.Count > maxTrackedIds)
            {
                var evicted = _seenOrder.Dequeue();
                _seenIds.Remove(evicted);
            }
            return new(true);
        }
    }

    private bool TryReserveRateSlotLocked(string pubKey, long now)
    {
        var cutoff = now - rateWindowMs;
        if (_rateWindows.Count >= MaxTrackedRateKeys && !_rateWindows.ContainsKey(pubKey))
            PruneStaleRateWindowsLocked(cutoff);

        if (!_rateWindows.TryGetValue(pubKey, out var window))
        {
            window = new Queue<long>();
            _rateWindows[pubKey] = window;
        }
        while (window.Count > 0 && window.Peek() < cutoff)
            window.Dequeue();
        if (window.Count >= maxRequestsPerWindow)
            return false;
        window.Enqueue(now);
        return true;
    }

    private void PruneStaleRateWindowsLocked(long cutoff)
    {
        var emptyKeys = new List<string>();
        foreach (var (key, queue) in _rateWindows)
        {
            while (queue.Count > 0 && queue.Peek() < cutoff)
                queue.Dequeue();
            if (queue.Count == 0)
                emptyKeys.Add(key);
        }
        foreach (var key in emptyKeys)
            _rateWindows.Remove(key);
    }
}
