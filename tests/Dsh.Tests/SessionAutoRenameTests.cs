using System.Runtime.CompilerServices;
using Dsh.Boot;
using Dsh.Compaction;
using Dsh.Core;
using Dsh.Llm;
using Dsh.Runtime;
using Dsh.Agent;

namespace Dsh.Tests;

/** 首轮结束后自动命名: 用命名模型(compaction_model ?? 会话模型)生成短标题。 */
public class SessionAutoRenameTests
{
    private const string Provider = "test-provider";
    private const string Model = "test-model";
    private const string Title = "蓝色大肥鱼分析";

    /** 起名请求回固定标题, 其余请求回一句普通回答; 调用次数从 Requests 里数。 */
    private static ScriptedLlmAdapter TitleAdapter()
        => new(Provider,
            respond: options => TestLlm.TextAnswer(options.Purpose == GeneratePurpose.SessionTitle ? Title : "hello from the model"),
            contextWindow: 100_000);

    [Fact]
    public async Task RenamesSessionAfterFirstCompletedTurn()
    {
        var root = TempTree.CreateDirectory("autorename");
        var home = new HarnessHome(Path.Combine(root, "home"));
        var cwd = Path.Combine(root, "project");
        Directory.CreateDirectory(home.Root);
        Directory.CreateDirectory(cwd);
        try
        {
            await File.WriteAllTextAsync(
                Path.Combine(home.Root, "settings.yaml"),
                $"compaction_model: {Provider}/{Model}\n",
                TestContext.Current.CancellationToken);

            var ctx = new Context();
            var (_, _, llm, agents) = TestAgentRuntime.Compose(ctx);
            var adapter = TitleAdapter();
            llm.RegisterAdapter([Provider], adapter);

            var options = new HarnessOptions(home, Cwd: cwd);
            using var autoRename = new SessionAutoRename(ctx, options);

            var handle = await agents.Create(new CreateAgentOptions(
                SessionId.Create("session-rename"),
                cwd,
                new AgentOptions(Provider, Model)), TestContext.Current.CancellationToken);
            var agent = (AgentLoopAgent)handle.Agent;

            agent.Followup(MessageFactory.CreateUserText("hi"));
            await agent.WhenIdle();

            await WaitForTitleAsync(agent, Title);
            Assert.Equal(Title, agent.Session.Header.Title);
            Assert.Equal(1, adapter.Requests.Count(request => request.Purpose == GeneratePurpose.SessionTitle));
        }
        finally
        {
            TempTree.Delete(root);
        }
    }

    [Fact]
    public async Task FullComposition_RenamesWithSessionModelWhenNoCompactionModel()
    {
        var root = TempTree.CreateDirectory("autorename-full");
        var home = new HarnessHome(Path.Combine(root, "home"));
        var cwd = Path.Combine(root, "project");
        Directory.CreateDirectory(home.Root);
        Directory.CreateDirectory(cwd);
        try
        {
            // 与用户一致: 不设 compaction_model, 退回会话模型。
            await File.WriteAllTextAsync(
                Path.Combine(home.Root, "settings.yaml"),
                "logging:\n  file: false\n",
                TestContext.Current.CancellationToken);

            using (var app = await HarnessComposer.Compose(new HarnessOptions(home, Cwd: cwd), global::Dsh.Plugins.Generated.DshPluginCatalog.CreatePluginRuntime))
            {
                var llm = app.Ctx.Get<LlmRuntime>(LlmRuntime.ServiceName)!;
                var adapter = TitleAdapter();
                llm.RegisterAdapter([Provider], adapter);
                var agents = app.Ctx.Get<AgentRegistry>(AgentRegistry.ServiceName)!;

                var handle = await agents.Create(new CreateAgentOptions(
                    SessionId.Create("session-rename-full"),
                    cwd,
                    new AgentOptions(Provider, Model)), TestContext.Current.CancellationToken);
                var agent = (AgentLoopAgent)handle.Agent;

                agent.Followup(MessageFactory.CreateUserText("hi"));
                await agent.WhenIdle();

                await WaitForTitleAsync(agent, Title);
                Assert.Equal(Title, agent.Session.Header.Title);
                Assert.Equal(1, adapter.Requests.Count(request => request.Purpose == GeneratePurpose.SessionTitle));
            }
        }
        finally
        {
            TempTree.Delete(root);
        }
    }

    /** 持久化层会先写首行兜底标题, 所以盯住模型标题有没有落定, 而不是"标题非空"。 */
    private static Task WaitForTitleAsync(AgentLoopAgent agent, string expected)
        => TestWait.EventuallyAsync(
            () => string.Equals(agent.Session.Header.Title, expected, StringComparison.Ordinal),
            TestContext.Current.CancellationToken, TimeSpan.FromSeconds(5), TimeSpan.FromMilliseconds(25));
}
