using System.Text.Json;
using System.Text.Json.Nodes;
using Dsh.Agent;
using Dsh.Lsp.Model;
using Dsh.Lsp.Protocol;
using Dsh.Lsp.Workspace;

namespace Dsh.Lsp.Tools;

/** T3 (I1 点查询): 一个位置上的节点、祖先链与所属声明。 */
internal static class LspNodeTool
{
    public const string Name = "lsp_node";

    private const int DefaultUp = 4;

    public static ToolDefinition Definition(LspToolSession session)
        => new()
        {
            Name = Name,
            Description = "Return the syntax node at one position, the enclosing declaration, and the ancestor chain up to the requested number of levels.",
            Parameters = LspToolSupport.Parameters(
                new JsonObject
                {
                    ["path"] = LspToolSupport.PathParameter(),
                    ["line"] = LspToolSupport.LineParameter(),
                    ["character"] = LspToolSupport.CharacterParameter(),
                    ["up"] = LspToolSupport.NumberParameter($"Ancestor levels to return (default {DefaultUp})."),
                },
                "path"),
            Output = LspToolSupport.Output(),
            Execute = (args, exec) => ExecuteAsync(args, exec, session),
            IsConcurrencySafe = _ => true,
            TimeoutMs = LspToolSupport.DefaultTimeoutMs,
            Disclosure = new ToolDisclosure(
                LspToolSupport.StructureGroup,
                "Return the node at one position plus its ancestors."),
        };

    private static async Task<object?> ExecuteAsync(JsonElement args, ToolRunContext exec, LspToolSession session)
    {
        var path = LspToolSession.ResolvePath(args, exec, session);
        var (workspace, _) = session.Resolve(args, exec);
        var position = LspToolSupport.Position(args);
        var up = Math.Max(1, LspToolSupport.Int(args, "up", DefaultUp));
        var snapshot = await workspace.GetSnapshotAsync(path, null, exec.Signal).ConfigureAwait(false);
        var node = snapshot.Syntax.FindAt(position);
        var scopes = await workspace.GetScopesAsync(path, null, exec.Signal).ConfigureAwait(false);
        return new JsonObject
        {
            ["document"] = LspOutlineTool.Document(snapshot),
            ["position"] = new JsonObject { ["line"] = position.Line, ["character"] = position.Character },
            ["metadata"] = LspToolSupport.Metadata(
                snapshot.Syntax.SourceKind,
                snapshot.Syntax.IsPartial,
                node is null ? "no node covers this position" : null),
            ["node"] = node is null ? null : LspOutlineTool.Node(node, [], 1),
            ["ancestors"] = Ancestors(snapshot.Syntax, node, up),
            ["declaration"] = Declaration(snapshot.Syntax, node),
            ["scope"] = Scope(scopes, position),
            ["cst"] = Cst(await workspace.GetCstAsync(path, null, exec.Signal).ConfigureAwait(false), position),
        };
    }

    /** 祖先链靠 range 包含关系回溯: documentSymbol 只给父子, 位置查询要看谁真正包住这一点。 */
    private static JsonArray Ancestors(SyntaxSnapshot syntax, SyntaxNode? node, int up)
    {
        var ancestors = node is null
            ? []
            : syntax.Nodes
                .Where(candidate => !ReferenceEquals(candidate, node)
                    && candidate.Range.Contains(node.Range))
                .OrderByDescending(candidate => candidate.Range.Start.CompareTo(candidate.Range.End) * -1)
                .ThenBy(candidate => candidate.Range.End.CompareTo(candidate.Range.Start))
                .Take(up)
                .ToArray();
        return new JsonArray(ancestors.Select(candidate => (JsonNode?)LspOutlineTool.Node(candidate, [], 1)).ToArray());
    }

    private static JsonObject? Declaration(SyntaxSnapshot syntax, SyntaxNode? node)
    {
        if (node is null)
            return null;
        var declaration = syntax.Nodes
            .Where(candidate => candidate.SelectionRange.Contains(node.SelectionRange.Start)
                && IsDeclarationKind(candidate))
            .OrderBy(candidate => candidate.Range.End.CompareTo(candidate.Range.Start))
            .FirstOrDefault();
        return declaration is null ? null : LspOutlineTool.Node(declaration, [], 1);
    }

    private static JsonObject? Scope(ScopeGraph scopes, LspPosition position)
        => scopes.FindScopeAt(position) is { } scope
            ? new JsonObject
            {
                ["id"] = scope.Id,
                ["kind"] = scope.Kind,
                ["name"] = scope.Name,
                ["parent"] = scope.ParentId,
                ["range"] = LspToolSupport.Range(scope.Range),
            }
            : null;

    /** CST 一侧给出这一次命中属于哪个字段、是不是 trivia, 位置查询才能回答"这是什么"。 */
    private static JsonObject? Cst(SyntaxSnapshot cst, LspPosition position)
    {
        if (cst.Cst is null)
            return null;
        var matches = new[] { cst.Cst }.Concat(cst.Cst.Descendants())
            .Where(node => node.Range.Contains(position))
            .OrderBy(node => node.EndByte - node.StartByte)
            .Select(node => (JsonNode?)new JsonObject
            {
                ["type"] = node.Type,
                ["field"] = node.FieldName,
                ["named"] = node.IsNamed,
                ["missing"] = node.IsMissing,
                ["extra"] = node.IsExtra,
                ["range"] = LspToolSupport.Range(node.Range),
            })
            .ToArray();
        return matches.Length == 0
            ? null
            : new JsonObject { ["innermost"] = matches[0], ["path"] = new JsonArray(matches) };
    }

    private static bool IsDeclarationKind(SyntaxNode node)
        => node.Kind is not ("unknown" or "namespace" or "module" or "package" or "file");
}
