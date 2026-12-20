using Dsh.Agent;
using Dsh.Core;
using Dsh.Llm;
using Dsh.Persistence;
using Dsh.RemoteHost;
using Dsh.RemoteHost.Client;
using Dsh.Runtime;
using Dsh.Workspace;

namespace Dsh.Tui;

/**
 * 远端会话在本进程的投影: 打开时只搬**压缩字节**与索引, 事件按需解。
 *
 * 与 GUI 的 `HostChatSession` 是同一条路径、同一套判据: 整段历史由 `RemoteHistoryLoader` 按字节区间并发取回
 * (段数 = 本机核数, 段大小 = 总字节 / 段数), 交给 `SessionEventLog` 建索引 —— 条数、序号、时刻来自帧信封,
 * 一条负载都不建。`Session` 以**窗口化**方式打开(常驻尾窗 + 前缀按页读), 于是打开百万条会话的成本
 * 不再随历史长度线性增长: 视口要渲染哪几十条, 就解哪几十条。
 *
 * 为什么不再整段物化: 整段物化的解析与常驻内存都与历史长度成正比, 而用户真正看到的是视口里那几十条。
 *
 * 为什么不按需取页: `/timestamp jump` 到一条很早的消息时, 按需分页要把中间整段搬回来(百万条会话
 * 是几百个往返)。这里取的是**整段字节**(压缩后只有十几 MB)与索引, 之后的跳转/滚动全在本地解压,
 * 不再有往返。
 *
 * 视图把 `Session` 登记进本进程的 `SessionStore`, 于是宿主推来的事件会照常变成 `SessionEventNotification`,
 * 窗格按"看见过的事件"渲染的那条路不用为远端单独写一遍(与本地会话同一条链路)。
 * 会话本体仍在宿主里: 这里只有投影, 写入一律走 RPC。
 */
internal sealed class RemoteSessionView : IDisposable
{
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
        var (window, header) = await LoadWindowAsync(host, sessionId, cancellationToken).ConfigureAwait(false);
        // 镜像不补 `session/end-seed`: 那一条会在宿主的号段上凭空多占一个, 之后同号事件全被序号守卫丢掉。
        var session = Session.FromWindow(
            SessionId.Create(sessionId), window, header, inheritedEventCount: 0, sealSeed: false, isMirror: true);
        var store = ctx.Get<SessionStore>(SessionStore.ServiceName, false);
        var view = new RemoteSessionView(host, session, store?.TryEnter(session));
        _ = Task.Run(() => view.PumpAsync(window.TotalEvents));
        return view;
    }

    /**
     * 打开窗口: 优先"压缩字节 + 按页读", 走不通才退回整段物化。
     *
     * 退回的条件都是"这条路给不出整段历史"(老宿主没有按字节取的能力、段不从 #0 起、索引与字节对不上):
     * 半段历史会让滚动条/时间轴只覆盖一段, 用户还不知道少的是哪一段, 比慢更糟。
     */
    private static async Task<(SessionWindow Window, SessionHeader Header)> LoadWindowAsync(
        IWorkspaceHost host,
        string sessionId,
        CancellationToken cancellationToken)
    {
        if (host is not RemoteHostClient paged)
        {
            var plain = await host.GetSessionSnapshotAsync(sessionId, cancellationToken).ConfigureAwait(false);
            return (new SessionWindow(0, plain.Events.Count, plain.Events, null), plain.Header);
        }

        // 表头 + 总条数 + 日志字节数: 只取一条事件的代价, 与历史长度无关。
        var head = await paged.GetSessionSnapshotRangeAsync(sessionId, 0, 1, cancellationToken).ConfigureAwait(false);
        var total = head.TotalEventCount;
        if (total <= 0)
            return (new SessionWindow(0, 0, [], null), head.Header);
        if (head.LogLength > 0 && paged.Supports(HostProtocol.LogChunkCapability))
        {
            var chunks = await RemoteHistoryLoader.LoadChunksAsync(paged, sessionId, head.LogLength, cancellationToken).ConfigureAwait(false);
            if (chunks is { Count: > 0 })
            {
                if (await TryOpenPagedAsync(paged, sessionId, total, chunks, cancellationToken).ConfigureAwait(false) is { } window)
                    return (window, head.Header);
                if (await CompleteWholeFromChunksAsync(paged, sessionId, head, chunks, cancellationToken).ConfigureAwait(false) is { } whole)
                    return (new SessionWindow(0, whole.Events.Count, whole.Events, null), head.Header);
            }
        }
        var events = await LoadWholeEventsAsync(paged, sessionId, head, cancellationToken).ConfigureAwait(false);
        return (new SessionWindow(0, events.Count, events, null), head.Header);
    }

    /** 惰性打开: 索引进 `SessionEventLog`, 常驻尾窗取最近 `SessionRestore.ResumeTailEvents` 条(与本地恢复同一口径)。 */
    private static async Task<SessionWindow?> TryOpenPagedAsync(
        RemoteHostClient client,
        string sessionId,
        long total,
        IReadOnlyList<RemoteLogChunk> chunks,
        CancellationToken cancellationToken)
    {
        if (RemoteHistoryLoader.ToPagedSlices(chunks) is not { } slices)
            return null;
        var covered = slices[^1].FromSeq + slices[^1].EventCount;
        if (SessionEventLog.TryFromSlices(slices, covered) is not { } log)
            return null;
        if (covered > total)
            return null;
        IReadOnlyList<SessionEvent> ReadPage(long fromSeq)
        {
            var events = log.ReadFrom(fromSeq);
            // Session 的页缓存已经留下刚读的这一段(只留最近两段): 惰性日志不为翻过的每一帧常驻解出来的事件。
            log.ReleaseDecoded();
            return events;
        }
        // 常驻 = 最后一帧: 帧是日志里可解/可校验/可重取的最小单位, 一帧就够铺满一屏; 更早的按段翻页。
        // 不设"常驻多少条"这种策略数 —— 帧有多大由宿主写盘时定, 客户端照单接。
        var residentFrom = log.StartOfLastFrame();
        IReadOnlyList<SessionEvent> resident = ReadPage(residentFrom);
        if (covered < total)
        {
            // 日志字节只覆盖已经落盘的前缀: 还留在落盘批量里的尾巴按序号从活会话补齐, 与实时流接得上。
            var tail = await FetchRangeAsync(client, sessionId, covered, total - covered, cancellationToken).ConfigureAwait(false);
            if (tail is null)
                return null;
            resident = AppendTail(resident, tail);
        }
        return new SessionWindow(residentFrom, total, resident, ReadPage);
    }

    /** 单帧/退化分段日志直接用已取回的字节解析整段, 不漏掉未落盘尾巴也不重复取字节。 */
    private static async Task<RemoteSessionSnapshot?> CompleteWholeFromChunksAsync(
        RemoteHostClient client,
        string sessionId,
        RemoteSessionSnapshot head,
        IReadOnlyList<RemoteLogChunk> chunks,
        CancellationToken cancellationToken)
    {
        if (RemoteHistoryLoader.ParseWhole(chunks) is not { } prefix || (prefix.Count > 0 && prefix[0].Seq != 0))
            return null;
        var total = head.TotalEventCount;
        var events = new List<SessionEvent>(prefix);
        var next = events.Count == 0 ? 0 : events[^1].Seq + 1;
        if (next > total)
            return null;
        if (next < total)
        {
            var tail = await FetchRangeAsync(client, sessionId, next, total - next, cancellationToken).ConfigureAwait(false);
            if (tail is null)
                return null;
            events.AddRange(tail);
        }
        if (events.Count != total)
            return null;
        var first = chunks[0];
        return new RemoteSessionSnapshot(first.Header, events, total, first.ApprovalPolicy)
        {
            LogLength = head.LogLength,
            LogRevision = head.LogRevision,
        };
    }

    private static List<SessionEvent> AppendTail(IReadOnlyList<SessionEvent> head, IReadOnlyList<SessionEvent> tail)
    {
        var joined = new List<SessionEvent>(head.Count + tail.Count);
        joined.AddRange(head);
        joined.AddRange(tail);
        return joined;
    }

    /**
     * 按序号取齐一段事件: 宿主按日志帧给的一页可能只是一段, 按已经拿到哪一条续页。
     * 取不全返回 null(调用方退回整段事件路径), 不把半段历史当成完整窗口打开。
     */
    private static async Task<IReadOnlyList<SessionEvent>?> FetchRangeAsync(
        RemoteHostClient client,
        string sessionId,
        long fromEvent,
        long count,
        CancellationToken cancellationToken)
    {
        var events = new List<SessionEvent>((int)Math.Min(Math.Max(count, 0), Array.MaxLength));
        var expected = fromEvent;
        var end = fromEvent + count;
        while (expected < end)
        {
            var page = await client.GetSessionSnapshotRangeAsync(sessionId, expected, 0, cancellationToken).ConfigureAwait(false);
            if (page.Events.Count == 0)
                return null;
            var before = expected;
            foreach (var sessionEvent in page.Events)
            {
                if (sessionEvent.Seq < expected)
                    continue;
                if (sessionEvent.Seq > expected)
                    return null;
                events.Add(sessionEvent);
                expected += 1;
                if (expected >= end)
                    break;
            }
            if (expected == before || (page.TotalEventCount <= expected && expected < end))
                return null;
        }
        return events;
    }

    /**
     * 整段历史, 一次取齐: 优先用宿主按日志切片给出的整段事件, 取不到才按序号续页。
     * 任何一段取不回来都让异常逃出去 —— 半段历史会让"滚动条/时间轴只覆盖一段"且用户不知道少的是哪一段,
     * 比打不开更难查。
     */
    private static async Task<IReadOnlyList<SessionEvent>> LoadWholeEventsAsync(
        RemoteHostClient paged,
        string sessionId,
        RemoteSessionSnapshot head,
        CancellationToken cancellationToken)
    {
        var total = head.TotalEventCount;
        var whole = await paged.GetSessionHistoryRangeAsync(sessionId, 0, 0, cancellationToken).ConfigureAwait(false);
        var events = new List<SessionEvent>(whole.Events);
        var next = events.Count == 0 ? 0 : events[^1].Seq + 1;
        if (next < total
            && await FetchRangeAsync(paged, sessionId, next, total - next, cancellationToken).ConfigureAwait(false) is { } tail)
        {
            events.AddRange(tail);
        }
        if (events.Count < total)
            throw new InvalidDataException($"会话历史只取到 {events.Count} 条(应有 {total} 条)");
        return events;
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
