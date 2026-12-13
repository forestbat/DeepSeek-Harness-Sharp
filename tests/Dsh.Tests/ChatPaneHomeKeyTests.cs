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
 * 窗口化会话里的 Home 必须到达**这个会话的第一条消息**, 而不是"已经加载出来的那一截的顶"。
 *
 * 判据: 按 Home 之后 `ReplayFrom == 0` 且没有更早的历史; 此时再按 PageUp 视口与窗口都不再变化,
 * 屏幕上第一条消息就是会话里最早的那一条。这是"半截会话"的直接反例。
 */
[Collection("TuiTheme")]
public sealed class ChatPaneHomeKeyTests : IDisposable
{
    private const int EventCount = 20_000;
    private const int ResidentFrom = 15_000;
    private const int PageSize = 500;
    private readonly string _homeDir = Path.Combine(Path.GetTempPath(), $"dsh-home-key-{Guid.NewGuid():N}");

    [Fact]
    public void Home_ReachesTheFirstMessageOfTheSession_AndPageUpChangesNothing()
    {
        var header = Header();
        var session = Session.FromWindow(
            header.Id,
            new SessionWindow(ResidentFrom, EventCount, [.. Events().Skip(ResidentFrom)],
                fromSeq => fromSeq >= EventCount ? [] : [.. Events().Skip((int)fromSeq).Take(PageSize)]),
            header,
            0);
        var context = new Context();
        _ = new SessionStore(context);
        _ = new AgentRegistry(context);
        _ = new AgentLoop(context);
        CommandsService.Register(context);
        var agent = new AgentLoopAgent(context, session.Id, new AgentOptions("test-provider", "test-model"), session, _ => 0);
        using var chat = new ChatWindow(context, agent, HarnessHome.Resolve(_homeDir));
        var pane = chat.InputPane;
        Draw(chat);
        Assert.True(pane.HasOlderHistory, "precondition: 打开的窗口只覆盖尾巴");

        pane.HandleKey(new ConsoleKeyInfo('\0', ConsoleKey.Home, false, false, false));
        Draw(chat);

        Assert.Equal(0, pane.ReplayFrom);
        Assert.False(pane.HasOlderHistory, "Home 之后前面不该还有历史");
        Assert.Contains("问题 1", pane.ViewportTopText(), StringComparison.Ordinal);

        // 已经在最顶上了: 再按 PageUp 什么都不该变(既不再补页, 也不能把视口挪到空处)。
        var top = pane.ViewportTopText();
        var offset = pane.ScrollOffset;
        pane.HandleKey(new ConsoleKeyInfo('\0', ConsoleKey.PageUp, false, false, false));
        Draw(chat);
        Assert.Equal(0, pane.ReplayFrom);
        Assert.Equal(offset, pane.ScrollOffset);
        Assert.Equal(top, pane.ViewportTopText());
    }

    /**
     * 反过来: 在会话头上按 End 必须回到**会话末尾**(常驻尾窗 + 贴底), 而不是停在开头那一段的底部。
     *
     * 同时量一件事: 这一次按键只该读一屏。窗口两端都会裁, 判"视口有没有被覆盖"若不分方向,
     * 就会一路把整份日志读回来 —— 那正是用户按 End 时看到的卡死。
     */
    [Fact]
    public void End_ReturnsToTheSessionTail_WithoutReadingTheWholeLog()
    {
        var header = Header();
        var session = Session.FromWindow(
            header.Id,
            new SessionWindow(ResidentFrom, EventCount, [.. Events().Skip(ResidentFrom)],
                fromSeq => fromSeq >= EventCount ? [] : [.. Events().Skip((int)fromSeq).Take(PageSize)]),
            header,
            0);
        var context = new Context();
        _ = new SessionStore(context);
        _ = new AgentRegistry(context);
        _ = new AgentLoop(context);
        CommandsService.Register(context);
        var agent = new AgentLoopAgent(context, session.Id, new AgentOptions("test-provider", "test-model"), session, _ => 0);
        using var chat = new ChatWindow(context, agent, HarnessHome.Resolve(_homeDir));
        var pane = chat.InputPane;
        Draw(chat);

        pane.HandleKey(new ConsoleKeyInfo('\0', ConsoleKey.Home, false, false, false));
        Draw(chat);
        Assert.Equal(0, pane.ReplayFrom);
        var readsBefore = pane.Session.BlockReads;

        pane.HandleKey(new ConsoleKeyInfo('\0', ConsoleKey.End, false, false, false));
        Draw(chat);

        Assert.True(pane.StickToBottom, "End 之后必须重新贴底");
        Assert.False(pane.HasNewerHistory, "回到末尾之后不该还有未载入的历史");
        // End 之后窗口落在常驻尾窗里: 起点不早于尾窗起点, 终点就是会话末尾。
        // (画完一帧会把这个只增的行缓冲收窄成视口那一屏, 所以终点按"已到末尾"判, 不钉死行号。)
        Assert.True(pane.ReplayFrom >= session.ResidentFrom,
            $"End 之后窗口起点是 {pane.ReplayFrom}, 早于尾窗起点 {session.ResidentFrom}");
        Assert.True(pane.BlockTo <= session.Seq);
        // 尾窗本来就在内存里: 这一步一次盘都不该读。
        Assert.Equal(readsBefore, pane.Session.BlockReads);
    }


    private static List<SessionEvent> Events()
    {
        var events = new List<SessionEvent>(EventCount);
        var turn = 0;
        while (events.Count < EventCount)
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

    private static SessionHeader Header() => new()
    {
        Version = SessionHeader.SessionFormatVersion,
        Id = SessionId.Create($"session-{Guid.NewGuid():N}"),
        CreatedAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
        IsSeeded = false,
    };

    private static void Draw(ChatWindow chat)
    {
        chat.DrainUi();
        var grid = new CellGrid(100, 30);
        chat.Draw(grid, LayoutEngine.Calculate(100, 30));
    }

    public void Dispose()
    {
        try { Directory.Delete(_homeDir, recursive: true); } catch (IOException) { }
    }
}
