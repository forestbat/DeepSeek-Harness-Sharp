using System.Runtime.CompilerServices;
using Avalonia.Threading;
using Dsh.Core;
using Dsh.RemoteHost.Client;
using Dsh.Interaction;
using Dsh.Llm;
using Dsh.Persistence;
using Dsh.RemoteHost;

namespace Dsh.Gui.Services;

/**
 * 本机 Host 连不上(握手没完成)。
 * 与"连上了但会话打不开"分开: 启动失败窗口据它决定该不该让用户去查 run/host.port,
 * 两种失败混在一起时用户会被引到一个根本没问题的宿主进程上。
 */
public sealed class HostConnectionUnavailableException(string reason, Exception inner) : Exception(reason, inner);

/** A GUI projection of a Host-owned chat. Disposing detaches the view, never stops the agent. */
public sealed class HostChatSession : IDisposable
{
    private readonly CancellationTokenSource _lifetime = new();
    private CancellationTokenSource? _subscription;
    /** 整段历史的下载进度(流式打开): 段陆续到手, 投影按批推进到尽头就等它。 */
    private HistoryStream? _historyStream;

    /**
     * 整段历史: 大日志走**惰性段**(索引常驻、负载按需), 小日志与老路径是单段物化。
     * 两种形态的列表语义完全一样(条数、逐条序号), 差别只在"取第 i 条时要不要解那一段字节"。
     */
    private SessionEventLog _events = SessionEventLog.FromEvents([]);
    /** 交付物事件: 投影卸载前缀之后, 侧栏仍要能按截断重算, 所以这几条单独留着。 */
    private readonly List<SessionEvent> _deliverableEvents = [];
    /** 交付物是否随折叠批次认出来: 惰性历史为 true(打开时不扫整段), 整段物化时为 false(打开时扫一次)。 */
    private bool _observeBatches;
    /** 最近一次投递给宿主的本地模型档案: 每条消息都要把凭据重新投递一次, 宿主重启后由此自愈。 */
    private LocalModelProfile? _profile;
    /**
     * 宿主接上会话的请求(打开/切换时与取历史并行发出)。
     *
     * 冷恢复一份大日志很慢, 而界面要的历史与它无关 —— 于是先显示历史, 等它只在订阅实时流之前。
     * 被取代的切换不写它(与其它切换字段同一段里写), 日志里因此不会串会话。
     */
    private Task<RemoteSessionSummary>? _resume;
    /** 投影缓存: 命中时整段历史不必解析, 只补缓存之后的增量事件。 */
    private readonly ProjectionCache? _projections;
    /** 下一条事件的序号。是字段而不是"列表末条 + 1": 列表可能整段没取(投影缓存命中)或被卸载。 */
    private long _nextSeq;
    private long _totalEvents;
    private long _logLength;
    private long _generation;
    private long _navigationGeneration;
    private long _reloadGeneration;
    private IWorkspaceMachine? _followingMachine;
    private string _machine = MachineSpec.LocalName;
    private string _kind = HostSessionKinds.Harness;

    /** 宿主给的整段用户消息时间线: 与"客户端已渲染多少"无关, 时间轴据此画满整条会话。 */
    private IReadOnlyList<RemoteTimelineEntry>? _timeline;

    /** 点开会话到历史到手(宿主读日志 + 分页传到客户端)花了多少毫秒: 用户其实一直在等这一段。 */
    private long _openMs;

    /** 这一段里的分段耗时: 只有 total_ms 时看不出是传输慢还是宿主读日志慢。 */
    private string _switchPhaseMs = "";

    private HostChatSession(
        FleetWorkspace fleet,
        string machine,
        string kind,
        RemoteSessionSummary info,
        RemoteSessionSnapshot snapshot,
        SessionEventLog? log,
        ProjectionSnapshot? cached,
        ProjectionCache? projections,
        string? incomplete)
    {
        Fleet = fleet;
        _machine = machine;
        _kind = kind;
        _projections = projections;
        CachedProjection = cached;
        HistoryIncomplete = incomplete;
        Info = info;
        Header = snapshot.Header;
        ReplaceEvents(snapshot, log);
    }

    public FleetWorkspace Fleet { get; }
    public RemoteSessionSummary Info { get; private set; }
    public SessionHeader Header { get; private set; }
    public SessionId Id => Header.Id;
    public string Machine => _machine;
    public string Kind => _kind;
    public bool IsHarness => string.Equals(_kind, HostSessionKinds.Harness, StringComparison.Ordinal);
    public IReadOnlyList<SessionEvent> Events => _events;

    /** 这段日志一共有多少条事件(界面据此判断"投影是否已经覆盖到末尾", 投影缓存只在这时才是完整的)。 */
    public long TotalEventCount => _totalEvents;
    public IReadOnlyList<RemoteCommandDescriptor> Commands { get; private set; } = [];

    /**
     * 命中投影缓存时的投影本身(消息/轨迹/统计的纯数据形态)。
     * 非 null 意味着**整段历史没有取**: Events 里只有缓存之后的增量, 界面由视图模型还原。
     */
    public ProjectionSnapshot? CachedProjection { get; private set; }

    /** 投影缓存(子代理只读视图也用它, 只是换成自己的变体文件)。 */
    internal ProjectionCache? Projections => _projections;

    /**
     * 本次没能取全历史时的说明(null 表示整段都在手上)。
     *
     * 会话照样打开: 界面显示已经拿到的那段连续前缀, 并把缺的起点告诉用户 —— 打不开比少一段严重,
     * 悄悄少一段又比说清楚严重。这条说明不影响投影缓存: 缓存按"到 NextSeq 为止有没有缺口"判定,
     * 取不全但连续的那一份照样可以存、下次接着续。
     */
    public string? HistoryIncomplete { get; private set; }

    /**
     * 整段历史是否已经全部取到手(流式打开时, 段是陆续到的)。
     *
     * 只为"等历史到手再断言"的调用方存在(基准与测试): 界面那条路不等它 —— `HistoryBatchesAsync`
     * 按批推进, 走到已到手的尽头就等下一段, 首屏因此只等第一段。
     */
    public Task HistoryReadyAsync() => _historyStream?.Ready ?? Task.CompletedTask;

    /** 接上新的历史流: 上一个会话的流取消掉, 这一份跟着本会话的生命周期取消。 */
    private void StartHistoryStream(HistoryStream? stream)
    {
        _historyStream?.Cancel();
        _historyStream = stream;
        stream?.Bind(_lifetime.Token);
    }

    /**
     * 换好会话、等界面把历史投影出来: 订阅方返回的 Task 完成时, 整段历史已经进视图模型。
     *
     * 契约是"投影完再开始跟进实时流" —— 两者交错会让序号游标一会儿跳到新事件、一会儿回到旧批次。
     * 返回 Task 而不是 void, 是为了让投影可以分帧: 长会话的首屏在第一批之后就能出现。
     */
    public event Func<Task>? Reset;
    public event Action<IReadOnlyList<SessionEvent>>? Received;

    /** 缺口按区间补齐之后到手的迟到事件(序号小于当前已渲染位置): 视图要把它们插回原位。 */
    public event Action<IReadOnlyList<SessionEvent>>? Filled;

    public event Action<string>? Failed;

    public static async Task<HostChatSession> OpenAsync(
        FleetWorkspace fleet,
        string cwd,
        string? sessionId,
        CancellationToken cancellationToken = default,
        ProjectionCache? projections = null)
    {
        // 用户从点击到这一刻一直在等: 这段必须算进"打开"里, 否则大会话的真实代价在打点里看不见。
        var clock = System.Diagnostics.Stopwatch.StartNew();
        fleet.Start();
        WorkspaceHostLease lease;
        try
        {
            lease = await fleet.Find(MachineSpec.LocalName)!.WaitConnectedAsync(cancellationToken);
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            throw new HostConnectionUnavailableException($"本机 Host 没有响应: {error.Message}", error);
        }
        if (!lease.Client.Supports(SessionEditingProtocol.Capability)
            || !lease.Client.Supports(PluginsProtocol.Capability))
            throw new InvalidOperationException("本机 Host 版本不支持完整 Chat；请升级 dsharp 并重启 Host");
        // 三件事互不依赖(接上会话 / 取历史 / 列命令), 并行发出去: 打开是它们的和, 不是乘积。
        // 只有"没给会话号"时才必须先问出是哪一条。
        RemoteSessionSummary info;
        LoadedHistory loaded;
        IReadOnlyList<RemoteCommandDescriptor> commands;
        Task<RemoteSessionSummary>? resume = null;
        if (sessionId is not null)
        {
            // 接上会话与取历史互不依赖, 两个请求同时发出; 列命令只用于输入 "/" 时的补全, 失败时留空。
            // resume 自己慢慢做(宿主冷恢复一份大日志很慢): 历史到手就足以显示会话, 等它只在订阅实时流之前。
            resume = lease.Client.ResumeSessionAsync(sessionId, cancellationToken);
            var loadTask = LoadSnapshotAsync(lease.Client, MachineSpec.LocalName, sessionId, projections, cancellationToken);
            var commandsTask = TryListCommandsAsync(lease.Client, sessionId, cancellationToken);
            loaded = await loadTask.ConfigureAwait(false);
            commands = await commandsTask.ConfigureAwait(false);
            info = SummaryOf(loaded.Snapshot.Header);
        }
        else
        {
            info = await OpenRecentOrCreateAsync(lease.Client, cwd, cancellationToken).ConfigureAwait(false);
            loaded = await LoadSnapshotAsync(lease.Client, MachineSpec.LocalName, info.Id, projections, cancellationToken).ConfigureAwait(false);
            commands = await TryListCommandsAsync(lease.Client, info.Id, cancellationToken).ConfigureAwait(false);
        }
        var chat = new HostChatSession(
            fleet, MachineSpec.LocalName, HostSessionKinds.Harness, info, loaded.Snapshot, loaded.Log, loaded.Cached, projections,
            loaded.Incomplete);
        chat.Commands = commands;
        chat._resume = resume;
        chat.StartHistoryStream(loaded.Stream);
        chat._openMs = clock.ElapsedMilliseconds;
        chat._switchPhaseMs = $"open total_ms={chat._openMs} events={loaded.Snapshot.TotalEventCount}"
            + $" cached={loaded.Cached is not null} {loaded.Timing}".TrimEnd();
        return chat;
    }

    /** 还没等到宿主 resume 的会话摘要: 表头已经到手, 界面先按它显示; resume 回来之后换成宿主给的那份。 */
    private static RemoteSessionSummary SummaryOf(SessionHeader header)
        => new(header, "", header.CreatedAt, header.CreatedAt);

    /**
     * 打开时带哪些历史: **整段**。
     *
     * 界面上的滚动条量与时间轴刻度都来自"已加载的消息": 少加载一段, 滑块就到不了那段、时间轴的刻度也缺那几条,
     * 用户既滚不过去也跳不过去。所以这里不做"多少条以内整段取"的门槛 —— 整段都取。
     *
     * 取法分三种: 投影缓存命中时只补缓存之后的增量(整段历史不必解析, 这是百万条会话从十几秒降到亚秒的唯一途径);
     * 宿主能把历史当**日志字节**给(SessionLogSliceParser)时只传压缩字节, 客户端自己解析;
     * 否则退回事件快照(老宿主)。
     *
     * 取不全时**照样打开会话**: 已经拿到的连续前缀就是界面内容, 缺的那一段记在 Incomplete 里说清楚。
     * 会话打不开比少一段严重得多, 而"悄悄少一段"又比"明确说少了哪一段"严重 —— 三者按这个顺序取舍。
     */
    private static async Task<LoadedHistory> LoadSnapshotAsync(
        IWorkspaceHost client,
        string machine,
        string id,
        ProjectionCache? projections,
        CancellationToken cancellationToken,
        string variant = "")
    {
        var timing = new LoadTiming();
        if (client is not RemoteHostClient paged)
            return new LoadedHistory(await client.GetSessionSnapshotAsync(id, cancellationToken).ConfigureAwait(false), null, null, null, timing.ToString());
        // 缓存已覆盖到 NextSeq 时直接从 NextSeq-1 探一条: 一次往返同时拿到表头/修订/总数与锚点事件,
        // 否则从 0 探表头。高延迟下少一个串行往返就是少几十毫秒。
        var cachedNext = projections?.PeekNextSeq(machine, id, variant);
        var probeFrom = cachedNext is > 0 ? cachedNext.Value - 1 : 0;
        var head = await paged.GetSessionSnapshotRangeAsync(id, probeFrom, 1, cancellationToken).ConfigureAwait(false);
        timing.Mark("probe");
        var total = head.TotalEventCount;
        if (await TryRestoreAsync(paged, machine, id, head, cachedNext, projections, cancellationToken, variant, timing).ConfigureAwait(false) is { } restored)
            return restored with { Timing = timing.ToString() };
        // 大日志/字节路: 先取第一段 —— 它已经装下整份日志(小日志)就直接解析成事件走同步路径,
        // 装不下才交给流式取回: 后面的段陆续到手并接进索引, 首屏因此只等第一段。
        // 段按**事件序号**切(不是字节偏移): 后台合并帧会改字节偏移, 序号不会, 于是收拾与打开可以并行。
        if (total > 0 && paged.Supports(HostProtocol.LogSliceCapability))
        {
            var lanes = RemoteHistoryLoader.LaneCount(total);
            var perLane = (int)Math.Min(RemoteHistoryLoader.LaneShare(total), total);
            var first = await RemoteHistoryLoader.FetchSliceAsync(paged, id, 0, perLane, cancellationToken)
                .ConfigureAwait(false);
            timing.Mark("firstSlice");
            if (first is not null)
            {
                // 第一段之后还有没有可取的段: 问一下第二路。取不到说明盘上的日志到这一段就到头了
                // (小日志, 或者剩下的只有还没落盘的尾巴), 那就不必流式 —— 整段解析回同步路径。
                var second = lanes > 1 && perLane < total
                    ? await RemoteHistoryLoader.FetchSliceAsync(paged, id, perLane,
                        (int)Math.Min(perLane, total - perLane), cancellationToken).ConfigureAwait(false)
                    : null;
                if (second is null)
                {
                    timing.Mark("parse");
                    var events = SessionLogSliceParser.ParseParallel(first.Bytes, first.FromSeq);
                    var sliced = new RemoteSessionSnapshot(first.Header, events, total, first.ApprovalPolicy)
                    {
                        LogLength = head.LogLength,
                        LogRevision = head.LogRevision,
                    };
                    var completed = await CompleteWithUnflushedTailAsync(paged, id, sliced, total, cancellationToken)
                        .ConfigureAwait(false);
                    return new LoadedHistory(
                        completed.Snapshot with { LogLength = head.LogLength, LogRevision = head.LogRevision }, null, null,
                        completed.Incomplete, timing.ToString());
                }
                var log = SessionEventLog.Streaming();
                log.AppendSlice(first);
                log.AppendSlice(second);
                // 已经覆盖到哪一条: 后到的段接在它后面就是连续的, 跳到它前面去就是缺口(那一段没取回来)。
                var covered = Math.Max(first.FromSeq + first.EventCount, second.FromSeq + second.EventCount);
                var stream = new HistoryStream();
                _ = PumpHistoryAsync(paged, id, total, covered, firstLane: 2, log, stream);
                timing.Mark("stream");
                return new LoadedHistory(head with { Events = [] }, log, null, null, timing.ToString(), stream);
            }
        }
        var load = await LoadWholeHistoryAsync(paged, head, total, cancellationToken).ConfigureAwait(false);
        timing.Mark("whole");
        // 整段取回来的那份没有修订(切片只带事件): 从表头那一页补上, 供下次写缓存用。
        return new LoadedHistory(
            load.Snapshot with { LogLength = head.LogLength, LogRevision = head.LogRevision }, null, null, load.Incomplete,
            timing.ToString());
    }

    /**
     * 把整份历史剩下的段**按段**取回来并接进索引: 每段到手就接进去并唤醒等着的投影。
     *
     * 取不全(某一段取不回来/哈希不符)时其余各段照常交付, 缺口按**到达顺序**记下来(不能拿索引的覆盖区间去算:
     * 投影边消费边放掉前缀, 那时代理区间里已经不含前面那些段了);
     * 落盘批量里还没写下去的尾巴按序号从活会话补上。整条流结束时把"为什么没取全"记在 `Incomplete` 里。
     */
    private static async Task PumpHistoryAsync(
        RemoteHostClient client,
        string id,
        long total,
        long covered,
        int firstLane,
        SessionEventLog log,
        HistoryStream stream)
    {
        string? incomplete = null;
        var cancellationToken = stream.Cancellation.Token;
        try
        {
            await foreach (var slice in RemoteHistoryLoader
                .StreamSlicesAsync(client, id, total, firstLane, cancellationToken).ConfigureAwait(false))
            {
                // 这一段与已覆盖的接不上(某一段没取回来): 缺的那一截当场按序号从活会话补上, 而不是留着缺口 ——
                // 少一截历史在界面上看不出来(消息就是少了几条), 补回来才与"整段读"一致。
                if (slice.FromSeq > covered)
                {
                    var missing = slice.FromSeq - covered;
                    var (filled, gap) = await FetchRangeAsync(client, id, covered, missing, cancellationToken)
                        .ConfigureAwait(false);
                    log.Fill(filled);
                    stream.Arrived();
                    if (gap is not null || filled.Count != missing)
                        incomplete ??= gap ?? $"会话历史缺 {missing} 条(从 #{covered} 起)";
                }
                covered = Math.Max(covered, slice.FromSeq + slice.EventCount);
                log.AppendSlice(slice);
                stream.Arrived();
            }
            if (covered < total)
            {
                var (tail, gap) = await FetchRangeAsync(client, id, covered, total - covered, cancellationToken)
                    .ConfigureAwait(false);
                log.Append(tail);
                incomplete ??= gap ?? (log.Count == total ? null : $"会话历史只取到 {log.Count} 条(应有 {total} 条)");
            }
        }
        catch (OperationCanceledException)
        {
            incomplete ??= "会话历史还没取完就被取消了";
        }
        catch (Exception error) when (error is IOException or InvalidOperationException or FormatException)
        {
            incomplete ??= $"会话历史取回失败: {error.Message}";
        }
        finally
        {
            stream.Finish(incomplete);
        }
    }

    /**
     * 试一次投影缓存: 条数装得下、末事件锚点也对得上, 就只取缓存之后的增量。
     *
     * 锚点是"回退之后又追加到同样长度"的唯一防线: 长度与条数都看不出改写, 但缓存里最后那条事件(时刻+类型)
     * 与当前日志同位置的那条一比就知道 —— 对不上就当没命中, 老老实实整段重放。
     *
     * 增量先按**日志字节区间**取(缓存记下的 LogLength 之后新增的那些帧), 与按字节打开同一条路:
     * 宿主不必把增量物化成事件再序列化一遍; 字节路不可用(包括宿主把日志重新切过帧、字节偏移全变了)
     * 或与缓存接不上时才退回按事件取。
     */
    private static async Task<LoadedHistory?> TryRestoreAsync(
        RemoteHostClient client,
        string machine,
        string id,
        RemoteSessionSnapshot head,
        long? probeNextSeq,
        ProjectionCache? projections,
        CancellationToken cancellationToken,
        string variant,
        LoadTiming timing)
    {
        if (projections is null)
            return null;
        var cached = projections.TryLoad(machine, id, head.TotalEventCount, variant);
        timing.Mark("cache_load");
        if (cached is null)
            return null;
        if (cached.NextSeq > 0)
        {
            if (probeNextSeq != cached.NextSeq || !ProjectionCache.AnchorMatches(cached, head.Events.FirstOrDefault()))
                return null;
        }
        else if (probeNextSeq is > 0)
        {
            return null;
        }
        var (delta, incomplete) = await LoadCachedDeltaAsync(client, id, cached, head, cancellationToken, timing).ConfigureAwait(false);
        return new LoadedHistory(head with { Events = delta }, null, cached, incomplete);
    }

    /** 缓存之后的增量: 优先读新增的日志帧, 读不了才整段按事件取。 */
    private static async Task<(IReadOnlyList<SessionEvent> Events, string? Incomplete)> LoadCachedDeltaAsync(
        RemoteHostClient client,
        string id,
        ProjectionSnapshot cached,
        RemoteSessionSnapshot head,
        CancellationToken cancellationToken,
        LoadTiming timing)
    {
        if (head.TotalEventCount > cached.NextSeq
            && await ReadDeltaBytesAsync(client, id, cached, head, cancellationToken, timing).ConfigureAwait(false) is { } bytes)
            return bytes;
        return await FetchRangeAsync(
            client, id, cached.NextSeq, head.TotalEventCount - cached.NextSeq, cancellationToken).ConfigureAwait(false);
    }

    /**
     * 从缓存写下之后新增的日志字节解析增量。
     *
     * 落盘字节只覆盖已经刷盘的前缀, 尾巴(还在写盘批量里的那几条)仍按序号从活会话补上。
     * 字节不可用、解析失败或序号与缓存接不上都返回 null, 让调用方退回按事件取 —— 宁可慢一次也不能少一段。
     */
    private static async Task<(IReadOnlyList<SessionEvent> Events, string? Incomplete)?> ReadDeltaBytesAsync(
        RemoteHostClient client,
        string id,
        ProjectionSnapshot cached,
        RemoteSessionSnapshot head,
        CancellationToken cancellationToken,
        LoadTiming timing)
    {
        var deltaBytes = head.LogLength - cached.LogLength;
        if (deltaBytes <= 0)
            return null;
        var chunks = await RemoteHistoryLoader
            .LoadRangeAsync(client, id, cached.LogLength, deltaBytes, cancellationToken)
            .ConfigureAwait(false);
        timing.Mark("delta_fetch");
        if (chunks is not { Count: > 0 })
            return null;
        var total = head.TotalEventCount;
        var events = new List<SessionEvent>();
        var expected = cached.NextSeq;
        try
        {
            foreach (var chunk in chunks)
            {
                foreach (var sessionEvent in SessionLogSliceParser.ParseParallel(chunk.Bytes, chunk.FromSeq))
                {
                    if (sessionEvent.Seq < expected)
                        continue;
                    if (sessionEvent.Seq > expected)
                        return null;
                    events.Add(sessionEvent);
                    expected += 1;
                    if (expected >= total)
                    {
                        timing.Mark("delta_parse");
                        return (events, null);
                    }
                }
            }
        }
        catch (FormatException)
        {
            return null;
        }
        timing.Mark("delta_parse");
        var (tail, incomplete) = await FetchRangeAsync(client, id, expected, total - expected, cancellationToken)
            .ConfigureAwait(false);
        events.AddRange(tail);
        var required = total - cached.NextSeq;
        return (events, incomplete ?? (events.Count == required ? null : $"会话历史只取到 {events.Count} 条(应有 {required} 条)"));
    }

    /** 一次历史载入的结果: 事件(老路径)或惰性日志(大日志), 外加"为什么没取全"(null 表示整段都在手上)。 */
    private sealed record LoadedHistory(
        RemoteSessionSnapshot Snapshot,
        SessionEventLog? Log,
        ProjectionSnapshot? Cached,
        string? Incomplete,
        string Timing = "",
        HistoryStream? Stream = null);

    /**
     * 流式取回的进度信号: 索引里又多了几段、或者整条流结束了。投影按批推进, 走到已到手的尽头就等它 ——
     * 于是"等整份日志落下来"变成"等第一段"。
     *
     * 取回任务有自己的取消(与发起打开的那次请求的 token 无关): 打开返回之后那次请求的 token 就被 dispose 了,
     * 挂在它上面会让整条流在返回的瞬间断掉。
     */
    private sealed class HistoryStream
    {
        private readonly Lock _gate = new();
        private TaskCompletionSource _progress = NewSignal();
        private bool _complete;
        private CancellationTokenRegistration _lifetime;

        /** 整条流结束时的说明(null 表示整份都在手上)。 */
        public string? Incomplete { get; private set; }

        /** 整条流是否已经结束(取齐或失败): 之后索引不再长, 放前缀/下标都对得上了。 */
        public bool Completed
        {
            get
            {
                lock (_gate)
                    return _complete;
            }
        }

        public CancellationTokenSource Cancellation { get; } = new();

        /** 整条流结束(取齐或失败)时完成: 等"历史到手"的调用方用它。 */
        public Task Ready => _ready.Task;

        private readonly TaskCompletionSource _ready = new(TaskCreationOptions.RunContinuationsAsynchronously);

        /** 跟着会话生命周期取消: 会话换了/关了, 在途的取回就不必再跑。 */
        public void Bind(CancellationToken lifetime) => _lifetime = lifetime.Register(static state => ((HistoryStream)state!).Cancel(), this);

        public void Arrived()
        {
            TaskCompletionSource previous;
            lock (_gate)
            {
                previous = _progress;
                _progress = NewSignal();
            }
            previous.TrySetResult();
        }

        public void Finish(string? incomplete)
        {
            TaskCompletionSource previous;
            lock (_gate)
            {
                Incomplete = incomplete;
                _complete = true;
                previous = _progress;
                _progress = NewSignal();
            }
            previous.TrySetResult();
            _ready.TrySetResult();
            _lifetime.Dispose();
        }

        /** 等到索引里出现下标 index 的事件, 或者整条流已经结束; 返回 false 表示流结束了而它还是没到。 */
        public async Task<bool> WaitForAsync(SessionEventLog log, int index, CancellationToken cancellationToken)
        {
            while (true)
            {
                Task signal;
                lock (_gate)
                {
                    if (log.Count > index)
                        return true;
                    if (_complete)
                        return false;
                    signal = _progress.Task;
                }
                await signal.WaitAsync(cancellationToken).ConfigureAwait(true);
            }
        }

        public void Cancel() => Cancellation.Cancel();

        private static TaskCompletionSource NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    /**
     * 打开链路的分段计时: 只有 `total_ms` 看不出是表头探针、取字节、解索引还是投影占了大头。
     * 每 Mark 一次记下距上一次 Mark 的毫秒数并清零, 于是各段之和就是这一段历史载入的墙钟。
     */
    private sealed class LoadTiming
    {
        private readonly System.Diagnostics.Stopwatch _clock = System.Diagnostics.Stopwatch.StartNew();
        private readonly System.Text.StringBuilder _text = new();

        public void Mark(string name)
        {
            if (_text.Length > 0)
                _text.Append(' ');
            _text.Append(name).Append("_ms=").Append(_clock.ElapsedMilliseconds);
            _clock.Restart();
        }

        public override string ToString() => _text.ToString();
    }

    /** 一次历史载入的结果: 连续前缀 + "为什么没取全"(null 表示整段都在手上)。 */
    private sealed record HistoryLoad(RemoteSessionSnapshot Snapshot, string? Incomplete);

    /** 只读会话(子代理)的一次历史载入: 物化后的事件列表(命中缓存时只有尾部增量) + 下一个要取的序号 + 继承前缀条数 + 命中的投影。 */
    internal sealed record ReadOnlyHistory(
        IReadOnlyList<SessionEvent> Events,
        long NextSeq,
        long InheritedEventCount,
        ProjectionSnapshot? Cached);

    /** 只读视图的投影缓存变体: 它只存消息, 与主会话那份字段集不同, 不能互相顶掉。 */
    internal const string ReadOnlyProjectionVariant = "subagent";

    /**
     * 只读会话(子代理)的历史载入: 与主会话走同一条路 —— 表头探针、投影缓存、压缩字节分块、落盘尾巴按序号补齐。
     *
     * 差别只在最后一跳: 子代理视图按事件重放, 所以这里把日志物化成事件列表(命中缓存时只剩增量)。
     */
    internal static async Task<ReadOnlyHistory> LoadReadOnlyHistoryAsync(
        IWorkspaceHost client,
        string machine,
        SessionId id,
        ProjectionCache? projections,
        CancellationToken cancellationToken)
    {
        var loaded = await LoadSnapshotAsync(
                client, machine, id.Value, projections, cancellationToken, ReadOnlyProjectionVariant)
            .ConfigureAwait(false);
        // 惰性日志直接当列表用: `[.. log]` 会把整段信封一次摊成一整个列表。
        IReadOnlyList<SessionEvent> events = loaded.Log ?? loaded.Snapshot.Events;
        // 命中缓存时这一批只是 NextSeq 之后的增量, 序号起点必须从缓存那一段接上(空增量时尤其不能算成 0)。
        var nextSeq = Math.Max(NextSeqOf(events), loaded.Cached?.NextSeq ?? 0);
        return new ReadOnlyHistory(events, nextSeq, loaded.Snapshot.InheritedEventCount, loaded.Cached);
    }

    /**
     * 存一份只读视图的投影(子代理会话)。
     *
     * 锚点按当前日志重新取一次(单条探针): 只读视图没有"回合结束"这种天然保存点, 抓快照的时刻就是打开之后。
     */
    internal async Task<ProjectionSaveResult> SaveReadOnlyProjectionAsync(
        SessionId id, ProjectionSaveRequest request, CancellationToken cancellationToken)
    {
        var skipped = new ProjectionSaveResult(0);
        if (_projections is not { } projections || request.NextSeq <= 0 || !IsHarness)
            return skipped;
        if (await ClientAsync(cancellationToken).ConfigureAwait(false) is not RemoteHostClient paged)
            return skipped;
        var anchorPage = await paged.GetSessionSnapshotRangeAsync(id.Value, request.NextSeq - 1, 1, cancellationToken)
            .ConfigureAwait(false);
        var anchor = anchorPage.Events.FirstOrDefault();
        if (anchor is null || anchor.Seq != request.NextSeq - 1)
            return skipped;
        if (request.LastEventTime is { } time && anchor.Time != time)
            return skipped;
        if (request.LastEventType is { Length: > 0 } type && !string.Equals(anchor.Type, type, StringComparison.Ordinal))
            return skipped;
        var anchored = request with
        {
            TotalEvents = anchorPage.TotalEventCount,
            LogLength = anchorPage.LogLength,
            LastEventTime = anchor.Time,
            LastEventType = anchor.Type,
        };
        return await projections.SaveAsync(
                _machine, id.Value, anchored, cancellationToken, ReadOnlyProjectionVariant)
            .ConfigureAwait(false);
    }

    /**
     * 日志字节只覆盖**已经落盘**的前缀: 刚追加、还留在落盘批量里的事件磁盘上还没有。
     * 只按切片交付就会把最近的几条吞掉(压缩检查点消息会整条消失), 所以缺的尾部按序号从活会话补上。
     */
    private static async Task<HistoryLoad> CompleteWithUnflushedTailAsync(
        RemoteHostClient client,
        string id,
        RemoteSessionSnapshot sliced,
        long total,
        CancellationToken cancellationToken)
    {
        var next = NextSeqOf(sliced.Events);
        if (next >= total)
            return new HistoryLoad(sliced, null);
        // 前缀必须从 seq 0 起连续; 不连续说明字节这条路给的不是整段历史, 退回事件快照。
        if (sliced.Events.Count > 0 && sliced.Events[0].Seq != 0)
            return await LoadWholeHistoryAsync(client, sliced, total, cancellationToken).ConfigureAwait(false);
        var (tail, incomplete) = await FetchRangeAsync(client, id, next, total - next, cancellationToken).ConfigureAwait(false);
        var events = new List<SessionEvent>(sliced.Events);
        events.AddRange(tail);
        return new HistoryLoad(
            sliced with { Events = events },
            incomplete ?? (events.Count == total ? null : $"会话历史只取到 {events.Count} 条(应有 {total} 条)"));
    }



    /**
     * 取齐整段历史: 从 #0 起按序号续页, 表头/策略取自表头那一页。
     *
     * 首页也走同一个续页器 —— 一页被字节预算截断时它同样只给前半段, 直接当"整段历史"就是少一段。
     * 结果以"从 #0 起的连续前缀"交付; 取不全时把原因带回去(会话照常打开并说明少了哪一段),
     * 而不是让会话打不开 —— 打不开的代价比少一段大得多。
     */
    private static async Task<HistoryLoad> LoadWholeHistoryAsync(
        RemoteHostClient client,
        RemoteSessionSnapshot head,
        long total,
        CancellationToken cancellationToken)
    {
        var (events, incomplete) = await FetchRangeAsync(client, id: head.Header.Id.Value, 0, total, cancellationToken)
            .ConfigureAwait(false);
        var reason = incomplete;
        if (reason is null && events.Count > 0 && events[0].Seq != 0)
            reason = $"宿主只交付了窗口内的一段(从 #{events[0].Seq} 起, 共 {total} 条)";
        if (reason is null && events.Count != total)
            reason = $"会话历史只取到 {events.Count} 条(应有 {total} 条)";
        return new HistoryLoad(head with { Events = events }, reason);
    }

    /**
     * 从 fromEvent 起取 count 条事件, **按已到事件的序号**续页, 直到恰好取满。
     *
     * 续页只看"已经拿到哪一条", 不看页号: 宿主一页可能只装得下一部分(按日志帧分页, 有字节预算时再截),
     * 被截断的一页给的是**更短的一段**, 而不是"下一段从这里开始"。按页号(页 × 固定条数)续页会静默跳过被截掉的那几条 ——
     * 客户端因此把它当成跳号, 整个界面卡在补缺上。
     *
     * 一段装多少条不由客户端定: 请求说的是"从这里到末尾"(maxEvents = 0), 宿主按日志自己的帧边界给一页。
     * 补不上时**不抛异常**(会话打不开比少一段严重), 而是带着"从哪一条开始缺"的说明返回已拿到的连续前缀。
     */
    private static async Task<(IReadOnlyList<SessionEvent> Events, string? Incomplete)> FetchRangeAsync(
        RemoteHostClient client,
        string id,
        long fromEvent,
        long count,
        CancellationToken cancellationToken)
    {
        var events = new List<SessionEvent>((int)Math.Min(Math.Max(count, 0), Array.MaxLength));
        if (count <= 0)
            return (events, null);
        var end = fromEvent + count;
        var expected = fromEvent;
        string? incomplete = null;
        while (expected < end)
        {
            var page = await client.GetSessionSnapshotRangeAsync(id, expected, 0, cancellationToken).ConfigureAwait(false);
            // 空页意味着"这一段再也取不回来了": 立刻收工, 否则外层会一直重试同一段(能把界面卡死)。
            if (page.Events.Count == 0)
            {
                incomplete = $"会话历史从 #{expected} 起的一页是空的";
                break;
            }
            foreach (var sessionEvent in page.Events)
            {
                if (sessionEvent.Seq < expected)
                    continue;
                if (sessionEvent.Seq > expected)
                {
                    incomplete = $"会话历史从 #{expected} 起取不回来(宿主给的是 #{sessionEvent.Seq})";
                    break;
                }
                events.Add(sessionEvent);
                expected += 1;
                if (expected >= end)
                    break;
            }
            if (incomplete is not null)
                break;
            // 宿主报的总数已经到这儿了, 剩下的序号根本不存在: 如实说明, 不无限重试。
            if (expected < end && page.TotalEventCount <= expected)
            {
                incomplete = $"会话历史只取到 {events.Count} 条(应有 {count} 条)";
                break;
            }
        }
        return (events, incomplete);
    }

    /** 打开后本地的事件覆盖整段会话: 首条序号是 0 (或空会话)。界面据此判断"历史是否完整"。 */
    public bool HasWholeHistory => _events.Count == 0 || _events[0].Seq == 0;

    /** 下一条事件的序号。序号是全局的, 而事件列表可能不是从 0 开始(窗口化/分页快照), 所以条数不能当序号用。 */
    private static long NextSeqOf(IReadOnlyList<SessionEvent> events)
        => events.Count == 0 ? 0 : events[^1].Seq + 1;

    /**
     * 未显式指定会话时恢复同工作区最近一次会话, 没有可恢复的才新建。
     * 只看目录不看 Summary: 磁盘上的会话由 Host 用 SessionHeader 投影, Summary 恒为 null,
     * 只有活着且已有用户消息的会话才有摘要 —— 拿摘要当筛选条件, Host 一重启就永远选不中,
     * 于是每次启动都新建会话(空会话又因为没事件而不在列表里, 下次启动照样新建)。
     */
    private static async Task<RemoteSessionSummary> OpenRecentOrCreateAsync(
        IWorkspaceHost client,
        string cwd,
        CancellationToken cancellationToken)
    {
        var recent = (await client.ListSessionsAsync(cancellationToken))
            .Where(session => SameDirectory(session.Cwd, cwd))
            .OrderByDescending(session => session.UpdatedAt)
            .FirstOrDefault();
        if (recent is not null)
            return await client.ResumeSessionAsync(recent.SessionId, cancellationToken);
        // 还没写过事件的新会话不落盘也不进 ListSessionsAsync, 但它仍是 Host 里活着的那一个: 复用它, 不再新建。
        var pending = (await client.ListHostSessionsAsync(cancellationToken))
            .Where(session => session.Kind == HostSessionKinds.Harness
                && session.Status != HostSessionStatuses.Exited
                && SameDirectory(session.Cwd, cwd))
            .OrderByDescending(session => session.UpdatedAt)
            .FirstOrDefault();
        return pending is not null
            ? await client.ResumeSessionAsync(pending.SessionId, cancellationToken)
            : await client.CreateSessionAsync(cwd, cancellationToken);
    }

    private static bool SameDirectory(string? path, string cwd)
    {
        if (string.IsNullOrWhiteSpace(path))
            return false;
        try
        {
            return string.Equals(
                Path.GetFullPath(path),
                Path.GetFullPath(cwd),
                OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
        }
        catch (Exception)
        {
            return false;
        }
    }

    /**
     * 订阅实时流, 起点是本地历史的末尾。
     *
     * 整份历史还在流式到手时先等它到齐再订阅: 订阅是一条"从某个序号起把剩下的事件推过来"的流,
     * 起点落在半截就会把已经到手的那段历史再推一遍, 而那批事件会插进正在跑的整段投影里。
     */
    public void Follow()
    {
        _subscription?.Cancel();
        _subscription = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        var generation = ++_generation;
        _followingMachine = Fleet.Find(_machine)!;
        // 订阅起点按**此刻**的历史末尾重算: 整份字节是流式到的, 构造时日志里还只有头几段,
        // 照那时的末尾订阅就等于从半截开始, 宿主会把剩下的整段历史再推一遍。
        _nextSeq = Math.Max(_nextSeq, NextSeqOf(_events));
        _ = FollowAsync(_followingMachine, Info.Id, generation, _subscription.Token, _resume, _historyStream);
    }

    public void RefreshConnection()
    {
        // 还没跟进过的时候不动订阅: 第一次跟进属于"整段历史投影完"那一步(见 MainViewModel.ShowSessionAsync),
        // 在历史还流式到手的时候提前订阅, 宿主会把剩下的历史再推一遍, 那批事件还会插进正在进行的投影。
        if (_followingMachine is null)
            return;
        if (!_lifetime.IsCancellationRequested && !ReferenceEquals(_followingMachine, Fleet.Find(_machine)))
            Follow();
    }

    /** 是否已经在跟这条会话的实时流(第一次跟进发生在整段历史投影完之后)。 */
    internal bool Following => _followingMachine is not null;

    /** 订阅起点: 本地已有的下一条事件。用序号而不是条数: 窗口化/分页快照的列表不从 0 开始。 */
    private long NextSeq => _nextSeq;

    private async Task FollowAsync(
        IWorkspaceMachine machine,
        string id,
        long generation,
        CancellationToken cancellationToken,
        Task<RemoteSessionSummary>? resume = null,
        HistoryStream? stream = null)
    {
        var events = new DispatcherBridge<SessionEvent>(batch =>
        {
            if (generation != _generation || cancellationToken.IsCancellationRequested)
                return;
            foreach (var sessionEvent in batch)
            {
                if (sessionEvent.Seq < _nextSeq)
                    continue;
                _events.Append([sessionEvent]);
                _nextSeq = sessionEvent.Seq + 1;
                _totalEvents = Math.Max(_totalEvents, _nextSeq);
            }
            ObserveDeliverables(batch);
            Received?.Invoke(batch);
        });
        try
        {
            // 宿主把会话接上之后才订阅: 订阅落在一条活会话上; 等不到就照常报给界面。
            if (resume is not null && await resume.ConfigureAwait(false) is { } resumed && generation == _generation)
                Info = resumed;
            // 整份历史还在流式到手: 等它到齐再从末尾订阅。从半截序号订阅等于请宿主把剩下的历史再推一遍,
            // 那批事件还会在整段投影跑到一半时被应用 —— 渲染游标一下跳到末尾, 剩下的历史全被当成已渲染而丢掉。
            if (stream is not null && !stream.Completed)
                await stream.Ready.ConfigureAwait(false);
            if (generation != _generation || cancellationToken.IsCancellationRequested)
                return;
            _nextSeq = Math.Max(_nextSeq, NextSeqOf(_events));
            await foreach (var item in machine.SubscribeAsync(id, NextSeq, cancellationToken))
            {
                if (item.Reset)
                {
                    await ReloadAsync(cancellationToken);
                    continue;
                }

                if (item.Event is { } sessionEvent)
                    events.Enqueue(sessionEvent);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
        catch (Exception error)
        {
            Dispatcher.UIThread.Post(() => { if (generation == _generation && !_lifetime.IsCancellationRequested) Failed?.Invoke(error.Message); });
        }
    }

    public async Task<IWorkspaceHost> ClientAsync(CancellationToken cancellationToken = default)
    {
        // 宿主把会话接上之后才好在它上面办事(列命令/执行命令/取时间线都按活会话查): 等它, 但不拖住打开时的首屏。
        if (_resume is { } resume)
            await resume.WaitAsync(cancellationToken).ConfigureAwait(false);
        return (await Fleet.Find(_machine)!.WaitConnectedAsync(cancellationToken)).Client;
    }

    public async Task SwitchAsync(string id, CancellationToken cancellationToken = default)
        => await SwitchToAsync(_machine, id, _kind, cancellationToken);

    public async Task SwitchToAsync(
        string machine,
        string id,
        string kind,
        CancellationToken cancellationToken = default,
        LocalModelProfile? profile = null)
    {
        var navigation = ++_navigationGeneration;
        if (profile is not null)
            _profile = profile;
        // 切换也要记这一段: 没有它, 前端的"点击→首屏"只能拿到上一次 OpenAsync 的陈旧值,
        // 于是每次切换都多算一遍进程首次打开的开销(日志里 viewport_ms 因此恒为同一个数)。
        var clock = System.Diagnostics.Stopwatch.StartNew();
        var connection = Fleet.Find(machine) ?? throw new InvalidOperationException($"no machine named \"{machine}\"");
        var client = (await connection.WaitConnectedAsync(cancellationToken).ConfigureAwait(false)).Client;
        RemoteSessionSummary? info = null;
        Task<LoadedHistory> snapshotTask;
        Task<IReadOnlyList<RemoteCommandDescriptor>> commandsTask;
        Task<RemoteSessionSummary>? resume = null;
        if (kind == HostSessionKinds.Harness)
        {
            // 打开/切换会话带上 provider 规格(端点与 key)与模型元数据(推理档位/窗口), 但宿主不会据此改写会话的模型:
            // 会话用什么模型只由用户在该会话里的选择决定, 否则打开 A 会把 B 的模型写进 A。
            // 取历史不依赖 resume 完成: resume 只把宿主那边的会话接上(冷恢复一份大日志很慢), 界面先显示历史,
            // 订阅实时流之前才等它; 命令列表只用于输入 "/" 时的补全, 未接上的会话可能取不到, 失败时留空。
            snapshotTask = LoadSnapshotAsync(client, machine, id, _projections, cancellationToken);
            resume = client.ResumeSessionAsync(id, cancellationToken, profile?.Route, profile?.Provider);
            commandsTask = TryListCommandsAsync(client, id, cancellationToken);
        }
        else
        {
            info = ToInfo(await ResumeAgentAsync(connection, client, id, cancellationToken).ConfigureAwait(false));
            snapshotTask = LoadSnapshotAsync(client, machine, id, _projections, cancellationToken);
            commandsTask = Task.FromResult<IReadOnlyList<RemoteCommandDescriptor>>([]);
        }
        var loaded = await snapshotTask.ConfigureAwait(false);
        var snapshot = loaded.Snapshot;
        var commands = await commandsTask.ConfigureAwait(false);
        var historyMs = clock.ElapsedMilliseconds;
        var cached = loaded.Cached;
        var total = snapshot.TotalEventCount;
        var header = snapshot.Header;
        var events = snapshot.Events;
        var openMs = clock.ElapsedMilliseconds;
        var phase = $"switch resume_ms=-1 resume=deferred history_ms={historyMs} total_ms={openMs}"
            + $" cached_next_seq={cached?.NextSeq ?? -1} events={total} {loaded.Timing}".TrimEnd();
        await Dispatcher.UIThread.InvokeAsync(async () =>
        {
            if (navigation != _navigationGeneration || cancellationToken.IsCancellationRequested || _lifetime.IsCancellationRequested)
                return;
            // 这几项与下面的字段在同一段里写: `Reset?.Invoke()` 会在 UI 线程上同步跑 ShowSession,
            // 那里正是 new SessionOpenProbe(_chat.OpenMs) 的地方。被取代/取消的切换不写它们, 日志里就不会串行。
            _openMs = openMs;
            _switchPhaseMs = phase;
            _subscription?.Cancel();
            ++_generation;
            _machine = machine;
            _kind = kind;
            _resume = resume;
            Info = info ?? SummaryOf(header);
            Header = header;
            CachedProjection = loaded.Cached;
            HistoryIncomplete = loaded.Incomplete;
            _totalEvents = snapshot.TotalEventCount;
            _logLength = snapshot.LogLength;
            _events = loaded.Log ?? SessionEventLog.FromEvents(events);
            _observeBatches = loaded.Log is not null;
            // 上一个会话还在途的历史流不必再跑(它接的是旧日志); 新的这一份跟着本会话的生命周期取消。
            StartHistoryStream(loaded.Stream);
            if (!_observeBatches)
                ObserveDeliverables(events);
            _nextSeq = Math.Max(loaded.Cached?.NextSeq ?? 0, NextSeqOf(_events));
            Commands = commands;
            // 投影可能在多帧里完成(长会话): 等它整段进完再跟进实时流。
            // 逐个等: 多播委托的返回值只带最后一个订阅者, 那样前面的投影就没被等。
            if (Reset is { } reset)
                foreach (var handler in reset.GetInvocationList().Cast<Func<Task>>())
                    await handler().ConfigureAwait(true);
            Follow();
        });
    }

    public Task ReloadAsync(CancellationToken cancellationToken = default)
        => ReloadAsync(false, cancellationToken);

    public async Task ReloadAsync(bool forceReset, CancellationToken cancellationToken = default)
    {
        var id = Info.Id;
        var generation = _generation;
        var reload = ++_reloadGeneration;
        var loaded = await LoadSnapshotAsync(
            await ClientAsync(cancellationToken).ConfigureAwait(false), _machine, id, _projections, cancellationToken).ConfigureAwait(false);
        var snapshot = loaded.Snapshot;
        var header = snapshot.Header;
        var replacement = snapshot.Events;

        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            if (generation != _generation || reload != _reloadGeneration || _lifetime.IsCancellationRequested)
                return;
            var titleChanged = !string.Equals(Header.Title, header.Title, StringComparison.Ordinal);
            Header = header;
            HistoryIncomplete = loaded.Incomplete;
            _totalEvents = Math.Max(_totalEvents, snapshot.TotalEventCount);
            _logLength = LogLengthOf(snapshot, _logLength);
            // 缓存命中的会话上重载(切模型/推理档位/重命名)通常只多了尾部事件:
            // 前缀没变就按增量接上, 不重建整个消息/视觉树(长会话每次选择都要付一遍 O(历史) 的布局)。
            if (!forceReset && !titleChanged && CachedProjection is { } restored
                && loaded.Cached is { NextSeq: var nextSeq } cached && nextSeq == restored.NextSeq
                && (replacement.Count == 0 || replacement[0].Seq >= _nextSeq))
            {
                CachedProjection = cached;
                var tail = replacement.Where(sessionEvent => sessionEvent.Seq >= _nextSeq).ToList();
                if (tail.Count == 0)
                    return;
                _events.Append(tail);
                _nextSeq = Math.Max(_nextSeq, NextSeqOf(_events));
                ObserveDeliverables(tail);
                Received?.Invoke(tail);
                return;
            }
            // 仅新增尾部事件时(例如 /model、/reasoning、/preset)直接增量追加, 避免重建整个消息与视觉树;
            // 显式重设、标题改变、空索引收到非空惰性日志(snapshot.Events 为空)、或前缀不再匹配时才整段替换。
            if (forceReset || titleChanged || (loaded.Log is { Count: > 0 } && _events.Count == 0) || !TryAppend(replacement, out var appended))
            {
                // 整段重取了: 之前由缓存还原的投影不再有意义。
                CachedProjection = null;
                ReplaceEvents(snapshot, loaded.Log);
                Reset?.Invoke();
                return;
            }

            if (appended.Count == 0)
                return;
            _events.Append(appended);
            _nextSeq = Math.Max(_nextSeq, NextSeqOf(_events));
            ObserveDeliverables(appended);
            Received?.Invoke(appended);
        });
    }

    /** 本地索引已经覆盖到的序号区间; 区间之间就是缺口。 */
    public IReadOnlyList<SeqRange> Coverage => _events.Coverage;

    /** 撤回之后: 旧投影里还留着被撤掉的内容, 不能再当"下次打开的样子"。 */
    public void ForgetProjection()
    {
        _projections?.Drop(_machine, Info.Id);
        CachedProjection = null;
    }

    /**
     * 会话整段的用户消息时间线(宿主扫日志/内存得出), 同一份会话内容上复用结果。
     *
     * 不等宿主的 resume: 时间线是只读扫描, 未接上的会话照样扫得出, 而冷恢复一份大日志很慢 ——
     * 为了它把时间轴拖到恢复之后才出现不值得。
     */
    public async Task<IReadOnlyList<RemoteTimelineEntry>> TimelineAsync(SessionId id, CancellationToken cancellationToken = default)
    {
        if (id == Id && _timeline is { } cached)
            return cached;
        var client = (await Fleet.Find(_machine)!.WaitConnectedAsync(cancellationToken).ConfigureAwait(false)).Client;
        var entries = await client.SessionEditing.SessionTimelineAsync(id.Value, cancellationToken).ConfigureAwait(false);
        if (id == Id)
            _timeline = entries;
        return entries;
    }

    /** 打开这一段(宿主读日志 + 分页传输)的耗时; 探针用它把'点击→首屏'接完整。 */
    public long OpenMs => _openMs;

    /** 打开这一段的拆分(开/切换共用同一行格式), 只进日志。 */
    public string OpenPhaseText => _switchPhaseMs;

    /**
     * 按区间补齐缺口: 只取缺的那几条, 取回后插进本地索引并通知视图。
     *
     * 与"整段重取"的区别是代价: 缺口只是几个回合里的那一段, 而整段重取要取整份历史 ——
     * 后者还要把已经渲染好的界面全部作废重建。
     */
    public async Task<bool> FillAsync(SeqRange gap, CancellationToken cancellationToken = default)
    {
        if (gap.IsEmpty)
            return false;
        var client = await ClientAsync(cancellationToken).ConfigureAwait(false);
        if (client is not RemoteHostClient paged)
            return false;
        var (events, _) = await FetchRangeAsync(paged, Info.Id, gap.Start, gap.Count, cancellationToken).ConfigureAwait(false);
        if (events.Count == 0)
            return false;
        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            if (_lifetime.IsCancellationRequested)
                return;
            _events.Fill(events);
            Filled?.Invoke(events);
        });
        return true;
    }

    /**
     * 回头取指定的几条事件, **不并入本地索引**: 投影缓存命中时整段历史都没有取, 只有"重建某张卡片"
     * 这类局部需要才回头读一次。并进索引反而会让重放把同一条消息再渲染一遍。
     *
     * 取不到的序号不在结果里(远端机器、宿主不支持按区间取), 调用方据此停在手上已有的内容上。
     */
    public async Task<IReadOnlyDictionary<long, SessionEvent>> PeekAsync(
        IReadOnlyList<long> seqs,
        CancellationToken cancellationToken = default)
    {
        var found = new Dictionary<long, SessionEvent>(seqs.Count);
        if (seqs.Count == 0)
            return found;
        if (await ClientAsync(cancellationToken).ConfigureAwait(false) is not RemoteHostClient paged)
            return found;
        foreach (var seq in seqs.Distinct())
        {
            var (events, _) = await FetchRangeAsync(paged, Info.Id, seq, 1, cancellationToken).ConfigureAwait(false);
            foreach (var single in events)
            {
                if (single.Seq == seq)
                    found[seq] = single;
            }
        }
        return found;
    }

    /** 快照只是旧事件列表的尾部追加时才返回 true; 截断/重写会话仍需整屏重建。 */
    private bool TryAppend(IReadOnlyList<SessionEvent> replacement, out List<SessionEvent> appended)
    {
        appended = [];
        // 投影缓存命中时本地只有增量事件, "列表是整段前缀"这个前提不成立。
        if (CachedProjection is not null)
            return false;
        if (replacement.Count < _events.Count)
            return false;
        for (var index = 0; index < _events.Count; index++)
        {
            if (replacement[index].Seq != _events[index].Seq)
                return false;
        }

        appended = [.. replacement.Skip(_events.Count)];
        return true;
    }

    private void ReplaceEvents(RemoteSessionSnapshot snapshot, SessionEventLog? log)
    {
        _events = log ?? SessionEventLog.FromEvents(snapshot.Events);
        _deliverableEvents.Clear();
        // 内容换了一份(重开/重同步/回退): 宿主给的时间线可能已经变了, 下次用时重新问。
        _timeline = null;
        // 惰性历史不在打开时扫一遍(那会把每一段都解出来, 等于放弃惰性): 交付物改由折叠批次逐个认出来,
        // 两条路径各扫一次, 不能都扫 —— 都扫会让同一条交付物在侧栏出现两遍。
        _observeBatches = log is not null;
        if (!_observeBatches)
            ObserveDeliverables(snapshot.Events);
        _totalEvents = Math.Max(snapshot.TotalEventCount, CachedProjection?.TotalEvents ?? 0);
        _logLength = LogLengthOf(snapshot, CachedProjection?.LogLength ?? 0);
        // 游标只认本地索引的最后一条: 宿主的 TotalEventCount 可能比真正到手的多(陈旧、或窗口化只给了一段),
        // 拿它当游标会把"下一条事件"钉在一个永远取不到的序号上, 后续实时事件全部变成跳号。
        _nextSeq = Math.Max(CachedProjection?.NextSeq ?? 0, NextSeqOf(_events));
    }

    /**
     * 整段历史**按批**交给投影: 每交一批, 投影消费完就把这一批之前的前缀放掉。
     *
     * 视图只在打开会话时把历史整段过一遍(ShowSession), 之后只用尾部实时流; 那些已投影的事件对象
     * 没有陪着等整段投影跑完的理由 —— 于是峰值只与"最后一批 + 最后一个回合"有关, 而不是整段。
     * 真需要更早的事件时按日志字节重取(切片比传事件便宜一个数量级)。
     *
     * 解码放在后台线程上(解下一段时界面正在投影当前这一段): 一段压缩字节的解压与行解析是 CPU 活,
     * 占着界面线程做它就会卡住输入与渲染; 交给后台之后界面线程只剩"把事件变成视图模型"。
     *
     * 保留的起点取**最后一个回合的起点**而不是"最后多少条": 截断/重放都按回合进行, 那是个语义边界。
     * 最终状态与"整段投影完再统一释放前缀"完全一致, 差别只在于释放发生在投影推进的过程中。
     */
    public async IAsyncEnumerable<IReadOnlyList<SessionEvent>> HistoryBatchesAsync(
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        // 这一遍只走手上这一份日志: 投影在后台解下一段时用户可能已经切走会话(换掉 `_events`),
        // 旧的那一遍接着走旧日志, 不串到新会话上。
        var log = _events;
        var stream = _historyStream;
        var next = 0;
        // 保留的起点就在**这一遍折叠里**认: 每个事件都会被走一次, 回头再扫一遍只会在惰性历史上
        // 反复解码同一批段(反复解码同一批段会把投影拖慢一个数量级)。
        var turnStart = -1;
        Task<IReadOnlyList<SessionEvent>>? decoding = null;
        try
        {
            while (true)
            {
                // 流式取回(整份字节按段到): 下一段还没到就等它; 整条流结束了还没到, 这一遍就到此为止。
                if (next >= log.Count
                    && (stream is null || !await stream.WaitForAsync(log, next, cancellationToken).ConfigureAwait(true)))
                    break;
                // 解码在后台线程(Task.Run), 这一段推进仍在消费方的上下文里: 索引/交付物/前缀回收的状态更新与旧实现同一条线程。
                var batch = await (decoding ?? DecodeFrameAsync(log, next, cancellationToken)).ConfigureAwait(true);
                decoding = null;
                if (batch.Count == 0)
                    break;
                // 惰性历史里交付物是这一批批认出来的, 所以扫描放在这里, 打开时不扫整段。
                if (_observeBatches)
                    ObserveDeliverables(batch);
                for (var offset = 0; offset < batch.Count; offset += 1)
                {
                    // 先看类型: 惰性历史里取一次 `Data` 就是解一次帧, 而这里每条事件都会走一遍。
                    if (batch[offset].Type == SessionEventTypes.TurnStart)
                        turnStart = next + offset;
                }
                next += batch.Count;
                // 投影已经消费完这一批: 放掉刚解出来的那一帧(压缩字节留着, 之后要哪条再按帧解)。
                // 常驻的已解析事件因此只与当前这一批有关, 单回合会话也不会把整份日志一直挂在这一遍折叠上。
                log.ReleaseDecoded();
                // 0 表示"还没有回合起点"(没有可放的前缀), 与逐条回收之前的判据一致。
                // 历史还在流式到的时候不放前缀: 索引一边长一边放, 投影的下标与索引的起点容易对不上
                // (放掉之后新到的段与已放掉的那段重叠时, 谁在哪一条全靠对账); 流完之后再放, 峰值只多一份压缩字节。
                if (turnStart > 0 && (stream is null || stream.Completed))
                {
                    log.RemovePrefix(turnStart);
                    next -= turnStart;
                    turnStart = 0;
                    HistoryReleased = true;
                }
                // 下一帧在这一批交出去之前就放到后台解: 界面投影当前这一帧的同时, 解码在另一条线程上推进。
                if (next < log.Count)
                    decoding = DecodeFrameAsync(log, next, cancellationToken);
                yield return batch;
            }
            // 流式取回的"为什么没取全"只有到流结束才知道: 这一遍走到头时它已经定了。
            if (stream is not null && ReferenceEquals(_historyStream, stream))
                HistoryIncomplete ??= stream.Incomplete;
        }
        finally
        {
            // 中途走了(切走会话/取消): 在途的预取要是失败了也得有人收下异常, 不能留成 unobserved。
            if (decoding is { } pending)
                _ = pending.ContinueWith(
                    static task => _ = task.Exception,
                    CancellationToken.None,
                    TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
                    TaskScheduler.Default);
        }
    }

    /**
     * 解出从 index 起的那一帧: 还没物化的帧(惰性切片)在后台线程解压与解析, 界面线程只负责把它投影成视图模型。
     * 已经物化的事件(整段快照/增量/上一轮预取好的)当场取, 小会话的打开因此仍是一条不中断的同步路径。
     */
    private static Task<IReadOnlyList<SessionEvent>> DecodeFrameAsync(
        SessionEventLog log, int index, CancellationToken cancellationToken)
        // 日志由调用方给而不是读 `_events`: 后台线程跑起来时字段可能已经换成别的会话那份了。
        => log.IsDecodedAt(index)
            ? Task.FromResult(log.FramePart(index))
            : Task.Run(() => log.FramePart(index), cancellationToken);

    /** 历史前缀是否已被释放(需要更早的事件时要重取)。 */
    public bool HistoryReleased { get; private set; }

    /**
     * 宿主这次报的日志字节数: 下一次打开要按它之后的字节取增量, 所以记的是最近一次的值。
     *
     * 它只会因为宿主合并碎帧(重写字节布局)而变小, 那不是回退 —— 记下这一次的值比留着上一次的大数有用:
     * 大数已经指不回原来的位置, 增量只能退回按序号取。宿主报不出字节数(0)时留着上一次的。
     */
    private static long LogLengthOf(RemoteSessionSnapshot snapshot, long known)
        => snapshot.LogLength > 0 ? snapshot.LogLength : known;

    /** 最后一个回合号(打开编辑器时带给宿主): 按类型从尾部找, 不为它把整段历史的负载都解一遍。 */
    public string? LastTurnNumber
        => (_events.FindLastType(SessionEventTypes.TurnStart)?.Data as TurnStartPayload)?.Turn
            .ToString(System.Globalization.CultureInfo.InvariantCulture);

    /**
     * 当前投影覆盖到的日志修订: 视图把投影抓成快照之后由它标注"这份快照覆盖到哪条事件"。
     * 末事件的时刻与类型是缓存命中时的锚点(见 ProjectionCache.AnchorMatches)。
     */
    public ProjectionAnchor AnchorFor(long nextSeq)
        => _events.Find(nextSeq - 1) is { } last
            ? new ProjectionAnchor(nextSeq, _totalEvents, _logLength, last.Time, last.Type)
            : new ProjectionAnchor(nextSeq, _totalEvents, _logLength, CachedProjection?.LastEventTime, CachedProjection?.LastEventType);

    /** 存下投影增量。缓存是派生数据: 写不进去只是下次慢一次, 不影响会话本身。 */
    public Task<ProjectionSaveResult> SaveProjectionAsync(ProjectionSaveRequest request)
    {
        var projections = _projections;
        var machine = _machine;
        var id = Id;
        return projections is null
            ? Task.FromResult(new ProjectionSaveResult(0))
            : projections.SaveAsync(machine, id.Value, request);
    }

    /** 交付物事件: 只留这几条, 卸载前缀之后侧栏还能按截断重算。 */
    public IReadOnlyList<SessionEvent> DeliverableEvents => _deliverableEvents;

    private void ObserveDeliverables(IReadOnlyList<SessionEvent> events)
    {
        foreach (var sessionEvent in events)
        {
            // 先看类型: 交付物在整段历史里只有几条, 为它们给每条事件解一次负载不值得。
            if (sessionEvent.Type != DeliverablesPresentedPayload.EventType)
                continue;
            if (sessionEvent.Data is DeliverablesPresentedPayload)
                _deliverableEvents.Add(sessionEvent);
        }
    }

    private static async Task<IReadOnlyList<RemoteCommandDescriptor>> TryListCommandsAsync(
        IWorkspaceHost client,
        string id,
        CancellationToken cancellationToken)
    {
        try
        {
            return await client.SessionEditing.ListSessionCommandsAsync(id, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception)
        {
            return [];
        }
    }

    public async Task RefreshCommandsAsync()
    {
        if (!IsHarness)
        {
            Commands = [];
            return;
        }
        var id = Info.Id;
        var commands = await (await ClientAsync(_lifetime.Token)).SessionEditing.ListSessionCommandsAsync(id, _lifetime.Token);
        if (Info.Id == id && !_lifetime.IsCancellationRequested)
            Commands = commands;
    }

    public async Task<RemoteCommandResult> ExecuteAsync(string line)
    {
        if (!IsHarness)
            return new RemoteCommandResult(false, null, null);
        // 会话号先取下来: 客户端可能在等连接时切走(Info 被改写成另一条会话), 命令仍要落在发起它的那条上。
        var id = Info.Id;
        var result = await (await ClientAsync(_lifetime.Token)).SessionEditing.ExecuteSessionCommandAsync(id, line, _lifetime.Token);

        return result;
    }

    public async Task<string> RunAsync(string line)
    {
        var result = await ExecuteAsync(line);
        return result.Known ? result.Text ?? "" : $"未知命令: {line}";
    }

    /**
     * 切模型: 先用恢复会话的请求把客户端的路由与 provider 规格带给宿主(宿主按会话注册, 只影响本会话),
     * 再用 `/model` 校验并写请求头 —— 不改线协议, 老宿主不认识新字段时 `/model` 会如实报错, 界面回滚。
     */
    public async Task<RemoteCommandResult> SelectModelAsync(LocalModelProfile profile)
    {
        if (!IsHarness || profile.Route is not { } route)
            return new RemoteCommandResult(false, null, null);
        // 切模型要走两次往返: 中途切走了会话, 两次都必须仍落在这条会话上。
        var id = Info.Id;
        var client = await ClientAsync(_lifetime.Token);
        _profile = profile;
        await client.ResumeSessionAsync(id, _lifetime.Token, route, profile.Provider);
        return await client.SessionEditing.ExecuteSessionCommandAsync(
            id, $"/model {route.Provider}/{route.Model}", _lifetime.Token);
    }

    /**
     * 把本地解析出的模型元数据交给宿主(只登记, 不改会话的模型), 让远端也能认这个模型的推理档位。
     * 打开会话时用的是上一个会话的选择, 与本会话模型不一致, 因此本会话自己的模型要单独补一次。
     */
    public async Task RememberModelAsync(LocalModelProfile profile)
    {
        if (!IsHarness || profile.Route is not { } route)
            return;
        var id = Info.Id;
        _profile = profile;
        var client = await ClientAsync(_lifetime.Token);
        await client.ResumeSessionAsync(id, _lifetime.Token, route, profile.Provider);
    }

    public Task SendAsync(string text, IReadOnlyList<RemoteImageBlock>? images = null)
        => SendToAsync(SessionId.Create(Info.Id), text, images);

    /**
     * 把一条用户消息投递给指定会话。
     * 命令带来的"压缩后继续"提示词属于发起命令的那条会话: 用户中途切走, 它也不能跟着当前会话走。
     */
    public async Task SendToAsync(SessionId id, string text, IReadOnlyList<RemoteImageBlock>? images = null)
    {
        var client = await ClientAsync(_lifetime.Token);
        if (!IsHarness)
        {
            await client.Agent.PromptAgentAsync(id.Value, text, _lifetime.Token);
            return;
        }
        // 带上当前 provider 规格(不带 route: 会话用什么模型只由用户在该会话里的选择决定):
        // 宿主重启后会话适配器已经没了, 只靠这条投递才能继续发消息, 而不是报 no adapter。
        await client.ResumeSessionAsync(id.Value, _lifetime.Token, route: null, _profile?.Provider);
        await client.SendMessageAsync(id.Value, text, images ?? [], _lifetime.Token);
    }

    private static async Task<RemoteSessionSummary> ResumeAgentAsync(
        IWorkspaceMachine connection,
        IWorkspaceHost client,
        string id,
        CancellationToken cancellationToken)
    {
        var current = connection.Sessions.FirstOrDefault(session => string.Equals(session.SessionId, id, StringComparison.Ordinal));
        if (current is { Status: not HostSessionStatuses.Exited })
            return current;
        return await client.Agent.ResumeAgentAsync(id, cancellationToken);
    }

    private static RemoteSessionSummary ToInfo(RemoteSessionSummary session)
        => new(
            session.SessionId,
            session.ProjectPath ?? "",
            session.Status,
            session.CreatedAt,
            session.Title,
            null,
            session.LastActivityAt);

    public void Dispose()
    {
        ++_generation;
        _lifetime.Cancel();
        _subscription?.Cancel();
    }
}


