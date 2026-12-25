using System.Collections.Concurrent;
using System.Globalization;
using Dsh.Core;
using Dsh.Llm;

namespace Dsh.Persistence.Database;

/** 会话日志库里的一行(读出来的头与计数)。 */
internal sealed record LogRow(
    SessionHeader Header,
    long InheritedEventCount,
    long Generation,
    long DurabilitySeq,
    long FrameBytes,
    long Revision,
    byte[] HeaderFrame);

/**
 * 数据库后端: 一个中心一个本地库, 会话日志是"一行头 + 若干行帧"。
 *
 * 与 JSONL 后端的分工是同一份契约下的两种实现: 这里的事务替掉了写票、帧索引自愈、尾巴修复与尾锁
 * (`plans/会话持久化-数据库后端方案-2026-11-27.md` §4), 序号仍由句柄发、仍以库里的条数为准。
 */
public sealed partial class DatabaseSessionPersistence : ISessionPersistence, IDisposable
{
    public event Action<SessionId>? Deleted;
    private const string SelectRow =
        "SELECT session_id, generation, durability_seq, frame_bytes, revision, header_frame FROM log WHERE session_id = ?1";
    private const string SelectRows =
        "SELECT session_id, generation, durability_seq, frame_bytes, revision, header_frame FROM log";

    private readonly string _dbPath;
    private readonly EventStoreOptions _storeOptions;
    private readonly object _gate = new();
    private readonly Dictionary<SessionId, PendingSession> _pending = [];
    private readonly Dictionary<SessionId, DatabaseSessionHandle> _writers = [];
    private readonly HashSet<DatabaseSessionHandle> _handles = [];
    /** 每个会话"帧序号 → 日志字节区间"的索引: 帧只追加, 建一次后随提交增量延长。 */
    private readonly ConcurrentDictionary<SessionId, FrameOffsetIndex> _byteIndexes = new();
    private EventStore? _store;
    private int _pendingCounter;
    private bool _disposed;

    public DatabaseSessionPersistence(
        string databasePath,
        EventStoreOptions? storeOptions = null,
        DatabaseWriteBatch? writeBatch = null,
        bool packChunks = true,
        Action<string>? warn = null)
    {
        _dbPath = Path.GetFullPath(databasePath);
        _storeOptions = storeOptions ?? EventStoreOptions.Default;
        WriteBatch = writeBatch ?? DatabaseWriteBatch.Default;
        PackChunks = packChunks;
        Warn = warn;
    }

    internal DatabaseWriteBatch WriteBatch { get; }

    internal bool PackChunks { get; }

    internal Action<string>? Warn { get; }

    /** 本节点身份: 库首次打开时生成并记住。 */
    public string NodeId => Store.NodeId;

    public string DatabasePath => _dbPath;

    /** 引擎版本(原生库自带): 只用于启动日志与自检。 */
    public string EngineVersion => Store.EngineVersion;

    /**
     * 打开库并返回引擎版本; 库文件被别的进程持有时按退避重试到 deadline。
     *
     * 归属进程在启动时调用, 让"库被别人占着"在启动阶段就有结论 —— 否则第一个暴露它的
     * 是用户点开会话那一刻的 resume 失败, 报出来的是无关的"没有会话后端"。
     */
    internal string OpenWithRetry(DateTimeOffset deadline, Action<TimeSpan, SessionDatabaseException>? onRetry = null)
    {
        var delay = TimeSpan.FromMilliseconds(200);
        while (true)
        {
            try
            {
                return EngineVersion;
            }
            catch (SessionDatabaseException error) when (error.IsFileLocked && DateTimeOffset.UtcNow + delay <= deadline)
            {
                onRetry?.Invoke(delay, error);
                Thread.Sleep(delay);
                delay = TimeSpan.FromMilliseconds(Math.Min(2000, delay.TotalMilliseconds * 2));
            }
        }
    }

    internal EventStore Store
    {
        get
        {
            lock (_gate)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                if (_store is { } existing)
                    return existing;
                _store = EventStore.Open(_dbPath, _storeOptions, Warn);
                // 上次写不进去而另存的那几段帧: 先收回来, 再让调用方看到"少了一截"的会话。
                ReplayPendingEscrow();
                return _store;
            }
        }
    }

    /** 提交次数与批次数(打点用)。 */
    internal (long Commits, long Batches) CommitCounters => (Store.Lanes.CommitCount, Store.Lanes.BatchCount);

    internal void Commit(CommitBatch batch)
    {
        Store.Commit(batch);
        if (batch.Frames.Count > 0 && _byteIndexes.TryGetValue(batch.SessionId, out var index))
            index.Append(batch.StartByte, batch.Frames);
        // 首次落库之后会话就不再是"内存待写"了: 不摘掉这一项, 之后再 Open(Write) 会一直判成"已被占用"。
        if (batch.Init is not null)
        {
            lock (_gate)
                _pending.Remove(batch.SessionId);
        }
    }

    /** 首段落库时那一行的内容: 头字段展开成列, 头帧与 JSONL 后端同构。 */
    internal LogRowInit BuildLogRow(SessionHeader header, long inheritedEventCount, long generation) => new(
        OwnerNode: Store.NodeId,
        Generation: generation,
        HeaderFrame: SessionRowCodec.EncodeHeaderFrame(header, inheritedEventCount));

    public ISessionHandle Create(SessionHeader header, long? inheritedEventCount = null)
    {
        ArgumentNullException.ThrowIfNull(header);
        header.Validate();
        SessionLogHeader.ValidateSeedCut(header.IsSeeded, inheritedEventCount);
        lock (_gate)
        {
            if (_pending.ContainsKey(header.Id) || _writers.ContainsKey(header.Id) || RowExists(header.Id))
                throw new SessionAlreadyExistsException(header.Id);
            var cut = inheritedEventCount ?? 0;
            _pending[header.Id] = new PendingSession(header, $"memory:{++_pendingCounter}", cut);
            var handle = Adopt(new DatabaseSessionHandle(this, header.Id, header, SessionAccess.Write,
                generation: 0, cursor: 0, materialized: false, inheritedEventCount: cut));
            _writers[header.Id] = handle;
            return handle;
        }
    }

    public ISessionHandle Open(SessionId id, SessionAccess access)
    {
        if (access == SessionAccess.Write)
        {
            lock (_gate)
            {
                if (_writers.ContainsKey(id))
                    throw new SessionAlreadyOwnedException(id);
                if (_pending.TryGetValue(id, out var pending))
                    throw new SessionAlreadyOwnedException(id);
                var row = ReadRow(id) ?? throw new SessionPersistenceNotFoundException(id);
                var handle = Adopt(new DatabaseSessionHandle(this, id, row.Header, SessionAccess.Write,
                    row.Generation, row.DurabilitySeq, materialized: true, inheritedEventCount: row.InheritedEventCount));
                _writers[id] = handle;
                return handle;
            }
        }
        lock (_gate)
        {
            if (_pending.TryGetValue(id, out var pending))
                return Adopt(new DatabaseSessionHandle(this, id, pending.Header, SessionAccess.Read,
                    generation: 0, cursor: 0, materialized: false, inheritedEventCount: pending.InheritedEventCount));
        }
        var stored = ReadRow(id) ?? throw new SessionPersistenceNotFoundException(id);
        return Adopt(new DatabaseSessionHandle(this, id, stored.Header, SessionAccess.Read,
            stored.Generation, stored.DurabilitySeq, materialized: true, inheritedEventCount: stored.InheritedEventCount));
    }

    public SessionPersistenceSnapshot? Stat(SessionId id)
    {
        lock (_gate)
        {
            if (_pending.TryGetValue(id, out var pending))
                return Snapshot(pending.Header, pending.Revision, 0, null, pending.InheritedEventCount);
        }
        return ReadRow(id) is { } row
            ? Snapshot(row.Header, EventStore.FormatRevision(row.Revision, row.DurabilitySeq), row.DurabilitySeq, row.FrameBytes, row.InheritedEventCount)
            : null;
    }

    public IReadOnlyList<SessionPersistenceSnapshot> List()
    {
        var snapshots = new List<SessionPersistenceSnapshot>();
        using (var lease = Store.RentReader())
        {
            lease.Connection.Query(
                SelectRows,
                null,
                statement => snapshots.Add(ToSnapshot(statement)));
        }
        // 排序在内存里做: 时间就在头帧里, 不为它多存一列。
        snapshots.Sort((left, right) => right.Header.CreatedAt.CompareTo(left.Header.CreatedAt));
        List<PendingSession> pending;
        lock (_gate)
            pending = [.. _pending.Values];
        var listed = snapshots.Select(snapshot => snapshot.Header.Id).ToHashSet();
        foreach (var entry in pending)
        {
            if (!listed.Contains(entry.Header.Id))
                snapshots.Add(Snapshot(entry.Header, entry.Revision, 0, null, entry.InheritedEventCount));
        }
        return snapshots;
    }

    public long StoredEventCount(SessionId id)
    {
        var count = 0L;
        using var lease = Store.RentReader();
        lease.Connection.Query(
            "SELECT durability_seq FROM log WHERE session_id = ?1",
            statement => statement.BindText(1, id.Value),
            statement => count = statement.Int(0));
        return count;
    }

    /**
     * 从 fromSeq 起交出覆盖它的那一帧的事件(从 fromSeq 到帧尾): 会话前缀按日志自己的帧分块。
     *
     * 页边界由存储结构给出, 不另设"多少条一页"的阈值; 与 JSONL 后端的 `ReadFrameAt` 同一口径。
     * 帧是解压与校验的最小单位, 解压一帧只付一帧的成本。
     */
    private IReadOnlyList<SessionEvent> ReadFramesFrom(SessionId id, long fromSeq)
    {
        if (fromSeq < 0)
            return [];
        if (ReadCoveringFrame(id, fromSeq) is not { } found)
            return [];
        var end = found.FirstSeq + found.EventCount;
        if (fromSeq < found.FirstSeq || fromSeq >= end)
            return [];
        var decoded = FrameEvents(id, found.FirstSeq, found.EventCount, found.Bytes);
        var offset = checked((int)(fromSeq - found.FirstSeq));
        return offset == 0 ? decoded : [.. decoded.Skip(offset)];
    }
    internal IReadOnlyList<SessionEvent> ReadEvents(SessionId id, long offset, long? length)
    {
        var row = ReadRow(id);
        if (row is null)
        {
            lock (_gate)
            {
                if (_pending.ContainsKey(id))
                    return [];
            }
            throw new SessionPersistenceNotFoundException(id);
        }
        var total = row.DurabilitySeq;
        var start = Math.Clamp(offset, 0, total);
        var end = length is { } count ? Math.Min(total, start + count) : total;
        if (end <= start)
            return [];
        var events = new List<SessionEvent>(end <= int.MaxValue ? (int)(end - start) : 0);
        if (length is null)
        {
            var payloadSource = new FramePayloadSource(this, id);
            using var lease = Store.RentReader();
            lease.Connection.Query(
                "SELECT first_seq, event_count, bytes FROM frame WHERE session_id = ?1 AND first_seq >= " +
                "(SELECT COALESCE(MAX(first_seq), 0) FROM frame WHERE session_id = ?1 AND first_seq <= ?3) " +
                "AND first_seq < ?2 ORDER BY first_seq",
                statement =>
                {
                    statement.BindText(1, id.Value);
                    statement.BindInt(2, end);
                    statement.BindInt(3, start);
                },
                statement =>
                {
                    var decoded = SessionLogFrameCodec.DecodeFrame(
                        statement.BytesSpan(2), statement.Int(0), checked((int)statement.Int(1)), payloadSource);
                    SessionRowCodec.AppendInRange(decoded, start, end, events);
                });
            return events;
        }
        var rows = new List<(long FirstSeq, int EventCount, byte[] Bytes)>();
        List<SessionEvent>? firstEvents = null;
        using (var lease = Store.RentReader())
        {
            // 首帧走引擎缓冲零拷贝; 老库一页跨很多微帧时, 其余帧并行解压并进弱引用缓存。
            lease.Connection.Query(
                "SELECT first_seq, event_count, bytes FROM frame WHERE session_id = ?1 AND first_seq >= " +
                "(SELECT COALESCE(MAX(first_seq), 0) FROM frame WHERE session_id = ?1 AND first_seq <= ?3) " +
                "AND first_seq < ?2 ORDER BY first_seq",
                statement =>
                {
                    statement.BindText(1, id.Value);
                    statement.BindInt(2, end);
                    statement.BindInt(3, start);
                },
                statement =>
                {
                    var firstSeq = statement.Int(0);
                    var eventCount = checked((int)statement.Int(1));
                    if (firstEvents is null && rows.Count == 0)
                    {
                        var cache = PayloadCache(id);
                        firstEvents = cache.Get(firstSeq);
                        if (firstEvents is null)
                        {
                            firstEvents = DecodeFrameEvents(statement.BytesSpan(2), firstSeq, eventCount);
                            cache.Store(firstSeq, firstEvents);
                        }
                        return;
                    }
                    rows.Add((firstSeq, eventCount, statement.Bytes(2) ?? []));
                });
        }
        if (firstEvents is not null)
            SessionRowCodec.AppendInRange(firstEvents, start, end, events);
        if (rows.Count > 0)
        {
            foreach (var decoded in DecodeFrameRows(id, rows))
                SessionRowCodec.AppendInRange(decoded, start, end, events);
        }
        return events;
    }

    /**
     * 只扫正文事件(全文索引专用): 帧照常解压, 但只解正文记录 —— 打包的 chunk 行只看前缀就跳过,
     * 正文当场解成待索引的行(不留下事件对象与明文切片)。解压缓冲由扫描器复用, 扫几 GB 也不出多少垃圾。
     */
    public SessionTextScan? ScanTextEvents(SessionId id, long fromSeq, long? toSeqExclusive = null,
        CancellationToken cancellationToken = default)
    {
        var row = ReadRow(id);
        if (row is null)
        {
            lock (_gate)
            {
                if (_pending.ContainsKey(id))
                    return new SessionTextScan([], 0);
            }
            throw new SessionPersistenceNotFoundException(id);
        }
        var total = row.DurabilitySeq;
        var from = Math.Clamp(fromSeq, 0, total);
        var to = Math.Clamp(toSeqExclusive ?? total, from, total);
        var entries = new List<SessionTextEntry>();
        if (to > from)
        {
            var scanner = new SessionTextScanner();
            using var lease = Store.RentReader();
            lease.Connection.Query(
                "SELECT bytes FROM frame WHERE session_id = ?1 AND first_seq >= " +
                "(SELECT COALESCE(MAX(first_seq), 0) FROM frame WHERE session_id = ?1 AND first_seq <= ?3) " +
                "AND first_seq < ?2 ORDER BY first_seq",
                statement =>
                {
                    statement.BindText(1, id.Value);
                    statement.BindInt(2, to);
                    statement.BindInt(3, from);
                },
                statement => scanner.Scan(statement.BytesSpan(0), from, to, entries, cancellationToken));
        }
        return new SessionTextScan(entries, total);
    }

    public void Rename(SessionId id, string title)
    {
        ArgumentNullException.ThrowIfNull(title);
        UpdateHeader(id, header => header with { Title = title });
    }

    public void AssignAgent(SessionId id, AgentId agentId)
    {
        if (Stat(id) is { Header.AgentId: var current } && current != agentId)
            UpdateHeader(id, header => header with { AgentId = agentId });
    }

    private void UpdateHeader(SessionId id, Func<SessionHeader, SessionHeader> transform)
    {
        var row = ReadRow(id);
        if (row is null)
        {
            SessionHeader? updatedPending = null;
            lock (_gate)
            {
                if (_pending.TryGetValue(id, out var pending))
                {
                    updatedPending = transform(pending.Header);
                    _pending[id] = pending with { Header = updatedPending };
                }
            }
            if (updatedPending is null)
                throw new SessionPersistenceNotFoundException(id);
            UpdateOpenHandles(id, updatedPending);
            return;
        }
        var header = transform(row.Header);
        var headerFrame = SessionRowCodec.EncodeHeaderFrame(header, row.InheritedEventCount);
        Store.Admin(connection => connection.Execute(
            "UPDATE log SET header_frame = ?1 WHERE session_id = ?2",
            statement =>
            {
                statement.BindBlob(1, headerFrame);
                statement.BindText(2, id.Value);
            }));
        lock (_gate)
        {
            if (_pending.TryGetValue(id, out var pending))
                _pending[id] = pending with { Header = header };
        }
        UpdateOpenHandles(id, header);
    }

    public void Delete(SessionId id)
    {
        try
        {
            List<DatabaseSessionHandle> handles;
            lock (_gate)
                handles = [.. _handles.Where(handle => handle.Id == id)];
            foreach (var handle in handles)
                handle.Close();
            lock (_gate)
            {
                _pending.Remove(id);
                _writers.Remove(id);
            }
            Store.Admin(connection =>
            {
                connection.Execute("DELETE FROM frame WHERE session_id = ?1", statement => statement.BindText(1, id.Value));
                connection.Execute("DELETE FROM surface_fold WHERE session_id = ?1", statement => statement.BindText(1, id.Value));
                connection.Execute("DELETE FROM log WHERE session_id = ?1", statement => statement.BindText(1, id.Value));
            });
            InvalidateReadCaches(id);
        }
        finally
        {
            Deleted?.Invoke(id);
        }
    }

    /**
     * 窗口化打开: 常驻的就是**最后一帧**。
     *
     * 帧是这里最小的可解/可校验单位, 也是"读不出来"的最小单位 —— 所以常驻多少不由"几千条"这种策略数决定,
     * 而由日志自己的分段决定。前缀的其余部分走 `ReadFramesFrom`, 一次一帧(块)。
     */
    public SessionWindow? TryOpenWindow(SessionId id)
    {
        var row = ReadRow(id);
        if (row is null)
            return null;
        var total = row.DurabilitySeq;
        if (total <= 0)
            return null;
        var frames = LastRowFrames(id, total);
        if (frames.Count == 0)
            return null;
        var resident = SessionRowCodec.DecodeFrames(frames, frames[0].FirstSeq, total);
        if (resident.Count == 0)
            return null;
        return new SessionWindow(frames[0].FirstSeq, total, resident, fromSeq => ReadFramesFrom(id, fromSeq));
    }

    /** 最后那一帧(按 first_seq 取最大的一条): 一条 SQL 定位, 与帧数无关。 */
    private List<(long FirstSeq, int EventCount, byte[] Bytes)> LastRowFrames(SessionId id, long total)
    {
        var frames = new List<(long FirstSeq, int EventCount, byte[] Bytes)>();
        using var lease = Store.RentReader();
        lease.Connection.Query(
            "SELECT first_seq, event_count, bytes FROM frame WHERE session_id = ?1 AND first_seq > ?2 ORDER BY first_seq DESC LIMIT 1",
            statement =>
            {
                statement.BindText(1, id.Value);
                statement.BindInt(2, 0);
            },
            statement => frames.Add((statement.Int(0), checked((int)statement.Int(1)), statement.Bytes(2) ?? [])));
        frames.RemoveAll(frame => frame.FirstSeq >= total);
        return frames;
    }
    /** 按区间交出帧视图: 切片、导出、导入、交接全部建立在它上面(与 JSONL 后端同一份契约)。 */
    public SessionLogFrames? TryReadLogFrames(SessionId id)
    {
        var row = ReadRow(id);
        if (row is null || row.DurabilitySeq <= 0)
            return null;
        return new SessionLogFrames(row.Header, row.InheritedEventCount, row.HeaderFrame, row.DurabilitySeq,
            (fromEvent, maxEvents) => Covering(id, fromEvent, maxEvents))
        {
            TotalBytes = row.FrameBytes,
            ReadByteRange = (fromByte, maxBytes) => CoveringBytes(id, fromByte, maxBytes),
        };
    }

    public SessionLogSlice? TryReadLogSlice(SessionId id, long fromEvent, int maxEvents)
        => TryReadLogFrames(id)?.ToSlice(fromEvent, maxEvents);

    /** 按字节区间取一段日志(起点吸附到帧边界); 与切片同一条帧表、同一份字节。 */
    public SessionLogChunk? TryReadLogChunk(SessionId id, long fromByte, int maxBytes)
    {
        var row = ReadRow(id);
        if (row is null || row.FrameBytes <= 0 || row.DurabilitySeq <= 0 || fromByte < 0 || fromByte >= row.FrameBytes)
            return null;
        var index = GetByteIndex(id, row.FrameBytes);
        if (index.Select(fromByte, maxBytes) is not { } range)
            return null;
        var total = row.HeaderFrame.Length + (range.EndByte - range.StartByte);
        if (total > int.MaxValue)
            throw new IOException($"session log window is larger than addressable memory: {total} bytes");
        if (range.EventCount > int.MaxValue)
            throw new IOException($"session log window holds more than addressable events: {range.EventCount}");
        var bytes = new byte[checked((int)total)];
        row.HeaderFrame.CopyTo(bytes, 0);
        var offset = row.HeaderFrame.Length;
        var mismatch = false;
        using (var lease = Store.RentReader())
        {
            lease.Connection.Query(
                "SELECT bytes FROM frame WHERE session_id = ?1 AND first_seq >= ?2 AND first_seq <= ?3 ORDER BY first_seq",
                statement =>
                {
                    statement.BindText(1, id.Value);
                    statement.BindInt(2, range.FirstSeq);
                    statement.BindInt(3, range.LastSeq);
                },
                statement =>
                {
                    var blob = statement.BytesSpan(0);
                    if (offset + blob.Length > bytes.Length)
                    {
                        mismatch = true;
                        return;
                    }
                    blob.CopyTo(bytes.AsSpan(offset));
                    offset += blob.Length;
                });
        }
        if (mismatch || offset != bytes.Length)
            return TryReadLogFrames(id)?.ToChunk(fromByte, maxBytes);
        return new SessionLogChunk(bytes, row.Header, range.StartByte, range.EndByte, row.FrameBytes,
            range.FirstSeq, checked((int)range.EventCount), row.DurabilitySeq, SessionLogSlice.HashOf(bytes));
    }

    /** 覆盖 fromEvent 的那一帧的结束序号(只查帧索引的计数列, 不读帧字节)。 */
    public long? SnapshotPageEnd(SessionId id, long fromEvent)
    {
        if (fromEvent < 0 || ReadRow(id) is not { } row || fromEvent >= row.DurabilitySeq)
            return null;
        (long FirstSeq, int EventCount)? frame = null;
        using var lease = Store.RentReader();
        lease.Connection.Query(
            "SELECT first_seq, event_count FROM frame WHERE session_id = ?1 AND first_seq >= " +
            "(SELECT COALESCE(MAX(first_seq), 0) FROM frame WHERE session_id = ?1 AND first_seq <= ?3) " +
            "AND first_seq < ?2 ORDER BY first_seq LIMIT 1",
            statement =>
            {
                statement.BindText(1, id.Value);
                statement.BindInt(2, fromEvent + 1);
                statement.BindInt(3, fromEvent);
            },
            statement => frame = (statement.Int(0), checked((int)statement.Int(1))));
        if (frame is not { } found)
            return null;
        var end = found.FirstSeq + found.EventCount;
        return end > fromEvent ? end : null;
    }



    /**
     * 库里按**字节区间**取帧: 帧的字节偏移按会话缓存, 查一段只需要定位首尾两帧再按序号区间读 blob。
     *
     * 帧只追加, 缓存随提交延长, 其余改帧路径(删除、导入、重切、接尾巴)显式作废;
     * 命中帧仍只取一次 blob, 不解压、不整体搬库。
     */
    private IEnumerable<SessionLogFrames.ByteFrame> CoveringBytes(SessionId id, long fromByte, int maxBytes)
    {
        var row = ReadRow(id);
        if (row is null || row.FrameBytes <= 0 || fromByte < 0 || fromByte >= row.FrameBytes)
            yield break;
        var index = GetByteIndex(id, row.FrameBytes);
        if (index.Find(fromByte, maxBytes) is not { } range)
            yield break;
        var frames = new List<(long FirstSeq, int EventCount, byte[] Bytes)>();
        using (var lease = Store.RentReader())
        {
            lease.Connection.Query(
                "SELECT first_seq, event_count, bytes FROM frame WHERE session_id = ?1 AND first_seq >= ?2 AND first_seq <= ?3 ORDER BY first_seq",
                statement =>
                {
                    statement.BindText(1, id.Value);
                    statement.BindInt(2, range.FirstSeq);
                    statement.BindInt(3, range.LastSeq);
                },
                statement => frames.Add((statement.Int(0), checked((int)statement.Int(1)), statement.Bytes(2) ?? [])));
        }
        var start = range.Start;
        foreach (var (firstSeq, eventCount, bytes) in frames)
        {
            yield return new SessionLogFrames.ByteFrame(start, start + bytes.Length, firstSeq, eventCount, bytes);
            start += bytes.Length;
        }
    }

    private FrameOffsetIndex GetByteIndex(SessionId id, long frameBytes)
    {
        if (_byteIndexes.TryGetValue(id, out var cached) && cached.TotalBytes == frameBytes)
            return cached;
        var built = BuildByteIndex(id, frameBytes);
        _byteIndexes[id] = built;
        return built;
    }

    private FrameOffsetIndex BuildByteIndex(SessionId id, long frameBytes)
    {
        string? packed = null;
        using (var lease = Store.RentReader())
        {
            // 单行 group_concat 避开逐行 C ABI 回调: 十万帧的会话逐行扫要两秒, 单行返回只要几百毫秒。
            lease.Connection.Query(
                "SELECT group_concat(first_seq || ',' || event_count || ',' || size, ';') " +
                "FROM (SELECT first_seq, event_count, length(bytes) AS size FROM frame " +
                "WHERE session_id = ?1 ORDER BY first_seq)",
                statement => statement.BindText(1, id.Value),
                statement => packed = statement.Text(0));
        }
        var index = FrameOffsetIndex.Parse(packed);
        if (index.TotalBytes == frameBytes)
            return index;
        return BuildByteIndexByRows(id);
    }

    private FrameOffsetIndex BuildByteIndexByRows(SessionId id)
    {
        var index = new FrameOffsetIndex();
        using var lease = Store.RentReader();
        lease.Connection.Query(
            "SELECT first_seq, event_count, length(bytes) FROM frame WHERE session_id = ?1 ORDER BY first_seq",
            statement => statement.BindText(1, id.Value),
            statement => index.Add(statement.Int(0), checked((int)statement.Int(1)), statement.Int(2)));
        return index;
    }

    private readonly record struct FrameOffset(long FirstSeq, int EventCount, long Start, long End);

    private sealed class FrameOffsetIndex
    {
        private readonly Lock _gate = new();
        private readonly List<FrameOffset> _frames = [];
        private long _totalBytes;

        public long TotalBytes
        {
            get
            {
                lock (_gate)
                    return _totalBytes;
            }
        }

        public void Add(long firstSeq, int eventCount, long bytes)
        {
            lock (_gate)
            {
                var end = _totalBytes + bytes;
                _frames.Add(new FrameOffset(firstSeq, eventCount, _totalBytes, end));
                _totalBytes = end;
            }
        }

        public void Append(long startByte, IReadOnlyList<EncodedFrame> frames)
        {
            lock (_gate)
            {
                var end = startByte;
                foreach (var frame in frames)
                    end += frame.Content.Length;
                if (startByte < _totalBytes)
                {
                    if (end == _totalBytes)
                        return;
                    _frames.Clear();
                    _totalBytes = 0;
                    return;
                }
                if (startByte != _totalBytes)
                {
                    _frames.Clear();
                    _totalBytes = 0;
                    return;
                }
                var offset = _totalBytes;
                foreach (var frame in frames)
                {
                    var next = offset + frame.Content.Length;
                    _frames.Add(new FrameOffset(frame.FirstSeq, frame.EventCount, offset, next));
                    offset = next;
                }
                _totalBytes = offset;
            }
        }

        public (long FirstSeq, long LastSeq, long Start)? Find(long fromByte, int maxBytes)
        {
            var selected = Select(fromByte, maxBytes);
            return selected is { } range ? (range.FirstSeq, range.LastSeq, range.StartByte) : null;
        }

        public (long FirstSeq, long LastSeq, long StartByte, long EndByte, long EventCount)? Select(long fromByte,
            int maxBytes)
        {
            lock (_gate)
            {
                if (_frames.Count == 0)
                    return null;
                var first = _frames.FindIndex(frame => frame.End > fromByte);
                if (first < 0)
                    return null;
                var until = maxBytes > 0 ? fromByte + maxBytes : long.MaxValue;
                var last = first;
                long events = 0;
                for (var slot = first; slot < _frames.Count; slot += 1)
                {
                    last = slot;
                    events += _frames[slot].EventCount;
                    if (_frames[slot].End >= until)
                        break;
                }
                return (_frames[first].FirstSeq, _frames[last].FirstSeq, _frames[first].Start,
                    _frames[last].End, events);
            }
        }

        public static FrameOffsetIndex Parse(string? packed)
        {
            var index = new FrameOffsetIndex();
            if (string.IsNullOrEmpty(packed))
                return index;
            var span = packed.AsSpan();
            while (span.Length > 0)
            {
                var separator = span.IndexOf(';');
                var item = separator < 0 ? span : span[..separator];
                span = separator < 0 ? [] : span[(separator + 1)..];
                if (item.IsEmpty)
                    continue;
                var firstComma = item.IndexOf(',');
                var rest = item[(firstComma + 1)..];
                var secondComma = rest.IndexOf(',');
                var firstSeq = long.Parse(item[..firstComma], CultureInfo.InvariantCulture);
                var eventCount = int.Parse(rest[..secondComma], CultureInfo.InvariantCulture);
                var size = long.Parse(rest[(secondComma + 1)..], CultureInfo.InvariantCulture);
                index.Add(firstSeq, eventCount, size);
            }
            return index;
        }
    }

    /** 库里按事件区间取帧: 帧边界只落在行边界上, 所以交出的是"覆盖该区间的整帧"。 */
    private IEnumerable<SessionLogFrames.Frame> Covering(SessionId id, long fromEvent, int maxEvents)
    {
        var total = StoredEventCount(id);
        var start = Math.Clamp(fromEvent, 0, total);
        var count = maxEvents > 0 ? Math.Min(maxEvents, total - start) : total - start;
        if (count <= 0)
            return [];
        var frames = new List<SessionLogFrames.Frame>();
        using (var lease = Store.RentReader())
        {
            lease.Connection.Query(
                "SELECT first_seq, event_count, bytes, min_replace_start FROM frame WHERE session_id = ?1 AND first_seq >= " +
                "(SELECT COALESCE(MAX(first_seq), 0) FROM frame WHERE session_id = ?1 AND first_seq <= ?3) " +
                "AND first_seq < ?2 ORDER BY first_seq",
                statement =>
                {
                    statement.BindText(1, id.Value);
                    statement.BindInt(2, start + count);
                    statement.BindInt(3, start);
                },
                statement => frames.Add(new SessionLogFrames.Frame(
                    statement.Int(0), checked((int)statement.Int(1)), statement.Bytes(2) ?? [])
                {
                    MinReplaceStart = statement.Int(3),
                }));
        }
        return frames;
    }

    public SurfaceFoldSnapshot? TryLoadSurfaceFold(SessionId id)
    {
        var row = ReadRow(id);
        if (row is null)
            return null;
        SurfaceFoldSnapshot? snapshot = null;
        using var lease = Store.RentReader();
        lease.Connection.Query(
            "SELECT event_count, replace_generation, nodes, fold_meta FROM surface_fold WHERE session_id = ?1 AND generation = ?2",
            statement =>
            {
                statement.BindText(1, id.Value);
                statement.BindInt(2, row.Generation);
            },
            statement => snapshot = DecodeSurfaceFoldRow(
                id, statement.Int(0), statement.Int(1), statement.Bytes(2), statement.Bytes(3)));
        // 条数是写检查点时的折叠进度: 库只追加, 现在的条数不小于它; 变短(回退/重导)就让缓存作废。
        if (snapshot is not { } loaded)
            return null;
        if (!loaded.Fits(row.DurabilitySeq, row.DurabilitySeq))
        {
            // 检查点比日志还长(回退/重导过): 直接作废, 这次整份打开并重写一份。
            Warn?.Invoke($"session \"{id}\": 折叠检查点与日志对不上(fold={loaded.TotalEvents}/{loaded.Nodes.Count} 节点, "
                + $"log={row.DurabilitySeq}), 这次整份打开");
            return null;
        }
        return loaded;
    }

    private SurfaceFoldSnapshot? DecodeSurfaceFoldRow(
        SessionId id, long eventCount, long replaceGeneration, byte[]? rawNodes, byte[]? rawMeta)
    {
        try
        {
            var nodes = SurfaceFoldCodec.DecodeAll(rawNodes ?? []);
            SurfaceFoldMeta? meta = null;
            if (rawMeta is { Length: > 0 })
            {
                meta = SurfaceFoldCodec.DecodeMeta(rawMeta);
                if (meta is null)
                {
                    Warn?.Invoke($"session \"{id}\": 折叠检查点元数据损坏，这次整份打开");
                    return null;
                }
            }
            return new SurfaceFoldSnapshot(
                nodes,
                eventCount,
                eventCount,
                checked((int)replaceGeneration),
                meta?.RequestHeader,
                meta?.RequestContext,
                meta?.ToolHistory,
                meta?.ToolHistoryLastSeq,
                meta?.OffloadedImages,
                OffloadTracked: SurfaceFoldCodec.ResolveOffloadTracked(meta));
        }
        catch (FormatException)
        {
            return null;
        }
    }

    public void SaveSurfaceFold(SessionId id, SurfaceFoldSnapshot fold)
        => SaveSurfaceFoldCore(id, fold, rejectStale: false);

    public bool TrySaveBackfillSurfaceFold(SessionId id, SurfaceFoldSnapshot fold)
        => SaveSurfaceFoldCore(id, fold, rejectStale: true);

    private bool SaveSurfaceFoldCore(SessionId id, SurfaceFoldSnapshot fold, bool rejectStale)
    {
        var saved = false;
        Store.Admin(connection =>
        {
            connection.Execute("BEGIN");
            try
            {
                // Read authoritative generation, durability_seq, and existing fold inside the transaction so concurrent ImportLog or backfill writes cannot race.
                if (ReadLogFoldState(connection, id) is not { } logState
                    || fold.ClipTo(logState.DurabilitySeq) is not { } durable)
                {
                    connection.Execute("ROLLBACK");
                    return;
                }
                var (accepted, toWrite) = ResolveFoldToWrite(connection, id, logState.Generation, durable, rejectStale);
                if (!accepted)
                {
                    connection.Execute("ROLLBACK");
                    return;
                }
                if (toWrite is not null)
                    WriteSurfaceFoldRow(connection, id, logState.Generation, toWrite);
                connection.Execute("COMMIT");
                saved = true;
            }
            catch
            {
                connection.Execute("ROLLBACK");
                throw;
            }
        });
        return saved;
    }

    private (bool Accepted, SurfaceFoldSnapshot? ToWrite) ResolveFoldToWrite(
        TursoConnection connection,
        SessionId id,
        long logGeneration,
        SurfaceFoldSnapshot durable,
        bool rejectStale)
    {
        if (ReadExistingSurfaceFold(connection, id, rejectStale, logGeneration, durable.TotalEvents) is not { } existing)
            return (true, durable);
        if (existing.Generation > logGeneration)
            return (false, null);
        if (!rejectStale || existing.Generation < logGeneration)
            return (true, durable);
        if (existing.EventCount > durable.TotalEvents)
            return (false, null);
        if (existing.EventCount == durable.TotalEvents && existing.Snapshot is { } current)
        {
            var merged = durable.MergeBackfillWith(current);
            return merged.BackfillEquivalentTo(current) ? (true, null) : (true, merged);
        }
        return (true, durable);
    }

    private static (long Generation, long DurabilitySeq)? ReadLogFoldState(TursoConnection connection, SessionId id)
    {
        (long Generation, long DurabilitySeq)? state = null;
        connection.Query(
            "SELECT generation, durability_seq FROM log WHERE session_id = ?1",
            statement => statement.BindText(1, id.Value),
            statement => state = (statement.Int(0), statement.Int(1)));
        return state;
    }

    private (long Generation, long EventCount, SurfaceFoldSnapshot? Snapshot)? ReadExistingSurfaceFold(
        TursoConnection connection,
        SessionId id,
        bool decodeAtSameCount,
        long logGeneration,
        long targetEvents)
    {
        (long Generation, long EventCount, SurfaceFoldSnapshot? Snapshot)? existing = null;
        connection.Query(
            "SELECT generation, event_count, replace_generation, nodes, fold_meta FROM surface_fold WHERE session_id = ?1",
            statement => statement.BindText(1, id.Value),
            statement =>
            {
                var generation = statement.Int(0);
                var eventCount = statement.Int(1);
                var snapshot = decodeAtSameCount && generation == logGeneration && eventCount == targetEvents
                    ? DecodeSurfaceFoldRow(id, eventCount, statement.Int(2), statement.Bytes(3), statement.Bytes(4))
                    : null;
                existing = (generation, eventCount, snapshot);
            });
        return existing;
    }

    private static void WriteSurfaceFoldRow(
        TursoConnection connection,
        SessionId id,
        long generation,
        SurfaceFoldSnapshot durable)
    {
        var encodedNodes = SurfaceFoldCodec.EncodeNodes(durable.Nodes);
        var meta = SurfaceFoldCodec.EncodeMeta(durable);
        connection.Execute(
            "INSERT OR REPLACE INTO surface_fold(session_id, generation, event_count, replace_generation, nodes, fold_meta, updated_at) " +
            "VALUES(?1, ?2, ?3, ?4, ?5, ?6, ?7)",
            statement =>
            {
                statement.BindText(1, id.Value);
                statement.BindInt(2, generation);
                // 记的是**折叠进度**, 不是日志总长: 部分检查点读回来从折到的地方接着折。
                statement.BindInt(3, durable.TotalEvents);
                statement.BindInt(4, durable.ReplaceGeneration);
                statement.BindBlob(5, encodedNodes);
                // 与 JSONL 的 `.surface` 第三帧同一份编码: 同一份检查点在两个后端之间可以互换。
                statement.BindBlob(6, meta.Span);
                statement.BindInt(7, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
            });
    }

    public void DropSurfaceFold(SessionId id)
        => Store.Admin(connection => connection.Execute(
            "DELETE FROM surface_fold WHERE session_id = ?1", statement => statement.BindText(1, id.Value)));

    /** 备份与整库搬运: `VACUUM INTO` 出一份可独立打开的副本(MVCC 下直接可用)。 */
    public void Backup(string target) => Store.Backup(target);

    /** 关闭全部写句柄: 剩下的缓冲在这里补写进库。 */
    public void Flush()
    {
        List<DatabaseSessionHandle> writers;
        lock (_gate)
            writers = [.. _writers.Values];
        List<Exception>? errors = null;
        foreach (var writer in writers)
        {
            try
            {
                writer.Flush();
            }
            catch (SessionHandleClosedException)
            {
            }
            catch (Exception error)
            {
                (errors ??= []).Add(error);
            }
        }
        if (errors is not null)
            throw new AggregateException("session database flush failed", errors);
    }

    public void Dispose()
    {
        List<DatabaseSessionHandle> handles;
        lock (_gate)
            handles = [.. _handles];
        List<Exception>? errors = null;
        foreach (var handle in handles)
        {
            try
            {
                handle.Close();
            }
            catch (Exception error)
            {
                (errors ??= []).Add(error);
            }
        }
        EventStore? store;
        lock (_gate)
        {
            if (_disposed)
                return;
            _disposed = true;
            store = _store;
            _store = null;
        }
        store?.Dispose();
        if (errors is not null)
            throw new AggregateException("session database dispose failed", errors);
    }

    internal DatabaseSessionHandle Adopt(DatabaseSessionHandle handle)
    {
        lock (_gate)
            _handles.Add(handle);
        return handle;
    }

    internal void ReleaseHandle(DatabaseSessionHandle handle)
    {
        lock (_gate)
        {
            _handles.Remove(handle);
            if (_writers.TryGetValue(handle.Id, out var writer) && ReferenceEquals(writer, handle))
                _writers.Remove(handle.Id);
        }
    }

    /**
     * 落盘失败时把这一段**编成帧**另存一份(头帧 + 待提交帧, 与导出同构): 事件是用户刚说的话, 不能丢。
     *
     * 存成帧而不是逐条 JSON 行, 是为了下次打开能**机械重放**回库(见 `ReplayPendingEscrow`):
     * 不需要重新编码, 字节就是当时想提交的那一份。
     */
    internal void SaveUnsavedTail(SessionHeader header, long inheritedEventCount, IReadOnlyList<SessionEvent> events, Exception error)
    {
        if (events.Count == 0)
            return;
        try
        {
            var frames = SessionFrameWriter.Encode(events, PackChunks, WriteBatch.MaxPlaintextBytes, compress: true);
            var path = $"{_dbPath}.pending-{Environment.ProcessId}-{DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()}.log";
            using (var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.Read))
            {
                stream.Write(SessionRowCodec.EncodeHeaderFrame(header, inheritedEventCount));
                foreach (var frame in frames)
                    stream.Write(frame.Content);
                stream.Flush(true);
            }
            Warn?.Invoke($"session \"{header.Id}\": {events.Count} unsaved event(s) were escrowed at {path} "
                + $"because the session database rejected the batch ({error.GetType().Name}: {error.Message}); "
                + "the next open of this database replays it");
        }
        catch (Exception failure) when (failure is IOException or UnauthorizedAccessException)
        {
            Warn?.Invoke($"session \"{header.Id}\": {events.Count} unsaved event(s) were LOST — "
                + $"the recovery copy could not be written either ({failure.Message})");
        }
    }

    private void UpdateOpenHandles(SessionId id, SessionHeader header)
    {
        List<DatabaseSessionHandle> handles;
        lock (_gate)
            handles = [.. _handles.Where(handle => handle.Id == id)];
        foreach (var handle in handles)
        {
            try
            {
                handle.UpdateHeader(header);
            }
            catch (SessionHandleClosedException)
            {
                // 并发关闭的句柄已经从 _handles 摘除, 新打开的句柄会直接读库里的新头。
            }
        }
    }

    private bool RowExists(SessionId id) => ReadRow(id) is not null;

    private LogRow? ReadRow(SessionId id)
    {
        LogRow? row = null;
        using var lease = Store.RentReader();
        lease.Connection.Query(SelectRow, statement => statement.BindText(1, id.Value),
            statement => row = ToRow(statement, id));
        return row;
    }

    private LogRow ToRow(TursoStatement statement, SessionId id)
    {
        var headerFrame = statement.Bytes(5)
            ?? throw new SessionPersistenceCorruptionException("the session row has no header frame");
        var metadata = DecodeHeaderFrameCached(id, headerFrame);
        return new LogRow(metadata.Meta, metadata.InheritedEventCount, statement.Int(1), statement.Int(2),
            statement.Int(3), statement.Int(4), headerFrame);
    }

    private LogRow ToRow(TursoStatement statement)
        => ToRow(statement, SessionId.Create(statement.Text(0)
            ?? throw new SessionPersistenceCorruptionException("the session row has no session id")));

    private SessionPersistenceSnapshot ToSnapshot(TursoStatement statement)
    {
        var row = ToRow(statement);
        return Snapshot(row.Header, EventStore.FormatRevision(row.Revision, row.DurabilitySeq),
            row.DurabilitySeq, row.FrameBytes, row.InheritedEventCount);
    }

    private static SessionPersistenceSnapshot Snapshot(SessionHeader header, string revision, long? eventCount, long? sizeBytes, long inherited)
        => new()
        {
            Header = header,
            Revision = revision,
            EventCount = eventCount,
            SizeBytes = sizeBytes,
            InheritedEventCount = inherited,
        };

    private sealed record PendingSession(SessionHeader Header, string Revision, long InheritedEventCount);
}






















