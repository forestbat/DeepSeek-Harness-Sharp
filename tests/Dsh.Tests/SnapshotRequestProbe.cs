using Dsh.Core;
using Dsh.RemoteHost;

namespace Dsh.Tests;

/**
 * 测试用的宿主后端探针: 记录每次事件快照请求要了多少条、实际回了多少条事件。
 *
 * 保留字节路(切片/区间)能力并原样转发, 所以投影缓存续投、整段打开这些路径都能正常走字节;
 * 用例据此断言"续投不再把增量当成事件快照取回来"。
 */
internal sealed class SnapshotRequestProbe
{
    public int Requests { get; private set; }

    public int EventsReturned { get; private set; }

    public List<int> MaxEventsPerRequest { get; } = [];

    public void Reset()
    {
        Requests = 0;
        EventsReturned = 0;
        MaxEventsPerRequest.Clear();
    }

    public IRemoteHostBackend Decorate(IRemoteHostBackend inner) => new Backend(inner, this);

    private sealed class Backend(IRemoteHostBackend inner, SnapshotRequestProbe probe) : IRemoteHostBackend
    {
        public HostPendingDecisions Pending => inner.Pending;
        public HostSessionRegistry Sessions => inner.Sessions;
        public IRemoteSessionBackend Session { get; } = new ProbeSession(inner.Session, probe);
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

    private sealed class ProbeSession(IRemoteSessionBackend inner, SnapshotRequestProbe probe)
        : IRemoteSessionBackend, IRemoteLogSliceBackend, IRemoteLogChunkBackend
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
            probe.Requests += 1;
            probe.EventsReturned += snapshot.Events.Count;
            probe.MaxEventsPerRequest.Add(maxEvents);
            return snapshot;
        }

        public Task SendMessageAsync(string sessionId, string text, IReadOnlyList<RemoteImageBlock> images, CancellationToken cancellationToken)
            => inner.SendMessageAsync(sessionId, text, images, cancellationToken);

        public Task InterruptAsync(string sessionId, CancellationToken cancellationToken)
            => inner.InterruptAsync(sessionId, cancellationToken);

        public Task<IReadOnlyList<string>> ListToolsAsync(string sessionId, CancellationToken cancellationToken)
            => inner.ListToolsAsync(sessionId, cancellationToken);

        public Task<RemoteHostStream<RemoteSessionEvent>> SubscribeAsync(string sessionId, long fromSeq, CancellationToken cancellationToken)
            => inner.SubscribeAsync(sessionId, fromSeq, cancellationToken);

        public Task<RemoteLogSlice> GetSessionLogSliceAsync(string sessionId, long fromEvent, int maxEvents, CancellationToken cancellationToken)
            => ((IRemoteLogSliceBackend)inner).GetSessionLogSliceAsync(sessionId, fromEvent, maxEvents, cancellationToken);

        public Task<RemoteLogChunk> GetSessionLogChunkAsync(string sessionId, long fromByte, int maxBytes, CancellationToken cancellationToken)
            => ((IRemoteLogChunkBackend)inner).GetSessionLogChunkAsync(sessionId, fromByte, maxBytes, cancellationToken);
    }
}
