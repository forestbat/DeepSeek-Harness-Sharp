using System.Text.Json;
using Dsh.Core;
using Dsh.Runtime;

namespace Dsh.Persistence;

/** Persists offline envelopes per agent using a compacted `<id>.json` snapshot paired with an append-only `<id>.jsonl` delta log. */
public sealed class JsonOfflineMailboxStore : Service, IOfflineMailboxStore
{
    public const int DefaultMaxEnvelopesPerAgent = IOfflineMailboxStore.DefaultMaxEnvelopesPerAgent;
    public static readonly TimeSpan DefaultMaxEnvelopeAge = IOfflineMailboxStore.DefaultMaxEnvelopeAge;

    private const string MailboxDirectoryName = "mailbox";

    private sealed class AgentMailboxEntry(string snapshotPath, string deltaPath)
    {
        public StampedJsonFile<List<AgentEnvelope>> Snapshot { get; } =
            new(snapshotPath, DshPersistenceJsonContext.Default.ListAgentEnvelope, static () => []);
        public string DeltaPath { get; } = deltaPath;
        public FileStatStamp DeltaStamp { get; set; } = FileStatStamp.Missing;
        public List<AgentEnvelope> Queue { get; set; } = [];
    }

    private readonly Lock _gate = new();
    private readonly string _mailboxDir;
    private readonly int _maxEnvelopesPerAgent;
    private readonly long _maxEnvelopeAgeMs;
    private readonly TimeProvider _time;
    private readonly Dictionary<AgentId, AgentMailboxEntry> _entries = [];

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
            var entry = EntryForLocked(normalized.TargetAgentId);
            using var fileLock = entry.Snapshot.AcquireLock();
            ReloadIfStaleLocked(entry);
            var pruned = PruneExpiredLocked(entry.Queue, nowMs);
            if (pruned > 0)
                CompactLocked(entry);
            if (IsDuplicate(entry.Queue, normalized))
                return OfflineMailboxEnqueueStatus.Duplicate;
            if (entry.Queue.Count >= _maxEnvelopesPerAgent)
                return OfflineMailboxEnqueueStatus.QuotaExceeded;
            entry.Queue.Add(normalized);
            OwnerOnlyAtomicFile.AppendJsonLine(entry.DeltaPath, normalized, DshPersistenceJsonContext.Default.AgentEnvelope);
            entry.DeltaStamp = OwnerOnlyAtomicFile.ReadStatStamp(entry.DeltaPath);
            return OfflineMailboxEnqueueStatus.Enqueued;
        }
    }

    public IReadOnlyList<AgentEnvelope> Peek(AgentId agentId)
    {
        lock (_gate)
        {
            var nowMs = _time.GetUtcNow().ToUnixTimeMilliseconds();
            var entry = EntryForLocked(agentId);
            if (IsCacheCurrentLocked(entry))
            {
                if (entry.Queue.Count == 0)
                    return [];
                if (!HasExpired(entry.Queue, nowMs))
                    return [.. entry.Queue];
            }

            if (!entry.Snapshot.ReadDiskStamp().Exists && !OwnerOnlyAtomicFile.ReadStatStamp(entry.DeltaPath).Exists)
            {
                entry.Queue.Clear();
                entry.Snapshot.MarkMissing();
                entry.DeltaStamp = FileStatStamp.Missing;
                return [];
            }

            using var fileLock = entry.Snapshot.AcquireLock(createDirectory: false);
            ReloadIfStaleLocked(entry);
            if (PruneExpiredLocked(entry.Queue, nowMs) > 0)
                CompactLocked(entry);
            return entry.Queue.Count > 0 ? [.. entry.Queue] : [];
        }
    }

    public IReadOnlyList<AgentEnvelope> Drain(AgentId agentId)
    {
        lock (_gate)
        {
            var nowMs = _time.GetUtcNow().ToUnixTimeMilliseconds();
            var entry = EntryForLocked(agentId);
            if (!entry.Snapshot.ReadDiskStamp().Exists
                && !OwnerOnlyAtomicFile.ReadStatStamp(entry.DeltaPath).Exists
                && entry.Snapshot.LastStamp == FileStatStamp.Missing
                && entry.DeltaStamp == FileStatStamp.Missing)
            {
                return [];
            }

            using var fileLock = entry.Snapshot.AcquireLock();
            ReloadIfStaleLocked(entry);
            var pruned = PruneExpiredLocked(entry.Queue, nowMs);
            if (entry.Queue.Count == 0)
            {
                if (pruned > 0)
                    CompactLocked(entry);
                return [];
            }
            List<AgentEnvelope> drained = [.. entry.Queue];
            entry.Queue.Clear();
            CompactLocked(entry);
            return drained;
        }
    }

    public bool Remove(AgentId agentId, string envelopeId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(envelopeId);
        return RemoveWhere(agentId, item => string.Equals(item.EnvelopeId, envelopeId, StringComparison.Ordinal)) > 0;
    }

    public int RemoveRange(AgentId agentId, IReadOnlyCollection<string> envelopeIds)
    {
        ArgumentNullException.ThrowIfNull(envelopeIds);
        if (envelopeIds.Count == 0)
            return 0;
        var targets = envelopeIds as HashSet<string> ?? new HashSet<string>(envelopeIds, StringComparer.Ordinal);
        return RemoveWhere(agentId, item => targets.Contains(item.EnvelopeId));
    }

    private int RemoveWhere(AgentId agentId, Predicate<AgentEnvelope> match)
    {
        lock (_gate)
        {
            var nowMs = _time.GetUtcNow().ToUnixTimeMilliseconds();
            var entry = EntryForLocked(agentId);
            using var fileLock = entry.Snapshot.AcquireLock();
            ReloadIfStaleLocked(entry);
            var pruned = PruneExpiredLocked(entry.Queue, nowMs);
            var removed = entry.Queue.RemoveAll(match);
            if (removed > 0 || pruned > 0)
                CompactLocked(entry);
            return removed;
        }
    }

    private AgentMailboxEntry EntryForLocked(AgentId agentId)
    {
        if (_entries.TryGetValue(agentId, out var existing))
            return existing;
        var stem = JsonlLayout.EncodeSegment(agentId.Value);
        var created = new AgentMailboxEntry(
            Path.Combine(_mailboxDir, $"{stem}.json"),
            Path.Combine(_mailboxDir, $"{stem}.jsonl"));
        _entries[agentId] = created;
        return created;
    }

    private static bool IsCacheCurrentLocked(AgentMailboxEntry entry)
        => entry.Snapshot.MatchesDiskStamp()
            && entry.DeltaStamp == OwnerOnlyAtomicFile.ReadStatStamp(entry.DeltaPath);

    private static void ReloadIfStaleLocked(AgentMailboxEntry entry)
    {
        if (IsCacheCurrentLocked(entry))
            return;
        var queue = entry.Snapshot.ReloadFromDisk();
        var (deltaText, deltaStamp) = OwnerOnlyAtomicFile.ReadTextWithVerifiedStamp(entry.DeltaPath);
        if (deltaText is { Length: > 0 })
        {
            foreach (var rawLine in deltaText.Split('\n'))
            {
                var line = rawLine.Trim();
                if (line.Length == 0)
                    continue;
                if (JsonSerializer.Deserialize(line, DshPersistenceJsonContext.Default.AgentEnvelope) is { } envelope
                    && !IsDuplicate(queue, envelope))
                {
                    queue.Add(envelope);
                }
            }
        }
        entry.Queue = queue;
        entry.DeltaStamp = deltaStamp;
    }

    private static void CompactLocked(AgentMailboxEntry entry)
    {
        if (entry.Queue.Count == 0)
        {
            OwnerOnlyAtomicFile.TryDelete(entry.DeltaPath);
            entry.DeltaStamp = FileStatStamp.Missing;
            entry.Snapshot.Delete();
            return;
        }
        entry.Snapshot.Write(entry.Queue);
        OwnerOnlyAtomicFile.TryDelete(entry.DeltaPath);
        entry.DeltaStamp = FileStatStamp.Missing;
    }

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
