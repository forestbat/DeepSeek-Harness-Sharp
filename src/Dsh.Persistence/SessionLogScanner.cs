using Dsh.Core;

namespace Dsh.Persistence;

internal sealed record SessionLogScan(
    SessionHeader Meta,
    long InheritedEventCount,
    List<SessionEvent> Events,
    long CommittedBytes,
    LogDamage Damage);

/**
 * 逐行解析会话日志的已提交区。
 *
 * 容错是硬要求: 一条记录读不出来(跨版本 codec 漂移、半行、被外部工具改坏)不能让整份会话打不开 ——
 * 打开一个降级的会话比打不开更有价值。所以这里把读不出来的记录记成 LogDamage 并跳过, 绝不抛异常;
 * 只要出现过损伤, 整个事件的 seq 就不再可信, 收尾时统重编号成 0..n-1(Session 要求 seq 从 0 连续)。
 *
 * 分两段: **解码**(每条记录解成自己的信封, 可按块并行)与**校验**(顺序走一遍判序号连续性与落后重放)。
 * 校验要知道"前面已经收下多少条", 那是顺序信息; 解码不需要, 所以并行只发生在解码上。
 */
internal sealed class SessionLogScanner
{
    private const byte Newline = (byte)'\n';
    /** 最小的并行粒度: 明文短于这个就不值得开线程。 */
    private const int ParallelFloorBytes = 4 << 20;

    private readonly List<byte> _fragment = [];
    private readonly long _seqBase;
    private List<SessionEvent> _events = [];
    private bool _finished;
    private LogDamage _damage = LogDamage.None;
    /** 到目前为止收下的事件总数(含已经取走的部分): 序号连续性与落后重放的判据都靠它, 不是 _events.Count。 */
    private long _taken;
    /** 已经被取走的事件数(见 TakeEvents): 收尾重编号要按它给出绝对下标。 */
    private long _released;
    /** 非空时事件不持有明文切片, 负载按这个来源回读(见 FramePayloadSource)。 */
    private readonly ISessionEventSource? _payloadSource;

    /**
     * seqBase: 扫描起点对应的绝对 seq。缺页重读拿到的是一段中间帧, 它本来就从中途开始,
     * 不能按"seq 必须从 0 开始"判损伤, 也不能在损伤时重编号(窗口要按绝对 seq 过滤)。
     *
     * payloadSource: 给了就不让事件持有明文切片 —— 解压出来的这块明文用完即可被回收,
     * 负载等真正访问时按序号回读。整份日志留在内存里的场景(全量打开)用它,
     * 一次只读一小段、读完还要继续用的场景(窗口读/切片)不给, 让事件直接攥着切片。
     */
    public SessionLogScanner(ReadOnlySpan<byte> headerRecord, long seqBase = 0, ISessionEventSource? payloadSource = null)
    {
        _seqBase = seqBase;
        _payloadSource = payloadSource;
        var parsed = SessionLogHeader.ParseHeaderRecord(headerRecord);
        Meta = parsed.Meta;
        InheritedEventCount = parsed.InheritedEventCount;
        InputBytes = headerRecord.Length;
        CommittedBytes = headerRecord.Length;
    }

    public SessionHeader Meta { get; }
    public long InheritedEventCount { get; private set; }
    public long InputBytes { get; private set; }

    /** 最后一个完整、可解析记录的结束位置; 只在没有损伤时用作"尾部半帧"的截断点。 */
    public long CommittedBytes { get; private set; }

    public LogDamage Damage => _damage;

    /**
     * 喂一段明文。传进来的是**这一段的拥有者**(数组或数组切片), 而不是裸 span:
     * 解出来的事件只留下"它在那块明文里的位置", 负载等真正用到时再解 —— 于是这块明文必须活得和事件一样久。
     */
    public void Write(ReadOnlyMemory<byte> chunk)
    {
        if (_finished) throw new InvalidOperationException("cannot write to a finished session log scanner");
        var chunkStart = InputBytes;
        InputBytes += chunk.Length;
        List<SessionEvent> decoded = [];
        List<Row> rows = [];
        var tail = Decode(chunk, chunkStart, [.. _fragment], decoded, rows);
        _fragment.Clear();
        _fragment.AddRange(tail);
        Validate(decoded, rows);
    }

    /**
     * 一次喂入整份明文并**按块并行**解码。
     *
     * 逐行解析是全量读里最后一段只在单核上跑的工作: 一百万条记录逐条扫信封。记录之间没有依赖,
     * 每条各自解成自己的信封; 序号连续性与落后重放的判定留给随后的顺序校验, 结果与逐行喂完全一致。
     *
     * 块边界一定落在换行符之后, 所以块内不会出现"上一块剩下的半行": 碎片只可能出现在整份明文的末尾,
     * 而它由最后一块交回来。块之间因此不共享任何可变状态。
     */
    public void WriteAll(ReadOnlyMemory<byte> plain)
    {
        if (_finished) throw new InvalidOperationException("cannot write to a finished session log scanner");
        if (_fragment.Count > 0 || plain.Length < ParallelFloorBytes * 2)
        {
            Write(plain);
            return;
        }
        var chunkStart = InputBytes;
        InputBytes += plain.Length;
        var workers = Math.Min(Environment.ProcessorCount, plain.Length / ParallelFloorBytes);
        var starts = new int[workers + 1];
        for (var worker = 0; worker <= workers; worker += 1)
            starts[worker] = worker == workers
                ? plain.Length
                : BoundaryOf(plain.Span, (int)((long)plain.Length * worker / workers));
        var decodedParts = new List<SessionEvent>[workers];
        var rowParts = new List<Row>[workers];
        var tails = new byte[workers][];
        var blocks = new Task[workers];
        for (var worker = 0; worker < workers; worker += 1)
        {
            var index = worker;
            var slice = plain[starts[index]..starts[index + 1]];
            var start = chunkStart + starts[index];
            blocks[index] = Task.Run(() =>
            {
                decodedParts[index] = [];
                rowParts[index] = [];
                tails[index] = Decode(slice, start, [], decodedParts[index], rowParts[index]);
            });
        }
        Task.WaitAll(blocks);
        if (tails[^1].Length > 0)
            _fragment.AddRange(tails[^1]);
        Merge(decodedParts, rowParts);
    }

    /** 让块从行边界之后开始: 往回退到上一个换行符之后; 文件开头没有上一行, 保留起点。 */
    private static int BoundaryOf(ReadOnlySpan<byte> plain, int from)
    {
        if (from <= 0)
            return 0;
        var newline = plain[..from].LastIndexOf(Newline);
        return newline < 0 ? 0 : newline + 1;
    }

    /** 把各块的解码结果按块序接成一份, 行偏移跟着平移, 然后顺序校验。 */
    private void Merge(List<SessionEvent>[] decodedParts, List<Row>[] rowParts)
    {
        var total = 0;
        foreach (var part in decodedParts)
            total += part.Count;
        var events = new List<SessionEvent>(total);
        var rows = new List<Row>(total);
        for (var worker = 0; worker < decodedParts.Length; worker += 1)
        {
            var offset = events.Count;
            events.AddRange(decodedParts[worker]);
            foreach (var row in rowParts[worker])
                rows.Add(row with { Start = row.Start + offset });
        }
        Validate(events, rows);
    }

    /**
     * 按帧喂入整份明文, **帧之间并行解码**, 返回每帧解出的事件条数。
     *
     * 帧边界只落在行边界上(切帧是按行切的), 所以每一帧都是一份自洽的明文: 各帧各自解成自己的信封,
     * 互不依赖。逐行解析是全量读里最后一段只在单核上跑的工作(一百万条记录逐条扫信封), 并行之后
     * 只剩一次顺序校验 —— 而校验的判定与逐帧顺序喂完全相同。
     *
     * 条数按帧返回: 重建帧索引要的就是它, 从前是"喂一帧、问一次 Checkpoint"。
     * 逐帧的结果缓冲按**字节预算**分块, 不按帧: 一条事件一帧的日志有上百万帧,
     * 每帧一个 List 就是上百万个对象(实测让 383MB 那份多出 30% 的分配)。
     */
    public int[] WriteFrames(IReadOnlyList<ReadOnlyMemory<byte>> frames)
    {
        if (_finished) throw new InvalidOperationException("cannot write to a finished session log scanner");
        if (_fragment.Count > 0)
            throw new InvalidOperationException("cannot feed whole frames after a partial line is buffered");
        var counts = new int[frames.Count];
        var starts = new long[frames.Count];
        var offset = InputBytes;
        for (var slot = 0; slot < frames.Count; slot += 1)
        {
            starts[slot] = offset;
            offset += frames[slot].Length;
        }
        InputBytes = offset;
        var groups = GroupByBudget(frames);
        var decodedParts = new List<SessionEvent>[groups.Count];
        var rowParts = new List<Row>[groups.Count];
        if (groups.Count == 1)
        {
            DecodeFrames(frames, starts, counts, 0, frames.Count, out decodedParts[0], out rowParts[0]);
        }
        else
        {
            var blocks = new Task[groups.Count];
            for (var group = 0; group < groups.Count; group += 1)
            {
                var index = group;
                var (from, to) = groups[index];
                blocks[index] = Task.Run(() => DecodeFrames(frames, starts, counts, from, to,
                    out decodedParts[index], out rowParts[index]));
            }
            Task.WaitAll(blocks);
        }
        var all = new List<SessionEvent>();
        var rows = new List<Row>();
        for (var group = 0; group < groups.Count; group += 1)
        {
            var shift = all.Count;
            all.AddRange(decodedParts[group]);
            foreach (var row in rowParts[group])
                rows.Add(row with { Start = row.Start + shift });
        }
        Validate(all, rows);
        return counts;
    }

    /** 把帧切成若干组, 每组明文总量大致相当: 并行度按 CPU 核数, 组数不超过它。 */
    private static List<(int From, int To)> GroupByBudget(IReadOnlyList<ReadOnlyMemory<byte>> frames)
    {
        var groups = new List<(int From, int To)>();
        var total = 0L;
        foreach (var frame in frames)
            total += frame.Length;
        var wanted = (int)Math.Min(Environment.ProcessorCount, Math.Max(1, total / ParallelFloorBytes));
        var from = 0;
        var target = total / Math.Max(1, wanted);
        var accumulated = 0L;
        for (var slot = 0; slot < frames.Count; slot += 1)
        {
            accumulated += frames[slot].Length;
            if (accumulated < target || groups.Count == wanted - 1 || slot + 1 == frames.Count)
                continue;
            groups.Add((from, slot + 1));
            from = slot + 1;
            accumulated = 0;
        }
        if (from < frames.Count)
            groups.Add((from, frames.Count));
        return groups;
    }

    /** 解 [from, to) 这些帧, 顺手记下每帧解出多少条。 */
    private void DecodeFrames(IReadOnlyList<ReadOnlyMemory<byte>> frames, long[] starts, int[] counts,
        int from, int to, out List<SessionEvent> decoded, out List<Row> rows)
    {
        decoded = [];
        rows = [];
        for (var slot = from; slot < to; slot += 1)
        {
            var before = rows.Count == 0 ? 0 : rows[^1].Start + rows[^1].Count;
            var frame = frames[slot];
            var start = starts[slot];
            var span = frame.Span;
            var lineStart = 0;
            while (true)
            {
                var newline = span[lineStart..].IndexOf(Newline);
                if (newline < 0) break;
                DecodeRow(frame.Slice(lineStart, newline), start + lineStart, decoded, rows);
                lineStart += newline + 1;
            }
            if (lineStart < span.Length)
                DecodeRow(frame[lineStart..], start + lineStart, decoded, rows);
            counts[slot] = decoded.Count - before;
        }
    }

    public (long InputBytes, long CommittedBytes, long EventCount) Checkpoint()
        => (InputBytes, CommittedBytes, _taken);

    /**
     * 取走到目前为止收下的事件, 扫描器随后从头攒下一批。
     *
     * 逐帧解析用: 一帧解出来就交给调用方(投影)消费, 消费完这一批就能被回收,
     * 于是同一时刻常驻的已解析事件只有一批, 而不是整段日志那么多。
     * 序号连续性与损伤判定不受影响 —— 它们看的是 _taken(累计收下多少), 不是手上还剩多少。
     */
    public IReadOnlyList<SessionEvent> TakeEvents()
    {
        if (_events.Count == 0)
            return [];
        var taken = _events;
        _released += taken.Count;
        _events = [];
        return taken;
    }

    public SessionLogScan Finish()
    {
        _finished = true;
        if (_fragment.Count > 0)
        {
            // 尾部半行: 断电或被杀时写了一半的记录。
            _damage = _damage.Plus(1, InputBytes - _fragment.Count, CommittedBytes);
            _fragment.Clear();
        }
        if (_damage.Any && _seqBase == 0) Normalize();
        return new SessionLogScan(Meta, InheritedEventCount, _events, CommittedBytes, _damage);
    }

    /** 一条已解码的记录: 它在 decoded 里覆盖的事件段、它在日志里的起止字节、以及它是否解不出来。 */
    private readonly record struct Row(int Start, int Count, long StartByte, long EndByte, bool Failed);

    /**
     * 逐行解码 [chunk], 产出事件表与行表, 返回末尾那半行(没有换行符的尾巴; 没有就返回空数组)。
     *
     * **可并行**: 它不读"前面已经收下多少条"这类顺序状态, 也不改任何共享字段 ——
     * 上一块剩下的半行由调用方按块序拼进来, 本块末尾的半行由返回值交回。
     */
    private byte[] Decode(ReadOnlyMemory<byte> chunk, long chunkStart, byte[] carried,
        List<SessionEvent> decoded, List<Row> rows)
    {
        var span = chunk.Span;
        var lineStart = 0;
        if (carried.Length > 0)
        {
            var newline = span.IndexOf(Newline);
            if (newline < 0)
            {
                var whole = new byte[carried.Length + span.Length];
                carried.CopyTo(whole, 0);
                span.CopyTo(whole.AsSpan(carried.Length));
                return whole;
            }
            var merged = new byte[carried.Length + newline];
            carried.CopyTo(merged, 0);
            span[..newline].CopyTo(merged.AsSpan(carried.Length));
            DecodeRow(merged, chunkStart - carried.Length, decoded, rows);
            lineStart = newline + 1;
        }
        while (true)
        {
            var newline = span[lineStart..].IndexOf(Newline);
            if (newline < 0) break;
            DecodeRow(chunk.Slice(lineStart, newline), chunkStart + lineStart, decoded, rows);
            lineStart += newline + 1;
        }
        return lineStart < span.Length ? span[lineStart..].ToArray() : [];
    }

    /** 解一条记录, 追加成一行(损伤位置记成这一行的起点)。 */
    private void DecodeRow(ReadOnlyMemory<byte> line, long startByte, List<SessionEvent> decoded, List<Row> rows)
    {
        var start = decoded.Count;
        try
        {
            var count = ChunkRows.DecodeStorageRecord(line, decoded, _payloadSource);
            rows.Add(new Row(start, count, startByte, startByte + line.Length + 1, false));
        }
        catch (Exception)
        {
            // 读不出来就是损伤, 不是"整份日志有毒"; 记下位置继续读后面的记录。
            rows.Add(new Row(start, 0, startByte, startByte + line.Length + 1, true));
        }
    }

    /**
     * 顺序校验: 与逐行喂时的判定逐条相同。
     *
     * 只在**没有损伤**时判序号连续性: 一旦出现损伤, seq 就不可信了, 之后的行原样收下, 收尾统一重编号。
     * 解不出来的行记损伤并跳过; 整块都落在已提交区间内的是落后重放, 整块丢弃。
     */
    private void Validate(List<SessionEvent> decoded, List<Row> rows)
    {
        foreach (var row in rows)
        {
            if (row.Failed)
            {
                _damage = _damage.Plus(1, row.StartByte, CommittedBytes);
                continue;
            }
            if (row.Count == 0)
            {
                CommittedBytes = row.EndByte;
                continue;
            }
            if (_damage.Any)
            {
                AddRange(decoded, row);
                continue;
            }
            if (IsStaleReplay(decoded, row))
            {
                CommittedBytes = row.EndByte;
                continue;
            }
            if (IsContiguous(decoded, row))
            {
                AddRange(decoded, row);
                CommittedBytes = row.EndByte;
                continue;
            }
            // 序号断裂同样只是损伤: 这一行仍收下, 之后不再判连续性, 收尾统一重编号。
            _damage = _damage.Plus(1, row.StartByte, CommittedBytes);
            AddRange(decoded, row);
        }
    }

    private void AddRange(List<SessionEvent> decoded, Row row)
    {
        for (var index = row.Start; index < row.Start + row.Count; index += 1)
            _events.Add(decoded[index]);
        _taken += row.Count;
    }

    /** 这一行的序号是否接着前面的走(不消费 _taken, 由 AddRange 统一推进)。 */
    private bool IsContiguous(List<SessionEvent> decoded, Row row)
    {
        for (var index = 0; index < row.Count; index += 1)
            if (decoded[row.Start + index].Seq != _seqBase + _taken + index)
                return false;
        return true;
    }

    /**
     * 落后的重放块: 另一个写入者带着落后于已提交区间的序号, 把同一段历史又追加了一遍。
     * 整块都落在已提交区间内才认定为重放并整体丢弃; 与已提交区间交错则是损伤, 交给上面的判定。
     */
    private bool IsStaleReplay(List<SessionEvent> decoded, Row row)
        => decoded[row.Start].Seq < _seqBase + _taken
            && decoded[row.Start + row.Count - 1].Seq < _seqBase + _taken;

    /**
     * 损伤之后的重编号: 事件必须 0..n-1 连续(Session 的构造契约), 同时把 seed 切点夹到事件数以内,
     * 否则 Session 会因为"继承事件数超过日志长度"拒绝构造。
     */
    private void Normalize()
    {
        for (var index = 0; index < _events.Count; index += 1)
        {
            if (_events[index].Seq != _released + index)
                _events[index] = _events[index] with { Seq = _released + index };
        }
        if (InheritedEventCount > _taken)
            InheritedEventCount = _taken;
    }
}

internal static class SessionLogScannerCompat
{
    public static SessionLogScan ScanLog(byte[] buffer)
    {
        var headerEnd = Array.IndexOf(buffer, (byte)'\n');
        if (headerEnd < 0) throw new FormatException("empty or header-less session log");
        var scanner = new SessionLogScanner(buffer.AsSpan(0, headerEnd + 1));
        scanner.WriteAll(buffer.AsMemory(headerEnd + 1));
        return scanner.Finish();
    }
}
