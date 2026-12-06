using Dsh.Core;
using Dsh.Runtime;

namespace Dsh.Persistence;

/** Persists queued offline envelopes per agent under `<home>/agents/mailbox/<agentId>.json` with idempotency deduplication, max-age pruning, and bounded queue capacity. */
public sealed class JsonOfflineMailboxStore : Service, IOfflineMailboxStore
{
    public const int DefaultMaxEnvelopesPerAgent = IOfflineMailboxStore.DefaultMaxEnvelopesPerAgent;
    public static readonly TimeSpan DefaultMaxEnvelopeAge = IOfflineMailboxStore.DefaultMaxEnvelopeAge;

    private const string MailboxDirectoryName = "mailbox";

    private readonly Lock _gate = new();
    private readonly string _mailboxDir;
    private readonly int _maxEnvelopesPerAgent;
    private readonly long _maxEnvelopeAgeMs;
    private readonly TimeProvider _time;
    private readonly Dictionary<AgentId, List<AgentEnvelope>> _mailboxes = [];
    private readonly Dictionary<AgentId, FileStatStamp> _lastStamps = [];

    public JsonOfflineMailboxStore(
        Context ctx,
        string? agentsRootPath = null,
        int maxEnvelopesPerAgent = DefaultMaxEnvelopesPerAgent,
        TimeSpan? maxEnvelopeAge = null,
        TimeProvider? time = null)
        : base(ctx, IOfflineMailboxStore.ServiceName)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(maxEnvelopesPerAgent, 1);
        var resolvedAge = maxEnvelopeAge ?? DefaultMaxEnvelopeAge;
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(resolvedAge, TimeSpan.Zero);
        var agentsRoot = agentsRootPath
            ?? DshPaths.FromContext(ctx)?.Path("agents")
            ?? throw new InvalidOperationException("dshPaths/dshHomePath is required for JsonOfflineMailboxStore");
        _mailboxDir = Path.Combine(agentsRoot, MailboxDirectoryName);
        _maxEnvelopesPerAgent = maxEnvelopesPerAgent;
        _maxEnvelopeAgeMs = Math.Max(1L, (long)resolvedAge.TotalMilliseconds);
        _time = time ?? TimeProvider.System;
    }

    public OfflineMailboxEnqueueStatus Enqueue(AgentEnvelope envelope)
    {
        ArgumentNullException.ThrowIfNull(envelope);
        lock (_gate)
        {
            var nowMs = _time.GetUtcNow().ToUnixTimeMilliseconds();
            var normalized = envelope.CreatedAt > 0 ? envelope : envelope with { CreatedAt = nowMs };
            var path = PathFor(normalized.TargetAgentId);
            using var fileLock = OwnerOnlyAtomicFile.AcquireLock(path);
            var queue = GetOrReloadForWriteLocked(normalized.TargetAgentId, path);
            var pruned = PruneExpiredLocked(queue, nowMs);
            if (IsDuplicate(queue, normalized))
            {
                if (pruned > 0)
                    PersistLocked(normalized.TargetAgentId, path, queue);
                return OfflineMailboxEnqueueStatus.Duplicate;
            }
            if (queue.Count >= _maxEnvelopesPerAgent)
            {
                if (pruned > 0)
                    PersistLocked(normalized.TargetAgentId, path, queue);
                return OfflineMailboxEnqueueStatus.QuotaExceeded;
            }
            queue.Add(normalized);
            PersistLocked(normalized.TargetAgentId, path, queue);
            return OfflineMailboxEnqueueStatus.Enqueued;
        }
    }

    public IReadOnlyList<AgentEnvelope> Peek(AgentId agentId)
    {
        lock (_gate)
        {
            var nowMs = _time.GetUtcNow().ToUnixTimeMilliseconds();
            var path = PathFor(agentId);
            var current = OwnerOnlyAtomicFile.ReadStatStamp(path);
            if (_lastStamps.TryGetValue(agentId, out var cachedStamp)
                && cachedStamp == current
                && _mailboxes.TryGetValue(agentId, out var cached))
            {
                if (cached.Count == 0)
                    return [];
                if (!HasExpired(cached, nowMs))
                    return [.. cached];
            }

            if (!current.Exists)
            {
                List<AgentEnvelope> empty = [];
                _mailboxes[agentId] = empty;
                _lastStamps[agentId] = FileStatStamp.Missing;
                return [];
            }

            using var fileLock = OwnerOnlyAtomicFile.AcquireLock(path);
            var loaded = ReloadLocked(agentId, path);
            if (PruneExpiredLocked(loaded, nowMs) > 0)
                PersistLocked(agentId, path, loaded);
            return loaded.Count > 0 ? [.. loaded] : [];
        }
    }

    public IReadOnlyList<AgentEnvelope> Drain(AgentId agentId)
    {
        lock (_gate)
        {
            var nowMs = _time.GetUtcNow().ToUnixTimeMilliseconds();
            var path = PathFor(agentId);
            var current = OwnerOnlyAtomicFile.ReadStatStamp(path);
            if (!current.Exists && _lastStamps.TryGetValue(agentId, out var cachedStamp) && cachedStamp == FileStatStamp.Missing)
                return [];

            using var fileLock = OwnerOnlyAtomicFile.AcquireLock(path);
            var queue = GetOrReloadForWriteLocked(agentId, path);
            var pruned = PruneExpiredLocked(queue, nowMs);
            if (queue.Count == 0)
            {
                if (pruned > 0)
                    PersistLocked(agentId, path, queue);
                return [];
            }
            List<AgentEnvelope> drained = [.. queue];
            queue.Clear();
            PersistLocked(agentId, path, queue);
            return drained;
        }
    }

    public bool Remove(AgentId agentId, string envelopeId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(envelopeId);
        lock (_gate)
        {
            var path = PathFor(agentId);
            using var fileLock = OwnerOnlyAtomicFile.AcquireLock(path);
            var queue = GetOrReloadForWriteLocked(agentId, path);
            var removed = queue.RemoveAll(item => string.Equals(item.EnvelopeId, envelopeId, StringComparison.Ordinal));
            if (removed == 0)
                return false;
            PersistLocked(agentId, path, queue);
            return true;
        }
    }

    private List<AgentEnvelope> GetOrReloadForWriteLocked(AgentId agentId, string path)
    {
        var current = OwnerOnlyAtomicFile.ReadStatStamp(path);
        if (_lastStamps.TryGetValue(agentId, out var cachedStamp)
            && cachedStamp == current
            && _mailboxes.TryGetValue(agentId, out var cached))
        {
            return cached;
        }
        return ReloadLocked(agentId, path);
    }

    private List<AgentEnvelope> ReloadLocked(AgentId agentId, string path)
    {
        var (loaded, stamp) = OwnerOnlyAtomicFile.ReadJsonWithVerifiedStamp(path, DshPersistenceJsonContext.Default.ListAgentEnvelope);
        var queue = loaded ?? [];
        _mailboxes[agentId] = queue;
        _lastStamps[agentId] = stamp;
        return queue;
    }

    private void PersistLocked(AgentId agentId, string path, List<AgentEnvelope> queue)
    {
        if (queue.Count == 0)
        {
            OwnerOnlyAtomicFile.TryDelete(path);
            _lastStamps[agentId] = FileStatStamp.Missing;
            return;
        }
        OwnerOnlyAtomicFile.WriteJson(path, queue, DshPersistenceJsonContext.Default.ListAgentEnvelope);
        _lastStamps[agentId] = OwnerOnlyAtomicFile.ReadStatStamp(path);
    }

    private string PathFor(AgentId agentId)
        => Path.Combine(_mailboxDir, $"{JsonlLayout.EncodeSegment(agentId.Value)}.json");

    private static bool IsDuplicate(List<AgentEnvelope> queue, AgentEnvelope incoming)
    {
        foreach (var existing in queue)
        {
            if (string.Equals(existing.EnvelopeId, incoming.EnvelopeId, StringComparison.Ordinal))
                return true;
            if (incoming.IdempotencyKey is { Length: > 0 } key
                && string.Equals(existing.IdempotencyKey, key, StringComparison.Ordinal))
                return true;
        }
        return false;
    }

    private bool HasExpired(List<AgentEnvelope> queue, long nowMs)
    {
        foreach (var envelope in queue)
        {
            if (IsExpired(envelope, nowMs))
                return true;
        }
        return false;
    }

    private int PruneExpiredLocked(List<AgentEnvelope> queue, long nowMs)
        => queue.RemoveAll(envelope => IsExpired(envelope, nowMs));

    private bool IsExpired(AgentEnvelope envelope, long nowMs)
        => envelope.CreatedAt > 0 && nowMs - envelope.CreatedAt >= _maxEnvelopeAgeMs;
}
