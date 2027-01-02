using Dsh.Core;
using Dsh.RemoteHost;

namespace Dsh.Tests;

/**
 * 测试用的宿主后端探针: 从 Reframe 那一刻起, 宿主报的日志字节数比真实的小 ——
 * 模拟宿主把碎帧合并成粗帧(或超大帧重切)之后重写了整份日志的字节布局。
 *
 * 事件一条不多一条不少, 变的只有"这份日志有多少字节" —— 前缀还作不作数不该由它决定。
 * 真实事故: 活跃会话每次打开都会触发后台换帧, 换帧后字节数变小, 投影缓存就被判成过期的, 于是每次重开
 * 都从"落后 N 条"开始整段重放; 空闲会话不换帧, 所以只有活动会话反复中招。
 */
internal sealed class ReframedLogProbe
{
    private volatile bool _reframed;

    /** 换帧发生在缓存写下之后: 从这里起这份日志比缓存记下的那份短。 */
    public void Reframe() => _reframed = true;

    public IRemoteHostBackend Decorate(IRemoteHostBackend inner) => new Backend(inner, this);

    private sealed class Backend(IRemoteHostBackend inner, ReframedLogProbe probe) : IRemoteHostBackend
    {
        public HostPendingDecisions Pending => inner.Pending;
        public HostSessionRegistry Sessions => inner.Sessions;
        public IRemoteSessionBackend Session { get; } = new ReframedSession(inner.Session, probe);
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

    private sealed class ReframedSession(IRemoteSessionBackend inner, ReframedLogProbe probe)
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
            // 换帧把碎帧合并成粗帧: 同样的内容压缩得更小(每帧的哈希与独立压缩都省掉了), 事件一条不少,
            // 变的只有"这份日志有多少字节", 于是"从哪个字节往后读"不再接得上。
            return probe._reframed ? snapshot with { LogLength = snapshot.LogLength / 2 } : snapshot;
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
