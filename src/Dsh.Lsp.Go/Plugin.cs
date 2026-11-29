using Dsh.Plugins;
using Dsh.Runtime;

[assembly: DshPlugin("@deepseek-ai/dsh-lsp-go")]

namespace Dsh.Lsp.Go;

/**
 * Go 的 C 档 adapter。
 *
 * go 工具链缺席时不注册任何东西, 由 Dsh.Lsp 的 B 档 profile 兜住。
 */
public sealed class Plugin : IDshPlugin
{
    public string[] Inject => [LspProviderRegistry.ServiceName];

    public IDisposable Apply(Context ctx, object? config)
    {
        var registry = ctx.Get<LspProviderRegistry>(LspProviderRegistry.ServiceName)
            ?? throw new InvalidOperationException("lspProviders is required for the Go LSP adapter");
        var analyzer = new GoAnalyzer(new GoOptions());
        if (!analyzer.IsAvailable)
            return new NoRegistration();

        var flow = new GoFlowProvider(analyzer);
        return new Registration(
        [
            registry.Register(
                "go-toolchain",
                structuredType: new GoTypeProvider(analyzer),
                flow: flow,
                declarations: new GoDeclarationProvider(analyzer),
                references: new GoReferenceProvider(analyzer),
                languageIds: ["go"],
                priority: 100),
            registry.RegisterLanguage(new GoLanguageTools(analyzer, flow)),
        ]);
    }

    private sealed class Registration(IReadOnlyList<IDisposable> registrations) : IDisposable
    {
        public void Dispose()
        {
            foreach (var registration in registrations)
                registration.Dispose();
        }
    }

    private sealed class NoRegistration : IDisposable
    {
        public void Dispose()
        {
        }
    }
}
