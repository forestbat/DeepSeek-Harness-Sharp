using Dsh.Agent;
using Dsh.Core;
using Dsh.Interaction;
using Dsh.Llm;
using Dsh.Runtime;

namespace Dsh.Tests;

/** TUI 测试的会话装配: 真实 Context + SessionStore + AgentRegistry + AgentLoop + CommandsService, 再建一个空闲 agent。 */
internal static class TuiChat
{
    /** 一套最小无插件 TUI 运行时; configure 用来按用例加装额外的上下文服务。 */
    public static async Task<(Context Ctx, AgentRegistry Agents, AgentLoopAgent Agent)> OpenAsync(
        CancellationToken cancellationToken, Action<Context>? configure = null)
    {
        var ctx = new Context();
        _ = new SessionStore(ctx);
        var agents = new AgentRegistry(ctx);
        _ = new AgentLoop(ctx);
        CommandsService.Register(ctx);
        configure?.Invoke(ctx);
        return (ctx, agents, await CreateAgentAsync(agents, cancellationToken));
    }

    /** 按 TUI 测试惯用的模型身份建一个空闲 agent。 */
    public static async Task<AgentLoopAgent> CreateAgentAsync(AgentRegistry agents, CancellationToken cancellationToken)
    {
        var handle = await agents.Create(new CreateAgentOptions(
            SessionId.Create($"session-{Guid.NewGuid():N}"),
            null,
            new AgentOptions("deepseek-official", "deepseek-v4-flash")), cancellationToken);
        var agent = (AgentLoopAgent)handle.Agent;
        await agent.WhenIdle();
        return agent;
    }
}
