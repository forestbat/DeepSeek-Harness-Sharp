using Dsh.Lsp.Language;
using Dsh.Lsp.Toolchain;
using Dsh.Plugins;
using Dsh.Runtime;

[assembly: DshPlugin("@deepseek-ai/dsh-lsp-swift")]

namespace Dsh.Lsp.Swift;

/**
 * Swift 的编译期 adapter: 语义来自 swiftc 自己的 -dump-ast。
 *
 * swiftc 或平台 SDK 缺席时不注册任何语义 provider, 该语言的专属工具由 Dsh.Lsp 的服务器档 profile 提供。
 */
public sealed class Plugin : IDshPlugin
{
    public string[] Inject => [LspProviderRegistry.ServiceName];

    public IDisposable Apply(Context ctx, object? config)
    {
        var registry = ctx.Get<LspProviderRegistry>(LspProviderRegistry.ServiceName)
            ?? throw new InvalidOperationException("lspProviders is required for the Swift LSP adapter");
        var analyzer = new SwiftAnalyzer(SwiftOptions.Resolve(config));
        var toolchain = registry.Describe(
            ToolchainDescriptor.For("swiftc-ast", ["swift"], analyzer.Install(), analyzer.Unavailable()));
        if (!analyzer.IsAvailable)
            return new Registration([toolchain]);

        return new Registration(
        [
            toolchain,
            registry.Register(
                "swiftc-ast",
                structuredType: new SwiftTypeProvider(analyzer),
                declarations: new SwiftDeclarationProvider(analyzer),
                references: new SwiftReferenceProvider(analyzer),
                languageIds: ["swift"],
                priority: 100),
            registry.RegisterLanguage(new SwiftLanguageTools(LspLanguageProfiles.Swift, analyzer)),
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
