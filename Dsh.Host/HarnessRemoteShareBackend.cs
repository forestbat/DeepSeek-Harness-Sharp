using System.Net;
using System.Net.Sockets;
using Dsh.Boot;
using Dsh.Core;
using Dsh.RemoteHost;
using Dsh.RemoteHost.Rpc;
using Dsh.RemoteHost.Share;
using Dsh.Runtime;

namespace Dsh.Host;

/** Implements IRemoteShareBackend, IHostShareRpc, and IHostShareRoomSpaceAuthority over HostShareControl. */
internal sealed class HarnessRemoteShareBackend(
    HarnessHome home,
    HostShareControl control,
    Func<HostShareSettings?>? readSettings = null,
    Func<PermissionRules?>? readSafetyRules = null) : IRemoteShareBackend, IHostShareRpc, IHostShareRoomSpaceAuthority
{
    private const int DefaultInviteTtlSeconds = 3600;

    public HostShareControl Control => control;
    public PermissionRules? ReadPermissionRules() => readSafetyRules?.Invoke();

    public bool IsSpaceKnown(string spaceId)
        => !string.IsNullOrWhiteSpace(spaceId) && control.Store.GetSpace(spaceId) is not null;

    public HostShareRoomMember? ResolveSpaceMember(string spaceId, string nodeId)
    {
        if (string.IsNullOrWhiteSpace(spaceId) || string.IsNullOrWhiteSpace(nodeId))
            return null;
        if (control.Store.GetAuthorizedMember(spaceId, nodeId) is not { } member)
            return null;
        return new HostShareRoomMember(
            member.NodeId,
            (member.Capabilities & HostShareCapabilities.Agent) == HostShareCapabilities.Agent,
            member.ExpiresAtUtc);
    }

    public HostShareSettings? ReadEffectiveSettings()
        => readSettings?.Invoke() ?? (File.Exists(home.SettingsFile) ? HarnessSettings.Load(home).HostShare : null);

    public Task<HostShareStatusDto> StatusAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var settings = ReadEffectiveSettings();
        var diagnostics = control.LastDiagnostics;
        var store = control.Store;
        var scope = control.Current is not null ? diagnostics.ListenScope : NormalizeScopeOrRaw(settings?.ListenScope);
        return Task.FromResult(new HostShareStatusDto(
            settings?.Enabled ?? false, control.State, control.TryGetNodeId() ?? "", scope,
            diagnostics.ListenAddresses, store.SpaceCount, store.PeerCount, control.Leases.ActiveLeaseCount, diagnostics.Error, diagnostics.Remediation));
    }

    public async Task<HostShareStatusDto> EnableAsync(HostShareEnableRequest request, CancellationToken cancellationToken = default)
    {
        var scope = NormalizeScope(request.ListenScope ?? ReadEffectiveSettings()?.ListenScope ?? HostShareSettings.LoopbackScope);
        SaveSettings(home, enabled: true, scope);
        await control.RestartAsync(new HostShareStartOptions(BindAllInterfaces: scope == HostShareSettings.LanScope, ListenScope: scope), cancellationToken).ConfigureAwait(false);
        return await StatusAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task<HostShareStatusDto> DisableAsync(CancellationToken cancellationToken = default)
    {
        var scope = NormalizeScopeOrRaw(ReadEffectiveSettings()?.ListenScope);
        SaveSettings(home, enabled: false, scope is HostShareSettings.LanScope or HostShareSettings.LoopbackScope ? scope : HostShareSettings.LoopbackScope);
        await control.StopAsync(cancellationToken).ConfigureAwait(false);
        return await StatusAsync(cancellationToken).ConfigureAwait(false);
    }

    public Task<HostShareSpaceDto> CreateSpaceAsync(HostShareSpaceCreateRequest request, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult(ToDto(control.Store.CreateSpace(control.Identity, request.Name)));
    }

    public Task<IReadOnlyList<HostShareSpaceDto>> ListSpacesAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult<IReadOnlyList<HostShareSpaceDto>>([.. control.Store.ListSpaces().Select(ToDto)]);
    }

    public Task<HostShareInviteResult> CreateInviteAsync(HostShareInviteRequest request, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var ttlSeconds = request.TtlSeconds ?? DefaultInviteTtlSeconds;
        if (ttlSeconds <= 0) throw new ArgumentOutOfRangeException(nameof(request), "Invite TTL seconds must be positive.");
        var capabilities = HostShareCapabilityParser.Parse(request.Capabilities, HostShareCapabilities.FilesRead);
        var endpoint = string.IsNullOrWhiteSpace(request.Endpoint) ? "" : request.Endpoint.Trim();
        var (invitation, token) = control.Store.CreateInvitation(control.Identity, request.SpaceId, capabilities, request.ExposedRoots, TimeSpan.FromSeconds(ttlSeconds), request.MaxUses, endpoint: endpoint);
        return Task.FromResult(new HostShareInviteResult(invitation.InviteId, invitation.SpaceId, token, invitation.ExpiresAtUtc));
    }

    public async Task<HostShareSpaceDto> JoinAsync(HostShareJoinRequest request, CancellationToken cancellationToken = default)
    {
        var payload = HostShareInviteTokens.Decode(request.InviteToken);
        var endpointText = !string.IsNullOrWhiteSpace(request.Endpoint) ? request.Endpoint.Trim() : payload.Endpoint;
        if (!IPEndPoint.TryParse(endpointText, out var endpoint))
            throw new InvalidOperationException("Invite token has no direct endpoint; pass --endpoint <host:port> for `dsharp host serve --listen`, or connect via RemoteHostClient using HostShareHelloAuth over SSH/Iroh.");

        using var tcp = new TcpClient();
        await tcp.ConnectAsync(endpoint.Address, endpoint.Port, cancellationToken).ConfigureAwait(false);
        await using var stream = tcp.GetStream();
        var shareAuth = HostShareIdentity.SignHelloAuth(control.Identity, payload.SpaceId, request.InviteToken);
        await using var client = await RemoteHostClient.ConnectAsync(stream, token: null, request.DisplayName, shareAuth, cancellationToken).ConfigureAwait(false);
        var spaces = await client.ListShareSpacesAsync(cancellationToken).ConfigureAwait(false);
        var dto = spaces.FirstOrDefault(s => string.Equals(s.SpaceId, payload.SpaceId, StringComparison.Ordinal))
            ?? throw new IOException($"Remote host did not return space {payload.SpaceId} after invite redemption.");
        var space = ToModel(dto);
        control.Store.AcceptJoinedSpace(space, payload.OwnerNodeId, control.Identity.NodeId, nowUtc: DateTimeOffset.UtcNow);
        return ToDto(space);
    }

    public Task<IReadOnlyList<HostSharePeerDto>> ListPeersAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var connected = control.Leases.ConnectedPeerIds();
        return Task.FromResult<IReadOnlyList<HostSharePeerDto>>([.. control.Store.ListPeers().Select(p =>
            new HostSharePeerDto(p.NodeId, p.DisplayName, p.SpaceIds, p.Capabilities.ToString(), p.ExpiresAtUtc, p.LastSeenUtc, connected.Contains(p.NodeId)))]);
    }

    public Task<HostShareRevokeResult> RevokePeerAsync(HostShareRevokeRequest request, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (control.Current is { } runtime) return Task.FromResult(runtime.RevokePeer(request.SpaceId, request.PeerNodeId));
        var (_, removed) = control.Store.RevokePeer(control.Identity, request.SpaceId, request.PeerNodeId);
        return Task.FromResult(new HostShareRevokeResult(removed ? 1 : 0, control.Leases.RevokePeer(request.SpaceId, request.PeerNodeId), 0));
    }

    public Task<HostShareRevokeResult> RevokeAllAsync(HostShareRevokeAllRequest request, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (control.Current is { } runtime) return Task.FromResult(runtime.RevokeAll(request.SpaceId));
        var changes = control.Store.RevokeAll(control.Identity, request.SpaceId);
        return Task.FromResult(new HostShareRevokeResult(changes.Count, control.Leases.RevokeAll(request.SpaceId), 0));
    }

    internal static void SaveSettings(HarnessHome home, bool enabled, string listenScope)
    {
        Directory.CreateDirectory(home.Root);
        HarnessSettings.Update(home, settings => { settings.HostShare = new HostShareSettings { Enabled = enabled, ListenScope = listenScope }; return true; });
    }

    internal static string NormalizeScope(string? scope) => scope switch
    {
        null or "" => HostShareSettings.LoopbackScope,
        _ when string.Equals(scope, HostShareSettings.LoopbackScope, StringComparison.OrdinalIgnoreCase) => HostShareSettings.LoopbackScope,
        _ when string.Equals(scope, HostShareSettings.LanScope, StringComparison.OrdinalIgnoreCase) => HostShareSettings.LanScope,
        _ => throw new ArgumentException($"Invalid host share listen_scope \"{scope}\" (expected loopback or lan)."),
    };

    private static string NormalizeScopeOrRaw(string? scope) => string.IsNullOrWhiteSpace(scope) ? HostShareSettings.LoopbackScope
        : string.Equals(scope, HostShareSettings.LoopbackScope, StringComparison.OrdinalIgnoreCase) ? HostShareSettings.LoopbackScope
        : string.Equals(scope, HostShareSettings.LanScope, StringComparison.OrdinalIgnoreCase) ? HostShareSettings.LanScope : scope;

    private static HostShareSpaceDto ToDto(HostShareSpace s) => new(
        s.SpaceId, s.Name, s.OwnerNodeId, s.Generation, s.ChainHash,
        [.. s.Members.Select(m => new HostShareMemberDto(m.NodeId, m.Capabilities.ToString(), m.ExposedRoots, m.ExpiresAtUtc))],
        s.PrevChainHash, s.OwnerSignature);

    private static HostShareSpace ToModel(HostShareSpaceDto dto) => new(
        dto.SpaceId, dto.Name, dto.OwnerNodeId, dto.Generation, dto.PrevChainHash ?? HostShareSpaceSigner.InitialPrevChainHash, dto.ChainHash,
        [.. dto.Members.Select(m => new HostShareMember(m.NodeId, HostShareCapabilityParser.Parse(m.Capabilities, HostShareCapabilities.None), m.ExposedRoots, m.ExpiresAtUtc))],
        dto.OwnerSignature ?? "");
}
