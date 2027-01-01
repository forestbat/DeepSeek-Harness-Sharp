using Dsh.Agent;
using Dsh.Core;
using Dsh.Llm;
using Dsh.Persistence;

namespace Dsh.Tests;

/**
 * 窗口化历史用例的共用管线: 先折出检查点并落盘, 再换一个 app 重进 ——
 * 只有带检查点的会话才会按"常驻尾窗 + 前缀按页读"恢复, 而那正是"滚到顶补页/锚点还原"被压到的前提。
 * 三份语料验收(TuiHistoryAcceptance/ScrollToEnds/HomeEndJump)与前缀补页用例(ChatPaneOlderHistory)共用这一条前置。
 */
internal sealed class TestTuiHistorySession(AgentLoopAgent agent, long checkpointEvents, IReadOnlyList<GuiTestEnvironment> environments) : IAsyncDisposable
{
    /** 历史用例不联网: 只用一个占位身份建会话(与 GUI 夹具建 agent 的默认一致)。 */
    public static AgentOptions Model => new("test", "test-model");

    /** 折出检查点之前那份会话的事件数: 用来判"这份会话该不该窗口化恢复"。 */
    public long CheckpointEvents { get; } = checkpointEvents;

    /** 按尾窗恢复后那一份 app; 历史用例都用它的 Ctx/Home 建窗格。 */
    public GuiTestEnvironment Windowed => environments[^1];

    public AgentLoopAgent Agent { get; } = agent;

    /** 语料会话: 复制进隔离 home, 折出检查点, 按尾窗重进。 */
    public static async Task<TestTuiHistorySession> OpenCorpusAsync(
        string corpusRoot, TuiHistoryAcceptanceTests.Pick pick, CancellationToken cancellationToken)
    {
        var environment = await GuiTestEnvironment.CreateIsolatedAsync();
        TuiHistoryAcceptanceTests.Seed(environment.App.Home, corpusRoot, pick);
        var restarted = await environment.RestartAsync();
        var sessionId = SessionId.Create(pick.Id);
        var first = await ResumeAsync(restarted, sessionId, cancellationToken);
        // 纯头日志(一条事件都没有)无从折检查点: 保持原样交给调用方记为跳过。
        if (first.Session.Seq == 0)
            return new TestTuiHistorySession(first, 0, [environment, restarted]);
        var windowed = await FoldAndRestartAsync(restarted, first.Session, cancellationToken);
        var agent = await ResumeAsync(windowed, sessionId, cancellationToken);
        return new TestTuiHistorySession(agent, first.Session.Seq, [environment, restarted, windowed]);
    }

    /** 已经备好会话的用例(合成事件或已种好的语料): 折出检查点、落盘、按尾窗重进。 */
    public static async Task<TestTuiHistorySession> FoldAndReopenAsync(GuiTestEnvironment environment, CancellationToken cancellationToken)
    {
        var session = environment.Agent.Session;
        var windowed = await FoldAndRestartAsync(environment, session, cancellationToken);
        return new TestTuiHistorySession(await ResumeAsync(windowed, session.Id, cancellationToken), session.Seq, [windowed]);
    }

    /** 折叠到末尾并落盘(关会话时持久化才会写下检查点), 然后用同一个 home 重新组合应用。 */
    private static async Task<GuiTestEnvironment> FoldAndRestartAsync(
        GuiTestEnvironment environment, Session session, CancellationToken cancellationToken)
    {
        session.AssertFullyFolded();
        await environment.App.Ctx.Get<SessionStore>(SessionStore.ServiceName)!.Flush(session);
        return await environment.RestartAsync();
    }

    private static async Task<AgentLoopAgent> ResumeAsync(
        GuiTestEnvironment environment, SessionId sessionId, CancellationToken cancellationToken)
        => (AgentLoopAgent)(await environment.App.Ctx.Get<AgentRegistry>(AgentRegistry.ServiceName)!
            .Resume(new ResumeAgentOptions(sessionId, Model), cancellationToken)).Agent;

    /** 后建的 app 拥有那个 home 目录, 所以按声明顺序的反序释放。 */
    public async ValueTask DisposeAsync()
    {
        for (var index = environments.Count - 1; index >= 0; index--)
            await environments[index].DisposeAsync();
    }
}
