using Dsh.RemoteHost.Rpc;
using Dsh.RemoteHost.Share;

namespace Dsh.RemoteHost;

internal sealed class HostPluginsMethods(IRemotePluginsBackend backend, Func<HostShareAccessRequest, HostShareAccessGrant> authorize) : IPluginsRpc
{
    public async Task<IReadOnlyList<RemotePluginInfo>> ListAsync(CancellationToken cancellationToken)
    {
        _ = authorize(HostShareAccessRequest.OwnerRequired);
        return await backend.ListPluginsAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task<string> SetPermissionAsync(RemotePluginPermissionRequest request, CancellationToken cancellationToken)
    {
        _ = authorize(HostShareAccessRequest.OwnerRequired);
        return await backend.SetPluginPermissionAsync(request.Package, request.Permission, request.Allowed, cancellationToken).ConfigureAwait(false);
    }
}
