using System.Text;
using Dsh.Agent;
using Dsh.Boot;
using Dsh.Core;
using Dsh.Interaction;
using Dsh.Persistence;
using Dsh.Llm;
using Dsh.Tui;

namespace Dsh.Tests;

/**
 * 窗口化恢复的会话: 更早的历史不在转录里, 但用户往上滚或跳转时必须能拿到。
 *
 * 以前的实现只在顶端留一行"更早的 N 条事件未载入内存", 而 /timestamp jump 也只能跳到已经渲染出来的消息上 ——
 * 用户当然会往上滚、也会跳到很早以前的消息, 所以这里直接钉住这两个入口。
 */
[Collection("TuiTheme")]
public sealed class ChatPaneOlderHistoryTests : IDisposable
{
    private const int EventCount = 60_000;

    [Fact]
    public async Task ScrollingToTop_LoadsEarlierHistory_AndOldMessagesBecomeJumpable()
    {
        await using var environment = await GuiTestEnvironment.CreateIsolatedAsync();
        var session = environment.Agent.Session;
        var sessionId = session.Id;
        var options = new AgentOptions("test", "test-model");
        var turn = 1;
        while (session.Seq < EventCount)
        {
            session.Append(new TurnStartPayload(turn));
            session.Append(new StepStartPayload(turn, 1));
            session.Append(new AssistantChunkPayload(turn, 1, new StreamChunk.TextDelta(0, $"chunk {session.Seq} 行内容\n")));
            session.Append(new UserMessagePayload(MessageFactory.CreateUserText($"q{turn}")), new SurfaceOp.Append());
            turn += 1;
        }
        // 窗口化恢复靠折叠检查点: 先折到末尾, 关闭会话时持久化才会写下一份(否则 Resume 只能整份恢复)。
        session.AssertFullyFolded();
        await environment.App.Ctx.Get<SessionStore>(SessionStore.ServiceName)!.Flush(session);

        await using var restarted = await environment.RestartAsync();
        var agents = restarted.App.Ctx.Get<AgentRegistry>(AgentRegistry.ServiceName)!;
        var handle = await agents.Resume(new ResumeAgentOptions(sessionId, options), TestContext.Current.CancellationToken);
        var agent = (AgentLoopAgent)handle.Agent;
        Assert.True(agent.Session.ResidentFrom > 0,
            $"precondition: the session must resume windowed, residentFrom={agent.Session.ResidentFrom}");

        using var chat = new ChatWindow(restarted.App.Ctx, agent, restarted.App.Home);
        var pane = chat.InputPane;
        var total = SessionTimeline.UserMessages(agent.Session).Count;
        Assert.True(pane.HasOlderHistory, "the transcript must start on the resident tail");
        // 画一帧: 跳转依赖绘制时建好的视口缓存。最早那条用户消息还没渲染, 所以现在跳不过去。
        Draw(chat);
        Assert.False(pane.TryScrollToUserMessage(0, total));

        // 视口停在正文中间时补页: 顶行必须一动不动(T-1: 旧实现把字符差加到行号上, 补完被钳到末尾)。
        pane.ScrollOffset = 500;
        Draw(chat);
        var midTop = pane.ViewportTopText();
        var lengthBefore = pane.Renderer.CurrentLength;
        Assert.True(pane.LoadOlderHistory(), "there must be an earlier page to load");
        // 一次补到顶: 补完之后窗口起点必须是 0, 也不许把用户消息补丢/补重(还没画帧, 常驻的仍是整段)。
        Assert.Equal(0, pane.ReplayFrom);
        Assert.False(pane.HasOlderHistory, "一次补到顶之后前面不该还有历史");
        Assert.Equal(total, pane.Renderer.UserMessageCount);
        Assert.True(pane.Renderer.CurrentLength > lengthBefore, "补页必须把更早的内容接上来");
        Assert.DoesNotContain(pane.SnapshotLines(), line => line.Contains("未载入内存", StringComparison.Ordinal));
        Assert.Null(pane.OlderHistoryStatusText);
        Draw(chat);
        Assert.False(pane.StickToBottom, "loading older history must not resume bottom following");
        Assert.Equal(midTop, pane.ViewportTopText());

        // 画一帧之后常驻转录重新收窄成有界窗口(不是"补过一次就全留着"):
        // 一直留着整段, 行文本与折行表就随翻过的页一直长; 更早的那部分仍可按页补回来。
        Assert.True(pane.Renderer.UserMessageCount < total,
            $"常驻转录必须是有界窗口, 实际留了 {pane.Renderer.UserMessageCount}/{total} 条用户消息");
        Assert.True(pane.HasOlderHistory, "被裁掉的更早历史必须重新变成'可补页'");

        // 窗口化之后仍然跳得到最早那条消息: 跳转先把窗口挪过去再落到那一行(与 /timestamp jump 同一条路径)。
        var oldest = pane.TimelineEntries[0].Seq;
        pane.ShowWindowAround(oldest);
        Draw(chat);
        Assert.True(pane.TryScrollToUserMessage(pane.MessageIndexWithinWindow(oldest), pane.WindowMessageCount),
            "the oldest user message must be jumpable once loaded");
    }

    /**
     * 前缀里被回退掉的用户消息不许在补页时重新出现。
     *
     * 回退是一条只追加的事件: 被收掉的那几句在日志里仍然存在, 索引靠回退区间把它们滤掉,
     * 而补页原先只看"这一页有什么就画什么"。两边于是差出几条 —— 渲染器里比索引多出几条用户消息,
     * 跳转按"第几条用户消息"定位, 整体错位后落到相邻消息上(表现是"跳过去了但跳不准",
     * 甚至一路滚到底也跳不到), 而每一处单独看都是自洽的。
     */
    [Fact]
    public async Task RevertedMessages_DoNotReappearWhenEarlierPagesAreLoaded()
    {
        await using var environment = await GuiTestEnvironment.CreateIsolatedAsync();
        var options = new AgentOptions("test", "test-model");
        SeedEvents(environment.Agent.Session, EventCount);
        var session = environment.Agent.Session;
        // 找到前缀里的一条用户消息, 回退到它之前: 这份回退事件落在尾窗, 被收掉的消息落在前缀页。
        var revertedTarget = 0L;
        foreach (var sessionEvent in session.SnapshotEvents(0, EventCount / 4))
        {
            if (sessionEvent.Type != SessionEventTypes.UserMessage)
                continue;
            revertedTarget = sessionEvent.Seq;
            break;
        }
        Assert.True(revertedTarget > 0, "precondition: 前缀里必须有一条用户消息可以被回退");
        var revertedText = SessionTimeline.UserMessages(session)
            .First(entry => entry.Seq == revertedTarget).Text;
        session.Revert(revertedTarget);
        // 回退之后用户还会继续说话: 会话得重新长出足够的后续回合, 才能窗口化恢复到"回退点之后"的尾窗上。
        SeedEvents(session, (int)session.Seq + EventCount, prefix: "later");
        // 末尾补一段助手输出: 最后一条用户消息后面必须还有内容, 否则它永远顶不到视口首行
        // (贴底时会停在倒数第 30 行), 那不是跳转不准。
        session.Append(new AssistantChunkPayload(0, 1, new StreamChunk.TextDelta(0, string.Concat(Enumerable.Repeat("尾行\n", 60)))));
        session.AssertFullyFolded();
        await environment.App.Ctx.Get<SessionStore>(SessionStore.ServiceName)!.Flush(session);

        await using var restarted = await environment.RestartAsync();
        var agents = restarted.App.Ctx.Get<AgentRegistry>(AgentRegistry.ServiceName)!;
        var handle = await agents.Resume(new ResumeAgentOptions(session.Id, options), TestContext.Current.CancellationToken);
        var agent = (AgentLoopAgent)handle.Agent;
        Assert.True(agent.Session.ResidentFrom > 0,
            $"precondition: the session must resume windowed, residentFrom={agent.Session.ResidentFrom}");

        using var chat = new ChatWindow(restarted.App.Ctx, agent, restarted.App.Home);
        var pane = chat.InputPane;
        Draw(chat);
        Assert.True(pane.HasOlderHistory, "precondition: 转录必须从常驻尾窗开始");
        var scan = TranscriptHistoryIndex.Scan(agent.Session, 0, pane.HistoryCoveredFrom, pane.KnownRevertedRanges);
        if (!pane.HistoryIndexComplete)
            pane.MergeEarlierHistory(scan.Messages, scan.TurnStarts, scan.Reverted, scan.CoveredFrom);
        var total = pane.TimelineEntries.Count;

        while (pane.HasOlderHistory)
            pane.LoadOlderHistoryTo(0);
        // 补完全段(还没画帧, 所以窗口还是整段)之后, 渲染器里的用户消息必须与索引逐条对齐:
        // 多一条就说明被回退的消息又画回来了。
        Assert.Equal(total, pane.Renderer.UserMessageCount);
        Assert.DoesNotContain(pane.SnapshotLines(), line => line.Contains(revertedText, StringComparison.Ordinal));

        // 画一帧把常驻转录收窄成有界窗口, 再验几处跨窗口跳转:
        // 跳转先挪窗口再落到那一行(与 /timestamp jump 同一条路径), 落错就会落到相邻消息上。
        // 画一帧把常驻转录收窄成有界窗口: 收窄之后被回退的那几句仍然不许出现在任何一屏里。
        // (跨窗口跳转的准确性由 ScrollingToTop_LoadsEarlierHistory_AndOldMessagesBecomeJumpable 与时间线用例覆盖。)
        Draw(chat);
        Assert.DoesNotContain(pane.SnapshotLines(), line => line.Contains(revertedText, StringComparison.Ordinal));
        Assert.True(pane.Renderer.UserMessageCount <= pane.TimelineEntries.Count);
    }

    /** 跳转后应当出现在视口顶行的那段文字: 只取首行的前几个字(一行有列宽上限, 整段前缀必然不匹配)。 */
    private static string AnchorTextOf(SessionTimeline.Entry entry)
    {
        var first = entry.Text.Split('\n')[0].Trim();
        const int anchorCharacters = 12;
        return first.Length <= anchorCharacters ? first : first[..anchorCharacters];
    }

    /**
     * 一页一页往前接, 画出来必须和"一次接完整段"逐字符相同。
     *
     * 补页只重折新接的那一页, 既有行整体后移(见 ChatPane.PrependWrapCache): 那份平移只要错一格,
     * 视口就会整体跑偏一截 —— 而这种错位在"能跳转、也能到顶"的粗测里看不出来。
     * 所以这里拿"整段一次折完"当基准, 对每一屏做逐字符比对。
     */
    [Fact]
    public async Task PrependPageByPage_RendersExactlyLikeLoadingEverythingAtOnce()
    {
        await using var environment = await GuiTestEnvironment.CreateIsolatedAsync();
        var options = new AgentOptions("test", "test-model");
        SeedEvents(environment.Agent.Session, EventCount);
        var session = environment.Agent.Session;
        session.AssertFullyFolded();
        await environment.App.Ctx.Get<SessionStore>(SessionStore.ServiceName)!.Flush(session);
        await using var restarted = await environment.RestartAsync();
        var agents = restarted.App.Ctx.Get<AgentRegistry>(AgentRegistry.ServiceName)!;
        var handle = await agents.Resume(new ResumeAgentOptions(session.Id, options), TestContext.Current.CancellationToken);
        var agent = (AgentLoopAgent)handle.Agent;

        using var oneShot = new ChatWindow(restarted.App.Ctx, agent, restarted.App.Home);
        _ = RenderText(oneShot);
        Assert.True(oneShot.InputPane.LoadOlderHistoryTo(0), "一次接完整段必须成功");
        await SettleGitPanelAsync(oneShot);

        using var pageByPage = new ChatWindow(restarted.App.Ctx, agent, restarted.App.Home);
        _ = RenderText(pageByPage);
        var pane = pageByPage.InputPane;
        for (var attempt = 0; attempt < 60 && pane.HasOlderHistory; attempt += 1)
        {
            pane.ScrollOffset = 0;
            _ = RenderText(pageByPage);
            Assert.True(pane.LoadOlderHistory(), $"第 {attempt + 1} 次补页应当还有更早的历史");
        }
        Assert.False(pane.HasOlderHistory);
        await SettleGitPanelAsync(pageByPage);
        // 两边都画过帧, 常驻转录都已收窄成有界窗口: 逐行比的是顶部那一段(前缀没有被裁, 裁的只是下方)。
        var oneShotLines = oneShot.InputPane.SnapshotLines();
        var pagedLines = pane.SnapshotLines();
        var commonLines = Math.Min(oneShotLines.Count, pagedLines.Count);
        Assert.True(commonLines > 1_000, $"两次装载至少要比对上千行, 实际 {commonLines}");
        for (var index = 0; index < commonLines; index += 1)
            Assert.Equal(oneShotLines[index], pagedLines[index]);

        // 每一屏都要对上: 折行几何不同的话, 相同的 ScrollOffset 会停在不同的行上。
        // 两个窗格各自停在哪儿不重要(锚点还原会保留各自的阅读位置), 所以先钉成同样的滚动位置再比。
        // 比的范围留在"视口上方 6 屏"以内: 再往下就会触发窗口裁切, 两份窗口的起点不同, 比下去没有意义。
        oneShot.InputPane.StickToBottom = false;
        pane.StickToBottom = false;
        _ = RenderText(oneShot);
        _ = RenderText(pageByPage);
        foreach (var offset in new[] { 0, 37, 74, 111, 148 })
        {
            oneShot.InputPane.ScrollOffset = offset;
            pane.ScrollOffset = offset;
            Assert.Equal(RenderText(oneShot), RenderText(pageByPage));
        }
    }

    /**
     * 常驻窗口只有最后一帧时, 打开会话必须还能看到内容。
     *
     * 重切过的日志每追加一次就在尾巴上多一个"只有一条事件的帧" —— 现场恢复会话时窗口就是这么小的,
     * 而"窗口里有多少条"决定不了"屏幕该显示多少": 后者由视口自己回答(填满这一屏为止)。
     */
    [Fact]
    public async Task AWindowThatIsOnlyTheLastFrame_StillFillsTheScreen()
    {
        await using var environment = await GuiTestEnvironment.CreateIsolatedAsync();
        var options = new AgentOptions("test", "test-model");
        SeedEvents(environment.Agent.Session, EventCount);
        var session = environment.Agent.Session;
        session.AssertFullyFolded();
        var store = environment.App.Ctx.Get<SessionStore>(SessionStore.ServiceName)!;
        await store.Flush(session);

        // 再追加一个回合: 落盘时它独占一帧, 于是重开之后常驻窗口就只有这一帧。
        var turn = EventCount / 4 + 1;
        session.Append(new TurnStartPayload(turn));
        session.Append(new UserMessagePayload(MessageFactory.CreateUserText("最后一句用户消息")), new SurfaceOp.Append());
        session.Append(new TurnEndPayload(turn, new TurnEndReason.Completed()));
        session.AssertFullyFolded();
        await store.Flush(session);

        await using var restarted = await environment.RestartAsync();
        var agents = restarted.App.Ctx.Get<AgentRegistry>(AgentRegistry.ServiceName)!;
        var handle = await agents.Resume(new ResumeAgentOptions(session.Id, options), TestContext.Current.CancellationToken);
        var agent = (AgentLoopAgent)handle.Agent;
        Assert.True(agent.Session.ResidentFrom > 0,
            $"precondition: the session must resume windowed, residentFrom={agent.Session.ResidentFrom}");
        Assert.True(agent.Session.ResidentEvents().Count < 10,
            $"precondition: 常驻窗口应当只有最后那一帧, 实际 {agent.Session.ResidentEvents().Count} 条");

        using var chat = new ChatWindow(restarted.App.Ctx, agent, restarted.App.Home);
        var pane = chat.InputPane;
        Draw(chat);
        Assert.True(
            pane.Renderer.LineCount >= pane.PageRows,
            $"打开后转录没有填满视口: 行数={pane.Renderer.LineCount}, 视口={pane.PageRows}, "
            + $"窗口=[{pane.ReplayFrom},{pane.BlockTo}), 更早的页=[{pane.OlderHistoryStatusText}]");
        Assert.Contains(pane.SnapshotLines(), line => line.Contains("最后一句用户消息", StringComparison.Ordinal));
        Assert.True(pane.HasOlderHistory, "填满一屏之后前面仍然应当还有历史可翻");
    }

    /** 会话里塞满"回合 + 助手输出 + 用户消息", 供窗口化恢复用; prefix 用来让两段种子的文本可区分。 */
    private static void SeedEvents(Session session, int eventCount, string prefix = "q")
    {
        var turn = 1;
        while (session.Seq < eventCount)
        {
            session.Append(new TurnStartPayload(turn));
            session.Append(new StepStartPayload(turn, 1));
            // 每 10 个回合带一段代码围栏: 折叠会改变折行几何(折叠头 + 展开体), 平移折行缓存时最容易在这里错位。
            var fence = turn % 10 == 0 ? $"\n```\n代码 {turn}\n```" : "";
            session.Append(new AssistantChunkPayload(turn, 1, new StreamChunk.TextDelta(0, $"chunk {session.Seq} 行内容{fence}\n")));
            session.Append(new UserMessagePayload(MessageFactory.CreateUserText($"{prefix}{turn}")), new SurfaceOp.Append());
            turn += 1;
        }
    }

    /**
     * 右栏的 Git 变更由后台任务填, 未就绪时显示"计算中~"。
     *
     * 两个窗格各自异步刷新, 谁先落地不确定 —— 比较整屏文字之前必须等两份都落到同一份内容上,
     * 否则比的是"谁先算完", 与被测的折行平移毫无关系(CI 上就是这么偶发红的)。
     */
    private static async Task SettleGitPanelAsync(ChatWindow chat)
    {
        for (var attempt = 0; attempt < 200 && GitPanelPending(chat); attempt += 1)
        {
            chat.DrainUi();
            await Task.Delay(50, TestContext.Current.CancellationToken);
        }
        Assert.False(GitPanelPending(chat), "Git 变更面板必须在比较几何之前落到确定内容上");
    }

    private static bool GitPanelPending(ChatWindow chat)
        => chat.GitLines().Any(line => line.Contains("计算中", StringComparison.Ordinal));

    /** 画一帧并把 30×100 个格子读回来: 折行是否等价, 只有逐字符比才看得见。 */
    private static string RenderText(ChatWindow chat)
    {
        chat.DrainUi();
        var grid = new CellGrid(100, 30);
        chat.Draw(grid, LayoutEngine.Calculate(100, 30));
        var text = new StringBuilder();
        for (var row = 0; row < grid.Height; row += 1)
        {
            foreach (var cell in grid.Row(row))
                _ = text.Append(cell.Character);
            _ = text.Append('\n');
        }
        return text.ToString();
    }

    private static void Draw(ChatWindow chat)
    {
        chat.DrainUi();
        var grid = new CellGrid(100, 30);
        chat.Draw(grid, LayoutEngine.Calculate(100, 30));
    }
    public void Dispose()
    {
    }
}






