using Dsh.Core;
using Dsh.Persistence;
using Dsh.RemoteHost;

namespace Dsh.RemoteHost.Client;

/**
 * 整段历史的列表视图: **信封索引常驻, 负载按需解那一条**。
 *
 * 为什么要它: 百万条事件的会话在打开时整段物化, 解析与常驻内存都与历史长度成正比,
 * 而用户真正"看"到的只有视口里那几十条。日志切片自带 `FromSeq/EventCount`, 索引不必解压任何事件;
 * 段内每一条的序号/时刻/类型由**只读信封扫描**得到(打包行只读 seq0/time0/dt, 跳过 texts/args),
 * 一条负载都不建。于是:
 *
 * - 从头扫到尾 = 查表(`Count`/`Seq`/`Time` 全都现成);
 * - 跳转/滚动到某处 = 只解那一条记录所在的**一帧**;
 * - 视口里真正要渲染的几十条 = 各解自己那一条记录。
 *
 * 每一段解出来的信封缓存在段上(几十 KB), 负载解出来的那条事件挂在信封上, 由弱引用决定留多久 ——
 * 缓存大小由真实使用决定, 不设"最多几帧/几段"这类阈值。
 *
 * 列表语义与"整段物化"完全一致: `Count` 与 `this[i]` 的形状只由索引决定, 惰性只体现在
 * 负载什么时候解。契约(条数与逐条 Seq)因此不必放宽。
 */
public sealed class SessionEventLog : IReadOnlyList<SessionEvent>
{
    /** 一段历史 = 一个日志切片覆盖的连续区间。段的条数来自切片元数据, 不必解压就能算下标。 */
    private sealed class Part(long start, int count, RemoteLogSlice? slice, List<SessionEvent>? owned)
    {
        public long Start { get; set; } = start;
        public int Count { get; set; } = count;
        public RemoteLogSlice? Slice { get; set; } = slice;
        public List<SessionEvent>? Owned { get; set; } = owned;
        /** 这一段的只读信封(按序号递增); 第一次访问时扫一次, 之后就是查表。 */
        public List<SessionLogFrameCodec.Envelope>? Envelopes { get; set; }

        /** 每帧的"这条在哪": 首序号、条数、在段里的字节区间与明文大小(数组顺序 = 帧号)。只解压不建事件。 */
        public List<FrameSlot>? FrameIndex { get; set; }
        /** 解过的帧(帧号 -> 事件): 一帧解一次, 同一帧里的后续读取直接命中。 */
        public Dictionary<int, List<SessionEvent>>? Frames { get; set; }

        /** 帧内 序号 → 事件: 一帧解出来几千上万条, 按序号取必须 O(1)(帧内序号未必连续, 不能靠下标算)。 */
        public Dictionary<int, Dictionary<long, SessionEvent>>? FrameSeqs { get; set; }
        /** 信封位置上解出来的事件(弱引用): 渲染过的那些留着, 没人用就回收。 */
        public Dictionary<long, WeakReference<SessionEvent>>? Loaded { get; set; }
    }

    /** 一帧在这段切片里的位置: 首序号、条数、字节区间与明文大小(帧头声明)。 */
    private readonly record struct FrameSlot(long FirstSeq, int Count, int Start, int End, long Plaintext);

    private readonly Lock _gate = new();
    private readonly List<Part> _parts;
    private bool _materializedAll;
    /** 已经放掉的前缀终点(绝对序号, 不含): 段被全部放空之后新到的段要从这里开始收, 不能从它自己的起点收。 */
    private long _releasedSeq;

    /** 后台预热帧索引的任务: 只为了让"第一次跳转"不必现解整段的帧。 */
    private Task? _prewarm;
    /** 每一段的绝对起始下标(前缀和): 下标定位走二分, 不走线性 —— 段有几百个时线性查找会把"扫一遍"拖成秒级。 */
    private long[]? _offsets;
    private long _total;

    private SessionEventLog(List<Part> parts)
    {
        _parts = parts;
        _total = parts.Sum(part => (long)part.Count);
    }

    /** 老路径: 事件已经在手上(整段快照, 或投影缓存命中时的增量)。 */
    public static SessionEventLog FromEvents(IReadOnlyList<SessionEvent> events)
        => new(events.Count == 0
            ? []
            : [new Part(events[0].Seq, events.Count, null, [.. events])]);

    /**
     * 惰性路径: 用切片自带的条数构成索引。
     *
     * 切片之间有空档(宿主按字节预算截断、某一段取不回来)时**照样建索引**: 缺口留成段与段之间的空位,
     * 由 `Coverage` 报给上层、再用 `Fill` 补。以前这里返回 null 让调用方退回整段物化,
     * 代价是"少几百条就要多花几秒和上 GB 内存"——而缺的那段本来就该按区间补, 不该用整段重取去换。
     */
    public static SessionEventLog? TryFromSlices(IReadOnlyList<RemoteLogSlice> slices, long total)
    {
        if (slices.Count == 0)
            return null;
        var parts = new List<Part>(slices.Count);
        foreach (var slice in slices)
        {
            // 帧边界只落在行边界上, 相邻切片会多带几条: 后面的段只收还没覆盖的那部分。
            var start = Math.Max(slice.FromSeq, LastEnd(parts));
            var end = slice.FromSeq + slice.EventCount;
            if (end <= start)
                continue;
            parts.Add(new Part(start, (int)(end - start), slice, null));
            if (total > 0 && LastEnd(parts) >= total)
                break;
        }
        if (parts.Count == 0)
            return null;
        var log = new SessionEventLog(parts);
        // 帧索引在后台预热: 每帧解压一次(不建事件), 之后跳转只解它落的那一帧。
        // 放在打开完成之后跑, 所以"打开"不等它; 用户真正跳的时候通常已经就绪。
        log._prewarm = Task.Run(() => Parallel.ForEach(parts, part => FrameIndexOf(part)));
        return log;

        static long LastEnd(List<Part> parts)
            => parts.Count == 0 ? 0 : parts[^1].Start + parts[^1].Count;
    }

    /**
     * 流式打开: 先给一个空索引, 之后每段字节到手就 `AppendSlice` 接进来。
     *
     * 与 `TryFromSlices` 的那条路完全同一套结构(段、惰性解码、覆盖区间), 差别只在段是陆续到的:
     * 于是"整份字节取齐才建索引"变成"边收边建、边投影"。
     */
    public static SessionEventLog Streaming() => new([]);

    /**
     * 接进一段刚到手的字节: 已覆盖的序号不重复收, 与相邻段重叠的那几条由 `Start` 裁掉。
     * 段必须按起点升序到(流式取回按字节段序交付), 缺口允许存在 —— 索引里留空位, 由 `Coverage` 报出来按区间补。
     * 返回是否真的接进去了(整段都被已有覆盖时返回 false)。
     */
    public bool AppendSlice(RemoteLogSlice slice)
    {
        lock (_gate)
        {
            var end = slice.FromSeq + slice.EventCount;
            // 已在索引里的前缀不收(相邻段按帧对齐, 会多带前一段的尾巴); 索引被放空时按"已经放掉的终点"收,
            // 否则新到的段会从它自己的起点接着收, 把已经投影过的那一段又摆回索引里(投影会重放它们)。
            var from = _parts.Count == 0 ? _releasedSeq : _parts[^1].Start + _parts[^1].Count;
            var start = Math.Max(slice.FromSeq, from);
            if (end <= start)
                return false;
            var part = new Part(start, (int)(end - start), slice, null);
            _parts.Add(part);
            Invalidate();
            _ = Task.Run(() => FrameIndexOf(part));
            return true;
        }
    }

    /** 已经覆盖到的序号区间(左闭右开, 按起点递增、相邻已合并); 缺口 = 这些区间之间的空位。 */
    public IReadOnlyList<SeqRange> Coverage
    {
        get
        {
            lock (_gate)
            {
                var ranges = new List<SeqRange>(_parts.Count);
                foreach (var part in _parts)
                {
                    var range = new SeqRange(part.Start, part.Start + part.Count);
                    if (ranges.Count > 0 && ranges[^1].Union(range) is { } merged)
                    {
                        ranges[^1] = merged;
                        continue;
                    }
                    ranges.Add(range);
                }
                return ranges;
            }
        }
    }

    /** 下一条尚未覆盖的序号(索引末尾); 索引不从 0 开始时它就是首段的起点。 */
    public long NextSeq
    {
        get
        {
            lock (_gate)
                return _parts.Count == 0 ? 0 : _parts[^1].Start + _parts[^1].Count;
        }
    }

    /** 这条序号在索引里吗(补洞用; 已覆盖的不重复收)。 */
    public bool Covers(long seq)
    {
        lock (_gate)
            return FindPart(seq) is not null;
    }

    /**
     * 补洞: 把按区间取回的事件插到索引里(位置可以不在末尾), 已覆盖的序号跳过。
     *
     * 段按起点递增排列, 因此插入后仍可二分定位; 补回来的这一段照常惰性无关(直接持有事件)。
     */
    public void Fill(IReadOnlyList<SessionEvent> events)
    {
        if (events.Count == 0)
            return;
        lock (_gate)
        {
            List<SessionEvent>? run = null;
            foreach (var sessionEvent in events.OrderBy(item => item.Seq))
            {
                if (FindPart(sessionEvent.Seq) is not null)
                {
                    FlushRun();
                    continue;
                }
                if (run is { Count: > 0 } && sessionEvent.Seq != run[^1].Seq + 1)
                    FlushRun();
                (run ??= []).Add(sessionEvent);
            }
            FlushRun();
            Invalidate();

            void FlushRun()
            {
                if (run is not { Count: > 0 })
                    return;
                Insert(new Part(run[0].Seq, run.Count, null, run));
                run = null;
            }
        }

        void Insert(Part part)
        {
            var index = _parts.Count;
            for (var candidate = 0; candidate < _parts.Count; candidate += 1)
            {
                if (_parts[candidate].Start > part.Start)
                {
                    index = candidate;
                    break;
                }
            }
            _parts.Insert(index, part);
        }
    }

    /** 包含该序号的段; 没有就是缺口。 */
    private Part? FindPart(long seq)
    {
        var low = 0;
        var high = _parts.Count - 1;
        while (low <= high)
        {
            var middle = (low + high) / 2;
            var part = _parts[middle];
            if (seq < part.Start)
            {
                high = middle - 1;
                continue;
            }
            if (seq >= part.Start + part.Count)
            {
                low = middle + 1;
                continue;
            }
            return part;
        }
        return null;
    }

    /** 惰性视图为 true: 还没有为"取某一条"而把整段解出来过。 */
    public bool IsPaged => !_materializedAll && _parts.Exists(part => part.Slice is not null);

    /** 索引里剩下的事件总数(含实时追加, 不含已释放的前缀)。 */
    public long IndexedEvents
    {
        get
        {
            lock (_gate)
                return TotalLocked();
        }
    }

    public int Count
    {
        get
        {
            lock (_gate)
                return (int)TotalLocked();
        }
    }

    /**
     * 第 i 条: 序号/时刻/类型来自信封(查表), 负载留到真正访问 `Data` 时才解那一条记录。
     *
     * "从头扫到尾"因此不付任何解码代价; 视口里那几十条各解自己那一条。
     */
    public SessionEvent this[int index]
    {
        get
        {
            lock (_gate)
            {
                var (part, offset) = Locate(index);
                if (part.Owned is { } owned)
                    return owned[offset];
                List<SessionLogFrameCodec.Envelope> envelopes;
                try
                {
                    envelopes = EnvelopesOf(part);
                }
                catch (SessionEventUnavailableException) when (part.Owned is { } materialized)
                {
                    // 信封扫不出来但整段物化成功了(日志里带着重复序号的重放段: 索引按"收下的条数"记,
                    // 字节里的记录比它多): 按事件直接给, 不再走信封。
                    return materialized[offset];
                }
                if (offset >= envelopes.Count)
                    throw new SessionEventUnavailableException(
                        $"段 #{part.Start} 只有 {envelopes.Count} 条信封, 取不到第 {offset} 条");
                return EnvelopeEvent(part, envelopes[offset]);
            }
        }
    }

    /** 从 [index, index + count) 取一份**带负载**的物化副本: 折叠(投影)要读负载, 一次解一批。 */
    public IReadOnlyList<SessionEvent> Slice(int index, int count)
    {
        lock (_gate)
        {
            var available = (int)TotalLocked();
            var wanted = Math.Min(count, available - index);
            var batch = new List<SessionEvent>(Math.Max(wanted, 0));
            while (batch.Count < wanted)
            {
                var (part, offset) = Locate(index + batch.Count);
                var events = part.Owned ?? DecodePart(part);
                var take = Math.Min(wanted - batch.Count, events.Count - offset);
                if (take <= 0)
                    throw new SessionEventUnavailableException(
                        $"段 #{part.Start}({part.Count} 条) 解出来只有 {events.Count} 条, 取不到第 {index + batch.Count} 条");
                batch.AddRange(events.GetRange(offset, take));
            }
            return batch;
        }
    }

    /**
     * 从某条序号起, 把**它所在的那一帧**交回(带负载)。
     *
     * 帧是日志里最小的可解单位: 跳转/补页只该付这一帧的成本, 而不是整个切片的成本。
     */
    public IReadOnlyList<SessionEvent> ReadFrom(long fromSeq)
    {
        lock (_gate)
        {
            if (FindPart(fromSeq) is not { } part)
                return [];
            if (part.Owned is { } owned)
                return [.. owned.Skip((int)(fromSeq - part.Start))];
            // 先按"帧索引"直接找到这一条落在那一帧, 只解那一帧(帧内一次解压, 事件与信封共用同一份缓存)。
            if (FrameOf(part, fromSeq) is var frame and >= 0)
            {
                var events = new List<SessionEvent>();
                foreach (var sessionEvent in FrameEvents(part, frame))
                {
                    if (sessionEvent.Seq >= fromSeq)
                        events.Add(sessionEvent);
                }
                if (events.Count > 0)
                    return events;
            }
            List<SessionLogFrameCodec.Envelope> envelopes;
            try
            {
                envelopes = EnvelopesOf(part);
            }
            catch (SessionEventUnavailableException)
            {
                return [];
            }
            var start = EnvelopeIndex(envelopes, fromSeq);
            if (start < 0)
            {
                // 信封里没有这一条(相邻切片的重叠区被裁掉时会发生): 退回整段解码, 一条都不能少。
                var partIndex = _parts.IndexOf(part);
                var absolute = (int)((_offsets ??= BuildOffsets())[partIndex] + (fromSeq - part.Start));
                return Slice(absolute, part.Count - (int)(fromSeq - part.Start));
            }
            var fallbackFrame = envelopes[start].Frame;
            var fallbackEvents = new List<SessionEvent>();
            for (var index = start; index < envelopes.Count && envelopes[index].Frame == fallbackFrame; index += 1)
                fallbackEvents.Add(Load(part, envelopes[index]));
            return fallbackEvents;
        }
    }

    /** 这一段里每帧的位置(第一次访问时扫一次, 之后就是查表)。索引建不出来时返回 null。 */
    private static List<FrameSlot>? FrameIndexOf(Part part)
    {
        if (part.FrameIndex is { } cached)
            return cached;
        if (part.Slice is not { } slice)
            return null;
        try
        {
            var frames = SessionLogFrameCodec.EventFrames(slice.Bytes);
            var index = new FrameSlot[frames.Count];
            Parallel.For(0, frames.Count, slot =>
            {
                var frame = frames[slot];
                var (firstSeq, count) = SessionLogFrameCodec.Measure(slice.Bytes, frame);
                index[slot] = new FrameSlot(firstSeq, count, frame.Start, frame.End,
                    ZstdFrames.TryReadPlaintextSize(slice.Bytes.AsSpan(frame.Start, frame.End - frame.Start), out var size)
                        ? size
                        : 0);
            });
            var built = new List<FrameSlot>(index);
            part.FrameIndex = built;
            return built;
        }
        catch (Exception error) when (error is FormatException or InvalidOperationException or IOException)
        {
            return null;
        }
    }

    /** `seq` 落在第几帧; 找不到(段里没有这一条)时返回 -1。 */
    private static int FrameOf(Part part, long seq)
    {
        if (FrameIndexOf(part) is not { Count: > 0 } index)
            return -1;
        var low = 0;
        var high = index.Count - 1;
        var found = -1;
        while (low <= high)
        {
            var middle = (low + high) / 2;
            if (index[middle].FirstSeq <= seq)
            {
                found = middle;
                low = middle + 1;
            }
            else
            {
                high = middle - 1;
            }
        }
        if (found < 0)
            return -1;
        var slot = index[found];
        return seq < slot.FirstSeq + slot.Count ? found : -1;
    }

    /** 序号在该段信封里的位置(二分): 信封按序号严格递增。 */
    private static int EnvelopeIndex(List<SessionLogFrameCodec.Envelope> envelopes, long seq)
    {
        var low = 0;
        var high = envelopes.Count - 1;
        while (low <= high)
        {
            var middle = (low + high) / 2;
            if (envelopes[middle].Seq < seq)
            {
                low = middle + 1;
                continue;
            }
            if (envelopes[middle].Seq > seq)
            {
                high = middle - 1;
                continue;
            }
            return middle;
        }
        return -1;
    }

    /**
     * 从 index 起交出一批事件: 从它所在的那一帧起攒, 攒到写盘预算那么大的一块明文为止。
     *
     * "一批"因此总是这个量级的明文, 与日志的帧有多碎无关: 现代日志一帧就够一块;
     * 一条事件一帧的老日志则攒上千帧一堆。批别再按整段切片给 —— 一段可能装下整份历史的绝大部分事件,
     * 一次解出来的明文数组会落进大对象堆, 界面线程上的 GC 停顿因此明显变长。
     */
    public IReadOnlyList<SessionEvent> FramePart(int index)
    {
        lock (_gate)
        {
            if (index < 0 || index >= TotalLocked())
                return [];
            var (part, offset) = Locate(index);
            if (part.Owned is { } owned)
                return owned.GetRange(offset, owned.Count - offset);
            var seq = part.Start + offset;
            if (FrameIndexOf(part) is { Count: > 0 } frames && FrameOf(part, seq) is var first and >= 0)
            {
                var budget = (long)SessionLogFrameCodec.FramePlaintextBudget;
                var plaintext = 0L;
                var last = first;
                while (last < frames.Count && (last == first || plaintext < budget))
                {
                    plaintext += frames[last].Plaintext;
                    last += 1;
                }
                var bytes = part.Slice!.Bytes;
                var ranges = new List<ZstdFrames.FrameRange>(last - first);
                for (var slot = first; slot < last; slot += 1)
                    ranges.Add(new ZstdFrames.FrameRange(frames[slot].Start, frames[slot].End));
                var decoded = SessionLogFrameCodec.DecodeFrames(bytes, ranges);
                var events = new List<SessionEvent>(decoded.Count);
                foreach (var sessionEvent in decoded)
                {
                    if (sessionEvent.Seq >= seq)
                        events.Add(sessionEvent);
                }
                if (events.Count > 0)
                    return events;
            }
            // 帧索引建不出来(老日志/损坏): 退回整段解码, 一条都不能少。
            return Slice(index, part.Count - offset);
        }
    }

    /**
     * 从 index 起交出**剩下的这一段**(段 = 一次取回来的字节区间)。
     *
     * 批的单位由数据自己的分段决定: 投影边折边释放, 一次解一段正合适 —— 不设"一批多少条"这种策略数。
     */
    public IReadOnlyList<SessionEvent> SlicePart(int index)
    {
        lock (_gate)
        {
            if (index < 0 || index >= TotalLocked())
                return [];
            var (part, offset) = Locate(index);
            return Slice(index, part.Count - offset);
        }
    }
    /** 某条序号所在那一段的起点: 窗口化打开时,"常驻"就从这里开始(一段 = 一次取回来的字节区间)。 */
    public long StartOfSegment(long seq)
    {
        lock (_gate)
        {
            foreach (var part in _parts)
            {
                if (seq >= part.Start && seq < part.Start + part.Count)
                    return part.Start;
            }
            return 0;
        }
    }

    /**
     * 最后一帧的起点: 窗口化打开的常驻部分取这一帧。
     *
     * 帧是日志里最小的"可解、可校验、可重取"单位, 常驻一帧就够铺满一屏; 再多就是白解压。
     * 帧号来自只在信封扫描里读到的 `Frame`(一行一条记录), 不解任何负载。
     */
    public long StartOfLastFrame()
    {
        lock (_gate)
        {
            if (_parts.Count == 0)
                return 0;
            var part = _parts[^1];
            if (part.Slice is null)
                return part.Start;
            // 最后一帧的起点直接来自帧索引(只解压不建信封), 不必为"最后一帧"扫整段。
            if (FrameIndexOf(part) is { Count: > 0 } frameIndex)
                return frameIndex[^1].FirstSeq;
            List<SessionLogFrameCodec.Envelope> envelopes;
            try
            {
                envelopes = EnvelopesOf(part);
            }
            catch (SessionEventUnavailableException)
            {
                return part.Start;
            }
            if (envelopes.Count == 0)
                return part.Start;
            var frame = envelopes[^1].Frame;
            for (var index = envelopes.Count - 2; index >= 0; index -= 1)
            {
                if (envelopes[index].Frame != frame)
                    return envelopes[index + 1].Seq;
            }
            return envelopes[0].Seq;
        }
    }

    /** 实时追加: 与末段连续且已物化就并进去, 否则另起一段(截断后重写会走到这里)。 */
    public void Append(IReadOnlyList<SessionEvent> events)
    {
        lock (_gate)
        {
            foreach (var sessionEvent in events)
            {
                if (_parts.Count > 0 && _parts[^1] is { Slice: null } tail && tail.Owned is { } owned
                    && sessionEvent.Seq == tail.Start + tail.Count)
                {
                    owned.Add(sessionEvent);
                    tail.Count += 1;
                    continue;
                }
                _parts.Add(new Part(sessionEvent.Seq, 1, null, [sessionEvent]));
            }
            Invalidate();
        }
    }

    /**
     * 投影消费完的前缀: 放掉的条数从第一段头上扣掉, 段少了一段就整段删。
     *
     * 段头只放掉一部分时必须**就地挪起点**: 段内偏移与绝对位置靠 `Part.Start` 对齐,
     * 否则 `this[i]` 会退回到已经放掉的那几条上(表现为实时事件全被当成"已渲染"而丢掉)。
     */
    public void RemovePrefix(int count)
    {
        lock (_gate)
        {
            var left = count;
            while (left > 0 && _parts.Count > 0)
            {
                var head = _parts[0];
                if (left >= head.Count)
                {
                    left -= head.Count;
                    _releasedSeq = head.Start + head.Count;
                    _parts.RemoveAt(0);
                    continue;
                }
                if (head.Owned is { } owned)
                    owned.RemoveRange(0, left);
                head.Envelopes = null;
                head.Loaded = null;
                head.Start += left;
                head.Count -= left;
                _releasedSeq = head.Start;
                left = 0;
            }
            Invalidate();
        }
    }

    /** 就地截断(撤回): 丢掉序号 >= keepEventCount 的事件。 */
    public void TrimFrom(long keepEventCount)
    {
        lock (_gate)
        {
            while (_parts.Count > 0)
            {
                var last = _parts[^1];
                if (last.Start >= keepEventCount)
                {
                    _parts.RemoveAt(_parts.Count - 1);
                    continue;
                }
                var keepCount = (int)Math.Min(last.Count, keepEventCount - last.Start);
                if (keepCount < last.Count)
                {
                    if (last.Owned is { } owned)
                        owned.RemoveRange(keepCount, owned.Count - keepCount);
                    last.Envelopes = null;
                    last.Loaded = null;
                    last.Count = keepCount;
                }
                break;
            }
            Invalidate();
        }
    }

    /** 从 index 起这一段是不是已经物化(取它不必解压): 小会话/增量据此同步取, 不为它另起线程。 */
    public bool IsDecodedAt(int index)
    {
        lock (_gate)
        {
            if (index < 0 || index >= TotalLocked())
                return false;
            var (part, _) = Locate(index);
            return part.Slice is null || part.Owned is not null;
        }
    }

    /** 这一段的只读信封(第一次访问时扫一次)。扫的是明文, 但一条负载都不建。 */
    private List<SessionLogFrameCodec.Envelope> EnvelopesOf(Part part)
    {
        if (part.Envelopes is { } cached)
            return cached;
        try
        {
            var envelopes = SessionLogFrameCodec.ReadEnvelopes(part.Slice!.Bytes, part.Start, part.Start + part.Count);
            if (envelopes.Count != part.Count)
                throw new FormatException($"段 #{part.Start} 应有 {part.Count} 条, 信封扫出 {envelopes.Count} 条");
            part.Envelopes = envelopes;
            return envelopes;
        }
        catch (Exception error) when (IsUnreadable(error))
        {
            // 索引与字节对不上: 退回物化**这一段**(不是整份日志), 再按事件取。
            DecodePart(part);
            throw new SessionEventUnavailableException(
                $"段 #{part.Start}({part.Count} 条)的信封扫不出来, 已退回整段物化: {error.Message}", error);
        }
    }

    /** 让一条信封变成事件: 序号/时刻/类型现成, 负载等真正访问时解那一条记录。 */
    private SessionEvent EnvelopeEvent(Part part, SessionLogFrameCodec.Envelope envelope)
    {
        part.Loaded ??= [];
        if (part.Loaded.TryGetValue(envelope.Seq, out var cached) && cached.TryGetTarget(out var alive))
            return alive;
        var sessionEvent = SessionEvent.Deferred(envelope.Seq, envelope.Type, envelope.Time, () => Load(part, envelope));
        part.Loaded[envelope.Seq] = new WeakReference<SessionEvent>(sessionEvent);
        return sessionEvent;
    }

    /**
     * 按序号取一条事件; 不在索引里(前缀已释放/缺口)时返回 null。
     *
     * 只解它所在的那一帧, 不扫整段信封: 打开后给投影缓存取锚点、给编辑器视图取回合号都只需要这一条,
     * 而整段信封要把这一段所有帧都解压一遍。
     */
    public SessionEvent? Find(long seq)
    {
        lock (_gate)
        {
            if (FindPart(seq) is not { } part)
                return null;
            if (part.Owned is { } owned)
            {
                var offset = (int)(seq - part.Start);
                return offset >= 0 && offset < owned.Count ? owned[offset] : null;
            }
            if (FrameOf(part, seq) is var frame and >= 0)
            {
                foreach (var sessionEvent in FrameEvents(part, frame))
                    if (sessionEvent.Seq == seq)
                        return sessionEvent;
            }
            return null;
        }
    }

    /** 从尾部找最后一条该类型的事件: 类型就在信封里, 不为它把每条事件的负载都解出来。 */
    public SessionEvent? FindLastType(string type)
    {
        lock (_gate)
        {
            for (var partIndex = _parts.Count - 1; partIndex >= 0; partIndex -= 1)
            {
                var part = _parts[partIndex];
                if (part.Owned is { } owned)
                {
                    for (var index = owned.Count - 1; index >= 0; index -= 1)
                        if (owned[index].Type == type)
                            return owned[index];
                    continue;
                }
                List<SessionLogFrameCodec.Envelope> envelopes;
                try
                {
                    envelopes = EnvelopesOf(part);
                }
                catch (SessionEventUnavailableException)
                {
                    continue;
                }
                for (var index = envelopes.Count - 1; index >= 0; index -= 1)
                    if (envelopes[index].Type == type)
                        return EnvelopeEvent(part, envelopes[index]);
            }
            return null;
        }
    }

    /**
     * 放掉各段已解码的缓存(索引与压缩字节都还在, 之后要哪条再按帧解)。
     *
     * 投影每消费完一批就调它: 常驻的已解析事件于是只与"当前这一批"有关, 而不是整份日志那么多。
     * 没有切片支撑的段(实时追加/补洞/整段快照)不清 —— 那里的事件就是唯一副本。
     */
    public void ReleaseDecoded()
    {
        lock (_gate)
        {
            foreach (var part in _parts)
            {
                if (part.Slice is null)
                    continue;
                part.Owned = null;
                part.Envelopes = null;
                part.Frames = null;
                part.FrameSeqs = null;
                part.Loaded = null;
            }
        }
    }

    /**
     * 解出信封指向的那一条记录(打包行会带出整块成员), 找出这一条。
     *
     * 一帧解出来是一段**按序号连续**的事件(打包行还会一次带出几个成员), 所以先按"序号 → 事件"查,
     * 不再从帧头线性扫一遍: 一帧里可能只有一条 chunk 打包行, 它展开后是成百上千条事件, 逐条扫就是
     * O(帧内条数²), 取最后一帧时会从毫秒级退化到分钟级。
     * 帧内不连续(损坏或压缩块跨帧)时退回线性查找, 保证行为不变。
     */
    private SessionEvent Load(Part part, SessionLogFrameCodec.Envelope envelope)
    {
        try
        {
            var frameEvents = FrameEvents(part, envelope.Frame);
            if (FromFrameIndex(part, envelope.Frame, envelope.Seq) is { } indexed)
                return indexed;
            foreach (var sessionEvent in frameEvents)
            {
                if (sessionEvent.Seq == envelope.Seq)
                    return sessionEvent;
            }
            throw new FormatException($"记录里没有 #{envelope.Seq}");
        }
        catch (Exception error) when (IsUnreadable(error))
        {
            // 只物化**这一段**: 整份日志物化会把一次跳转变成"把整段历史解压一遍"。
            DecodePart(part);
            var offset = (int)(envelope.Seq - part.Start);
            var owned = part.Owned ?? throw new SessionEventUnavailableException(
                $"段 #{part.Start} 的第 #{envelope.Seq} 条解不出来, 整段物化也没能修好: {error.Message}", error);
            return owned[offset];
        }
    }

    /**
     * 这一帧解出来的事件(按帧缓存)。
     *
     * 一条事件的负载要读出来时, 解的是**它所在的那一帧**; 同一帧里的下一次读直接命中缓存。
     * 逐条 `DecodeRecord` 会对同一帧反复解压(一帧几百条 = 几百次解压), 渲染一屏就变成几秒。
     */
    private List<SessionEvent> FrameEvents(Part part, int frame)
    {
        part.Frames ??= [];
        if (part.Frames.TryGetValue(frame, out var cached))
            return cached;
        var decoded = new List<SessionEvent>(SessionLogFrameCodec.DecodeFrame(part.Slice!.Bytes, frame, part.Start));
        part.Frames[frame] = decoded;
        // 序号索引也一起建好: 一帧几千条时逐条线性找是 O(帧内条数²)。
        part.FrameSeqs ??= [];
        var seqs = new Dictionary<long, SessionEvent>(decoded.Count);
        foreach (var sessionEvent in decoded)
            seqs[sessionEvent.Seq] = sessionEvent;
        part.FrameSeqs[frame] = seqs;
        return decoded;
    }

    /** 帧内按序号取(建过的索引): 取不到就返回 null, 由调用方决定退回哪条老路。 */
    private static SessionEvent? FromFrameIndex(Part part, int frame, long seq)
        => part.FrameSeqs is { } frames && frames.TryGetValue(frame, out var seqs) && seqs.TryGetValue(seq, out var hit)
            ? hit
            : null;

    /** 整段解码(折叠要读负载): 每段解一次, 结果留着供 `Slice` 与按需负载共用。 */
    private List<SessionEvent> DecodePart(Part part)
    {
        if (part.Owned is { } owned)
            return owned;
        var slice = part.Slice ?? throw new InvalidOperationException($"段 #{part.Start} 既没有切片也没有事件");
        // 结果直接收进按条数开好的列表(一趟): 先把整段拼成一个列表再筛一遍, 在百万条的会话上等于多搬一道内存。
        var decoded = new List<SessionEvent>(part.Count);
        try
        {
            // 帧级并行解析: 一条事件一帧的日志上逐帧串行解压是整段投影里最贵的一段,
            // 与整段读取(ParseWhole)走同一条路; 帧头没声明明文长度或损伤时按异常退回整段物化。
            foreach (var sessionEvent in SessionLogSliceParser.ParseParallel(slice.Bytes, slice.FromSeq))
            {
                if (sessionEvent.Seq < part.Start || sessionEvent.Seq >= part.Start + part.Count)
                    continue;
                decoded.Add(sessionEvent);
            }
            if (decoded.Count != part.Count)
                throw new FormatException($"段 #{part.Start} 应有 {part.Count} 条, 解出 {decoded.Count} 条");
        }
        catch (Exception error) when (IsUnreadable(error))
        {
            try
            {
                MaterializeAll();
            }
            catch (Exception fatal) when (IsUnreadable(fatal))
            {
                throw new SessionEventUnavailableException(
                    $"段 #{part.Start}({part.Count} 条)解不出来, 整段物化也没能修好: {fatal.Message}", fatal);
            }
            return part.Owned!;
        }
        part.Owned = decoded;
        return decoded;
    }

    private static bool IsUnreadable(Exception error)
        => error is FormatException or InvalidOperationException or IOException;

    /** 兜底: 把每一段都解出来, 之后按老路径(整段物化)继续。 */
    private void MaterializeAll()
    {
        if (_materializedAll)
            return;
        _materializedAll = true;
        foreach (var part in _parts)
        {
            if (part.Owned is not null)
                continue;
            var decoded = new List<SessionEvent>(part.Count);
            foreach (var batch in SessionLogSliceParser.ParseBatches(part.Slice!.Bytes, part.Slice.FromSeq))
            {
                foreach (var sessionEvent in batch)
                {
                    if (sessionEvent.Seq < part.Start || sessionEvent.Seq >= part.Start + part.Count)
                        continue;
                    decoded.Add(sessionEvent);
                }
            }
            if (decoded.Count != part.Count)
                throw new SessionEventUnavailableException(
                    $"段 #{part.Start} 应有 {part.Count} 条, 整段物化得到 {decoded.Count} 条");
            part.Owned = decoded;
            part.Slice = null;
            part.Envelopes = null;
            part.Loaded = null;
        }
    }

    /** 绝对位置 -> (段, 段内偏移): 前缀和 + 二分。 */
    private (Part Part, int Offset) Locate(int absolute)
    {
        if (absolute < 0)
            throw new ArgumentOutOfRangeException(nameof(absolute), "会话历史的下标不能是负数");
        var offsets = _offsets ??= BuildOffsets();
        var low = 0;
        var high = offsets.Length - 1;
        while (low <= high)
        {
            var middle = (low + high) / 2;
            if (absolute < offsets[middle])
            {
                high = middle - 1;
                continue;
            }
            if (middle + 1 < offsets.Length && absolute >= offsets[middle + 1])
            {
                low = middle + 1;
                continue;
            }
            return (_parts[middle], (int)(absolute - offsets[middle]));
        }
        throw new ArgumentOutOfRangeException(nameof(absolute), $"下标 {absolute} 超出会话历史({Count} 条)");
    }

    /** 结构变了(追加/释放前缀/截断): 前缀和与总数一起重算 —— 总数不能靠定位时顺手刷新, 它被 Count 直接读。 */
    private void Invalidate()
    {
        _offsets = null;
        var total = 0L;
        foreach (var part in _parts)
            total += part.Count;
        _total = total;
    }

    /** 每段的绝对起始下标(= 段内偏移的基准); 任何结构变化(追加/释放前缀/截断)都作废缓存。 */
    private long[] BuildOffsets()
    {
        var offsets = new long[_parts.Count];
        var running = 0L;
        for (var index = 0; index < _parts.Count; index += 1)
        {
            offsets[index] = running;
            running += _parts[index].Count;
        }
        return offsets;
    }

    private long TotalLocked() => _total;

    public IEnumerator<SessionEvent> GetEnumerator()
    {
        for (var index = 0; index < Count; index += 1)
            yield return this[index];
    }

    System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
}

/** 一段历史解不出来(日志本身不可读): 调用方据此报给用户, 而不是显示半段历史。 */
public sealed class SessionEventUnavailableException(string message, Exception? inner = null) : Exception(message, inner);