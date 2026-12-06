using Dsh.Runtime;

namespace Dsh.Org;

/** Atomic lease store preventing concurrent claim overwrites through explicit conflict yield. */
public sealed class ClaimLeaseStore(TimeProvider? clock = null, string? persistencePath = null)
{
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;
    private readonly Lock _gate = new();
    private readonly Dictionary<string, ClaimLease> _leases = LoadInitial(persistencePath);

    public ClaimLeaseResult TryAcquire(string resourceKey, string holderId, TimeSpan ttl)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(resourceKey);
        ArgumentException.ThrowIfNullOrWhiteSpace(holderId);
        if (ttl <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(ttl), "Lease TTL must be positive.");

        var now = _clock.GetUtcNow().ToUnixTimeMilliseconds();
        var ttlMs = ttl.TotalMilliseconds >= long.MaxValue - now ? long.MaxValue - now : (long)ttl.TotalMilliseconds;
        var expiresAt = now + Math.Max(1, ttlMs);

        lock (_gate)
        {
            PruneExpiredLocked(now);
            if (_leases.TryGetValue(resourceKey, out var existing))
            {
                if (!string.Equals(existing.HolderId, holderId, StringComparison.Ordinal))
                    return new ClaimLeaseResult(false, ExistingHolder: existing);

                var renewed = existing with { ExpiresAt = expiresAt };
                _leases[resourceKey] = renewed;
                PersistLocked();
                return new ClaimLeaseResult(true, Lease: renewed);
            }

            var created = new ClaimLease(resourceKey, holderId, $"lease-{Guid.NewGuid():N}", now, expiresAt);
            _leases[resourceKey] = created;
            PersistLocked();
            return new ClaimLeaseResult(true, Lease: created);
        }
    }

    public bool Release(string resourceKey, string holderId, string? leaseToken = null)
    {
        if (string.IsNullOrWhiteSpace(resourceKey) || string.IsNullOrWhiteSpace(holderId))
            return false;

        lock (_gate)
        {
            if (!_leases.TryGetValue(resourceKey, out var existing))
                return false;
            if (!string.Equals(existing.HolderId, holderId, StringComparison.Ordinal))
                return false;
            if (leaseToken is not null && !string.Equals(existing.LeaseToken, leaseToken, StringComparison.Ordinal))
                return false;
            _leases.Remove(resourceKey);
            PersistLocked();
            return true;
        }
    }

    public ClaimLease? GetActive(string resourceKey)
    {
        var now = _clock.GetUtcNow().ToUnixTimeMilliseconds();
        lock (_gate)
        {
            if (PruneExpiredLocked(now))
                PersistLocked();
            return _leases.GetValueOrDefault(resourceKey);
        }
    }

    private bool PruneExpiredLocked(long now)
    {
        var expired = _leases.Where(pair => pair.Value.ExpiresAt <= now).Select(pair => pair.Key).ToList();
        foreach (var key in expired)
            _leases.Remove(key);
        return expired.Count > 0;
    }

    private void PersistLocked()
    {
        if (string.IsNullOrWhiteSpace(persistencePath))
            return;
        IReadOnlyList<ClaimLease> snapshot = [.. _leases.Values.OrderBy(item => item.ResourceKey, StringComparer.Ordinal)];
        using var fileLock = OwnerOnlyAtomicFile.AcquireLock(persistencePath);
        OwnerOnlyAtomicFile.WriteJson(persistencePath, snapshot, OrgJsonContext.Default.IReadOnlyListClaimLease);
    }

    private static Dictionary<string, ClaimLease> LoadInitial(string? path)
    {
        var map = new Dictionary<string, ClaimLease>(StringComparer.Ordinal);
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
            return map;
        using var fileLock = OwnerOnlyAtomicFile.AcquireLock(path, createDirectory: false);
        var list = OwnerOnlyAtomicFile.ReadJson(path, OrgJsonContext.Default.IReadOnlyListClaimLease);
        if (list is null)
            return map;
        foreach (var lease in list)
            map[lease.ResourceKey] = lease;
        return map;
    }
}
