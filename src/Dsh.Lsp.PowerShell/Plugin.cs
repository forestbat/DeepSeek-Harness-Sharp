using Dsh.Lsp.Toolchain;
using Dsh.Plugins;
using Dsh.Runtime;

[assembly: DshPlugin("@deepseek-ai/dsh-lsp-powershell")]

namespace Dsh.Lsp.PowerShell;

/**
 * PowerShell 的结构 adapter: 结构来自 PowerShell 自己的解析器, 只到 AST 层。
 *
 * pwsh 缺席时不注册任何东西, 该语言的专属工具由 Dsh.Lsp 的 profile 提供。
 */
public sealed class Plugin : IDshPlugin
{
    public string[] Inject => [LspProviderRegistry.ServiceName];

    public IDisposable Apply(Context ctx, object? config)
    {
        var registry = ctx.Get<LspProviderRegistry>(LspProviderRegistry.ServiceName)
            ?? throw new InvalidOperationException("lspProviders is required for the PowerShell LSP adapter");
        var analyzer = new PowerShellAnalyzer(PowerShellOptions.Resolve(config));
        var toolchain = registry.Describe(
            ToolchainDescriptor.For("powershell-parser", ["powershell"], analyzer.Install(), analyzer.Unavailable()));
        if (!analyzer.IsAvailable)
            return toolchain;
        return new Registration(toolchain, registry.RegisterLanguage(new PowerShellLanguageTools(analyzer)));
    }

    private sealed class Registration(IDisposable toolchain, IDisposable tools) : IDisposable
    {
        public void Dispose()
        {
            tools.Dispose();
            toolchain.Dispose();
        }
    }
}