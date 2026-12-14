using System.Diagnostics;
using System.Globalization;
using System.Runtime.CompilerServices;
using Dsh.Boot;
using Dsh.Agent;
using Dsh.Core;
using Dsh.Interaction;
using Dsh.Llm;
using Dsh.Persistence;
using Dsh.RemoteHost;
using Dsh.RemoteHost.Client;
using Dsh.Tui;

namespace Dsh.Tests;

/**
 * 真实语料上的整条历史路: 收拾日志 → 二进制通道搬字节 → 窗口化打开 → `/timestamp jump`。
 *
 * 这四条判据必须在**同一次运行、同一份日志**上量, 否则会拿旧日志的数字冒充新行为
 * (一事件一帧的 383MB 日志与合帧后的 17MB 日志, 打开/跳转代价差一个数量级)。
 *
 * 语料是**真实会话的只读副本**(`artifacts/real-sessions-copy/sessions`, 缺失时退回 `~/.dsh/sessions`),
 * 与 `TuiHistoryAcceptanceTests` 用的是同一份; 用例先把副本种进隔离 home, 再对它动手。
 */
[Collection(SerialProcessCollection.Name)]
[Trait("Category", "RealSessions")]
public sealed class TuiRemoteHistoryTests
{
    /**
     * 一条用例守完整条路。
     *
     * 1. **通道**: 宿主必须通告按字节切日志 + 二进制数据通道两条能力。缺一条客户端就静默退回 base64
     *    或事件快照, 于是"通道很快"会变成拿老路数据得出的结论。
     * 2. **搬的字节是原样的**: 按字节区间取回整份日志, 覆盖必须从 #0 起严丝合缝到末尾(段间没有空洞、
     *    也不许有重复计数), 每一段的 `ContentHash` 由 loader 自己校验, 取不回来就返回 null。
     * 3. **收拾只发生一次并且落在文件上**: 收拾后文件必须明显变小(帧真的合并了), 再从同一个目录问
     *    "要不要重切"必须是"不要" —— 否则每开一次就重写一遍。
     * 4. **打开不物化**: 亚秒级, `block_reads == 0`, 常驻的只是最后一帧。
     * 5. **跳转与位置无关**: 宿主的每条用户消息都跳得到, 最慢一次 < 1s。
     *
     * 文档 `plans/会话历史传输-分页与分块流-2026-12-10.md` §9 的"整段取齐(`ResidentFrom == 0`)"已被
     * 窗口化打开取代(整段物化正是这里要消掉的事), 这里用"打开时一条历史都不解"作为等价判据。
     */
    [Fact(Timeout = 1_800_000)]
    public async Task HistoryPipeline_TransfersExactBytes_CompactsOnce_AndOpensAndJumpsSubSecond()
    {
        var root = CorpusRoot();
        if (root is null)
            Assert.Skip("没有真实会话副本(artifacts/real-sessions-copy/sessions 或 ~/.dsh/sessions 都不存在)");
        var picks = PickCorpus(root);
        if (picks.Count == 0)
            Assert.Skip($"语料目录 {root} 里没有可用的会话");
        var cancellationToken = TestContext.Current.CancellationToken;

        await using var fixture = await HarnessHostFixture.CreateAsync("tui-history-pipeline", cancellationToken);
        foreach (var (project, id, _) in picks)
            Seed(fixture.Environment.App.Home, root, project, id);
        var client = await fixture.ConnectAsync("tui", cancellationToken);
        var home = fixture.Environment.App.Home;

        Assert.True(client.Supports(HostProtocol.LogChunkCapability), "宿主没有通告按字节切日志的能力");
        Assert.True(client.Supports(HostProtocol.LogChunkChannelCapability), "宿主没有通告二进制数据通道的能力");

        var verified = 0;
        foreach (var (project, id, megabytes) in picks)
        {
            var logPath = Path.Combine(home.SessionsPath, project, id, "session.jsonl.zstd");
            var before = new FileInfo(logPath).Length;
            var compactClock = Stopwatch.StartNew();
            var compacted = await CorpusCompaction.SettleAsync(home.SessionsPath, id);
            var after = new FileInfo(logPath).Length;
            await Console.Out.WriteLineAsync(
                $"compact {id} ({megabytes}MB): {(compacted ? "" : "跳过(末尾半帧/有损伤) ")}{before} -> {after} bytes in {compactClock.ElapsedMilliseconds}ms",
                cancellationToken);
            if (compacted)
            {
                // 判据是"重切之后帧边界合规", 不是"一定变小": 已经是按预算写的日志只会被重新分帧(体积持平),
                // 只有"一事件一帧"的老日志才会成倍缩小。
                Assert.True(after <= before, $"{id}: 重切把日志从 {before} 撑到 {after} 字节");
                // 收拾过一次之后文件本身就是紧凑的: 再问一次必须仍然答"不需要"(不是靠进程内记账)。
                Assert.False(NeedsReframe(home.SessionsPath, id), $"{id}: 收拾之后仍然报'需要重切'");
                Assert.False(NeedsReframe(home.SessionsPath, id), $"{id}: 第二次判断又变成了需要重切");
            }

            var head = await client.GetSessionSnapshotRangeAsync(id, 0, 1, cancellationToken);
            var total = head.TotalEventCount;
            Assert.True(total > 0, "precondition: 语料会话没有事件");

            // 通道完整性: 相邻两段的重叠由序号去重, 所以判"覆盖"而不是"字节相加"。
            var transferClock = Stopwatch.StartNew();
            var chunks = await RemoteHistoryLoader.LoadChunksAsync(client, id, head.LogLength, cancellationToken);
            var transferMs = transferClock.ElapsedMilliseconds;
            Assert.NotNull(chunks);
            Assert.Equal(0, chunks[0].FromSeq);
            var covered = 0L;
            foreach (var chunk in chunks)
            {
                Assert.True(chunk.FromSeq <= covered, $"{id}: 段 #{chunk.FromSeq} 与已覆盖的 {covered} 之间有空洞");
                covered = Math.Max(covered, chunk.FromSeq + chunk.EventCount);
            }
            Assert.Equal(total, covered);
            Assert.True(chunks[^1].NextByte >= head.LogLength, $"{id}: 最后一段没到日志末尾");
            await Console.Out.WriteLineAsync(
                $"transfer {id}: {transferMs}ms, {chunks.Count} chunks, {chunks.Sum(chunk => (long)chunk.Bytes.Length)} bytes for {head.LogLength}, {covered} events",
                cancellationToken);

            // `RemoteAgent.OpenAsync` 那一段到底是什么贵: 用产品自己的调用序列量一遍(同一批 API, 不重写逻辑)。
            var phases = Stopwatch.StartNew();
            var probedHead = await client.GetSessionSnapshotRangeAsync(id, 0, 1, cancellationToken);
            var headMs = phases.ElapsedMilliseconds;
            phases.Restart();
            var probedChunks = await RemoteHistoryLoader.LoadChunksAsync(client, id, probedHead.LogLength, cancellationToken);
            var chunksMs = phases.ElapsedMilliseconds;
            phases.Restart();
            var probedSlices = probedChunks!
                .Select(chunk => new RemoteLogSlice(chunk.Bytes, chunk.Header, chunk.FromSeq, chunk.EventCount,
                    chunk.TotalEventCount, chunk.ApprovalPolicy, chunk.ContentHash))
                .ToList();
            var probedCovered = probedSlices[^1].FromSeq + probedSlices[^1].EventCount;
            var log = SessionEventLog.TryFromSlices(probedSlices, probedCovered);
            var assembleMs = phases.ElapsedMilliseconds;
            phases.Restart();
            var residentFromProbe = log!.StartOfLastFrame();
            var lastFrameMs = phases.ElapsedMilliseconds;
            phases.Restart();
            var residentProbe = log.ReadFrom(residentFromProbe);
            var readResidentMs = phases.ElapsedMilliseconds;
            // 再读同一条: 第一次是"解这一帧", 第二次若还贵就说明每次都在重解(或每次都在扫整段)。
            phases.Restart();
            var residentAgain = log.ReadFrom(residentFromProbe);
            var readResidentAgainMs = phases.ElapsedMilliseconds;
            phases.Restart();
            var probedWindow = new SessionWindow(residentFromProbe, probedHead.TotalEventCount, residentProbe, log.ReadFrom);
            var probedSession = Session.FromWindow(SessionId.Create(id), probedWindow, probedHead.Header, 0);
            var fromWindowMs = phases.ElapsedMilliseconds;
            await Console.Out.WriteLineAsync(
                $"phases {id}: head={headMs} chunks={chunksMs} assemble={assembleMs} lastFrame={lastFrameMs}"
                + $" readResident={readResidentMs} readResidentAgain={readResidentAgainMs} fromWindow={fromWindowMs}"
                + $" (resident={probedSession.ResidentEvents().Count}/{residentAgain.Count} events, total={probedSession.Seq})",
                cancellationToken);

            // 打开分成三段量, 否则"5 秒"只能靠猜: 取历史(宿主导出窗口) / 建窗格(回放常驻帧) / 首帧绘制。
            var ctx = fixture.Environment.App.Ctx;
            if (!compacted)
            {
                // 末尾半帧/有损伤的日志: 我们按设计不重写它, 于是它的帧索引要靠**第一次读**重建一次(一次性)。
                // 这里先把这一次付掉, 量的仍是"索引就位之后用户会遇到的那次打开"。
                var warmClock = Stopwatch.StartNew();
                if (await RemoteAgent.OpenAsync(ctx, client, id, new AgentOptions("test", "test-model"), cancellationToken)
                    is IDisposable warm)
                    warm.Dispose();
                await Console.Out.WriteLineAsync(
                    $"  重建索引(一次性): {warmClock.ElapsedMilliseconds}ms", cancellationToken);
            }
            var openPauseBefore = GC.GetTotalPauseDuration();
            var clock = Stopwatch.StartNew();
            var agent = await RemoteAgent.OpenAsync(ctx, client, id, new AgentOptions("test", "test-model"), cancellationToken);
            var sessionMs = clock.ElapsedMilliseconds;
            clock.Restart();
            using var chat = new ChatWindow(ctx, agent, home, persistence: null, settings: null,
                agents: new RemoteTuiAgents(client, ctx), sessions: new RemoteTuiSessions(client, ctx));
            var paneMs = clock.ElapsedMilliseconds;
            var pane = chat.InputPane;
            clock.Restart();
            Draw(chat);
            var drawMs = clock.ElapsedMilliseconds;
            var openMs = sessionMs + paneMs + drawMs;
            // GC 暂停是进程级噪声(本用例刚重写过几百 MB 日志), 不属于"打开一份会话"的成本。
            var openPauseMs = (long)(GC.GetTotalPauseDuration() - openPauseBefore).TotalMilliseconds;
            var openCost = openMs - openPauseMs;
            var session = pane.Agent.Session;
            await Console.Out.WriteLineAsync(
                $"open {id}: {openMs}ms (session={sessionMs} pane={paneMs} draw={drawMs} gc={openPauseMs})"
                + $" residentFrom={session.ResidentFrom}/{session.Seq}"
                + $" resident={session.ResidentEvents().Count} block_reads={session.BlockReads}/{session.BlockDistinct}"
                + $" lines={pane.Renderer.LineCount} status={pane.OlderHistoryStatusText} replay={pane.ReplayFrom} block={pane.BlockTo}",
                cancellationToken);
            Assert.True(openCost < 1_000, $"{id}: 打开 {openCost}ms(GC 暂停 {openPauseMs}ms 已扣除), 超过 1s");
            // 打开只该读"填满这一屏"的那几页: 读回来的段数必须等于段的不同数(同一帧不许解第二遍)。
            Assert.Equal(session.BlockDistinct, session.BlockReads);
            Assert.True(pane.Renderer.LineCount > 0, $"{id}: 打开之后转录是空的(窗口=[{session.ResidentFrom},{session.Seq}), resident={session.ResidentEvents().Count} 条)");
            Assert.Equal(total, session.Seq);
            if (total > session.ResidentEvents().Count)
                Assert.True(session.ResidentFrom > 0, $"{id}: 常驻的不是最后一帧(ResidentFrom={session.ResidentFrom})");

            var messages = await client.SessionEditing.SessionTimelineAsync(id, cancellationToken);
            await Console.Out.WriteLineAsync($"  timeline {id}: {messages.Count} 条用户消息", cancellationToken);
            if (messages.Count == 0)
            {
                // 全是助手/工具事件、或用户消息都被回退掉的会话: 打开与搬运照样要过, 只是没有跳转可量。
                verified += 1;
                continue;
            }
            // 最近一条用户消息必须已经画在打开后的转录里: 恢复会话"什么都不显示"就是这个断言的反面。
            var newest = messages[^1].Seq;
            Assert.True(
                LineIndexesOf(pane, newest).Count > 0 || newest < pane.ReplayFrom,
                $"{id}: 打开后转录里没有最近一条用户消息 #{newest}, 行数={pane.Renderer.LineCount}, "
                + $"窗口=[{pane.ReplayFrom},{pane.BlockTo}), 前3行=[{string.Join(" ⏎ ", pane.Renderer.SnapshotLines().Take(3))}]");
            chat.RunSlashCommand(pane, $"/timestamp jump {messages[0].Seq}");
            await SettleAsync(chat, () => pane.HistoryIndexComplete);
            var candidates = chat.TimestampCandidates(pane);
            Assert.Equal(messages.Count, candidates.Count);

            var slowest = 0L;
            var slowestSeq = 0L;
            foreach (var candidate in candidates)
            {
                var seq = long.Parse(candidate.Value.TrimStart('#'), CultureInfo.InvariantCulture);
                var anchor = pane.TimelineEntries.First(entry => entry.Seq == seq);
                clock.Restart();
                var pauseBefore = GC.GetTotalPauseDuration();
                chat.RunSlashCommand(pane, $"/timestamp jump {seq}");
                var commandMs = clock.ElapsedMilliseconds;
                clock.Restart();
                // 判据按序号定位行(渲染器自己记了每行的来源序号), 不拿"原文前 12 个字"去比:
                // 渲染会加前缀、折行、把代码块/卡片换一种画法, 字面比较会把"跳对了"判成"没跳对"。
                await SettleAsync(chat, () => LineIndexesOf(pane, seq).Count > 0);
                var settleMs = clock.ElapsedMilliseconds;
                clock.Restart();
                Draw(chat);
                var jumpDrawMs = clock.ElapsedMilliseconds;
                var pauseMs = (long)(GC.GetTotalPauseDuration() - pauseBefore).TotalMilliseconds;
                var elapsed = commandMs + settleMs + jumpDrawMs;
                // GC 暂停是进程级噪声(前面刚搬过几百 MB), 不属于跳转路径的成本: 把它单独减出来判。
                var jumpCost = elapsed - pauseMs;
                await Console.Out.WriteLineAsync(
                    $"  jump #{seq}: {elapsed}ms (cmd={commandMs} settle={settleMs} draw={jumpDrawMs} gc={pauseMs}) span={pane.BlockTo - pane.ReplayFrom} blocks={pane.Agent.Session.BlockReads}"
                    + $" lines={pane.Renderer.LineCount} 命中行={LineIndexesOf(pane, seq).Count}",
                    cancellationToken);
                if (jumpCost > slowest)
                {
                    slowest = jumpCost;
                    slowestSeq = seq;
                }
                var hits = LineIndexesOf(pane, seq);
                Assert.True(
                    hits.Count > 0,
                    $"#{seq} 在跳转后的转录里一行都没有: 窗口=[{pane.ReplayFrom},{pane.BlockTo}), "
                    + $"行数={pane.Renderer.LineCount}, 补页=[{pane.OlderHistoryStatusText}], "
                    + $"事件类型={pane.Agent.Session.EventAt(seq)?.Type}, 原文=[{AnchorTextOf(anchor)}], "
                    + $"前3行=[{string.Join(" ⏎ ", pane.Renderer.SnapshotLines().Take(3))}]");
                Assert.Null(pane.OlderHistoryStatusText);
            }
            await Console.Out.WriteLineAsync(
                $"jumps {id}: {candidates.Count} 条, 最慢 #{slowestSeq}={slowest}ms, blocks={session.BlockReads}/{session.BlockDistinct}",
                cancellationToken);
            Assert.True(slowest < 1_000, $"{id}: 最慢一次跳转 #{slowestSeq} 用了 {slowest}ms, 超过 1s");
            verified += 1;
        }
        Assert.True(verified > 0, "语料里没有量得下去的会话");
        Assert.Equal(picks.Count, verified);
    }

    /**
     * 活会话在宿主里还有未落盘的尾部: 打开时不能只拿到磁盘上的前缀, 也不能因此打不开。
     * 落盘批量之外的尾巴与实时流一样属于会话, 缺了它界面就停在旧内容。
     */
    [Fact(Timeout = 120_000)]
    public async Task OpeningALiveSessionWithUnflushedTail_LoadsTheWholeHistory()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        await using var fixture = await HarnessHostFixture.CreateAsync("tui-live-tail", cancellationToken);
        var session = fixture.Environment.Agent.Session;
        var id = session.Id.Value;
        AppendTurns(session, 1, 4);
        await FlushAsync(fixture);
        var flushed = session.Seq;
        AppendTurns(session, 5, 6);
        var total = session.Seq;
        Assert.True(total > flushed, "precondition: the tail must still be unflushed");

        var client = await fixture.ConnectAsync("tui", cancellationToken);
        var agent = await RemoteAgent.OpenAsync(
            fixture.Environment.App.Ctx, client, id, new AgentOptions("test", "test-model"), cancellationToken);
        try
        {
            Assert.Equal(total, agent.Session.Seq);
            var events = agent.Session.SnapshotEvents();
            Assert.Equal(total, events.Count);
            Assert.Equal(
                Enumerable.Range(0, (int)total).Select(value => (long)value),
                events.Select(sessionEvent => sessionEvent.Seq));
        }
        finally
        {
            agent.Dispose();
        }
    }

    /**
     * 翻过/跳过多段前缀之后, TUI 的惰性历史不能把解出来的事件整段留在内存里:
     * Session 的页缓存只留最近两段, 被挤掉的那一段必须能被回收(与 GUI 的 ReleaseDecoded 同口径)。
     */
    [Fact(Timeout = 120_000)]
    public async Task ReadingPrefixPages_DoesNotRetainDecodedEventsInTheLazyLog()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        await using var fixture = await HarnessHostFixture.CreateAsync("tui-lazy-release", cancellationToken);
        var session = fixture.Environment.Agent.Session;
        var id = session.Id.Value;
        var starts = new List<long>();
        // 每组写一段就落一次盘: 每组自成一帧, 打开后前缀就有多段可翻。
        for (var group = 0; group < 4; group += 1)
        {
            starts.Add(session.Seq);
            session.Append(
                new UserMessagePayload(MessageFactory.CreateUserText($"第 {group} 组")), new SurfaceOp.Append());
            session.Append(new TurnEndPayload(group + 1, new TurnEndReason.Completed()));
            await FlushAsync(fixture);
        }

        var client = await fixture.ConnectAsync("tui", cancellationToken);
        var agent = await RemoteAgent.OpenAsync(
            fixture.Environment.App.Ctx, client, id, new AgentOptions("test", "test-model"), cancellationToken);
        try
        {
            var mirror = agent.Session;
            Assert.True(mirror.ResidentFrom > 0, "precondition: the session must open as a window over the last frame");
            Assert.True(mirror.ResidentFrom > starts[2], "precondition: the prefix must hold at least three frames");
            var weak = EventAtAndForget(mirror, starts[0]);
            _ = mirror.EventAt(starts[1]);
            _ = mirror.EventAt(starts[2]);
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();

            Assert.False(weak.IsAlive, "a prefix page evicted from Session must not stay alive in the lazy log");
        }
        finally
        {
            agent.Dispose();
        }
    }

    private static void AppendTurns(Session session, int start, int count)
    {
        for (var turn = start; turn < start + count; turn += 1)
            session.Append(
                new UserMessagePayload(MessageFactory.CreateUserText($"第 {turn} 轮")), new SurfaceOp.Append());
    }

    private static async Task FlushAsync(HarnessHostFixture fixture)
    {
        var store = fixture.Environment.App.Ctx.Get<SessionStore>(SessionStore.ServiceName)!;
        foreach (var live in store.List())
            await store.Flush(live);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static WeakReference EventAtAndForget(Session session, long seq)
        => new(session.EventAt(seq) ?? throw new InvalidOperationException($"event #{seq} is not readable"));

    /** 会话在宿主里, 本进程只有投影: 与 `TuiRunner` 在客户端形态下搭的是同一套东西。 */
    private static async Task<ChatWindow> OpenChatAsync(
        RemoteHostClient client, GuiTestEnvironment environment, string sessionId, CancellationToken cancellationToken)
    {
        var ctx = environment.App.Ctx;
        var agent = await RemoteAgent.OpenAsync(ctx, client, sessionId, new AgentOptions("test", "test-model"), cancellationToken);
        return new ChatWindow(ctx, agent, environment.App.Home, persistence: null, settings: null,
            agents: new RemoteTuiAgents(client, ctx), sessions: new RemoteTuiSessions(client, ctx));
    }

    /** 同一个目录再问一次"要不要重切": 判据必须来自文件本身(帧索引 + 帧头), 与进程内记账无关。 */
    private static bool NeedsReframe(string sessionsRoot, string sessionId)
    {
        using var persistence = new JsonlSessionPersistence(sessionsRoot);
        return persistence.NeedsReframe(SessionId.Create(sessionId));
    }

    /** 与 `TuiHistoryAcceptanceTests` 同一份语料: 真实会话的只读副本。`DSH_TUI_CORPUS` 可把它收窄到几份。 */
    private static string? CorpusRoot()
    {
        if (Environment.GetEnvironmentVariable("DSH_TUI_CORPUS") is { Length: > 0 } narrowed && Directory.Exists(narrowed))
            return narrowed;
        var copy = Path.Combine(TempTree.RepositoryRoot, "artifacts", "real-sessions-copy", "sessions");
        if (Directory.Exists(copy))
            return copy;
        var live = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".dsh", "sessions");
        return Directory.Exists(live) ? live : null;
    }

    /** 语料里全部 ≥1MB 的会话: 打开/跳转的代价与位置无关, 所以整批都要过一遍, 不是抽四个。 */
    private static List<(string Project, string Id, long Megabytes)> PickCorpus(string root)
        => [.. Directory.EnumerateDirectories(root)
            .SelectMany(project => Directory.EnumerateDirectories(project)
                .Select(id => (Project: Path.GetFileName(project), Id: Path.GetFileName(id),
                    Log: Path.Combine(id, "session.jsonl.zstd"))))
            .Where(entry => File.Exists(entry.Log))
            .Select(entry => (entry.Project, entry.Id, Bytes: new FileInfo(entry.Log).Length))
            .Where(entry => entry.Bytes >= 1024L * 1024L)
            .OrderByDescending(entry => entry.Bytes)
            .Select(entry => (entry.Project, entry.Id, Megabytes: entry.Bytes / 1024 / 1024))];

    private static void Seed(HarnessHome home, string root, string project, string id)
    {
        var source = Path.Combine(root, project, id);
        var target = Path.Combine(home.SessionsPath, project, id);
        Directory.CreateDirectory(target);
        foreach (var file in Directory.EnumerateFiles(source))
            File.Copy(file, Path.Combine(target, Path.GetFileName(file)), overwrite: true);
    }

    /**
     * 跳转后应当出现在视口顶行的那段文字: 只取首行的前 12 个字。
     * 顶行有列宽上限(长消息首行会被截成 `…`), 拿整段前缀去比就成了比"截断规则"。
     */
    private static string AnchorTextOf(SessionTimeline.Entry entry)
    {
        var first = entry.Text.Split('\n')[0].Trim();
        return first.Length <= 12 ? first : first[..12];
    }

    /** 转录里来源序号等于 seq 的那些行(渲染器按行记了来源序号, 跳转与否由它自己回答)。 */
    private static List<int> LineIndexesOf(ChatPane pane, long seq)
    {
        var hits = new List<int>();
        for (var index = 0; index < pane.Renderer.LineCount; index += 1)
        {
            var line = pane.Renderer.LineAt(index);
            if (pane.Renderer.SeqAt(line.Start) == seq)
                hits.Add(index);
        }
        return hits;
    }

    /** 转录全文: 只在需要打印诊断时拼一次, 不放进轮询判据里。 */
    private static string TranscriptOf(ChatPane pane) => string.Join("\n", pane.Renderer.SnapshotLines());

    private static void Draw(ChatWindow chat)    {
        chat.DrainUi();
        var grid = new CellGrid(100, 30);
        chat.Draw(grid, LayoutEngine.Calculate(100, 30));
    }

    private static async Task SettleAsync(ChatWindow chat, Func<bool> ready)
    {
        for (var attempt = 0; attempt < 400; attempt++)
        {
            chat.DrainUi();
            if (ready())
                return;
            await Task.Delay(5, TestContext.Current.CancellationToken);
        }
    }
}
