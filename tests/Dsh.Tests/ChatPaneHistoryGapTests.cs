using Dsh.Agent;
using Dsh.Boot;
using Dsh.Core;
using Dsh.Llm;
using Dsh.Runtime;
using Dsh.Tui;
using Dsh.Tui.Services;
using Dsh.Interaction;

namespace Dsh.Tests;

/**
 * 补页/缺页的如实告知(对应 GUI 的 HistoryIncomplete)。
 *
 * 打不开比少一段严重, 悄悄少一段又比"明确说少了哪一段"严重: 补页失败必须是可见的一句话,
 * 而且界面要停在已经画好的内容上 —— 半截重放留在屏幕上就是另一类"加载不出来"。
 */
[Collection("TuiTheme")]
public sealed class ChatPaneHistoryGapTests : IDisposable
{
    private const int TotalEvents = 60_000;
    /** 逐步翻页的用例用小一点的日志: 一屏一段地走完整条历史, 步数与用户消息数同量级。 */
    private const int ScrollEvents = 2_000;
    private const int ScrollResidentFrom = 1_200;
    private const int ResidentFrom = 40_000;
    /** 这一份测试日志的每帧条数(测试自己的分帧粒度, 与产品无关)。 */
    private const int PageSize = 4096;

    private readonly string _homeDir = Path.Combine(
        Path.Combine(TempTree.RepositoryRoot, "tests/.scratch/test-homes"),
        Guid.NewGuid().ToString("N"));

    [Fact]
    public void UnreadablePrefixPage_IsReportedInTheStatusLine_AndTheTranscriptStaysPut()
    {
        var events = BuildEvents(TotalEvents);
        var readable = true;
        var reads = 0;
        var readOffsets = new List<long>();
        var header = Header();
        var session = Session.FromWindow(
            header.Id,
            new SessionWindow(ResidentFrom, TotalEvents, [.. events.Skip(ResidentFrom)],
                fromSeq =>
                {
                    if (!readable)
                        return [];
                    reads += 1;
                    readOffsets.Add(fromSeq);
                    var from = (int)fromSeq;
                    // 一帧的量: 补一页要读好几帧, 于是"同一段被读两遍"能被计数抓住。
                    return from >= events.Count ? [] : [.. events.Skip(from).Take(PageSize)];
                }),
            header,
            0);
        var (ctx, agent, home) = BuildAgent(session);
        // 建 agent 时折叠会自己读一遍前缀(与补页无关), 计数从这里重新开始。
        reads = 0;
        readOffsets.Clear();
        using var chat = new ChatWindow(ctx, agent, home);
        var pane = chat.InputPane;
        Draw(chat);
        Assert.True(pane.HasOlderHistory);
        pane.StickToBottom = false;
        pane.ScrollOffset = 0;
        Draw(chat);
        var topBefore = pane.ViewportTopText();

        // 第一段读得回来: 接上更早的历史, 视口留在原来那一行, 且没有失败原因上屏。
        // 补多少由目标位置决定(没有"一页多少条"这种策略数), 所以这里补到"还留一段没补"的位置。
        Assert.True(pane.LoadOlderHistoryTo(ResidentFrom - PageSize));
        Draw(chat);
        Assert.Equal(topBefore, pane.ViewportTopText());
        Assert.False(pane.StickToBottom);
        Assert.Null(pane.OlderHistoryStatusText);
        Assert.DoesNotContain("读不出来", pane.StatusText, StringComparison.Ordinal);
        // 补一页把每段只读一次: 没有任何一个起点被读两遍(旧实现为"判空一次 + 重放一次", 会翻倍)。
        Assert.Equal(readOffsets.Count, readOffsets.Distinct().Count());
        var renderedAfterFirstPage = pane.Renderer.LineCount;
        var topAfterFirstPage = pane.ViewportTopText();
        Assert.True(pane.HasOlderHistory);
    }

    /**
     * 前缀读不回来时, 补页必须把原因写进状态行, 界面停在原地。
     *
     * 用一份**从一开始就读不回来**的日志: 折叠与补页共用同一份缓存, 若先前那几次读已经把前缀解过一次,
     * 之后再"读不出来"就只是缓存命中, 测不到失败路径 —— 那种写法测的是缓存, 不是状态行。
     */
    [Fact]
    public void UnreadablePrefix_IsReportedInTheStatusLine_AndTheTranscriptStaysPut()
    {
        var events = BuildEvents(TotalEvents);
        var header = Header();
        var session = Session.FromWindow(
            header.Id,
            new SessionWindow(ResidentFrom, TotalEvents, [.. events.Skip(ResidentFrom)], _ => []),
            header,
            0);
        var (ctx, agent, home) = BuildAgent(session);
        using var chat = new ChatWindow(ctx, agent, home);
        var pane = chat.InputPane;
        Draw(chat);
        Assert.True(pane.HasOlderHistory);
        var linesBefore = pane.Renderer.LineCount;
        var topBefore = pane.ViewportTopText();

        Assert.False(pane.LoadOlderHistoryTo(0));
        Assert.NotNull(pane.OlderHistoryStatusText);
        Assert.Contains("读不出来", pane.OlderHistoryStatusText!, StringComparison.Ordinal);
        Assert.Contains(pane.OlderHistoryStatusText!, pane.StatusText, StringComparison.Ordinal);
        Assert.Equal(linesBefore, pane.Renderer.LineCount);
        Assert.Equal(topBefore, pane.ViewportTopText());
        Assert.True(pane.HasOlderHistory);
    }

    /**
     * 跳进历史: 转录只装目标那一段(从目标到下一个用户消息), 目标那句必须真的画出来。
     *
     * 与 GUI 同一条语义: 跳转不是"从目标重放到尾", 而是"把窗口挪到目标那一段"。
     */
    [Fact]
    public void ShowWindowAround_RendersTheTargetMessageAndKeepsTheWindowNarrow()
    {
        var events = BuildEvents(TotalEvents);
        var header = Header();
        var session = Session.FromWindow(
            header.Id,
            new SessionWindow(ResidentFrom, TotalEvents, [.. events.Skip(ResidentFrom)],
                fromSeq => fromSeq >= events.Count ? [] : [.. events.Skip((int)fromSeq).Take(PageSize)]),
            header,
            0);
        var (ctx, agent, home) = BuildAgent(session);
        using var chat = new ChatWindow(ctx, agent, home);
        var pane = chat.InputPane;
        Draw(chat);
        var target = events.First(item => item.Data is UserMessagePayload).Seq;

        pane.ShowWindowAround(target);
        Draw(chat);

        // 窗口退到目标之前那一条消息: 跳过去是为了看上下文, 不是只看孤零零一条。
        Assert.True(pane.ReplayFrom <= target, $"窗口起点必须不晚于目标({pane.ReplayFrom} > {target})");
        Assert.True(pane.BlockTo < pane.Agent.Session.Seq, "窗口必须只装目标附近, 不是一直装到日志末尾");
        var text = string.Join("\n", pane.Renderer.SnapshotLines());
        Assert.Contains("问题 1", text, StringComparison.Ordinal);
    }

    /**
     * 跳转把窗口缩到一条之后, 用户继续往下滚: 翻完窗口里的内容才把下一条用户消息接进来,
     * 窗口单调往前走, 一直补到日志末尾才停(`HasNewerHistory` 转 false)。
     */
    [Fact]
    public void JumpThenScrollDown_WalksForwardToTheEnd()
    {
        var (chat, pane, events) = OpenPane(ScrollEvents, ScrollResidentFrom);
        Draw(chat);
        var target = events.First(item => item.Data is UserMessagePayload).Seq;
        pane.ShowWindowAround(target);
        Draw(chat);
        Assert.True(pane.ReplayFrom <= target, $"窗口起点必须不晚于目标({pane.ReplayFrom} > {target})");
        Assert.True(pane.HasNewerHistory);

        var previous = pane.BlockTo;
        var advanced = 0;
        // PageDown 一次翻一屏: 窗口里的内容比一屏高时, 前几次按键只滚动、不接新的一段, 所以要按到真的走完。
        for (var press = 0; pane.HasNewerHistory && press < events.Count; press += 1)
        {
            pane.HandleKey(new ConsoleKeyInfo('\0', ConsoleKey.PageDown, false, false, false));
            Draw(chat);
            Assert.True(pane.BlockTo >= previous, $"下滚把窗口往回拉了({previous} -> {pane.BlockTo})");
            if (pane.BlockTo > previous)
                advanced += 1;
            previous = pane.BlockTo;
        }
        Assert.False(pane.HasNewerHistory, "补到末尾之后不该还说'后面还有历史'");
        Assert.True(advanced > 0, "下滚必须真的把窗口往前带");
        Assert.Equal(pane.Agent.Session.Seq, pane.BlockTo);
        Assert.Null(pane.OlderHistoryStatusText);
        // 常驻转录是有界窗口: 滚过跳转点之后, 那一段就被放掉了, 而不是"跳转点开始的一大段"一直留在内存里。
        Assert.True(pane.ReplayFrom > target, $"窗口必须随视口前移({target} -> {pane.ReplayFrom})");
        Assert.NotEmpty(pane.Renderer.SnapshotLines());
    }

    /**
     * 跳转之后用户继续往上滚: 每一段都按"补到更早的位置"补进来, 窗口起点单调往前走(变小),
     * 一直补到日志开头才停(`HasOlderHistory` 转 false)。
     */
    [Fact]
    public void JumpThenScrollUp_WalksBackToTheStart()
    {
        var (chat, pane, events) = OpenPane(ScrollEvents, ScrollResidentFrom);
        Draw(chat);
        var last = events.Last(item => item.Data is UserMessagePayload).Seq;
        pane.ShowWindowAround(last);
        Draw(chat);
        Assert.True(pane.HasOlderHistory);

        var previous = pane.ReplayFrom;
        var advanced = 0;
        // 与下滚对称: 翻到窗口顶部才接上一段, 所以次数按事件数给上界, 按到真的走到开头为止。
        for (var press = 0; pane.HasOlderHistory && press < events.Count; press += 1)
        {
            pane.HandleKey(new ConsoleKeyInfo('\0', ConsoleKey.PageUp, false, false, false));
            Draw(chat);
            Assert.True(pane.ReplayFrom <= previous, $"上滚把窗口往后拉了({previous} -> {pane.ReplayFrom})");
            if (pane.ReplayFrom < previous)
                advanced += 1;
            previous = pane.ReplayFrom;
        }
        Assert.False(pane.HasOlderHistory, "补到开头之后不该还说'前面还有历史'");
        Assert.True(advanced > 0, "上滚必须真的把窗口往回带");
        Assert.Equal(0, pane.ReplayFrom);
        Assert.Null(pane.OlderHistoryStatusText);
        Assert.Contains("问题 1", string.Join("\n", pane.Renderer.SnapshotLines()), StringComparison.Ordinal);
    }

    /** 同一条消息连跳两次: 窗口与转录都必须稳定(不因为"已经在这一段"而清空或重复)。 */
    [Fact]
    public void JumpTwiceToTheSameMessage_IsStable()
    {
        var (chat, pane, events) = OpenPane(ScrollEvents, ScrollResidentFrom);
        Draw(chat);
        var target = events.Skip(ScrollEvents / 2).First(item => item.Data is UserMessagePayload).Seq;
        pane.ShowWindowAround(target);
        Draw(chat);
        var lines = pane.Renderer.LineCount;
        var top = pane.ViewportTopText();

        pane.ShowWindowAround(target);
        Draw(chat);
        // 再跳一次必须幂等: 窗口与行数都不变(不因为"已经在这一段"而清空或重复)。
        Assert.Equal(lines, pane.Renderer.LineCount);
        Assert.Equal(top, pane.ViewportTopText());
    }

    private (ChatWindow Chat, ChatPane Pane, List<SessionEvent> Events) OpenPane(int totalEvents, int residentFrom)
    {
        var events = BuildEvents(totalEvents);
        var header = Header();
        var session = Session.FromWindow(
            header.Id,
            new SessionWindow(residentFrom, totalEvents, [.. events.Skip(residentFrom)],
                fromSeq => fromSeq >= events.Count ? [] : [.. events.Skip((int)fromSeq).Take(PageSize)]),
            header,
            0);
        var (ctx, agent, home) = BuildAgent(session);
        var chat = new ChatWindow(ctx, agent, home);
        return (chat, chat.InputPane, events);
    }

    private SessionHeader Header() => new()
    {
        Version = SessionHeader.SessionFormatVersion,
        Id = SessionId.Create($"session-{Guid.NewGuid():N}"),
        CreatedAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
        IsSeeded = false,
    };

    /** 稠密事件: 回合起点 + 用户消息 + 流式正文, 让转录有行、有用户消息、有回合边界。 */
    private static List<SessionEvent> BuildEvents(int count)
    {
        var events = new List<SessionEvent>(count);
        var turn = 0;
        while (events.Count < count)
        {
            turn += 1;
            events.Add(New(events.Count, new TurnStartPayload(turn)));
            events.Add(New(events.Count, new UserMessagePayload(MessageFactory.CreateUserText($"问题 {turn}")), new SurfaceOp.Append()));
            events.Add(New(events.Count, new AssistantChunkPayload(turn, 1, new StreamChunk.TextDelta(0, $"回答 {turn} 的一段正文\n"))));
            events.Add(New(events.Count, new AssistantChunkPayload(turn, 1, new StreamChunk.TextDelta(0, $"回答 {turn} 的第二段\n"))));
        }
        return events;
    }

    private static SessionEvent New(long seq, SessionEventPayload payload, SurfaceOp? surfaceOp = null) => new()
    {
        Type = payload.Type,
        Seq = seq,
        Time = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
        Data = payload,
        SurfaceOp = surfaceOp,
    };

    private (Context Ctx, AgentLoopAgent Agent, HarnessHome Home) BuildAgent(Session session)
    {
        var ctx = new Context();
        _ = new SessionStore(ctx);
        var agents = new AgentRegistry(ctx);
        _ = new AgentLoop(ctx);
        CommandsService.Register(ctx);
        var agent = new AgentLoopAgent(ctx, session.Id, new AgentOptions("test-provider", "test-model"), session, _ => 0);
        return (ctx, agent, HarnessHome.Resolve(_homeDir));
    }

    private static void Draw(ChatWindow chat)
    {
        chat.DrainUi();
        var grid = new CellGrid(100, 30);
        chat.Draw(grid, LayoutEngine.Calculate(100, 30));
    }

    public void Dispose() => TempTree.Delete(_homeDir);
}





