using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Dsh.Llm;

namespace Dsh.Core;

public enum SessionAccess
{
    Read,
    Write,
}

public sealed record SessionPersistenceSnapshot
{
    public required SessionHeader Header { get; init; }
    public required string Revision { get; init; }
    public long? EventCount { get; init; }
    public long? SizeBytes { get; init; }
    public long InheritedEventCount { get; init; }
}

/** 一条进全文索引的正文: 事件序号、类型与已经拼好的正文文本。 */
public sealed record SessionTextEntry(long Seq, string Type, string Text);

/**
 * 一份日志里"带正文的事件"的扫描结果(全文索引专用): 只含消息与工具结果, 流式 chunk 不进。
 * TotalEvents 是日志里的事件总条数(含被跳过的那些), 索引用它记住"已经扫到哪一条"。
 */
public sealed record SessionTextScan(IReadOnlyList<SessionTextEntry> Entries, long TotalEvents);

/**
 * 发号凭证的读侧: 会话在**创建事件之前**向它要一个序号, 事件一起床就带最终号。
 *
 * 号必须先定再广播, 而广播又必须早于落盘, 所以"从哪个号开始"不能靠各自内存里的计数 ——
 * 那正是两个宿主把同一段序号写进同一份日志的来源。实现方(JSONL 后端)用一张写票把
 * "此刻由谁发号、下一个号是几"记在日志旁边, 起点一律以日志真实条数为准。
 */
public interface ISessionSequencer
{
    /** 领票并返回下一个可用序号; 别人正持着票时抛可重试的异常(这一次先别写, 下次再试)。 */
    long NextSeq();

    /** 读回日志上 [from, to) 的事件: 别的写者写进去的那一段, 用于把内存对齐到磁盘。 */
    IReadOnlyList<SessionEvent> ReadRange(long from, long to);

    /** 已经落盘的事件条数(不含还在缓冲里的): 重编号只能从它之后开始, 否则会把已写的号改掉。 */
    long DurableCount { get; }

    /** Sync the minimum sequence floor before issuing new numbers so already-committed in-memory events cannot lag. */
    void SyncMinNextSeq(long minNextSeq) { }
}

public interface ISessionHandle : IDisposable
{
    SessionId Id { get; }
    SessionHeader Header { get; }
    long InheritedEventCount { get; }
    SessionAccess Access { get; }
    /** 日志里的事件总数: 写句柄取自游标, 读句柄取自已解析缓冲(必要时才整份读)。 */
    long Count { get; }
    IReadOnlyList<SessionEvent> Read(long offset = 0, long? length = null);
    void Append(IReadOnlyList<SessionEvent> events);
    /**
     * 会话里"从某个绝对序号起"的全部事件: 落盘落后于内存时靠它把缺的那一段整段补写进去。
     *
     * 由持久化接线在创建句柄时设置。没设置时, 写句柄只能用磁盘条数给自己对账, 补不出内存里的事件。
     */
    Func<long, IReadOnlyList<SessionEvent>>? TailSource { get; set; }

    /**
     * 号被别的写者接管时调用: 参数是日志真实条数, 返回**按这个起点重编号之后**的未落盘事件。
     * 会话在实现里平移内存(并发出重编号通知), 句柄据此改号重写, 一条事件都不丢。
     */
    Func<long, IReadOnlyList<SessionEvent>>? RebaseSource { get; set; }

    /** 发号凭证: 写句柄才有; 只读句柄与会话内存里的序号是唯一事实时返回 null。 */
    ISessionSequencer? Sequencer => null;
    void Flush();
    void Close();
}
public interface ISessionPersistence
{
    public const string ServiceName = "sessionPersistence";

    ISessionHandle Create(SessionHeader header, long? inheritedEventCount = null);
    ISessionHandle Open(SessionId id, SessionAccess access);
    SessionPersistenceSnapshot? Stat(SessionId id);
    IReadOnlyList<SessionPersistenceSnapshot> List();

    /**
     * 日志里**已经落盘**的事件条数(不存在的会话为 0)。
     *
     * 落盘与内存的唯一对账依据: 写句柄的游标可能因为"上一批没写成功"而带着未落盘的事件,
     * 只有磁盘上的条数才能说明这一批该从哪条序号开始写。
     */
    long StoredEventCount(SessionId id);

    void Rename(SessionId id, string title);
    void AssignAgent(SessionId id, AgentId agentId) { }
    void Delete(SessionId id);
    event Action<SessionId>? Deleted;

    /**
 * 窗口化打开: 常驻最后一帧, 更早的按帧重读。
 * 不支持的实现(以及结构不可信的后端判断)返回 null, 调用方退回 Open + Read。
 */
    SessionWindow? TryOpenWindow(SessionId id) => null;

    /**
     * 按帧索引取一段**日志字节**: 头帧 + 覆盖 [fromEvent, fromEvent + maxEvents) 的帧, 不解压。
     *
     * 把历史交给别的进程时这是成本下界 —— 交出去的就是磁盘上那几帧, 由接收方自己解析。
     * 不支持的后端返回 null, 调用方退回事件快照。
     */
    SessionLogSlice? TryReadLogSlice(SessionId id, long fromEvent, int maxEvents) => null;

    /**
     * 按**字节区间**取一段日志: 起点吸附到覆盖 fromByte 的那一帧起点, 装到 maxBytes 为止; maxBytes <= 0 表示到末尾。
     *
     * 与 TryReadLogSlice 是同一批帧的两个坐标: 那边按事件序号找, 这边按日志字节偏移找。按字节找的好处是
     * 定界的量(总字节数 / 并行度)由客户端当场算, 不需要预先知道"多少条算一页"。
     * 不支持的后端返回 null, 调用方退回按事件取。
     */
    SessionLogChunk? TryReadLogChunk(SessionId id, long fromByte, int maxBytes) => null;

    /**
     * 覆盖 fromEvent 的那一帧的结束序号(不含): 事件快照没给条数上限时按它分页。
     *
     * 分页量沿用日志自己的帧分段, 没有另外的页大小常量。fromEvent 已超出已落盘事件
     * (还在写盘批量里的尾巴)或后端没有帧视图时返回 null: 那一小段由调用方整段交出。
     */
    long? SnapshotPageEnd(SessionId id, long fromEvent) => null;

    /**
     * 只扫带正文的事件(全文索引专用): 返回 [fromSeq, toSeqExclusive) 里的正文行与日志里的事件总条数。
     *
     * 流式 chunk 占一份日志的九成以上, 为正文把整份日志解成事件要多花几十秒; 这里只看记录前缀,
     * 非正文记录整条跳过, 正文当场解成待索引的行(不留下事件对象与明文切片)。
     * 不支持快速路径的后端返回 null, 调用方退回 Open + Read。
     */
    SessionTextScan? ScanTextEvents(SessionId id, long fromSeq, long? toSeqExclusive = null,
        CancellationToken cancellationToken = default) => null;

    /**
     * 这份会话的日志帧是不是还按写盘预算切着(不是"一事件一帧"的老写法)。
     *
     * 只看帧索引与帧头, 不解压: 后台据此决定要不要重写, 于是"要不要合并"由文件自己回答 —
     * 合并过的会话下次打开直接就是 false, 不会每开一次就重写一遍。
     */
    bool NeedsReframe(SessionId id) => false;

    /**
     * 按写盘预算把日志重写一次(只重组帧边界, 事件与头行不变), 返回是否真的重写了。
     *
     * 与 NeedsReframe 成对使用: 老日志合并之后文件本身就换了布局, 不再需要第二次。
     */
    bool TryReframeStoredLog(SessionId id) => false;

    /**
     * 派生缓存: 上次算出来的表面折叠结果, 只要日志没变短、事件没变少就能接着用。
     * 不支持的后端返回 null, 调用方照旧把日志折一遍。
     */
    SurfaceFoldSnapshot? TryLoadSurfaceFold(SessionId id) => null;

    /** 存下表面折叠结果(派生缓存); 不支持的后端什么也不做。 */
    void SaveSurfaceFold(SessionId id, SurfaceFoldSnapshot fold)
    {
    }

    /** Persists a background backfill checkpoint without regressing folded event count or completed metadata. */
    bool TrySaveBackfillSurfaceFold(SessionId id, SurfaceFoldSnapshot fold)
    {
        if (TryLoadSurfaceFold(id) is { } current)
        {
            if (current.TotalEvents > fold.TotalEvents)
                return false;
            if (current.TotalEvents == fold.TotalEvents)
            {
                var merged = fold.MergeBackfillWith(current);
                if (!merged.BackfillEquivalentTo(current))
                    SaveSurfaceFold(id, merged);
                return true;
            }
        }
        SaveSurfaceFold(id, fold);
        return true;
    }

    /** 日志变短(回退/修复)时作废派生缓存。 */
    void DropSurfaceFold(SessionId id)
    {
    }
}

/**
 * 一段日志字节: 头帧 + 覆盖 [FromSeq, FromSeq + EventCount) 的事件帧, 原样字节。
 *
 * FromSeq 是**覆盖请求起点的那一帧**的首序号, 可能早于请求的起点(帧边界只落在行边界上, 不许劈行);
 * 接收方按序号裁剪即可。序号是绝对的, 起点不是 0 时也照原样编号, 才能与实时流接上。
 *
 * ContentHash 是整段字节的 SHA-256: 切片不可变, 于是它能当内容标识 —— 接收方校验、跨节点去重/缓存都靠它。
 */
public sealed record SessionLogSlice(
    byte[] Bytes,
    SessionHeader Header,
    long FromSeq,
    int EventCount,
    long TotalEventCount,
    string ContentHash)
{
    /** 这段字节的内容标识(SHA-256 十六进制)。 */
    public static string HashOf(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes));
}

/**
 * 一段**按字节区间**取的日志: 头帧 + 从覆盖 FromByte 的那一帧起的连续帧, 原样字节。
 *
 * FromByte 是这段字节在日志里的真实起点(请求落在帧中间时它小于请求值), NextByte 是它的结束偏移;
 * 相邻两段因此可能重叠几个字节, 接收方按 FromSeq 去重, 不按字节偏移去重。
 * TotalBytes 是整份日志的字节数, 客户端据此把整段切成若干段并发取。
 */
public sealed record SessionLogChunk(
    byte[] Bytes,
    SessionHeader Header,
    long FromByte,
    long NextByte,
    long TotalBytes,
    long FromSeq,
    int EventCount,
    long TotalEventCount,
    string ContentHash);

/**
 * 表面折叠结果的快照(折叠检查点): 表面是**派生状态**, 折一遍要读整条日志,
 * 而它只有几百到几千个序号。存下来之后, 恢复会话不必再折前缀。
 *
 * Nodes 是表面节点的绝对序号, 递增; LogLength/TotalEvents 是写入时的日志长度与事件总数,
 * 加载时两者都要与当前日志对得上(日志只追加, 长度不会变小; 回退/修复会变小 → 缓存作废)。
 *
 * Header/Context 是 `request/header` 与 `request/context` 的折叠值: 尾窗里常常没有这两条
 * (最近一次请求可能在窗口之外), 带在检查点里就不必为了它们把整份前缀扫一遍。
 */
public sealed record SurfaceFoldSnapshot(
    IReadOnlyList<long> Nodes,
    long LogLength,
    long TotalEvents,
    int ReplaceGeneration,
    EpochHeader? RequestHeader = null,
    RequestContextPayload? RequestContext = null,
    ToolHistory? ToolHistory = null,
    long? ToolHistoryLastSeq = null,
    IReadOnlyList<ImageOffloadTarget>? OffloadedImages = null,
    bool OffloadTracked = true)
{
    /** 快照只对"日志没变短、事件没变少"的日志有效。 */
    public bool Fits(long logLength, long totalEvents)
        => LogLength <= logLength && TotalEvents <= totalEvents && Nodes.Count <= TotalEvents;

    /**
     * 把检查点裁到**已落盘**的那一段: 恢复出来的会话常带着还没落盘的内存事件(合成收尾、`session/end-seed`),
     * 照原样写下去, 节点与条数就会指向日志之外。
     *
     * 三个写入方(两个后端 + 恢复路径)都要这一步, 裁法必须一致, 否则同一份检查点在两个后端之间对不上。
     * 裁掉了东西还一个节点不剩时返回 null: 那些节点的落盘覆盖不到, 写下去等于谎报折叠结果。
     * 什么都没裁(整段折叠都在日志里)时**允许空节点**: "折到第 N 条、表面为空"本身就是要记的状态 ——
     * 整条历史被 `rewind` 撤销到起点的会话就是这样, 记下来下次打开才不必把前缀重折一遍。
     */
    public SurfaceFoldSnapshot? ClipTo(long durableEvents)
    {
        var totalEvents = Math.Min(TotalEvents, durableEvents);
        if (totalEvents <= 0)
            return null;
        var nodes = Nodes.Where(seq => seq < totalEvents).ToList();
        if (nodes.Count == 0 && totalEvents < TotalEvents)
            return null;
        var keepToolHistory = ToolHistory is not null
            && (totalEvents >= TotalEvents || (ToolHistoryLastSeq is { } lastSeq && lastSeq < totalEvents));
        var offloaded = OffloadedImages?.Where(target =>
            target is not null
            && target.ImageIndexes is not null
            && target.Seq < totalEvents
            && (target.SourceSeq is { } sourceSeq ? sourceSeq < totalEvents : totalEvents >= TotalEvents)).ToList();
        return this with
        {
            Nodes = nodes,
            TotalEvents = totalEvents,
            ToolHistory = keepToolHistory ? ToolHistory : null,
            ToolHistoryLastSeq = keepToolHistory ? ToolHistoryLastSeq : null,
            OffloadedImages = offloaded is { Count: > 0 } ? offloaded : null,
            MetaCache = keepToolHistory ? MetaCache : default,
        };
    }

    /** Merges completed backfill metadata from an existing same-length checkpoint so concurrent saves never regress. */
    internal SurfaceFoldSnapshot MergeBackfillWith(SurfaceFoldSnapshot existing)
    {
        if (existing.TotalEvents != TotalEvents)
            return existing.TotalEvents > TotalEvents ? existing : this;
        var (toolHistory, toolHistoryLastSeq) = MergeToolHistory(existing, this);
        return this with
        {
            Nodes = Nodes.Count >= existing.Nodes.Count ? Nodes : existing.Nodes,
            LogLength = Math.Max(existing.LogLength, LogLength),
            ReplaceGeneration = Math.Max(existing.ReplaceGeneration, ReplaceGeneration),
            RequestHeader = RequestHeader ?? existing.RequestHeader,
            RequestContext = RequestContext ?? existing.RequestContext,
            ToolHistory = toolHistory,
            ToolHistoryLastSeq = toolHistoryLastSeq,
            OffloadedImages = MergeOffloadedImages(existing.OffloadedImages, OffloadedImages, TotalEvents),
            OffloadTracked = existing.OffloadTracked || OffloadTracked,
            MetaCache = default,
        };
    }

    internal bool BackfillEquivalentTo(SurfaceFoldSnapshot other)
        => TotalEvents == other.TotalEvents
            && ReplaceGeneration == other.ReplaceGeneration
            && OffloadTracked == other.OffloadTracked
            && ToolHistoryLastSeq == other.ToolHistoryLastSeq
            && Nodes.SequenceEqual(other.Nodes)
            && Equals(RequestContext, other.RequestContext)
            && SurfaceFoldMetaCache.HeaderMatches(RequestHeader, other.RequestHeader)
            && SurfaceFoldMetaCache.HistoryMatches(ToolHistory, other.ToolHistory)
            && SurfaceFoldMetaCache.OffloadedMatches(OffloadedImages, other.OffloadedImages);

    private static (ToolHistory? History, long? LastSeq) MergeToolHistory(
        SurfaceFoldSnapshot existing,
        SurfaceFoldSnapshot incoming)
    {
        if (incoming.ToolHistory is null)
            return existing.ToolHistory is not null ? (existing.ToolHistory, existing.ToolHistoryLastSeq) : (null, incoming.ToolHistoryLastSeq ?? existing.ToolHistoryLastSeq);
        if (existing.ToolHistory is null)
            return (incoming.ToolHistory, incoming.ToolHistoryLastSeq);
        if (incoming.ToolHistory.IsComplete != existing.ToolHistory.IsComplete)
            return incoming.ToolHistory.IsComplete ? (incoming.ToolHistory, incoming.ToolHistoryLastSeq) : (existing.ToolHistory, existing.ToolHistoryLastSeq);
        var incomingSeq = incoming.ToolHistoryLastSeq ?? -1;
        var existingSeq = existing.ToolHistoryLastSeq ?? -1;
        if (incomingSeq != existingSeq)
            return incomingSeq > existingSeq ? (incoming.ToolHistory, incoming.ToolHistoryLastSeq) : (existing.ToolHistory, existing.ToolHistoryLastSeq);
        var existingFuller = existing.ToolHistory.Updates.Count > incoming.ToolHistory.Updates.Count
            || (existing.ToolHistory.Updates.Count == incoming.ToolHistory.Updates.Count && existing.ToolHistory.Tools.Count > incoming.ToolHistory.Tools.Count);
        return existingFuller ? (existing.ToolHistory, existing.ToolHistoryLastSeq) : (incoming.ToolHistory, incoming.ToolHistoryLastSeq);
    }

    private static IReadOnlyList<ImageOffloadTarget>? MergeOffloadedImages(
        IReadOnlyList<ImageOffloadTarget>? existing,
        IReadOnlyList<ImageOffloadTarget>? incoming,
        long totalEvents)
    {
        if (existing is not { Count: > 0 })
            return incoming;
        if (incoming is not { Count: > 0 })
            return existing;
        var byTarget = new Dictionary<long, Dictionary<int, long?>>();
        CollectOffloadTargets(byTarget, existing, totalEvents);
        CollectOffloadTargets(byTarget, incoming, totalEvents);
        if (byTarget.Count == 0)
            return null;
        var merged = new List<ImageOffloadTarget>(byTarget.Count);
        foreach (var (targetSeq, indexes) in byTarget.OrderBy(pair => pair.Key))
        {
            foreach (var group in indexes.GroupBy(entry => entry.Value).OrderBy(group => group.Key))
                merged.Add(new ImageOffloadTarget(targetSeq, [.. group.Select(entry => entry.Key).Order()], group.Key));
        }
        return merged.Count == 0 ? null : merged;
    }

    private static void CollectOffloadTargets(
        Dictionary<long, Dictionary<int, long?>> byTarget,
        IReadOnlyList<ImageOffloadTarget> targets,
        long totalEvents)
    {
        foreach (var target in targets)
        {
            if (target is null
                || target.Seq < 0
                || target.Seq >= totalEvents
                || target.ImageIndexes is not { Count: > 0 }
                || (target.SourceSeq is { } src && (src <= target.Seq || src >= totalEvents)))
            {
                continue;
            }
            if (!byTarget.TryGetValue(target.Seq, out var indexMap))
            {
                indexMap = [];
                byTarget[target.Seq] = indexMap;
            }
            foreach (var imageIndex in target.ImageIndexes)
            {
                if (imageIndex < 0)
                    continue;
                if (!indexMap.TryGetValue(imageIndex, out var existingSource) || (existingSource is null && target.SourceSeq is not null))
                    indexMap[imageIndex] = target.SourceSeq;
            }
        }
    }

    [JsonIgnore]
    internal SurfaceFoldCacheSlot MetaCache { get; init; }
}

/** Excludes the per-session fold cache reference from synthesized record equality and hashing. */
internal readonly struct SurfaceFoldCacheSlot(SurfaceFoldMetaCache? value) : IEquatable<SurfaceFoldCacheSlot>
{
    public SurfaceFoldMetaCache? Value => value;
    public bool Equals(SurfaceFoldCacheSlot other) => true;
    public override bool Equals(object? obj) => obj is SurfaceFoldCacheSlot;
    public override int GetHashCode() => 0;
}

/** Per-session single-slot metadata cache comparing against a deep-cloned snapshot so in-place schema or removal edits never serve stale JSON bytes. */
internal sealed class SurfaceFoldMetaCache
{
    private readonly Lock _gate = new();
    private (SurfaceFoldMeta Snapshot, byte[] Bytes)? _cached;

    public ReadOnlyMemory<byte> Encode(SurfaceFoldSnapshot fold)
    {
        lock (_gate)
        {
            if (_cached is { } cached && Matches(cached.Snapshot, fold))
                return cached.Bytes;
        }
        var snapshot = new SurfaceFoldMeta(
            CloneHeader(fold.RequestHeader),
            fold.RequestContext,
            CloneHistory(fold.ToolHistory),
            fold.ToolHistoryLastSeq,
            CloneOffloaded(fold.OffloadedImages),
            OffloadTracked: fold.OffloadTracked);
        var encoded = JsonSerializer.SerializeToUtf8Bytes(snapshot, DshCoreJsonContext.Default.SurfaceFoldMeta);
        lock (_gate)
            _cached = (snapshot, encoded);
        return encoded;
    }

    private static bool Matches(SurfaceFoldMeta c, SurfaceFoldSnapshot f)
        => c.ToolHistoryLastSeq == f.ToolHistoryLastSeq
            && c.OffloadTracked == f.OffloadTracked
            && Equals(c.RequestContext, f.RequestContext)
            && HeaderMatches(c.RequestHeader, f.RequestHeader)
            && HistoryMatches(c.ToolHistory, f.ToolHistory)
            && OffloadedMatches(c.OffloadedImages, f.OffloadedImages);

    internal static bool HeaderMatches(EpochHeader? a, EpochHeader? b)
        => a is null || b is null
            ? a is null && b is null
            : a.Config.Equals(b.Config) && Equals(a.AdapterDefaults, b.AdapterDefaults) && ToolsMatch(a.Tools, b.Tools);

    internal static bool HistoryMatches(ToolHistory? a, ToolHistory? b)
    {
        if (a is null || b is null) return a is null && b is null;
        if (!ToolsMatch(a.Tools, b.Tools) || a.Updates.Count != b.Updates.Count) return false;
        for (var i = 0; i < a.Updates.Count; i++)
        {
            var (ua, ub) = (a.Updates[i], b.Updates[i]);
            if (ua.MessageId != ub.MessageId || ua.Removals.Count != ub.Removals.Count || !ToolsMatch(ua.Additions, ub.Additions)) return false;
            for (var r = 0; r < ua.Removals.Count; r++) if (ua.Removals[r] != ub.Removals[r]) return false;
        }
        return true;
    }

    private static bool ToolsMatch(IReadOnlyList<ToolSchema>? a, IReadOnlyList<ToolSchema>? b)
    {
        if (a is null || b is null) return a is null && b is null;
        if (a.Count != b.Count) return false;
        for (var i = 0; i < a.Count; i++) if (!ToolSchema.StructurallyEquals(a[i], b[i])) return false;
        return true;
    }

    internal static bool OffloadedMatches(IReadOnlyList<ImageOffloadTarget>? a, IReadOnlyList<ImageOffloadTarget>? b)
    {
        if (a is null || b is null) return a is null && b is null;
        if (a.Count != b.Count) return false;
        for (var i = 0; i < a.Count; i++)
        {
            var (oa, ob) = (a[i], b[i]);
            if (oa is null || ob is null)
            {
                if (!ReferenceEquals(oa, ob))
                    return false;
                continue;
            }
            if (oa.Seq != ob.Seq || oa.SourceSeq != ob.SourceSeq || (oa.ImageIndexes?.Count ?? 0) != (ob.ImageIndexes?.Count ?? 0))
                return false;
            if (oa.ImageIndexes is null || ob.ImageIndexes is null)
            {
                if (oa.ImageIndexes is not null || ob.ImageIndexes is not null)
                    return false;
                continue;
            }
            for (var k = 0; k < oa.ImageIndexes.Count; k++)
            {
                if (oa.ImageIndexes[k] != ob.ImageIndexes[k]) return false;
            }
        }
        return true;
    }

    private static EpochHeader? CloneHeader(EpochHeader? h)
        => h is null ? null : h with { Config = h.Config.Stop is { } stop ? h.Config with { Stop = [.. stop] } : h.Config, Tools = CloneTools(h.Tools) };

    private static ToolHistory? CloneHistory(ToolHistory? h)
    {
        if (h is null) return null;
        var updates = new ToolHistoryUpdate[h.Updates.Count];
        for (var i = 0; i < updates.Length; i++)
        {
            var u = h.Updates[i];
            updates[i] = new(u.MessageId, CloneTools(u.Additions) ?? [], [.. u.Removals]);
        }
        return new(CloneTools(h.Tools) ?? [], updates);
    }

    private static ToolSchema[]? CloneTools(IReadOnlyList<ToolSchema>? tools)
    {
        if (tools is null) return null;
        var clone = new ToolSchema[tools.Count];
        for (var i = 0; i < clone.Length; i++)
            clone[i] = tools[i] with { Parameters = tools[i].Parameters is { } p ? (JsonObject)p.DeepClone() : null! };
        return clone;
    }

    private static ImageOffloadTarget[]? CloneOffloaded(IReadOnlyList<ImageOffloadTarget>? items)
    {
        if (items is null) return null;
        var clone = new List<ImageOffloadTarget>(items.Count);
        for (var i = 0; i < items.Count; i++)
        {
            if (items[i] is { ImageIndexes: not null } target)
                clone.Add(new(target.Seq, [.. target.ImageIndexes], target.SourceSeq));
        }
        return clone.Count == 0 ? null : [.. clone];
    }
}

/** 折叠检查点的尾部信息: 尾窗里常常没有这几项折叠值, 带上它们才能少扫一遍前缀。 */
public sealed record SurfaceFoldMeta(
    EpochHeader? RequestHeader,
    RequestContextPayload? RequestContext,
    ToolHistory? ToolHistory = null,
    long? ToolHistoryLastSeq = null,
    IReadOnlyList<ImageOffloadTarget>? OffloadedImages = null,
    bool? OffloadTracked = null);

public static class SessionPersistenceMetadata
{
    /**
     * 空会话(还没有任何事件)默认不落盘; 改名是用户明确的动作, 此时先建出只含头的日志再写标题,
     * 否则标题只活在内存里, 重启后就丢了。
     */
    public static void RenameSession(this ISessionPersistence persistence, SessionHeader header, string title)
    {
        if (persistence.Stat(header.Id) is null)
        {
            // Create 只登记内存待写; 必须 Flush 才会真正把(只有头的)日志写盘。
            using var handle = persistence.Create(header);
            handle.Flush();
        }
        persistence.Rename(header.Id, title);
    }
}
