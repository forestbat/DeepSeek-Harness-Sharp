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
 * 排队消息是转录末尾的合成行: 它只提示"这条还在队列里", 不能把转录末尾撑成几百行、也不能在翻历史时钉住视口。
 *
 * 现场缺陷(真实长会话): 回合进行中队里排着一条多行子代理完成通知, 转录末尾因此铺出 600+ 行"⏸ 已排队";
 * 跟随贴底时视口一直停在它自己的末尾, 新流式输出全落在它上面 —— 状态行在涨上下文/轮步, 屏幕正文一动不动,
 * 向下滚也只是继续加载它上面的旧内容, 看起来就是"滚不到底、刷不出内容"。
 */
[Collection("TuiTheme")]
public sealed class ChatPaneQueuedMessageTests : IDisposable
{
    private readonly string _homeDir = TempTree.CreateDirectory("tui-queued-message");

    /** 队里的多行消息只占一行预览; 它不会顶住末尾, 之后的流式输出照常出现在视口里。 */
    [Fact]
    public void QueuedMultiLineMessage_StaysOnePreviewLine_AndNewOutputStillShows()
    {
        var events = new List<SessionEvent>();
        var seq = 0;
        void Add(SessionEventPayload payload, SurfaceOp? surface = null)
            => events.Add(New(seq++, payload, surface));
        Add(new TurnStartPayload(1));
        Add(new UserMessagePayload(MessageFactory.CreateUserText("问题 一")), new SurfaceOp.Append());
        Add(new AssistantChunkPayload(1, 1, new StreamChunk.TextDelta(0, "回答 一\n")));
        Add(new TurnEndPayload(1, new TurnEndReason.Completed()));
        var report = "后台子代理完成: 测绘\n" + string.Concat(Enumerable.Range(1, 80).Select(index => $"明细行 {index}\n"));
        Add(new InboxSplicePayload(InboxTargets.NextTurn, 0, 0, [MessageFactory.CreateUserText(report)]));

        var (chat, pane, layout, session) = Open(events);
        var rows = Draw(chat, layout);
        var screen = string.Join("\n", rows);
        Assert.Contains("⏸ 已排队: 后台子代理完成: 测绘", screen, StringComparison.Ordinal);
        Assert.DoesNotContain("明细行 60", screen, StringComparison.Ordinal);
        Assert.True(CountNonEmpty(rows, layout) <= layout.Main.Height, "排队提示不该把视口铺满");

        // 队里还排着消息时, 新的流式输出仍要被看见(跟随贴底): 排队行固定在末尾, 新内容出现在它上面。
        var appended = session.Append(new AssistantChunkPayload(1, 2, new StreamChunk.TextDelta(0, "新的输出 甲\n")), null);
        pane.ProcessSessionEvent(appended);
        rows = Draw(chat, layout);
        Assert.Contains("新的输出 甲", string.Join("\n", rows), StringComparison.Ordinal);
        Assert.Contains("⏸ 已排队: 后台子代理完成: 测绘", string.Join("\n", rows), StringComparison.Ordinal);
    }

    /** 翻到历史里时窗口末尾不是"现在": 历史 splice 重放出来的排队消息不该画在转录末尾, 也不能绊住下滚。 */
    [Fact]
    public void QueuedMessageFromHistory_IsNotDrawnUntilTheWindowReachesTheTail()
    {
        var events = new List<SessionEvent>();
        var seq = 0;
        void Add(SessionEventPayload payload, SurfaceOp? surface = null)
            => events.Add(New(seq++, payload, surface));
        Add(new TurnStartPayload(1));
        Add(new UserMessagePayload(MessageFactory.CreateUserText("问题 一")), new SurfaceOp.Append());
        Add(new AssistantChunkPayload(1, 1, new StreamChunk.TextDelta(0, "回答 一\n")));
        var report = "历史里入队的通知\n" + string.Concat(Enumerable.Range(1, 40).Select(index => $"旧明细 {index}\n"));
        Add(new InboxSplicePayload(InboxTargets.NextTurn, 0, 0, [MessageFactory.CreateUserText(report)]));
        for (var turn = 2; turn <= 8; turn += 1)
        {
            Add(new TurnStartPayload(turn));
            Add(new UserMessagePayload(MessageFactory.CreateUserText($"问题 {turn}")), new SurfaceOp.Append());
            Add(new AssistantChunkPayload(turn, 1, new StreamChunk.TextDelta(0, Lines($"回答 {turn}", 12))));
            Add(new TurnEndPayload(turn, new TurnEndReason.Completed()));
        }

        var (chat, pane, layout, _) = Open(events);
        // 窗口只装开头那几条(带历史 splice), 终点离日志末尾还很远。
        pane.ShowHistoryWindow(0, 5);
        var rows = Draw(chat, layout);
        Assert.DoesNotContain("⏸ 已排队", string.Join("\n", rows), StringComparison.Ordinal);
        Assert.DoesNotContain("旧明细", string.Join("\n", rows), StringComparison.Ordinal);

        // 下滚每一格都要有进展(内容或位置变), 直到窗口追到末尾才把当前队列表画出来。
        var previousTop = pane.ViewportTopText();
        var previousOffset = pane.ScrollOffset;
        for (var notch = 1; notch <= 80; notch += 1)
        {
            chat.HandleMouseWheel(-1f, layout.Main.X + 2, layout.Main.Y + 3, layout);
            rows = Draw(chat, layout);
            Assert.True(
                pane.ViewportTopText() != previousTop || pane.ScrollOffset != previousOffset,
                $"第 {notch} 格下滚没有任何进展: window=[{pane.ReplayFrom},{pane.BlockTo}) offset={pane.ScrollOffset}");
            previousTop = pane.ViewportTopText();
            previousOffset = pane.ScrollOffset;
            if (pane.BlockTo >= pane.Session.Seq && pane.StickToBottom)
                break;
        }
        Assert.True(pane.BlockTo == pane.Session.Seq, $"下滚没有追到末尾: window=[{pane.ReplayFrom},{pane.BlockTo}) seq={pane.Session.Seq}");
        rows = Draw(chat, layout);
        Assert.Contains("⏸ 已排队: 历史里入队的通知", string.Join("\n", rows), StringComparison.Ordinal);
    }

    /** 前缀裁过(源偏移基址为负)之后再出现排队行: 折行表的源偏移仍是有序的, 视口与裁剪仍对得上。 */
    [Fact]
    public void PrefixTrimmedWindow_WithQueuedRow_KeepsTheViewportOnRealContent()
    {
        var events = new List<SessionEvent>();
        var seq = 0;
        void Add(SessionEventPayload payload, SurfaceOp? surface = null)
            => events.Add(New(seq++, payload, surface));
        Add(new TurnStartPayload(1));
        Add(new UserMessagePayload(MessageFactory.CreateUserText("问题 一")), new SurfaceOp.Append());
        Add(new AssistantChunkPayload(1, 1, new StreamChunk.TextDelta(0, Lines("正文", 80))));
        Add(new TurnEndPayload(1, new TurnEndReason.Completed()));
        var report = "排在末尾的消息\n" + string.Concat(Enumerable.Range(1, 30).Select(index => $"附件行 {index}\n"));
        Add(new InboxSplicePayload(InboxTargets.NextTurn, 0, 0, [MessageFactory.CreateUserText(report)]));

        var (chat, pane, layout, _) = Open(events);
        Draw(chat, layout);
        // 往上翻到窗口顶部再翻回来: 上翻会接更早的页, 下翻会裁前缀(基址变成负数), 排队行始终在末尾。
        pane.StickToBottom = false;
        pane.ScrollOffset = 20;
        Draw(chat, layout);
        Assert.Contains("正文", pane.ViewportTopText(), StringComparison.Ordinal);
        pane.HandleKey(new ConsoleKeyInfo('\0', ConsoleKey.PageUp, false, false, false));
        Draw(chat, layout);
        pane.HandleKey(new ConsoleKeyInfo('\0', ConsoleKey.End, false, false, false));
        var rows = Draw(chat, layout);
        var screen = string.Join("\n", rows);
        Assert.Contains("⏸ 已排队: 排在末尾的消息", screen, StringComparison.Ordinal);
        Assert.Contains("正文", screen, StringComparison.Ordinal);
        Assert.DoesNotContain("附件行 25", screen, StringComparison.Ordinal);
        Assert.False(string.IsNullOrWhiteSpace(pane.ViewportTopText()), "视口顶行不该是空的");
    }

    private static string Lines(string prefix, int count)
        => string.Concat(Enumerable.Range(1, count).Select(index => $"{prefix} {index}\n"));

    /** 排队提示的口径与折叠预览一致: 压成单行、去掉首尾空白, 超过预览长度截断并以 `~` 收尾。 */
    [Fact]
    public void QueuedLine_FlattensAndTrimsLikeFoldPreview()
    {
        var events = new List<SessionEvent>();
        var seq = 0;
        void Add(SessionEventPayload payload, SurfaceOp? surface = null)
            => events.Add(New(seq++, payload, surface));
        Add(new TurnStartPayload(1));
        Add(new UserMessagePayload(MessageFactory.CreateUserText("问题 一")), new SurfaceOp.Append());
        Add(new InboxSplicePayload(InboxTargets.NextTurn, 0, 0, [MessageFactory.CreateUserText("\n  排队甲\r\n排队乙\n丙  \n")]));

        var (chat, _, layout, _) = Open(events);
        var main = MainText(Draw(chat, layout), layout);
        Assert.Contains("⏸ 已排队: 排队甲 排队乙 丙", main, StringComparison.Ordinal);
        Assert.DoesNotContain("⏸ 已排队:  排队甲", main, StringComparison.Ordinal);
        Assert.DoesNotContain("丙 ", main, StringComparison.Ordinal);
    }

    /** 超长正文只留预览长度并带 `~`; 正好等于预览长度的不截断。 */
    [Fact]
    public void QueuedLine_TruncatesAtFoldPreviewLength()
    {
        var limit = TranscriptRenderer.SystemMessageFoldChars;
        var truncated = QueuedMainText(new string('x', limit) + "溢出标记");
        Assert.Contains("⏸ 已排队: ", truncated, StringComparison.Ordinal);
        Assert.DoesNotContain("溢出标记", truncated, StringComparison.Ordinal);
        Assert.Equal(limit, truncated.Count(character => character == 'x'));

        var exact = QueuedMainText(new string('y', limit - 2) + "结尾");
        Assert.Contains("结尾", exact, StringComparison.Ordinal);
        Assert.Equal(limit - 2, exact.Count(character => character == 'y'));
    }

    private string QueuedMainText(string queued)
    {
        var events = new List<SessionEvent>();
        var seq = 0;
        void Add(SessionEventPayload payload, SurfaceOp? surface = null)
            => events.Add(New(seq++, payload, surface));
        Add(new TurnStartPayload(1));
        Add(new UserMessagePayload(MessageFactory.CreateUserText("问题 一")), new SurfaceOp.Append());
        Add(new InboxSplicePayload(InboxTargets.NextTurn, 0, 0, [MessageFactory.CreateUserText(queued)]));

        var (chat, _, layout, _) = Open(events);
        return MainText(Draw(chat, layout), layout);
    }

    /** 正文列里的字(去掉每行右侧的填充), 折行的两段拼回同一条文本。 */
    private static string MainText(List<string> rows, UiLayout layout)
        => string.Concat(rows
            .Where((_, row) => row >= layout.Main.Y && row < layout.Main.Bottom)
            .Select(row => row[layout.Main.X..Math.Min(row.Length, layout.Main.Right)]));

    private static int CountNonEmpty(List<string> rows, UiLayout layout)
    {
        var count = 0;
        for (var row = layout.Main.Y; row < layout.Main.Bottom; row += 1)
        {
            if (!string.IsNullOrWhiteSpace(rows[row]))
                count += 1;
        }
        return count;
    }

    private static SessionEvent New(long seq, SessionEventPayload payload, SurfaceOp? surface = null) => new()
    {
        Type = payload.Type,
        Seq = seq,
        Time = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
        Data = payload,
        SurfaceOp = surface,
    };

    private (ChatWindow Chat, ChatPane Pane, UiLayout Layout, Session Session) Open(List<SessionEvent> events)
    {
        var header = new SessionHeader
        {
            Version = SessionHeader.SessionFormatVersion,
            Id = SessionId.Create($"session-{Guid.NewGuid():N}"),
            CreatedAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
            IsSeeded = false,
        };
        var session = Session.FromWindow(header.Id, new SessionWindow(0, events.Count, events, null), header, 0);
        var ctx = new Context();
        _ = new SessionStore(ctx);
        _ = new AgentRegistry(ctx);
        _ = new AgentLoop(ctx);
        CommandsService.Register(ctx);
        var agent = new AgentLoopAgent(ctx, session.Id, new AgentOptions("test-provider", "test-model"), session, _ => 0);
        var chat = new ChatWindow(ctx, agent, HarnessHome.Resolve(_homeDir));
        var layout = LayoutEngine.Calculate(120, 40);
        Draw(chat, layout);
        return (chat, chat.InputPane, layout, session);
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
