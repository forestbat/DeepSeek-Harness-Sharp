using Dsh.RemoteHost;

namespace Dsh.Tests;

/**
 * 测试用的宿主后端探针: 事件快照按给定的字节预算截页(切片复用生产侧规则)。
 *
 * 它只包 `IRemoteSessionBackend`, 字节路(切片/区间)能力因此不在握手通告里 ——
 * 用例用它把客户端逼到"事件快照按页续取"那条路上, 并在很小的数据上制造被截断的一页。
 */
internal sealed class SnapshotPageProbe(int pageBytes)
{
    public int PageBytes { get; } = pageBytes;

    public IRemoteHostBackend Decorate(IRemoteHostBackend inner) => new Backend(inner, this);

    private sealed class Backend(IRemoteHostBackend inner, SnapshotPageProbe probe) : IRemoteHostBackend
    {
        public HostPendingDecisions Pending => inner.Pending;
        public HostSessionRegistry Sessions => inner.Sessions;
        public IRemoteSessionBackend Session { get; } = new CuttingSession(inner.Session, probe);
        public Task<HostInfo> InfoAsync(CancellationToken cancellationToken) => inner.InfoAsync(cancellationToken);
        public IRemoteAgentBackend? Agent => inner.Agent;
        public IRemotePtyBackend? Pty => inner.Pty;
        public HostFileSystem? Files => inner.Files;
        public HostGitService? Git => inner.Git;
        public HostNotificationCenter? Notifications => inner.Notifications;
        public IRemoteSessionEditingBackend? SessionEditing => inner.SessionEditing;
        public IRemotePluginsBackend? Plugins => inner.Plugins;
        public IRemoteNetworkBackend? Network => inner.Network;
        public IRemoteEditorBackend? Editor => inner.Editor;
    }

    private sealed class CuttingSession(IRemoteSessionBackend inner, SnapshotPageProbe probe) : IRemoteSessionBackend
    {
        public Task<IReadOnlyList<RemoteSessionSummary>> ListSessionsAsync(CancellationToken cancellationToken)
            => inner.ListSessionsAsync(cancellationToken);

        public Task<RemoteSessionSummary> CreateSessionAsync(string cwd, RemoteModelRoute? route, RemoteProviderSpec? provider, CancellationToken cancellationToken)
            => inner.CreateSessionAsync(cwd, route, provider, cancellationToken);

        public Task<RemoteSessionSummary> ResumeSessionAsync(string sessionId, RemoteModelRoute? route, RemoteProviderSpec? provider, CancellationToken cancellationToken)
            => inner.ResumeSessionAsync(sessionId, route, provider, cancellationToken);

        public async Task<RemoteSessionSnapshot> GetSessionSnapshotAsync(
            string sessionId, long fromEvent, int maxEvents, CancellationToken cancellationToken)
        {
            var snapshot = await inner.GetSessionSnapshotAsync(sessionId, fromEvent, maxEvents, cancellationToken);
            return RemoteSnapshotPage.Slice(snapshot, fromEvent, probe.PageBytes, maxEvents);
        }

        public Task SendMessageAsync(string sessionId, string text, IReadOnlyList<RemoteImageBlock> images, CancellationToken cancellationToken)
            => inner.SendMessageAsync(sessionId, text, images, cancellationToken);

        public Task InterruptAsync(string sessionId, CancellationToken cancellationToken)
            => inner.InterruptAsync(sessionId, cancellationToken);

        public Task<IReadOnlyList<string>> ListToolsAsync(string sessionId, CancellationToken cancellationToken)
            => inner.ListToolsAsync(sessionId, cancellationToken);

        public Task<RemoteHostStream<RemoteSessionEvent>> SubscribeAsync(string sessionId, long fromSeq, CancellationToken cancellationToken)
            => inner.SubscribeAsync(sessionId, fromSeq, cancellationToken);
    }
}
