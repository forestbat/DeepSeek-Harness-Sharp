using System.Text.Json;
using System.Text.Json.Nodes;
using Dsh.Agent;
using Dsh.Lsp.Model;
using Dsh.Lsp.Protocol;
using Dsh.Lsp.Workspace;

namespace Dsh.Lsp.Tools;

/** T7 (I2/I9): 引用位置、引用种类与所属成员, 带分页。 */
internal static class LspReferencesTool
{
    public const string Name = "lsp_references";

    private const int DefaultLimit = 100;

    public static ToolDefinition Definition(LspToolSession session)
        => new()
        {
            Name = Name,
            Description = "Return every reference to the symbol at one position with its reference kind and containing member, pageable through limit and cursor.",
            Parameters = LspToolSupport.Parameters(
                new JsonObject
                {
                    ["path"] = LspToolSupport.PathParameter(),
                    ["line"] = LspToolSupport.LineParameter(),
                    ["character"] = LspToolSupport.CharacterParameter(),
                    ["include_declaration"] = LspToolSupport.BooleanParameter("Include the declaration itself, default true.", true),
                    ["scope"] = LspToolSupport.StringParameter("document or workspace; defaults to workspace."),
                    ["limit"] = LspToolSupport.NumberParameter($"Page size (default {DefaultLimit})."),
                    ["cursor"] = LspToolSupport.NumberParameter("Offset to continue from, as returned by next."),
                },
                "path"),
            Output = LspToolSupport.Output(),
            Execute = (args, exec) => ExecuteAsync(args, exec, session),
            IsConcurrencySafe = _ => true,
            TimeoutMs = LspToolSupport.DefaultTimeoutMs,
            Disclosure = new ToolDisclosure(
                LspToolSupport.GraphGroup,
                "Return references to the symbol at one position."),
        };

    private static async Task<object?> ExecuteAsync(JsonElement args, ToolRunContext exec, LspToolSession session)
    {
        var path = LspToolSession.ResolvePath(args, exec, session);
        var (workspace, _) = session.Resolve(args, exec);
        var position = LspToolSupport.Position(args);
        var snapshot = await workspace.GetSnapshotAsync(path, null, exec.Signal).ConfigureAwait(false);
        var includeDeclaration = LspToolSupport.Bool(args, "include_declaration", true);
        var documentOnly = string.Equals(LspJson.String(args, "scope"), "document", StringComparison.OrdinalIgnoreCase);
        // 只在本文件里找高亮时不依赖索引, 服务器加载期间也不会不完整。
        var pending = documentOnly ? null : workspace.PendingWork(path);
        string? failure = null;
        LspLocation[] locations;
        try
        {
            locations = documentOnly
                ? (await workspace.GetHighlightsAsync(path, position, exec.Signal).ConfigureAwait(false))
                    .Select(highlight => new LspLocation(snapshot.Document.Uri, highlight.Range))
                    .ToArray()
                : (await workspace.GetReferencesAsync(path, position, includeDeclaration, exec.Signal).ConfigureAwait(false))
                    .ToArray();
        }
        catch (Exception error) when (error is LspResponseException or LspRequestTimeoutException or IOException)
        {
            // 服务器声明了 references 却对这一点答不出 (gopls 对非标识符位置如此), 如实报没有引用。
            failure = error.Message;
            locations = [];
        }
        var limit = Math.Max(1, LspToolSupport.Int(args, "limit", DefaultLimit));
        var cursor = Math.Max(0, LspToolSupport.Int(args, "cursor", 0));
        var (page, more) = LspToolSupport.Page(locations, limit, cursor);
        return new JsonObject
        {
            ["document"] = LspOutlineTool.Document(snapshot),
            ["metadata"] = LspToolSupport.Metadata(
                documentOnly ? "lsp:documentHighlight" : "lsp:references",
                pending is not null || more || failure is not null,
                pending ?? failure ?? (more ? "result paginated by limit" : null)),
            ["scope"] = documentOnly ? "document" : "workspace",
            ["derived"] = documentOnly ? LspToolSupport.Derived("evidence") : null,
            ["references"] = new JsonArray(page.Select((location, index) => (JsonNode?)new JsonObject
            {
                ["uri"] = location.Uri,
                ["range"] = LspToolSupport.Range(location.Range),
                ["index"] = cursor + index,
                ["kind"] = documentOnly ? "highlight" : "reference",
                ["member"] = Member(snapshot.Syntax, location),
            }).ToArray()),
            ["total"] = locations.Length,
            ["more"] = more,
            ["next"] = more ? cursor + page.Count : null,
        };
    }

    /** 引用所属成员: 用同一文件的 documentSymbol 树回答"这一处在哪个成员里"。 */
    private static string? Member(SyntaxSnapshot syntax, LspLocation location)
    {
        if (!string.Equals(syntax.Uri, location.Uri, StringComparison.OrdinalIgnoreCase))
            return null;
        return syntax.Nodes
            .Where(node => node.Range.Contains(location.Range))
            .OrderBy(node => node.Range.Span)
            .Select(node => node.Name)
            .FirstOrDefault();
    }
}
