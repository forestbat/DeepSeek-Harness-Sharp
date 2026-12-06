using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;

namespace Dsh.RemoteHost.Share;

public sealed record HostShareStreamContext(HostShareSession Session, HostShareMuxStream Stream, ReadOnlyMemory<byte> Metadata, HostShareLease Lease, HostShareSpace Space, HostShareMember Member);
public delegate Task HostShareStreamHandler(HostShareStreamContext context, CancellationToken cancellationToken);
public sealed record HostShareStartOptions(bool BindAllInterfaces = false, int Port = 0, string? ControlSocketPath = null, HostShareStreamHandler? StreamHandler = null, string? ListenScope = null);

/** Coordinates encrypted P2P sessions, control frames, space sync, and PR 2 stream dispatch. */
public sealed partial class HostShareRuntime(string stateDirectory, HostShareIdentity identity, HostShareStore store, HostShareLeaseTracker leases, HostShareStreamHandler? streamHandler = null) : IAsyncDisposable
{
    private const string SpaceMetadataPrefix = "space:";
    private static readonly TimeSpan ControlTimeout = TimeSpan.FromSeconds(10);

    private readonly ConcurrentDictionary<HostShareSession, ConcurrentDictionary<string, TaskCompletionSource<HostShareControlFrame>>> _pendingControls = new();
    private readonly CancellationTokenSource _lifetimeCts = new();
    private readonly TaskCompletionSource _shutdownTcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly Lock _transportGate = new();
    private HostShareTransport? _transport;
    private HostShareStreamHandler? _streamHandler = streamHandler;
    private int _stopped;

    public string NodeId => identity.NodeId;
    public HostShareStore Store => store;
    public HostShareLeaseTracker Leases => leases;
    public HostShareStreamHandler? StreamHandler { get => _streamHandler; set => _streamHandler = value; }
    public HostShareTransport? Transport => _transport;
    public IPEndPoint? LocalEndPoint => _transport?.LocalEndPoint;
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

    public async Task<HostShareDiagnostics> TryStartWithStatusAsync(HostShareStartOptions? options = null, CancellationToken cancellationToken = default)
    {
        options ??= new HostShareStartOptions();
        var (bindAll, scope, scopeError) = ResolveScope(options);
        _streamHandler = options.StreamHandler ?? _streamHandler;
        try
        {
            if (scopeError is not null) throw new InvalidOperationException(scopeError);
            cancellationToken.ThrowIfCancellationRequested();
            if (options.ControlSocketPath is { } controlPath) ValidateControlPathBounds(controlPath);
            var transport = new HostShareTransport(identity, bindAll, options.Port);
            try { transport.Start(HandleAcceptedSessionAsync, _lifetimeCts.Token); }
            catch { await transport.DisposeAsync().ConfigureAwait(false); throw; }
            lock (_transportGate) _transport = transport;
            _ = MonitorLifetimeAsync();
            return new HostShareDiagnostics(true, "Running", identity.NodeId, scope, transport.ListenAddresses);
        }
        catch (Exception error) when (error is SocketException or IOException or UnauthorizedAccessException or PathTooLongException or InvalidOperationException)
        {
            LastError = error;
            _shutdownTcs.TrySetResult();
            var remediation = error switch
            {
                PathTooLongException => "Use a shorter host share state/run directory so the POSIX socket path stays within 103 bytes.",
                SocketException => "Ensure the port is available and host_share.listen_scope is valid ('loopback' or 'lan').",
                UnauthorizedAccessException => $"Ensure the current user owns and can access {stateDirectory}.",
                _ => "Inspect host_share settings and restart host share.",
            };
            return new HostShareDiagnostics(false, "Error", identity.NodeId, scope, [], error.Message, remediation);
        }
    }

    public async Task<HostShareSpace> RedeemInviteAsync(string inviteToken, string? displayName = null, CancellationToken cancellationToken = default)
    {
        var payload = HostShareInviteTokens.Decode(inviteToken);
        if (!IPEndPoint.TryParse(payload.Endpoint, out var endpoint)) throw new FormatException($"Invite token contains invalid endpoint \"{payload.Endpoint}\".");
        var transport = _transport;
        var ownsTransport = transport is null;
        transport ??= new HostShareTransport(identity, bindAllInterfaces: false);
        try
        {
            var session = await transport.ConnectAsync(endpoint, payload.OwnerNodeId, cancellationToken: cancellationToken).ConfigureAwait(false);
            AttachSession(session);
            var response = await SendControlRequestAsync(session, new HostShareControlFrame("invite_redeem", Guid.NewGuid().ToString("N"), InviteId: payload.InviteId, SpaceId: payload.SpaceId, Secret: payload.Secret, DisplayName: displayName), cancellationToken).ConfigureAwait(false);
            if (response.Kind == "error") throw new UnauthorizedAccessException(response.Error ?? "Invite redemption rejected.");
            if (response.Kind != "invite_redeem_ack" || response.Space is null) throw new IOException($"Unexpected response to invite_redeem: {response.Kind}");
            store.AcceptJoinedSpace(response.Space, payload.OwnerNodeId, identity.NodeId, nowUtc: DateTimeOffset.UtcNow);
            if (ownsTransport) await session.DisposeAsync().ConfigureAwait(false);
            return response.Space;
        }
        finally { if (ownsTransport) await transport.DisposeAsync().ConfigureAwait(false); }
    }

    public static async Task<HostShareSpace> RedeemInviteOnceAsync(string stateDirectory, HostShareIdentity identity, HostShareStore store, string inviteToken, string? displayName = null, CancellationToken cancellationToken = default)
    {
        await using var runtime = new HostShareRuntime(stateDirectory, identity, store, new HostShareLeaseTracker());
        return await runtime.RedeemInviteAsync(inviteToken, displayName, cancellationToken).ConfigureAwait(false);
    }

    public async Task<HostShareSession> ConnectAsync(IPEndPoint remoteEndPoint, string? expectedPeerNodeId = null, CancellationToken cancellationToken = default)
    {
        HostShareTransport transport;
        lock (_transportGate) transport = _transport ??= new HostShareTransport(identity, bindAllInterfaces: false);
        var session = await transport.ConnectAsync(remoteEndPoint, expectedPeerNodeId, cancellationToken: cancellationToken).ConfigureAwait(false);
        AttachSession(session);
        return session;
    }

    public async Task<long> PingAsync(HostShareSession session, CancellationToken cancellationToken = default)
    {
        var response = await SendControlRequestAsync(session, new HostShareControlFrame("ping", Guid.NewGuid().ToString("N"), TimestampMs: DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()), cancellationToken).ConfigureAwait(false);
        return response.Kind == "pong" ? response.TimestampMs ?? 0 : throw new IOException($"Unexpected response to ping: {response.Kind}");
    }

    public async Task<bool> SyncSpaceAsync(HostShareSession session, HostShareSpace space, CancellationToken cancellationToken = default)
    {
        var response = await SendControlRequestAsync(session, new HostShareControlFrame("space_sync", Guid.NewGuid().ToString("N"), SpaceId: space.SpaceId, Space: space), cancellationToken).ConfigureAwait(false);
        return response.Kind == "error" ? throw new UnauthorizedAccessException(response.Error ?? "Space sync rejected.") : response.Kind == "space_sync_ack";
    }

    public async Task<HostShareRevokeResult> RevokePeerAsync(string spaceId, string peerNodeId, CancellationToken cancellationToken = default)
    {
        var (updated, removed) = store.RevokePeer(identity, spaceId, peerNodeId);
        var cancelledLeases = leases.RevokePeer(spaceId, peerNodeId);
        var disconnected = 0;
        if (updated is not null && _transport is { } transport)
        {
            await NotifyPeerRevokedAsync(transport, peerNodeId, updated, cancellationToken).ConfigureAwait(false);
            if (!store.IsPeerAuthorizedInAnySpace(peerNodeId)) disconnected = transport.DisconnectPeer(peerNodeId);
        }
        return new(removed ? 1 : 0, cancelledLeases, disconnected);
    }

    public async Task<HostShareRevokeResult> RevokeAllAsync(string? spaceId = null, CancellationToken cancellationToken = default)
    {
        var changes = store.RevokeAll(identity, spaceId);
        var cancelledLeases = leases.RevokeAll(spaceId);
        var disconnected = 0;
        if (_transport is { } transport)
        {
            HashSet<string> affected = new(StringComparer.Ordinal);
            foreach (var (space, removedPeers) in changes)
                foreach (var peerId in removedPeers) { affected.Add(peerId); await NotifyPeerRevokedAsync(transport, peerId, space, cancellationToken).ConfigureAwait(false); }
            foreach (var peerId in affected) if (!store.IsPeerAuthorizedInAnySpace(peerId)) disconnected += transport.DisconnectPeer(peerId);
        }
        return new(changes.Count, cancelledLeases, disconnected);
    }

    public async Task StopAsync(CancellationToken cancellationToken = default)
    {
        if (Interlocked.Exchange(ref _stopped, 1) != 0) return;
        leases.RevokeAll();
        try { await _lifetimeCts.CancelAsync().ConfigureAwait(false); } catch (ObjectDisposedException) { }
        if (_transport is { } transport) await transport.DisposeAsync().ConfigureAwait(false);
        _shutdownTcs.TrySetResult();
    }

    public async ValueTask DisposeAsync() { await StopAsync().ConfigureAwait(false); _lifetimeCts.Dispose(); }

    private async Task MonitorLifetimeAsync()
    {
        try
        {
            var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using var reg = _lifetimeCts.Token.Register(() => tcs.TrySetResult());
            await tcs.Task.ConfigureAwait(false);
        }
        finally { _shutdownTcs.TrySetResult(); }
    }

    private Task HandleAcceptedSessionAsync(HostShareSession session, CancellationToken cancellationToken) { AttachSession(session); return Task.CompletedTask; }

    private void AttachSession(HostShareSession session)
    {
        _pendingControls[session] = new ConcurrentDictionary<string, TaskCompletionSource<HostShareControlFrame>>(StringComparer.Ordinal);
        session.Closed += OnSessionClosed;
        if (session.IsClosed) { OnSessionClosed(session); return; }
        session.StartReceiving(HandleControlPayloadAsync, HandleStreamOpenedAsync);
    }

    private void OnSessionClosed(HostShareSession closedSession)
    {
        if (_pendingControls.TryRemove(closedSession, out var pending))
            foreach (var pair in pending) pair.Value.TrySetException(new IOException("Host share session closed."));
    }

    private async Task HandleControlPayloadAsync(HostShareSession session, ReadOnlyMemory<byte> payload, CancellationToken cancellationToken)
    {
        HostShareControlFrame? frame;
        try { frame = JsonSerializer.Deserialize(payload.Span, HostShareJsonContext.Default.HostShareControlFrame); }
        catch (JsonException) { return; }
        if (frame is null) return;
        if (frame.Kind is "pong" or "invite_redeem_ack" or "space_sync_ack" or "error" && _pendingControls.TryGetValue(session, out var waiters) && waiters.TryRemove(frame.RequestId, out var waiter))
        { waiter.TrySetResult(frame); return; }

        store.TouchPeer(session.PeerNodeId);
        switch (frame.Kind)
        {
            case "ping": await SendControlSafeAsync(session, new("pong", frame.RequestId, TimestampMs: DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()), cancellationToken).ConfigureAwait(false); return;
            case "invite_redeem": await HandleInviteRedeemAsync(session, frame, cancellationToken).ConfigureAwait(false); return;
            case "space_sync": await HandleSpaceSyncAsync(session, frame, cancellationToken).ConfigureAwait(false); return;
            case "revoke_notify": await HandleRevokeNotifyAsync(session, frame).ConfigureAwait(false); return;
            default: await SendControlSafeAsync(session, new("error", frame.RequestId, Error: $"Unsupported control frame \"{frame.Kind}\"."), cancellationToken).ConfigureAwait(false); return;
        }
    }

    private async Task HandleInviteRedeemAsync(HostShareSession session, HostShareControlFrame frame, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(frame.SpaceId) || string.IsNullOrWhiteSpace(frame.InviteId) || string.IsNullOrWhiteSpace(frame.Secret))
        { await SendControlSafeAsync(session, new("error", frame.RequestId, Error: "invite_redeem requires SpaceId, InviteId, and Secret."), cancellationToken).ConfigureAwait(false); return; }
        try
        {
            var updated = store.RedeemInvitation(identity, frame.SpaceId, frame.InviteId, frame.Secret, session.PeerNodeId, frame.DisplayName);
            await SendControlSafeAsync(session, new("invite_redeem_ack", frame.RequestId, SpaceId: updated.SpaceId, Space: updated), cancellationToken).ConfigureAwait(false);
        }
        catch (Exception error) when (error is UnauthorizedAccessException or KeyNotFoundException or InvalidOperationException or ArgumentException)
        { await SendControlSafeAsync(session, new("error", frame.RequestId, Error: error.Message), cancellationToken).ConfigureAwait(false); }
    }

    private async Task HandleSpaceSyncAsync(HostShareSession session, HostShareControlFrame frame, CancellationToken cancellationToken)
    {
        if (frame.Space is null) { await SendControlSafeAsync(session, new("error", frame.RequestId, Error: "space_sync requires Space."), cancellationToken).ConfigureAwait(false); return; }
        var outcome = store.ApplySpaceSync(frame.Space, session.PeerNodeId);
        if (!outcome.Accepted) { await SendControlSafeAsync(session, new("error", frame.RequestId, Error: outcome.Reason), cancellationToken).ConfigureAwait(false); return; }
        foreach (var removed in outcome.RemovedPeers) { leases.RevokePeer(frame.Space.SpaceId, removed); if (!store.IsPeerAuthorizedInAnySpace(removed)) _transport?.DisconnectPeer(removed); }
        await SendControlSafeAsync(session, new("space_sync_ack", frame.RequestId, SpaceId: frame.Space.SpaceId), cancellationToken).ConfigureAwait(false);
    }

    private Task HandleRevokeNotifyAsync(HostShareSession session, HostShareControlFrame frame)
    {
        if (frame.Space is { } space)
        {
            if (store.ApplySpaceSync(space, session.PeerNodeId).Accepted && store.GetAuthorizedMember(space.SpaceId, identity.NodeId) is null)
            {
                leases.RevokeAll(space.SpaceId);
                if (!StillSharesSpaceWithPeer(session.PeerNodeId, space.SpaceId)) session.MarkClosed();
            }
            return Task.CompletedTask;
        }
        if (frame.SpaceId is { } spaceId && store.GetSpace(spaceId) is { } existing && string.Equals(session.PeerNodeId, existing.OwnerNodeId, StringComparison.Ordinal))
        {
            leases.RevokeAll(spaceId);
            if (!StillSharesSpaceWithPeer(session.PeerNodeId, spaceId)) session.MarkClosed();
        }
        return Task.CompletedTask;
    }

    private bool StillSharesSpaceWithPeer(string peerNodeId, string? revokedSpaceId = null)
        => store.ListSpaces().Any(s =>
            !string.Equals(s.SpaceId, revokedSpaceId, StringComparison.Ordinal)
            && ((string.Equals(s.OwnerNodeId, peerNodeId, StringComparison.Ordinal) && store.GetAuthorizedMember(s.SpaceId, identity.NodeId) is not null)
                || (string.Equals(s.OwnerNodeId, identity.NodeId, StringComparison.Ordinal) && store.GetAuthorizedMember(s.SpaceId, peerNodeId) is not null)));

    private async Task HandleStreamOpenedAsync(HostShareSession session, HostShareMuxStream stream, ReadOnlyMemory<byte> metadata, CancellationToken cancellationToken)
    {
        var handler = _streamHandler;
        var resolved = ResolveAuthorizedSpaceForPeer(session.PeerNodeId, metadata);
        if (handler is null || resolved is null) { await stream.DisposeAsync().ConfigureAwait(false); return; }
        var (space, member) = resolved.Value;
        using var lease = leases.RegisterLease(space.SpaceId, session.PeerNodeId, session.LifetimeToken);
        try { await handler(new(session, stream, metadata, lease, space, member), lease.Token).ConfigureAwait(false); }
        catch (OperationCanceledException) when (lease.Token.IsCancellationRequested || cancellationToken.IsCancellationRequested) { }
        finally { await stream.DisposeAsync().ConfigureAwait(false); }
    }

    private (HostShareSpace Space, HostShareMember Member)? ResolveAuthorizedSpaceForPeer(string peerNodeId, ReadOnlyMemory<byte> metadata)
    {
        if (!metadata.IsEmpty)
        {
            var text = Encoding.UTF8.GetString(metadata.Span);
            var newline = text.IndexOf('\n');
            var firstLine = newline >= 0 ? text[..newline] : text;
            if (firstLine.StartsWith(SpaceMetadataPrefix, StringComparison.Ordinal))
            {
                var requestedId = firstLine[SpaceMetadataPrefix.Length..].Trim();
                return store.GetSpace(requestedId) is { } s && store.GetAuthorizedMember(requestedId, peerNodeId) is { } m ? (s, m) : null;
            }
        }
        foreach (var space in store.ListSpaces())
            if (store.GetAuthorizedMember(space.SpaceId, peerNodeId) is { } member) return (space, member);
        return null;
    }

    private async Task<HostShareControlFrame> SendControlRequestAsync(HostShareSession session, HostShareControlFrame frame, CancellationToken cancellationToken)
    {
        if (session.IsClosed) throw new IOException("Host share session is closed.");
        if (!_pendingControls.TryGetValue(session, out var waiters)) throw new InvalidOperationException("Host share session is not attached to runtime.");
        var tcs = new TaskCompletionSource<HostShareControlFrame>(TaskCreationOptions.RunContinuationsAsynchronously);
        waiters[frame.RequestId] = tcs;
        try
        {
            await session.SendControlAsync(JsonSerializer.SerializeToUtf8Bytes(frame, HostShareJsonContext.Default.HostShareControlFrame), cancellationToken).ConfigureAwait(false);
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, session.LifetimeToken);
            timeoutCts.CancelAfter(ControlTimeout);
            return await tcs.Task.WaitAsync(timeoutCts.Token).ConfigureAwait(false);
        }
        finally { waiters.TryRemove(frame.RequestId, out _); }
    }

    private static async Task SendControlSafeAsync(HostShareSession session, HostShareControlFrame frame, CancellationToken cancellationToken)
    {
        try { await session.SendControlAsync(JsonSerializer.SerializeToUtf8Bytes(frame, HostShareJsonContext.Default.HostShareControlFrame), cancellationToken).ConfigureAwait(false); }
        catch (Exception error) when (error is IOException or ObjectDisposedException or OperationCanceledException) { }
    }

    private static async Task NotifyPeerRevokedAsync(HostShareTransport transport, string peerNodeId, HostShareSpace space, CancellationToken cancellationToken)
    {
        var sessions = transport.ActiveSessionsForPeer(peerNodeId);
        if (sessions.Count == 0) return;
        var json = JsonSerializer.SerializeToUtf8Bytes(new HostShareControlFrame("revoke_notify", Guid.NewGuid().ToString("N"), SpaceId: space.SpaceId, Space: space), HostShareJsonContext.Default.HostShareControlFrame);
        foreach (var session in sessions)
            try { await session.SendControlAsync(json, cancellationToken).ConfigureAwait(false); } catch (Exception error) when (error is IOException or ObjectDisposedException or OperationCanceledException) { }
    }

    private static (bool BindAll, string Scope, string? Error) ResolveScope(HostShareStartOptions options)
    {
        if (options.ListenScope is null) return (options.BindAllInterfaces, options.BindAllInterfaces ? "lan" : "loopback", null);
        if (string.IsNullOrWhiteSpace(options.ListenScope) || string.Equals(options.ListenScope, "loopback", StringComparison.OrdinalIgnoreCase)) return (false, "loopback", null);
        if (string.Equals(options.ListenScope, "lan", StringComparison.OrdinalIgnoreCase)) return (true, "lan", null);
        return (false, options.ListenScope, $"Invalid host_share.listen_scope \"{options.ListenScope}\".");
    }
}
