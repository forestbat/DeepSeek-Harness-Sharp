using System.Collections;
using Dsh.Llm;

namespace Dsh.Core;

/**
 * 前缀页的读取回调: 从 fromSeq 起把**能一次交出的连续事件**交回来。
 *
 * 交多少由读的一方决定 —— 日志交一帧(解压与校验的最小单位), 远端交段里的一批。
 * 会话不设"一页多少条": 页边界本来就该由存储的结构给出, 不是策略。
 */
public delegate IReadOnlyList<SessionEvent> SessionEventBlockReader(long fromSeq);

/**
 * 窗口化恢复的输入: 常驻尾窗 + 前缀页读取回调。
 *
 * Resident 必须从 ResidentFrom 开始、seq 连续到 TotalEvents; TotalEvents 是日志里的事件总数。
 * ReadPage 为空时前缀不可得, 取前缀事件会得到 null(缺页), 而不是伪造事件。
 */
public readonly record struct SessionWindow(
    long ResidentFrom,
    long TotalEvents,
    IReadOnlyList<SessionEvent> Resident,
    SessionEventBlockReader? ReadPage);

/** 前缀页读不出来时的失败: 数据还在盘上, 只是这次没取到。 */
public sealed class SessionEventUnavailableException(long seq)
    : InvalidOperationException($"session event {seq} is not resident and could not be read back")
{
    public long Seq { get; } = seq;
}

public sealed class Session
{
    private SessionEvent[] _buffer = [];
    /** 常驻尾窗的事件数; 总事件数是 _residentFrom + _count。 */
    private int _count;
    /** 常驻尾窗的起点 seq: 非窗口会话恒为 0。 */
    private long _residentFrom;
    private readonly SessionEventBlockReader? _readPage;
    private readonly BlockCache? _pages;
    private SessionLog _snapshot = SessionLog.Empty;
    private readonly Lock _writeGate = new();
    private readonly Queue<SessionEvent> _pendingAppended = new();
    private bool _drainingAppended;
    private Surface.Manager _surfaceManager;
    private EpochHeader? _headerFold;
    private RequestContextPayload? _contextFold;
    private string? _workingDirectoryFold;
    private readonly ToolHistoryFold _toolHistoryFold = new();
    private readonly SurfaceFoldMetaCache _metaCache = new();
    private readonly Lock _toolHistoryLoadGate = new();
    private bool _toolHistorySynced = true;
    private long _adoptedToolHistoryThrough;
    private List<Message> _derived = [];
    private int _derivedNodes;
    private int _derivedGeneration;
    /** 已被回退事件收掉的日志区间(闭区间): 这些事件还在日志里, 但不再属于会话。 */
    private readonly List<(long From, long To)> _reverted = [];
    /** 发号凭证: 有它时序号由日志说话, 而不是本进程内存里的计数(多宿主写同一份日志的前提)。 */
    private ISessionSequencer? _sequencer;
    /** 已知落盘的条数; 之后的都是已发号但还没落盘的自有事件, 必要时可整段重编号。 */
    private long _durableCount;
    /** 上次写下折叠检查点时折到的序号(-1 = 还没写过: 开卷后折过第一个回合结束就写一份)。 */
    private long _checkpointSeq = -1;

    public event Action<Session, SessionEvent>? Appended;


    /** 追加了一条回退事件(参数是回退目标序号): 从日志派生的辅助状态(收件箱、时间线)据此重建。 */
    public event Action<Session, long>? Reverted;

    /** 未落盘的那一段整体换了号(参数: 从哪个序号起、平移量): 客户端据此把卡片按新号对齐或直接重放。 */
    public event Action<Session, long, long>? Renumbered;

    public event Action<Session, SessionHeader>? Renamed;

    public SessionHeader Header { get; private set; }

    public SessionId Id => Header.Id;

    /** Effective working directory: the latest working-directory change, else the header cwd (which stays the write permission root). */
    public string? WorkingDirectory => Volatile.Read(ref _workingDirectoryFold) ?? Header.Cwd;

    public long InheritedEventCount { get; }

    public long FirstLiveSeq { get; }

    /** 常驻尾窗的起点 seq: 更早的事件按页从持久化读。 */
    public long ResidentFrom => _residentFrom;

    /** 累计的页读取次数(打点用)。 */
    public long BlockReads => _pages?.Reads ?? 0;

    /** 读过多少不同的页: 与 BlockReads 的比值就是重复解析的倍数(折前缀时应当接近 1)。 */
    public long BlockDistinct => _pages?.DistinctBlocks ?? 0;

    public Surface.Manager SurfaceManager => _surfaceManager;

    /**
     * 这份会话只是**别人日志的镜像**(远端宿主里的会话在本进程的投影)。
     *
     * 镜像不能落盘、不能被本地持久化接管写权, 也不能补 `session/end-seed`: 那些动作都会在宿主的日志上
     * 多写一份, 把"谁是写入者"搅乱。持久化接线据此跳过它。
     */
    public bool IsMirror { get; private init; }

    /** 折叠检查点写到的序号: 折过下一个"回合结束"就该再写一次。 */

    private Session(
        SessionId id,
        IReadOnlyList<SessionEvent>? seed,
        SessionHeader? header,
        long? suppliedInheritedEventCount,
        SessionWindow? window = null,
        SurfaceFoldSnapshot? adoptedSurface = null,
        bool sealSeed = true,
        bool deferOffloadSync = false,
        Action? onOffloadSynced = null)
    {
        _residentFrom = window?.ResidentFrom ?? 0;
        // 表面**必须覆盖整条日志**: 它就是发给模型的那份消息序列(Session.DeriveMessages),
        // 窗口只决定"哪些事件对象常驻内存", 前缀按页取。少折前缀等于让模型丢失窗口之前的上下文,
        // 压缩也就只能压到窗口内那一段。命中派生缓存时不必再折一遍(见 adoptedSurface)。
        _surfaceManager = new Surface.Manager(() => Volatile.Read(ref _snapshot), 0,
            seq => _pages?.Get(seq), _residentFrom, adoptedSurface, deferOffloadSync,
            seq => _pages?.ClearUnavailable(seq), onOffloadSynced);
        _readPage = window?.ReadPage;
        // 折叠检查点带来的请求头/上下文/工具历史: 尾窗里往往没有这些前缀状态, 带上它们就不必为了取值扫前缀。
        _headerFold = adoptedSurface?.RequestHeader;
        _contextFold = adoptedSurface?.RequestContext;
        if (adoptedSurface?.ToolHistory is { } adoptedToolHistory)
        {
            _adoptedToolHistoryThrough = adoptedSurface.TotalEvents;
            _toolHistoryFold.Restore(
                adoptedToolHistory,
                adoptedSurface.RequestHeader?.Tools,
                adoptedSurface.ToolHistoryLastSeq ?? -1);
            _toolHistorySynced = _adoptedToolHistoryThrough >= _residentFrom;
        }
        else
        {
            _toolHistorySynced = _residentFrom == 0;
        }
        if (window is { } loaded)
        {
            _pages = loaded.ReadPage is null ? null : new BlockCache(loaded.ReadPage);
            // 先发布一个"只有前缀、尾窗为空"的全范围视图: 折叠状态机据此知道下一条事件该是 ResidentFrom。
            Volatile.Write(ref _snapshot, new SessionLog(_buffer, 0, _residentFrom, _pages));
            if (loaded.Resident.Count > 0 && loaded.Resident[0].Seq != _residentFrom)
                throw new ArgumentException(
                    $"window resident events start at seq {loaded.Resident[0].Seq}, expected {_residentFrom}");
            foreach (var residentEvent in loaded.Resident)
            {
                if (residentEvent.Seq != _residentFrom + _count)
                    throw new ArgumentException(
                        $"window resident event {residentEvent.Seq} is not contiguous at offset {_count}");
                try
                {
                    _surfaceManager.ValidateNext(residentEvent);
                }
                catch (Exception error) when (error is InvalidOperationException or System.Text.Json.JsonException)
                {
                    throw new ArgumentException($"invalid window event at seq {residentEvent.Seq}: {error.Message}");
                }
                Commit(residentEvent);
            }
            if (_residentFrom + _count != loaded.TotalEvents)
                throw new ArgumentException(
                    $"window covers up to seq {_residentFrom + _count}, but the log holds {loaded.TotalEvents} events");
        }
        if (seed is not null)
        {
            for (var index = 0; index < seed.Count; index++)
            {
                var seedEvent = seed[index];
                if (seedEvent.Seq != index)
                {
                    throw new ArgumentException(
                        $"seed event at index {index} has seq {seedEvent.Seq} (expected {index}); seed must be contiguous from 0");
                }
                try
                {
                    _surfaceManager.ValidateNext(seedEvent);
                }
                catch (Exception error) when (error is InvalidOperationException or System.Text.Json.JsonException)
                {
                    throw new ArgumentException($"invalid seed event at index {index}: {error.Message}");
                }
                Commit(seedEvent);
            }
        }
        // 窗口会话的尾窗已是"历史", 新的自有事件从总数之后开始。
        FirstLiveSeq = TotalCount;
        Header = header is null
            ? new SessionHeader
            {
                Version = SessionHeader.SessionFormatVersion,
                Id = id,
                CreatedAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                IsSeeded = false,
            }
            : header;
        Header.Validate();
        if (Header.Id != id)
            throw new ArgumentException($"session header id \"{Header.Id}\" does not match session id \"{id}\"");
        if (Header.IsSeeded && seed is null && window is null)
            throw new ArgumentException("seeded session requires an explicit constructor seed");
        if (Header.IsSeeded && suppliedInheritedEventCount is null)
            throw new ArgumentException("seeded session requires an inherited event count");
        var inheritedEventCount = suppliedInheritedEventCount ?? 0;
        if (!Header.IsSeeded && inheritedEventCount != 0)
            throw new ArgumentException("unseeded session inherited event count must be 0");
        if (inheritedEventCount > TotalCount)
            throw new ArgumentException("session inherited event count exceeds its event log");
        InheritedEventCount = inheritedEventCount;
        // 镜像(远端会话的本地投影)不补这条收尾事件: 它会在宿主下一个序号上凭空多占一条,
        // 之后再收到宿主那条同号事件就被序号守卫当成错位丢掉。
        if (sealSeed
            && (seed is not null || window is not null)
            && (_count == 0 || _buffer[_count - 1].Type != SessionEventTypes.SessionEndSeed))
        {
            Append(new SessionEndSeedPayload());
        }
    }

    public static Session Create(SessionId id, IReadOnlyList<SessionEvent>? seed = null, SessionHeader? header = null, long? inheritedEventCount = null)
        => new(id, seed, header, inheritedEventCount);

    public static Session FromRestore(
        SessionId id, IReadOnlyList<SessionEvent> seed, SessionHeader header, long inheritedEventCount, bool sealSeed = true)
        => new(id, seed, header, inheritedEventCount, sealSeed: sealSeed);

    /** 窗口化恢复: 前缀按页读, 尾窗常驻。折叠范围是整条日志(见 ctor); 命中派生缓存时直接采用折叠结果。 */
    public static Session FromWindow(
        SessionId id,
        SessionWindow window,
        SessionHeader header,
        long inheritedEventCount,
        SurfaceFoldSnapshot? adoptedSurface = null,
        bool sealSeed = true,
        bool isMirror = false,
        bool deferOffloadSync = false)
        => new(id, null, header, inheritedEventCount, window, adoptedSurface, sealSeed, deferOffloadSync) { IsMirror = isMirror };

    internal static Session FromWindowWithOffloadSyncCallback(
        SessionId id,
        SessionWindow window,
        SessionHeader header,
        long inheritedEventCount,
        SurfaceFoldSnapshot? adoptedSurface,
        bool deferOffloadSync,
        Action? onOffloadSynced)
        => new(id, null, header, inheritedEventCount, window, adoptedSurface, true, deferOffloadSync, onOffloadSynced);

    /**
     * 表面折叠的派生缓存快照: 折叠已经跟上日志末尾时才有意义(否则存下来的是半截状态)。
     * LogLength 由持久化层在落盘时填(只有它知道文件长度)。
     */
    public SurfaceFoldSnapshot? FoldSnapshot()
    {
        // Catch up outside _writeGate; if concurrent writes advance _snapshot.Total before locking, return null instead of pairing stale nodes with newer headers.
        if (_surfaceManager.FoldedThrough < 0)
            return null;
        _ = _surfaceManager.Nodes;

        lock (_writeGate)
        {
            var total = Volatile.Read(ref _snapshot).Total;
            if (_surfaceManager.FoldedThrough < 0
                || _surfaceManager.FoldedThrough + 1 < _residentFrom
                || _surfaceManager.FoldedThrough + 1 < total)
            {
                return null;
            }
            var (nodes, foldedThrough, generation, offloadedImages, offloadTracked) = _surfaceManager.TakeFoldSnapshot();
            var folded = foldedThrough + 1;
            if (folded <= 0 || folded < total)
                return null;
            var canSaveToolHistory = _toolHistorySynced && _toolHistoryFold.LastEventSeq < folded;
            return new SurfaceFoldSnapshot(
                nodes,
                0,
                folded,
                generation,
                Volatile.Read(ref _headerFold),
                Volatile.Read(ref _contextFold),
                canSaveToolHistory ? _toolHistoryFold.Snapshot() : null,
                canSaveToolHistory ? _toolHistoryFold.LastEventSeq : null,
                offloadedImages,
                OffloadTracked: offloadTracked)
            {
                MetaCache = new(_metaCache),
            };
        }
    }

    /**
     * 折叠进度跨过一个**回合结束**之后才值得写一次检查点。
     *
     * 检查点的单位是"完整的回合", 不是"多少条事件": 回合结束是一个一致的投影点, 从这里接着折不会折出半个工具调用;
     * 代价按回合摊, 崩溃时最多重折当前回合。折到哪儿就写到哪儿: 快照自带"折到第几条", 读回来从那里接着折。
     */
    public SurfaceFoldSnapshot? FoldSnapshotIfDue()
    {
        long checkpointSeq;
        lock (_writeGate)
        {
            if (_surfaceManager.FoldedThrough <= _checkpointSeq)
                return null;
            checkpointSeq = _checkpointSeq;
        }
        if (LastResidentEventWhere(static sessionEvent => sessionEvent.Type == SessionEventTypes.TurnEnd && sessionEvent.Data is TurnEndPayload) is not { } turnEnd
            || turnEnd.Seq <= checkpointSeq)
        {
            return null;
        }
        if (FoldSnapshot() is not { } snapshot)
            return null;
        lock (_writeGate)
            _checkpointSeq = Math.Max(_checkpointSeq, turnEnd.Seq);
        return snapshot;
    }

    /** 收尾时补写一次: 把最后一个不满回合的尾巴也盖上。 */
    public SurfaceFoldSnapshot? FoldSnapshotOnClose() => FoldSnapshot();

    /**
     * 立刻把表面折到日志末尾, 折完返回 true。
     *
     * 加载路径本身**从不主动折**(打开会话不该付这一遍); 需要写检查点的人在这里显式付一次,
     * 换来的是下一次冷启动只读尾窗。折不完(或日志为空)时返回 false, 调用方不要写检查点 ——
     * 半截的检查点会让下次窗口化打开少一截历史。
     */
    public bool FoldToEnd()
    {
        _ = _surfaceManager.Nodes;
        return TotalCount > 0 && _surfaceManager.FoldedThrough + 1 == TotalCount;
    }

    /** 完整性不变量: 表面必须已折到日志末尾。测试与基准用它证明"没有少一截"。 */
    public void AssertFullyFolded()
    {
        _ = _surfaceManager.Nodes;
        if (_surfaceManager.FoldedThrough + 1 != TotalCount)
            throw new InvalidOperationException(
                $"surface folded through {_surfaceManager.FoldedThrough} but the session holds {TotalCount} event(s)");
    }

    /** 总事件数(尾窗之前的那些不在内存里)。 */
    private long TotalCount => _residentFrom + _count;

    public SessionEvent? EventAt(long seq)
    {
        var snapshot = Volatile.Read(ref _snapshot);
        return seq >= 0 && seq < snapshot.Total ? snapshot.EventAt(seq) : null;
    }

    /**
     * 从最新一条往前找第一个满足条件的事件, 找到即停; 只看常驻区间, 找不到返回 null。
     *
     * 窗口会话里 ResidentFrom 之前的事件要按页从日志读回来(一页 4096 条, 常常还是 1 帧 1 条),
     * "往前扫到 seq 0"这种取值在窗口化打开之后就等于把整份日志重新读一遍。
     * 恢复路径上按"最后一条用户活动/最后一次策略/最后一个回合"取值的调用方一律走这里。
     */
    public SessionEvent? LastResidentEventWhere(Func<SessionEvent, bool> predicate)
        => LastEventWhere(_residentFrom, predicate);

    /**
     * 只看**本会话自己的**事件: 前 InheritedEventCount 条是从别的会话继承来的(fork / 续接的种子)。
     *
     * 属于会话身份的判断(例如"这个会话里被总是允许过的工具")不能用继承来的历史 —— 否则 fork 一份会话就顺带
     * 继承了父会话的授权; 而同一会话的恢复要认得自己此前的授权, 因此下界是 InheritedEventCount 而不是 FirstLiveSeq。
     * 仍然只看常驻尾窗: 授权落在尾窗之外就再问一次, 方向是更保守而不是更松。
     */
    public SessionEvent? LastOwnEventWhere(Func<SessionEvent, bool> predicate)
        => LastEventWhere(Math.Max(_residentFrom, InheritedEventCount), predicate);

    private SessionEvent? LastEventWhere(long fromSeq, Func<SessionEvent, bool> predicate)
    {
        var snapshot = Volatile.Read(ref _snapshot);
        for (var seq = snapshot.Total - 1; seq >= fromSeq; seq -= 1)
        {
            if (snapshot.EventAt(seq) is { } sessionEvent && predicate(sessionEvent))
                return sessionEvent;
        }
        return null;
    }

    public IReadOnlyList<SessionEvent> SnapshotEvents(long fromSeq = 0, long? toSeqExclusive = null)
    {
        var snapshot = Volatile.Read(ref _snapshot);
        var to = toSeqExclusive ?? snapshot.Total;
        if (fromSeq == 0 && to == snapshot.Total)
            return snapshot;
        if (fromSeq < 0 || to > snapshot.Total || fromSeq > to)
            throw new ArgumentOutOfRangeException(
                nameof(fromSeq),
                $"invalid snapshot range [{fromSeq}, {to}) for {snapshot.Total} events");
        return snapshot.Slice((int)fromSeq, (int)to);
    }

    /**
     * 常驻尾窗的事件视图: [ResidentFrom, Seq), 不触发前缀缺页读。
     *
     * 只需要"最后一条/尾部一段"的调用方(取最后一条事件、折叠最后发布的摘要、截取尾部文本)用它,
     * 而不是 SnapshotEvents() —— 后者在窗口会话里会一页一页把整份日志读回来。
     */
    public IReadOnlyList<SessionEvent> ResidentEvents()
        => _residentFrom == 0 ? SnapshotEvents() : SnapshotEvents(_residentFrom);

    public IReadOnlyList<SessionEvent> OwnEvents() => SnapshotEvents(InheritedEventCount);

    public long Seq => Volatile.Read(ref _snapshot).Total;


    /**
     * 回退到 targetSeq 之前: **只追加**一条 `session/revert`, 不缩短日志(阶段 4a)。
     *
     * 撤销从不物理截断: 正在读旧区间的读者不会因为文件变短而看到不一致的视图,
     * 派生缓存(日志长度/条数只增)也继续有效。表面上被收掉的那一段由这条事件自己描述
     * (SourceEventSeqs + 覆盖同一区间的 SurfaceOp), 任何读者折到它都会得到同一个结果。
     *
     * 只允许回退本会话自有区间(forks 的种子前缀不可回退); 越界返回 null。
     */
    public SessionEvent? Revert(long targetSeq, string? reason = null)
    {
        if (targetSeq < InheritedEventCount || targetSeq > TotalCount)
            return null;
        var payload = new SessionRevertPayload(targetSeq, reason);
        var nodes = _surfaceManager.Nodes;
        var shadowed = nodes.Where(node => node >= targetSeq).ToList();
        var appended = shadowed.Count == 0
            ? Append(payload)
            : Append(payload, new SurfaceOp.Replace(shadowed[0], shadowed[^1]), shadowed);
        NotifySafe(Reverted, targetSeq);
        return appended;
    }

    /**
     * 这个序号是否已被某条回退事件收掉。
     * 回退只追加, 所以"当前会话包含什么"不能再靠"日志里有什么"判断 —— 从日志扫描派生状态的代码(收件箱、
     * 时间线、交付物)必须同时问一句这里。
     */
    public bool IsReverted(long seq)
    {
        lock (_writeGate)
        {
            foreach (var (from, to) in _reverted)
            {
                if (seq >= from && seq <= to)
                    return true;
            }
            return false;
        }
    }

    /** 已被回退的日志区间(闭区间), 按日志顺序。 */
    public IReadOnlyList<(long From, long To)> RevertedRanges
    {
        get
        {
            lock (_writeGate)
                return [.. _reverted];
        }
    }

    /**
     * 接上发号凭证(由持久化接线在创建/接管写句柄时调用)。
     *
     * 接上之后的第一次追加会先向凭证要号: 日志上多出来的事件(别的宿主写进来的)先按日志读回来,
     * 自己的号被别人的票覆盖过则整段重编号 —— 号永远以日志为准, 内存里的计数只是它的影子。
     */
    public void AttachSequencer(ISessionSequencer? sequencer)
    {
        lock (_writeGate)
        {
            sequencer?.SyncMinNextSeq(TotalCount);
            _sequencer = sequencer;
            _durableCount = TotalCount;
        }
    }


    /**
     * 把内存对齐到凭证给出的下一个号。
     *
     * - 号在内存之后: 那一段是别的宿主写的, 按日志读回来折进表面(少折等于让模型丢上下文);
     * - 号在内存之前: 我们的票被别人接管过, 已发号未落盘的那一段按新起点整段重编号。
     */
    private void ApplySequencerLocked(long next)
    {
        if (next > TotalCount)
        {
            foreach (var sessionEvent in _sequencer!.ReadRange(TotalCount, next))
            {
                if (sessionEvent.Seq != TotalCount)
                    continue;
                _surfaceManager.ValidateNext(sessionEvent);
                Commit(sessionEvent);
            }
            _durableCount = Math.Max(_durableCount, TotalCount);
            return;
        }
        if (next < TotalCount && next >= (_sequencer?.DurableCount ?? _durableCount))
            RebaseUnsaved(next);
    }

    /**
     * 号被别的写者接管: 把未落盘的那一段按日志真实条数重新编号, 并返回重编号后的这一段。
     *
     * 已广播出去的号只能整体平移并广播这次平移(见 SessionRenumberNotification): 客户端的卡片按新号对齐,
     * 不这么做就等于让界面拿着一套日志里不存在的号。
     */
    public IReadOnlyList<SessionEvent> RebaseUnsaved(long newStart)
    {
        List<SessionEvent> rebased = [];
        long delta;
        long fromSeq;
        lock (_writeGate)
        {
            fromSeq = Math.Clamp(_sequencer?.DurableCount ?? _durableCount, 0, TotalCount);
            if (fromSeq < _residentFrom)
            {
                // 窗口会话的前缀不在内存里: 在这里重编号等于凭空改写别人的历史, 交给调用方报错。
                return [];
            }
            // 先把未落盘的那一段摘出来(它们要换号), 再把内存缩短到已落盘处。
            var unsaved = new List<SessionEvent>();
            for (var offset = (int)(fromSeq - _residentFrom); offset < _count; offset += 1)
                unsaved.Add(_buffer[offset]);
            TruncateMemoryLocked(fromSeq);
            // 别人占了我们要用的号: 那几条按日志读回来当成历史, 否则内存会在中间缺一块。
            if (newStart > fromSeq && _sequencer is { } sequencer)
            {
                foreach (var sessionEvent in sequencer.ReadRange(fromSeq, newStart))
                {
                    if (sessionEvent.Seq != TotalCount)
                        continue;
                    _surfaceManager.ValidateNext(sessionEvent);
                    Commit(sessionEvent);
                }
            }
            delta = TotalCount - fromSeq;
            // 我们这一段整体平移到 TotalCount 之后, 一条都不丢。
            foreach (var stale in unsaved)
            {
                var shifted = ShiftEvent(stale, delta, fromSeq);
                _surfaceManager.ValidateNext(shifted);
                Commit(shifted);
                rebased.Add(shifted);
            }
        }
        if (rebased.Count > 0 && delta != 0)
            PublishRenumber(fromSeq, delta);
        return rebased;
    }

    /** 把内存缩短到 keep 条并重建表面/聚合(重编号与参考实现共用)。 */
    private void TruncateMemoryLocked(long keep)
    {
        _count = (int)(keep - _residentFrom);
        _pages?.InvalidateFrom(keep);
        Volatile.Write(ref _snapshot, new SessionLog(_buffer, _count, _residentFrom, _pages));
        _surfaceManager = new Surface.Manager(() => Volatile.Read(ref _snapshot), 0, seq => _pages?.Get(seq), _residentFrom, clearUnavailableGap: seq => _pages?.ClearUnavailable(seq));
        // 新建的管理器什么都不知道: 已落盘的那一段要按新号重新折一遍。
        _surfaceManager.Refold(seq => Volatile.Read(ref _snapshot).EventAt(seq), 0, keep);
        _headerFold = null;
        _contextFold = null;
        _workingDirectoryFold = null;
        _toolHistoryFold.Reset();
        _adoptedToolHistoryThrough = 0;
        _toolHistorySynced = _residentFrom == 0;
        _reverted.Clear();
        for (var index = 0; index < _count; index += 1)
            FoldAggregates(_buffer[index]);
        _derived = [];
        _derivedNodes = 0;
        _derivedGeneration = -1;
    }

    private void PublishRenumber(long fromSeq, long delta)
    {
        var subscribers = Renumbered;
        if (subscribers is null)
            return;
        foreach (var subscriber in subscribers.GetInvocationList())
        {
            if (subscriber is not Action<Session, long, long> action)
                continue;
            try
            {
                action(this, fromSeq, delta);
            }
            catch
            {
                // Observer failures are contained and never unmake a renumbered session.
            }
        }
    }

    /** 重编号: 序号整体平移, 指向这段之后的来源清单一起平移, 指向更早事件的保持不变。 */
    private static SessionEvent ShiftEvent(SessionEvent source, long delta, long firstUnsaved)
    {
        var sources = source.SourceEventSeqs is { } raw
            ? raw.Select(seq => seq >= firstUnsaved ? seq + delta : seq).ToList()
            : null;
        var data = source.Type == SessionEventTypes.ImageOffload && source.Data is ImageOffloadPayload offload
            ? new ImageOffloadPayload([.. offload.Targets.Select(target => target with
            {
                Seq = target.Seq >= firstUnsaved ? target.Seq + delta : target.Seq,
            })])
            : source.Data;
        return new SessionEvent
        {
            Type = source.Type,
            Seq = source.Seq + delta,
            Time = source.Time,
            Data = data,
            Ignorable = source.Ignorable,
            SurfaceOp = source.SurfaceOp,
            SourceEventSeqs = sources,
        };
    }

    public SessionEvent Append(SessionEventPayload payload, SurfaceOp? surfaceOp = null, IReadOnlyList<long>? sourceEventSeqs = null)
    {
        SessionEvent sessionEvent;
        var shouldDrain = false;
        lock (_writeGate)
        {
            // 号必须在创建事件之前定下来: 广播早于落盘, 而广播出去的号不能事后改。
            if (_sequencer is { } sequencer)
                ApplySequencerLocked(sequencer.NextSeq());
            sessionEvent = new SessionEvent
            {
                Type = payload.Type,
                Seq = TotalCount,
                Time = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                Data = payload,
                Ignorable = SessionEventCodec.IsIgnorable(payload.Type),
                SurfaceOp = surfaceOp,
                SourceEventSeqs = sourceEventSeqs,
            };
            _surfaceManager.ValidateNext(sessionEvent);
            Commit(sessionEvent);
            _pendingAppended.Enqueue(sessionEvent);
            if (!_drainingAppended)
            {
                _drainingAppended = true;
                shouldDrain = true;
            }
        }
        if (shouldDrain)
            DrainAppended();
        return sessionEvent;
    }

    private void DrainAppended()
    {
        var completed = false;
        try
        {
            while (true)
            {
                SessionEvent next;
                Action<Session, SessionEvent>? subscribers;
                lock (_writeGate)
                {
                    if (!_pendingAppended.TryDequeue(out next!))
                    {
                        _drainingAppended = false;
                        completed = true;
                        break;
                    }
                    subscribers = Appended;
                }
                NotifySafe(subscribers, next);
            }
        }
        finally
        {
            if (!completed)
            {
                lock (_writeGate)
                    _drainingAppended = false;
            }
        }
    }

    /**
     * 表面节点与替换代数的一致快照: 追加与替换都在写锁里发生, 因此这份快照不会被"追加到一半"读到。
     *
     * 任何按顺序扫一遍表面的判断(工具配对余额、计量、选区)都必须基于它, 否则读到的是错位的序号序列 ——
     * 现场故障就是压缩报 `tool/result ... has no matching tool-call (corrupt surface)`, 而日志其实配平。
     */
    public SurfaceSnapshot TakeSurfaceSnapshot()
    {
        lock (_writeGate)
            return new SurfaceSnapshot([.. _surfaceManager.Nodes], _surfaceManager.ReplaceGeneration);
    }

    public event Action<Session, AgentId>? AgentAssigned;

    public void AssignAgent(AgentId agentId)
    {
        if (Header.AgentId == agentId)
            return;
        Header = Header with { AgentId = agentId };
        NotifySafe(AgentAssigned, agentId);
    }

    public void Rename(string title)
    {
        Header = Header with { Title = title };
        NotifySafe(Renamed, Header);
    }

    private void NotifySafe<T>(Action<Session, T>? subscribers, T payload)
    {
        if (subscribers is null)
            return;
        foreach (var subscriber in subscribers.GetInvocationList())
        {
            if (subscriber is not Action<Session, T> action)
                continue;
            try
            {
                action(this, payload);
            }
            catch
            {
                // Observer failures are contained and never unmake a committed session mutation.
            }
        }
    }

    public EpochHeader? RequestHeader() => Volatile.Read(ref _headerFold);

    /**
     * 补回折叠时的请求头/请求上下文(旧检查点里没有这两项时由调用方从日志里找回来)。
     *
     * 只填当前为空的那一半: 快照里已有的不能被更旧的日志值覆盖。
     */
    public void AdoptFoldMeta(EpochHeader? header, RequestContextPayload? context)
    {
        if (header is not null)
            Interlocked.CompareExchange(ref _headerFold, Core.RequestHeader.Canonicalize(header), null);
        if (context is not null)
            Interlocked.CompareExchange(ref _contextFold, context, null);
    }

    public RequestContextPayload? RequestContext() => Volatile.Read(ref _contextFold);

    public ToolHistory ToolHistory(bool additionOnly = false, bool retryPrefix = false)
    {
        lock (_writeGate)
        {
            if (_toolHistorySynced)
                return _toolHistoryFold.Snapshot(additionOnly);
        }

        lock (_toolHistoryLoadGate)
        {
            while (true)
            {
                BlockCache? pages;
                long residentFrom;
                long scanFrom;
                lock (_writeGate)
                {
                    if (_toolHistorySynced)
                        return _toolHistoryFold.Snapshot(additionOnly);
                    pages = _pages;
                    residentFrom = _residentFrom;
                    scanFrom = _adoptedToolHistoryThrough;
                }

                if (retryPrefix)
                    pages?.ClearFailedReads();
                // Prefix gap reads run outside _writeGate through BlockCache under _toolHistoryLoadGate so concurrent callers coalesce.
                var (prefixEvents, failed) = ReadPrefixToolEvents(pages, scanFrom, residentFrom);
                retryPrefix = false;
                lock (_writeGate)
                {
                    if (_toolHistorySynced)
                        return _toolHistoryFold.Snapshot(additionOnly);
                    if (!failed && _adoptedToolHistoryThrough != scanFrom)
                        continue;

                    var target = failed
                        ? scanFrom > 0 ? _toolHistoryFold.Clone() : new ToolHistoryFold()
                        : _toolHistoryFold;
                    if (!failed && scanFrom == 0)
                        target.Reset();
                    ApplyToolEventsLocked(target, prefixEvents, scanFrom, residentFrom);
                    if (!failed)
                        _toolHistorySynced = true;
                    return failed
                        ? target.Snapshot(additionOnly) with { IsComplete = false }
                        : target.Snapshot(additionOnly);
                }
            }
        }
    }

    private void ApplyToolEventsLocked(ToolHistoryFold target, List<SessionEvent> prefixEvents, long scanFrom, long residentFrom)
    {
        for (var i = 0; i < prefixEvents.Count; i++)
            target.Apply(prefixEvents[i]);
        var skipBefore = Math.Max(scanFrom, residentFrom);
        for (var i = 0; i < _count; i++)
        {
            var ev = _buffer[i];
            if (ev.Seq < skipBefore)
            {
                if (scanFrom > 0 && ev.Seq < scanFrom && ev.Type == SessionEventTypes.RequestHeader && ev.Data is RequestHeaderPayload header)
                    target.CacheHeader(ev.Seq, header);
                continue;
            }
            if (ev.Type is SessionEventTypes.RequestHeader or SessionEventTypes.DeveloperMessage)
                target.Apply(ev);
        }
    }

    private static (List<SessionEvent> Events, bool Failed) ReadPrefixToolEvents(BlockCache? pages, long scanFrom, long residentFrom)
    {
        var collected = new List<SessionEvent>();
        if (residentFrom <= scanFrom)
            return (collected, false);
        if (pages is null)
            return (collected, true);
        var seq = scanFrom;
        while (seq < residentFrom)
        {
            var (page, failed) = pages.ReadBlock(seq);
            if (failed || page is null || page.Length == 0 || page[0].Seq > seq || page[^1].Seq < seq)
                return (collected, true);
            var expected = page[0].Seq;
            for (var i = 0; i < page.Length; i++)
            {
                var ev = page[i];
                if (ev.Seq != expected++)
                    return (collected, true);
                if (ev.Seq >= seq && ev.Seq < residentFrom && ev.Type is SessionEventTypes.RequestHeader or SessionEventTypes.DeveloperMessage)
                    collected.Add(ev);
            }
            seq = page[^1].Seq + 1;
        }
        return (collected, false);
    }

    public Message? DeriveEventMessage(SessionEvent sessionEvent)
        => Surface.DeriveEventMessage(sessionEvent, _surfaceManager.OffloadedIndexesFor(sessionEvent));

    public IReadOnlyList<Message> DeriveMessages()
    {
        var nodes = _surfaceManager.Nodes;
        var generation = _surfaceManager.ReplaceGeneration;
        if (generation != _derivedGeneration)
        {
            _derived = [];
            _derivedNodes = 0;
            _derivedGeneration = generation;
        }
        var snapshot = Volatile.Read(ref _snapshot);
        for (var index = _derivedNodes; index < nodes.Count; index++)
        {
            // 节点落在前缀里且取不回来(缺页)时跳过这一条: 少一条消息比凭空造一条好。
            if (snapshot.EventAt(nodes[index]) is not { } sessionEvent)
                continue;
            var message = DeriveEventMessage(sessionEvent);
            if (message is not null)
                _derived.Add(message);
        }
        _derivedNodes = nodes.Count;
        return [.. _derived];
    }

    private void Commit(SessionEvent sessionEvent)
    {
        EnsureCapacity(_count + 1);
        _buffer[_count] = sessionEvent;
        _count++;
        FoldAggregates(sessionEvent);
        Volatile.Write(ref _snapshot, new SessionLog(_buffer, _count, _residentFrom, _pages));
    }

    /**
     * 折叠"从负载里能读出来的那几样派生状态": 请求头、请求上下文、工作目录、回退区间。
     *
     * **先按类型分派, 只有这四种才取负载**。负载是惰性的(打开时只解信封), 在这里无条件取一次
     * 等于把整份日志的百万个负载全物化回来 —— 而其余类型(安全决策审计占九成以上)对这里毫无用处。
     */
    private void FoldAggregates(SessionEvent sessionEvent)
    {
        switch (sessionEvent.Type)
        {
            case SessionEventTypes.RequestHeader:
                if (sessionEvent.Data is RequestHeaderPayload header)
                {
                    Volatile.Write(ref _headerFold, Core.RequestHeader.Canonicalize(header.Header));
                    if (_toolHistorySynced)
                    {
                        if (sessionEvent.Seq < _adoptedToolHistoryThrough)
                            _toolHistoryFold.CacheHeader(sessionEvent.Seq, header);
                        else
                            _toolHistoryFold.Apply(sessionEvent);
                    }
                }
                break;
            case SessionEventTypes.DeveloperMessage:
                if (_toolHistorySynced && sessionEvent.Seq >= _adoptedToolHistoryThrough)
                    _toolHistoryFold.Apply(sessionEvent);
                break;
            case SessionEventTypes.RequestContext:
                if (sessionEvent.Data is RequestContextPayload context)
                    Volatile.Write(ref _contextFold, context);
                break;
            case SessionEventTypes.WorkingDirectoryChange:
                if (sessionEvent.Data is WorkingDirectoryChangedPayload change)
                    Volatile.Write(ref _workingDirectoryFold, change.Cwd);
                break;
            // 回退区间与"会话里还剩什么"一起由日志派生: 重建折叠状态时(截断/载入)必须重算, 否则会漏掉或留住旧区间。
            case SessionEventTypes.SessionRevert:
                if (sessionEvent.Data is SessionRevertPayload revert)
                    _reverted.Add((revert.TargetSeq, sessionEvent.Seq));
                break;
        }
    }

    private void EnsureCapacity(int required)
    {
        if (required <= _buffer.Length)
            return;
        var capacity = _buffer.Length == 0 ? 16 : _buffer.Length;
        while (capacity < required)
            capacity *= 2;
        Array.Resize(ref _buffer, capacity);
    }

    /**
     * 前缀段的缓存: 一段有多长由**读的一方**决定 —— 它交回多少条就是多少条(日志的一帧、远端的一段)。
     *
     * 这里不设"一页多少条", 也不设"最多留几段": 顺序往前折的那一段用强引用钉住(否则同一段会被反复解压),
     * 其余用弱引用 —— 没人再要了就被回收, 下次再解一遍。缓存大小因此由真实使用决定。
     * 读不出来的那一段记成"不可得": 取它的事件得到 null(缺页), 不重试也不伪造。
     */
    internal sealed class BlockCache(SessionEventBlockReader reader)
    {
        private readonly Lock _gate = new();
        private long _reads;
        private long _distinct;
        /** 正向读到的最后一段(折叠从前往后走)与反向读到的最后一段: 各留一份, 其余读完即弃。 */
        private Entry? _forward;
        private Entry? _backward;
        private long? _failedReadSeq;

        public long Reads => Interlocked.Read(ref _reads);

        /** 真正读回来过多少段(reads 与它的比值就是重复解析的倍数)。 */
        public long DistinctBlocks => Interlocked.Read(ref _distinct);

        public SessionEvent? Get(long seq)
        {
            var (block, _) = LoadBlock(seq, cacheUnavailable: true);
            return block.Events is null ? null : At(block, seq);
        }

        /** Reads a whole block for prefix scanning, negative-caching failed block reads until invalidated or explicitly retried. */
        public (SessionEvent[]? Events, bool Failed) ReadBlock(long seq)
        {
            lock (_gate)
            {
                if (_failedReadSeq == seq)
                    return (null, true);
            }
            var (block, failed) = LoadBlock(seq, cacheUnavailable: false);
            if (failed || block.Events is null || block.Events.Length == 0)
            {
                lock (_gate)
                    _failedReadSeq = seq;
                return (null, true);
            }
            lock (_gate)
            {
                if (_failedReadSeq == seq)
                    _failedReadSeq = null;
            }
            return (block.Events, false);
        }

        public void ClearFailedReads()
        {
            lock (_gate)
                _failedReadSeq = null;
        }

        private (Block Block, bool Failed) LoadBlock(long seq, bool cacheUnavailable)
        {
            lock (_gate)
            {
                if (LocateLocked(seq) is { } entry)
                {
                    if (entry.Live is { } live)
                        return (new Block(entry.From, live), false);
                    if (cacheUnavailable && entry.Unavailable)
                        return (new Block(entry.From, null), true);
                }
            }

            Block block;
            var failed = false;
            try
            {
                var events = reader(seq);
                if (events.Count == 0)
                {
                    block = new Block(seq, null);
                    failed = !cacheUnavailable;
                }
                else
                {
                    var stored = new SessionEvent[events.Count];
                    var baseSeq = events[0].Seq;
                    var contiguous = true;
                    for (var index = 0; index < events.Count; index += 1)
                    {
                        var ev = events[index];
                        if (ev.Seq != baseSeq + index)
                            contiguous = false;
                        stored[index] = ev;
                    }
                    // Paging readers may skip a damaged prefix and start contiguously after seq for Get, whereas ReadBlock requires full coverage from seq.
                    if (!contiguous || stored[^1].Seq < seq || (!cacheUnavailable && baseSeq > seq))
                    {
                        block = new Block(seq, null);
                        failed = true;
                    }
                    else
                    {
                        block = new Block(baseSeq, stored);
                    }
                }
            }
            catch (Exception error) when (error is IOException or FormatException or InvalidOperationException)
            {
                block = new Block(seq, null);
                failed = true;
            }

            lock (_gate)
            {
                // 两个计数与入缓存同一步: 一次读要么算"读回了一段", 要么算"读不出来", 不会停在中间态。
                // 后台预取正在读的时候, 这里读到的比值必须是"上一次读完为止"的那个, 而不是差一次。
                Interlocked.Increment(ref _reads);
                if (block.Events is not null)
                {
                    Interlocked.Increment(ref _distinct);
                    StoreLocked(block);
                }
                else if (cacheUnavailable)
                {
                    StoreLocked(block);
                }
            }
            return (block, failed);
        }

        /**
         * 按方向只留最近读过的那一段: 缓存是读加速, 不是事实来源, 缺了就按帧重读。
         *
         * 两个方向各留一份是因为折叠从前往后走、翻页两头都能走: 正向那块给折叠续读, 反向那块给刚翻过的那一页。
         * 多留就等于把翻过的日志整段常驻在内存里 —— 那样翻一遍历史就把整份日志的解码结果留在了堆上。
         */
        private void StoreLocked(Block block)
        {
            var entry = block.Events is { } events
                ? new Entry(block.From, events.Length, events, false)
                : new Entry(block.From, 0, null, true);
            if (_forward is not { } forward || entry.From >= forward.From)
            {
                _backward = _forward;
                _forward = entry;
                return;
            }
            _backward = entry;
        }

        private Entry? LocateLocked(long seq)
        {
            if (_forward is { } forward && Covers(forward, seq))
                return forward;
            if (_backward is { } backward && Covers(backward, seq))
                return backward;
            return null;
        }

        private static bool Covers(Entry entry, long seq)
            => entry.Unavailable ? entry.From == seq : seq >= entry.From && seq < entry.From + entry.Count;

        public void ClearUnavailable(long seq)
        {
            lock (_gate)
            {
                if (_forward is { Unavailable: true } forward && forward.From == seq)
                    _forward = null;
                if (_backward is { Unavailable: true } backward && backward.From == seq)
                    _backward = null;
                if (_failedReadSeq == seq)
                    _failedReadSeq = null;
            }
        }

        public void InvalidateFrom(long seq)
        {
            lock (_gate)
            {
                if (_forward is { } forward && forward.From + forward.Count > seq)
                    _forward = null;
                if (_backward is { } backward && backward.From + backward.Count > seq)
                    _backward = null;
                if (_failedReadSeq >= seq)
                    _failedReadSeq = null;
            }
        }

        private readonly record struct Block(long From, SessionEvent[]? Events);

        private sealed record Entry(long From, int Count, SessionEvent[]? Events, bool Unavailable)
        {
            public SessionEvent[]? Live => Events;
        }

        private static SessionEvent? At(Block block, long seq)
        {
            if (block.Events is not { } events)
                return null;
            var offset = seq - block.From;
            return offset >= 0 && offset < events.Length ? events[offset] : null;
        }
    }
    // 单写者追加、发布不可变 (数组, 长度, 页) 视图: 读者取一次引用后无锁遍历, 元素先写、长度后发布, 故不会读到未写入的槽。
    internal sealed class SessionLog : IReadOnlyList<SessionEvent>
    {
        public static readonly SessionLog Empty = new([], 0, 0, null, 0, 0);

        private readonly SessionEvent[] _tail;
        private readonly int _tailCount;
        private readonly long _residentFrom;
        private readonly BlockCache? _pages;
        private readonly long _from;
        private readonly long _to;

        public SessionLog(SessionEvent[] tail, int tailCount, long residentFrom, BlockCache? pages)
            : this(tail, tailCount, residentFrom, pages, 0, residentFrom + tailCount)
        {
        }

        private SessionLog(SessionEvent[] tail, int tailCount, long residentFrom, BlockCache? pages, long from, long to)
        {
            _tail = tail;
            _tailCount = tailCount;
            _residentFrom = residentFrom;
            _pages = pages;
            _from = from;
            _to = to;
        }

        public int Count => (int)(_to - _from);

        /** 整个日志的事件总数(与视图范围无关)。 */
        public long Total => _residentFrom + _tailCount;

        public SessionEvent this[int index]
        {
            get
            {
                var seq = _from + index;
                return EventAt(seq) ?? throw new SessionEventUnavailableException(seq);
            }
        }

        public SessionEvent? EventAt(long seq)
        {
            if (seq < _residentFrom)
                return _pages?.Get(seq);
            var offset = seq - _residentFrom;
            return offset < _tailCount ? _tail[offset] : null;
        }

        public SessionLog Slice(int from, int to) => new(_tail, _tailCount, _residentFrom, _pages, _from + from, _from + to);

        public IEnumerator<SessionEvent> GetEnumerator()
        {
            for (var index = 0; index < Count; index++)
                yield return this[index];
        }

        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
    }
}
