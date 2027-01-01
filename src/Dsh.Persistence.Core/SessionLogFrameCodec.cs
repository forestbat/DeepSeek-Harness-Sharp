using Dsh.Core;

namespace Dsh.Persistence;

/**
 * 日志切片里**单帧**的读取: 切帧只读帧头(不解压), 只有命中的那一帧才解压、才建事件。
 *
 * 为什么要单帧粒度: 客户端按页惰性持有切片, 而"跳到某条消息"通常落在页中间。
 * 解整页要几十毫秒, 解一帧只要几毫秒 —— 用户拖滚动条、来回跳转时差的正是这一截。
 */
public static class SessionLogFrameCodec
{
    /**
     * 写入方切一帧的明文预算(与 `SessionFrameWriter` 同一个数)。
     *
     * 客户端按它攒批: 现代日志一帧就是这么大, 一批因此正好一帧; 老日志(一条事件一帧)则攒上千帧一堆,
     * "一批"因此总是这个量级的明文, 不会因为帧细碎就变成一堆碎批。
     */
    public const int FramePlaintextBudget = SessionFrameWriter.DefaultMaxPlaintextBytes;

    /** 一条事件的**只读信封**: 序号/时刻/类型立刻可得, 负载要按位置去解那一条记录。 */
    public readonly record struct Envelope(long Seq, long Time, string Type, int Frame, int LineStart, int LineLength);

    /**
     * 把整段切片读成信封: 逐帧解压, 但**一条负载都不建**。
     *
     * "从头扫到尾"只需要这一步(查表), 真正要渲染的那几条才用 `DecodeRecord` 解出来。
     */
    public static List<Envelope> ReadEnvelopes(byte[] sliceBytes, long fromSeq, long toSeqExclusive)
    {
        ArgumentNullException.ThrowIfNull(sliceBytes);
        var frames = EventFrames(sliceBytes);
        // 帧之间互不依赖: 逐帧解压可以并行, 拼回时仍按帧序(序号因此天然递增)。
        var perFrame = new List<Envelope>?[frames.Count];
        Parallel.For(0, frames.Count, index =>
        {
            var frame = frames[index];
            var plain = ZstdFrames.DecompressFrame(sliceBytes, frame.Start, frame.End - frame.Start, frame.Start);
            var raw = new List<ChunkRows.StoredEnvelope>();
            ChunkRows.ReadEnvelopes(plain, raw);
            var envelopes = new List<Envelope>(raw.Count);
            foreach (var envelope in raw)
            {
                if (envelope.Seq < fromSeq || envelope.Seq >= toSeqExclusive)
                    continue;
                envelopes.Add(new Envelope(envelope.Seq, envelope.Time, envelope.Type, index,
                    envelope.LineStart, envelope.LineLength));
            }
            perFrame[index] = envelopes;
        });
        var all = new List<Envelope>();
        foreach (var frameEnvelopes in perFrame)
        {
            if (frameEnvelopes is not null)
                all.AddRange(frameEnvelopes);
        }
        // 交错写过的日志可能出现"序号落后整块重放"的行: 排序让二分查找的前提成立。
        all.Sort((left, right) => left.Seq.CompareTo(right.Seq));
        return all;
    }

    /**
     * 只解**这一帧**, 交回它从 fromSeq 起的事件。
     *
     * 帧是解压/校验的最小单位: 补页、跳转、渲染一条都只该付这一帧的成本, 而不是整个切片(一段 = 几十帧)。
     * 一次解压交出整帧, 调用方按需挑, 不为同一帧反复解压。
     */
    public static IReadOnlyList<SessionEvent> DecodeFrame(byte[] sliceBytes, int frameIndex, long fromSeq)
    {
        var frames = EventFrames(sliceBytes);
        if (frameIndex < 0 || frameIndex >= frames.Count)
            throw new FormatException($"frame {frameIndex} does not exist in a {frames.Count}-frame slice");
        var frame = frames[frameIndex];
        var plain = ZstdFrames.DecompressFrame(sliceBytes, frame.Start, frame.End - frame.Start, frame.Start);
        // 一趟解完整帧, 再按序号裁: 一帧里可能只有**一条** chunk 打包行, 而它展开后是成百上千条事件。
        // 按信封逐条解会把同一行展开 N 次, 补页/跳转因此从毫秒级退化到分钟级。
        var decoded = DecodePlain(plain, 0);
        if (fromSeq <= 0)
            return decoded;
        var events = new List<SessionEvent>(decoded.Count);
        foreach (var sessionEvent in decoded)
        {
            if (sessionEvent.Seq >= fromSeq)
                events.Add(sessionEvent);
        }
        return events;
    }

    /**
     * 一次解出这一段切片里 `frames` 这些帧的事件(按帧序)。
     *
     * 帧之间互不依赖: 先把这几帧的明文一起解出来(按核数并行), 再逐帧切行 ——
     * 一条事件一帧的老日志上逐帧调用解压的固定开销比解压本身还贵。
     */
    public static List<SessionEvent> DecodeFrames(byte[] sliceBytes, IReadOnlyList<ZstdFrames.FrameRange> frames)
    {
        ArgumentNullException.ThrowIfNull(sliceBytes);
        var events = new List<SessionEvent>();
        if (frames.Count == 0)
            return events;
        var sizes = ZstdFrames.PlaintextSizes(sliceBytes, frames)
            ?? throw new FormatException("session log frames do not declare their plaintext length");
        var plains = frames.Count == 1
            ? [ZstdFrames.DecompressFrame(sliceBytes, frames[0].Start, frames[0].End - frames[0].Start, frames[0].Start)]
            : ZstdFrames.DecompressFramesParallel(frames, sliceBytes, sizes);
        foreach (var plain in plains)
        {
            foreach (var sessionEvent in DecodePlain(plain, 0))
                events.Add(sessionEvent);
        }
        return events;
    }

    /** 按信封的位置解出**那一条**记录的事件(打包行会一次给出它的整块成员)。 */
    public static IReadOnlyList<SessionEvent> DecodeRecord(byte[] sliceBytes, Envelope envelope)
    {
        var frames = EventFrames(sliceBytes);
        if (envelope.Frame < 0 || envelope.Frame >= frames.Count)
            throw new FormatException($"envelope #{envelope.Seq} points at frame {envelope.Frame} of {frames.Count}");
        var frame = frames[envelope.Frame];
        var plain = ZstdFrames.DecompressFrame(sliceBytes, frame.Start, frame.End - frame.Start, frame.Start);
        if (envelope.LineStart < 0 || envelope.LineStart + envelope.LineLength > plain.Length)
            throw new FormatException($"envelope #{envelope.Seq} points outside the frame at byte {frame.Start}");
        var decoded = ChunkRows.DecodeStorageRecord(plain.AsMemory(envelope.LineStart, envelope.LineLength));
        foreach (var sessionEvent in decoded)
        {
            if (sessionEvent.Seq == envelope.Seq)
                return [sessionEvent];
        }
        return decoded;
    }
    /** 头帧之后的每一帧的字节区间; 结构有疑点(坏帧/半帧)时抛 FormatException。 */
    public static IReadOnlyList<(int Start, int End)> EventFrames(byte[] sliceBytes)
    {
        ArgumentNullException.ThrowIfNull(sliceBytes);
        var scan = ZstdFrames.Scan(sliceBytes);
        if (scan.Frames.Count == 0 || scan.Damaged.Count > 0 || scan.TornStart is not null)
            throw new FormatException("session log slice is corrupt");
        var frames = new List<(int Start, int End)>(Math.Max(0, scan.Frames.Count - 1));
        // 第 0 帧是头行, 不含事件。
        for (var slot = 1; slot < scan.Frames.Count; slot += 1)
            frames.Add((scan.Frames[slot].Start, scan.Frames[slot].End));
        return frames;
    }

    /** 这一帧有多少条事件、首序号是多少: 解压后只扫记录头, 不建事件对象。 */
    public static (long FirstSeq, int EventCount) Measure(byte[] sliceBytes, (int Start, int End) frame)
    {
        var plain = ZstdFrames.DecompressFrame(sliceBytes, frame.Start, frame.End - frame.Start, frame.Start);
        var (firstSeq, count) = ChunkRows.MeasureStorageRecords(plain);
        if (count == 0)
            throw new FormatException($"session log frame at byte {frame.Start} holds no events");
        return (firstSeq, count);
    }

    /**
     * 解出这一帧里 `[fromSeq, fromSeq + count)` 这一段事件。
     *
     * 段边界落在帧中间是常态(相邻切片按帧对齐, 会多带前一段的尾巴), 所以这里按序号裁剪,
     * 并要求裁出来的这一段序号连续 —— 损伤不该被悄悄吞掉。
     */
    public static List<SessionEvent> Decode(byte[] sliceBytes, (int Start, int End) frame, long fromSeq, int count)
        => DecodeFrame(sliceBytes.AsSpan(frame.Start, frame.End - frame.Start), fromSeq, count);

    /**
     * 解**一帧**(日志里连续的帧字节 / 数据库里 `frame.bytes` 那一行), 取 `[fromSeq, fromSeq + count)`。
     *
     * 走区间而不是数组: 数据库那边的帧字节是引擎结果缓冲(不能复制), 切片那边也不必为一帧再拷一次。
     * `payloadSource` 非空时事件不持有明文切片, 负载按序号回读(见 `ISessionEventSource`)。
     */
    public static List<SessionEvent> DecodeFrame(ReadOnlySpan<byte> frame, long fromSeq, int count,
        ISessionEventSource? payloadSource = null)
    {
        var plain = ZstdFrames.DecompressFrame(frame, 0);
        var decoded = DecodePlain(plain, 0, payloadSource);
        var end = fromSeq + count;
        var events = new List<SessionEvent>(count);
        foreach (var sessionEvent in decoded)
        {
            if (sessionEvent.Seq < fromSeq || sessionEvent.Seq >= end)
                continue;
            if (events.Count > 0 && sessionEvent.Seq != events[^1].Seq + 1)
                throw new FormatException(
                    $"session log frame is not contiguous ({events[^1].Seq} -> {sessionEvent.Seq})");
            events.Add(sessionEvent);
        }
        if (events.Count == 0)
            throw new FormatException($"session log frame holds no event in [#{fromSeq}, #{end})");
        if (events[0].Seq != fromSeq)
            throw new FormatException($"session log frame starts at #{events[0].Seq}, expected #{fromSeq}");
        return events;
    }

    /**
     * 逐行解码一段明文(窗口读与按帧读共用这一份)。解不出来的行一律抛, 让调用方退回全量解析
     * (那里有损伤记录与修复)。
     *
     * 序号落后的**整块重放**不抛: 另一个写入者带着更早的游标把同一段历史又追加了一遍,
     * 全量解析(SessionLogScanner.IsStaleReplay)也是整块丢弃这些行的。这里沿用同一条判据,
     * 否则一份"被两个写入者交错写过"的日志会让每一页都读不回来。
     * 只有"前一半已提交、后一半还在前面"这种交错形状才当损伤抛出去。
     */
    internal static List<SessionEvent> DecodePlain(ReadOnlyMemory<byte> plain, long frameStart,
        ISessionEventSource? payloadSource = null)
    {
        var events = new List<SessionEvent>();
        long? next = null;
        var span = plain.Span;
        var lineStart = 0;
        while (lineStart < span.Length)
        {
            var newline = span[lineStart..].IndexOf((byte)'\n');
            if (newline < 0)
                break;
            // newline 是相对 lineStart 的位置。
            var line = plain.Slice(lineStart, newline);
            lineStart += newline + 1;
            if (line.IsEmpty)
                continue;
            int added;
            try
            {
                added = ChunkRows.DecodeStorageRecord(line, events, payloadSource);
            }
            catch (Exception error) when (error is not SessionFormatUnsupportedException)
            {
                throw new FormatException(
                    $"session log frame at byte {frameStart} has an unreadable record: {error.Message}", error);
            }
            if (added == 0)
                continue;
            var firstSeq = events[events.Count - added].Seq;
            var lastSeq = events[^1].Seq;
            if (next is { } expected)
            {
                if (lastSeq < expected)
                {
                    events.RemoveRange(events.Count - added, added);
                    continue;
                }
                if (firstSeq != expected)
                    throw new FormatException(
                        $"session log range at byte {frameStart} has out-of-order seq ({expected} -> {firstSeq})");
            }
            next = lastSeq + 1;
        }
        return events;
    }
}