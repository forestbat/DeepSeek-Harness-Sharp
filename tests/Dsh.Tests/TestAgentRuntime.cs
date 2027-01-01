using Dsh.Agent;
using Dsh.Core;
using Dsh.Llm;
using Dsh.Runtime;
using Dsh.Subagent;

namespace Dsh.Tests;

/** 最小 agent 运行时: 会话库、提示、工具、LLM、登记表与 AgentLoop, 缺一个服务用例就会 NRE。 */
internal static class TestAgentRuntime
{
    internal static (SessionStore Sessions, ToolRuntime Tools, LlmRuntime Llm, AgentRegistry Agents) Compose(Context ctx)
    {
        var sessions = new SessionStore(ctx);
        _ = new SystemPrompt(ctx, new SystemPromptConfig());
        var tools = new ToolRuntime(ctx);
        var llm = new LlmRuntime(ctx);
        var agents = new AgentRegistry(ctx);
        _ = new AgentLoop(ctx);
        return (sessions, tools, llm, agents);
    }
}
