using System.Runtime.CompilerServices;
using Dsh.Core;
using Dsh.Fleet;
using Dsh.Gui.Services;
using Dsh.Gui.ViewModels;
using Dsh.Interaction;
using Dsh.Llm;
using Dsh.RemoteHost;
using Dsh.RemoteHost.Client;

namespace Dsh.Tests;

/**
 * 历史分页的端到端契约: 一页历史可能只给你一段。
 *
 * 现场故障(真实会话): 客户端按"页号 × 固定条数"续页, 某一页被截断, 被截掉的那几条于是被静默跳过;
 * 界面重放到断点看到下一条序号跳了, 判定跳号并整批丢弃, 界面停在半截; 同时把这份半截投影写进缓存,
 * 之后每次打开都直接还原成半截, 冷启动变成"跳号 → 重同步 → 再来一遍全量"。
 *
 * 用例不依赖每页到底装多少条: 截断由探针注入(SnapshotPageProbe 复用生产切片规则), 这里用从很小到一页装完的几档
 * 把"每页都被截断"做成常态, 断言的是契约本身 —— 不管一页给多少条, 客户端都必须按序号续页拿到整段历史,
 * 或者明确说出缺哪一段。
 */
[Collection(SerialProcessCollection.Name)]
public sealed class GuiHistoryPagingTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /** 一页小到只能装几条: 几乎每一步都踩在"被截断的一页"上; 最大那档则一页装完(不截断的对照)。 */
    [Theory(Timeout = 240000)]
    [InlineData(1_024)]
    [InlineData(2_048)]
    [InlineData(8_192)]
    [InlineData(65_536)]
    [InlineData(64 * 1024 * 1024)]
    public async Task AnyPageBudget_DeliversTheWholeHistory(int pageBytes) => await HeadlessGui.RunAsync(async () =>
    {
        var probe = new SnapshotPageProbe(pageBytes);
        await using var host = await HarnessHostFixture.CreateAsync(
            "pg", TestContext.Current.CancellationToken,
            decorateBackend: probe.Decorate);
        var session = host.Environment.Agent.Session;
        var id = session.Id.Value;
        // 400 轮小消息: 总量几十 KB, 小预算下每一页都会被截断。
        for (var turn = 1; turn <= 400; turn += 1)
            AppendTurn(session, turn, $"第{turn}轮{new string('·', turn % 40)}");
        await FlushAsync(host);
        var total = session.Seq;
        Assert.True(total > 1_000, $"precondition: the transcript should span many pages (got {total} events)");

        var client = await host.ConnectAsync("budget-probe", Ct);
        var head = await client.GetSessionSnapshotRangeAsync(id, 0, 1, Ct);
        Assert.Equal(total, head.TotalEventCount);
        var onePage = await client.GetSessionSnapshotRangeAsync(id, 0, (int)total, Ct);
        // 预算装不下整段历史时, 一页必然短于请求 —— 这正是"按页号续页会漏"的场景。
        var cut = onePage.Events.Count < total;
        if (!cut)
            Assert.True(pageBytes >= 64 * 1024 * 1024, $"a {pageBytes}-byte page must be cut for {total} events");

        var cache = NewCache();
        var chat = await HostChatSession.OpenAsync(Fleet(host), session.Header.Cwd!, id, Ct, cache);
        try
        {
            // 整份日志的字节是按段流式取回的: 这一条要看"整段历史在手"的清单, 所以等它取完。
            await chat.HistoryReadyAsync();
            Assert.Null(chat.HistoryIncomplete);
            Assert.Equal(total, chat.Events.Count);
            Assert.Equal(total, chat.TotalEventCount);
            for (var index = 0; index < chat.Events.Count; index += 1)
                Assert.Equal(index, chat.Events[index].Seq);
            // 被截断处的那几条必须在(它们是按页号续页时最先丢掉的)。
            if (cut)
                Assert.Contains(chat.Events, sessionEvent => sessionEvent.Seq == onePage.Events[^1].Seq + 1);
            // 最后一条也必须在: 尾部丢失是"最新内容消失", 比中段丢失更难察觉。
            Assert.Contains(chat.Events, sessionEvent => sessionEvent.Seq == total - 1);

            // 界面这一层: 400 条用户消息全在, 状态行不许说"历史不完整"。
            await using (var viewModel = new MainViewModel(host.Environment.App, chat))
            {
                await GuiTestEnvironment.WaitForAsync(viewModel.Messages,
                    () => viewModel.Messages.Count(message => message.Kind == MessageKind.User) == 400,
                    () => GuiTestEnvironment.DescribeChatState(viewModel));
                Assert.DoesNotContain("不完整", viewModel.StatusText ?? "", StringComparison.Ordinal);
            }
        }
        finally
        {
            chat.Dispose();
        }

        // 完整载入才值得缓存: 存下来的那份必须覆盖到日志末尾。
        if (head.LogLength > 0)
        {
            // 写缓存是"打开之后顺手做的"(MainViewModel 不等它), 所以这里要等文件落下来再断言;
            // 紧跟其后就去读是拿时序当同步, 满了机器会随机挂。
            var saved = await WaitForCacheAsync(cache, id, total);
            Assert.NotNull(saved);
            Assert.Equal(total, saved.NextSeq);
            Assert.Equal(total, saved.TotalEvents);
        }
    });

    /** 真的补不齐(宿主永远少给最后一条): 会话照常打开, 说明缺哪一段, 不写缓存, 不无限重试。 */
    [Fact(Timeout = 180000)]
    public async Task UnrecoverableHole_OpensAnywayAndSaysWhatIsMissing() => await HeadlessGui.RunAsync(async () =>
    {
        var probe = new ShortPageProbe();
        await using var host = await HarnessHostFixture.CreateAsync(
            "pg2", TestContext.Current.CancellationToken, decorateBackend: probe.Decorate);
        var session = host.Environment.Agent.Session;
        var id = session.Id.Value;
        for (var turn = 1; turn <= 20; turn += 1)
            AppendTurn(session, turn, $"第{turn}轮");
        await FlushAsync(host);
        var total = session.Seq;

        var cache = NewCache();
        var chat = await HostChatSession.OpenAsync(Fleet(host), session.Header.Cwd!, id, Ct, cache);
        try
        {
            await chat.HistoryReadyAsync();
            // 打不开是不可接受的: 会话必须出来, 只是少了尾部那几条。
            Assert.NotEmpty(chat.Events);
            Assert.True(chat.Events.Count < total, $"the probe must keep the history short, got {chat.Events.Count} of {total}");
            Assert.NotNull(chat.HistoryIncomplete);
            // 说明里必须点名"从哪一条开始缺", 否则用户无从判断少了什么。
            Assert.Contains($"#{chat.Events.Count}", chat.HistoryIncomplete!, StringComparison.Ordinal);
            // 少一条就不写缓存: 这次投影不覆盖日志末尾。
            Assert.False(
                Directory.Exists(cache.PathFor(MachineSpec.LocalName, id)),
                "an incomplete projection must not be cached");

            // 界面照常打开, 并把"少了哪一段"说出来(不说的话用户会以为会话本来就这么短)。
            await using (var viewModel = new MainViewModel(host.Environment.App, chat))
            {
                Assert.Contains("不完整", viewModel.StatusText ?? "", StringComparison.Ordinal);
                Assert.NotEmpty(viewModel.Messages);
            }
        }
        finally
        {
            chat.Dispose();
        }
        // 重试有界: 补齐失败就停, 不会把宿主刷爆(一直重试能把界面卡死)。
        Assert.True(probe.SnapshotRequests < 40, $"the client made {probe.SnapshotRequests} snapshot requests for one open");
    });

    /**
     * 缓存续投的增量走日志字节, 不再整段当成事件快照取回来。
     *
     * 这里只让宿主的字节路可用: 若续投又退回事件快照, 增量的每一条都会被算进快照返回的事件里,
     * 以及会看到一次没有条数上限的快照请求。
     */
    [Fact(Timeout = 240000)]
    public async Task CachedReopen_FetchesTheDeltaAsLogBytes_NotAsASnapshotPage() => await HeadlessGui.RunAsync(async () =>
    {
        var probe = new SnapshotRequestProbe();
        await using var host = await HarnessHostFixture.CreateAsync("pgd", Ct, decorateBackend: probe.Decorate);
        var session = host.Environment.Agent.Session;
        var id = session.Id.Value;
        for (var turn = 1; turn <= 3; turn += 1)
            AppendTurn(session, turn, $"第{turn}轮");
        await FlushAsync(host);
        var cache = NewCache();

        var first = await HostChatSession.OpenAsync(Fleet(host), session.Header.Cwd!, id, Ct, cache);
        ProjectionSnapshot cached;
        try
        {
            var viewModel = new MainViewModel(host.Environment.App, first);
            await GuiTestEnvironment.WaitForAsync(viewModel.Messages,
                () => viewModel.Messages.Count(message => message.Kind == MessageKind.User) == 3,
                () => GuiTestEnvironment.DescribeChatState(viewModel));
            await viewModel.SaveProjectionAsync();
            var saved = await WaitForCacheAsync(cache, id, session.Seq);
            Assert.NotNull(saved);
            Assert.Equal(session.Seq, saved.NextSeq);
            cached = saved;
        }
        finally
        {
            first.Dispose();
        }

        probe.Reset();
        AppendTurn(session, 4, "第四轮");
        await FlushAsync(host);

        var second = await HostChatSession.OpenAsync(Fleet(host), session.Header.Cwd!, id, Ct, cache);
        try
        {
            Assert.NotNull(second.CachedProjection);
            Assert.Equal(cached.NextSeq, second.CachedProjection.NextSeq);
            Assert.Null(second.HistoryIncomplete);
            Assert.NotEmpty(second.Events);
            Assert.All(second.Events, sessionEvent => Assert.True(sessionEvent.Seq >= cached.NextSeq));
            Assert.Equal(
                Enumerable.Range((int)cached.NextSeq, (int)(session.Seq - cached.NextSeq)).Select(index => (long)index),
                second.Events.Select(sessionEvent => sessionEvent.Seq));
            // 表头与锚点合并为一条单条探针: 增量本身走日志字节, 没有被物化成事件传回来。
            Assert.All(probe.MaxEventsPerRequest, maxEvents => Assert.Equal(1, maxEvents));
            Assert.Equal(1, probe.Requests);
            Assert.Equal(1, probe.EventsReturned);
        }
        finally
        {
            second.Dispose();
        }
    });

    /**
     * 宿主把日志重新切过帧(合并碎帧)之后, 这份日志的字节数会变小: 缓存照样命中, 不整段重放。
     *
     * 真实事故: 活跃会话每次打开都会触发后台换帧, 缓存里记的字节数在换帧之后超过了宿主报的字节数,
     * 这份缓存就被当成"日志回退过"判死 —— 每次重开都从"落后 N 条"开始重放整份日志; 空闲会话不换帧,
     * 所以只有活动会话反复中招。
     */
    [Fact(Timeout = 240000)]
    public async Task CachedReopen_KeepsTheCacheWhenTheHostReframesItsLogIntoFewerBytes() => await HeadlessGui.RunAsync(async () =>
    {
        var probe = new ReframedLogProbe();
        await using var host = await HarnessHostFixture.CreateAsync("pgl", Ct, decorateBackend: probe.Decorate);
        var session = host.Environment.Agent.Session;
        var id = session.Id.Value;
        for (var turn = 1; turn <= 3; turn += 1)
            AppendTurn(session, turn, $"第{turn}轮");
        await FlushAsync(host);
        var cache = NewCache();

        var first = await HostChatSession.OpenAsync(Fleet(host), session.Header.Cwd!, id, Ct, cache);
        ProjectionSnapshot cached;
        try
        {
            var viewModel = new MainViewModel(host.Environment.App, first);
            await GuiTestEnvironment.WaitForAsync(viewModel.Messages,
                () => viewModel.Messages.Count(message => message.Kind == MessageKind.User) == 3,
                () => GuiTestEnvironment.DescribeChatState(viewModel));
            await viewModel.SaveProjectionAsync();
            var saved = await WaitForCacheAsync(cache, id, session.Seq);
            Assert.NotNull(saved);
            Assert.Equal(session.Seq, saved.NextSeq);
            cached = saved;
        }
        finally
        {
            first.Dispose();
        }

        AppendTurn(session, 4, "第四轮");
        await FlushAsync(host);
        probe.Reframe();

        var second = await HostChatSession.OpenAsync(Fleet(host), session.Header.Cwd!, id, Ct, cache);
        try
        {
            Assert.NotNull(second.CachedProjection);
            Assert.Equal(cached.NextSeq, second.CachedProjection.NextSeq);
            Assert.Null(second.HistoryIncomplete);
            Assert.Equal(
                Enumerable.Range((int)cached.NextSeq, (int)(session.Seq - cached.NextSeq)).Select(index => (long)index),
                second.Events.Select(sessionEvent => sessionEvent.Seq));
        }
        finally
        {
            second.Dispose();
        }
    });

    /**
     * 投影缓存认"连续前缀", 不认"有缺口的前缀"。
     *
     * 这条判据来自一次真实事故: 887,072 条事件的会话曾把"到 53.8% 为止"的那一份存了下来, 之后每次重开
     * 都停在 53.8%。所以门槛不是"覆盖到末尾"(那样一直在跑的会话永远没有缓存), 而是**连续** ——
     * 覆盖到哪儿都能续, 中间少一段就一律不写也不读。
     */
    [Fact]
    public async Task PrefixProjection_IsSavedAndLoaded_ButAGappedOneIsNot()
    {
        var root = TempTree.CreateDirectory("dsh-partial-cache");
        Directory.CreateDirectory(root);
        try
        {
            var cache = new ProjectionCache(root);
            // 到 477,300 为止是连续的: 可以存, 也可以读(剩下的 409,772 条由调用方补)。
            var prefix = Snapshot(nextSeq: 477_300, totalEvents: 477_300);
            await cache.SaveAsync("local", "s-1", ToRequest(prefix), Ct);
            Assert.True(Directory.Exists(cache.PathFor("local", "s-1")), "a contiguous prefix must be written");
            var loaded = cache.TryLoad("local", "s-1", totalEvents: 887_072);
            Assert.NotNull(loaded);
            Assert.Equal(477_300, loaded.NextSeq);

            // 有缺口的那一份(哪怕条数与日志对得上)既不写也不读。
            var gapped = Snapshot(nextSeq: 477_300, totalEvents: 887_072) with { Contiguous = false };
            await cache.SaveAsync("local", "s-2", ToRequest(gapped), Ct);
            Assert.False(Directory.Exists(cache.PathFor("local", "s-2")), "a gapped projection must not be written");
            var manifest = Path.Combine(cache.PathFor("local", "s-3"), "manifest.json");
            Directory.CreateDirectory(Path.GetDirectoryName(manifest)!);
            await File.WriteAllTextAsync(manifest, "{\"formatVersion\":1,\"nextSeq\":477300,\"contiguous\":false}", Ct);
            Assert.Null(cache.TryLoad("local", "s-3", totalEvents: 887_072));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    /**
     * 整段历史一批批交给投影之后, 消费完的事件对象不许继续挂在惰性段缓存上。
     *
     * 单回合会话专门抓这个: 旧实现按"最后一个 turn/start"切前缀来放回收, 单回合只有一个 turn/start(下标 0),
     * 于是整份日志一条都放不掉(104 万事件全留着, 每条还挂着解压出来的明文切片)。
     */
    [Fact(Timeout = 180000)]
    public async Task HistoryBatches_ReleasesConsumedEvents_EvenInASingleTurn() => await HeadlessGui.RunAsync(async () =>
    {
        await using var host = await HarnessHostFixture.CreateAsync("pgh", TestContext.Current.CancellationToken);
        var session = host.Environment.Agent.Session;
        var id = session.Id.Value;
        session.Append(new TurnStartPayload(1));
        for (var index = 0; index < 400; index += 1)
            session.Append(new AssistantChunkPayload(1, 1, new StreamChunk.TextDelta(0, $"块 {index}\n")));
        await FlushAsync(host);
        var total = session.Seq;
        var chat = await HostChatSession.OpenAsync(Fleet(host), session.Header.Cwd!, id, Ct, NewCache());
        try
        {
            var weak = await ConsumeAllHistoryBatchesAsync(chat);
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();

            Assert.False(weak.IsAlive, "consumed history events must not stay alive in the lazy log");
            Assert.Equal(total, chat.Events.Count);
            Assert.Equal("1", chat.LastTurnNumber);
            var anchor = chat.AnchorFor(total);
            Assert.Equal(SessionEventTypes.AssistantChunk, anchor.LastEventType);
            Assert.NotNull(anchor.LastEventTime);
        }
        finally
        {
            chat.Dispose();
        }
    });

    /**
     * 惰性多段历史整段投影不能只投前几段: 每批消费后释放解码缓存、按回合释放前缀,
     * 所有回合的用户消息都必须进界面, 之后按需查锚点/回合号仍给出尾部的真实值。
     */
    [Fact(Timeout = 180000)]
    public async Task LazySlices_WholeHistoryIsProjected_EvenAfterReleasingConsumedBatches() => await HeadlessGui.RunAsync(async () =>
    {
        await using var host = await HarnessHostFixture.CreateAsync("pgl", TestContext.Current.CancellationToken);
        var session = host.Environment.Agent.Session;
        var id = session.Id.Value;
        const int turns = 200;
        for (var turn = 1; turn <= turns; turn += 1)
            AppendTurn(session, turn, $"第{turn}轮{new string('·', 40)}");
        await FlushAsync(host);
        var total = session.Seq;
        var chat = await HostChatSession.OpenAsync(Fleet(host), session.Header.Cwd!, id, Ct, NewCache());
        try
        {
            await chat.HistoryReadyAsync();
            Assert.Null(chat.HistoryIncomplete);
            var log = Assert.IsAssignableFrom<SessionEventLog>(chat.Events);
            Assert.True(log.IsPaged, "precondition: the history must be loaded as lazy slices");
            Assert.Equal(total, log.Count);

            await using (var viewModel = new MainViewModel(host.Environment.App, chat))
            {
                await GuiTestEnvironment.WaitForAsync(viewModel.Messages,
                    () => viewModel.Messages.Count(message => message.Kind == MessageKind.User) == turns,
                    () => GuiTestEnvironment.DescribeChatState(viewModel));
                Assert.DoesNotContain("不完整", viewModel.StatusText ?? "", StringComparison.Ordinal);
                Assert.True(chat.HistoryReleased, "precondition: consumed prefixes must have been released");
                Assert.Equal(turns.ToString(System.Globalization.CultureInfo.InvariantCulture), chat.LastTurnNumber);
                var anchor = chat.AnchorFor(total);
                Assert.Equal(SessionEventTypes.TurnEnd, anchor.LastEventType);
            }
        }
        finally
        {
            chat.Dispose();
        }
    });

    /**
     * 流式打开: 整份日志的字节按段到, 打开返回时历史还没取齐, 之后陆续补齐并与"等齐再开"给出同一份历史。
     *
     * 首屏不等整份日志 —— 投影按批推进, 走到已到手的尽头就等下一段(见 `HostChatSession.HistoryBatchesAsync`)。
     */
    [Fact(Timeout = 180000)]
    public async Task StreamedOpen_DeliversTheSameHistory_WhileProjectionStartsBeforeAllChunksArrive() => await HeadlessGui.RunAsync(async () =>
    {
        await using var host = await HarnessHostFixture.CreateAsync("pgs", TestContext.Current.CancellationToken);
        var session = host.Environment.Agent.Session;
        var id = session.Id.Value;
        const int turns = 400;
        for (var turn = 1; turn <= turns; turn += 1)
            AppendTurn(session, turn, $"第{turn}轮{new string('·', 60)}");
        await FlushAsync(host);
        var total = session.Seq;

        var streamed = await HostChatSession.OpenAsync(Fleet(host), session.Header.Cwd!, id, Ct, NewCache());
        try
        {
            // 走的是"按段取回、边收边建索引"这条路: 历史是一份惰性段视图, 不是整份解析出来的事件表。
            Assert.True(streamed.Events is SessionEventLog { IsPaged: true },
                $"precondition: the streamed open must hand back the paged log, got {streamed.Events.GetType().Name}");

            await streamed.HistoryReadyAsync();
            Assert.Null(streamed.HistoryIncomplete);
            Assert.Equal(total, streamed.Events.Count);
            for (var index = 0; index < streamed.Events.Count; index += 1)
                Assert.Equal(index, streamed.Events[index].Seq);

            // 界面这一层: 同一份日志投影出全部回合, 状态行不说"历史不完整"。
            await using (var viewModel = new MainViewModel(host.Environment.App, streamed))
            {
                await GuiTestEnvironment.WaitForAsync(viewModel.Messages,
                    () => viewModel.Messages.Count(message => message.Kind == MessageKind.User) == turns,
                    () => GuiTestEnvironment.DescribeChatState(viewModel));
                Assert.DoesNotContain("不完整", viewModel.StatusText ?? "", StringComparison.Ordinal);
            }
        }
        finally
        {
            streamed.Dispose();
        }
    });

    /**
     * 整段历史还在重放时来了一条实时事件: 它不许把渲染游标推到历史末尾, 而要在重放走完之后接上。
     *
     * 现场的样子: 宿主那边的会话在打开途中自己追了一条事件(恢复会话时的收尾标记), 游标一跳, 后面的历史
     * 全被当成"已渲染"而跳过 —— 消息只剩下开头那几条。
     */
    [Fact(Timeout = 180000)]
    public async Task LiveEventDuringTheHistoryReplay_KeepsEveryMessageOfTheHistory() => await HeadlessGui.RunAsync(async () =>
    {
        await using var host = await HarnessHostFixture.CreateAsync("pgr", TestContext.Current.CancellationToken);
        var session = host.Environment.Agent.Session;
        var id = session.Id.Value;
        const int turns = 2000;
        for (var turn = 1; turn <= turns; turn += 1)
            AppendTurn(session, turn, $"第{turn}轮{new string('·', 60)}");
        await FlushAsync(host);
        var streamed = await HostChatSession.OpenAsync(Fleet(host), session.Header.Cwd!, id, Ct, NewCache());
        try
        {
            await using var viewModel = new MainViewModel(host.Environment.App, streamed);
            // 整段历史还在重放: 宿主这时推来一条比手上历史靠后的实时事件(日志最后那一条)。
            viewModel.OnChatReceived([session.EventAt(session.Seq - 1)!]);
            await viewModel.ProjectionCompleted;
            Assert.DoesNotContain("不完整", viewModel.StatusText ?? "", StringComparison.Ordinal);
            var seqs = viewModel.Messages
                .Where(message => message.Kind == MessageKind.User)
                .Select(message => message.Seq)
                .ToList();
            Assert.Equal(turns, seqs.Count);
            Assert.Equal([.. seqs.Order()], seqs);
        }
        finally
        {
            streamed.Dispose();
        }
    });

    /** 打开途中界面收到一次连接变化(会话列表刷新就会发): 历史还没投影完, 它不许就此另起一条订阅。 */
    [Fact(Timeout = 180000)]
    public async Task ConnectionChangeDuringTheOpen_DoesNotStartFollowingBeforeTheHistoryIsProjected() => await HeadlessGui.RunAsync(async () =>
    {
        await using var host = await HarnessHostFixture.CreateAsync("pgf", TestContext.Current.CancellationToken);
        var session = host.Environment.Agent.Session;
        const int turns = 400;
        for (var turn = 1; turn <= turns; turn += 1)
            AppendTurn(session, turn, $"第{turn}轮{new string('·', 60)}");
        await FlushAsync(host);
        var streamed = await HostChatSession.OpenAsync(Fleet(host), session.Header.Cwd!, session.Id.Value, Ct, NewCache());
        try
        {
            streamed.RefreshConnection();
            Assert.False(streamed.Following, "a connection change must not start following before the history is projected");
        }
        finally
        {
            streamed.Dispose();
        }
    });

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static async Task<WeakReference> ConsumeAllHistoryBatchesAsync(HostChatSession chat)
    {
        WeakReference? weak = null;
        var consumed = 0;
        await foreach (var batch in chat.HistoryBatchesAsync().ConfigureAwait(true))
        {
            weak ??= new WeakReference(batch[0]);
            consumed += batch.Count;
        }
        Assert.True(consumed > 0, "precondition: the history must yield at least one batch");
        return weak!;
    }

    private static ProjectionSnapshot Snapshot(long nextSeq, long totalEvents) => new()
    {
        FormatVersion = ProjectionSnapshot.CurrentFormatVersion,
        NextSeq = nextSeq,
        Contiguous = true,
        TotalEvents = totalEvents,
        LogLength = 100,
        RenderedAny = true,
        IsBusy = false,
        CompactionBusy = false,
        Messages = [],
        Trace = [],
        LastUserMessageSeqs = [],
        PendingToolCalls = [],
        Tokens = new TokenStatsSnapshot(0, 0, 0, null, 0, ""),
        Deliverables = [],
        Diffs = [],
    };

    private static ProjectionSaveRequest ToRequest(ProjectionSnapshot snapshot)
        => new()
        {
            NextSeq = snapshot.NextSeq,
            Contiguous = snapshot.Contiguous,
            TotalEvents = snapshot.TotalEvents,
            LogLength = snapshot.LogLength,
            LastEventTime = snapshot.LastEventTime,
            LastEventType = snapshot.LastEventType,
            BlocksEndSeq = 0,
            Tail = new ProjectionTail
            {
                NextSeq = snapshot.NextSeq,
                RenderedAny = snapshot.RenderedAny,
                IsBusy = snapshot.IsBusy,
                CompactionBusy = snapshot.CompactionBusy,
                RequestHeader = snapshot.RequestHeader,
                Messages = snapshot.Messages,
                Trace = snapshot.Trace,
                LastUserMessageSeqs = snapshot.LastUserMessageSeqs,
                PendingToolCalls = snapshot.PendingToolCalls,
                Tokens = snapshot.Tokens,
                Deliverables = snapshot.Deliverables,
                Diffs = snapshot.Diffs,
                DisplayTurn = snapshot.DisplayTurn,
                CurrentDisplayTurn = snapshot.CurrentDisplayTurn,
                Queued = snapshot.Queued,
            },
            UiState = new ProjectionUiState
            {
                States = [.. snapshot.Messages.Select((message, index) =>
                    new MessageUiState(index, message.IsExpanded, message.IsDiffExpanded, message.Feedback))],
            },
        };

    private static ProjectionCache NewCache()
        => new(TempTree.CreateDirectory("dsh-paging-cache"));

    /** 投影缓存的写入是后台任务: 轮询到它出现为止, 不把"文件什么时候落盘"当成被测行为。 */
    private static async Task<ProjectionSnapshot?> WaitForCacheAsync(
        ProjectionCache cache, string id, long total)
    {
        for (var attempt = 0; attempt < 300; attempt += 1)
        {
            if (cache.TryLoad(MachineSpec.LocalName, id, total) is { } saved)
                return saved;
            await Task.Delay(50);
        }
        return null;
    }

    private static FleetWorkspace Fleet(HarnessHostFixture host)
    {
        var options = FleetConnectionTests.TestOptions with { ClientName = "history-paging-gui" };
        return new FleetWorkspace(new FleetWorkspaceServices(
            new MachineStore(host.Environment.App.Home), options, () => new FleetClient([MachineSpec.Local(host.Root)], options)));
    }

    private static async Task FlushAsync(HarnessHostFixture host)
    {
        var store = host.Environment.App.Ctx.Get<SessionStore>(SessionStore.ServiceName)!;
        foreach (var live in store.List())
            await store.Flush(live);
    }

    /** 每轮一条用户消息 + 一条助手消息。 */
    private static void AppendTurn(Session session, int turn, string text)
    {
        session.Append(new TurnStartPayload(turn));
        session.Append(new StepStartPayload(turn, 1));
        session.Append(new UserMessagePayload(MessageFactory.CreateUserText($"{text}: 用户")), new SurfaceOp.Append());
        session.Append(
            new AssistantMessagePayload(turn, 1, MessageFactory.CreateAssistantMessage([new TextBlock($"{text}: 助手")], "p", "m")),
            new SurfaceOp.Append());
        session.Append(new TurnEndPayload(turn, new TurnEndReason.Completed()));
    }
}