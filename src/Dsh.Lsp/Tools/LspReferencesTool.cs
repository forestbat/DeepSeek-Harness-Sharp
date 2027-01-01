using System.Text.Json;
using System.Text.Json.Nodes;
using Dsh.Lsp.Client;
using Dsh.Lsp.Model;
using Dsh.Lsp.Protocol;
using Dsh.Lsp.Workspace;

namespace Dsh.Lsp.Tools;

/**
 * T7 (I2/I9): 引用位置、引用种类与所属成员, 带分页。
 *
 * 空结果必须能区分"这个符号确实没有引用"与"这个坐标上根本没有符号":
 * 后者报错, 前者才返回 total: 0。
 */
internal static class LspReferencesTool
{
    public const string Name = "references";

    private const int DefaultLimit = 100;

    public static LspTool Definition(LspToolSession session)
        => new()
        {
            Name = Name,
            Description = "Return every reference to the symbol at one position with its reference kind and containing member, pageable through limit and cursor. "
                + LspToolSupport.CoordinateDescription
                + " A position that names no symbol is an error, never total 0. "
                + "This answers identifier references only: a string key such as a config name is not a symbol, so find its uses with a text search.",
            Parameters = LspToolSupport.Parameters(
                new JsonObject
                {
                    ["path"] = LspToolSupport.PathParameter(),
                    ["line"] = LspToolSupport.LineParameter(),
                    ["character"] = LspToolSupport.CharacterParameter(),
                    ["include_declaration"] = LspToolSupport.BooleanParameter("Include the declaration itself, default true.", true),
                    ["scope"] = LspToolSupport.StringParameter("document or workspace; defaults to workspace."),
                    ["wait_ms"] = LspToolSupport.WaitParameter(),
                    ["limit"] = LspToolSupport.NumberParameter($"Page size (default {DefaultLimit})."),
                    ["cursor"] = LspToolSupport.NumberParameter("Offset to continue from, as returned by next."),
                },
                "path",
                "line"),
            Execute = (args, call) => ExecuteAsync(args, call, session),
        };

    private static async Task<object?> ExecuteAsync(JsonElement args, LspToolCall call, LspToolSession session)
    {
        var path = call.Resolve(args, "path");
        var reference = LspToolSupport.ReadDocumentAsync(path, call, LspToolSession.LanguageOf(path));
        var position = LspToolSupport.Anchor(args, await reference.ConfigureAwait(false));
        var (workspace, _) = session.Resolve(args, call);
        var includeDeclaration = LspToolSupport.Bool(args, "include_declaration", true);
        var documentOnly = string.Equals(LspJson.String(args, "scope"), "document", StringComparison.OrdinalIgnoreCase);
        var snapshot = documentOnly
            ? await workspace.GetSnapshotAsync(path, null, call.Signal).ConfigureAwait(false)
            : await LspToolSupport.WaitForReadyAsync(workspace, path, args, call.Signal).ConfigureAwait(false);
        // 只在本文件里找高亮时不依赖索引, 服务器加载期间也不会不完整。
        var pending = documentOnly ? null : workspace.PendingWork(path);
        string? failure = null;
        LspLocation[] locations;
        try
        {
            locations = documentOnly
                ? (await workspace.GetHighlightsAsync(path, position, call.Signal).ConfigureAwait(false))
                    .Select(highlight => new LspLocation(snapshot.Document.Uri, highlight.Range))
                    .ToArray()
                : (await workspace.GetReferencesAsync(path, position, includeDeclaration, call.Signal).ConfigureAwait(false))
                    .ToArray();
        }
        catch (Exception error) when (error is LspResponseException or LspRequestTimeoutException or IOException)
        {
            // 服务器声明了 references 却对这一点答不出 (gopls 对非标识符位置如此), 如实记下失败原因。
            failure = error.Message;
            locations = [];
        }

        var limit = Math.Max(1, LspToolSupport.Int(args, "limit", DefaultLimit));
        var cursor = Math.Max(0, LspToolSupport.Int(args, "cursor", 0));
        // 声明本身必定在这份结果里 (workspace 的 includeDeclaration 与 document 的高亮都是如此):
        // 空结果只可能是"这个坐标上没有符号", 不是"这个符号没有引用"。
        if ((documentOnly || includeDeclaration) && locations.Length == 0 && pending is null && failure is null)
        {
            throw new ArgumentException(
                $"{Name}: no symbol is visible at line {position.Line + 1} character {position.Character + 1} "
                + $"(\"{LspToolSupport.LineText(snapshot.Document, position.Line).Trim()}\"), so nothing can be said about its references. "
                + "Pass the 1-based column inside the identifier.");
        }

        var (page, more) = LspToolSupport.Page(locations, limit, cursor);
        return new JsonObject
        {
            ["document"] = LspOutlineTool.Document(snapshot),
            ["position"] = LspToolSupport.Position(position),
            ["metadata"] = LspToolSupport.Metadata(
                documentOnly ? "lsp:documentHighlight" : "lsp:references",
                pending,
                more,
                failure),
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
