using System.Text;
using System.Diagnostics;

namespace Dsh.SimdJsonBench;

/**
 * 三件事的独立测量（不依赖上面 bench 的分支）:
 *
 * 1. 整份日志的**明文/事件**均值: 只用 ZstdFrames 读帧头, 不必解压 —— 判断样本是否有偏。
 * 2. UTF8→UTF16 转码地板: 每行整段 GetString 一遍, 这是"结果必须是 .NET 字符串"时必须付的钱,
 *    与用哪个解析器无关。
 * 3. 采样: 跨整份日志均匀取帧。
 */
internal static class SampleExtractor
{
    private static readonly byte[] PackedMarker = "\"texts\":["u8.ToArray();

    /** 帧头里有明文长度, 所以"平均每条事件多少明文字节"可以不解压算出来。 */
    public static int Stats(string logPath)
    {
        var bytes = File.ReadAllBytes(logPath);
        var scan = Dsh.Persistence.ZstdFrames.Scan(bytes);
        var sizes = Dsh.Persistence.ZstdFrames.PlaintextSizes(bytes, scan.Frames);
        if (sizes is null)
        {
            Console.Error.WriteLine("frame headers do not declare plaintext sizes");
            return 1;
        }
        long total = 0;
        foreach (var size in sizes)
            total += size;
        Console.WriteLine($"frames={scan.Frames.Count:N0} damaged={scan.Damaged.Count} tornStart={scan.TornStart}");
        Console.WriteLine($"compressed={bytes.Length:N0} plaintext={total:N0} ratio={(double)total / bytes.Length:F2}x");
        return 0;
    }

    /** 每次只解一帧, 只保留该帧的第一行: 用来做"一分钟内看完全部日志"的类型普查。 */
    public static int Survey(string logPath)
    {
        var bytes = File.ReadAllBytes(logPath);
        var scan = Dsh.Persistence.ZstdFrames.Scan(bytes);
        var counts = new Dictionary<string, long>(StringComparer.Ordinal);
        var plaintext = 0L;
        var lines = 0L;
        for (var slot = 1; slot < scan.Frames.Count; slot += 1)
        {
            var frame = scan.Frames[slot];
            var plain = Dsh.Persistence.ZstdFrames.DecompressFrame(bytes, frame.Start, frame.End - frame.Start, (int)frame.Start);
            plaintext += plain.Length;
            var offset = 0;
            while (offset < plain.Length)
            {
                var newline = Array.IndexOf(plain, (byte)'\n', offset);
                if (newline < 0)
                    break;
                var line = plain.AsSpan(offset, newline - offset);
                offset = newline + 1;
                lines += 1;
                var type = TypeOf(line);
                counts[type] = counts.GetValueOrDefault(type) + 1;
            }
        }
        Console.WriteLine($"lines={lines:N0} plaintext={plaintext:N0} avg={plaintext / Math.Max(1, lines)}B/line");
        foreach (var (type, count) in counts.OrderByDescending(kv => kv.Value).Take(12))
            Console.WriteLine($"  {count,10:N0}  {type}");
        return 0;
    }

    public static int Run(string logPath, string outputPath, int maxLines, int maxBytes)
    {
        var bytes = File.ReadAllBytes(logPath);
        var scan = Dsh.Persistence.ZstdFrames.Scan(bytes);
        var frames = scan.Frames.Count - 1;
        if (frames < 1)
        {
            Console.Error.WriteLine($"no event frames in {logPath}");
            return 1;
        }
        var stride = Math.Max(1, frames / Math.Max(1, maxLines));
        using var output = new FileStream(outputPath, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 20);
        var lines = 0;
        var skipped = 0;
        var written = 0L;
        for (var slot = 1; slot <= frames && lines < maxLines && written < maxBytes; slot += stride)
            Write(slot);
        Console.WriteLine($"sample: {outputPath} frames={frames} stride={stride} lines={lines} bytes={written} skipped={skipped}");
        return 0;

        void Write(int slot)
        {
            var frame = scan.Frames[slot];
            var plain = Dsh.Persistence.ZstdFrames.DecompressFrame(bytes, frame.Start, frame.End - frame.Start, (int)frame.Start);
            var offset = 0;
            while (offset < plain.Length)
            {
                var newline = Array.IndexOf(plain, (byte)'\n', offset);
                if (newline < 0)
                    break;
                var line = plain.AsSpan(offset, newline - offset);
                offset = newline + 1;
                if (line.IsEmpty)
                    continue;
                if (line.IndexOf(PackedMarker) >= 0)
                {
                    skipped += 1;
                    continue;
                }
                if (written + line.Length + 1 > maxBytes)
                    return;
                output.Write(line);
                output.WriteByte((byte)'\n');
                written += line.Length + 1;
                lines += 1;
                if (lines >= maxLines)
                    return;
            }
        }
    }

    private static string TypeOf(ReadOnlySpan<byte> line)
    {
        var at = line.IndexOf("\"type\":"u8);
        if (at < 0)
            return "<none>";
        var cursor = at + 7;
        if (cursor >= line.Length || line[cursor] != (byte)'"')
            return "<not-string>";
        cursor += 1;
        var end = line[cursor..].IndexOf((byte)'"');
        return end < 0 ? "<unterminated>" : Encoding.UTF8.GetString(line.Slice(cursor, end));
    }
}
