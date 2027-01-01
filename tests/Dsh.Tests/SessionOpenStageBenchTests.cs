using System.Diagnostics;
using System.Globalization;
using System.Text;
using Dsh.Core;
using Dsh.Gui.Services;
using Dsh.Gui.ViewModels;
using Dsh.Llm;
using Dsh.Persistence;
using Dsh.RemoteHost;
using Dsh.RemoteHost.Client;

namespace Dsh.Tests;

/**
 * 打开链路分段基准: 把"打开一条大真实会话"拆成几段分别计时, 用来定位长等待落在哪一段。
 *
 * 分段与产品代码同源: 表头探针、日志字节取回、索引构建、投影全走 `HostChatSession`/`RemoteHistoryLoader`/
 * `SessionEventLog`/`MainViewModel` 本身; 这里只负责组装输入与打印时间, 不重写任何打开逻辑。
 * 语料是本机真实会话(只读复制进隔离 home), 不生成合成日志。DSH_STAGE_TOP 取最大的几份。
 */
[Collection("Bench")]
[Trait("Category", "Bench")]
public sealed class SessionOpenStageBenchTests
{
    private const string LogFileName = "session.jsonl.zstd";
    private const string SurfacePattern = "*.surface";

    [Fact(Explicit = true)]
    public async Task OpeningTheLargestSessions_ReportsPerStageTimings() => await HeadlessGui.RunAsync(async () =>
    {
        var top = TopSessions();
        Assert.NotEmpty(top);
        var rows = new StringBuilder("session,logBytes,open_ms,decode_ms,project_ms,cachedOpen_ms,cachedProject_ms,messages,stall_ms,phase").AppendLine();
        foreach (var (name, directory, bytes) in top)
        {
            await using var environment = await GuiTestEnvironment.CreateIsolatedAsync();
            var cache = ProjectionCache.ForHome(environment.App.Home.Root);
            var staged = Stage(environment, name, directory);
            var id = SessionId.Create(Path.GetFileName(staged));
            ClearDerived(staged, cache, Path.GetFileName(staged));

            var clock = Stopwatch.StartNew();
            var chat = await environment.OpenChatAsync(id, cache, waitForHistory: false);
            await chat.HistoryReadyAsync();
            var openMs = clock.ElapsedMilliseconds;
            var phase = chat.OpenPhaseText;

            // 只要解码、不做投影: 等后台预热(帧索引)跑完再量, 免得把并行争抢算进解码时间。
            await Task.Delay(4000, TestContext.Current.CancellationToken);
            var decodeClock = Stopwatch.StartNew();
            var batches = 0;
            var decoded = 0L;
            await foreach (var batch in chat.HistoryBatchesAsync().ConfigureAwait(true))
            {
                batches += 1;
                decoded += batch.Count;
            }
            var decodeMs = decodeClock.ElapsedMilliseconds;
            Console.WriteLine($"{name}: open={openMs}ms decode={decodeMs}ms batches={batches} events={decoded}");
            Console.WriteLine($"  phase: {phase}");
            Console.Out.Flush();

            // 帧级并行解析那条路(ParseWhole)的同量对比: 决定"解码"值不值得并行化。
            var client = (RemoteHostClient)await chat.ClientAsync();
            var head = await client.GetSessionSnapshotRangeAsync(id.Value, 0, 1, TestContext.Current.CancellationToken);
            var parallelChunks = await RemoteHistoryLoader.LoadChunksAsync(client, id.Value, head.LogLength, TestContext.Current.CancellationToken);
            var parallelClock = Stopwatch.StartNew();
            var allocatedBefore = GC.GetTotalAllocatedBytes(precise: true);
            var parsed = RemoteHistoryLoader.ParseWhole(parallelChunks);
            var parallelMs = parallelClock.ElapsedMilliseconds;
            var parallelAllocated = (GC.GetTotalAllocatedBytes(precise: true) - allocatedBefore) / (1024 * 1024);
            Console.WriteLine($"  ParseWhole: {parallelMs}ms events={parsed?.Count} alloc={parallelAllocated}MB");
            Console.Out.Flush();
            parsed = null;

            // 第二次打开(仍是缓存冷, 宿主与页缓存已热): 量完整投影(整份字节按段流式到 + 解码 + 建视图模型)。
            var chat2 = await environment.OpenChatAsync(id, cache, waitForHistory: false);
            clock.Restart();
            var viewModel = new MainViewModel(environment.App, chat2);
            await GuiTestEnvironment.WaitForAsync(viewModel, () => viewModel.LastOpenCost is { InteractiveMs: >= 0 });
            var projectMs = clock.ElapsedMilliseconds;
            var cost = viewModel.LastOpenCost!.Value;

            Console.WriteLine($"  project={projectMs}ms messages={viewModel.Messages.Count} "
                + $"firstPaint={cost.FirstPaintMs}ms interactive={cost.InteractiveMs}ms stall={cost.StallMs}ms total={cost.TotalMs}ms");
            Console.WriteLine($"  chat2 phase: {chat2.OpenPhaseText}");
            Console.Out.Flush();

            // 缓存命中再开一次: "日常切换"那条路的分段(表头探针 / 缓存解码 / 增量)。
            var projectionDirectory = cache.PathFor(MachineSpec.LocalName, id.Value);
            var manifestPath = Path.Combine(projectionDirectory, "manifest.json");
            var saveClock = Stopwatch.StartNew();
            while (!File.Exists(manifestPath) && saveClock.ElapsedMilliseconds < 20000)
                await Task.Delay(100, TestContext.Current.CancellationToken);
            Console.WriteLine($"  projection cache saved={File.Exists(manifestPath)} after={saveClock.ElapsedMilliseconds}ms "
                + $"bytes={(File.Exists(manifestPath) ? new FileInfo(manifestPath).Length : 0)}");
            Console.Out.Flush();
            var cachedClock = Stopwatch.StartNew();
            var cachedChat = await environment.OpenChatAsync(id, cache);
            var cachedOpenMs = cachedClock.ElapsedMilliseconds;
            cachedClock.Restart();
            var cachedViewModel = new MainViewModel(environment.App, cachedChat);
            await GuiTestEnvironment.WaitForAsync(cachedViewModel, () => cachedViewModel.LastOpenCost is not null);
            var cachedProjectMs = cachedClock.ElapsedMilliseconds;
            var cachedCost = cachedViewModel.LastOpenCost!.Value;
            Console.WriteLine($"  cached: open={cachedOpenMs}ms project={cachedProjectMs}ms messages={cachedViewModel.Messages.Count} "
                + $"cachedProjection={cachedChat.CachedProjection is not null} "
                + $"firstPaint={cachedCost.FirstPaintMs}ms interactive={cachedCost.InteractiveMs}ms stall={cachedCost.StallMs}ms total={cachedCost.TotalMs}ms");
            Console.WriteLine($"  cached phase: {cachedChat.OpenPhaseText}");
            var persistence = environment.App.Ctx.Get<ISessionPersistence>(ISessionPersistence.ServiceName)!;
            var hostClock = Stopwatch.StartNew();
            var tailSlice = persistence.TryReadLogSlice(id, head.TotalEventCount - 1, 1);
            var tailSliceMs = hostClock.ElapsedMilliseconds;
            hostClock.Restart();
            var tailChunk = persistence.TryReadLogChunk(id, 0, 1);
            var headChunkMs = hostClock.ElapsedMilliseconds;
            Console.WriteLine($"  host TryReadLogSlice(last,1)={tailSliceMs}ms bytes={tailSlice?.Bytes.Length} "
                + $"TryReadLogChunk(0,1)={headChunkMs}ms bytes={tailChunk?.Bytes.Length}");
            Console.Out.Flush();
            _ = cachedViewModel;

            rows.Append(name).Append(',').Append(bytes).Append(',')
                .Append(openMs.ToString(CultureInfo.InvariantCulture)).Append(',')
                .Append(decodeMs.ToString(CultureInfo.InvariantCulture)).Append(',')
                .Append(projectMs.ToString(CultureInfo.InvariantCulture)).Append(',')
                .Append(cachedOpenMs.ToString(CultureInfo.InvariantCulture)).Append(',')
                .Append(cachedProjectMs.ToString(CultureInfo.InvariantCulture)).Append(',')
                .Append(viewModel.Messages.Count.ToString(CultureInfo.InvariantCulture)).Append(',')
                .Append(cost.StallMs.ToString(CultureInfo.InvariantCulture)).Append(',')
                .Append(phase.Replace(',', ';').ReplaceLineEndings(" ")).AppendLine();
            try { Directory.Delete(staged, recursive: true); } catch (IOException) { }
        }
        var path = Path.Combine(TempTree.RepositoryRoot, "artifacts", $"session-open-stage-{DateTime.Now:yyyyMMdd-HHmmss}.csv");
        await File.WriteAllTextAsync(path, rows.ToString());
        Console.WriteLine($"CSV: {path}");
    }, TimeSpan.FromMinutes(60));

    [Fact(Explicit = true)]
    public void ListingDatabaseSessions_ReportsSizeAndCreatedDate()
    {
        var source = Environment.GetEnvironmentVariable("DSH_STAGE_DB") ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".dsh", "sessions.db");
        var copy = CopyDatabase(source);
        try
        {
            using var persistence = new Dsh.Persistence.Database.DatabaseSessionPersistence(copy, warn: message => Console.WriteLine($"warn: {message}"));
            var rows = persistence.List()
                .OrderByDescending(snapshot => snapshot.EventCount ?? 0)
                .Take(25)
                .ToList();
            foreach (var snapshot in rows)
            {
                Console.WriteLine($"{snapshot.Header.Id.Value} created={DateTimeOffset.FromUnixTimeMilliseconds(snapshot.Header.CreatedAt):yyyy-MM-dd HH:mm} "
                    + $"events={snapshot.EventCount} bytes={snapshot.SizeBytes} title={snapshot.Header.Title}");
            }
            Console.Out.Flush();
            Assert.NotEmpty(rows);
        }
        finally
        {
            TryDeleteDatabase(copy);
        }
    }

    /** 把库文件连同它的日志/写前日志一起复制出来: 原库被运行中的宿主占着, 只能读它的副本。 */
    private static string CopyDatabase(string source)
    {
        var directory = Path.Combine(TempTree.RepositoryRoot, "artifacts", $"stage-db-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        var target = Path.Combine(directory, "sessions.db");
        File.Copy(source, target, overwrite: true);
        foreach (var suffix in new[] { "-log", "-wal", "-shm" })
            if (File.Exists(source + suffix))
                File.Copy(source + suffix, target + suffix, overwrite: true);
        return target;
    }

    private static void TryDeleteDatabase(string path)
    {
        try
        {
            Directory.Delete(Path.GetDirectoryName(path)!, recursive: true);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
        }
    }

    private static List<(string Name, string Directory, long Bytes)> TopSessions()    {
        var all = new List<(string Name, string Directory, long Bytes)>();
        var root = Environment.GetEnvironmentVariable("DSH_STAGE_CORPUS")
            ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".dsh", "sessions");
        if (!Directory.Exists(root))
            Assert.Skip($"未找到真实会话目录: {root}");
        foreach (var project in Directory.EnumerateDirectories(root))
            foreach (var session in Directory.EnumerateDirectories(project))
            {
                var log = Path.Combine(session, LogFileName);
                if (File.Exists(log))
                    all.Add(($"{Path.GetFileName(project)}/{Path.GetFileName(session)}", session, new FileInfo(log).Length));
            }
        var count = int.TryParse(Environment.GetEnvironmentVariable("DSH_STAGE_TOP"), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) && parsed > 0
            ? parsed
            : 1;
        return [.. all.OrderByDescending(item => item.Bytes).Take(count)];
    }

    private static string Stage(GuiTestEnvironment environment, string name, string source)
    {
        var project = name.Split('/')[0];
        var target = Path.Combine(environment.App.Home.Root, "sessions", project, Path.GetFileName(source));
        Directory.CreateDirectory(target);
        foreach (var file in Directory.EnumerateFiles(source))
            File.Copy(file, Path.Combine(target, Path.GetFileName(file)), overwrite: true);
        return target;
    }

    private static void ClearDerived(string logPath, ProjectionCache cache, string sessionId)
    {
        foreach (var sidecar in Directory.EnumerateFiles(Path.GetDirectoryName(logPath)!, SurfacePattern))
            File.Delete(sidecar);
        var projection = cache.PathFor(MachineSpec.LocalName, sessionId);
        if (Directory.Exists(projection))
            Directory.Delete(projection, recursive: true);
    }
}
