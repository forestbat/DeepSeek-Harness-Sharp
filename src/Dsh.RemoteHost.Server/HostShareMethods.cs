using Dsh.RemoteHost.Rpc;
using Dsh.RemoteHost.Share;
using Dsh.Transport;
using StreamJsonRpc;

namespace Dsh.RemoteHost;

/** host.share.* RPC adapter forwarding authenticated control calls to IRemoteShareBackend. */
internal sealed class HostShareMethods(
    IRemoteShareBackend backend,
    Func<HostShareAccessRequest, HostShareAccessGrant> authorize,
    Func<HostShareSpaceDto?>? scopedSpaceLookup = null) : IHostShareRpc
{
    public Task<HostShareStatusDto> StatusAsync(CancellationToken cancellationToken) { _ = authorize(HostShareAccessRequest.OwnerRequired); return backend.StatusAsync(cancellationToken); }
    public Task<HostShareStatusDto> EnableAsync(HostShareEnableRequest request, CancellationToken cancellationToken) { _ = authorize(HostShareAccessRequest.OwnerRequired); return backend.EnableAsync(request ?? new(), cancellationToken); }
    public Task<HostShareStatusDto> DisableAsync(CancellationToken cancellationToken) { _ = authorize(HostShareAccessRequest.OwnerRequired); return backend.DisableAsync(cancellationToken); }
    public Task<HostShareSpaceDto> CreateSpaceAsync(HostShareSpaceCreateRequest request, CancellationToken cancellationToken)
    {
        _ = authorize(HostShareAccessRequest.OwnerRequired);
        return request is null || string.IsNullOrWhiteSpace(request.Name) ? throw new LocalRpcException("space.create requires Name") { ErrorCode = JsonRpcException.InvalidParams } : backend.CreateSpaceAsync(request, cancellationToken);
    }
    public async Task<IReadOnlyList<HostShareSpaceDto>> ListSpacesAsync(CancellationToken cancellationToken)
    {
        var grant = authorize(new(HostShareCapabilities.None));
        if (!grant.IsScoped)
            return await backend.ListSpacesAsync(cancellationToken).ConfigureAwait(false);
        return scopedSpaceLookup?.Invoke() is { } space ? [space] : [];
    }
    public Task<HostShareInviteResult> CreateInviteAsync(HostShareInviteRequest request, CancellationToken cancellationToken)
    {
        _ = authorize(HostShareAccessRequest.OwnerRequired);
        return request is null || string.IsNullOrWhiteSpace(request.SpaceId) ? throw new LocalRpcException("invite.create requires SpaceId") { ErrorCode = JsonRpcException.InvalidParams } : backend.CreateInviteAsync(request, cancellationToken);
    }
    public Task<HostShareSpaceDto> JoinAsync(HostShareJoinRequest request, CancellationToken cancellationToken)
    {
        _ = authorize(HostShareAccessRequest.OwnerRequired);
        return request is null || string.IsNullOrWhiteSpace(request.InviteToken) ? throw new LocalRpcException("join requires InviteToken") { ErrorCode = JsonRpcException.InvalidParams } : backend.JoinAsync(request, cancellationToken);
    }
    public Task<IReadOnlyList<HostSharePeerDto>> ListPeersAsync(CancellationToken cancellationToken) { _ = authorize(HostShareAccessRequest.OwnerRequired); return backend.ListPeersAsync(cancellationToken); }
    public Task<HostShareRevokeResult> RevokePeerAsync(HostShareRevokeRequest request, CancellationToken cancellationToken)
    {
        _ = authorize(HostShareAccessRequest.OwnerRequired);
        return request is null || string.IsNullOrWhiteSpace(request.SpaceId) || string.IsNullOrWhiteSpace(request.PeerNodeId)
            ? throw new LocalRpcException("peer.revoke requires SpaceId and PeerNodeId") { ErrorCode = JsonRpcException.InvalidParams } : backend.RevokePeerAsync(request, cancellationToken);
    }
    public Task<HostShareRevokeResult> RevokeAllAsync(HostShareRevokeAllRequest request, CancellationToken cancellationToken) { _ = authorize(HostShareAccessRequest.OwnerRequired); return backend.RevokeAllAsync(request ?? new(), cancellationToken); }
}
