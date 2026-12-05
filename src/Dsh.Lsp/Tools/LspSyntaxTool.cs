using System.Text.Json;
using System.Text.Json.Nodes;
using Dsh.Agent;
using Dsh.Lsp.Model;
using Dsh.Lsp.Protocol;

namespace Dsh.Lsp.Tools;

/** T4 (I1 完整结构): parser 给出的具体语法树, 含缺省/多余/错误节点与字节范围。 */
internal static class LspSyntaxTool
{
    public const string Name = "lsp_syntax";

    private const int DefaultMaxNodes = 4000;

    public static ToolDefinition Definition(LspToolSession session)
        => new()
        {
            Name = Name,
            Description = "Return the concrete syntax tree from the language parser: node types, fields, missing and extra nodes, byte and character ranges.",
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
            Output = LspToolSupport.Output(),
            Execute = (args, exec) => ExecuteAsync(args, exec, session),
            IsConcurrencySafe = _ => true,
            TimeoutMs = LspToolSupport.DefaultTimeoutMs,
            Disclosure = new ToolDisclosure(
                LspToolSupport.StructureGroup,
                "Return the concrete syntax tree from the language parser."),
        };

    private static async Task<object?> ExecuteAsync(JsonElement args, ToolRunContext exec, LspToolSession session)
    {
        var path = LspToolSession.ResolvePath(args, exec, session);
        var (workspace, _) = session.Resolve(args, exec);
        var cst = await workspace.GetCstAsync(path, null, exec.Signal).ConfigureAwait(false);
        var snapshot = await workspace.GetSnapshotAsync(path, null, exec.Signal).ConfigureAwait(false);
        if (cst.Cst is null)
        {
            return new JsonObject
            {
                ["document"] = LspOutlineTool.Document(snapshot),
                ["metadata"] = LspToolSupport.Metadata(
                    snapshot.Syntax.SourceKind,
                    true,
                    "no parser backend produced a CST for this file"),
                ["cst"] = null,
            };
        }

        var range = Range(args);
        var errorsOnly = LspToolSupport.Bool(args, "errors_only");
        var includeTrivia = LspToolSupport.Bool(args, "include_trivia");
        var budget = new NodeBudget(Math.Max(1, LspToolSupport.Int(args, "max_nodes", DefaultMaxNodes)));
        var tree = Cst(cst.Cst, range, errorsOnly, includeTrivia, budget);
        return new JsonObject
        {
            ["document"] = LspOutlineTool.Document(snapshot),
            ["metadata"] = LspToolSupport.Metadata(
                cst.SourceKind,
                cst.IsPartial || budget.Exhausted,
                cst.IsPartial
                    ? "the parser could not cover the whole file"
                    : budget.Exhausted ? $"node budget of {budget.Limit} ran out" : null),
            ["cst"] = tree,
        };
    }

    private static LspRange? Range(JsonElement args)
    {
        if (!args.TryGetProperty("end_line", out _) && !args.TryGetProperty("line", out _))
            return null;
        var start = LspToolSupport.Position(args);
        return new LspRange(
            start,
            new LspPosition(
                Math.Max(0, (LspJson.Int32(args, "end_line") ?? start.Line + 1) - 1),
                Math.Max(0, (LspJson.Int32(args, "end_character") ?? start.Character + 1) - 1)));
    }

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
            if (errorsOnly && !child.IsError)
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
