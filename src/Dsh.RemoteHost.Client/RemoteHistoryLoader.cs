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
     * @param total 会话的事件总数(调用方从 TotalEventCount 取); <= 0 表示没有可取的历史。
     * @param totalBytes 日志的字节数(宿主的总字节数或表头快照的 LogLength); <= 0 表示宿主不按字节交日志。
     * @return 从 #0 起的连续整段; null 表示这条路走不通(不支持/取不回/校验不过)。
     */
    public static async Task<RemoteSessionSnapshot?> LoadWholeAsync(
        RemoteHostClient client,
        string sessionId,
        long total,
        long totalBytes,
        CancellationToken cancellationToken)
    {
        if (total <= 0 || totalBytes <= 0)
            return null;
        try
        {
            var chunks = await LoadChunksAsync(client, sessionId, totalBytes, cancellationToken).ConfigureAwait(false);
            if (chunks is not { Count: > 0 })
                return null;
            var events = new List<SessionEvent>((int)Math.Min(total, Array.MaxLength));
            foreach (var chunk in chunks)
            {
                if (!Append(chunk, events))
                    return null;
            }
            var first = chunks[0];
            return events.Count == total
                ? new RemoteSessionSnapshot(first.Header, events, total, first.ApprovalPolicy) { LogLength = totalBytes }
                : null;
        }
        catch (Exception error) when (error is IOException or StreamJsonRpc.RemoteInvocationException
            or FormatException or InvalidOperationException)
        {
            return null;
        }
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
        var lanes = (int)Math.Min(Lanes, maxBytes);
        var chunkBytes = (int)Math.Min(int.MaxValue, (maxBytes + lanes - 1) / lanes);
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
