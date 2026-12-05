using Dsh.Lsp.Toolchain;
using Dsh.Plugins;
using Dsh.Runtime;

[assembly: DshPlugin("@deepseek-ai/dsh-lsp-clang")]

namespace Dsh.Lsp.Clang;

/**
 * C 与 C++ 的编译期 adapter: 两者共用 clang, 各有一套 profile 与工具名。
 *
 * clang 缺席时不注册任何语义 provider, 这两种语言的专属工具由 Dsh.Lsp 的服务器档 profile 提供。
 */
public sealed class Plugin : IDshPlugin
{
    public string[] Inject => [LspProviderRegistry.ServiceName];

    public IDisposable Apply(Context ctx, object? config)
    {
        var registry = ctx.Get<LspProviderRegistry>(LspProviderRegistry.ServiceName)
            ?? throw new InvalidOperationException("lspProviders is required for the clang LSP adapter");
        var analyzer = new ClangAnalyzer(ClangOptions.Resolve(config));
        var toolchain = registry.Describe(
            ToolchainDescriptor.For("clang-ast", ["c", "cpp", "c++"], analyzer.Install(), analyzer.Unavailable()));
        if (!analyzer.IsAvailable)
            return new Registration([toolchain]);

        var flow = new ClangFlowProvider(analyzer);
        return new Registration(
        [
            toolchain,
            registry.Register(
                "clang-ast",
                structuredType: new ClangTypeProvider(analyzer),
                flow: flow,
                declarations: new ClangDeclarationProvider(analyzer),
                references: new ClangReferenceProvider(analyzer),
                languageIds: ["c", "cpp", "c++"],
                priority: 100),
            registry.RegisterLanguage(new ClangLanguageTools("c", ClangProfiles.C, analyzer, flow)),
            registry.RegisterLanguage(new ClangLanguageTools("cpp", ClangProfiles.Cpp, analyzer, flow)),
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
