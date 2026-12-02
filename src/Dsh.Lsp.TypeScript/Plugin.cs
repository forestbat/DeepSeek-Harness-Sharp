using Dsh.Lsp.Toolchain;
using Dsh.Plugins;
using Dsh.Runtime;

[assembly: DshPlugin("@deepseek-ai/dsh-lsp-typescript")]

namespace Dsh.Lsp.TypeScript;

/**
 * TypeScript / JavaScript 的编译期 adapter。
 *
 * node 或 typescript 包缺席时不注册任何语义 provider, 这两种语言的专属工具由 Dsh.Lsp 的服务器档 profile 提供。
 */
public sealed class Plugin : IDshPlugin
{
    public string[] Inject => [LspProviderRegistry.ServiceName];

    public IDisposable Apply(Context ctx, object? config)
    {
        var registry = ctx.Get<LspProviderRegistry>(LspProviderRegistry.ServiceName)
            ?? throw new InvalidOperationException("lspProviders is required for the TypeScript LSP adapter");
        var analyzer = new TypeScriptAnalyzer(TypeScriptOptions.Resolve(config));
        var toolchain = registry.Describe(ToolchainDescriptor.For(
            "typescript-compiler",
            ["typescript", "typescriptreact", "javascript", "javascriptreact"],
            analyzer.Install(),
            analyzer.Unavailable()));
        if (!analyzer.IsAvailable)
            return new Registration([toolchain]);

        var types = new TypeScriptTypeProvider(analyzer);
        var flow = new TypeScriptFlowProvider(analyzer);
        return new Registration(
        [
            toolchain,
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

}
