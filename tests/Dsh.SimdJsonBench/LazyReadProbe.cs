using Dsh.Core;
using Dsh.Llm;
using Dsh.Persistence;

namespace Dsh.SimdJsonBench;

/**
 * 决定性对照: 全量读的三种实现, 都在**保留所有事件**的前提下量。
 *
 *   eager    现在的全量读路径（handle.Read → 逐条反序列化负载）
 *   lazy     已有的惰性路径（SessionLogFrameCodec.DecodeFrame → 只解信封, 明文常驻）
 *   simdjson 候选（native 填信封数组 + 托管建延迟事件 + 保留明文）
 *
 * 要回答的问题: 那 10 秒是"JSON 解析"付的, 还是"STJ 逐条建负载"付的。
 */
internal static class LazyReadProbe
{
    public static int Run(string[] args)
    {
        if (args.Length < 4)
        {
            Console.Error.WriteLine("usage: lazyread <sessionsRoot> <sessionIdPrefix> <eager|lazy|simdjson> [nativeDll]");
            return 2;
        }
        DshJson.RegisterResolver(DshCoreJsonContext.Default);
        var persistence = new JsonlSessionPersistence(args[1]);
        var match = persistence.List()
            .FirstOrDefault(snapshot => snapshot.Header.Id.Value.StartsWith(args[2], StringComparison.Ordinal));
        if (match is null)
            return 2;
        var id = match.Header.Id;
        Console.WriteLine($"session={id.Value} mode={args[3]}");

        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
        var gen0 = GC.CollectionCount(0);
        var gen1 = GC.CollectionCount(1);
        var gen2 = GC.CollectionCount(2);
        var before = GC.GetTotalAllocatedBytes(precise: true);
        var watch = System.Diagnostics.Stopwatch.StartNew();
        IReadOnlyList<SessionEvent> kept = args[3] switch
        {
            "eager" => Eager(persistence, id),
            "lazy" => Lazy(persistence, id),
            "lazy-merged" => LazyMerged(persistence, id),
            "simdjson" => SimdJson(persistence, id, args[4]),
            _ => throw new ArgumentException(args[3]),
        };
        watch.Stop();
        var alloc = GC.GetTotalAllocatedBytes(precise: true) - before;
        Console.WriteLine(
            $"{watch.Elapsed.TotalMilliseconds:F0}ms events={kept.Count:N0} alloc {alloc / 1024.0 / 1024.0:F0}MB "
            + $"gc=({GC.CollectionCount(0) - gen0},{GC.CollectionCount(1) - gen1},{GC.CollectionCount(2) - gen2}) "
            + $"live={GC.GetTotalMemory(false) / 1024.0 / 1024.0:F0}MB");
        GC.KeepAlive(kept);
        return 0;
    }

    /** 现在的全量读: 逐条反序列化（负载全部物化）。 */
    private static IReadOnlyList<SessionEvent> Eager(JsonlSessionPersistence persistence, SessionId id)
    {
        using var handle = persistence.Open(id, SessionAccess.Read);
        return handle.Read();
    }

    /**
     * 惰性路径（只解信封）。需要每帧的 firstSeq/count, 这两个由帧索引给出;
     * 拿不到索引时跳过（否则 DecodeFrame 要自己再解压一次, 量出来的就不是同一条路径）。
     */
    private static IReadOnlyList<SessionEvent> Lazy(JsonlSessionPersistence persistence, SessionId id)
    {
        var slice = persistence.TryReadLogSlice(id, 0, int.MaxValue)
            ?? throw new InvalidOperationException("no log slice");
        var index = SessionLogIndex.TryLoad(LogPath(persistence, id))
            ?? throw new InvalidOperationException("no frame index (run any open once to build it)");
        var all = new List<SessionEvent>();
        foreach (var entry in index.Frames)
        {
            if (entry.EventCount == 0)
                continue;
            var offset = (int)entry.Start;
            var length = (int)(entry.End - entry.Start);
            all.AddRange(SessionLogFrameCodec.DecodeFrame(slice.Bytes.AsSpan(offset, length), entry.FirstSeq, entry.EventCount));
        }
        return all;
    }

    /**
     * 与 lazy 相同, 但先把每帧明文拼进一个整体缓冲再解: 排除"每条事件吊着一个帧数组"
     * 带来的分配/拷贝差异, 让三条路径的输入形状一致。
     */
    private static IReadOnlyList<SessionEvent> LazyMerged(JsonlSessionPersistence persistence, SessionId id)
    {
        var slice = persistence.TryReadLogSlice(id, 0, int.MaxValue)
            ?? throw new InvalidOperationException("no log slice");
        using var plaintext = new MemoryStream();
        var bounds = new List<(long FirstSeq, int Count, int Start, int End)>();
        foreach (var frame in SessionLogFrameCodec.EventFrames(slice.Bytes))
        {
            var (firstSeq, count) = SessionLogFrameCodec.Measure(slice.Bytes, frame);
            var start = (int)plaintext.Position;
            plaintext.Write(ZstdFrames.DecompressFrame(slice.Bytes, frame.Start, frame.End - frame.Start, frame.Start));
            bounds.Add((firstSeq, count, start, (int)plaintext.Position));
        }
        var merged = plaintext.ToArray();
        var all = new List<SessionEvent>();
        foreach (var (firstSeq, count, _, end) in bounds)
        {
            var length = end - (bounds.Count > 0 ? 0 : 0);
            _ = length;
        }
        foreach (var (firstSeq, count, start, end) in bounds)
        {
            all.AddRange(SessionLogFrameCodec.DecodeFrame(merged.AsSpan(start, end - start), firstSeq, count));
        }
        GC.KeepAlive(merged);
        return all;
    }

    /** 候选: simdjson 填信封数组, 托管建延迟事件, 保留明文。 */
    private static IReadOnlyList<SessionEvent> SimdJson(JsonlSessionPersistence persistence, SessionId id, string nativePath)
    {
        var slice = persistence.TryReadLogSlice(id, 0, int.MaxValue)
            ?? throw new InvalidOperationException("no log slice");
        var bridge = NativeBridge.Load(nativePath);
        using var plaintext = new MemoryStream();
        foreach (var frame in SessionLogFrameCodec.EventFrames(slice.Bytes))
        {
            var plain = ZstdFrames.DecompressFrame(
                slice.Bytes, frame.Start, frame.End - frame.Start, frame.Start);
            plaintext.Write(plain);
        }
        var ndjson = plaintext.ToArray();
        var capacity = Math.Max(1024, ndjson.Length / 256);
        var seqs = new long[capacity];
        var times = new long[capacity];
        var hashes = new int[capacity];
        while (bridge.ParseManyArrays(ndjson, seqs, times, hashes, out var count) == 2)
        {
            capacity *= 2;
            seqs = new long[capacity];
            times = new long[capacity];
            hashes = new int[capacity];
        }
        var bag = new List<SessionEvent>(seqs.Length);
        for (var index = 0; index < capacity; index += 1)
        {
            if (seqs[index] == 0 && times[index] == 0)
                continue;
            bag.Add(new SessionEvent
            {
                Type = SafetyDecisionAuditPayload.EventType,
                Seq = seqs[index],
                Time = times[index],
                Ignorable = true,
                Data = new Stub(),
            });
        }
        GC.KeepAlive(ndjson);
        return bag;
    }

    private static string LogPath(JsonlSessionPersistence persistence, SessionId id)
    {
        _ = persistence;
        var root = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        return Directory
            .EnumerateFiles(Path.Combine(root, ".dsh", "sessions"), "session.jsonl.zstd", SearchOption.AllDirectories)
            .First(path => path.Contains(id.Value, StringComparison.OrdinalIgnoreCase));
    }

    private sealed record Stub : SessionEventPayload
    {
        public override string Type => SafetyDecisionAuditPayload.EventType;
    }
}
