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
        if (sessionId is not null)
        {
            // 接上会话与取历史互不依赖, 并行发出去; 打开是两者的较大者, 不是和。
            // 列命令依赖"会话已经接上"(宿主按会话查命令), 所以排在 resume 之后 —— 它本身很便宜。
            var resumeTask = lease.Client.ResumeSessionAsync(sessionId, cancellationToken);
            var loadTask = LoadSnapshotAsync(lease.Client, MachineSpec.LocalName, sessionId, projections, cancellationToken);
            info = await resumeTask.ConfigureAwait(false);
            var commandsTask = lease.Client.SessionEditing.ListSessionCommandsAsync(sessionId, cancellationToken);
            loaded = await loadTask.ConfigureAwait(false);
            commands = await commandsTask.ConfigureAwait(false);
        }
        else
        {
            info = await OpenRecentOrCreateAsync(lease.Client, cwd, cancellationToken).ConfigureAwait(false);
            loaded = await LoadSnapshotAsync(lease.Client, MachineSpec.LocalName, info.Id, projections, cancellationToken).ConfigureAwait(false);
            commands = await lease.Client.SessionEditing.ListSessionCommandsAsync(info.Id, cancellationToken).ConfigureAwait(false);
        }
        var chat = new HostChatSession(
            fleet, MachineSpec.LocalName, HostSessionKinds.Harness, info, loaded.Snapshot, loaded.Log, loaded.Cached, projections,
            loaded.Incomplete);
        chat.Commands = commands;
        chat._openMs = clock.ElapsedMilliseconds;
        chat._switchPhaseMs = $"open total_ms={chat._openMs} events={loaded.Snapshot.TotalEventCount}"
            + $" cached={loaded.Cached is not null}";
        return chat;
    }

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
        if (client is not RemoteHostClient paged)
            return new LoadedHistory(await client.GetSessionSnapshotAsync(id, cancellationToken).ConfigureAwait(false), null, null, null);
        // 缓存已覆盖到 NextSeq 时直接从 NextSeq-1 探一条: 一次往返同时拿到表头/修订/总数与锚点事件,
        // 否则从 0 探表头。高延迟下少一个串行往返就是少几十毫秒。
        var cachedNext = projections?.PeekNextSeq(machine, id, variant);
        var probeFrom = cachedNext is > 0 ? cachedNext.Value - 1 : 0;
        var head = await paged.GetSessionSnapshotRangeAsync(id, probeFrom, 1, cancellationToken).ConfigureAwait(false);
        var total = head.TotalEventCount;
        if (await TryRestoreAsync(paged, machine, id, head, cachedNext, projections, cancellationToken, variant).ConfigureAwait(false) is { } restored)
            return restored;
        // 大日志/字节路: 日志字节只取一次, 既能建惰性索引, 也能直接解析整段前缀, 不再重复拉同一批字节。
        if (head.LogLength > 0 && total > 0 && paged.Supports(HostProtocol.LogChunkCapability))
        {
            var chunks = await RemoteHistoryLoader.LoadChunksAsync(paged, id, head.LogLength, cancellationToken).ConfigureAwait(false);
            if (await TryOpenBytesAsync(paged, id, head, total, chunks, cancellationToken).ConfigureAwait(false) is { } opened)
                return opened;
        }
        var load = await LoadWholeHistoryAsync(paged, head, total, cancellationToken).ConfigureAwait(false);
        // 整段取回来的那份没有修订(切片只带事件): 从表头那一页补上, 供下次写缓存用。
        return new LoadedHistory(
            load.Snapshot with { LogLength = head.LogLength, LogRevision = head.LogRevision }, null, null, load.Incomplete);
    }

    /** 用已取回的日志字节段打开历史: 多段走惰性索引, 单段/退化帧直接解析并补齐未落盘尾巴。 */
    private static async Task<LoadedHistory?> TryOpenBytesAsync(
        RemoteHostClient client,
        string id,
        RemoteSessionSnapshot head,
        long total,
        IReadOnlyList<RemoteLogChunk>? chunks,
        CancellationToken cancellationToken)
    {
        if (chunks is not { Count: > 0 })
            return null;
        if (await TryOpenPagedAsync(client, id, total, chunks, cancellationToken).ConfigureAwait(false) is { } opened)
            return opened with { Snapshot = opened.Snapshot with { LogLength = head.LogLength, LogRevision = head.LogRevision } };
        if (RemoteHistoryLoader.ParseWhole(chunks) is not { } events)
            return null;
        var first = chunks[0];
        var sliced = new RemoteSessionSnapshot(first.Header, events, total, first.ApprovalPolicy)
        {
            LogLength = head.LogLength,
            LogRevision = head.LogRevision,
        };
        var completed = await CompleteWithUnflushedTailAsync(client, id, sliced, total, cancellationToken).ConfigureAwait(false);
        return new LoadedHistory(
            completed.Snapshot with { LogLength = head.LogLength, LogRevision = head.LogRevision }, null, null, completed.Incomplete);
    }

    /**
     * 试一次投影缓存: 修订对得上、末事件锚点也对得上, 就只取缓存之后的增量。
     *
     * 锚点是"回退之后又追加到同样长度"的唯一防线: 长度与条数都看不出改写, 但缓存里最后那条事件(时刻+类型)
     * 与当前日志同位置的那条一比就知道 —— 对不上就当没命中, 老老实实整段重放。
     *
     * 增量先按**日志字节区间**取(缓存记下的 LogLength 之后新增的那些帧), 与按字节打开同一条路:
     * 宿主不必把增量物化成事件再序列化一遍; 字节路不可用或与缓存接不上时才退回按事件取。
     */
    private static async Task<LoadedHistory?> TryRestoreAsync(
        RemoteHostClient client,
        string machine,
        string id,
        RemoteSessionSnapshot head,
        long? probeNextSeq,
        ProjectionCache? projections,
        CancellationToken cancellationToken,
        string variant = "")
    {
        if (projections is null || head.LogLength <= 0)
            return null;
        if (projections.TryLoad(machine, id, head.LogLength, head.TotalEventCount, variant) is not { } cached)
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
        var (delta, incomplete) = await LoadCachedDeltaAsync(client, id, cached, head, cancellationToken).ConfigureAwait(false);
        return new LoadedHistory(head with { Events = delta }, null, cached, incomplete);
    }

    /** 缓存之后的增量: 优先读新增的日志帧, 读不了才整段按事件取。 */
    private static async Task<(IReadOnlyList<SessionEvent> Events, string? Incomplete)> LoadCachedDeltaAsync(
        RemoteHostClient client,
        string id,
        ProjectionSnapshot cached,
        RemoteSessionSnapshot head,
        CancellationToken cancellationToken)
    {
        if (head.TotalEventCount > cached.NextSeq
            && await ReadDeltaBytesAsync(client, id, cached, head, cancellationToken).ConfigureAwait(false) is { } bytes)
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
        CancellationToken cancellationToken)
    {
        var deltaBytes = head.LogLength - cached.LogLength;
        if (deltaBytes <= 0)
            return null;
        var chunks = await RemoteHistoryLoader
            .LoadRangeAsync(client, id, cached.LogLength, deltaBytes, cancellationToken)
            .ConfigureAwait(false);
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
                        return (events, null);
                }
            }
        }
        catch (FormatException)
        {
            return null;
        }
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
        string? Incomplete);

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
        if (_projections is not { } projections || request.NextSeq <= 0 || !IsHarness
            || Fleet.Find(_machine) is not { State: MachineConnectionState.Connected })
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
     * 惰性打开: 只把日志字节搬到本地, **不解析**。
     *
     * 字节按"总字节 ÷ 本机核数"分成几段并行取(见 `RemoteHistoryLoader.LoadChunksAsync`),
     * 索引由每段自带的 `FromSeq` / `EventCount`(宿主切帧时算出来的)直接拼出来, 于是打开的成本是
     * "搬运压缩字节", 与事件条数无关; 折叠推进到哪一段才解哪一段, 解完的段随 LRU 释放。
     * 落盘批量里还没写下去的尾巴照旧按序号从活会话补上。
     *
     * 任何一个前提不成立(段不连续、哈希不符、索引没铺满)都返回 null: 退回整段事件快照这条老路。
     */
    private static async Task<LoadedHistory?> TryOpenPagedAsync(
        RemoteHostClient client,
        string id,
        long total,
        IReadOnlyList<RemoteLogChunk> chunks,
        CancellationToken cancellationToken)
    {
        // 整份日志只够一段时"索引 + 按需"没有可谈的: 直接走整段, 省掉一层惰性。
        if (RemoteHistoryLoader.ToPagedSlices(chunks, requireMultipleChunks: true) is not { } slices)
            return null;
        var covered = slices[^1].FromSeq + slices[^1].EventCount;
        // 索引以"真正到手多少条"为准, 不以宿主的 TotalEventCount 为准: 后者陈旧时会把多出来的那几条悄悄截掉,
        // 而索引与日志错位正是后续所有跳号的源头。取不全时照样建索引(缺口由 Coverage 报出来、按区间补),
        // 只是把它如实说出来, 而不是退回整段物化。
        if (SessionEventLog.TryFromSlices(slices, covered) is not { } log)
            return null;
        string? incomplete = covered > total
            ? $"宿主报的总数是 {total} 条, 实际取到 {covered} 条"
            : null;
        if (covered < total)
        {
            var (tail, gap) = await FetchRangeAsync(client, id, covered, total - covered, cancellationToken).ConfigureAwait(false);
            log.Append(tail);
            incomplete = gap ?? (log.Count == total ? null : $"会话历史只取到 {log.Count} 条(应有 {total} 条)");
        }
        // 切片之间也可能有空档(某一段取不回来): 索引照样能用, 只是要把缺口报出来。
        if (incomplete is null && Holes(log.Coverage, total) is { Count: > 0 } holes)
            incomplete = $"会话历史缺 {holes.Sum(hole => hole.Count)} 条(从 #{holes[0].Start} 起)";
        var first = slices[0];
        return new LoadedHistory(
            new RemoteSessionSnapshot(first.Header, [], total, first.ApprovalPolicy), log, null, incomplete);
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

    public void Follow()
    {
        _subscription?.Cancel();
        _subscription = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        var generation = ++_generation;
        _followingMachine = Fleet.Find(_machine)!;
        _ = FollowAsync(_followingMachine, Info.Id, generation, _subscription.Token);
    }

    public void RefreshConnection()
    {
        if (!_lifetime.IsCancellationRequested && !ReferenceEquals(_followingMachine, Fleet.Find(_machine)))
            Follow();
    }

    /** 订阅起点: 本地已有的下一条事件。用序号而不是条数: 窗口化/分页快照的列表不从 0 开始。 */
    private long NextSeq => _nextSeq;

    private async Task FollowAsync(IWorkspaceMachine machine, string id, long generation, CancellationToken cancellationToken)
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
        => (await Fleet.Find(_machine)!.WaitConnectedAsync(cancellationToken)).Client;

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
        RemoteSessionSummary info;
        Task<LoadedHistory> snapshotTask;
        Task<IReadOnlyList<RemoteCommandDescriptor>> commandsTask;
        if (kind == HostSessionKinds.Harness)
        {
            // 打开/切换会话带上 provider 规格(端点与 key)与模型元数据(推理档位/窗口), 但宿主不会据此改写会话的模型:
            // 会话用什么模型只由用户在该会话里的选择决定, 否则打开 A 会把 B 的模型写进 A。
            // 取历史不依赖 resume 完成; 两个请求同时发出, 高延迟下打开耗时从往返之和变成较大者。
            // 命令列表只用于输入 "/" 时的补全, 未接上的会话可能取不到, 失败时留空由输入时再刷新, 不拖住打开。
            snapshotTask = LoadSnapshotAsync(client, machine, id, _projections, cancellationToken);
            var resumeTask = client.ResumeSessionAsync(id, cancellationToken, profile?.Route, profile?.Provider);
            commandsTask = TryListCommandsAsync(client, id, cancellationToken);
            info = await resumeTask.ConfigureAwait(false);
        }
        else
        {
            info = ToInfo(await ResumeAgentAsync(connection, client, id, cancellationToken).ConfigureAwait(false));
            snapshotTask = LoadSnapshotAsync(client, machine, id, _projections, cancellationToken);
            commandsTask = Task.FromResult<IReadOnlyList<RemoteCommandDescriptor>>([]);
        }
        var resumeMs = clock.ElapsedMilliseconds;
        var loaded = await snapshotTask.ConfigureAwait(false);
        var snapshot = loaded.Snapshot;
        var commands = await commandsTask.ConfigureAwait(false);
        var historyMs = clock.ElapsedMilliseconds;
        var cached = loaded.Cached;
        var total = snapshot.TotalEventCount;
        var header = snapshot.Header;
        var events = snapshot.Events;
        var openMs = clock.ElapsedMilliseconds;
        var phase = $"switch resume_ms={resumeMs} history_ms={historyMs} total_ms={openMs}"
            + $" cached_next_seq={cached?.NextSeq ?? -1} events={total}";
        await Dispatcher.UIThread.InvokeAsync(async () =>
        {
            if (navigation != _navigationGeneration || cancellationToken.IsCancellationRequested || _lifetime.IsCancellationRequested)
                return;
            // 这两项与下面的字段在同一段里写: `Reset?.Invoke()` 会在 UI 线程上同步跑 ShowSession,
            // 那里正是 new SessionOpenProbe(_chat.OpenMs) 的地方。被取代/取消的切换不写它们, 日志里就不会串行。
            _openMs = openMs;
            _switchPhaseMs = phase;
            _subscription?.Cancel();
            ++_generation;
            _machine = machine;
            _kind = kind;
            Info = info;
            Header = header;
            CachedProjection = loaded.Cached;
            HistoryIncomplete = loaded.Incomplete;
            _totalEvents = snapshot.TotalEventCount;
            _logLength = snapshot.LogLength;
            _events = loaded.Log ?? SessionEventLog.FromEvents(events);
            _observeBatches = loaded.Log is not null;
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
            _logLength = Math.Max(_logLength, snapshot.LogLength);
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

    /** 覆盖区间之间的空位(0 到 total 之间没被覆盖的部分)。 */
    private static List<SeqRange> Holes(IReadOnlyList<SeqRange> coverage, long total)
    {
        var holes = new List<SeqRange>();
        var cursor = 0L;
        foreach (var range in coverage)
        {
            if (range.Start > cursor)
                holes.Add(new SeqRange(cursor, range.Start));
            cursor = Math.Max(cursor, range.End);
        }
        if (total > cursor)
            holes.Add(new SeqRange(cursor, total));
        return holes;
    }

    /**
     * 按区间补齐缺口: 只取缺的那几条, 取回后插进本地索引并通知视图。
     *
     * 与"整段重取"的区别是代价: 缺口通常几十到几千条, 而整段是几十万到百万条 ——
     * 后者还要把已经渲染好的界面全部作废重建。
     */
    /** 会话整段的用户消息时间线(宿主扫日志/内存得出), 同一份会话内容上复用结果。 */
    public async Task<IReadOnlyList<RemoteTimelineEntry>> TimelineAsync(SessionId id, CancellationToken cancellationToken = default)
    {
        if (id == Id && _timeline is { } cached)
            return cached;
        var client = await ClientAsync(cancellationToken).ConfigureAwait(false);
        var entries = await client.SessionEditing.SessionTimelineAsync(id.Value, cancellationToken).ConfigureAwait(false);
        if (id == Id)
            _timeline = entries;
        return entries;
    }

    /** 打开这一段(宿主读日志 + 分页传输)的耗时; 探针用它把'点击→首屏'接完整。 */
    public long OpenMs => _openMs;

    /** 打开这一段的拆分(开/切换共用同一行格式), 只进日志。 */
    public string OpenPhaseText => _switchPhaseMs;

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
        _logLength = Math.Max(snapshot.LogLength, CachedProjection?.LogLength ?? 0);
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
     * 保留的起点取**最后一个回合的起点**而不是"最后多少条": 截断/重放都按回合进行, 那是个语义边界。
     * 最终状态与"整段投影完再统一释放前缀"完全一致, 差别只在于释放发生在投影推进的过程中。
     */
    public IEnumerable<IReadOnlyList<SessionEvent>> HistoryBatches()
    {
        var next = 0;
        // 保留的起点就在**这一遍折叠里**认: 每个事件都会被走一次, 回头再扫一遍只会在惰性历史上
        // 反复解码同一批段(反复解码同一批段会把投影拖慢一个数量级)。
        var turnStart = -1;
        while (next < _events.Count)
        {
            var batch = _events.SlicePart(next);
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
            yield return batch;
            // 投影已经消费完这一批: 放掉刚解出来的那一段(压缩字节留着, 之后要哪条再按帧解)。
            // 常驻的已解析事件因此只与当前这一批有关, 单回合会话也不会把整份日志一直挂在这一遍折叠上。
            _events.ReleaseDecoded();
            // 0 表示"还没有回合起点"(没有可放的前缀), 与逐条回收之前的判据一致。
            if (turnStart <= 0)
                continue;
            _events.RemovePrefix(turnStart);
            next -= turnStart;
            turnStart = 0;
            HistoryReleased = true;
        }
    }

    /** 历史前缀是否已被释放(需要更早的事件时要重取)。 */
    public bool HistoryReleased { get; private set; }

    /**
     * 当前投影覆盖到的日志修订: 视图把投影抓成快照之后由它标注"这份快照覆盖到哪条事件"。
     * 末事件的时刻与类型是缓存命中时的锚点(见 ProjectionCache.AnchorMatches)。
     */
    /** 最后一个回合号(打开编辑器时带给宿主): 按类型从尾部找, 不为它把整段历史的负载都解一遍。 */
    public string? LastTurnNumber
        => (_events.FindLastType(SessionEventTypes.TurnStart)?.Data as TurnStartPayload)?.Turn
            .ToString(System.Globalization.CultureInfo.InvariantCulture);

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
