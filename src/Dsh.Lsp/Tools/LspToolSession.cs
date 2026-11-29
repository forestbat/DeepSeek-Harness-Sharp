using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Nodes;
using Dsh.Agent;
using Dsh.Lsp.Catalog;
using Dsh.Lsp.Protocol;
using Dsh.Lsp.Workspace;

namespace Dsh.Lsp.Tools;

/**
 * 一次插件装配内共享的工作区缓存。
 *
 * 十一个工具都按 (root, provider 版本) 复用同一个 LspWorkspace; provider 变化时整体重建,
 * 因为已建立的会话带着旧的 provider, 继续用会读到上一套 adapter 的结果。
 */
internal sealed class LspToolSession : IDisposable
{
    private readonly ConcurrentDictionary<string, LspWorkspace> _workspaces = new(StringComparer.OrdinalIgnoreCase);
    private readonly LspProviderRegistry? _providers;

    public LspToolSession(LspProviderRegistry? providers)
    {
        _providers = providers;
        if (providers is not null)
            providers.Changed += Reset;
    }

    public static string ResolvePath(JsonElement args, ToolRunContext exec, LspToolSession session)
    {
        var path = LspJson.String(args, "path") ?? throw new ArgumentException("path is required");
        var root = RootFor(args, exec);
        return Path.GetFullPath(Path.IsPathRooted(path) ? path : Path.Combine(root, path));
    }

    public static string LanguageOf(string path)
        => LanguageCatalog.FindByPath(path)?.Id ?? "unknown";

    /** 传给 workspace 的是目录: 会话按工作区根建立, 文件路径单独进 LSP 请求。 */
    public (LspWorkspace Workspace, string Root) Resolve(JsonElement args, ToolRunContext exec)
    {
        var root = RootFor(args, exec);
        // 缓存键带 provider 版本, 但工作区根必须是纯目录: 把键当根会让服务器的工作目录带 "|0" 后缀。
        var workspace = _workspaces.GetOrAdd(
            $"{root}|{_providers?.Version ?? 0}",
            _ =>
            {
                var snapshot = _providers?.Snapshot();
                return new LspWorkspace(
                    root,
                    syntaxTreeProvider: snapshot?.SyntaxTree,
                    structuredTypeProvider: snapshot?.StructuredType,
                    flowProvider: snapshot?.Flow,
                    declarationProvider: snapshot?.Declarations,
                    referenceProvider: snapshot?.References,
                    zoneProvider: snapshot?.Zone);
            });
        return (workspace, root);
    }

    public bool HasAdapter(string language)
        => _providers?.AdaptersFor(language).Count > 0;

    public JsonArray Adapters(string language)
    {
        var adapters = _providers?.AdaptersFor(language) ?? [];
        return new JsonArray(adapters.Select(adapter => (JsonNode?)adapter).ToArray());
    }

    public void Dispose()
    {
        if (_providers is not null)
            _providers.Changed -= Reset;
        Reset();
    }

    private static string RootFor(JsonElement args, ToolRunContext exec)
        => Path.GetFullPath(
            LspJson.String(args, "root")
            ?? exec.Agent?.Session.WorkingDirectory
            ?? Environment.CurrentDirectory);

    private void Reset()
    {
        foreach (var workspace in _workspaces.Values)
            workspace.DisposeAsync().AsTask().GetAwaiter().GetResult();
        _workspaces.Clear();
    }
}
