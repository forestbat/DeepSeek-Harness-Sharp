using Dsh.Agent;
using Dsh.Core;
using Dsh.Gui.ViewModels;
using Dsh.Interaction;
using Dsh.Llm;
using Dsh.Runtime;

namespace Dsh.Tests;

/**
 * 远端会话的 provider 只在会话级注册(客户端随请求带来的端点/key), 进程级表里没有它。
 * 会话里的命令与工具必须按会话解析, 否则在真实远端宿主上表现为 no adapter registered for provider。
 */
public sealed class SessionScopedProviderCommandTests
{
    private const string ProviderId = "client-provider";
    private const string Model = "client-model";

    private static async Task<(LlmRuntime Llm, CommandsService Commands, AgentLoopAgent Agent)> CreateAgentAsync()
    {
        var ctx = new Context();
        _ = new SessionStore(ctx);
        var agents = new AgentRegistry(ctx);
        _ = new AgentLoop(ctx);
        var commands = CommandsService.Register(ctx);
        var llm = new LlmRuntime(ctx);
        _ = ReasoningCommand.Register(ctx);
        var handle = await agents.Create(new CreateAgentOptions(
            SessionId.Create($"session-{Guid.NewGuid():N}"), null, new AgentOptions(ProviderId, Model)));
        var agent = (AgentLoopAgent)handle.Agent;
        await agent.WhenIdle();
        return (llm, commands, agent);
    }

    [Fact]
    public async Task ReasoningCommand_ResolvesTheSessionsClientProvider()
    {
        var (llm, commands, agent) = await CreateAgentAsync();
        using var registration = llm.RegisterSessionAdapter(agent.Id.Value, ProviderId, new SessionAdapter());

        var execution = await commands.Execute(agent, "/reasoning low", TestContext.Current.CancellationToken);

        var success = Assert.IsType<CommandResult.Success>(execution!.Result);
        Assert.Equal($"reasoning effort set to low for {ProviderId}/{Model}", success.Text);
        Assert.Equal("low", agent.Session.RequestHeader()!.Config.ReasoningEffort?.Value);
    }

    [Fact]
    public async Task ProviderListing_IncludesTheSessionsClientProvider()
    {
        var (llm, _, agent) = await CreateAgentAsync();
        using var registration = llm.RegisterSessionAdapter(agent.Id.Value, ProviderId, new SessionAdapter());

        Assert.Contains(llm.ProvidersFor(agent.Id.Value), provider => provider.Id == ProviderId);
        Assert.Contains(llm.ListModels(ProviderId, agent.Id.Value), model => model.Id == Model);
        // 进程级表里没有它: 不带会话的调用照旧看不到(证明 resolution 真的走了会话级绑定)。
        Assert.Throws<LlmException>(() => llm.ListModels(ProviderId));
        Assert.DoesNotContain(llm.ListProviders(), provider => provider.Id == ProviderId);
    }

    [Fact]
    public void Composer_PlaceholderLabelIsNotSentAsReasoningEffort()
    {
        var composer = new ComposerViewModel();
        Assert.Null(composer.SelectedReasoningEffort);
        composer.ReasoningLabel = "low";
        Assert.Equal("low", composer.SelectedReasoningEffort);
    }

    private sealed class SessionAdapter : LlmAdapter
    {
        public override LlmProviderInfo ProviderInfo { get; } = new(ProviderId, "Client Provider");

        public override ResolvedRetryPolicy ProviderRetryPolicy => ResolvedRetryPolicy.Resolve(null, "test");

        public override IReadOnlyList<LlmModelInfo> ListModels() => [new(ProviderId, Model, Model)];

        public override LlmResolvedModelInfo ResolveModel(string model)
            => new(ProviderId, model, model, Reasoning: LlmModelReasoningInfo.FromIds(["low", "high"]));

        public override IAsyncEnumerable<StreamChunk> Stream(GenerateOptions options, CancellationToken cancellationToken)
            => throw new NotSupportedException();
    }
}
