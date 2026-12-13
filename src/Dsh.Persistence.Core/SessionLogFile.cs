using Dsh.Core;

namespace Dsh.Persistence;

/**
 * 按**路径**读一份会话日志: 帧视图、全量事件、目录枚举。
 *
 * 两个后端都要读 jsonl 日志字节 —— 文件后端就是它自己那份, 数据库后端在"第一次切到库里"时把现成的日志导进来。
 * 这些动作只依赖磁盘格式, 不依赖"谁在写", 所以放在格式层: 库插件因此不必引用文件插件。
 */
public static class SessionLogFile
{
    /** 日志 与 其帧索引并排读时的共享方式: 宿主可能正开着同一个会话在写。 */
    private const FileShare LiveReadShare = FileShare.ReadWrite | FileShare.Delete;

    /** 帧视图(头帧 + 按区间读帧); 索引缺失或只有头帧时返回 null(调用方决定退回事件读取还是重建索引)。 */
    public static SessionLogFrames? ReadFrames(string logPath)
    {
        if (SessionLogIndex.TryLoad(logPath) is not { Frames.Count: > 1 } index)
            return null;
        var headerFrame = ReadFrameBytes(logPath, index.Frames[0]);
        if (headerFrame is null)
            return null;
        var metadata = SessionLogHeader.ParseHeaderRecord(ZstdFrames.DecompressFrame(headerFrame, 0));
        return new SessionLogFrames(metadata.Meta, metadata.InheritedEventCount, headerFrame, index.EventCount,
            (fromEvent, maxEvents) => Covering(logPath, index.Frames, fromEvent, maxEvents))
        {
            TotalBytes = index.Length,
            ReadByteRange = (fromByte, maxBytes) => CoveringBytes(logPath, index.Frames, fromByte, maxBytes),
        };
    }

    /**
     * 按事件区间从文件读帧: 帧边界只落在行边界上, 所以交出的是"覆盖该区间的整帧"。
     *
     * **整段枚举共用一个句柄**: 现场那份 383MB 的会话是 104 万帧(一条事件一帧), 逐帧开关文件
     * 就是上百万次 open —— `SessionLogWindowReader.ReadFramePlain` 那条注释记的正是这笔账
     * (69,608 次打开 5.4 s vs 裸读全部字节 21 ms)。这里把句柄开在枚举外面, 每帧只 seek + read。
     */
    public static IEnumerable<SessionLogFrames.Frame> Covering(
        string path, IReadOnlyList<FrameEntry> entries, long fromEvent, int maxEvents)
    {
        var total = entries[^1].FirstSeq + entries[^1].EventCount;
        var start = Math.Clamp(fromEvent, 0, total);
        var count = maxEvents > 0 ? Math.Min(maxEvents, total - start) : total - start;
        if (count <= 0)
            yield break;
        var (from, to) = SessionLogIndex.Covering(entries, start, count);
        if (from < 0)
            yield break;
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, LiveReadShare);
        var buffer = Array.Empty<byte>();
        for (var slot = Math.Max(1, from); slot <= to; slot += 1)
        {
            var entry = entries[slot];
            var length = (int)(entry.End - entry.Start);
            if (buffer.Length < length)
                buffer = new byte[length];
            stream.Position = entry.Start;
            stream.ReadExactly(buffer, 0, length);
            yield return new SessionLogFrames.Frame(entry.FirstSeq, entry.EventCount, buffer[..length])
            {
                MinReplaceStart = entry.MinReplaceStart,
            };
        }
    }

    /**
     * 按**字节区间**从文件读帧: 起点回流到覆盖 fromByte 的那一帧(头帧除外 —— 它由帧视图单独带着), 装到 maxBytes 为止。
     *
     * 帧尾由索引给出, 所以这里不解压、不扫文件: 一次 seek 读一段连续字节即可。
     * 句柄只开一次, 段从前往后连续读 —— 与 `Covering` 同一个理由(逐帧开关文件就是上百万次 open)。
     */
    public static IEnumerable<SessionLogFrames.ByteFrame> CoveringBytes(
        string path, IReadOnlyList<FrameEntry> entries, long fromByte, int maxBytes)
    {
        // 头帧永远单独给: 事件帧从下标 1 起, 于是"从字节 0 开始"也落在第一帧事件帧上。
        var first = Math.Max(1, FirstFrameCovering(entries, fromByte));
        if (first >= entries.Count)
            yield break;
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, LiveReadShare);
        // 判据是"这段字节**覆盖到** fromByte + maxBytes", 不是"读够了 maxBytes 字节":
        // 起点会回流到帧起点(可能比 fromByte 早很多), 按读到的字节数停就会在末尾欠一截,
        // 而下一段的起点接在 fromByte + maxBytes 上 —— 中间那几帧于是谁都不读(事件会静默缺失)。
        var until = maxBytes > 0 ? fromByte + maxBytes : long.MaxValue;
        for (var slot = first; slot < entries.Count; slot += 1)
        {
            var entry = entries[slot];
            var length = (int)(entry.End - entry.Start);
            var bytes = new byte[length];
            stream.Position = entry.Start;
            stream.ReadExactly(bytes, 0, length);
            yield return new SessionLogFrames.ByteFrame(entry.Start, entry.End, entry.FirstSeq, entry.EventCount, bytes);
            if (entry.End >= until)
                yield break;
        }
    }

    /** 覆盖这一字节的那一帧的下标: 最后一个 Start <= fromByte 的帧(二分); 早于任何事件帧时给 1(第一帧事件帧)。 */
    private static int FirstFrameCovering(IReadOnlyList<FrameEntry> entries, long fromByte)
    {
        var low = 1;
        var high = entries.Count - 1;
        var found = 1;
        while (low <= high)
        {
            var middle = (low + high) / 2;
            if (entries[middle].Start > fromByte)
            {
                high = middle - 1;
                continue;
            }
            found = middle;
            low = middle + 1;
        }
        return found;
    }

    /**
     * 全量读出一份日志的事件(明文日志与 zstd 日志都走这里)。
     *
     * 只解压、不修不写: 读不出来的记录记成损伤并跳过, 与打开会话时的降级口径一致 ——
     * 导入要的是"能读出来的那部分", 而不是顺手改别人的日志文件。
     */
    public static IReadOnlyList<SessionEvent> ReadAllEvents(string logPath, Action<string>? warn = null)
    {
        var bytes = File.ReadAllBytes(logPath);
        if (bytes.Length == 0 || (bytes[0] != 0x28 || bytes[1] != 0xB5 || bytes[2] != 0x2F || bytes[3] != 0xFD))
            return SessionLogScannerCompat.ScanLog(bytes).Events;
        var scan = ZstdFrames.Scan(bytes);
        if (scan.Frames.Count == 0)
            throw new FormatException("empty or header-less Zstandard session log");
        var headerPlaintext = ZstdFrames.DecompressFrame(bytes, scan.Frames[0].Start,
            scan.Frames[0].End - scan.Frames[0].Start, scan.Frames[0].Start);
        var sizes = ZstdFrames.PlaintextSizes(bytes, scan.Frames);
        var (decoded, failed) = ZstdFrames.DecompressFramesResilient(scan.Frames, bytes, skip: 1, sizes);
        var scanner = new SessionLogScanner(headerPlaintext);
        scanner.WriteAll(decoded);
        var finished = scanner.Finish();
        var damaged = scan.Damaged.Count + failed.Count + finished.Damage.Records;
        if (damaged > 0)
        {
            warn?.Invoke($"log {logPath}: {damaged} unreadable record/frame(s) skipped; importing the readable prefix");
        }
        return finished.Events;
    }

    /** 目录里的全部会话(按日志头行读出): 导入时用它枚举, 与文件后端的 List 同一套磁盘布局。 */
    public static IEnumerable<SessionPersistenceSnapshot> List(string root)
    {
        if (!Directory.Exists(root))
            yield break;
        foreach (var project in Directory.EnumerateDirectories(root).OrderBy(path => path, StringComparer.Ordinal))
        {
            foreach (var session in Directory.EnumerateDirectories(project).OrderBy(path => path, StringComparer.Ordinal))
            {
                foreach (var compression in new[] { JsonlCompression.Zstd, JsonlCompression.None })
                {
                    var path = Path.Combine(session, $"session{JsonlLayout.LogSuffix(compression)}");
                    if (!File.Exists(path))
                        continue;
                    if (TryReadHeader(path) is not { } metadata)
                        continue;
                    yield return new SessionPersistenceSnapshot
                    {
                        Header = metadata.Meta,
                        InheritedEventCount = metadata.InheritedEventCount,
                        EventCount = SessionLogIndex.TryLoad(path)?.EventCount,
                        SizeBytes = new FileInfo(path).Length,
                        Revision = path,
                    };
                    break;
                }
            }
        }
    }

    /** 日志的头帧/头行 → 会话头; 读不出来返回 null(交给调用方决定是跳过还是报错)。 */
    public static SessionStorageMetadata? TryReadHeader(string logPath)
    {
        try
        {
            var bytes = File.ReadAllBytes(logPath);
            if (bytes.Length == 0)
                return null;
            if (bytes[0] != 0x28 || bytes[1] != 0xB5 || bytes[2] != 0x2F || bytes[3] != 0xFD)
            {
                var headerEnd = Array.IndexOf(bytes, (byte)'\n');
                return headerEnd < 0 ? null : SessionLogHeader.ParseHeaderRecord(bytes.AsSpan(0, headerEnd + 1).ToArray());
            }
            var scan = ZstdFrames.Scan(bytes, maxFrames: 1);
            return scan.Frames.Count == 0
                ? null
                : SessionLogHeader.ParseHeaderRecord(
                    ZstdFrames.DecompressFrame(bytes, scan.Frames[0].Start, scan.Frames[0].End - scan.Frames[0].Start, scan.Frames[0].Start));
        }
        catch (Exception error) when (error is IOException or FormatException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static byte[]? ReadFrameBytes(string path, FrameEntry entry)
    {
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, LiveReadShare);
            var bytes = new byte[entry.End - entry.Start];
            stream.Position = entry.Start;
            stream.ReadExactly(bytes);
            return bytes;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }
}
