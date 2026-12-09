using Dsh.RemoteHost.Rpc;
using Dsh.RemoteHost.Share;

namespace Dsh.RemoteHost;

/** host.notify.* requests against the host's notification history. */
internal sealed class HostNotifyMethods(HostNotificationCenter notifications, Func<HostShareAccessRequest, HostShareAccessGrant> authorize) : INotificationsRpc
{
    public async Task<RemoteNotifyPage> ListAsync(RemoteNotifyQuery? request, CancellationToken cancellationToken)
    {
        _ = authorize(HostShareAccessRequest.OwnerRequired);
        return await notifications.QueryAsync(request ?? new RemoteNotifyQuery(), cancellationToken).ConfigureAwait(false);
    }

    public async Task<int> MarkReadAsync(RemoteNotifyMarkRead request, CancellationToken cancellationToken)
    {
        _ = authorize(HostShareAccessRequest.OwnerRequired);
        return await notifications.MarkReadAsync(request, cancellationToken).ConfigureAwait(false);
    }
}
