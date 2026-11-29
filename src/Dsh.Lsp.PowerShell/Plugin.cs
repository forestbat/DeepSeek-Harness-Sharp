using Dsh.Plugins;
using Dsh.Runtime;

[assembly: DshPlugin("@deepseek-ai/dsh-lsp-powershell")]

namespace Dsh.Lsp.PowerShell;

/**
 * PowerShell 的 B 档 adapter: 结构来自 PowerShell 自己的解析器, 停在 AST 层。
 *
 * pwsh 缺席时不注册任何东西, 由 Dsh.Lsp 的降级 profile 兜住。
 */
public sealed class Plugin : IDshPlugin
{
    public string[] Inject => [LspProviderRegistry.ServiceName];

    public IDisposable Apply(Context ctx, object? config)
    {
        var registry = ctx.Get<LspProviderRegistry>(LspProviderRegistry.ServiceName)
            ?? throw new InvalidOperationException("lspProviders is required for the PowerShell LSP adapter");
        var analyzer = new PowerShellAnalyzer(new PowerShellOptions());
        if (!analyzer.IsAvailable)
            return new NoRegistration();
        return registry.RegisterLanguage(new PowerShellLanguageTools(analyzer));
    }

    private sealed class NoRegistration : IDisposable
    {
        public void Dispose()
        {
        }
    }
}