using System.Text.Json;
using Dsh.Boot;
using Dsh.Core;
using Dsh.Llm;
using Dsh.Runtime;
using static Dsh.Inspection.Plugin;
using Dsh.Agent;

namespace Dsh.Tests;

/** settings.yaml 相关工具测试的最小真实环境: 真实 Context + SystemPrompt + ToolRuntime, 审批全放行。 */
internal sealed class SettingsToolFixture : IDisposable
{
    public SettingsToolFixture(string settingsText)
    {
        Root = TempTree.CreateDirectory("dsh-settings");
        SettingsPath = Path.Combine(Root, "settings.yaml");
        File.WriteAllText(SettingsPath, settingsText);
        Ctx = new Context();
        Ctx.SetOwn("dshHomePath", Root);
        Ctx.SetOwn("harnessOptions", new HarnessOptions(HarnessHome.Resolve(Root), Root));
        _ = new SystemPrompt(Ctx, new SystemPromptConfig());
        Tools = new ToolRuntime(Ctx);
        Ctx.Provide("approval", new AllowAll());
    }

    public string Root { get; }
    public string SettingsPath { get; }
    public Context Ctx { get; }
    public ToolRuntime Tools { get; }

    public async Task ComposeAsync()
    {
        _ = Ctx.Plugin(InspectionTestPlugin.Definition(PluginManager));
        await Ctx.Scheduler.SettleAsync();
    }

    /** 以指定工具名执行一次调用, 参数是原始 JSON 文本。 */
    public Task<ToolExecutionResult> ExecuteAsync(string toolName, string arguments)
        => Tools.Execute(new ToolExecutionInput
        {
            CallId = ToolCallId.Create($"call-{Guid.NewGuid():N}"),
            Name = toolName,
            Arguments = JsonDocument.Parse(arguments).RootElement,
            Agent = new TestAgent(Ctx, openTurn: true),
            Signal = default,
        });

    public void Dispose() => TempTree.Delete(Root);

    private sealed class AllowAll : IApprovalService
    {
        public Task<ApprovalOutcome> Request(ApprovalRequest request, CancellationToken signal)
            => Task.FromResult(ApprovalOutcome.AllowedOnce);
        public bool IsDenied(IAgent agent) => false;
    }
}
