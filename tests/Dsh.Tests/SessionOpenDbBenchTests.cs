using System.Diagnostics;
using System.Globalization;
using System.Text;
using Dsh.Agent;
using Dsh.Core;
using Dsh.Gui.Services;
using Dsh.Gui.ViewModels;
using Dsh.Llm;
using Dsh.RemoteHost;

namespace Dsh.Tests;

/**
 * 数据库后端的会话打开基准: 会话库就是生产用的那份 `sessions.db`, 被测会话从环境变量里点。
 *
 * 与 JSONL 语料基准分开的理由: 新会话只写进库(不落 jsonl 目录), 而库的读路径与文件后端是两套(帧字节偏移索引、MVCC)。
 * 打开走产品路径(本地宿主 + Fleet 客户端 + `HostChatSession` + `MainViewModel`), 只把窗口换成 headless;
 * 每次测量前先复制一份库, 测完删掉, 不碰正在运行的那份。
 *
 * DSH_DB_SESSIONS: 分号分隔的会话 id(省略则取库里事件最多的三份)。
 */
[Collection("Bench")]
[Trait("Category", "Bench")]
public sealed class SessionOpenDbBenchTests
{
    [Fact(Explicit = true)]
    public async Task OpeningDatabaseSessions_ReportsColdAndCachedOpen() => await HeadlessGui.RunAsync(async () =>
    {
        var database = CopyDatabase(SourceDatabase());
        var sessions = Sessions(database);
        Assert.NotEmpty(sessions);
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
            var rows = new StringBuilder(
                "session,cold_open_ms,cold_firstPaint_ms,cold_interactive_ms,cold_stall_ms,cold_total_ms," +
                "cached_open_ms,cached_firstPaint_ms,cached_interactive_ms,cached_stall_ms,cached_total_ms,messages,phase").AppendLine();
            foreach (var id in sessions)
            {
                await using var environment = await GuiTestEnvironment.CreateIsolatedAsync(settings);
                var cache = ProjectionCache.ForHome(environment.App.Home.Root);
                ClearProjectionCache(cache, id);

                var cold = await OpenAsync(environment, id, cache, TestContext.Current.CancellationToken);
                // 打开那一次发起的投影保存是后台任务: 等它把清单写出来再开第二次, 量的才是"缓存命中"那条路。
                await WaitForManifestAsync(cache, id, TestContext.Current.CancellationToken);
                var cached = await OpenAsync(environment, id, cache, TestContext.Current.CancellationToken);
                Console.WriteLine($"{id}: cold open={cold.OpenMs}ms firstPaint={cold.Cost?.FirstPaintMs}ms total={cold.Cost?.TotalMs}ms "
                    + $"stall={cold.Cost?.StallMs}ms | cached open={cached.OpenMs}ms firstPaint={cached.Cost?.FirstPaintMs}ms "
                    + $"total={cached.Cost?.TotalMs}ms stall={cached.Cost?.StallMs}ms | messages={cold.Messages}");
                Console.WriteLine($"  cold phase  : {cold.Phase}");
                Console.WriteLine($"  cached phase: {cached.Phase}");
                Console.Out.Flush();
                rows.Append(id).Append(',')
                    .Append(cold.OpenMs.ToString(CultureInfo.InvariantCulture)).Append(',')
                    .Append(Cell(cold.Cost?.FirstPaintMs)).Append(',')
                    .Append(Cell(cold.Cost?.InteractiveMs)).Append(',')
                    .Append(Cell(cold.Cost?.StallMs)).Append(',')
                    .Append(Cell(cold.Cost?.TotalMs)).Append(',')
                    .Append(cached.OpenMs.ToString(CultureInfo.InvariantCulture)).Append(',')
                    .Append(Cell(cached.Cost?.FirstPaintMs)).Append(',')
                    .Append(Cell(cached.Cost?.InteractiveMs)).Append(',')
                    .Append(Cell(cached.Cost?.StallMs)).Append(',')
                    .Append(Cell(cached.Cost?.TotalMs)).Append(',')
                    .Append(cold.Messages.ToString(CultureInfo.InvariantCulture)).Append(',')
                    .Append(cold.Phase.Replace(',', ';').ReplaceLineEndings(" ")).AppendLine();
            }
            var path = Path.Combine(TempTree.RepositoryRoot, "artifacts", $"session-open-db-{DateTime.Now:yyyyMMdd-HHmmss}.csv");
            await File.WriteAllTextAsync(path, rows.ToString(), TestContext.Current.CancellationToken);
            Console.WriteLine($"CSV: {path}");
        }
        finally
        {
            TryDeleteDatabase(database);
        }
    }, TimeSpan.FromMinutes(90));

    /** 整份日志字节从宿主到客户端这一段: 分段取回、校验、以及线缆本身的账。 */
    [Fact(Explicit = true)]
    public async Task DiagnosingDatabaseChunkFetch_ReportsTransferCost() => await HeadlessGui.RunAsync(async () =>
    {
        var database = CopyDatabase(SourceDatabase());
        var sessions = Sessions(database);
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
            await using var environment = await GuiTestEnvironment.CreateIsolatedAsync(settings);
            // 用一条小会话拿到客户端: 大会话本身不经过一次打开, 取字节那一步才是真的第一次碰库。
            var small = await environment.OpenChatAsync();
            var client = (RemoteHostClient)await small.ClientAsync();
            foreach (var id in sessions)
            {
                var head = await client.GetSessionSnapshotRangeAsync(id, 0, 1, TestContext.Current.CancellationToken);
                var totalBytes = head.LogLength;
                var channel = client.Supports(HostProtocol.LogChunkChannelCapability);
                var clock = Stopwatch.StartNew();
                var chunks = await RemoteHistoryLoader.LoadChunksAsync(client, id, totalBytes, TestContext.Current.CancellationToken);
                var coldMs = clock.ElapsedMilliseconds;
                clock.Restart();
                var warmChunks = await RemoteHistoryLoader.LoadChunksAsync(client, id, totalBytes, TestContext.Current.CancellationToken);
                var warmMs = clock.ElapsedMilliseconds;
                clock.Restart();
                var hashMs = chunks is null ? -1 : Time(() => { foreach (var chunk in chunks) _ = SessionLogSlice.HashOf(chunk.Bytes); });
                // 单路一次往返: 端到端时间里"每次请求的固定开销"与"按字节走的部分"分开看。
                var lanes = Math.Max(1, Environment.ProcessorCount);
                var perLane = (int)Math.Max(1, totalBytes / lanes);
                clock.Restart();
                _ = await client.GetSessionLogChunkAsync(id, 0, perLane, TestContext.Current.CancellationToken);
                var oneLaneMs = clock.ElapsedMilliseconds;
                Console.WriteLine($"{id}: bytes={totalBytes} channel={channel} chunks={chunks?.Count}/{warmChunks?.Count} lanes={lanes} "
                    + $"coldFetch={coldMs}ms warmFetch={warmMs}ms oneLane({perLane}B)={oneLaneMs}ms hashAll={hashMs}ms");
                Console.Out.Flush();
            }
        }
        finally
        {
            TryDeleteDatabase(database);
        }
    }, TimeSpan.FromMinutes(30));

    /** 没有折叠检查点时的整份恢复: 日志解析与表面折叠各占多少。 */
    [Fact(Explicit = true)]
    public void DiagnosingDatabaseFullRestore_ReportsDecodeAndFoldCost()
    {
        var database = CopyDatabase(SourceDatabase());
        try
        {
            using var persistence = new Dsh.Persistence.Database.DatabaseSessionPersistence(database, warn: message => Console.WriteLine($"warn: {message}"));
            foreach (var id in Sessions(database))
            {
                var sessionId = SessionId.Create(id);
                persistence.DropSurfaceFold(sessionId);
                var clock = Stopwatch.StartNew();
                using var handle = persistence.Open(sessionId, SessionAccess.Read);
                var count = handle.Count;
                var openMs = clock.ElapsedMilliseconds;
                clock.Restart();
                var events = handle.Read();
                var readMs = clock.ElapsedMilliseconds;
                clock.Restart();
                var session = SessionRestore.Restore(sessionId, persistence, handle);
                var restoreMs = clock.ElapsedMilliseconds;
                clock.Restart();
                _ = session.DeriveMessages();
                var deriveMs = clock.ElapsedMilliseconds;
                Console.WriteLine($"{id}: events={count} open={openMs}ms read={readMs}ms readEvents={events.Count} "
                    + $"restore={restoreMs}ms derive={deriveMs}ms foldAfter={(persistence.TryLoadSurfaceFold(sessionId) is not null)}");
                Console.Out.Flush();
                persistence.DropSurfaceFold(sessionId);
            }
        }
        finally
        {
            TryDeleteDatabase(database);
        }
    }

    private static long Time(Action action)
    {
        var clock = Stopwatch.StartNew();
        action();
        return clock.ElapsedMilliseconds;
    }

    /** 库冷着读一段帧字节: 冷/热、同一进程内/重开一次库各是多少(区分磁盘首读与引擎页缓存)。 */
    [Fact(Explicit = true)]
    public void DiagnosingDatabaseChunkRead_ReportsColdAndWarm()
    {
        var database = CopyDatabase(SourceDatabase());
        try
        {
            foreach (var id in Sessions(database))
            {
                var sessionId = SessionId.Create(id);
                long statMs, sliceMs, indexMs, coldMs, warmMs, reopenMs;
                {
                    using var persistence = new Dsh.Persistence.Database.DatabaseSessionPersistence(database, warn: message => Console.WriteLine($"warn: {message}"));
                    var clock = Stopwatch.StartNew();
                    var snapshot = persistence.Stat(sessionId);
                    statMs = clock.ElapsedMilliseconds;
                    var frameBytes = snapshot?.SizeBytes ?? 0;
                    // 先按事件序号取整份(只读帧字节), 再问字节索引: 分清"冷读帧行"与"建索引"各占多少。
                    clock.Restart();
                    var bySeq = persistence.TryReadLogSlice(sessionId, 0, 0);
                    sliceMs = clock.ElapsedMilliseconds;
                    clock.Restart();
                    _ = persistence.TryReadLogChunk(sessionId, 0, 1);
                    indexMs = clock.ElapsedMilliseconds;
                    clock.Restart();
                    var cold = persistence.TryReadLogChunk(sessionId, 0, (int)Math.Min(int.MaxValue, frameBytes));
                    coldMs = clock.ElapsedMilliseconds;
                    clock.Restart();
                    _ = persistence.TryReadLogChunk(sessionId, 0, (int)Math.Min(int.MaxValue, frameBytes));
                    warmMs = clock.ElapsedMilliseconds;
                    Console.WriteLine($"{id}: bytes={frameBytes} stat={statMs}ms sliceBySeq(cold)={sliceMs}ms "
                        + $"indexBuildAfterSlice={indexMs}ms firstWholeChunk={coldMs}ms secondWholeChunk={warmMs}ms "
                        + $"bytesRead={cold?.Bytes.Length} seqEvents={bySeq?.EventCount}");
                }
                {
                    using var reopened = new Dsh.Persistence.Database.DatabaseSessionPersistence(database, warn: message => Console.WriteLine($"warn: {message}"));
                    var snapshot = reopened.Stat(sessionId);
                    var frameBytes = snapshot?.SizeBytes ?? 0;
                    var clock = Stopwatch.StartNew();
                    _ = reopened.TryReadLogChunk(sessionId, 0, (int)Math.Min(int.MaxValue, frameBytes));
                    reopenMs = clock.ElapsedMilliseconds;
                    Console.WriteLine($"  reopened firstWholeChunk={reopenMs}ms");
                }
                Console.Out.Flush();
            }
        }
        finally
        {
            TryDeleteDatabase(database);
        }
    }

    /** 宿主侧的 resume(会话接上)在这几个会话上各要多久, 以及它之后取字节还快不快。 */
    [Fact(Explicit = true)]
    public async Task DiagnosingDatabaseResume_ReportsCost() => await HeadlessGui.RunAsync(async () =>
    {
        var database = CopyDatabase(SourceDatabase());
        var sessions = Sessions(database);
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
            await using var environment = await GuiTestEnvironment.CreateIsolatedAsync(settings);
            var small = await environment.OpenChatAsync();
            var client = (RemoteHostClient)await small.ClientAsync();
            foreach (var id in sessions)
            {
                var clock = Stopwatch.StartNew();
                var head = await client.GetSessionSnapshotRangeAsync(id, 0, 1, TestContext.Current.CancellationToken);
                var probeMs = clock.ElapsedMilliseconds;
                clock.Restart();
                var cold = await RemoteHistoryLoader.LoadChunksAsync(client, id, head.LogLength, TestContext.Current.CancellationToken);
                var coldMs = clock.ElapsedMilliseconds;
                clock.Restart();
                _ = await client.ResumeSessionAsync(id, TestContext.Current.CancellationToken);
                var resumeMs = clock.ElapsedMilliseconds;
                clock.Restart();
                var after = await RemoteHistoryLoader.LoadChunksAsync(client, id, head.LogLength, TestContext.Current.CancellationToken);
                var afterMs = clock.ElapsedMilliseconds;
                clock.Restart();
                var again = await RemoteHistoryLoader.LoadChunksAsync(client, id, head.LogLength, TestContext.Current.CancellationToken);
                var againMs = clock.ElapsedMilliseconds;
                Console.WriteLine($"{id}: probe={probeMs}ms coldFetch={coldMs}ms resume={resumeMs}ms fetchAfterResume={afterMs}ms "
                    + $"fetchAgain={againMs}ms chunks={cold?.Count}/{after?.Count}/{again?.Count}");
                Console.Out.Flush();
            }
        }
        finally
        {
            TryDeleteDatabase(database);
        }
    }, TimeSpan.FromMinutes(30));

    /** 库冷着的时候, 新开一条读连接的首查要花多少(取字节是 16 路并发, 池空时就是 16 条新连接)。 */
    [Fact(Explicit = true)]
    public void DiagnosingDatabaseConnections_ReportsColdOpen()
    {
        var database = CopyDatabase(SourceDatabase());
        try
        {
            var id = Sessions(database)[0];
            var sessionId = SessionId.Create(id);
            var workers = Math.Max(1, Environment.ProcessorCount);
            using (var first = new Dsh.Persistence.Database.DatabaseSessionPersistence(database, warn: message => Console.WriteLine($"warn: {message}")))
            {
                var clock = Stopwatch.StartNew();
                _ = first.Stat(sessionId);
                Console.WriteLine($"first connection's first stat: {clock.ElapsedMilliseconds}ms");
            }
            using (var shared = new Dsh.Persistence.Database.DatabaseSessionPersistence(database, warn: message => Console.WriteLine($"warn: {message}")))
            {
                var clock = Stopwatch.StartNew();
                _ = shared.Stat(sessionId);
                var warmMs = clock.ElapsedMilliseconds;
                clock.Restart();
                for (var index = 0; index < workers; index += 1)
                    _ = shared.Stat(sessionId);
                Console.WriteLine($"one pooled connection: first={warmMs}ms then {workers} sequential={clock.ElapsedMilliseconds}ms");
            }
            using (var parallel = new Dsh.Persistence.Database.DatabaseSessionPersistence(database, warn: message => Console.WriteLine($"warn: {message}")))
            {
                var clock = Stopwatch.StartNew();
                Parallel.For(0, workers, index => _ = parallel.Stat(sessionId));
                Console.WriteLine($"{workers} connections in parallel first stat: {clock.ElapsedMilliseconds}ms");
            }
            Console.Out.Flush();
        }
        finally
        {
            TryDeleteDatabase(database);
        }
    }

    /** 碎帧合并: 被测会话合并前后各有几帧、花多久、合并之后还要不要再合并。 */
    [Fact(Explicit = true)]
    public void DiagnosingDatabaseReframe_ReportsMergedLayout()
    {
        var database = CopyDatabase(SourceDatabase());
        try
        {
            using var persistence = new Dsh.Persistence.Database.DatabaseSessionPersistence(database, warn: message => Console.WriteLine($"warn: {message}"));
            foreach (var id in Sessions(database))
            {
                var sessionId = SessionId.Create(id);
                var clock = Stopwatch.StartNew();
                var needed = persistence.NeedsReframe(sessionId);
                var checkMs = clock.ElapsedMilliseconds;
                clock.Restart();
                var reframed = needed && persistence.TryReframeStoredLog(sessionId);
                var reframeMs = clock.ElapsedMilliseconds;
                var bytesBefore = persistence.Stat(sessionId)?.SizeBytes ?? 0;
                Console.WriteLine($"{id}: needsReframe={needed} check={checkMs}ms reframed={reframed} reframe={reframeMs}ms "
                    + $"stillNeeds={persistence.NeedsReframe(sessionId)} bytes={bytesBefore}");
                Console.Out.Flush();
            }
        }
        finally
        {
            // 留给下一次测量: DSH_KEEP_DB_COPY 指到哪儿就把已合并的副本留在哪儿。
            if (Environment.GetEnvironmentVariable("DSH_KEEP_DB_COPY") is { Length: > 0 } keep)
            {
                Directory.CreateDirectory(keep);
                foreach (var file in Directory.EnumerateFiles(Path.GetDirectoryName(database)!))
                    File.Copy(file, Path.Combine(keep, Path.GetFileName(file)), overwrite: true);
            }
            TryDeleteDatabase(database);
        }
    }

    private static async Task<long> LogBytesAsync(RemoteHostClient client, string id)
        => (await client.GetSessionSnapshotRangeAsync(id, 0, 1, TestContext.Current.CancellationToken)).LogLength;

    /** 后台收拾真的会在打开之后跑起来吗: 第二次打开(命中缓存, 不取字节)之后日志字节数应当降下来。 */
    [Fact(Explicit = true)]
    public async Task DiagnosingDatabaseCompaction_ReportsBackgroundMerge() => await HeadlessGui.RunAsync(async () =>
    {
        var database = CopyDatabase(SourceDatabase());
        var sessions = Sessions(database);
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
            await using var environment = await GuiTestEnvironment.CreateIsolatedAsync(settings);
            var cache = ProjectionCache.ForHome(environment.App.Home.Root);
            foreach (var id in sessions)
            {
                ClearProjectionCache(cache, id);
                // 第一次: 冷开(取整份字节), 同时把投影缓存写出来。
                _ = await OpenAsync(environment, id, cache, TestContext.Current.CancellationToken);
                await WaitForManifestAsync(cache, id, TestContext.Current.CancellationToken);
                var chat = await environment.OpenChatAsync(SessionId.Create(id), cache, waitForHistory: false);
                var client = (RemoteHostClient)await chat.ClientAsync();
                var before = await LogBytesAsync(client, id);
                // 第二次: 命中投影缓存, 不取日志字节 —— 这正是后台收拾不被读者挡住的时机。
                var clock = Stopwatch.StartNew();
                var warm = await environment.OpenChatAsync(SessionId.Create(id), cache, waitForHistory: false);
                await warm.HistoryReadyAsync();
                var merged = await LogBytesAsync(client, id);
                var stableSince = clock.ElapsedMilliseconds;
                while (stableSince < 120000)
                {
                    await Task.Delay(1000, TestContext.Current.CancellationToken);
                    var next = await LogBytesAsync(client, id);
                    if (next != merged)
                    {
                        merged = next;
                        continue;
                    }
                    if (clock.ElapsedMilliseconds - stableSince > 4000)
                        break;
                    continue;
                }
                Console.WriteLine($"{id}: logBytes {before} -> {merged} after {clock.ElapsedMilliseconds}ms");
                Console.Out.Flush();
            }
        }
        finally
        {
            TryDeleteDatabase(database);
        }
    }, TimeSpan.FromMinutes(30));

    /** 打开之后那两次宿主往返各花多久: 表头/锚点探针与整段时间线。 */
    [Fact(Explicit = true)]
    public async Task DiagnosingDatabaseOpen_ReportsProbeAndTimelineCost() => await HeadlessGui.RunAsync(async () =>
    {
        var database = CopyDatabase(SourceDatabase());
        var sessions = Sessions(database);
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
            await using var environment = await GuiTestEnvironment.CreateIsolatedAsync(settings);
            var cache = ProjectionCache.ForHome(environment.App.Home.Root);
            foreach (var id in sessions)
            {
                ClearProjectionCache(cache, id);
                var sessionId = SessionId.Create(id);
                var chat = await environment.OpenChatAsync(sessionId, cache);
                var clock = Stopwatch.StartNew();
                _ = await chat.ClientAsync();
                var resumeWaitMs = clock.ElapsedMilliseconds;
                var client = (RemoteHostClient)await chat.ClientAsync();
                var total = chat.TotalEventCount;
                clock.Restart();
                var probe = await client.GetSessionSnapshotRangeAsync(id, total - 1, 1, TestContext.Current.CancellationToken);
                var probeMs = clock.ElapsedMilliseconds;
                clock.Restart();
                var headPage = await client.GetSessionSnapshotRangeAsync(id, 0, 1, TestContext.Current.CancellationToken);
                var headMs = clock.ElapsedMilliseconds;
                clock.Restart();
                var timeline = await chat.TimelineAsync(sessionId, TestContext.Current.CancellationToken);
                var timelineMs = clock.ElapsedMilliseconds;
                Console.WriteLine($"{id}: events={total} resumeWait={resumeWaitMs}ms probe(last)={probeMs}ms events={probe.Events.Count} "
                    + $"probe(first)={headMs}ms events={headPage.Events.Count} timeline={timelineMs}ms entries={timeline.Count}");
                Console.Out.Flush();
            }
        }
        finally
        {
            TryDeleteDatabase(database);
        }
    }, TimeSpan.FromMinutes(30));

    /** 分段探针: 缓存命中打开时那一次"表头+锚点探针"在宿主侧到底花在哪(读帧 / 解析 / 库扫描)。 */
    [Fact(Explicit = true)]
    public void DiagnosingDatabaseAnchorProbe_ReportsHostSideCost()
    {
        var source = Environment.GetEnvironmentVariable("DSH_DB_PATH")
            ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".dsh", "sessions.db");
        var database = CopyDatabase(source);
        try
        {
            using var persistence = new Dsh.Persistence.Database.DatabaseSessionPersistence(database, warn: message => Console.WriteLine($"warn: {message}"));
            foreach (var id in Sessions(database))
            {
                var sessionId = SessionId.Create(id);
                var snapshot = persistence.Stat(sessionId);
                var total = snapshot?.EventCount ?? 0;
                var clock = Stopwatch.StartNew();
                var first = persistence.TryReadLogSlice(sessionId, 0, 1);
                var headMs = clock.ElapsedMilliseconds;
                clock.Restart();
                var last = persistence.TryReadLogSlice(sessionId, total - 1, 1);
                var tailMs = clock.ElapsedMilliseconds;
                clock.Restart();
                var whole = persistence.TryReadLogSlice(sessionId, 0, 0);
                var wholeMs = clock.ElapsedMilliseconds;
                clock.Restart();
                var chunk = persistence.TryReadLogChunk(sessionId, 0, 1);
                var chunkMs = clock.ElapsedMilliseconds;
                clock.Restart();
                var scan = persistence.ScanTextEvents(sessionId, 0, null, TestContext.Current.CancellationToken);
                var scanMs = clock.ElapsedMilliseconds;
                clock.Restart();
                var lanes = Math.Max(1, Environment.ProcessorCount);
                if (snapshot?.SizeBytes is { } frameBytes)
                {
                    var perLane = frameBytes / lanes;
                    for (var lane = 0; lane < lanes; lane += 1)
                        _ = persistence.TryReadLogChunk(sessionId, lane * perLane, (int)Math.Min(perLane, frameBytes - lane * perLane));
                }
                var lanesMs = clock.ElapsedMilliseconds;
                Console.WriteLine($"{id}: events={total} bytes={snapshot?.SizeBytes} fold={(persistence.TryLoadSurfaceFold(sessionId) is not null)} "
                    + $"slice(0,1)={headMs}ms bytes={first?.Bytes.Length} seq={first?.FromSeq} "
                    + $"slice(last,1)={tailMs}ms bytes={last?.Bytes.Length} "
                    + $"slice(all)={wholeMs}ms events={whole?.EventCount} "
                    + $"chunk(0,1)={chunkMs}ms bytes={chunk?.Bytes.Length} events={chunk?.EventCount} "
                    + $"scanText={scanMs}ms entries={scan?.Entries.Count} readAllLanes={lanesMs}ms lanes={lanes}");
                Console.Out.Flush();
            }
        }
        finally
        {
            TryDeleteDatabase(database);
        }
    }

    /** 等投影缓存的后台保存把清单写出来(并且写静): 下一次打开才走缓存命中那条路。 */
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

    /** 打开一次: 真实 GUI 路径, 等首次投影收尾(缓存命中且没有增量时两个刻度可能为 -1)。 */
    private static async Task<(OpenCostResult? Cost, string Phase, int Messages, long OpenMs)> OpenAsync(
        GuiTestEnvironment environment, string sessionId, ProjectionCache cache, CancellationToken cancellationToken)
    {
        try
        {
            var chat = await environment.OpenChatAsync(SessionId.Create(sessionId), cache, waitForHistory: false);
            var phase = chat.OpenPhaseText;
            var openMs = chat.OpenMs;
            var pauseBefore = GC.GetTotalPauseDuration();
            var viewModel = new MainViewModel(environment.App, chat);
            await GuiTestEnvironment.WaitForAsync(viewModel, () => viewModel.LastOpenCost is not null);
            await Task.Delay(400, cancellationToken);
            var pauseMs = (long)(GC.GetTotalPauseDuration() - pauseBefore).TotalMilliseconds;
            Console.WriteLine($"  gcPauseDuringProjection={pauseMs}ms gc2={GC.CollectionCount(2)}");
            Console.Out.Flush();
            return (viewModel.LastOpenCost, phase, viewModel.Messages.Count, openMs);
        }
        catch (Exception error)
        {
            return (null, $"failed: {error.GetType().Name}: {error.Message}".ReplaceLineEndings(" "), 0, -1);
        }
    }

    private static string Cell(long? value) => (value ?? -1).ToString(CultureInfo.InvariantCulture);

    private static string SourceDatabase()
        => Environment.GetEnvironmentVariable("DSH_DB_PATH")
            ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".dsh", "sessions.db");

    private static List<string> Sessions(string database)
    {
        if (Environment.GetEnvironmentVariable("DSH_DB_SESSIONS") is { Length: > 0 } listed)
            return [.. listed.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)];
        using var persistence = new Dsh.Persistence.Database.DatabaseSessionPersistence(database, warn: message => Console.WriteLine($"warn: {message}"));
        return [.. persistence.List()
            .OrderByDescending(snapshot => snapshot.EventCount ?? 0)
            .Take(3)
            .Select(snapshot => snapshot.Header.Id.Value)];
    }

    /** 把库文件连同它的日志/写前日志一起复制出来: 原库被运行中的宿主占着, 只能读它的副本。 */
    private static string CopyDatabase(string source)
    {
        var directory = Path.Combine(TempTree.RepositoryRoot, "artifacts", $"db-bench-{Guid.NewGuid():N}");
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

    private static void ClearProjectionCache(ProjectionCache cache, string sessionId)
    {
        var directory = cache.PathFor(MachineSpec.LocalName, sessionId);
        if (Directory.Exists(directory))
            Directory.Delete(directory, recursive: true);
    }
}
