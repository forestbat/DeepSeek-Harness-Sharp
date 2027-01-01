using Dsh.Agent;
using Dsh.Boot;
using Dsh.Core;
using Dsh.Interaction;
using Dsh.Llm;
using Dsh.Runtime;
using Dsh.Tui;

namespace Dsh.Tests;

/**
 * ChatPane* 组件用例共用的合成夹具: 事件形状(回合起点 + 用户消息 + 两段助手正文)、把会话接到真实 TUI 运行时、
 * 以及撑行数的多行正文。窗口边界(尾窗起点、每页多少条、读不读得回来)由各用例自己给, 这里只提供形状。
 */
internal static class TestTuiChatPane
{
    /** 会话头: 每个用例用一个新的会话 id(用例不看这个 id, 换一个仍然成立)。 */
    public static SessionHeader Header() => new()
    {
        Version = SessionHeader.SessionFormatVersion,
        Id = SessionId.Create($"session-{Guid.NewGuid():N}"),
        CreatedAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
        IsSeeded = false,
    };

    public static SessionEvent Event(long seq, SessionEventPayload payload, SurfaceOp? surfaceOp = null) => new()
    {
        Type = payload.Type,
        Seq = seq,
        Time = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
        Data = payload,
        SurfaceOp = surfaceOp,
    };

    /** 稠密事件: 每回合一条用户消息 + 两段助手正文, 让转录有行、有用户消息、有回合边界。 */
    public static List<SessionEvent> TurnEvents(int count)
    {
        var events = new List<SessionEvent>(count);
        var turn = 0;
        while (events.Count < count)
        {
            turn += 1;
            events.Add(Event(events.Count, new TurnStartPayload(turn)));
            events.Add(Event(events.Count, new UserMessagePayload(MessageFactory.CreateUserText($"问题 {turn}")), new SurfaceOp.Append()));
            events.Add(Event(events.Count, new AssistantChunkPayload(turn, 1, new StreamChunk.TextDelta(0, $"回答 {turn} 的一段正文\n"))));
            events.Add(Event(events.Count, new AssistantChunkPayload(turn, 1, new StreamChunk.TextDelta(0, $"回答 {turn} 的第二段\n"))));
        }
        return events;
    }

    /** 一段多行正文(前缀 + 序号): 折叠展开与滚动用例用它撑够行数。 */
    public static string Lines(string prefix, int count)
        => string.Concat(Enumerable.Range(1, count).Select(index => $"{prefix} {index}\n"));

    /** 不需要事件历史的用例: 走 TuiChat 那条装配建一份最小运行时, 配上本用例自己的临时 home。 */
    public static async Task<(Context Ctx, AgentLoopAgent Agent, HarnessHome Home)> OpenAsync(string homeDir, CancellationToken cancellationToken)
    {
        var (ctx, _, agent) = await TuiChat.OpenAsync(cancellationToken);
        return (ctx, agent, HarnessHome.Resolve(homeDir));
    }

    /** 把会话接到真实 TUI 运行时(Context + SessionStore + AgentRegistry + AgentLoop + 命令), 再建一个空闲 agent。 */
    public static (Context Ctx, AgentLoopAgent Agent, HarnessHome Home) Agent(Session session, string homeDir)
    {
        var ctx = new Context();
        _ = new SessionStore(ctx);
        _ = new AgentRegistry(ctx);
        _ = new AgentLoop(ctx);
        CommandsService.Register(ctx);
        var agent = new AgentLoopAgent(ctx, session.Id, new AgentOptions("test-provider", "test-model"), session, _ => 0);
        return (ctx, agent, HarnessHome.Resolve(homeDir));
    }
}
