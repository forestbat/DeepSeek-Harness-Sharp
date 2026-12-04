using Dsh.Lsp.Toolchain;
using Dsh.Plugins;
using Dsh.Runtime;

[assembly: DshPlugin("@deepseek-ai/dsh-lsp-go")]

namespace Dsh.Lsp.Go;

/**
 * Go 的编译期 adapter。
 *
 * go 工具链缺席时不注册任何语义 provider, 该语言的专属工具由 Dsh.Lsp 的服务器档 profile 提供。
 */
public sealed class Plugin : IDshPlugin
{
    public string[] Inject => [LspProviderRegistry.ServiceName];

    public IDisposable Apply(Context ctx, object? config)
    {
        var registry = ctx.Get<LspProviderRegistry>(LspProviderRegistry.ServiceName)
            ?? throw new InvalidOperationException("lspProviders is required for the Go LSP adapter");
        var analyzer = new GoAnalyzer(GoOptions.Resolve(config));
        var toolchain = registry.Describe(
            ToolchainDescriptor.For("go-toolchain", ["go"], analyzer.Install(), analyzer.Unavailable()));
        if (!analyzer.IsAvailable)
            return new Registration([toolchain]);

        var flow = new GoFlowProvider(analyzer);
        return new Registration(
        [
            toolchain,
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

}
