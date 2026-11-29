using Dsh.Plugins;
using Dsh.Runtime;

[assembly: DshPlugin("@deepseek-ai/dsh-lsp-typescript")]

namespace Dsh.Lsp.TypeScript;

/**
 * TypeScript / JavaScript 的 C 档 adapter。
 *
 * node 或 typescript 包缺席时不注册任何东西, 由 Dsh.Lsp 的 B 档 profile 兜住。
 */
public sealed class Plugin : IDshPlugin
{
    public string[] Inject => [LspProviderRegistry.ServiceName];

    public IDisposable Apply(Context ctx, object? config)
    {
        var registry = ctx.Get<LspProviderRegistry>(LspProviderRegistry.ServiceName)
            ?? throw new InvalidOperationException("lspProviders is required for the TypeScript LSP adapter");
        var analyzer = new TypeScriptAnalyzer(new TypeScriptOptions());
        if (!analyzer.IsAvailable)
            return new NoRegistration();

        var types = new TypeScriptTypeProvider(analyzer);
        var flow = new TypeScriptFlowProvider(analyzer);
        return new Registration(
        [
            registry.Register(
                "typescript-compiler",
                structuredType: types,
                flow: flow,
                declarations: new TypeScriptDeclarationProvider(analyzer),
                references: new TypeScriptReferenceProvider(analyzer),
                languageIds: ["typescript", "typescriptreact", "javascript", "javascriptreact"],
                priority: 100),
            registry.RegisterLanguage(new TypeScriptLanguageTools("typescript", TypeScriptProfiles.TypeScript, analyzer)),
            registry.RegisterLanguage(new TypeScriptLanguageTools("javascript", TypeScriptProfiles.JavaScript, analyzer)),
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
