using Dsh.RemoteHost.Rpc;

namespace Dsh.RemoteHost;

/** Client implementation of the optional pane domain: publish this window's panes, take back queued input. */
public sealed class RemotePaneClient(IPaneRpc rpc) : IWorkspacePanes
{
    public Task PublishPanesAsync(RemotePaneWindow window, CancellationToken cancellationToken = default)
        => rpc.PublishAsync(window, cancellationToken);

    public Task RetractPanesAsync(string windowId, CancellationToken cancellationToken = default)
        => rpc.RetractAsync(new RemotePaneRef(windowId), cancellationToken);

    public Task<IReadOnlyList<RemotePaneInput>> PollPaneInputsAsync(string windowId, CancellationToken cancellationToken = default)
        => rpc.PollAsync(new RemotePaneRef(windowId), cancellationToken);
}
