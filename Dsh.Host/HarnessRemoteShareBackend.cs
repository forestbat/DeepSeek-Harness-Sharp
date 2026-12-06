using Dsh.Boot;
using Dsh.RemoteHost;
using Dsh.RemoteHost.Rpc;
using Dsh.RemoteHost.Share;

namespace Dsh.Host;

/** Implements IRemoteShareBackend and IHostShareRpc over HostShareControl and settings.yaml host_share persistence. */
internal sealed class HarnessRemoteShareBackend(
    HarnessHome home,
    HostShareControl control,
    Func<HostShareSettings?>? readSettings = null) : IRemoteShareBackend, IHostShareRpc
{
    private const int DefaultInviteTtlSeconds = 3600;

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
        var endpoint = control.LastDiagnostics.ListenAddresses.FirstOrDefault() ?? "";
        var (invitation, token) = control.Store.CreateInvitation(control.Identity, request.SpaceId, capabilities, request.ExposedRoots, TimeSpan.FromSeconds(ttlSeconds), request.MaxUses, endpoint: endpoint);
        return Task.FromResult(new HostShareInviteResult(invitation.InviteId, invitation.SpaceId, token, invitation.ExpiresAtUtc));
    }

    public async Task<HostShareSpaceDto> JoinAsync(HostShareJoinRequest request, CancellationToken cancellationToken = default)
    {
        var space = control.Current is { } runtime
            ? await runtime.RedeemInviteAsync(request.InviteToken, request.DisplayName, cancellationToken).ConfigureAwait(false)
            : await HostShareRuntime.RedeemInviteOnceAsync(control.StateDirectory, control.Identity, control.Store, request.InviteToken, request.DisplayName, cancellationToken).ConfigureAwait(false);
        return ToDto(space);
    }

    public Task<IReadOnlyList<HostSharePeerDto>> ListPeersAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var connected = control.Current?.Transport?.ConnectedPeerIds().ToHashSet(StringComparer.Ordinal) ?? [];
        return Task.FromResult<IReadOnlyList<HostSharePeerDto>>([.. control.Store.ListPeers().Select(p =>
            new HostSharePeerDto(p.NodeId, p.DisplayName, p.SpaceIds, p.Capabilities.ToString(), p.ExpiresAtUtc, p.LastSeenUtc, connected.Contains(p.NodeId)))]);
    }

    public async Task<HostShareRevokeResult> RevokePeerAsync(HostShareRevokeRequest request, CancellationToken cancellationToken = default)
    {
        if (control.Current is { } runtime) return await runtime.RevokePeerAsync(request.SpaceId, request.PeerNodeId, cancellationToken).ConfigureAwait(false);
        var (_, removed) = control.Store.RevokePeer(control.Identity, request.SpaceId, request.PeerNodeId);
        return new(removed ? 1 : 0, control.Leases.RevokePeer(request.SpaceId, request.PeerNodeId), 0);
    }

    public async Task<HostShareRevokeResult> RevokeAllAsync(HostShareRevokeAllRequest request, CancellationToken cancellationToken = default)
    {
        if (control.Current is { } runtime) return await runtime.RevokeAllAsync(request.SpaceId, cancellationToken).ConfigureAwait(false);
        var changes = control.Store.RevokeAll(control.Identity, request.SpaceId);
        return new(changes.Count, control.Leases.RevokeAll(request.SpaceId), 0);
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
        [.. s.Members.Select(m => new HostShareMemberDto(m.NodeId, m.Capabilities.ToString(), m.ExposedRoots, m.ExpiresAtUtc))]);
}
