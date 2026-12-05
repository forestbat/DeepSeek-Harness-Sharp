using Dsh.Lsp.Toolchain;
using Dsh.Plugins;
using Dsh.Runtime;

[assembly: DshPlugin("@deepseek-ai/dsh-lsp-java")]

namespace Dsh.Lsp.Java;

/**
 * Java 的编译期 adapter。
 *
 * 没有合格 JDK 时不注册任何语义 provider, 该语言的专属工具由 Dsh.Lsp 的服务器档 profile 提供。
 */
public sealed class Plugin : IDshPlugin
{
    public string[] Inject => [LspProviderRegistry.ServiceName];

    public IDisposable Apply(Context ctx, object? config)
    {
        var registry = ctx.Get<LspProviderRegistry>(LspProviderRegistry.ServiceName)
            ?? throw new InvalidOperationException("lspProviders is required for the Java LSP adapter");
        var analyzer = new JavaAnalyzer(JavaOptions.Resolve(config));
        var toolchain = registry.Describe(
            ToolchainDescriptor.For("javac-tree-api", ["java"], analyzer.Install(), analyzer.Unavailable()));
        if (!analyzer.IsAvailable)
            return new Registration([toolchain]);

        var flow = new JavaFlowProvider(analyzer);
        return new Registration(
        [
            toolchain,
            registry.Register(
                "javac-tree-api",
                structuredType: new JavaTypeProvider(analyzer),
                flow: flow,
                declarations: new JavaDeclarationProvider(analyzer),
                references: new JavaReferenceProvider(analyzer),
                languageIds: ["java"],
                priority: 100),
            registry.RegisterLanguage(new JavaLanguageTools(analyzer, flow)),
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
