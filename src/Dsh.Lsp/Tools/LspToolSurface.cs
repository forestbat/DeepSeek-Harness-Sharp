using Dsh.Lsp.Toolchain;

namespace Dsh.Lsp.Tools;

/**
 * 工具面: 按信息类型划分的一组工具, 由 MCP 端点暴露。
 *
 * refactor 是唯一的写路径, 默认预览; 其余工具只读。
 *
 * 语言专属工具族来自已注册的 adapter, 而 adapter 既可能在装配前就位(探针直接加载),
 * 也可能由各自的插件稍后注册(例如 @deepseek-ai/dsh-lsp-csharp)。
 * 所以这里不缓存语言族: 每次列清单/查找都读当前注册表, 后到的 adapter 立刻可见。
 */
public sealed class LspToolSurface : IDisposable
{
    private readonly LspToolSession _session;
    private readonly LspProviderRegistry _providers;
    private readonly IReadOnlyList<LspTool> _core;

    public LspToolSurface(LspProviderRegistry providers, LspLimits? limits = null)
    {
        _providers = providers;
        _session = new LspToolSession(providers, limits);
        var core = new List<LspTool>
        {
            LspCapabilitiesTool.Definition(_session),
            LspOutlineTool.Definition(_session),
            LspNodeTool.Definition(_session),
            LspSyntaxTool.Definition(_session),
            LspSymbolTool.Definition(_session),
            LspTypesTool.Definition(_session),
            LspReferencesTool.Definition(_session),
            LspHierarchyTool.Definition(_session),
            LspDiagnosticsTool.Definition(_session),
            LspSearchTool.Definition(_session),
            LspRefactorTool.Definition(_session),
        };
        // Rust 的语义只存在于活动会话里 (rust-analyzer 的自定义请求), 所以这两件由会话自己出。
        if (RustToolchain.Available())
            core.AddRange(RustToolchain.Create(_session));
        _core = core;
        _session.ToolNames = () => [.. _core.Select(tool => tool.Name), .. _providers.LanguageTools.Select(tool => tool.Name)];
    }

    public IReadOnlyList<LspTool> Tools => [.. _core, .. _providers.LanguageTools];

    public LspTool? Find(string name)
        => Tools.FirstOrDefault(tool => string.Equals(tool.Name, name, StringComparison.Ordinal));

    /** 端点起来后预热工作区里出现的语言: 首个请求的会话冷启动成本在这里提前付掉。 */
    public void StartWarmup(string root) => _session.StartWarmup(root);

    public void Dispose() => _session.Dispose();
}
