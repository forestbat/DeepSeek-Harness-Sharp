using Dsh.Core;
using Dsh.Llm;
using Dsh.Persistence;
using Dsh.RemoteHost;
using Dsh.Runtime;
using Dsh.Workspace;

namespace Dsh.Tui;

/**
 * 远端会话在本进程的投影: 打开时把整段历史**并行**取齐, 之后跳转/滚动全在本地。
 *
 * 与 GUI 的 `HostChatSession` 是同一条路径、同一套判据: 历史按页并发取(4 路、一页 2 万条),
 * 事件常驻内存而消息不物化 —— 窗格要渲染多少行由它自己回放多少, 与"历史取了几页"无关。
 *
 * 为什么不按需取页: `/timestamp jump` 到一条很早的消息时, 按需分页要把中间整段搬回来(百万条会话
 * 是几百个往返, 实测几十秒), 而"跳转要立刻到位"是用户最基本的期待。整段取齐是一次性的代价
 * (与 GUI 打开同一个量级), 换来之后任何一条消息的跳转都是本地滚动。
 *
 * 视图把 `Session` 登记进本进程的 `SessionStore`, 于是宿主推来的事件会照常变成 `SessionEventNotification`,
 * 窗格按"看见过的事件"渲染的那条路不用为远端单独写一遍(与本地会话同一条链路)。
 * 会话本体仍在宿主里: 这里只有投影, 写入一律走 RPC。
 */
internal sealed class RemoteSessionView : IDisposable
{
    /** 一次取多少条: 与 GUI 的 `HistoryPageEvents` 同一个单价。 */
    private const int PageEvents = HostProtocol.HistoryPageEvents;

    /** 同时在飞的取页请求数: 按本机 CPU 数给(见 `HostProtocol.HistoryPageParallelism`)。 */
    private static readonly int PageFetchParallelism = HostProtocol.HistoryPageParallelism;

    private readonly IWorkspaceHost _host;
    private readonly CancellationTokenSource _lifetime = new();
    private readonly Lock _gate = new();
    private readonly IDisposable? _registration;
    private bool _disposed;

    private RemoteSessionView(IWorkspaceHost host, Session session, IDisposable? registration)
    {
        _host = host;
        Session = session;
        _registration = registration;
    }

    public Session Session { get; }

    /** 宿主侧的会话 id(订阅与写入都用它)。 */
    public string HostSessionId => Session.Id.Value;

    /** 接管一个已在宿主里存在的会话(活会话或历史都行)。 */
    public static async Task<RemoteSessionView> OpenAsync(
        Context ctx,
        IWorkspaceHost host,
        string sessionId,
        CancellationToken cancellationToken)
    {
        var snapshot = await LoadWholeHistoryAsync(host, sessionId, cancellationToken).ConfigureAwait(false);
        // 镜像不补 `session/end-seed`: 那一条会在宿主的号段上凭空多占一个, 之后同号事件全被序号守卫丢掉。
        var session = Session.FromRestore(
            SessionId.Create(sessionId), snapshot.Events, snapshot.Header, inheritedEventCount: 0, sealSeed: false);
        var store = ctx.Get<SessionStore>(SessionStore.ServiceName, false);
        var view = new RemoteSessionView(host, session, store?.TryEnter(session));
        _ = Task.Run(() => view.PumpAsync(snapshot.TotalEventCount));
        return view;
    }

    /**
     * 整段历史, 一次取齐: 优先日志字节切片(与 GUI 同一个 `RemoteHistoryLoader`), 取不到才退回事件快照。
     *
     * 任何一页取不回来都让异常逃出去 —— 半段历史会让"滚动条/时间轴只覆盖一段"且用户不知道少的是哪一段,
     * 比打不开更难查。
     */
    private static async Task<RemoteSessionSnapshot> LoadWholeHistoryAsync(
        IWorkspaceHost host,
        string sessionId,
        CancellationToken cancellationToken)
    {
        if (host is not RemoteHostClient paged)
            return await host.GetSessionSnapshotAsync(sessionId, cancellationToken).ConfigureAwait(false);

        var total = await paged.TotalEventCountAsync(sessionId, cancellationToken).ConfigureAwait(false);
        if (total <= 0)
            return await paged.GetSessionSnapshotRangeAsync(sessionId, 0, 1, cancellationToken).ConfigureAwait(false);

        if (await RemoteHistoryLoader.LoadWholeAsync(paged, sessionId, total, cancellationToken).ConfigureAwait(false) is { } sliced)
            return sliced;

        var pages = (int)((total + PageEvents - 1) / PageEvents);
        var fetched = new IReadOnlyList<SessionEvent>?[pages];
        await Parallel.ForEachAsync(
            Enumerable.Range(0, pages),
            new ParallelOptions { MaxDegreeOfParallelism = PageFetchParallelism, CancellationToken = cancellationToken },
            async (page, token) =>
            {
                var from = (long)page * PageEvents;
                var count = (int)Math.Min(PageEvents, total - from);
                fetched[page] = (await paged.GetSessionHistoryRangeAsync(sessionId, from, count, token)
                    .ConfigureAwait(false)).Events;
            }).ConfigureAwait(false);

        var events = new List<SessionEvent>((int)Math.Min(total, Array.MaxLength));
        foreach (var page in fetched)
            events.AddRange(page ?? throw new InvalidDataException("会话历史有一页没有取回来"));
        var head = await paged.GetSessionSnapshotRangeAsync(sessionId, 0, 1, cancellationToken).ConfigureAwait(false);
        return head with { Events = events };
    }

    /** 实时事件: 逐条追加到本地投影; 序号出现空洞说明与宿主错位, 丢掉那几条等下次重开。 */
    private async Task PumpAsync(long fromSeq)
    {
        try
        {
            await foreach (var frame in _host.SubscribeAsync(HostSessionId, fromSeq, _lifetime.Token).ConfigureAwait(false))
            {
                if (frame.Event is not { } sessionEvent)
                    continue;
                lock (_gate)
                {
                    if (sessionEvent.Seq != Session.Seq)
                        continue;
                    Session.Append(sessionEvent.Data, sessionEvent.SurfaceOp, sessionEvent.SourceEventSeqs);
                }
            }
        }
        catch (Exception)
        {
            // 宿主断开/被重启: 投影到此为止, 状态由调用方收尾。
        }
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        _lifetime.Cancel();
        _lifetime.Dispose();
        _registration?.Dispose();
    }
}
