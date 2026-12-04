using System.Text.Json;
using System.Text.Json.Nodes;
using Dsh.Agent;
using Dsh.Lsp.Protocol;
using Dsh.Lsp.Workspace;

namespace Dsh.Lsp.Tools;

/** T10 (I3 全局): 跨文件按名字找符号, 带容器与所在索引来源。 */
internal static class LspSearchTool
{
    public const string Name = "lsp_search";

    private const int DefaultLimit = 50;

    public static ToolDefinition Definition(LspToolSession session)
        => new()
        {
            Name = Name,
            Description = "Search symbols across the workspace by name: returns name, kind, container, location and which index answered.",
            Parameters = LspToolSupport.Parameters(
                new JsonObject
                {
                    ["path"] = LspToolSupport.PathParameter(),
                    ["query"] = LspToolSupport.StringParameter("Name fragment to search for."),
                    ["kinds"] = LspToolSupport.StringArrayParameter("Only return these symbol kinds."),
                    ["scope"] = LspToolSupport.StringParameter("workspace or stubs; defaults to workspace."),
                    ["expand"] = LspToolSupport.StringParameter("Stub name to expand into its symbol graph."),
                    ["index_path"] = LspToolSupport.StringParameter("Write the workspace index to this path after searching."),
                    ["limit"] = LspToolSupport.NumberParameter($"Page size (default {DefaultLimit})."),
                    ["cursor"] = LspToolSupport.NumberParameter("Offset to continue from, as returned by next."),
                },
                "path", "query"),
            Output = LspToolSupport.Output(),
            Execute = (args, exec) => ExecuteAsync(args, exec, session),
            IsConcurrencySafe = _ => true,
            TimeoutMs = LspToolSupport.DefaultTimeoutMs,
            Disclosure = new ToolDisclosure(
                LspToolSupport.GraphGroup,
                "Search symbols across the workspace."),
        };

    private static async Task<object?> ExecuteAsync(JsonElement args, ToolRunContext exec, LspToolSession session)
    {
        var path = LspToolSession.ResolvePath(args, exec, session);
        var (workspace, _) = session.Resolve(args, exec);
        var query = LspJson.String(args, "query") ?? throw new ArgumentException("query is required");
        var kinds = LspToolSupport.Strings(args, "kinds");
        var limit = Math.Max(1, LspToolSupport.Int(args, "limit", DefaultLimit));
        var cursor = Math.Max(0, LspToolSupport.Int(args, "cursor", 0));
        var stubsOnly = string.Equals(LspJson.String(args, "scope"), "stubs", StringComparison.OrdinalIgnoreCase);
        var snapshot = await workspace.GetSnapshotAsync(path, null, exec.Signal).ConfigureAwait(false);
        var pending = workspace.PendingWork(path);
        var symbols = stubsOnly
            ? []
            : (await workspace.GetWorkspaceSymbolsAsync(
                    LspToolSession.LanguageOf(path),
                    query,
                    exec.Signal).ConfigureAwait(false))
                .ToArray();
        var matches = stubsOnly
            ? workspace.FindStubs(query)
                .Select(stub => new SearchHit(stub.Name, stub.Kind, null, stub.Uri, stub.Range, "stubIndex"))
                .ToArray()
            : symbols
                .Select(symbol => new SearchHit(
                    symbol.Name,
                    symbol.Kind,
                    symbol.ContainerName,
                    symbol.Uri,
                    symbol.Range,
                    "workspace/symbol"))
                .ToArray();
        var filtered = matches
            .Where(hit => kinds.Count == 0 || kinds.Contains(hit.Kind))
            .ToArray();
        var (page, more) = LspToolSupport.Page(filtered, limit, cursor);
        if (LspJson.String(args, "index_path") is { Length: > 0 } indexPath)
            await workspace.SaveIndexAsync(indexPath, exec.Signal).ConfigureAwait(false);
        return new JsonObject
        {
            ["document"] = LspOutlineTool.Document(snapshot),
            ["metadata"] = LspToolSupport.Metadata(
                stubsOnly ? "stubIndex" : "workspace/symbol",
                pending is not null || more,
                pending ?? (more ? "result paginated by limit" : null)),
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
            ["expanded"] = await ExpandAsync(workspace, args, exec).ConfigureAwait(false),
        };
    }

    /** expand 给出 stub 名称时, 把那一条桩展开成完整的符号图。 */
    private static async Task<JsonObject?> ExpandAsync(
        LspWorkspace workspace,
        JsonElement args,
        ToolRunContext exec)
    {
        var name = LspJson.String(args, "expand");
        if (string.IsNullOrWhiteSpace(name))
            return null;
        var stub = workspace.FindStubs(name)
            .FirstOrDefault(candidate => candidate.Name.Equals(name, StringComparison.Ordinal));
        if (stub is null)
            return null;
        var graph = await workspace.ExpandStubAsync(stub, exec.Signal).ConfigureAwait(false);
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
