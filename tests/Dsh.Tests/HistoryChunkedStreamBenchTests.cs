using System.Diagnostics;
using System.Globalization;
using System.Text;
using Dsh.Boot;
using Dsh.Core;
using Dsh.Llm;
using Dsh.Persistence;
using Dsh.RemoteHost;

namespace Dsh.Tests;

/**
 * 分块流整段取历史的性能基线: 遍历 `~/.dsh/sessions` 里全部 ≥5MB 的真实会话, 逐份记下
 *
 *  - 取字节(宿主按字节区间切、客户端 K 段并发的墙钟时间);
 *  - 帧级并行解析(每段 `SessionLogSliceParser.ParseParallel`)的墙钟时间;
 *  - 事件条数与宿主报的 `TotalEventCount` 是否相等, 以及整段是否从 #0 起连续。
 *
 * 结果写到 `artifacts/chunked-stream.csv`, 与 `plans/会话历史传输-分页与分块流-2026-12-10.md` §11 的基线逐条对比。
 * 语料不存在时跳过 —— 这是性能取证, 不是回归门槛。
 */
[Collection(SerialProcessCollection.Name)]
[Trait("Category", "Bench")]
public sealed class HistoryChunkedStreamBenchTests
{
    private const long MinLogBytes = 5 * 1024 * 1024;

    [Fact(Timeout = 3_600_000)]
    public async Task RealSessions_ChunkedStream_StaysWithinTheBaseline()
    {
        var root = CorpusRoot();
        if (root is null)
            Assert.Skip("没有真实会话副本(artifacts/real-sessions-copy/sessions 或 ~/.dsh/sessions 都不存在)");
        var picks = PickCorpus(root);
        if (picks.Count == 0)
            Assert.Skip($"语料目录 {root} 里没有 ≥5MB 的会话");
        var ct = TestContext.Current.CancellationToken;

        await using var fixture = await HarnessHostFixture.CreateAsync("chunkbench", ct);
        foreach (var (project, id, _) in picks)
            Seed(fixture.Environment.App.Home, root, project, id);
        var client = await fixture.ConnectAsync("bench", ct);

        var rows = new List<string>
        {
            "session,mb,events,reported_events,chunks,fetch_ms,parse_ms,whole_ms,contiguous_and_complete,resident_from_zero,bytes",
        };
        var failures = new StringBuilder();
        foreach (var (_, id, megabytes) in picks)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                rows.Add(await MeasureAsync(client, id, megabytes, ct));
            }
            catch (Exception error) when (error is IOException or FormatException or InvalidOperationException
                or StreamJsonRpc.RemoteInvocationException)
            {
                failures.AppendLine($"{id}: {error.Message}");
            }
        }
        await WriteCsvAsync(rows, ct);
        await Console.Out.WriteLineAsync(string.Join(Environment.NewLine, rows), ct);
        Assert.True(failures.Length == 0, $"有些会话取不回来:{Environment.NewLine}{failures}");
    }


    /**
     * 同一份会话、同一台机器上直接对比两条搬字节的路: 二进制通道(默认)与 JSON 文本(base64)。
     *
     * 两份宿主只有"是否通告 sessions.logchunk.channel"这一处不同, 其余完全一样; 两条路交错跑若干轮取中位数,
     * 免得把机器状态的漂移读成传输方式的差别。
     */
    [Fact(Timeout = 3_600_000)]
    public async Task RealSessions_ChannelAndJsonPaths_Compared()
    {
        var root = CorpusRoot();
        if (root is null)
            Assert.Skip("没有真实会话副本(artifacts/real-sessions-copy/sessions 或 ~/.dsh/sessions 都不存在)");
        var picks = PickCorpus(root).OrderByDescending(pick => pick.Megabytes).Take(3).ToList();
        if (picks.Count == 0)
            Assert.Skip("语料目录里没有 >=5MB 的会话");
        var ct = TestContext.Current.CancellationToken;
        await using var binary = await HarnessHostFixture.CreateAsync("chunkbench-bin", ct);
        await using var json = await HarnessHostFixture.CreateAsync("chunkbench-json", ct, hiddenCapabilities: ["sessions.logchunk.channel"]);
        foreach (var (project, id, _) in picks)
        {
            Seed(binary.Environment.App.Home, root, project, id);
            Seed(json.Environment.App.Home, root, project, id);
        }
        var binaryClient = await binary.ConnectAsync("binary", ct);
        var jsonClient = await json.ConnectAsync("json", ct);
        List<string> rows = ["session,mb,path,round,ms,log_bytes"];
        foreach (var (_, id, megabytes) in picks)
        {
            var head = await binaryClient.GetSessionSnapshotRangeAsync(id, 0, 1, ct);
            var binaryMs = new List<double>();
            var jsonMs = new List<double>();
            for (var round = 0; round < PathRounds; round++)
            {
                binaryMs.Add(await TimeChunksAsync(binaryClient, id, head.LogLength, ct));
                jsonMs.Add(await TimeChunksAsync(jsonClient, id, head.LogLength, ct));
            }
            rows.Add($"{id},{megabytes},binary,{PathRounds},{Median(binaryMs):F0},{head.LogLength}");
            rows.Add($"{id},{megabytes},json,{PathRounds},{Median(jsonMs):F0},{head.LogLength}");
        }
        await Console.Out.WriteLineAsync(string.Join(Environment.NewLine, rows), ct);
    }

    private const int PathRounds = 3;

    private static async Task<double> TimeChunksAsync(RemoteHostClient client, string id, long totalBytes, CancellationToken ct)
    {
        var clock = Stopwatch.StartNew();
        var chunks = await RemoteHistoryLoader.LoadChunksAsync(client, id, totalBytes, ct);
        clock.Stop();
        Assert.NotNull(chunks);
        return clock.Elapsed.TotalMilliseconds;
    }

    private static double Median(List<double> samples)
    {
        var sorted = samples.OrderBy(value => value).ToList();
        return sorted.Count % 2 == 1 ? sorted[sorted.Count / 2] : (sorted[sorted.Count / 2 - 1] + sorted[sorted.Count / 2]) / 2;
    }
    /** 一份会话: 按客户端真实路径取整段(字节分段 + 帧级并行解析), 分别计时。 */
    private static async Task<string> MeasureAsync(RemoteHostClient client, string id, long megabytes, CancellationToken ct)
    {
        var head = await client.GetSessionSnapshotRangeAsync(id, 0, 1, ct);
        var total = head.TotalEventCount;
        Assert.True(total > 0, $"{id}: 语料会话没有事件");

        // 取字节: 与 `RemoteHistoryLoader.LoadWholeAsync` 同一条路(段数 = 核数, 段大小 = 总字节 / 段数)。
        var clock = Stopwatch.StartNew();
        await Console.Error.WriteLineAsync($"debug caps: {string.Join(',', client.Hello.Capabilities ?? [])} loglen={head.LogLength}");
        var chunks = await RemoteHistoryLoader.LoadChunksAsync(client, id, head.LogLength, ct);
        var fetchMs = clock.ElapsedMilliseconds;
        Assert.NotNull(chunks);
        var bytes = chunks.Sum(chunk => (long)chunk.Bytes.Length);

        // 帧级并行解析: 每段一次(与整段取历史里的解析是同一段代码)。相邻两段会重叠几条(帧边界吸附),
        // 拼接按序号去重 —— 与 `RemoteHistoryLoader` 同一条判据。
        clock.Restart();
        var events = new List<SessionEvent>((int)Math.Min(total, Array.MaxLength));
        var contiguous = true;
        var expected = 0L;
        foreach (var chunk in chunks)
        {
            if (!string.Equals(chunk.ContentHash, SessionLogSlice.HashOf(chunk.Bytes), StringComparison.Ordinal))
                throw new FormatException($"{id}: 段 @{chunk.FromByte} 的内容哈希不符");
            foreach (var sessionEvent in SessionLogSliceParser.ParseParallel(chunk.Bytes, chunk.FromSeq))
            {
                if (sessionEvent.Seq < expected)
                    continue;
                if (sessionEvent.Seq != expected)
                    contiguous = false;
                events.Add(sessionEvent);
                expected = sessionEvent.Seq + 1;
            }
        }
        var parseMs = clock.ElapsedMilliseconds;
        var whole = chunks[^1].NextByte >= chunks[0].TotalBytes || chunks[0].TotalBytes <= 0;
        // 与 TUI 打开时同一件事: 整段事件装得进一个 Session, 且常驻起点是 #0(没有"更早的历史要再取")。
        var session = Session.FromRestore(SessionId.Create(id), events, head.Header, inheritedEventCount: 0, sealSeed: false);
        var resident = session.ResidentFrom == 0 && session.Seq == total;
        var row = string.Create(CultureInfo.InvariantCulture,
            $"{id},{megabytes},{events.Count},{total},{chunks.Count},{fetchMs},{parseMs},{fetchMs + parseMs},"
            + $"{contiguous && whole && events.Count == total},{resident},{bytes}");
        return row;
    }

    private static async Task WriteCsvAsync(List<string> rows, CancellationToken ct)
    {
        var path = Path.Combine(TempTree.RepositoryRoot, "artifacts", "chunked-stream.csv");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        await File.WriteAllLinesAsync(path, rows, ct);
    }

    /** 与 `TuiRemoteHistoryTests` 同一份语料: 真实会话的只读副本。 */
    private static string? CorpusRoot()
    {
        var copy = Path.Combine(TempTree.RepositoryRoot, "artifacts", "real-sessions-copy", "sessions");
        if (Directory.Exists(copy))
            return copy;
        var live = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".dsh", "sessions");
        return Directory.Exists(live) ? live : null;
    }

    private static List<(string Project, string Id, long Megabytes)> PickCorpus(string root)
        => [.. Directory.EnumerateDirectories(root)
            .SelectMany(project => Directory.EnumerateDirectories(project)
                .Select(id => (Project: Path.GetFileName(project), Id: Path.GetFileName(id),
                    Log: Path.Combine(id, "session.jsonl.zstd"))))
            .Where(entry => File.Exists(entry.Log))
            .Select(entry => (entry.Project, entry.Id, Bytes: new FileInfo(entry.Log).Length))
            .Where(entry => entry.Bytes >= MinLogBytes)
            .OrderByDescending(entry => entry.Bytes)
            .Select(entry => (entry.Project, entry.Id, Megabytes: entry.Bytes / 1024 / 1024))];

    private static void Seed(HarnessHome home, string root, string project, string id)
    {
        var source = Path.Combine(root, project, id);
        var target = Path.Combine(home.SessionsPath, project, id);
        Directory.CreateDirectory(target);
        foreach (var file in Directory.EnumerateFiles(source))
        {
            var name = Path.GetFileName(file);
            // 写票属于写它的那个进程, 复制过去会让这份副本认别人的号。
            if (name.StartsWith("lease.", StringComparison.Ordinal) || name == "ticket.json")
                continue;
            File.Copy(file, Path.Combine(target, name), overwrite: true);
        }
    }
}
