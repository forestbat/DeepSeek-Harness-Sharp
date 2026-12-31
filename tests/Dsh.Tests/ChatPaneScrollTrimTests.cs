using Dsh.Agent;
using Dsh.Boot;
using Dsh.Core;
using Dsh.Interaction;
using Dsh.Llm;
using Dsh.Runtime;
using Dsh.Tui;
using Dsh.Tui.Services;

namespace Dsh.Tests;

/**
 * 有界转录窗口在"折叠展开 + 滚动"与"绘制期补页"两条路径上都只能改窗口两端, 不能改屏幕上正在看的内容。
 *
 * 两处真实现场缺陷的回归:
 * 1. 展开一张很长的折叠后往上滚, 裁尾按折叠边界往回退到折叠头 —— 把视口里还看得见的行一起裁掉,
 *    视口于是跳回更早的位置(现场表现: 跳到首条消息附近, 往下翻也翻不过去)。
 * 2. 绘制期补页重放到"队列消息变化"事件时折行缓存被作废, 绘制仍拿作废前的行表继续画,
 *    这一帧只剩旧行、ScrollOffset 也被旧表夹小。
 */
[Collection("TuiTheme")]
public sealed class ChatPaneScrollTrimTests : IDisposable
{
    private readonly string _homeDir = TempTree.CreateDirectory("tui-scroll-trim");

    /** 展开一张长折叠再往上滚: 视口里的行一行都不许少, 滚动偏移也不许被裁切改小。 */
    [Fact]
    public void ScrollingUpInsideALongExpandedFold_KeepsTheVisibleRowsAndTheScrollOffset()
    {
        var events = new List<SessionEvent>();
        var seq = 0;
        void Add(SessionEventPayload payload, SurfaceOp? surface = null)
            => events.Add(New(seq++, payload, surface));
        Add(new TurnStartPayload(1));
        Add(new UserMessagePayload(MessageFactory.CreateUserText("问题 一")), new SurfaceOp.Append());
        Add(new AssistantChunkPayload(1, 1, new StreamChunk.TextDelta(0, Lines("前言", 18))));
        Add(new AssistantChunkPayload(1, 1, new StreamChunk.ReasoningDelta(0, Lines("思考", 45))));
        Add(new AssistantChunkPayload(1, 1, new StreamChunk.TextDelta(0, Lines("尾部", 3))));
        Add(new TurnEndPayload(1, new TurnEndReason.Completed()));

        var header = Header();
        var session = Session.FromWindow(
            header.Id,
            new SessionWindow(0, events.Count, events, null),
            header,
            0);
        var (ctx, agent, home) = BuildAgent(session);
        using var chat = new ChatWindow(ctx, agent, home);
        var pane = chat.InputPane;
        var layout = LayoutEngine.Calculate(100, 30);
        var rows = Draw(chat, layout);

        // 先滚到前言区(顶行在折叠之前), 再展开那张 45 行的 thinking 折叠:
        // 展开后折叠头落在视口里、折叠体越过视口底与下方一整屏(与现场一样长折叠跨过不止一屏)。
        pane.StickToBottom = false;
        pane.ScrollOffset = 4;
        pane.HandleKey(new ConsoleKeyInfo('\t', ConsoleKey.Tab, false, false, false));
        pane.HandleKey(new ConsoleKeyInfo('\r', ConsoleKey.Enter, false, false, false));
        Draw(chat, layout);
        var topAfterExpand = pane.ViewportTopText();
        Assert.False(string.IsNullOrWhiteSpace(topAfterExpand), "视口顶行不该是空的");

        Draw(chat, layout);
        Assert.Equal(4, pane.ScrollOffset);
        Assert.Equal(topAfterExpand, pane.ViewportTopText());
        rows = Draw(chat, layout);
        Assert.False(pane.Renderer.Folds[0].Collapsed);
        Assert.Contains(rows, row => row.Contains("[thinking] 思考 1", StringComparison.Ordinal));
        Assert.Contains(rows, row => row.Contains("思考 6", StringComparison.Ordinal));
    }

    /**
     * 绘制期补页读到"队列消息变化"事件后, 这一帧仍必须是完整的: 行表重建、视口铺满、顶行稳定。
     * (补页重放会作废折行缓存, 不能拿作废前的行表继续画。)
     */
    [Fact]
    public void FillingTheViewportFromHistory_ThatSplicesTheInbox_StillDrawsAFullFrame()
    {
        const int total = 400;
        const int spliceSeq = 12;
        var events = new List<SessionEvent>(total);
        for (var index = 0; index < total; index += 1)
        {
            var turn = index / 3 + 1;
            if (index == spliceSeq)
            {
                events.Add(New(index, new InboxSplicePayload(InboxTargets.NextTurn, 0, 0, [])));
                continue;
            }
            switch (index % 3)
            {
                case 0:
                    events.Add(New(index, new TurnStartPayload(turn)));
                    break;
                case 1:
                    events.Add(New(index, new UserMessagePayload(MessageFactory.CreateUserText($"问题 {turn}")), new SurfaceOp.Append()));
                    break;
                default:
                    events.Add(New(index, new AssistantChunkPayload(turn, 1, new StreamChunk.TextDelta(0, $"回答 {turn} 行 {index}\n"))));
                    break;
            }
        }
        var header = Header();
        var session = Session.FromWindow(
            header.Id,
            new SessionWindow(200, total, [.. events.Skip(200)],
                fromSeq => fromSeq >= total ? [] : [.. events.Skip((int)fromSeq).Take(64)]),
            header,
            0);
        var (ctx, agent, home) = BuildAgent(session);
        using var chat = new ChatWindow(ctx, agent, home);
        var pane = chat.InputPane;
        var layout = LayoutEngine.Calculate(100, 30);
        Draw(chat, layout);

        // 只装目标附近一小段: 一屏都没铺满, 绘制期就必须补后面的历史页, 而那一页里有 inbox/spliced。
        pane.ShowHistoryWindow(0, 10);
        var rows = Draw(chat, layout);
        Assert.False(string.IsNullOrWhiteSpace(pane.ViewportTopText()), "补页那一帧的视口顶行不该是空的");
        Assert.Contains("问题 1", pane.ViewportTopText(), StringComparison.Ordinal);
        var filled = 0;
        for (var row = layout.Main.Y; row < layout.Main.Bottom; row += 1)
        {
            if (!string.IsNullOrWhiteSpace(rows[row]))
                filled += 1;
        }
        Assert.True(filled >= layout.Main.Height - 1, $"补页之后视口应当被铺满(实际 {filled}/{layout.Main.Height} 行)");

        // 下一帧保持稳定: 顶行不变, 不会因为上一帧的缓存作废而跳。
        Draw(chat, layout);
        Assert.Contains("问题 1", pane.ViewportTopText(), StringComparison.Ordinal);
    }

    private static string Lines(string prefix, int count)
        => string.Concat(Enumerable.Range(1, count).Select(index => $"{prefix} {index}\n"));

    private static SessionEvent New(long seq, SessionEventPayload payload, SurfaceOp? surface = null) => new()
    {
        Type = payload.Type,
        Seq = seq,
        Time = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
        Data = payload,
        SurfaceOp = surface,
    };

    private static SessionHeader Header() => new()
    {
        Version = SessionHeader.SessionFormatVersion,
        Id = SessionId.Create($"session-{Guid.NewGuid():N}"),
        CreatedAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
        IsSeeded = false,
    };

    private (Context Ctx, AgentLoopAgent Agent, HarnessHome Home) BuildAgent(Session session)
    {
        var ctx = new Context();
        _ = new SessionStore(ctx);
        _ = new AgentRegistry(ctx);
        _ = new AgentLoop(ctx);
        CommandsService.Register(ctx);
        var agent = new AgentLoopAgent(ctx, session.Id, new AgentOptions("test-provider", "test-model"), session, _ => 0);
        return (ctx, agent, HarnessHome.Resolve(_homeDir));
    }

    private static List<string> Draw(ChatWindow chat, UiLayout layout)
    {
        chat.DrainUi();
        var grid = new CellGrid(layout.Main.Width + layout.RightPanel.Width + 4, layout.Main.Height + layout.Input.Height + layout.Status.Height + 4);
        chat.Draw(grid, layout);
        var rows = new List<string>(grid.Height);
        for (var y = 0; y < grid.Height; y += 1)
        {
            var chars = new char[grid.Width];
            for (var x = 0; x < grid.Width; x += 1)
                chars[x] = grid[x, y].Character;
            rows.Add(new string(chars).Replace("\0", ""));
        }
        return rows;
    }

    public void Dispose() => TempTree.Delete(_homeDir);
}
