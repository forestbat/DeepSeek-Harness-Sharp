using Dsh.Core;
using Dsh.RemoteHost;

namespace Dsh.Tests;

/**
 * 测试用的宿主后端探针: 把会话历史的**最后一条**永远扣住不给。
 *
 * 它模拟的是**补不齐**的宿主(最后一条事件取不回来): 客户端必须照样把会话打开、说明缺哪一段、不写缓存、不无限重试。
 * 扣的是整段会话的最后一条, 与页多大无关 —— 按页扣会把每一页的末条都当成缺口, 那测的就不是"末尾补不齐"了。
 * 故意不实现 IRemoteLogSliceBackend —— 那样客户端才会走事件快照这条路。
 */
internal sealed class ShortPageProbe
{
    public int SnapshotRequests { get; private set; }

    public IRemoteHostBackend Decorate(IRemoteHostBackend inner) => new Backend(inner, this);

    private sealed class Backend(IRemoteHostBackend inner, ShortPageProbe probe) : IRemoteHostBackend
    {
        public HostPendingDecisions Pending => inner.Pending;
        public HostSessionRegistry Sessions => inner.Sessions;
        public IRemoteSessionBackend Session { get; } = new ShortSession(inner.Session, probe);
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

    private sealed class ShortSession(IRemoteSessionBackend inner, ShortPageProbe probe) : IRemoteSessionBackend
    {
        public Task<IReadOnlyList<RemoteSessionSummary>> ListSessionsAsync(CancellationToken cancellationToken)
            => inner.ListSessionsAsync(cancellationToken);

        public Task<RemoteSessionSummary> CreateSessionAsync(string cwd, RemoteModelRoute? route, RemoteProviderSpec? provider, CancellationToken cancellationToken)
            => inner.CreateSessionAsync(cwd, route, provider, cancellationToken);

        public Task<RemoteSessionSummary> ResumeSessionAsync(string sessionId, RemoteModelRoute? route, RemoteProviderSpec? provider, CancellationToken cancellationToken)
            => inner.ResumeSessionAsync(sessionId, route, provider, cancellationToken);

        /** 永远少给最后一条: 客户端补不齐, 但必须能打开并说清楚。没有事件时没有"最后一条", 原样返回。 */
        public async Task<RemoteSessionSnapshot> GetSessionSnapshotAsync(
            string sessionId, long fromEvent, int maxEvents, CancellationToken cancellationToken)
        {
            probe.SnapshotRequests += 1;
            var snapshot = await inner.GetSessionSnapshotAsync(sessionId, fromEvent, maxEvents, cancellationToken);
            if (snapshot.TotalEventCount <= 0)
                return snapshot;
            var last = snapshot.TotalEventCount - 1;
            var kept = new List<SessionEvent>(snapshot.Events.Count);
            foreach (var sessionEvent in snapshot.Events)
            {
                if (sessionEvent.Seq != last)
                    kept.Add(sessionEvent);
            }
            return snapshot with { Events = kept };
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