using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Dsh.Transport;

namespace Dsh.RemoteHost.Share;

public sealed record SpaceSyncOutcome(bool Accepted, bool Changed, string? Reason, IReadOnlyList<string> RemovedPeers)
{
    public static SpaceSyncOutcome Rejected(string reason) => new(false, false, reason, []);
    public static SpaceSyncOutcome Unchanged() => new(true, false, null, []);
    public static SpaceSyncOutcome Applied(IReadOnlyList<string> removedPeers) => new(true, true, null, removedPeers);
}

/** Persistent host share spaces, bounded invitations/peers, and active lease tracking. */
public sealed class HostShareStore
{
    public const int MaxInvitations = 256;
    public const int MaxPeers = 512;
    public const string StateFileName = "share-state.json";

    private readonly string? _statePath;
    private readonly Lock _gate = new();
    private readonly Dictionary<string, HostShareSpace> _spaces = new(StringComparer.Ordinal);
    private readonly Dictionary<string, HostShareInvitation> _invitations = new(StringComparer.Ordinal);
    private readonly Dictionary<string, HostSharePeer> _peers = new(StringComparer.Ordinal);

    /** Raised after any space creation, membership update, or peer revocation outside the store lock. */
    public event Action<string>? SpaceChanged;

    private HostShareStore(string? statePath, HostShareStateSnapshot? snapshot)
    {
        _statePath = statePath;
        if (snapshot is null) return;
        foreach (var space in snapshot.Spaces.Where(HostShareSpaceSigner.VerifySpace)) _spaces[space.SpaceId] = space;
        foreach (var inv in snapshot.Invitations) _invitations[inv.InviteId] = inv;
        foreach (var peer in snapshot.Peers) _peers[peer.NodeId] = peer;
    }

    public static HostShareStore LoadOrCreate(string stateDirectory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(stateDirectory);
        var path = Path.Combine(stateDirectory, StateFileName);
        if (!File.Exists(path)) return new(path, null);
        var snapshot = JsonSerializer.Deserialize(File.ReadAllBytes(path), HostShareJsonContext.Default.HostShareStateSnapshot)
            ?? throw new InvalidDataException($"Corrupt host share state file: {path}");
        return new(path, snapshot);
    }

    public static HostShareStore CreateInMemory() => new(null, null);
    public int SpaceCount { get { lock (_gate) return _spaces.Count; } }
    public int InvitationCount { get { lock (_gate) return _invitations.Count; } }
    public int PeerCount { get { lock (_gate) return _peers.Count; } }

    public IReadOnlyList<HostShareSpace> ListSpaces()
    {
        lock (_gate) return [.. _spaces.Values.OrderBy(s => s.Name, StringComparer.Ordinal).ThenBy(s => s.SpaceId, StringComparer.Ordinal)];
    }

    public HostShareSpace? GetSpace(string spaceId) { lock (_gate) return _spaces.GetValueOrDefault(spaceId); }

    public IReadOnlyList<HostSharePeer> ListPeers(DateTimeOffset? nowUtc = null)
    {
        var now = nowUtc ?? DateTimeOffset.UtcNow;
        lock (_gate) { PruneExpiredPeers(now); return [.. _peers.Values.OrderBy(p => p.NodeId, StringComparer.Ordinal)]; }
    }

    public HostShareSpace CreateSpace(HostShareIdentity owner, string name, DateTimeOffset? nowUtc = null)
    {
        if (string.IsNullOrWhiteSpace(name)) throw new ArgumentException("Space name is required.", nameof(name));
        var spaceId = $"sp-{Guid.NewGuid():N}"[..19];
        var space = HostShareSpaceSigner.SignSpace(owner, spaceId, name.Trim(), 1, HostShareSpaceSigner.InitialPrevChainHash, [new HostShareMember(owner.NodeId, HostShareCapabilities.All, [])]);
        lock (_gate) { _spaces[spaceId] = space; PersistLocked(); }
        SpaceChanged?.Invoke(spaceId);
        return space;
    }

    public (HostShareInvitation Invitation, string Token) CreateInvitation(
        HostShareIdentity owner, string spaceId, HostShareCapabilities capabilities, IReadOnlyList<string>? exposedRoots,
        TimeSpan ttl, int maxUses = 1, string? endpoint = null, DateTimeOffset? memberExpiresAtUtc = null, DateTimeOffset? nowUtc = null)
    {
        if (ttl <= TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(ttl), "Invitation TTL must be positive.");
        if (maxUses < 1) throw new ArgumentOutOfRangeException(nameof(maxUses), "MaxUses must be at least 1.");
        var now = nowUtc ?? DateTimeOffset.UtcNow;
        var secret = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(24));
        var inviteId = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(8));
        var roots = exposedRoots?.Where(r => !string.IsNullOrWhiteSpace(r)).Select(r => r.Trim()).Distinct(StringComparer.Ordinal).ToArray() ?? [];
        var invitation = new HostShareInvitation(inviteId, spaceId, HashSecret(secret), capabilities, roots, now, now.Add(ttl), maxUses, 0, memberExpiresAtUtc);
        lock (_gate)
        {
            if (!_spaces.TryGetValue(spaceId, out var space)) throw new KeyNotFoundException($"Unknown space: {spaceId}");
            if (!string.Equals(space.OwnerNodeId, owner.NodeId, StringComparison.Ordinal)) throw new UnauthorizedAccessException("Only the space owner can create invitations.");
            PruneExpiredInvitations(now);
            while (_invitations.Count >= MaxInvitations) _invitations.Remove(_invitations.Values.OrderBy(i => i.CreatedAtUtc).First().InviteId);
            _invitations[inviteId] = invitation;
            PersistLocked();
        }
        return (invitation, HostShareInviteTokens.Encode(new HostShareInviteTokenPayload(spaceId, inviteId, secret, owner.NodeId, endpoint ?? "")));
    }

    public HostShareSpace RedeemInvitation(HostShareIdentity owner, string spaceId, string inviteId, string secret, string peerNodeId, string? displayName = null, DateTimeOffset? nowUtc = null)
    {
        if (HostShareIdentity.TryDecodeNodeId(peerNodeId) is null) throw new ArgumentException("Peer NodeId is invalid.", nameof(peerNodeId));
        if (string.Equals(peerNodeId, owner.NodeId, StringComparison.Ordinal)) throw new InvalidOperationException("Space owner cannot redeem its own invite.");
        var now = nowUtc ?? DateTimeOffset.UtcNow;
        HostShareSpace updated;
        lock (_gate)
        {
            PruneExpiredInvitations(now);
            if (!_invitations.TryGetValue(inviteId, out var inv) || !string.Equals(inv.SpaceId, spaceId, StringComparison.Ordinal) || inv.UsedCount >= inv.MaxUses || inv.ExpiresAtUtc <= now)
                throw new UnauthorizedAccessException("Invitation is invalid or expired.");
            if (!VerifySecret(secret, inv.SecretHash)) throw new UnauthorizedAccessException("Invitation secret mismatch.");
            if (!_spaces.TryGetValue(spaceId, out var space) || !string.Equals(space.OwnerNodeId, owner.NodeId, StringComparison.Ordinal))
                throw new KeyNotFoundException($"Owned space not found: {spaceId}");
            if (inv.UsedCount + 1 >= inv.MaxUses) _invitations.Remove(inviteId);
            else _invitations[inviteId] = inv with { UsedCount = inv.UsedCount + 1 };

            var member = new HostShareMember(peerNodeId, inv.Capabilities, inv.ExposedRoots, inv.MemberExpiresAtUtc);
            var members = space.Members.Where(m => !string.Equals(m.NodeId, peerNodeId, StringComparison.Ordinal)).Append(member).ToList();
            updated = HostShareSpaceSigner.SignSpace(owner, space.SpaceId, space.Name, space.Generation + 1, space.ChainHash, members);
            _spaces[spaceId] = updated;
            UpsertPeerLocked(peerNodeId, displayName, spaceId, inv.Capabilities, inv.MemberExpiresAtUtc, now);
            PersistLocked();
        }
        SpaceChanged?.Invoke(spaceId);
        return updated;
    }

    public void AcceptJoinedSpace(HostShareSpace space, string expectedOwnerNodeId, string localNodeId, string? ownerDisplayName = null, DateTimeOffset? nowUtc = null)
    {
        var now = nowUtc ?? DateTimeOffset.UtcNow;
        if (!string.Equals(space.OwnerNodeId, expectedOwnerNodeId, StringComparison.Ordinal) || !HostShareSpaceSigner.VerifySpace(space))
            throw new UnauthorizedAccessException("Joined space verification failed.");
        var localMember = space.Members.FirstOrDefault(m => string.Equals(m.NodeId, localNodeId, StringComparison.Ordinal));
        if (localMember is null || (localMember.ExpiresAtUtc is { } exp && exp <= now))
            throw new UnauthorizedAccessException("Local node is not an active member of the joined space.");
        lock (_gate)
        {
            if (_spaces.TryGetValue(space.SpaceId, out var existing) && (!string.Equals(existing.OwnerNodeId, space.OwnerNodeId, StringComparison.Ordinal) || space.Generation < existing.Generation))
                throw new UnauthorizedAccessException("Joined space owner or generation is invalid.");
            _spaces[space.SpaceId] = space;
            UpsertPeerLocked(space.OwnerNodeId, ownerDisplayName, space.SpaceId, HostShareCapabilities.All, null, now);
            PersistLocked();
        }
        SpaceChanged?.Invoke(space.SpaceId);
    }

    public SpaceSyncOutcome ApplySpaceSync(HostShareSpace incoming, string senderNodeId, DateTimeOffset? nowUtc = null)
    {
        if (HostShareIdentity.TryDecodeNodeId(senderNodeId) is null) return SpaceSyncOutcome.Rejected("Invalid sender NodeId.");
        var now = nowUtc ?? DateTimeOffset.UtcNow;
        string[] removedPeers;
        lock (_gate)
        {
            if (!_spaces.TryGetValue(incoming.SpaceId, out var existing)) return SpaceSyncOutcome.Rejected($"Rejected space sync from unknown peer or unauthorized space {incoming.SpaceId}.");
            if (!string.Equals(incoming.OwnerNodeId, existing.OwnerNodeId, StringComparison.Ordinal)) return SpaceSyncOutcome.Rejected("Space OwnerNodeId is immutable.");
            if (!string.Equals(senderNodeId, existing.OwnerNodeId, StringComparison.Ordinal)) return SpaceSyncOutcome.Rejected("Only the space OwnerNodeId can publish space updates.");
            if (!HostShareSpaceSigner.VerifySpace(incoming)) return SpaceSyncOutcome.Rejected("Space signature or chain hash verification failed.");
            if (incoming.Generation == existing.Generation && string.Equals(incoming.ChainHash, existing.ChainHash, StringComparison.Ordinal)) return SpaceSyncOutcome.Unchanged();
            if (incoming.Generation != existing.Generation + 1) return SpaceSyncOutcome.Rejected($"Expected generation {existing.Generation + 1}, received {incoming.Generation}.");
            if (!string.Equals(incoming.PrevChainHash, existing.ChainHash, StringComparison.Ordinal)) return SpaceSyncOutcome.Rejected("Space PrevChainHash does not match current ChainHash.");

            var incomingIds = incoming.Members.Select(m => m.NodeId).ToHashSet(StringComparer.Ordinal);
            removedPeers = existing.Members.Select(m => m.NodeId).Where(id => !incomingIds.Contains(id)).ToArray();
            _spaces[incoming.SpaceId] = incoming;
            foreach (var member in incoming.Members) if (_peers.ContainsKey(member.NodeId)) UpsertPeerLocked(member.NodeId, null, incoming.SpaceId, member.Capabilities, member.ExpiresAtUtc, now);
            foreach (var removed in removedPeers) DetachPeerFromSpaceLocked(removed, incoming.SpaceId);
            PersistLocked();
        }
        SpaceChanged?.Invoke(incoming.SpaceId);
        return SpaceSyncOutcome.Applied(removedPeers);
    }

    public (HostShareSpace? Space, bool Removed) RevokePeer(HostShareIdentity owner, string spaceId, string peerNodeId, DateTimeOffset? nowUtc = null)
    {
        if (string.Equals(peerNodeId, owner.NodeId, StringComparison.Ordinal)) throw new InvalidOperationException("Cannot revoke the space owner.");
        var now = nowUtc ?? DateTimeOffset.UtcNow;
        HostShareSpace updated;
        lock (_gate)
        {
            if (!_spaces.TryGetValue(spaceId, out var existing)) throw new KeyNotFoundException($"Unknown space: {spaceId}");
            if (!string.Equals(existing.OwnerNodeId, owner.NodeId, StringComparison.Ordinal)) throw new UnauthorizedAccessException("Only the space owner can revoke peers.");
            var remaining = existing.Members.Where(m => !string.Equals(m.NodeId, peerNodeId, StringComparison.Ordinal)).ToList();
            if (remaining.Count == existing.Members.Count) return (existing, false);
            updated = HostShareSpaceSigner.SignSpace(owner, existing.SpaceId, existing.Name, existing.Generation + 1, existing.ChainHash, remaining);
            _spaces[spaceId] = updated;
            DetachPeerFromSpaceLocked(peerNodeId, spaceId);
            PruneExpiredPeers(now);
            PersistLocked();
        }
        SpaceChanged?.Invoke(spaceId);
        return (updated, true);
    }

    public IReadOnlyList<(HostShareSpace Space, IReadOnlyList<string> RemovedPeers)> RevokeAll(HostShareIdentity owner, string? spaceId = null, DateTimeOffset? nowUtc = null)
    {
        var now = nowUtc ?? DateTimeOffset.UtcNow;
        List<(HostShareSpace Space, IReadOnlyList<string> RemovedPeers)> changes = [];
        lock (_gate)
        {
            var targets = spaceId is not null
                ? (_spaces.TryGetValue(spaceId, out var single) ? [single] : throw new KeyNotFoundException($"Unknown space: {spaceId}"))
                : _spaces.Values.Where(s => string.Equals(s.OwnerNodeId, owner.NodeId, StringComparison.Ordinal)).ToList();
            foreach (var existing in targets)
            {
                if (!string.Equals(existing.OwnerNodeId, owner.NodeId, StringComparison.Ordinal)) throw new UnauthorizedAccessException("Only the space owner can revoke peers.");
                var removed = existing.Members.Where(m => !string.Equals(m.NodeId, owner.NodeId, StringComparison.Ordinal)).Select(m => m.NodeId).ToArray();
                if (removed.Length == 0) continue;
                var updated = HostShareSpaceSigner.SignSpace(owner, existing.SpaceId, existing.Name, existing.Generation + 1, existing.ChainHash, [.. existing.Members.Where(m => string.Equals(m.NodeId, owner.NodeId, StringComparison.Ordinal))]);
                _spaces[existing.SpaceId] = updated;
                foreach (var peerId in removed) DetachPeerFromSpaceLocked(peerId, existing.SpaceId);
                changes.Add((updated, removed));
            }
            if (changes.Count > 0) { PruneExpiredPeers(now); PersistLocked(); }
        }
        foreach (var (space, _) in changes)
            SpaceChanged?.Invoke(space.SpaceId);
        return changes;
    }

    public void UpsertPeer(HostSharePeer peer, DateTimeOffset? nowUtc = null)
    {
        if (HostShareIdentity.TryDecodeNodeId(peer.NodeId) is null) throw new ArgumentException("Peer NodeId is invalid.", nameof(peer.NodeId));
        var now = nowUtc ?? DateTimeOffset.UtcNow;
        lock (_gate) { PruneExpiredPeers(now); if (!_peers.ContainsKey(peer.NodeId)) EvictPeersIfNeeded(MaxPeers - 1); _peers[peer.NodeId] = peer; PersistLocked(); }
    }

    public HostShareMember? GetAuthorizedMember(string spaceId, string peerNodeId, DateTimeOffset? nowUtc = null)
    {
        var now = nowUtc ?? DateTimeOffset.UtcNow;
        lock (_gate)
        {
            var member = _spaces.GetValueOrDefault(spaceId)?.Members.FirstOrDefault(m => string.Equals(m.NodeId, peerNodeId, StringComparison.Ordinal));
            return member is not null && (member.ExpiresAtUtc is null || member.ExpiresAtUtc > now) ? member : null;
        }
    }

    public bool IsPeerAuthorizedInAnySpace(string peerNodeId, DateTimeOffset? nowUtc = null)
    {
        var now = nowUtc ?? DateTimeOffset.UtcNow;
        lock (_gate) return _spaces.Values.Any(s => s.Members.Any(m => string.Equals(m.NodeId, peerNodeId, StringComparison.Ordinal) && (m.ExpiresAtUtc is null || m.ExpiresAtUtc > now)));
    }

    public void TouchPeer(string peerNodeId, DateTimeOffset? nowUtc = null)
    {
        var now = nowUtc ?? DateTimeOffset.UtcNow;
        lock (_gate) if (_peers.TryGetValue(peerNodeId, out var peer)) _peers[peerNodeId] = peer with { LastSeenUtc = now };
    }

    private void PruneExpiredInvitations(DateTimeOffset now)
    {
        foreach (var id in _invitations.Where(p => p.Value.ExpiresAtUtc <= now || p.Value.UsedCount >= p.Value.MaxUses).Select(p => p.Key).ToArray())
            _invitations.Remove(id);
    }

    private void UpsertPeerLocked(string nodeId, string? displayName, string spaceId, HostShareCapabilities caps, DateTimeOffset? expiresAtUtc, DateTimeOffset now)
    {
        PruneExpiredPeers(now);
        if (_peers.TryGetValue(nodeId, out var existing))
        {
            _peers[nodeId] = existing with
            {
                DisplayName = displayName ?? existing.DisplayName,
                SpaceIds = existing.SpaceIds.Contains(spaceId, StringComparer.Ordinal) ? existing.SpaceIds : [.. existing.SpaceIds, spaceId],
                Capabilities = existing.Capabilities | caps,
                ExpiresAtUtc = expiresAtUtc ?? existing.ExpiresAtUtc,
                LastSeenUtc = now,
            };
            return;
        }
        EvictPeersIfNeeded(MaxPeers - 1);
        _peers[nodeId] = new(nodeId, displayName, [spaceId], caps, expiresAtUtc, now, now);
    }

    private void DetachPeerFromSpaceLocked(string nodeId, string spaceId)
    {
        if (!_peers.TryGetValue(nodeId, out var existing)) return;
        var remaining = existing.SpaceIds.Where(id => !string.Equals(id, spaceId, StringComparison.Ordinal)).ToArray();
        if (remaining.Length == 0) _peers.Remove(nodeId);
        else _peers[nodeId] = existing with { SpaceIds = remaining };
    }

    private void PruneExpiredPeers(DateTimeOffset now)
    {
        foreach (var id in _peers.Where(p => p.Value.ExpiresAtUtc is { } exp && exp <= now).Select(p => p.Key).ToArray()) _peers.Remove(id);
    }

    private void EvictPeersIfNeeded(int targetMax)
    {
        while (_peers.Count > targetMax)
            _peers.Remove(_peers.Values.OrderBy(p => p.LastSeenUtc).ThenBy(p => p.AddedAtUtc).First().NodeId);
    }

    private void PersistLocked()
    {
        if (_statePath is null) return;
        var json = JsonSerializer.SerializeToUtf8Bytes(new HostShareStateSnapshot([.. _spaces.Values], [.. _invitations.Values], [.. _peers.Values]), HostShareJsonContext.Default.HostShareStateSnapshot);
        OwnerOnlyFiles.WriteAtomic(_statePath, json);
    }

    private static string HashSecret(string secret) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(secret)));
    private static bool VerifySecret(string secret, string expectedHex) => CryptographicOperations.FixedTimeEquals(SHA256.HashData(Encoding.UTF8.GetBytes(secret)), Convert.FromHexString(expectedHex));
}

/** Tracks active stream/session cancellation tokens by (SpaceId, PeerNodeId) for immediate revocation. */
public sealed class HostShareLeaseTracker
{
    private readonly Lock _gate = new();
    private readonly Dictionary<long, LeaseEntry> _leases = [];
    private long _nextId;

    public int ActiveLeaseCount { get { lock (_gate) return _leases.Count; } }
    public IReadOnlyCollection<string> ConnectedPeerIds() { lock (_gate) return _leases.Values.Select(l => l.PeerNodeId).ToHashSet(StringComparer.Ordinal); }

    public HostShareLease RegisterLease(string spaceId, string peerNodeId, CancellationToken parentToken = default, CancellationToken secondaryToken = default)
    {
        var id = Interlocked.Increment(ref _nextId);
        var linked = (parentToken.CanBeCanceled, secondaryToken.CanBeCanceled) switch
        {
            (true, true) => CancellationTokenSource.CreateLinkedTokenSource(parentToken, secondaryToken),
            (true, false) => CancellationTokenSource.CreateLinkedTokenSource(parentToken),
            (false, true) => CancellationTokenSource.CreateLinkedTokenSource(secondaryToken),
            _ => new CancellationTokenSource(),
        };
        var entry = new LeaseEntry(id, spaceId, peerNodeId, linked);
        lock (_gate) _leases[id] = entry;
        return new HostShareLease(this, entry);
    }

    public int RevokePeer(string spaceId, string peerNodeId) => CancelMatching(e => string.Equals(e.SpaceId, spaceId, StringComparison.Ordinal) && string.Equals(e.PeerNodeId, peerNodeId, StringComparison.Ordinal));
    public int RevokePeer(string peerNodeId) => CancelMatching(e => string.Equals(e.PeerNodeId, peerNodeId, StringComparison.Ordinal));
    public int RevokeAll(string? spaceId = null) => CancelMatching(e => spaceId is null || string.Equals(e.SpaceId, spaceId, StringComparison.Ordinal));
    internal void Release(LeaseEntry entry) { lock (_gate) _leases.Remove(entry.Id); entry.Dispose(); }

    private int CancelMatching(Func<LeaseEntry, bool> predicate)
    {
        List<LeaseEntry> matches;
        lock (_gate) { matches = [.. _leases.Values.Where(predicate)]; foreach (var m in matches) _leases.Remove(m.Id); }
        return matches.Count(m => m.Cancel());
    }

    internal sealed class LeaseEntry(long id, string spaceId, string peerNodeId, CancellationTokenSource cts)
    {
        private readonly Lock _entryGate = new();
        private bool _disposed;
        public long Id { get; } = id;
        public string SpaceId { get; } = spaceId;
        public string PeerNodeId { get; } = peerNodeId;
        public CancellationToken Token => cts.Token;
        public bool Cancel() { lock (_entryGate) { if (_disposed) return false; cts.Cancel(); return true; } }
        public void Dispose() { lock (_entryGate) { if (_disposed) return; _disposed = true; cts.Dispose(); } }
    }
}

public sealed class HostShareLease : IDisposable
{
    private readonly HostShareLeaseTracker _tracker;
    private readonly HostShareLeaseTracker.LeaseEntry _entry;
    internal HostShareLease(HostShareLeaseTracker tracker, HostShareLeaseTracker.LeaseEntry entry) { _tracker = tracker; _entry = entry; }
    public string SpaceId => _entry.SpaceId;
    public string PeerNodeId => _entry.PeerNodeId;
    public CancellationToken Token => _entry.Token;
    public void Dispose() => _tracker.Release(_entry);
}
