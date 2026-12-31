using System.Text.Json;
using System.Text.Json.Nodes;
using Dsh.Lsp.Catalog;
using Dsh.Lsp.Model;
using Dsh.Lsp.Protocol;
using Dsh.Lsp.Workspace;

namespace Dsh.Lsp.Tools;

/**
 * T10 (I3 全局): 跨文件按名字找符号, 带容器与所在索引来源。
 *
 * 锚点是语言, 不是文件: workspace/symbol 只需要一个已初始化的会话。
 * path 用于确定语言与回报文档信息, 传目录时按工作区根处理。
 */
internal static class LspSearchTool
{
    public const string Name = "search";

    private const int DefaultLimit = 50;

    public static LspTool Definition(LspToolSession session)
        => new()
        {
            Name = Name,
            Description = "Search symbols across the workspace by name: returns name, kind, container, location and which index answered. "
                + "Pass language to search a whole language without anchoring on a file. "
                + LspToolSupport.CoordinateDescription,
            Parameters = LspToolSupport.Parameters(
                new JsonObject
                {
                    ["path"] = LspToolSupport.StringParameter(
                        "Anchor file, or a directory to treat as workspace root. Omit when passing language."),
                    ["language"] = LspToolSupport.StringParameter("Language id to search, such as csharp or typescript."),
                    ["query"] = LspToolSupport.StringParameter("Name fragment to search for."),
                    ["kinds"] = LspToolSupport.StringArrayParameter("Only return these symbol kinds."),
                    ["scope"] = LspToolSupport.StringParameter("workspace or stubs; defaults to workspace."),
                    ["expand"] = LspToolSupport.StringParameter("Stub name to expand into its symbol graph."),
                    ["index_path"] = LspToolSupport.StringParameter("Write the workspace index to this path after searching."),
                    ["wait_ms"] = LspToolSupport.WaitParameter(),
                    ["limit"] = LspToolSupport.NumberParameter($"Page size (default {DefaultLimit})."),
                    ["cursor"] = LspToolSupport.NumberParameter("Offset to continue from, as returned by next."),
                },
                "query"),
            Execute = (args, call) => ExecuteAsync(args, call, session),
        };

    private static async Task<object?> ExecuteAsync(JsonElement args, LspToolCall call, LspToolSession session)
    {
        var query = LspJson.String(args, "query") ?? throw new ArgumentException("query is required");
        var (path, language) = Anchor(args, call);
        session.Promote(language);
        var (workspace, root) = session.Resolve(args, call);
        var kinds = LspToolSupport.Strings(args, "kinds");
        var limit = Math.Max(1, LspToolSupport.Int(args, "limit", DefaultLimit));
        var cursor = Math.Max(0, LspToolSupport.Int(args, "cursor", 0));
        var stubsOnly = string.Equals(LspJson.String(args, "scope"), "stubs", StringComparison.OrdinalIgnoreCase);
        DocumentSnapshot? snapshot = path is null
            ? null
            : await workspace.GetSnapshotAsync(path, null, call.Signal).ConfigureAwait(false);
        // 只给 language 时也打开一份该语言的源文件: 服务器要先看见工作区, workspace/symbol 才有东西可答。
        if (path is null && !stubsOnly && LspLanguageDiscovery.FirstSourceFile(root, language) is { } anchor)
            await workspace.GetSnapshotAsync(anchor, null, call.Signal).ConfigureAwait(false);
        var matches = await MatchesAsync(workspace, args, call, language, query, stubsOnly).ConfigureAwait(false);
        // 服务器还在加载时先答一份空结果: 给了预算就等加载结束再重问, 不把空结果当成答案。
        var waitMs = Math.Max(0, LspToolSupport.Int(args, "wait_ms", 0));
        if (!stubsOnly && waitMs > 0)
        {
            var deadline = Environment.TickCount64 + waitMs;
            while (workspace.PendingWorkFor(language) is not null && Environment.TickCount64 < deadline)
            {
                await workspace.WaitForLanguagePendingAsync(language, LspToolSupport.Remaining(deadline), call.Signal)
                    .ConfigureAwait(false);
                matches = await MatchesAsync(workspace, args, call, language, query, stubsOnly).ConfigureAwait(false);
            }
        }

        var filtered = matches
            .Where(hit => kinds.Count == 0 || kinds.Contains(hit.Kind))
            .ToArray();
        var (page, more) = LspToolSupport.Page(filtered, limit, cursor);
        if (LspJson.String(args, "index_path") is { Length: > 0 } indexPath)
            await workspace.SaveIndexAsync(indexPath, call.Signal).ConfigureAwait(false);
        var pending = workspace.PendingWorkFor(language);
        return new JsonObject
        {
            ["document"] = snapshot is null ? null : LspOutlineTool.Document(snapshot),
            ["languageId"] = language,
            ["metadata"] = LspToolSupport.Metadata(stubsOnly ? "stubIndex" : "workspace/symbol", pending, more),
            ["scope"] = stubsOnly ? "stubs" : "workspace",
            ["derived"] = stubsOnly ? LspToolSupport.Derived("heuristic") : null,
            ["symbols"] = new JsonArray(page.Select((hit, index) => (JsonNode?)new JsonObject
            {
                ["index"] = cursor + index,
                ["name"] = hit.Name,
                ["kind"] = hit.Kind,
                ["container"] = hit.Container,
                ["uri"] = hit.Uri,
                ["range"] = LspToolSupport.Range(hit.Range),
                ["source"] = hit.Source,
            }).ToArray()),
            ["total"] = filtered.Length,
            ["more"] = more,
            ["next"] = more ? cursor + page.Count : null,
            ["expanded"] = await ExpandAsync(workspace, args, call).ConfigureAwait(false),
        };
    }

    /**
     * 锚点: 显式 language 优先, 其次由 path 的扩展名推断。
     *
     * 都没给时按工作区根探测: 调用方多半就在这个工作区里, 让调用方每次传 language 是重复劳动。
     * 传目录时把它当工作区根, 要求同时给 language: 目录本身没有语言。
     */
    private static (string? Path, string Language) Anchor(JsonElement args, LspToolCall call)
    {
        var requested = LspJson.String(args, "language");
        if (call.ResolveOptional(args, "path") is not { } fullPath)
        {
            if (requested is not null)
                return (null, requested);
            return LspLanguageDiscovery.Candidates(call.Root(args)).FirstOrDefault() is { } detected
                ? (null, detected)
                : throw new ArgumentException(
                    "pass path or language to pick the language to search: no source file under the workspace root names one. "
                    + "Example: {\"query\":\"SaveProjectionAsync\",\"language\":\"csharp\"}");
        }

        if (Directory.Exists(fullPath))
            return (null, requested ?? throw new ArgumentException(
                $"'{fullPath}' is a directory; pass language to search it as a workspace root"));

        return (fullPath, LanguageCatalog.FindByPath(fullPath)?.Id
            ?? requested
            ?? throw new NotSupportedException($"no language profile for '{fullPath}'; pass language to pick one"));
    }

    private static async Task<SearchHit[]> MatchesAsync(
        LspWorkspace workspace,
        JsonElement args,
        LspToolCall call,
        string language,
        string query,
        bool stubsOnly)
        => stubsOnly
            ? workspace.FindStubs(query)
                .Select(stub => new SearchHit(stub.Name, stub.Kind, null, stub.Uri, stub.Range, "stubIndex"))
                .ToArray()
            : (await workspace.GetWorkspaceSymbolsAsync(language, query, call.Signal).ConfigureAwait(false))
                .Select(symbol => new SearchHit(
                    symbol.Name,
                    symbol.Kind,
                    symbol.ContainerName,
                    symbol.Uri,
                    symbol.Range,
                    "workspace/symbol"))
                .ToArray();

    /** expand 给出 stub 名称时, 把那一条桩展开成完整的符号图。 */
    private static async Task<JsonObject?> ExpandAsync(
        LspWorkspace workspace,
        JsonElement args,
        LspToolCall call)
    {
        var name = LspJson.String(args, "expand");
        if (string.IsNullOrWhiteSpace(name))
            return null;
        var stub = workspace.FindStubs(name)
            .FirstOrDefault(candidate => candidate.Name.Equals(name, StringComparison.Ordinal));
        if (stub is null)
            return null;
        var graph = await workspace.ExpandStubAsync(stub, call.Signal).ConfigureAwait(false);
        return new JsonObject
        {
            ["stub"] = stub.Id,
            ["symbols"] = new JsonArray(graph.Nodes.Select(node => (JsonNode?)new JsonObject
            {
                ["id"] = node.Id,
                ["name"] = node.Name,
                ["kind"] = node.Kind,
                ["range"] = LspToolSupport.Range(node.Range),
            }).ToArray()),
            ["edges"] = new JsonArray(graph.Edges.Select(edge => (JsonNode?)new JsonObject
            {
                ["from"] = edge.FromId,
                ["kind"] = edge.Kind.ToString(),
                ["uri"] = edge.Target.Uri,
                ["range"] = LspToolSupport.Range(edge.Target.Range),
            }).ToArray()),
        };
    }

    private sealed record SearchHit(
        string Name,
        string Kind,
        string? Container,
        string Uri,
        LspRange Range,
        string Source);
}
