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
    private sealed record ReframePlan(bool Needs, bool Merge);

    private sealed record ReframePlanEntry(long Revision, long FrameBytes, ReframePlan Plan);

    private readonly ConcurrentDictionary<SessionId, ReframePlanEntry> _reframePlans = new();

    private sealed record FrameRow(long FirstSeq, int EventCount, long MinReplaceStart, byte[] Bytes);

    private const int ZstdFrameHeaderBytes = 64;

    public bool NeedsReframe(SessionId id)
        => AnalyzeReframe(id).Needs;

    public bool TryReframeStoredLog(SessionId id)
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

    private ReframePlan AnalyzeReframe(SessionId id)
    {
        if (ReadRow(id) is not { DurabilitySeq: > 0 } row)
            return new ReframePlan(false, false);
        if (_reframePlans.TryGetValue(id, out var cached) && cached.Revision == row.Revision
            && cached.FrameBytes == row.FrameBytes)
            return cached.Plan;
        var plan = ComputeReframePlan(id);
        _reframePlans[id] = new ReframePlanEntry(row.Revision, row.FrameBytes, plan);
        return plan;
    }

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
            return new ReframePlan(false, false);
        if (frames > 2 && singles > frames / 2)
            return new ReframePlan(true, true);
        var (eventCounts, sizes) = ReadFramePlainSizes(id, frames);
        if (eventCounts is null || sizes is null)
            return new ReframePlan(true, false);
        var budget = (long)WriteBatch.MaxPlaintextBytes;
        var oversized = false;
        for (var index = 0; index < frames; index += 1)
        {
            if (eventCounts[index] > 1 && sizes[index] > budget)
            {
                oversized = true;
                break;
            }
        }
        return new ReframePlan(oversized, false);
    }

    private (int[]? EventCounts, long[]? Sizes) ReadFramePlainSizes(SessionId id, int expectedFrames)
    {
        string? packed = null;
        using (var lease = Store.RentReader())
        {
            lease.Connection.Query(
                "SELECT group_concat(event_count || ',' || hex(substr(bytes, 1, 64)), ';') " +
                "FROM (SELECT event_count, bytes FROM frame WHERE session_id = ?1 ORDER BY first_seq)",
                statement => statement.BindText(1, id.Value),
                statement => packed = statement.Text(0));
        }
        var eventCounts = new int[expectedFrames];
        var sizes = new long[expectedFrames];
        if (string.IsNullOrEmpty(packed))
            return (null, null);
        var span = packed.AsSpan();
        var index = 0;
        Span<byte> head = stackalloc byte[ZstdFrameHeaderBytes];
        while (span.Length > 0 && index < expectedFrames)
        {
            var separator = span.IndexOf(';');
            var item = separator < 0 ? span : span[..separator];
            span = separator < 0 ? [] : span[(separator + 1)..];
            if (item.IsEmpty)
                continue;
            var comma = item.IndexOf(',');
            if (comma <= 0)
                return (null, null);
            if (!int.TryParse(item[..comma], NumberStyles.None, CultureInfo.InvariantCulture, out var count))
                return (null, null);
            var hex = item[(comma + 1)..];
            var bytes = DecodeHex(hex, head);
            eventCounts[index] = count;
            sizes[index] = bytes > 0 && ZstdFrames.TryReadPlaintextSize(head[..bytes], out var declared)
                ? declared
                : 0;
            index += 1;
        }
        return index == expectedFrames ? (eventCounts, sizes) : (null, null);
    }

    private static int DecodeHex(ReadOnlySpan<char> text, Span<byte> destination)
    {
        var count = Math.Min(destination.Length, text.Length / 2);
        for (var index = 0; index < count; index += 1)
        {
            var high = HexValue(text[index * 2]);
            var low = HexValue(text[index * 2 + 1]);
            if (high < 0 || low < 0)
                return 0;
            destination[index] = (byte)((high << 4) | low);
        }
        return count;
    }

    private static int HexValue(char value) => value switch
    {
        >= '0' and <= '9' => value - '0',
        >= 'A' and <= 'F' => value - 'A' + 10,
        >= 'a' and <= 'f' => value - 'a' + 10,
        _ => -1,
    };

    private List<SessionLogFrames.Frame> BuildReframedFrames(SessionId id, LogRow row, bool merge)
    {
        var budget = WriteBatch.MaxPlaintextBytes;
        var output = new List<SessionLogFrames.Frame>();
        var pending = new System.Buffers.ArrayBufferWriter<byte>(budget);
        long pendingFirstSeq = 0;
        long pendingMinReplace = long.MaxValue;
        var pendingEvents = 0;
        var batch = new List<FrameRow>();
        var batchBytes = 0L;

        void FlushOutput()
        {
            if (pendingEvents == 0)
                return;
            var content = ZstdFrames.CompressFrame(pending.WrittenSpan);
            output.Add(new SessionLogFrames.Frame(pendingFirstSeq, pendingEvents, content)
            {
                MinReplaceStart = pendingMinReplace,
            });
            pending.ResetWrittenCount();
            pendingEvents = 0;
            pendingMinReplace = long.MaxValue;
        }

        void FlushBatch()
        {
            if (batch.Count == 0)
                return;
            var plains = DecompressBatch(batch);
            for (var index = 0; index < batch.Count; index += 1)
            {
                var frame = batch[index];
                var plain = plains[index];
                if (pendingEvents > 0 && pending.WrittenCount + plain.Length > budget)
                    FlushOutput();
                if (pendingEvents == 0)
                {
                    pendingFirstSeq = frame.FirstSeq;
                    pendingMinReplace = frame.MinReplaceStart;
                }
                plain.CopyTo(pending.GetSpan(plain.Length));
                pending.Advance(plain.Length);
                pendingEvents += frame.EventCount;
                pendingMinReplace = Math.Min(pendingMinReplace, frame.MinReplaceStart);
            }
            batch.Clear();
            batchBytes = 0;
        }

        using (var lease = Store.RentReader())
        {
            lease.Connection.Query(
                "SELECT first_seq, event_count, min_replace_start, bytes FROM frame WHERE session_id = ?1 ORDER BY first_seq",
                statement => statement.BindText(1, id.Value),
                statement =>
                {
                    var bytes = statement.Bytes(3) ?? [];
                    var firstSeq = statement.Int(0);
                    var eventCount = checked((int)statement.Int(1));
                    var minReplace = statement.Int(2);
                    var plainBytes = ZstdFrames.TryReadPlaintextSize(
                        bytes.AsSpan(0, Math.Min(bytes.Length, ZstdFrameHeaderBytes)), out var declared)
                        ? declared
                        : bytes.Length;
                    if (plainBytes > budget)
                    {
                        FlushBatch();
                        FlushOutput();
                        AppendResegmented(output, bytes, firstSeq, eventCount, budget);
                        return;
                    }
                    if (!merge)
                    {
                        output.Add(new SessionLogFrames.Frame(firstSeq, eventCount, bytes)
                        {
                            MinReplaceStart = minReplace,
                        });
                        return;
                    }
                    batch.Add(new FrameRow(firstSeq, eventCount, minReplace, bytes));
                    batchBytes += plainBytes;
                    if (batchBytes >= budget)
                        FlushBatch();
                });
        }
        FlushBatch();
        FlushOutput();
        return output;
    }

    private byte[][] DecompressBatch(IReadOnlyList<FrameRow> rows)
    {
        if (rows.Count == 1)
            return [ZstdFrames.DecompressFrame(rows[0].Bytes, 0)];
        var total = rows.Sum(row => row.Bytes.Length);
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

    private void AppendResegmented(List<SessionLogFrames.Frame> output, byte[] bytes, long firstSeq, int eventCount,
        int budget)
    {
        var events = SessionLogFrameCodec.DecodeFrame(bytes, firstSeq, eventCount);
        foreach (var frame in SessionFrameWriter.Encode(events, PackChunks, budget, compress: true))
        {
            output.Add(new SessionLogFrames.Frame(frame.FirstSeq, frame.EventCount, frame.Content)
            {
                MinReplaceStart = frame.MinReplaceStart,
            });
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
