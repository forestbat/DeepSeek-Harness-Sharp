using Dsh.Agent;
using Dsh.Core;
using Dsh.Llm;
using Dsh.Persistence;

namespace Dsh.SimdJsonBench;

/**
 * 把冷开拆成几段, 全部走产品代码。每段单独一个进程跑（--stage）, 否则前一段的 GB 级分配会污染后一段:
 *   decompress  只解压所有帧（纯 zstd）
 *   envelopes   只扫信封, 不建负载
 *   read        全量读（当前的 JSONL 路径）
 *   restore     折叠 + 建会话
 */
internal static class CostProbe
{
    public static int Run(string[] args)
    {
        if (args.Length < 4)
        {
            Console.Error.WriteLine("usage: cost <sessionsRoot> <sessionIdPrefix> <decompress|envelopes|read|restore>");
            return 2;
        }
        DshJson.RegisterResolver(DshCoreJsonContext.Default);
        var persistence = new JsonlSessionPersistence(args[1]);
        var match = persistence.List()
            .FirstOrDefault(snapshot => snapshot.Header.Id.Value.StartsWith(args[2], StringComparison.Ordinal));
        if (match is null)
            return 2;
        var id = match.Header.Id;
        Console.WriteLine($"stage={args[3]} session={id.Value} bytes={match.SizeBytes:N0}");
        var logPath = Directory
            .EnumerateFiles(args[1], "session.jsonl.zstd", SearchOption.AllDirectories)
            .FirstOrDefault(path => path.Contains(id.Value, StringComparison.OrdinalIgnoreCase));
        if (logPath is null)
            return 2;

        switch (args[3])
        {
            case "decompress":
            {
                var bytes = File.ReadAllBytes(logPath);
                var scan = ZstdFrames.Scan(bytes);
                var before = GC.GetTotalAllocatedBytes(precise: true);
                var watch = System.Diagnostics.Stopwatch.StartNew();
                long plaintext = 0;
                for (var slot = 1; slot < scan.Frames.Count; slot += 1)
                {
                    var frame = scan.Frames[slot];
                    plaintext += ZstdFrames.DecompressFrame(bytes, frame.Start, frame.End - frame.Start, (int)frame.Start).Length;
                }
                watch.Stop();
                Console.WriteLine($"{watch.Elapsed.TotalMilliseconds:F0}ms plaintext={plaintext:N0} alloc {(GC.GetTotalAllocatedBytes(precise: true) - before) / 1024.0 / 1024.0:F0}MB");
                return 0;
            }
            case "envelopes":
            {
                if (persistence.TryReadLogSlice(id, 0, int.MaxValue) is not { } slice)
                    return 2;
                var before = GC.GetTotalAllocatedBytes(precise: true);
                var watch = System.Diagnostics.Stopwatch.StartNew();
                var envelopes = SessionLogFrameCodec.ReadEnvelopes(slice.Bytes, 0, long.MaxValue);
                watch.Stop();
                Console.WriteLine($"{watch.Elapsed.TotalMilliseconds:F0}ms envelopes={envelopes.Count:N0} alloc {(GC.GetTotalAllocatedBytes(precise: true) - before) / 1024.0 / 1024.0:F0}MB");
                return 0;
            }
            case "read":
            {
                using var handle = persistence.Open(id, SessionAccess.Read);
                var gen0 = GC.CollectionCount(0);
                var gen1 = GC.CollectionCount(1);
                var gen2 = GC.CollectionCount(2);
                var before = GC.GetTotalAllocatedBytes(precise: true);
                var watch = System.Diagnostics.Stopwatch.StartNew();
                var read = handle.Read();
                watch.Stop();
                Console.WriteLine(
                    $"{watch.Elapsed.TotalMilliseconds:F0}ms events={read.Count:N0} alloc {(GC.GetTotalAllocatedBytes(precise: true) - before) / 1024.0 / 1024.0:F0}MB "
                    + $"gc=({GC.CollectionCount(0) - gen0},{GC.CollectionCount(1) - gen1},{GC.CollectionCount(2) - gen2}) live={GC.GetTotalMemory(false) / 1024.0 / 1024.0:F0}MB");
                return 0;
            }
            case "restore":
            {
                using var handle = persistence.Open(id, SessionAccess.Read);
                var before = GC.GetTotalAllocatedBytes(precise: true);
                var watch = System.Diagnostics.Stopwatch.StartNew();
                var session = SessionRestore.Restore(id, persistence, handle);
                watch.Stop();
                Console.WriteLine($"{watch.Elapsed.TotalMilliseconds:F0}ms alloc {(GC.GetTotalAllocatedBytes(precise: true) - before) / 1024.0 / 1024.0:F0}MB windowed={session.ResidentFrom > 0}");
                return 0;
            }
            default:
                return 2;
        }
    }
}

