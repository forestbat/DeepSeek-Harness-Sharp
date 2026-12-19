using System.Text.Json;
using System.Text.Json.Nodes;
using Dsh.Lsp.Model;
using Dsh.Lsp.Protocol;

namespace Dsh.Lsp.Tools;

/** T4 (I1 完整结构): parser 给出的具体语法树, 含缺省/多余/错误节点与字节范围。 */
internal static class LspSyntaxTool
{
    public const string Name = "syntax";

    private const int DefaultMaxNodes = 4000;

    public static LspTool Definition(LspToolSession session)
        => new()
        {
            Name = Name,
            Description = "Return the concrete syntax tree from the language parser: node types, fields, missing and extra nodes, byte and character ranges. "
                + "errors_only keeps the path down to the error nodes and reports them in errors.",
            Parameters = LspToolSupport.Parameters(
                new JsonObject
                {
                    ["path"] = LspToolSupport.PathParameter(),
                    ["line"] = LspToolSupport.LineParameter("1-based first line; omit for the whole file."),
                    ["character"] = LspToolSupport.CharacterParameter(),
                    ["end_line"] = LspToolSupport.LineParameter("1-based last line of the range."),
                    ["end_character"] = LspToolSupport.CharacterParameter(),
                    ["errors_only"] = LspToolSupport.BooleanParameter("Return only missing, extra and ERROR nodes."),
                    ["include_trivia"] = LspToolSupport.BooleanParameter("Include comments and other extra nodes."),
                    ["max_nodes"] = LspToolSupport.NumberParameter($"Node budget (default {DefaultMaxNodes})."),
                },
                "path"),
            Execute = (args, call) => ExecuteAsync(args, call, session),
        };

    private static async Task<object?> ExecuteAsync(JsonElement args, LspToolCall call, LspToolSession session)
    {
        var path = call.Resolve(args, "path");
        var (workspace, _) = session.Resolve(args, call);
        var cst = await workspace.GetCstAsync(path, null, call.Signal).ConfigureAwait(false);
        var snapshot = await workspace.GetSnapshotAsync(path, null, call.Signal).ConfigureAwait(false);
        if (cst.Cst is null)
        {
            return new JsonObject
            {
                ["document"] = LspOutlineTool.Document(snapshot),
                ["metadata"] = LspToolSupport.Metadata(
                    snapshot.Syntax.SourceKind,
                    partial: true,
                    missing: "no parser backend produced a CST for this file"),
                ["cst"] = null,
            };
        }

        var range = LspToolSupport.Window(args, snapshot.Document);
        var errorsOnly = LspToolSupport.Bool(args, "errors_only");
        var includeTrivia = LspToolSupport.Bool(args, "include_trivia");
        var budget = new NodeBudget(Math.Max(1, LspToolSupport.Int(args, "max_nodes", DefaultMaxNodes)));
        var tree = Cst(cst.Cst, range, errorsOnly, includeTrivia, budget);
        var errors = cst.Cst.Descendants()
            .Where(node => node.IsError && (range is not { } window || window.Overlaps(node.Range)))
            .Select(node => (JsonNode?)Error(node))
            .ToArray();
        return new JsonObject
        {
            ["document"] = LspOutlineTool.Document(snapshot),
            ["metadata"] = LspToolSupport.Metadata(
                cst.SourceKind,
                pending: null,
                truncated: budget.Exhausted,
                failure: !cst.IsPartial
                    ? budget.Exhausted ? $"node budget of {budget.Limit} ran out" : null
                    : "the parser could not cover the whole file"),
            ["errorCount"] = errors.Length,
            ["errors"] = errors.Length == 0 ? null : new JsonArray(errors),
            ["cst"] = tree,
        };
    }

    /** 一个错误节点的定位与种类: errors 列表让调用方不必在整棵树里找 error:true。 */
    private static JsonObject Error(CstNode node)
        => new()
        {
            ["type"] = node.Type,
            ["field"] = node.FieldName,
            ["missing"] = node.IsMissing,
            ["extra"] = node.IsExtra,
            ["range"] = LspToolSupport.Range(node.Range),
        };

    /** errors_only 保留通往错误节点的整条路径: 只留直接标 error 的节点会让错误被它的父节点整棵丢掉。 */
    private static bool ContainsError(CstNode node)
        => node.IsError || node.Children.Any(ContainsError);

    private static JsonObject? Cst(
        CstNode node,
        LspRange? range,
        bool errorsOnly,
        bool includeTrivia,
        NodeBudget budget)
    {
        if (!budget.Take())
            return null;
        var children = new JsonArray();
        foreach (var child in node.Children)
        {
            if (child.IsExtra && !includeTrivia && !errorsOnly)
                continue;
            if (errorsOnly && !ContainsError(child))
                continue;
            if (range is { } window && !window.Overlaps(child.Range))
                continue;
            if (Cst(child, range, errorsOnly, includeTrivia, budget) is { } rendered)
                children.Add(rendered);
        }

        return new JsonObject
        {
            ["type"] = node.Type,
            ["field"] = node.FieldName,
            ["named"] = node.IsNamed,
            ["missing"] = node.IsMissing,
            ["extra"] = node.IsExtra,
            ["error"] = node.IsError,
            ["startByte"] = node.StartByte,
            ["endByte"] = node.EndByte,
            ["range"] = LspToolSupport.Range(node.Range),
            ["children"] = children.Count == 0 ? null : children,
        };
    }

    /** 全局节点预算: 一棵大树截断后仍要如实报告 partial, 不假装整棵都在。 */
    private sealed class NodeBudget
    {
        private int _remaining;

        public NodeBudget(int limit)
        {
            Limit = limit;
            _remaining = limit;
        }

        public int Limit { get; }

        public bool Exhausted { get; private set; }

        public bool Take()
        {
            if (_remaining > 0)
            {
                _remaining--;
                return true;
            }

            Exhausted = true;
            return false;
        }
    }
}
