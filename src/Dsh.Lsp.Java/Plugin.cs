using Dsh.Plugins;
using Dsh.Runtime;

[assembly: DshPlugin("@deepseek-ai/dsh-lsp-java")]

namespace Dsh.Lsp.Java;

/**
 * Java 的 C 档 adapter。
 *
 * 没有合格 JDK 时不注册任何东西, 由 Dsh.Lsp 的 B 档 profile 兜住。
 */
public sealed class Plugin : IDshPlugin
{
    public string[] Inject => [LspProviderRegistry.ServiceName];

    public IDisposable Apply(Context ctx, object? config)
    {
        var registry = ctx.Get<LspProviderRegistry>(LspProviderRegistry.ServiceName)
            ?? throw new InvalidOperationException("lspProviders is required for the Java LSP adapter");
        var analyzer = new JavaAnalyzer(new JavaOptions());
        if (!analyzer.IsAvailable)
            return new NoRegistration();

        var flow = new JavaFlowProvider(analyzer);
        return new Registration(
        [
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

    private sealed class NoRegistration : IDisposable
    {
        public void Dispose()
        {
        }
    }
}
