using System.Text.Json;
using Dsh.Lsp.Analysis;
using Dsh.Lsp.Client;
using Dsh.Lsp.Model;
using Dsh.Lsp.Protocol;

namespace Dsh.Lsp.Go;

/**
 * 控制流来自 golang.org/x/tools/go/cfg: 基本块与后继边是工具链自己算的,
 * def-use 来自 go/types 的 Defs/Uses, 不是按名字匹配。
 */
public sealed class GoFlowProvider(GoAnalyzer analyzer) : IFlowProvider
{
    public string Name => analyzer.Name;

    public async Task<FlowGraph?> BuildAsync(
        LspDocument document,
        LspRange range,
        CancellationToken cancellationToken = default)
    {
        if (!GoSemantics.IsGo(document.LanguageId))
            return null;
        var path = GoSemantics.PathOf(document);
        if (path is null)
            return null;
        var result = await analyzer.InvokeAsync(
            "flow",
            path,
            range.Start.Line,
            SourceColumns.ToBytes(document, range.Start),
            cancellationToken).ConfigureAwait(false);
        return result is null ? null : Parse(document, result.Value);
    }

    private static FlowGraph? Parse(LspDocument document, JsonElement element)
    {
        if (element.ValueKind != JsonValueKind.Object)
            return null;
        var nodes = LspJson.Items(LspJson.Property(element, "nodes"))
            .Select(node => new FlowNode(
                LspJson.Int32(node, "id") ?? -1,
                LspJson.String(node, "kind") ?? "Block",
                Operations(document, LspJson.Property(node, "operations"))))
            .ToArray();
        if (nodes.Length == 0)
            return null;
        var edges = LspJson.Items(LspJson.Property(element, "edges"))
            .Select(edge => new FlowEdge(
                LspJson.Int32(edge, "from") ?? -1,
                LspJson.Int32(edge, "to") ?? -1,
                LspJson.String(edge, "kind") ?? "flow"))
            .ToArray();
        var variables = LspJson.Items(LspJson.Property(element, "variables"))
            .Select(variable => new FlowVariable(
                LspJson.String(variable, "name") ?? "?",
                Ranges(document, LspJson.Property(variable, "definitions")),
                Ranges(document, LspJson.Property(variable, "uses"))))
            .ToArray();
        return new FlowGraph(
            LspJson.Int32(element, "entry"),
            LspJson.Int32(element, "exit"),
            nodes,
            edges,
            variables.Length == 0 ? null : variables);
    }

    private static IReadOnlyList<FlowOperation>? Operations(LspDocument document, JsonElement? element)
    {
        var operations = LspJson.Items(element)
            .Select(operation => new FlowOperation("Statement", GoSemantics.ToLsp(document, operation), false))
            .ToArray();
        return operations.Length == 0 ? null : operations;
    }

    private static IReadOnlyList<LspRange> Ranges(LspDocument document, JsonElement? element)
        => LspJson.Items(element)
            .Select(operation => GoSemantics.ToLsp(document, operation))
            .ToArray();
}
