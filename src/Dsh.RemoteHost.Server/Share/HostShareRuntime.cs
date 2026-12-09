using System.Collections.Concurrent;
using System.Text;

namespace Dsh.RemoteHost.Share;

public sealed record HostShareStartOptions(bool BindAllInterfaces = false, string? ControlSocketPath = null, string? ListenScope = null);

/** Manages HostShare activation state, peer hello authentication, active lease registration, and immediate revocation. */
public sealed class HostShareRuntime(string stateDirectory, HostShareIdentity identity, HostShareStore store, HostShareLeaseTracker leases) : IAsyncDisposable
{
    private const int MaxReplayEntries = 1024;
    private static readonly TimeSpan AuthSkewWindow = TimeSpan.FromMinutes(5);

    private readonly ConcurrentDictionary<string, long> _seenNonces = new(StringComparer.Ordinal);
    private readonly CancellationTokenSource _lifetimeCts = new();
    private readonly TaskCompletionSource _shutdownTcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int _stopped;

    public string NodeId => identity.NodeId;
    public HostShareStore Store => store;
    public HostShareLeaseTracker Leases => leases;
    public Exception? LastError { get; private set; }
    public Task ShutdownTask => _shutdownTcs.Task;

    /** Validates POSIX UNIX domain socket path byte bounds before creating a local control path. */
    public static void ValidateControlPathBounds(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        if (OperatingSystem.IsWindows()) return;
        var maxBytes = OperatingSystem.IsMacOS() || OperatingSystem.IsFreeBSD() ? 103 : 107;
        if (Encoding.UTF8.GetByteCount(path) > maxBytes)
            throw new PathTooLongException($"UNIX control socket path exceeds {maxBytes} UTF-8 bytes: {path}");
    }

    public Task<HostShareDiagnostics> TryStartWithStatusAsync(HostShareStartOptions? options = null, CancellationToken cancellationToken = default)
    {
        options ??= new HostShareStartOptions();
        var (scope, scopeError) = ResolveScope(options);
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (scopeError is not null) throw new InvalidOperationException(scopeError);
            if (options.ControlSocketPath is { } controlPath) ValidateControlPathBounds(controlPath);
            if (!Directory.Exists(stateDirectory)) Directory.CreateDirectory(stateDirectory);
            return Task.FromResult(new HostShareDiagnostics(true, "Running", identity.NodeId, scope, []));
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or PathTooLongException or InvalidOperationException)
        {
            LastError = error;
            _shutdownTcs.TrySetResult();
            var remediation = error switch
            {
                PathTooLongException => "Use a shorter host share state/run directory so the POSIX socket path stays within 103 bytes.",
                UnauthorizedAccessException => $"Ensure the current user owns and can access {stateDirectory}.",
                _ => "Inspect host_share settings and restart host share.",
            };
            return Task.FromResult(new HostShareDiagnostics(false, "Error", identity.NodeId, scope, [], error.Message, remediation));
        }
    }

    /** Authenticates a HostShare peer hello proof, optionally redeems an invitation, and registers a live lease. */
    public HostShareAuthorizedLease AuthenticateHello(HostShareHelloAuth auth, string? clientName, CancellationToken connectionLifetime, DateTimeOffset? nowUtc = null)
    {
        if (Volatile.Read(ref _stopped) != 0)
            throw new UnauthorizedAccessException("HostShare is stopped or disabled; enable with `dsharp host share enable`.");
        var now = nowUtc ?? DateTimeOffset.UtcNow;
        var nowMs = now.ToUnixTimeMilliseconds();
        if (Math.Abs(nowMs - auth.TimestampUnixMs) > (long)AuthSkewWindow.TotalMilliseconds)
            throw new UnauthorizedAccessException("HostShare hello proof expired or clock skew exceeded.");
        if (HostShareIdentity.VerifyHelloAuth(auth) is null)
            throw new UnauthorizedAccessException("HostShare hello signature verification failed.");

        var replayKey = $"{auth.PeerNodeId}:{auth.Nonce}";
        PruneSeenNonces(nowMs - (long)AuthSkewWindow.TotalMilliseconds);
        if (!_seenNonces.TryAdd(replayKey, auth.TimestampUnixMs))
            throw new UnauthorizedAccessException("HostShare hello nonce was already used.");

        if (!string.IsNullOrWhiteSpace(auth.InviteToken))
        {
            var payload = HostShareInviteTokens.Decode(auth.InviteToken);
            if (!string.Equals(payload.OwnerNodeId, identity.NodeId, StringComparison.Ordinal) || !string.Equals(payload.SpaceId, auth.SpaceId, StringComparison.Ordinal))
                throw new UnauthorizedAccessException("Invitation does not target this host or space.");
            store.RedeemInvitation(identity, payload.SpaceId, payload.InviteId, payload.Secret, auth.PeerNodeId, clientName, now);
        }

        var space = store.GetSpace(auth.SpaceId) ?? throw new UnauthorizedAccessException($"Unknown space: {auth.SpaceId}");
        var member = store.GetAuthorizedMember(auth.SpaceId, auth.PeerNodeId, now)
            ?? throw new UnauthorizedAccessException($"Peer {auth.PeerNodeId} is not an authorized member of space {auth.SpaceId}.");
        store.TouchPeer(auth.PeerNodeId, now);
        var lease = leases.RegisterLease(space.SpaceId, auth.PeerNodeId, connectionLifetime, _lifetimeCts.Token);
        return new(space, member, lease);
    }

    public HostShareRevokeResult RevokePeer(string spaceId, string peerNodeId)
    {
        var (_, removed) = store.RevokePeer(identity, spaceId, peerNodeId);
        var cancelled = leases.RevokePeer(spaceId, peerNodeId);
        var disconnected = !store.IsPeerAuthorizedInAnySpace(peerNodeId) ? cancelled : 0;
        return new(removed ? 1 : 0, cancelled, disconnected);
    }

    public HostShareRevokeResult RevokeAll(string? spaceId = null)
    {
        var changes = store.RevokeAll(identity, spaceId);
        var cancelled = leases.RevokeAll(spaceId);
        var disconnected = changes.Sum(c => c.RemovedPeers.Count(id => !store.IsPeerAuthorizedInAnySpace(id))) > 0 ? cancelled : 0;
        return new(changes.Count, cancelled, Math.Max(disconnected, cancelled));
    }

    public async Task StopAsync(CancellationToken cancellationToken = default)
    {
        if (Interlocked.Exchange(ref _stopped, 1) != 0) return;
        leases.RevokeAll();
        try { await _lifetimeCts.CancelAsync().ConfigureAwait(false); } catch (ObjectDisposedException) { }
        _shutdownTcs.TrySetResult();
    }

    public async ValueTask DisposeAsync() { await StopAsync().ConfigureAwait(false); _lifetimeCts.Dispose(); }

    private void PruneSeenNonces(long minTimestampMs)
    {
        if (_seenNonces.Count < MaxReplayEntries) return;
        foreach (var entry in _seenNonces)
            if (entry.Value < minTimestampMs) _seenNonces.TryRemove(entry.Key, out _);
        while (_seenNonces.Count >= MaxReplayEntries && _seenNonces.Keys.FirstOrDefault() is { } oldest)
            _seenNonces.TryRemove(oldest, out _);
    }

    private static (string Scope, string? Error) ResolveScope(HostShareStartOptions options)
    {
        if (options.ListenScope is null) return (options.BindAllInterfaces ? "lan" : "loopback", null);
        if (string.IsNullOrWhiteSpace(options.ListenScope) || string.Equals(options.ListenScope, "loopback", StringComparison.OrdinalIgnoreCase)) return ("loopback", null);
        if (string.Equals(options.ListenScope, "lan", StringComparison.OrdinalIgnoreCase)) return ("lan", null);
        return (options.ListenScope, $"Invalid host_share.listen_scope \"{options.ListenScope}\".");
    }
}

public sealed record HostShareAuthorizedLease(HostShareSpace Space, HostShareMember Member, HostShareLease Lease);
