using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using Dsh.Core;
using Dsh.Gui.Services;
using Dsh.Interaction;
using Dsh.Gui.ViewModels;
using Dsh.Llm;
using Dsh.RemoteHost;

namespace Dsh.Tests;

/**
 * 诊断: 已经打开过的会话再打开一次, 投影缓存到底命不命中、还要重新投影多少条。
 *
 * 现场的样子: 第二次进入同一条会话时界面先从"落后 N 条"开始, 直到整段重放完才回来。
 * 这里每次开一条真实的库会话, 带上真实的投影缓存目录(第一次是用户 home 里那一份, 之后是上一次打开写下的),
 * 打印缓存命中与否、从哪个序号起补、以及界面在打开期间出现过的活性文本。
 *
 * DSH_DB_PATH: 会话库(省略则用 home 下那份); DSH_DB_SESSIONS: 分号分隔的会话 id。
 */
[Collection("Bench")]
[Trait("Category", "Bench")]
public sealed class SessionReopenCacheBenchTests
{
    [Fact(Explicit = true)]
    public async Task ReopeningTheSameSession_ReportsWhetherTheProjectionCacheHits() => await HeadlessGui.RunAsync(async () =>
    {
        var database = CopyDatabase(SourceDatabase());
        var sessions = Sessions(database);
        Assert.NotEmpty(sessions);
        var carry = Path.Combine(TempTree.RepositoryRoot, "artifacts", $"reopen-cache-{Guid.NewGuid():N}");
        try
        {
            var settings = $"""
                logging:
                  file: false
                storage:
                  session_store:
                    backend: database
                    database: "{database.Replace("\\", "\\\\", StringComparison.Ordinal)}"
                """;
            foreach (var id in sessions)
            {
                for (var pass = 1; pass <= 3; pass += 1)
                {
                    await using var environment = await GuiTestEnvironment.CreateIsolatedAsync(settings);
                    var cache = ProjectionCache.ForHome(environment.App.Home.Root);
                    var target = cache.PathFor(MachineSpec.LocalName, id);
                    var source = pass == 1 ? RealCacheDirectory(id) : Path.Combine(carry, id);
                    CopyDirectory(source, target);
                    var manifest = DescribeManifest(target);
                    var chat = await environment.OpenChatAsync(SessionId.Create(id), cache, waitForHistory: true);
                    var phase = chat.OpenPhaseText;
                    var openMs = chat.OpenMs;
                    var cached = chat.CachedProjection;
                    var total = chat.TotalEventCount;
                    var samples = new List<string>();
                    var watch = Stopwatch.StartNew();
                    await using var viewModel = new MainViewModel(environment.App, chat);
                    void Sample()
                    {
                        var text = viewModel.ActivityText;
                        if (text.Length > 0 && (samples.Count == 0 || samples[^1] != text))
                            samples.Add($"{watch.ElapsedMilliseconds}ms:{text}");
                    }
                    Sample();
                    while (viewModel.LastOpenCost is null && watch.ElapsedMilliseconds < 60000)
                    {
                        await Task.Delay(5, TestContext.Current.CancellationToken);
                        Sample();
                    }
                    await Task.Delay(400, TestContext.Current.CancellationToken);
                    Sample();
                    Console.WriteLine($"{id} pass={pass} cached={(cached is not null)} cachedNext={cached?.NextSeq ?? -1} "
                        + $"total={total} messages={viewModel.Messages.Count} status=\"{viewModel.StatusText}\" open={openMs}ms "
                        + $"cost={viewModel.LastOpenCost?.TotalMs}ms firstPaint={viewModel.LastOpenCost?.FirstPaintMs}ms");
                    Console.WriteLine($"  cache before : {manifest}");
                    Console.WriteLine($"  activity     : [{string.Join(" | ", samples)}]");
                    Console.WriteLine($"  phase        : {phase}");
                    if (cached is null)
                        DumpCacheGap(source, viewModel);
                    Console.Out.Flush();
                    await WaitForManifestAsync(cache, id, TestContext.Current.CancellationToken);
                    CopyDirectory(cache.PathFor(MachineSpec.LocalName, id), Path.Combine(carry, id));
                }
            }
        }
        finally
        {
            TryDeleteDirectory(carry);
            TryDeleteDatabase(database);
        }
    }, TimeSpan.FromMinutes(90));

    /** 缓存里存下了哪些消息、现在投影里又有哪些: 差出来的那几条就是缓存对不上的原因。 */
    private static void DumpCacheGap(string cacheDirectory, MainViewModel viewModel)
    {
        var stored = new List<(long Seq, long RenderSeq, string Text)>();
        var manifestPath = Path.Combine(cacheDirectory, "manifest.json");
        if (File.Exists(manifestPath) && ProjectionChunkCodec.DecodeManifest(File.ReadAllBytes(manifestPath)) is { } manifest)
        {
            foreach (var entry in manifest.Blocks)
            {
                var path = Path.Combine(cacheDirectory, "blocks", $"{entry.FirstSeq}-{entry.EndSeq}.bin");
                if (!File.Exists(path) || ProjectionChunkCodec.DecodeBlock(File.ReadAllBytes(path)) is not { } block)
                    continue;
                stored.AddRange(block.Messages.Select(message => (message.Seq ?? -1, message.RenderSeq, message.Text ?? "")));
            }
            var tailPath = Path.Combine(cacheDirectory, "tail.bin");
            if (File.Exists(tailPath) && ProjectionChunkCodec.DecodeTail(File.ReadAllBytes(tailPath)) is { } tail)
                stored.AddRange(tail.Messages.Select(message => (message.Seq ?? -1, message.RenderSeq, message.Text ?? "")));
        }
        var live = viewModel.Messages
            .Where(message => !message.IsQueued)
            .Select(message => (message.Seq ?? -1, message.RenderSeq, message.Text ?? ""))
            .ToList();
        Console.WriteLine($"  stored={stored.Count} live={live.Count}");
        var keys = stored.Select(item => (item.Seq, item.RenderSeq, item.Text)).ToHashSet();
        foreach (var (seq, renderSeq, text) in live)
        {
            if (keys.Contains((seq, renderSeq, text)))
                continue;
            var prefix = text[..Math.Min(30, text.Length)];
            Console.WriteLine($"  only live: seq={seq} renderSeq={renderSeq} len={text.Length} text=\"{text[..Math.Min(60, text.Length)]}\" ... \"{text[Math.Max(0, text.Length - 80)..]}\"");
            foreach (var candidate in stored.Where(item => item.Text.StartsWith(prefix, StringComparison.Ordinal)))
                Console.WriteLine($"    stored counterpart: seq={candidate.Seq} renderSeq={candidate.RenderSeq} len={candidate.Text.Length} "
                    + $"text=\"{candidate.Text[..Math.Min(40, candidate.Text.Length)]}\" ... \"{candidate.Text[Math.Max(0, candidate.Text.Length - 80)..]}\"");
        }
    }

    /** 缓存目录里的清单摘要: 命中判据全靠这几个数(见 ProjectionCache.ReadSnapshot)。 */
    private static string DescribeManifest(string directory)
    {
        var manifest = Path.Combine(directory, "manifest.json");
        if (!File.Exists(manifest))
            return "(none)";
        try
        {
            using var document = JsonDocument.Parse(File.ReadAllText(manifest));
            var root = document.RootElement;
            static string Field(JsonElement element, string name)
                => element.TryGetProperty(name, out var value) ? value.ToString() : "-";
            return $"nextSeq={Field(root, "nextSeq")} totalEvents={Field(root, "totalEvents")} "
                + $"logLength={Field(root, "logLength")} contiguous={Field(root, "contiguous")} "
                + $"lastEventType={Field(root, "lastEventType")} blocksEndSeq={Field(root, "blocksEndSeq")}";
        }
        catch (JsonException error)
        {
            return $"(unreadable: {error.Message})";
        }
    }

    private static string RealCacheDirectory(string sessionId)
        => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            ".dsh", "cache", "projection-cache", MachineSpec.LocalName, sessionId);

    private static void CopyDirectory(string source, string target)
    {
        if (!Directory.Exists(source))
            return;
        Directory.CreateDirectory(target);
        foreach (var file in Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories))
        {
            var path = Path.Combine(target, Path.GetRelativePath(source, file));
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.Copy(file, path, overwrite: true);
        }
    }

    private static async Task WaitForManifestAsync(ProjectionCache cache, string sessionId, CancellationToken cancellationToken)
    {
        var manifest = Path.Combine(cache.PathFor(MachineSpec.LocalName, sessionId), "manifest.json");
        var deadline = Stopwatch.StartNew();
        var last = DateTime.MinValue;
        while (deadline.ElapsedMilliseconds < 30000)
        {
            await Task.Delay(100, cancellationToken);
            if (!File.Exists(manifest))
                continue;
            var written = File.GetLastWriteTimeUtc(manifest);
            if (written == last)
                return;
            last = written;
        }
    }

    private static string SourceDatabase()
        => Environment.GetEnvironmentVariable("DSH_DB_PATH")
            ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".dsh", "sessions.db");

    private static List<string> Sessions(string database)
    {
        if (Environment.GetEnvironmentVariable("DSH_DB_SESSIONS") is { Length: > 0 } listed)
            return [.. listed.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)];
        using var persistence = new Dsh.Persistence.Database.DatabaseSessionPersistence(database, warn: message => Console.WriteLine($"warn: {message}"));
        return [.. persistence.List().Select(snapshot => snapshot.Header.Id.Value)];
    }

    private static string CopyDatabase(string source)
    {
        var directory = Path.Combine(TempTree.RepositoryRoot, "artifacts", $"db-reopen-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        var target = Path.Combine(directory, "sessions.db");
        File.Copy(source, target, overwrite: true);
        foreach (var suffix in new[] { "-log", "-wal", "-shm" })
            if (File.Exists(source + suffix))
                File.Copy(source + suffix, target + suffix, overwrite: true);
        return target;
    }

    private static void TryDeleteDatabase(string path) => TryDeleteDirectory(Path.GetDirectoryName(path)!);

    private static void TryDeleteDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path))
                Directory.Delete(path, recursive: true);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
        }
    }
}
