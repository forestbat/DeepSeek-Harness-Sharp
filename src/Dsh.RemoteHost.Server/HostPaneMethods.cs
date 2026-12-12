using Dsh.RemoteHost.Rpc;
using Dsh.RemoteHost.Share;

namespace Dsh.RemoteHost;

/**
 * Connection-local pane RPC adapter.
 *
 * 发布的窗口属于这条连接: 连接结束(客户端退出、崩溃、网络断)时把它的窗口表一并撤掉,
 * 否则宿主会一直记着一个再也不会更新的窗格目录, pane_list 就会列出已经消失的窗格。
 */
internal sealed class HostPaneMethods(IRemotePaneBackend backend, Func<HostShareAccessRequest, HostShareAccessGrant> authorize) : IPaneRpc, IDisposable
{
    private readonly HashSet<string> _published = new(StringComparer.Ordinal);

    public Task<bool> PublishAsync(RemotePaneWindow request, CancellationToken cancellationToken)
    {
        _ = authorize(HostShareAccessRequest.OwnerRequired);
        lock (_published)
            _published.Add(request.WindowId);
        backend.PublishPanes(request);
        return Task.FromResult(true);
    }

    public Task<bool> RetractAsync(RemotePaneRef request, CancellationToken cancellationToken)
    {
        _ = authorize(HostShareAccessRequest.OwnerRequired);
        lock (_published)
            _published.Remove(request.WindowId);
        backend.RetractPanes(request.WindowId);
        return Task.FromResult(true);
    }

    public Task<IReadOnlyList<RemotePaneInput>> PollAsync(RemotePaneRef request, CancellationToken cancellationToken)
    {
        _ = authorize(HostShareAccessRequest.OwnerRequired);
        return backend.PollPaneInputsAsync(request.WindowId, cancellationToken);
    }

    public void Dispose()
    {
        string[] windows;
        lock (_published)
        {
            windows = [.. _published];
            _published.Clear();
        }
        foreach (var windowId in windows)
            backend.RetractPanes(windowId);
    }
}

