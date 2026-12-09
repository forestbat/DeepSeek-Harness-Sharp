using Dsh.Lsp.Analysis;
using Dsh.Lsp.Language;
using Dsh.Lsp.Tools;
using Dsh.Lsp.TreeSitter;
using Dsh.Lsp.Toolchain;
using Dsh.Runtime;

namespace Dsh.Lsp;

/**
 * LSP 能力的装配: provider 注册表、语言工具族、rust 工具链与 LSP 服务本身。
 *
 * 各语言的 adapter 不在这里加载: 它们是各自的插件包(@deepseek-ai/dsh-lsp-*),
 * 靠 Inject 声明依赖 lspProviders, 由调度器排在注册表就位之后激活。
 */
public static class LspCapability
{
    /** 插件包名: MCP 端点的监听地址也写在这个包名下(mcp_host / mcp_port / mcp_enabled)。 */
    public const string PackageName = "@deepseek-ai/dsh-lsp";

    public static LspAssembly Create(Context ctx, object? config)
    {
        var registry = ctx.Get<LspProviderRegistry>(LspProviderRegistry.ServiceName, false)
            ?? new LspProviderRegistry(ctx);
        var treeSitter = TreeSitterConfig.CreateProvider(config);
        var providerRegistration = registry.Register(
            "tree-sitter",
            syntaxTree: treeSitter,
            zone: new LanguageZoneProvider());
        var rust = RustToolchain.Install();
        var rustProfile = rust is not null
            ? registry.Describe(ToolchainDescriptor.For("rust-analyzer", ["rust"], rust, null))
            : registry.RegisterLanguage(new LspLanguageTools(LspLanguageProfiles.Rust, null, treeSitter));
        var languageRegistrations = new List<IDisposable>
        {
            // 没有本地分析器时, 这些 profile 负责出该语言专属的工具。
            registry.RegisterLanguage(new LspLanguageTools(LspLanguageProfiles.Java, null, treeSitter)),
            registry.RegisterLanguage(new LspLanguageTools(LspLanguageProfiles.TypeScript, null, treeSitter)),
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
        return new LspAssembly(
            registry,
            new Registration(
                ctx.Provide(LspServer.ServiceName, new LspServer()),
                providerRegistration,
                languageRegistrations));
    }

    /**
     * 装配结果: 注册表 + 能力的释放句柄。
     *
     * 调用方要的注册表就是这个实例, 不经 ctx 的名字查找: 名字查找在插件装配期会受"提供方尚未 Active"影响,
     * 把插件自己刚建好的注册表判成取不到。
     */
    public sealed record LspAssembly(LspProviderRegistry Providers, IDisposable Effects) : IDisposable
    {
        public void Dispose() => Effects.Dispose();
    }

    private sealed class Registration(
        EffectHandle server,
        IDisposable? providers,
        IReadOnlyList<IDisposable> languages) : IDisposable
    {
        public void Dispose()
        {
            foreach (var language in languages)
                language.Dispose();
            providers?.Dispose();
            server.Dispose();
        }
    }
}
