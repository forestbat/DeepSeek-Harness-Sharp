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
    /** C 档 adapter 按此顺序加载; 先注册的 B 档 profile 被同语言的 C 档替换。 */
    private static readonly string[] CompilerAdapters =
    [
        "Dsh.Lsp.Python.dll",
        "Dsh.Lsp.TypeScript.dll",
        "Dsh.Lsp.Go.dll",
        "Dsh.Lsp.Java.dll",
        "Dsh.Lsp.Clang.dll",
        "Dsh.Lsp.PowerShell.dll",
    ];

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
        var rustProfile = RustToolchain.Available()
            ? new NoopDisposable()
            : registry.RegisterLanguage(new LspLanguageTools(LspLanguageProfiles.Rust, null, treeSitter));
        var languageRegistrations = new List<IDisposable>
        {
            // B 档: 没有 C 档 adapter 时这些 profile 负责出该语言专属的工具。
            registry.RegisterLanguage(new LspLanguageTools(LspLanguageProfiles.Java, null, treeSitter)),
            registry.RegisterLanguage(new LspLanguageTools(LspLanguageProfiles.TypeScript, null, treeSitter)),
            // Rust 有 rust-analyzer 时由 LspToolSet 注册 C 档工具, 这一档就不必出现。
            rustProfile,
            registry.RegisterLanguage(new LspLanguageTools(LspLanguageProfiles.Kotlin, null, treeSitter)),
            registry.RegisterLanguage(new LspLanguageTools(LspLanguageProfiles.Swift, null, treeSitter)),
            // 数据语言没有类型系统: 它们要的是该语言真实成立的结构视图。
            registry.RegisterLanguage(new JsonLanguageTools()),
            registry.RegisterLanguage(new XmlLanguageTools()),
            registry.RegisterLanguage(new YamlLanguageTools()),
            registry.RegisterLanguage(new HtmlLanguageTools()),
            registry.RegisterLanguage(new CssLanguageTools()),
            registry.RegisterLanguage(new MarkdownLanguageTools()),
            registry.RegisterLanguage(new SqlLanguageTools()),
            registry.RegisterLanguage(new ShellLanguageTools()),
        };
        var roslynRegistration = RoslynProbe.TryLoad(ctx, out _);
        var adapterRegistrations = CompilerAdapters
            .Select(adapter => CompilerAdapterProbe.TryLoad(ctx, adapter, out _))
            .Where(registration => registration is not null)
            .Select(registration => registration!)
            .ToArray();
        return new Registration(
            ctx.Provide(LspServer.ServiceName, new LspServer()),
            LspToolSet.Register(ctx, registry),
            providerRegistration,
            languageRegistrations,
            roslynRegistration,
            adapterRegistrations);
    }

    private sealed class NoopDisposable : IDisposable
    {
        public void Dispose()
        {
        }
    }

    private sealed class Registration(
        EffectHandle server,
        IDisposable tools,
        IDisposable? providers,
        IReadOnlyList<IDisposable> languages,
        IDisposable? roslyn,
        IReadOnlyList<IDisposable> adapters) : IDisposable
    {
        public void Dispose()
        {
            foreach (var adapter in adapters)
                adapter.Dispose();
            roslyn?.Dispose();
            foreach (var language in languages)
                language.Dispose();
            providers?.Dispose();
            tools.Dispose();
            server.Dispose();
        }
    }
}
