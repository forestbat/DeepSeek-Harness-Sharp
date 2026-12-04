using System.Text.Json;
using System.Text.Json.Nodes;
using Dsh.Agent;
using Dsh.Lsp.Model;

namespace Dsh.Lsp.Tools;

/** T2 (I1): 文件结构树。 */
internal static class LspOutlineTool
{
    public const string Name = "lsp_outline";

    private const int DefaultDepth = 0;
    private const int UnlimitedDepth = 0;

    public static ToolDefinition Definition(LspToolSession session)
        => new()
        {
            Name = Name,
            Description = "Return the structure tree of one file: node kinds, ranges, selection ranges, details and tags, with the source each level came from.",
            Parameters = LspToolSupport.Parameters(
                new JsonObject
                {
                    ["path"] = LspToolSupport.PathParameter(),
                    ["depth"] = LspToolSupport.NumberParameter($"Nesting levels to return; {DefaultDepth} means all."),
                    ["kinds"] = LspToolSupport.StringArrayParameter("Only return these symbol kinds, such as class, method, property."),
                    ["include_trivia"] = LspToolSupport.BooleanParameter("Include comments and other extra nodes from the parser CST."),
                },
                "path"),
            Output = LspToolSupport.Output(),
            Execute = (args, exec) => ExecuteAsync(args, exec, session),
            IsConcurrencySafe = _ => true,
            TimeoutMs = LspToolSupport.DefaultTimeoutMs,
            Disclosure = new ToolDisclosure(
                LspToolSupport.StructureGroup,
                "Return the structure tree of one file."),
        };

    private static async Task<object?> ExecuteAsync(JsonElement args, ToolRunContext exec, LspToolSession session)
    {
        var path = LspToolSession.ResolvePath(args, exec, session);
        var (workspace, _) = session.Resolve(args, exec);
        var snapshot = await workspace.GetSnapshotAsync(path, null, exec.Signal).ConfigureAwait(false);
        var includeTrivia = LspToolSupport.Bool(args, "include_trivia");
        var kinds = LspToolSupport.Strings(args, "kinds");
        var depth = LspToolSupport.Int(args, "depth", DefaultDepth);
        var cst = includeTrivia ? await workspace.GetCstAsync(path, null, exec.Signal).ConfigureAwait(false) : null;
        return new JsonObject
        {
            ["document"] = Document(snapshot),
            ["metadata"] = LspToolSupport.Metadata(
                snapshot.Syntax.SourceKind,
                snapshot.Syntax.IsPartial,
                snapshot.Syntax.IsPartial ? "the parser could not cover the whole file" : null),
            ["roots"] = Nodes(snapshot.Syntax.Roots, kinds, depth),
            ["foldingRanges"] = FoldingRanges(snapshot.Syntax.FoldingRanges),
            ["trivia"] = cst is null ? null : Trivia(cst),
        };
    }

    internal static JsonObject Document(DocumentSnapshot snapshot)
        => new()
        {
            ["uri"] = snapshot.Document.Uri,
            ["version"] = snapshot.Document.Version,
            ["languageId"] = snapshot.Document.LanguageId,
        };

    /** depth 每下一层减一, 减到 1 就停; 0 表示不限。 */
    internal static JsonArray Nodes(IReadOnlyList<SyntaxNode> nodes, HashSet<string> kinds, int depth)
        => new(nodes
            .Where(node => kinds.Count == 0 || kinds.Contains(node.Kind))
            .Select(node => (JsonNode?)Node(node, kinds, depth))
            .ToArray());

    internal static JsonObject Node(SyntaxNode node, HashSet<string> kinds, int depth)
        => new()
        {
            ["id"] = node.Id,
            ["name"] = node.Name,
            ["kind"] = node.Kind,
            ["detail"] = node.Detail,
            ["role"] = node.Role,
            ["isError"] = node.IsError,
            ["tags"] = node.Tags.Count == 0 ? null : new JsonArray(node.Tags.Select(tag => (JsonNode?)tag).ToArray()),
            ["range"] = LspToolSupport.Range(node.Range),
            ["selectionRange"] = LspToolSupport.Range(node.SelectionRange),
            ["version"] = node.DocumentVersion,
            ["source"] = node.Provenance,
            ["children"] = depth == 0 || depth > 1
                ? Nodes(node.Children, kinds, depth == UnlimitedDepth ? UnlimitedDepth : depth - 1)
                : null,
        };

    private static JsonArray FoldingRanges(IReadOnlyList<FoldingRange> ranges)
        => new(ranges.Select(range => (JsonNode?)new JsonObject
        {
            ["startLine"] = range.StartLine,
            ["startCharacter"] = range.StartCharacter,
            ["endLine"] = range.EndLine,
            ["endCharacter"] = range.EndCharacter,
            ["kind"] = range.Kind,
        }).ToArray());

    private static JsonArray Trivia(SyntaxSnapshot cst)
        => new(cst.TriviaNodes.Select(node => (JsonNode?)new JsonObject
        {
            ["type"] = node.Type,
            ["range"] = LspToolSupport.Range(node.Range),
        }).ToArray());
}
