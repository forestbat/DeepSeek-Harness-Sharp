using Dsh.RemoteHost.Rpc;
using Dsh.Transport;
using StreamJsonRpc;

namespace Dsh.RemoteHost;

/** host.share.* RPC adapter forwarding authenticated control calls to IRemoteShareBackend. */
internal sealed class HostShareMethods(IRemoteShareBackend backend, Action ensureAuthenticated) : IHostShareRpc
{
    public Task<HostShareStatusDto> StatusAsync(CancellationToken cancellationToken) { ensureAuthenticated(); return backend.StatusAsync(cancellationToken); }
    public Task<HostShareStatusDto> EnableAsync(HostShareEnableRequest request, CancellationToken cancellationToken) { ensureAuthenticated(); return backend.EnableAsync(request ?? new(), cancellationToken); }
    public Task<HostShareStatusDto> DisableAsync(CancellationToken cancellationToken) { ensureAuthenticated(); return backend.DisableAsync(cancellationToken); }
    public Task<HostShareSpaceDto> CreateSpaceAsync(HostShareSpaceCreateRequest request, CancellationToken cancellationToken)
    {
        ensureAuthenticated();
        return request is null || string.IsNullOrWhiteSpace(request.Name) ? throw new LocalRpcException("space.create requires Name") { ErrorCode = JsonRpcException.InvalidParams } : backend.CreateSpaceAsync(request, cancellationToken);
    }
    public Task<IReadOnlyList<HostShareSpaceDto>> ListSpacesAsync(CancellationToken cancellationToken) { ensureAuthenticated(); return backend.ListSpacesAsync(cancellationToken); }
    public Task<HostShareInviteResult> CreateInviteAsync(HostShareInviteRequest request, CancellationToken cancellationToken)
    {
        ensureAuthenticated();
        return request is null || string.IsNullOrWhiteSpace(request.SpaceId) ? throw new LocalRpcException("invite.create requires SpaceId") { ErrorCode = JsonRpcException.InvalidParams } : backend.CreateInviteAsync(request, cancellationToken);
    }
    public Task<HostShareSpaceDto> JoinAsync(HostShareJoinRequest request, CancellationToken cancellationToken)
    {
        ensureAuthenticated();
        return request is null || string.IsNullOrWhiteSpace(request.InviteToken) ? throw new LocalRpcException("join requires InviteToken") { ErrorCode = JsonRpcException.InvalidParams } : backend.JoinAsync(request, cancellationToken);
    }
    public Task<IReadOnlyList<HostSharePeerDto>> ListPeersAsync(CancellationToken cancellationToken) { ensureAuthenticated(); return backend.ListPeersAsync(cancellationToken); }
    public Task<HostShareRevokeResult> RevokePeerAsync(HostShareRevokeRequest request, CancellationToken cancellationToken)
    {
        ensureAuthenticated();
        return request is null || string.IsNullOrWhiteSpace(request.SpaceId) || string.IsNullOrWhiteSpace(request.PeerNodeId)
            ? throw new LocalRpcException("peer.revoke requires SpaceId and PeerNodeId") { ErrorCode = JsonRpcException.InvalidParams } : backend.RevokePeerAsync(request, cancellationToken);
    }
    public Task<HostShareRevokeResult> RevokeAllAsync(HostShareRevokeAllRequest request, CancellationToken cancellationToken) { ensureAuthenticated(); return backend.RevokeAllAsync(request ?? new(), cancellationToken); }
}
