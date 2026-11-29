using System.Diagnostics;
using System.Text.Json;
using Dsh.Core;
using Dsh.Llm;

namespace Dsh.SimdJsonBench;

/**
 * 同一份明文 NDJSON 上的六个对照, 目的只有一个:
 * 把"分词"、"每条记录的托管固定开销"、"接管互操作往返"三件事分开量, 而不是靠推断。
 *
 * 1  STJ  整条反序列化成 SessionEvent          —— 现在的冷开路径
 * 2  STJ  Utf8JsonReader 扫完所有 token          —— 分词成本（不建对象）
 * 3  STJ  Utf8JsonReader 只读信封, 跳过 data      —— 折叠真正需要的最小工作
 * 4  simdjson DOM 全字段在 native 侧遍历一遍       —— 一次 P/Invoke 覆盖整份
 * 5  simdjson DOM 只取信封（type/seq）            —— 与 3 同口径的 native 版
 * 6  simdjson DOM 每文档一次托管回调               —— 量 interop 往返本身
 * 7  纯 C 行切分 + 抓 "seq" 数字                  —— 任何解析器都要打败的地板
 */
internal static class Program
{
    private const int WarmupRounds = 2;

    public static int Main(string[] args)
    {
        if (args.Length < 2)
        {
            Console.Error.WriteLine("usage: Dsh.SimdJsonBench <extract|bench> ...");
            return 2;
        }
        DshJson.RegisterResolver(DshCoreJsonContext.Default);
        return args[0] switch
        {
            "extract" => extract(args),
            "stats" => stats(args),
            "survey" => survey(args),
            "probe" => Dsh.SimdJsonBench.PayloadProbe.Run(args),
            "cost" => Dsh.SimdJsonBench.CostProbe.Run(args),
            "fold" => Dsh.SimdJsonBench.FoldProbe.Run(args),
            "foldcost" => Dsh.SimdJsonBench.FoldCostProbe.Run(args),
            "retain" => Dsh.SimdJsonBench.RetainProbe.Run(args),
            "lazyread" => Dsh.SimdJsonBench.LazyReadProbe.Run(args),
            _ => bench(args),
        };
        static int stats(string[] argv) => argv.Length < 2 ? fail("usage: stats <logPath>") : SampleExtractor.Stats(argv[1]);
        static int survey(string[] argv) => argv.Length < 2 ? fail("usage: survey <logPath>") : SampleExtractor.Survey(argv[1]);

        static int extract(string[] argv)
        {
            if (argv.Length < 4)
                return fail("usage: extract <logPath> <outputPath> <maxLines> [maxBytes]");
            var maxBytes = argv.Length > 4 ? int.Parse(argv[4]) : int.MaxValue;
            return SampleExtractor.Run(argv[1], argv[2], int.Parse(argv[3]), maxBytes);
        }
    }

    private static int bench(string[] argv)
    {
        var samplePath = argv[1];
        var rounds = argv.Length > 2 ? int.Parse(argv[2]) : 3;
        var nativePath = argv.Length > 3 ? argv[3] : Path.Combine(AppContext.BaseDirectory, "sj_bridge.dll");
        var payload = File.ReadAllBytes(samplePath);
        var lines = CountLines(payload);
        Console.WriteLine($"sample {samplePath}");
        Console.WriteLine($"bytes={payload.Length:N0} lines={lines:N0}");
        Console.WriteLine();

        var one = Measure("1 STJ deserialize SessionEvent (cold-open path)", rounds, payload, DeserializeEvents);
        var two = Measure("2 STJ Utf8JsonReader full token scan", rounds, payload, ScanAllTokens);
        var three = Measure("3 STJ Utf8JsonReader envelope only", rounds, payload, ScanEnvelopeManaged);
        var sourced = Measure("9 STJ deserialize, source-gen resolver only", rounds, payload, DeserializeEventsSourceGen);

        if (!File.Exists(nativePath))
        {
            Console.Error.WriteLine($"native bridge not found: {nativePath}; skipping simdjson rows");
            return 0;
        }
        var bridge = NativeBridge.Load(nativePath);
        Console.WriteLine($"native: {System.Runtime.InteropServices.Marshal.PtrToStringAnsi(bridge.Version())}");
        var four = Measure("4 simdjson DOM walk all fields (native)", rounds, payload, body =>
            Check(bridge.ParseManyFull(body, out var docs, out _), docs));
        var five = Measure("5 simdjson DOM envelope only (native)", rounds, payload, body =>
            Check(bridge.ParseManyEnvelope(body, out var docs, out _), docs));
        var six = Measure("6 simdjson DOM one managed callback/doc", rounds, payload, body =>
            Check(bridge.ParseManyCallback(body, out var docs), docs));
        var seven = Measure("7 C line scan + seq digits (no JSON)", rounds, payload, body =>
            Check(bridge.ScanSeqOnly(body, out var docs, out _), docs));
        var eight = Measure("8 native parse + managed object floor", rounds, payload, body =>
            Check(bridge.ParseManyFull(body, out var docs, out _), docs) + BuildObjects((int)docs));
        var ten = Measure("10 realistic object build only (no JSON)", rounds, payload, body =>
            BuildRealisticObjects(CountLines(body)));
        var eleven = Measure("11 STJ scan + materialize every string", rounds, payload, ScanAndMaterializeStrings);
        var seqs = new long[lines + 1024];
        var times = new long[lines + 1024];
        var hashes = new int[lines + 1024];
        var thirteen = Measure("13 managed line split only (offsets)", rounds, payload, SplitLines);
        var twelve = Measure("12 simdjson arrays + lazy events (candidate)", rounds, payload, body =>
        {
            var status = bridge.ParseManyArrays(body, seqs, times, hashes, out var count);
            if (status != 0)
                throw new InvalidOperationException($"arrays failed: {status}");
            return LazyEvents(seqs, times, hashes, count);
        });

        Console.WriteLine();
        Console.WriteLine("== per-document (µs) ==");
        Report("1 STJ deserialize", one, lines);
        Report("2 STJ full scan", two, lines);
        Report("3 STJ envelope", three, lines);
        Report("4 simdjson all fields", four, lines);
        Report("5 simdjson envelope", five, lines);
        Report("6 simdjson + callback", six, lines);
        Report("7 pure C scan", seven, lines);
        Report("8 native parse + object floor", eight, lines);
        Report("9 STJ source-gen only", sourced, lines);
        Report("10 realistic object build only", ten, lines);
        Report("11 STJ scan + all strings", eleven, lines);
        Report("12 simdjson arrays + lazy events", twelve, lines);
        Report("13 managed line split only", thirteen, lines);
        return 0;
    }

    /**
     * 候选设计的托管侧: 按 native 填好的信封数组建"延迟负载"事件对象。
     * 负载(type→payload)留到真正需要时再解 —— 这条路径对应折叠只读信封的场景。
     */
    private static int LazyEvents(long[] seqs, long[] times, int[] hashes, int count)
    {
        var bag = new SessionEvent[count];
        for (var index = 0; index < count; index += 1)
        {
            var hash = hashes[index];
            bag[index] = new SessionEvent
            {
                Type = hash == SafetyHash ? SafetyDecisionAuditPayload.EventType : "unknown",
                Seq = seqs[index],
                Time = times[index],
                Data = new DeferredPayload(),
            };
        }
        GC.KeepAlive(bag);
        return count;
    }

    /** 延迟负载的替身: 只是"等到需要时再解"这件事的最便宜占位。 */
    private sealed record DeferredPayload : SessionEventPayload
    {
        public override string Type => SafetyDecisionAuditPayload.EventType;
    }

    /** fnv1a("safety/decision") */
    private static readonly int SafetyHash = Fnv1a("safety/decision");

    private static int Fnv1a(string text)
    {
        var hash = 2166136261u;
        foreach (var symbol in text)
        {
            hash ^= symbol;
            hash *= 16777619u;
        }
        return (int)hash;
    }

    /**
     * "把每个字符串都变成 .NET string"的地板: 逐个 Value 取 GetString()。
     * 任何解析器想把结果交给托管代码都得付这笔钱, 与分词器速度无关。
     */
    private static int ScanAndMaterializeStrings(byte[] body)
    {
        var strings = 0;
        long checksum = 0;
        var start = 0;
        while (start < body.Length)
        {
            var newline = Array.IndexOf(body, (byte)'\n', start);
            var end = newline < 0 ? body.Length : newline;
            if (end > start)
            {
                var reader = new Utf8JsonReader(body.AsSpan(start, end - start));
                while (reader.Read())
                {
                    if (reader.TokenType != JsonTokenType.String)
                        continue;
                    var text = reader.GetString();
                    strings += 1;
                    checksum += text!.Length;
                }
                start = end + 1;
            }
            else
            {
                start = end + 1;
            }
        }
        GC.KeepAlive(checksum);
        return strings;
    }

    /**
     * 与真实样本同形状的对象图（一条 safety/decision 信封 + 一个 14 字段 payload）:
     * 用来量"必须把结果变成托管对象"这件事本身的地板, 与选哪个解析器无关。
     */
    private static int BuildRealisticObjects(int count)
    {
        var bag = new SessionEvent[count];
        for (var index = 0; index < count; index += 1)
            bag[index] = new SessionEvent
            {
                Type = SafetyDecisionAuditPayload.EventType,
                Seq = index,
                Time = 1794914980918,
                Ignorable = true,
                Data = new SafetyDecisionAuditPayload(
                    RuleId: null,
                    RuleKind: "default",
                    AutoApprove: true,
                    Decision: "allow",
                    Tool: "read",
                    Dialect: null,
                    MatchedField: [],
                    MatchedPattern: [],
                    Path: @"D:\RIDERPROJECTS\DEEPSEEK-HARNESS-SHARP\SRC\DSH.TUI\SERVICES\TUISETTINGS.CS",
                    Intent: "read",
                    SessionId: "345b074a-52b8-456d-8f38-ce2db04d2eb4",
                    CallId: "call-6edfed32-874e-4a5b-a599-b9a0968c9ff7",
                    Timestamp: 1794914980918),
            };
        GC.KeepAlive(bag);
        return count;
    }

    /**
     * "解析结果必须变成托管对象"这件事本身的成本下界: 只按文档数建同量级的对象,
     * 不做任何 JSON 工作。用来判断 row 4/5 与 row 1 之间那 500ms 到底有多少是"建对象"造成的。
     */
    private static int BuildObjects(int count)
    {
        var bag = new SessionEvent[count];
        for (var index = 0; index < count; index += 1)
            bag[index] = new SessionEvent
            {
                Type = SessionEventTypes.StepStart,
                Seq = index,
                Time = index,
                Data = new StepStartPayload(index, 0),
            };
        GC.KeepAlive(bag);
        return count;
    }

    /** 纯托管的分词下限: 只找换行符, 不碰 JSON。托管侧连"切行"都要多少钱。 */
    private static int SplitLines(byte[] body)
    {
        var lines = 0;
        var cursor = 0;
        while (cursor < body.Length)
        {
            var newline = body.AsSpan(cursor).IndexOf((byte)'\n');
            if (newline < 0)
                break;
            lines += 1;
            cursor += newline + 1;
        }
        return lines;
    }

    /** 只挂源生成上下文（没有反射解析器兜底）: 量"去掉反射分派"本身能拿多少。 */
    private static int DeserializeEventsSourceGen(byte[] body)
    {
        var events = 0;
        var start = 0;
        while (start < body.Length)
        {
            var newline = Array.IndexOf(body, (byte)'\n', start);
            var end = newline < 0 ? body.Length : newline;
            if (end > start)
            {
                var sessionEvent = JsonSerializer.Deserialize(
                    body.AsSpan(start, end - start), DshCoreJsonContext.Default.SessionEvent);
                if (sessionEvent is null)
                    throw new InvalidOperationException("deserialize failed");
                events += 1;
            }
            start = end + 1;
        }
        return events;
    }

    private static void Report(string label, (double Ms, long Allocated, int Value) row, int lines)
        => Console.WriteLine($"{label,-26} {row.Ms,9:F1}ms  {row.Ms * 1000 / Math.Max(1, lines),7:F3}µs/doc  alloc {row.Allocated / 1024.0 / 1024.0,7:F1}MB");

    private static int Check(int status, ulong documents)
        => status == 0 ? (int)documents : throw new InvalidOperationException($"native call failed: {status}");

    private static int DeserializeEvents(byte[] body)
    {
        var events = 0;
        var start = 0;
        while (start < body.Length)
        {
            var newline = Array.IndexOf(body, (byte)'\n', start);
            var end = newline < 0 ? body.Length : newline;
            if (end > start)
            {
                var sessionEvent = JsonSerializer.Deserialize(body.AsSpan(start, end - start), DshJson.Info<SessionEvent>());
                if (sessionEvent is null)
                    throw new InvalidOperationException("deserialize failed");
                events += 1;
            }
            start = end + 1;
        }
        return events;
    }

    /** NDJSON: Utf8JsonReader 一次只吃一个文档, 所以逐行喂（分词成本本身不受影响）。 */
    private static int ScanAllTokens(byte[] body)
    {
        var documents = 0;
        var start = 0;
        while (start < body.Length)
        {
            var newline = Array.IndexOf(body, (byte)'\n', start);
            var end = newline < 0 ? body.Length : newline;
            if (end > start)
            {
                var reader = new Utf8JsonReader(body.AsSpan(start, end - start));
                while (reader.Read())
                {
                }
                documents += 1;
            }
            start = end + 1;
        }
        return documents;
    }

    /** 与 simdjson 的"只取信封"同口径: 读 type/seq 两个标量, 其余值一律 Skip(不建对象)。 */
    private static int ScanEnvelopeManaged(byte[] body)
    {
        var documents = 0;
        var start = 0;
        while (start < body.Length)
        {
            var newline = Array.IndexOf(body, (byte)'\n', start);
            var end = newline < 0 ? body.Length : newline;
            if (end > start)
            {
                var reader = new Utf8JsonReader(body.AsSpan(start, end - start));
                if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject)
                    throw new InvalidOperationException("bad envelope");
                while (reader.Read() && reader.TokenType != JsonTokenType.EndObject)
                {
                    if (reader.TokenType != JsonTokenType.PropertyName)
                        throw new InvalidOperationException("bad envelope");
                    reader.Read();
                    reader.Skip();
                }
                documents += 1;
            }
            start = end + 1;
        }
        return documents;
    }

    private static (double Ms, long Allocated, int Value) Measure(
        string label, int rounds, byte[] payload, Func<byte[], int> body)
    {
        for (var round = 0; round < WarmupRounds; round += 1)
            _ = body(payload);
        var best = double.MaxValue;
        var allocated = 0L;
        var value = 0;
        for (var round = 0; round < rounds; round += 1)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
            var before = GC.GetAllocatedBytesForCurrentThread();
            var watch = Stopwatch.StartNew();
            value = body(payload);
            watch.Stop();
            allocated = GC.GetAllocatedBytesForCurrentThread() - before;
            best = Math.Min(best, watch.Elapsed.TotalMilliseconds);
            Console.WriteLine($"  {label}: {watch.Elapsed.TotalMilliseconds,9:F1}ms alloc {allocated / 1024.0 / 1024.0,8:F1}MB n={value:N0}");
        }
        return (best, allocated, value);
    }

    private static int CountLines(byte[] payload)
    {
        var lines = 0;
        foreach (var symbol in payload)
            if (symbol == (byte)'\n')
                lines += 1;
        return lines;
    }

    private static int fail(string message)
    {
        Console.Error.WriteLine(message);
        return 2;
    }
}



