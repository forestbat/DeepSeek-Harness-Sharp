using Dsh.Core;
using Dsh.Persistence;

namespace Dsh.RemoteHost;

/**
 * 从宿主取**整段**会话历史: 客户端打开大会话的唯一入口(GUI 与 TUI 同走这一条)。
 *
 * 取的是日志**字节**而不是事件: 宿主只按帧切盘上已有的压缩字节, 不解压、不序列化、不物化事件,
 * 客户端用读本地日志的同一套解析还原 —— 同一份历史的搬运成本大约只有事件快照的一半, 宿主的 CPU 也省下来。
 *
 * 取页与解析交替进行: 一页到手就解出来接进结果, 之后没人再引用它的字节, 于是在飞与已到未解析的页
 * 永远不超过 `HistoryPageParallelism` 页, 峰值与"整段同时压在内存里"无关。
 *
 * 任何一段取不回来、哈希不符或序号不连续都返回 null, 由调用方决定是退回事件快照还是直接报错 ——
 * 这里不给半段历史: 半段历史正是滚动条与时间轴残缺的来源, 且用户看不出少的是哪一段。
 */
public static class RemoteHistoryLoader
{
    /**
     * @param total 会话的事件总数(调用方从 TotalEventCount 取); <= 0 表示没有可取的历史。
     * @return 从 #0 起的连续整段; null 表示这条路走不通(不支持/取不回/校验不过)。
     */
    public static async Task<RemoteSessionSnapshot?> LoadWholeAsync(
        RemoteHostClient client,
        string sessionId,
        long total,
        CancellationToken cancellationToken)
    {
        if (total <= 0 || !client.Supports(HostProtocol.LogSliceCapability))
            return null;
        var pages = (int)((total + HostProtocol.HistoryPageEvents - 1) / HostProtocol.HistoryPageEvents);
        try
        {
            var accumulated = new SliceAccumulator((int)Math.Min(total, Array.MaxLength));
            var pending = new Queue<Task<RemoteLogSlice>>();
            var started = 0;
            while (started < pages || pending.Count > 0)
            {
                while (started < pages && pending.Count < HostProtocol.HistoryPageParallelism)
                {
                    var from = (long)started * HostProtocol.HistoryPageEvents;
                    pending.Enqueue(client.GetSessionLogSliceAsync(
                        sessionId, from, (int)Math.Min(HostProtocol.HistoryPageEvents, total - from), cancellationToken));
                    started += 1;
                }
                if (!accumulated.Append(await pending.Dequeue().ConfigureAwait(false)))
                    return null;
            }
            var first = accumulated.First ?? throw new InvalidOperationException("会话历史的第一段没有取回来");
            return new RemoteSessionSnapshot(first.Header, accumulated.Events, total, first.ApprovalPolicy);
        }
        catch (Exception error) when (error is IOException or StreamJsonRpc.RemoteInvocationException
            or FormatException or InvalidOperationException)
        {
            return null;
        }
    }

    /**
     * 按序号把一页页切片接成整段事件。
     *
     * 帧边界只落在行边界上, 相邻片段可能多带几条: 只收还没收到的那部分, 并按序号保证连续。
     * 一页解完就不再持有它的字节(切片不可变, 不复用), 于是常驻的中间量只有一页的事件。
     */
    private sealed class SliceAccumulator(int capacity)
    {
        private long _expected;

        public List<SessionEvent> Events { get; } = new(capacity);

        public RemoteLogSlice? First { get; private set; }

        /** 接上一页; false 表示这一页不能收(取不回/哈希不符/序号不连续), 调用方退回事件快照。 */
        public bool Append(RemoteLogSlice? slice)
        {
            if (slice is null)
                return false;
            // 切片不可变, 内容哈希能当场验明: 传输/宿主出了问题就退回整段快照, 不拿坏字节去投影。
            if (slice.ContentHash.Length > 0 && SessionLogSlice.HashOf(slice.Bytes) != slice.ContentHash)
                return false;
            First ??= slice;
            foreach (var batch in SessionLogSliceParser.ParseBatches(slice.Bytes, slice.FromSeq))
            {
                foreach (var sessionEvent in batch)
                {
                    if (sessionEvent.Seq < _expected)
                        continue;
                    if (sessionEvent.Seq > _expected)
                        return false;
                    Events.Add(sessionEvent);
                    _expected = sessionEvent.Seq + 1;
                }
            }
            return true;
        }
    }
}
