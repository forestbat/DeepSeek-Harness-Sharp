using System.Collections.Concurrent;
using System.Globalization;
using System.Runtime.ExceptionServices;
using Dsh.Core;
using Dsh.Llm;

namespace Dsh.Persistence.Database;

/**
 * 数据库后端的帧重切: 相对判据判断是否需要合并, 逐帧流式生成新布局后再原子替换。
 *
 * 合规帧原样搬运, 只有超预算帧才解压重切; 小帧只合并明文不解析事件, 与 JSONL 后端同一个形状。
 */
public sealed partial class DatabaseSessionPersistence
{
    /** 一帧在日志里的位置、条数与明文大小(帧头声明)。 */
    private sealed record FrameInfo(long FirstSeq, int EventCount, long Plaintext);

    private sealed record ReframePlan(bool Needs, bool Merge, IReadOnlyList<FrameInfo> Frames);

    private sealed record ReframePlanEntry(long Revision, long FrameBytes, ReframePlan Plan);

    private readonly ConcurrentDictionary<SessionId, ReframePlanEntry> _reframePlans = new();

    /** 一次换帧只让一路做(整份重切或后台分块合并): 换帧会改字节偏移, 两路同时换就会互相切坏。 */
    private readonly ConcurrentDictionary<SessionId, Lock> _reframeGates = new();

    /** 后台收拾的待办与它的单线程消费者: 一次只收拾一份日志, 不跟正在打开会话的读者抢盘。 */
    private readonly ConcurrentQueue<SessionId> _compactQueue = new();

    private int _compacting;

    private sealed record FrameRow(long FirstSeq, int EventCount, long MinReplaceStart, byte[] Bytes);

    private const int ZstdFrameHeaderBytes = 64;

    public bool NeedsReframe(SessionId id)
        => AnalyzeReframe(id).Needs;

    /**
     * 请后端在后台把这份日志收拾一遍(碎帧合并成写盘预算大小的粗帧)。立刻返回, 不占调用方的任何一步。
     */
    public void CompactInBackground(SessionId id)
    {
        if (_disposed)
            return;
        if (!_compactQueue.Contains(id))
            _compactQueue.Enqueue(id);
        if (Interlocked.CompareExchange(ref _compacting, 1, 0) != 0)
            return;
        _ = Task.Run(CompactLoop);
    }

    private void CompactLoop()
    {
        try
        {
            while (_compactQueue.TryDequeue(out var id))
            {
                try
                {
                    Compact(id);
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException or FormatException
                    or SessionPersistenceException or SessionDatabaseException or InvalidOperationException)
                {
                    Warn?.Invoke($"session \"{id}\": background compaction failed ({error.Message})");
                }
            }
        }
        finally
        {
            Interlocked.Exchange(ref _compacting, 0);
            if (!_compactQueue.IsEmpty && Interlocked.CompareExchange(ref _compacting, 1, 0) == 0)
                _ = Task.Run(CompactLoop);
        }
    }

    /**
     * 后台收拾一份日志: 需要合并就**分块**合并(每块一个事务, 攒到一个写盘预算的明文就换一块),
     * 只有超大帧要重切时走整份那一条。
     *
     * 只在"没有人在按字节取这段日志"时动手: 换帧会改字节偏移, 正在按字节取历史的读者会看到移动的边界
     * (按序号读的读者不受影响)。活会话可以照常收拾 —— 会话的提交与换帧在同一把会话闸上排队
     * (见 `Commit`), 一次提交最多等一块。有人在取字节就收手, 剩下的留到下一次(下一次打开或会话关闭)。
     */
    private void Compact(SessionId id)
    {
        if (_disposed)
            return;
        var plan = AnalyzeReframe(id);
        if (!plan.Needs)
            return;
        if (!plan.Merge)
        {
            TryReframeStoredLog(id);
            return;
        }
        var budget = (long)WriteBatch.MaxPlaintextBytes;
        var frames = plan.Frames;
        var index = 0;
        while (index < frames.Count)
        {
            var from = index;
            long plaintext = 0;
            while (index < frames.Count && plaintext < budget)
            {
                plaintext += frames[index].Plaintext;
                index += 1;
            }
            lock (_reframeGates.GetOrAdd(id, static _ => new Lock()))
            {
                if (_disposed || ActiveChunkReads(id) > 0)
                    return;
                if (!MergeChunk(id, frames, from, index))
                    return;
            }
            // 两块之间歇一个写盘时间窗: 后台收拾的占空比因此只有几个百分点, 不与正在用宿主的读者/写者抢盘与核。
            if (index < frames.Count)
                Thread.Sleep(WriteBatch.Interval);
        }
    }

    /**
     * 换掉一块帧: 把这些行合并成预算大小的粗帧(超大帧按预算重切), 一个事务里替换掉。
     *
     * 删除只按这一块的 `first_seq` 区间走(不动块外的行), `frame_bytes` 用增量加减(别的会话/别的块照旧先写)。
     */
    private bool MergeChunk(SessionId id, IReadOnlyList<FrameInfo> frames, int from, int to)
    {
        if (ReadRow(id) is not { DurabilitySeq: > 0 } row)
            return false;
        var lo = frames[from].FirstSeq;
        var hi = to < frames.Count ? frames[to].FirstSeq : long.MaxValue;
        var rows = new List<FrameRow>();
        using (var lease = Store.RentReader())
        {
            lease.Connection.Query(
                "SELECT first_seq, event_count, min_replace_start, bytes FROM frame " +
                "WHERE session_id = ?1 AND first_seq >= ?2 AND first_seq < ?3 ORDER BY first_seq",
                statement =>
                {
                    statement.BindText(1, id.Value);
                    statement.BindInt(2, lo);
                    statement.BindInt(3, hi);
                },
                statement => rows.Add(new FrameRow(
                    statement.Int(0), checked((int)statement.Int(1)), statement.Int(2), statement.Bytes(3) ?? [])));
        }
        if (rows.Count == 0)
            return false;
        var merger = new FrameMerger(WriteBatch.MaxPlaintextBytes, PackChunks, merge: true);
        foreach (var pending in rows)
            merger.Add(pending);
        var merged = merger.Finish();
        if (merged.Count == 0)
            return false;
        var delta = merged.Sum(frame => (long)frame.Bytes.Length) - rows.Sum(frame => (long)frame.Bytes.Length);
        if (rows.Count == merged.Count && delta == 0)
            return true;
        Store.Admin(connection =>
        {
            connection.Execute("BEGIN");
            try
            {
                connection.Execute(
                    "DELETE FROM frame WHERE session_id = ?1 AND first_seq >= ?2 AND first_seq < ?3",
                    statement =>
                    {
                        statement.BindText(1, id.Value);
                        statement.BindInt(2, lo);
                        statement.BindInt(3, hi);
                    });
                InsertRawFrameRows(connection, id.Value, row.Generation, merged);
                connection.Execute(
                    "UPDATE log SET frame_bytes = frame_bytes + ?1, revision = revision + 1 WHERE session_id = ?2",
                    statement =>
                    {
                        statement.BindInt(1, delta);
                        statement.BindText(2, id.Value);
                    });
                connection.Execute("COMMIT");
            }
            catch
            {
                connection.Execute("ROLLBACK");
                throw;
            }
        });
        InvalidateReadCaches(id);
        return true;
    }

    public bool TryReframeStoredLog(SessionId id)
    {
        lock (_reframeGates.GetOrAdd(id, static _ => new Lock()))
        {
            var plan = AnalyzeReframe(id);
            if (!plan.Needs || ReadRow(id) is not { DurabilitySeq: > 0 } row)
                return false;
            lock (_gate)
            {
                if (_writers.ContainsKey(id) || _pending.ContainsKey(id))
                    return false;
            }
            try
            {
                var frames = BuildReframedFrames(id, row, plan.Merge);
                if (frames.Count == 0)
                    return false;
                Store.Admin(connection =>
                {
                    connection.Execute("BEGIN");
                    try
                    {
                        connection.Execute("DELETE FROM frame WHERE session_id = ?1",
                            statement => statement.BindText(1, id.Value));
                        var byteCount = InsertRawFrameRows(connection, id.Value, row.Generation, frames);
                        connection.Execute(
                            "UPDATE log SET frame_bytes = ?1, revision = revision + 1 WHERE session_id = ?2",
                            statement =>
                            {
                                statement.BindInt(1, byteCount);
                                statement.BindText(2, id.Value);
                            });
                        connection.Execute("COMMIT");
                    }
                    catch
                    {
                        connection.Execute("ROLLBACK");
                        throw;
                    }
                });
                InvalidateReadCaches(id);
                return true;
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or FormatException
                or SessionPersistenceException or SessionDatabaseException)
            {
                Warn?.Invoke($"session \"{id}\": the log could not be re-framed to the write budget ({error.Message})");
                return false;
            }
        }
    }

    private ReframePlan AnalyzeReframe(SessionId id)
    {
        if (ReadRow(id) is not { DurabilitySeq: > 0 } row)
            return new ReframePlan(false, false, []);
        if (_reframePlans.TryGetValue(id, out var cached) && cached.Revision == row.Revision
            && cached.FrameBytes == row.FrameBytes)
            return cached.Plan;
        var plan = ComputeReframePlan(id);
        _reframePlans[id] = new ReframePlanEntry(row.Revision, row.FrameBytes, plan);
        return plan;
    }

    /**
     * 这份日志要不要重切: 碎帧(一条事件一帧的老规则)、超大帧, 或者**帧被切得远小于写盘预算**。
     *
     * 后一条是给"每 100 ms 落一次盘"的流式会话准备的: 那样的日志一帧只装几条 chunk,
     * 长会话因此攒出海量帧行, 读它要按行随机读同样多的页; 重切成预算大小的粗帧之后
     * 帧行数与粗帧数同量级, 不再是逐事件的小帧。
     *
     * 合并的门槛是"按预算打包之后帧数不到现在的一半": 合并要整份重写, 半数是让重写的代价
     * 被"后来又攒出这么多帧"摊平的量级; 刚合完的日志只有尾巴上新写的小帧, 那些帧打不满一半, 不会再触发重写。
     */
    private ReframePlan ComputeReframePlan(SessionId id)
    {
        var frames = 0;
        var singles = 0;
        using (var lease = Store.RentReader())
        {
            lease.Connection.Query(
                "SELECT COUNT(*), COALESCE(SUM(CASE WHEN event_count = 1 THEN 1 ELSE 0 END), 0) " +
                "FROM frame WHERE session_id = ?1",
                statement => statement.BindText(1, id.Value),
                statement =>
                {
                    frames = checked((int)statement.Int(0));
                    singles = checked((int)statement.Int(1));
                });
        }
        if (frames == 0)
            return new ReframePlan(false, false, []);
        var singleMajority = frames > 2 && singles > frames / 2;
        if (ReadFrameInfos(id, frames) is not { } infos)
            return new ReframePlan(singleMajority, singleMajority, []);
        var budget = (long)WriteBatch.MaxPlaintextBytes;
        var oversized = false;
        var sizes = new long[infos.Count];
        for (var index = 0; index < infos.Count; index += 1)
        {
            sizes[index] = infos[index].Plaintext;
            if (infos[index].EventCount > 1 && infos[index].Plaintext > budget)
                oversized = true;
        }
        var packed = SessionFrameWriter.PackedFrameCount(sizes, budget);
        var fragmented = frames > 2 && frames >= packed * 2;
        var merge = singleMajority || fragmented;
        return new ReframePlan(merge || oversized, merge, infos);
    }

    /**
     * 每帧的"这条在哪": 首序号、条数与明文大小(只读帧头 `ZstdFrameHeaderBytes` 字节, 不解压)。
     * 逐行扫而不是 `group_concat` 拼成一行: 拼串要把所有帧头接进一个不断变长的字符串, 慢且白占内存。
     */
    private List<FrameInfo>? ReadFrameInfos(SessionId id, int expectedFrames)
    {
        var infos = new List<FrameInfo>(expectedFrames);
        using (var lease = Store.RentReader())
        {
            lease.Connection.Query(
                "SELECT first_seq, event_count, substr(bytes, 1, ?2) FROM frame WHERE session_id = ?1 ORDER BY first_seq",
                statement =>
                {
                    statement.BindText(1, id.Value);
                    statement.BindInt(2, ZstdFrameHeaderBytes);
                },
                statement =>
                {
                    var head = statement.BytesSpan(2);
                    infos.Add(new FrameInfo(statement.Int(0), checked((int)statement.Int(1)),
                        ZstdFrames.TryReadPlaintextSize(head, out var declared) ? declared : 0));
                });
        }
        return infos.Count == expectedFrames ? infos : null;
    }

    private List<SessionLogFrames.Frame> BuildReframedFrames(SessionId id, LogRow row, bool merge)
    {
        var merger = new FrameMerger(WriteBatch.MaxPlaintextBytes, PackChunks, merge);
        using (var lease = Store.RentReader())
        {
            lease.Connection.Query(
                "SELECT first_seq, event_count, min_replace_start, bytes FROM frame WHERE session_id = ?1 ORDER BY first_seq",
                statement => statement.BindText(1, id.Value),
                statement => merger.Add(new FrameRow(
                    statement.Int(0), checked((int)statement.Int(1)), statement.Int(2), statement.Bytes(3) ?? [])));
        }
        return merger.Finish();
    }

    /**
     * 把一串帧按写盘预算合并成粗帧(超大帧按预算重切)的工作区: 整份重切与后台分块合并共用这一份规则。
     *
     * 合规帧只拼明文、不解析事件; 一帧的明文凑到预算就封一帧, 于是输出帧大小与写入方切出来的一致。
     */
    private sealed class FrameMerger(int budget, bool packChunks, bool merge)
    {
        private readonly List<SessionLogFrames.Frame> _output = [];
        private readonly System.Buffers.ArrayBufferWriter<byte> _pending = new(budget);
        private readonly List<FrameRow> _batch = [];
        private long _pendingFirstSeq;
        private long _pendingMinReplace = long.MaxValue;
        private int _pendingEvents;
        private long _batchBytes;

        /** 收一帧: 超大帧当场重切, 合规帧攒进这一批(到预算就合)。 */
        public void Add(FrameRow row)
        {
            var plainBytes = ZstdFrames.TryReadPlaintextSize(
                row.Bytes.AsSpan(0, Math.Min(row.Bytes.Length, ZstdFrameHeaderBytes)), out var declared)
                ? declared
                : row.Bytes.Length;
            if (plainBytes > budget)
            {
                FlushBatch();
                FlushOutput();
                AppendResegmented(row.Bytes, row.FirstSeq, row.EventCount);
                return;
            }
            if (!merge)
            {
                _output.Add(new SessionLogFrames.Frame(row.FirstSeq, row.EventCount, row.Bytes)
                {
                    MinReplaceStart = row.MinReplaceStart,
                });
                return;
            }
            _batch.Add(row);
            _batchBytes += plainBytes;
            if (_batchBytes >= budget)
                FlushBatch();
        }

        public List<SessionLogFrames.Frame> Finish()
        {
            FlushBatch();
            FlushOutput();
            return _output;
        }

        private void FlushOutput()
        {
            if (_pendingEvents == 0)
                return;
            var content = ZstdFrames.CompressFrame(_pending.WrittenSpan);
            _output.Add(new SessionLogFrames.Frame(_pendingFirstSeq, _pendingEvents, content)
            {
                MinReplaceStart = _pendingMinReplace,
            });
            _pending.ResetWrittenCount();
            _pendingEvents = 0;
            _pendingMinReplace = long.MaxValue;
        }

        private void FlushBatch()
        {
            if (_batch.Count == 0)
                return;
            var plains = DecompressBatch(_batch);
            for (var index = 0; index < _batch.Count; index += 1)
            {
                var frame = _batch[index];
                var plain = plains[index];
                if (_pendingEvents > 0 && _pending.WrittenCount + plain.Length > budget)
                    FlushOutput();
                if (_pendingEvents == 0)
                {
                    _pendingFirstSeq = frame.FirstSeq;
                    _pendingMinReplace = frame.MinReplaceStart;
                }
                plain.CopyTo(_pending.GetSpan(plain.Length));
                _pending.Advance(plain.Length);
                _pendingEvents += frame.EventCount;
                _pendingMinReplace = Math.Min(_pendingMinReplace, frame.MinReplaceStart);
            }
            _batch.Clear();
            _batchBytes = 0;
        }

        private static byte[][] DecompressBatch(IReadOnlyList<FrameRow> rows)
        {
            if (rows.Count == 1)
                return [ZstdFrames.DecompressFrame(rows[0].Bytes, 0)];
            var total = rows.Sum(row => (long)row.Bytes.Length);
            var combined = new byte[total];
            var offset = 0;
            foreach (var row in rows)
            {
                row.Bytes.CopyTo(combined, offset);
                offset += row.Bytes.Length;
            }
            var scan = ZstdFrames.Scan(combined);
            if (scan.Frames.Count == rows.Count && scan.Damaged.Count == 0 && scan.TornStart is null
                && ZstdFrames.PlaintextSizes(combined, scan.Frames) is { } sizes)
                return ZstdFrames.DecompressFramesParallel(scan.Frames, combined, sizes);
            var plains = new byte[rows.Count][];
            try
            {
                Parallel.For(0, rows.Count, index => plains[index] = ZstdFrames.DecompressFrame(rows[index].Bytes, 0));
            }
            catch (AggregateException error) when (error.InnerExceptions.Count == 1)
            {
                ExceptionDispatchInfo.Capture(error.InnerExceptions[0]).Throw();
            }
            return plains;
        }

        private void AppendResegmented(byte[] bytes, long firstSeq, int eventCount)
        {
            var events = SessionLogFrameCodec.DecodeFrame(bytes, firstSeq, eventCount);
            foreach (var frame in SessionFrameWriter.Encode(events, packChunks, budget, compress: true))
            {
                _output.Add(new SessionLogFrames.Frame(frame.FirstSeq, frame.EventCount, frame.Content)
                {
                    MinReplaceStart = frame.MinReplaceStart,
                });
            }
        }
    }

    private static long InsertRawFrameRows(TursoConnection connection, string sessionId, long generation,
        IReadOnlyList<SessionLogFrames.Frame> frames)
    {
        var statement = connection.Prepare(
            "INSERT OR REPLACE INTO frame(session_id, generation, first_seq, event_count, min_replace_start, bytes) " +
            "VALUES(?1, ?2, ?3, ?4, ?5, ?6)");
        var byteCount = 0L;
        foreach (var frame in frames)
        {
            statement.Execute(bound =>
            {
                bound.BindText(1, sessionId);
                bound.BindInt(2, generation);
                bound.BindInt(3, frame.FirstSeq);
                bound.BindInt(4, frame.EventCount);
                bound.BindInt(5, frame.MinReplaceStart);
                bound.BindBlob(6, frame.Bytes);
            });
            byteCount += frame.Bytes.Length;
        }
        return byteCount;
    }
}


