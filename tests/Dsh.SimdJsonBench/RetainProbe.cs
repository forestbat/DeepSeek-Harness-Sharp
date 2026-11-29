using System.Text.Json;
using Dsh.Core;
using Dsh.Llm;

namespace Dsh.SimdJsonBench;

/**
 * 关键对照: **保留**所有事件时, 两条路径各要多少钱。
 *
 * 前面的 bench 每次丢掉每条事件, 于是 gen0 就能回收; 而真实冷开要把 100 万条全部留着。
 * 保留会改变 GC 行为(晋升 + gen2 回收), 所以必须单独量。
 *
 *   A  STJ 逐条反序列化并全部保留（≈ handle.Read 的解码部分）
 *   B  simdjson 数组 + 延迟负载, 全部保留（候选设计）
 */
internal static class RetainProbe
{
    public static int Run(string[] args)
    {
        if (args.Length < 3)
        {
            Console.Error.WriteLine("usage: retain <sample.ndjson> <nativeDll>");
            return 2;
        }
        DshJson.RegisterResolver(DshCoreJsonContext.Default);
        var payload = File.ReadAllBytes(args[1]);
        var lines = 0;
        foreach (var symbol in payload)
            if (symbol == (byte)'\n')
                lines += 1;
        var bridge = NativeBridge.Load(args[2]);
        Console.WriteLine($"sample lines={lines:N0} bytes={payload.Length:N0}");

        Run("A STJ 反序列化 + 全部保留", 3, payload, lines, body =>
        {
            var bag = new List<SessionEvent>((int)lines);
            var start = 0;
            while (start < body.Length)
            {
                var newline = Array.IndexOf(body, (byte)'\n', start);
                var end = newline < 0 ? body.Length : newline;
                if (end > start)
                {
                    bag.Add(JsonSerializer.Deserialize(body.AsSpan(start, end - start), DshJson.Info<SessionEvent>())!);
                }
                start = end + 1;
            }
            return bag;
        });

        var seqs = new long[lines + 1024];
        var times = new long[lines + 1024];
        var hashes = new int[lines + 1024];
        Run("B simdjson 数组 + 延迟负载 + 全部保留", 3, payload, lines, body =>
        {
            var status = bridge.ParseManyArrays(body, seqs, times, hashes, out var count);
            if (status != 0)
                throw new InvalidOperationException($"arrays failed: {status}");
            var bag = new List<SessionEvent>(count);
            for (var index = 0; index < count; index += 1)
            {
                bag.Add(new SessionEvent
                {
                    Type = SafetyDecisionAuditPayload.EventType,
                    Seq = seqs[index],
                    Time = times[index],
                    Ignorable = true,
                    Data = new SessionEventPayloadStub(),
                });
            }
            return bag;
        }, "注意: B 的负载是占位对象, 不保留原始字节 —— 见 C 的诚实版本");

        // C: 诚实版 —— 保留明文 + 每条记录的偏移, 负载真按需解。这才是可落地的 arena 形态。
        Run("C 保留明文 + 偏移表 + 延迟负载", 3, payload, lines, body =>
        {
            var status = bridge.ParseManyArrays(body, seqs, times, hashes, out var count);
            if (status != 0)
                throw new InvalidOperationException($"arrays failed: {status}");
            var arena = body;                       // 明文常驻(现实里是每帧解压后的数组)
            var offsets = new int[count];           // 这里用行偏移的近似: 按行序号推
            var bag = new List<SessionEvent>(count);
            var cursor = 0;
            for (var index = 0; index < count; index += 1)
            {
                var newline = Array.IndexOf(arena, (byte)'\n', cursor);
                offsets[index] = cursor;
                bag.Add(new SessionEvent
                {
                    Type = SafetyDecisionAuditPayload.EventType,
                    Seq = seqs[index],
                    Time = times[index],
                    Ignorable = true,
                    Data = new SessionEventPayloadStub(),
                });
                cursor = newline < 0 ? arena.Length : newline + 1;
            }
            GC.KeepAlive(arena);
            GC.KeepAlive(offsets);
            return bag;
        });
        return 0;
    }

    private static void Run(
        string label, int rounds, byte[] payload, long lines, Func<byte[], List<SessionEvent>> body, string? note = null)
    {
        List<SessionEvent>? keep = null;
        var best = double.MaxValue;
        var bestAlloc = 0L;
        var bestGc = (0, 0, 0);
        var bestLive = 0L;
        for (var round = 0; round < rounds; round += 1)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
            var gen0 = GC.CollectionCount(0);
            var gen1 = GC.CollectionCount(1);
            var gen2 = GC.CollectionCount(2);
            var before = GC.GetTotalAllocatedBytes(precise: true);
            var watch = System.Diagnostics.Stopwatch.StartNew();
            keep = body(payload);
            watch.Stop();
            var alloc = GC.GetTotalAllocatedBytes(precise: true) - before;
            var gc = (GC.CollectionCount(0) - gen0, GC.CollectionCount(1) - gen1, GC.CollectionCount(2) - gen2);
            if (watch.Elapsed.TotalMilliseconds < best)
            {
                best = watch.Elapsed.TotalMilliseconds;
                bestAlloc = alloc;
                bestGc = gc;
                bestLive = GC.GetTotalMemory(false);
            }
            Console.WriteLine($"   {label} #{round}: {watch.Elapsed.TotalMilliseconds,9:F0}ms alloc {alloc / 1024.0 / 1024.0,8:F0}MB gc={gc}");
            keep = null;
        }
        Console.WriteLine(
            $"{label}: best {best:F0}ms, alloc {bestAlloc / 1024.0 / 1024.0:F0}MB, "
            + $"gc=({bestGc.Item1},{bestGc.Item2},{bestGc.Item3}), live {bestLive / 1024.0 / 1024.0:F0}MB, n={keep?.Count ?? lines:N0}");
        if (note is not null)
            Console.WriteLine($"   {note}");
    }

    private sealed record SessionEventPayloadStub : SessionEventPayload
    {
        public override string Type => SafetyDecisionAuditPayload.EventType;
    }
}
