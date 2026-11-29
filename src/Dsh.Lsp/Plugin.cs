using Dsh.Plugins;
using Dsh.Runtime;
using Dsh.Lsp.Analysis;
using Dsh.Lsp.Language;
using Dsh.Lsp.Tools;
using Dsh.Lsp.TreeSitter;

[assembly: DshPlugin("@deepseek-ai/dsh-lsp")]

namespace Dsh.Lsp;

/** LSP 是能力, 不是入口: 提供 stdio 服务, 有工具运行时时再注册 lsp_* 工具。 */
public sealed class Plugin : IDshPlugin
{
    public string[] Inject => [];

    public IDisposable Apply(Context ctx, object? config)
    {
        var registry = ctx.Get<LspProviderRegistry>(LspProviderRegistry.ServiceName, false)
            ?? new LspProviderRegistry(ctx);
        var treeSitter = TreeSitterConfig.CreateProvider(config);
        var providerRegistration = registry.Register(
            "tree-sitter",
            syntaxTree: treeSitter,
            zone: new LanguageZoneProvider());
        var languageRegistrations = new List<IDisposable>
        {
            // 这三门语言没有内置编译器: 工具只给服务器文本与树, 并标注 derived=evidence。
            registry.RegisterLanguage(new LspLanguageTools(LspLanguageProfiles.Java, null, treeSitter)),
            registry.RegisterLanguage(new LspLanguageTools(LspLanguageProfiles.TypeScript, null, treeSitter)),
            registry.RegisterLanguage(new LspLanguageTools(LspLanguageProfiles.Rust, null, treeSitter)),
        };
        var roslynRegistration = RoslynProbe.TryLoad(ctx, out _);
        var pythonRegistration = CompilerAdapterProbe.TryLoad(ctx, "Dsh.Lsp.Python.dll", out _);
        return new Registration(
            ctx.Provide(LspServer.ServiceName, new LspServer()),
            LspToolSet.Register(ctx, registry),
            providerRegistration,
            languageRegistrations,
            roslynRegistration,
            pythonRegistration);
    }

    private sealed class Registration(
        EffectHandle server,
        IDisposable tools,
        IDisposable? providers,
        IReadOnlyList<IDisposable> languages,
        IDisposable? roslyn,
        IDisposable? python) : IDisposable
    {
        public void Dispose()
        {
            roslyn?.Dispose();
            python?.Dispose();
            foreach (var language in languages)
                language.Dispose();
            providers?.Dispose();
            tools.Dispose();
            server.Dispose();
        }
    }
}
