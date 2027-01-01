using System.Runtime.CompilerServices;
using Dsh.Core;
using Dsh.Llm;
using Dsh.Persistence;

namespace Dsh.RemoteHost;

/**
 * 从宿主取**整段**会话历史: 客户端打开大会话的唯一入口(GUI 与 TUI 同走这一条)。
 *
 * 取的是日志**字节**而不是事件: 宿主只按帧切盘上已有的压缩字节, 不解压、不序列化、不物化事件,
 * 客户端用读本地日志的同一套解析还原 —— 线缆上搬的是压缩字节, 宿主的 CPU 也省下来。
 *
 * 一段取多大由**这批要搬多少字节**与**本机能开几路**算出: 总字节数由宿主在响应里给出, 路数是本机核数,
 * 于是 `ceil(总字节 / 核数)` 就是一段。段边界还会吸附到帧起点(帧只落在行边界上), 所以相邻两段会重叠几个字节 ——
 * 拼接按 `FromSeq` 与序号连续性去重, 不按字节偏移。
 *
 * 每段到手就按**帧级并行**解析(与全量读日志同一个扫描器、同一份并行切分), 于是解析不再逐帧串行。
 *
 * 任何一段取不回来、哈希不符或序号不连续都返回 null, 由调用方决定是退回事件快照还是直接报错 ——
 * 这里不给半段历史: 半段历史正是滚动条与时间轴残缺的来源, 且用户看不出少的是哪一段。
 */
public static class RemoteHistoryLoader
{
    /**
     * 并行取段数 = 本机核数。
     *
     * 这是机器属性而不是页大小策略: 每段一个往返, 宿主侧按帧切字节是磁盘活(一条事件一帧的日志要连续读上百万个小帧),
     * 开到核数就饱和。段有多大由总字节数除出来, 没有第二个数要定。
     */
    private static int Lanes => Math.Max(1, Environment.ProcessorCount);

    /**
     * 把已经取回的日志字节段解析成从 #0 起、连续无空洞的事件前缀; 哈希不符或序号不连续返回 null。
     * 落盘字节可能只覆盖已刷盘前缀, 缺的尾巴由调用方按序号补齐。
     */
    public static IReadOnlyList<SessionEvent>? ParseWhole(IReadOnlyList<RemoteLogChunk>? chunks)
    {
        if (chunks is not { Count: > 0 })
            return null;
        var events = new List<SessionEvent>(chunks.Sum(chunk => chunk.EventCount));
        foreach (var chunk in chunks)
        {
            if (chunk.FromSeq != (events.Count == 0 ? 0 : events[^1].Seq + 1) && chunk.FromSeq > (events.Count == 0 ? 0 : events[^1].Seq + 1))
                return null;
            if (chunk.ContentHash.Length > 0 && !string.Equals(chunk.ContentHash, SessionLogSlice.HashOf(chunk.Bytes), StringComparison.Ordinal))
                return null;
            if (!Append(chunk, events))
                return null;
        }
        return events;
    }

    /**
     * 把按字节取回的切片转为惰性索引输入, 并剔除多切片仍停在同一个起点的退化单帧日志。
     */
    public static IReadOnlyList<RemoteLogSlice>? ToPagedSlices(
        IReadOnlyList<RemoteLogChunk> chunks,
        bool requireMultipleChunks = false)
    {
        if (chunks.Count == 0 || (requireMultipleChunks && chunks.Count <= 1))
            return null;
        if (chunks[0].FromSeq != 0)
            return null;
        if (chunks.Count > 1 && chunks.All(chunk => chunk.FromSeq == chunks[0].FromSeq))
            return null;
        return [.. chunks.Select(chunk => new RemoteLogSlice(
            chunk.Bytes, chunk.Header, chunk.FromSeq, chunk.EventCount,
            chunk.TotalEventCount, chunk.ApprovalPolicy, chunk.ContentHash))];
    }

    /**
     * 把整份日志按"总字节 ÷ 核数"切成若干段**并行**取回来(按字节偏移升序返回)。
     *
     * 返回的是原样压缩字节而不是事件: GUI 的惰性打开只搬字节、不解析, 索引来自每段的 `FromSeq` / `EventCount`。
     * 任何一段取不回来、哈希不符或哈希缺失都返回 null。
     */
    public static Task<IReadOnlyList<RemoteLogChunk>?> LoadChunksAsync(
        RemoteHostClient client,
        string sessionId,
        long totalBytes,
        CancellationToken cancellationToken)
        => LoadRangeAsync(client, sessionId, 0, totalBytes, cancellationToken);

    /**
     * 流式版本: 把整份历史按"总条数 ÷ 核数"切成几段**并行**取, 但**每段到手就交出去**(按序号升序, 不攒齐)。
     *
     * 客户端因此可以边收边建索引、边投影: 首屏只等第一段, 不必等整份日志落下来。
     * 按**事件序号**切而不是按字节偏移切: 日志的帧边界会变(后台会把碎帧合并成粗帧, 那要改字节偏移), 序号不会 ——
     * 于是后台收拾与正在打开会话的读者可以并行, 谁也不用等谁。
     * 某一段取不回来就跳过它(留出的缺口由调用方按序号区间补), 其余各段照常交付 ——
     * 一段坏了不值得把已经到手的几千条历史一起扔掉。
     *
     * firstLane: 前几路已经由调用方先取走了(它要先看一眼首段才决定要不要流式), 这一路之后才在这里起。
     */
    public static async IAsyncEnumerable<RemoteLogSlice> StreamSlicesAsync(
        RemoteHostClient client,
        string sessionId,
        long totalEvents,
        int firstLane = 0,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        if (totalEvents <= 0 || !client.Supports(HostProtocol.LogSliceCapability))
            yield break;
        var lanes = LaneCount(totalEvents);
        var sliceEvents = LaneShare(totalEvents);
        var fetching = new Task<RemoteLogSlice?>[lanes];
        for (var lane = firstLane; lane < lanes; lane += 1)
        {
            var fromEvent = (long)lane * sliceEvents;
            var want = (int)Math.Min(sliceEvents, totalEvents - fromEvent);
            fetching[lane] = fromEvent >= totalEvents
                ? Task.FromResult<RemoteLogSlice?>(null)
                : FetchSliceAsync(client, sessionId, fromEvent, want, cancellationToken);
        }
        // 按序号序交付: 段是并行的, 交出去却必须有序 —— 索引与序号游标都是按顺序接的。
        for (var lane = Math.Max(0, firstLane); lane < lanes; lane += 1)
        {
            if (await fetching[lane].ConfigureAwait(false) is { } slice)
                yield return slice;
        }
    }

    /**
     * 取一段按事件序号给的日志字节(覆盖 [fromEvent, fromEvent + maxEvents) 的整帧);
     * 取不回来或哈希不符返回 null(由调用方决定留缺口还是整段退回)。
     */
    public static async Task<RemoteLogSlice?> FetchSliceAsync(
        RemoteHostClient client, string sessionId, long fromEvent, int maxEvents, CancellationToken cancellationToken)
    {
        try
        {
            var slice = await client.GetSessionLogSliceAsync(sessionId, fromEvent, maxEvents, cancellationToken)
                .ConfigureAwait(false);
            return slice.ContentHash.Length > 0
                && !string.Equals(slice.ContentHash, SessionLogSlice.HashOf(slice.Bytes), StringComparison.Ordinal)
                ? null
                : slice;
        }
        catch (Exception error) when (error is IOException or StreamJsonRpc.RemoteInvocationException
            or FormatException or InvalidOperationException)
        {
            return null;
        }
    }

    /** 整份日志分成几路取: 本机核数, 但总量比它小就一路一份(段不能是 0)。 */
    public static int LaneCount(long total) => (int)Math.Min(Lanes, Math.Max(1, total));

    /** 每一路拿多少: 总量 ÷ 路数, 向上取整。 */
    public static int LaneShare(long total)
        => (int)Math.Min(int.MaxValue, (total + LaneCount(total) - 1) / LaneCount(total));

    /**
     * 取日志字节区间 `[fromByte, fromByte + maxBytes)` 的若干段(并行, 按字节起点升序)。
     *
     * 段大小与整份同样按"这一段有多少字节 ÷ 本机核数"算出, 没有第二套页大小常量的余地:
     * 缓存续投就是拿它取缓存之后新增的那些帧, 而不是把它们物化成事件再序列化一遍。
     */
    public static async Task<IReadOnlyList<RemoteLogChunk>?> LoadRangeAsync(
        RemoteHostClient client,
        string sessionId,
        long fromByte,
        long maxBytes,
        CancellationToken cancellationToken)
    {
        if (fromByte < 0 || maxBytes <= 0 || !client.Supports(HostProtocol.LogChunkCapability))
            return null;
        try
        {
            return await FetchChunksAsync(client, sessionId, fromByte, maxBytes, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception error) when (error is IOException or StreamJsonRpc.RemoteInvocationException
            or FormatException or InvalidOperationException)
        {
            return null;
        }
    }

    private static async Task<IReadOnlyList<RemoteLogChunk>?> FetchChunksAsync(
        RemoteHostClient client,
        string sessionId,
        long fromByte,
        long maxBytes,
        CancellationToken cancellationToken)
    {
        var lanes = LaneCount(maxBytes);
        var chunkBytes = LaneShare(maxBytes);
        var fetched = new RemoteLogChunk?[lanes];
        await Parallel.ForAsync(0, lanes,
            new ParallelOptions { MaxDegreeOfParallelism = lanes, CancellationToken = cancellationToken },
            async (lane, token) =>
            {
                var offset = (long)lane * chunkBytes;
                if (offset >= maxBytes)
                    return;
                var want = (int)Math.Min(chunkBytes, maxBytes - offset);
                fetched[lane] = await client
                    .GetSessionLogChunkAsync(sessionId, fromByte + offset, want, token)
                    .ConfigureAwait(false);
            }).ConfigureAwait(false);
        var chunks = new List<RemoteLogChunk>(lanes);
        foreach (var chunk in fetched)
        {
            if (chunk is null)
                return null;
            if (chunk.ContentHash.Length > 0 && !string.Equals(chunk.ContentHash, SessionLogSlice.HashOf(chunk.Bytes), StringComparison.Ordinal))
                return null;
            chunks.Add(chunk);
        }
        return chunks.Count > 0 ? chunks : null;
    }

    /**
     * 把一段的事件接进结果: 段内按帧级并行解析, 段间按序号去重(相邻两段重叠的那几条丢掉)。
     * 序号出现空洞就整段作废 —— 半段历史比打不开更难查。
     */
    private static bool Append(RemoteLogChunk chunk, List<SessionEvent> events)
    {
        var expected = events.Count == 0 ? 0L : events[^1].Seq + 1;
        foreach (var sessionEvent in SessionLogSliceParser.ParseParallel(chunk.Bytes, chunk.FromSeq))
        {
            if (sessionEvent.Seq < expected)
                continue;
            if (sessionEvent.Seq > expected)
                return false;
            events.Add(sessionEvent);
            expected = sessionEvent.Seq + 1;
        }
        return true;
    }
}
