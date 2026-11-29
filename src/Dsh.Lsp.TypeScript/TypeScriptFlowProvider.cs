using System.Text.Json;
using Dsh.Lsp.Analysis;
using Dsh.Lsp.Client;
using Dsh.Lsp.Model;
using Dsh.Lsp.Protocol;

namespace Dsh.Lsp.TypeScript;

/**
 * 控制流来自编译器已经建好的语法树: 这里只把语句结构翻成节点和边。
 * 变量定义/使用也来自同一棵树, 所以 def-use 与语法树不会互相矛盾。
 */
public sealed class TypeScriptFlowProvider(TypeScriptAnalyzer analyzer) : IFlowProvider
{
    public string Name => analyzer.Name;

    public async Task<FlowGraph?> BuildAsync(
        LspDocument document,
        LspRange range,
        CancellationToken cancellationToken = default)
    {
        if (!TypeScriptSemantics.IsTypeScriptOrJavaScript(document.LanguageId))
            return null;
        var path = TypeScriptSemantics.PathOf(document);
        if (path is null)
            return null;
        var (line, character) = (range.Start.Line, range.Start.Character);
        var result = await analyzer.InvokeAsync("flow", path, line, character, cancellationToken)
            .ConfigureAwait(false);
        return result is null ? null : Parse(result.Value);
    }

    private static FlowGraph? Parse(JsonElement element)
    {
        if (element.ValueKind != JsonValueKind.Object)
            return null;
        var nodes = LspJson.Items(LspJson.Property(element, "nodes"))
            .Select(node => new FlowNode(
                LspJson.Int32(node, "id") ?? -1,
                LspJson.String(node, "kind") ?? "Node",
                Operations(LspJson.Property(node, "operations"))))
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
                Ranges(LspJson.Property(variable, "definitions")),
                Ranges(LspJson.Property(variable, "uses"))))
            .ToArray();
        return new FlowGraph(
            LspJson.Int32(element, "entry"),
            LspJson.Int32(element, "exit"),
            nodes,
            edges,
            variables.Length == 0 ? null : variables,
            edges.Where(edge => edge.Kind == "exception").ToArray() is { Length: > 0 } exceptionEdges
                ? exceptionEdges
                : null);
    }

    private static IReadOnlyList<FlowOperation>? Operations(JsonElement? element)
    {
        var operations = LspJson.Items(element)
            .Select(operation => new FlowOperation(
                LspJson.String(operation, "kind") ?? "Statement",
                LspJson.Range(LspJson.Property(operation, "range")) ?? new LspRange(new LspPosition(0, 0), new LspPosition(0, 0)),
                false))
            .ToArray();
        return operations.Length == 0 ? null : operations;
    }

    private static IReadOnlyList<LspRange> Ranges(JsonElement? element)
        => LspJson.Items(element)
            .Select(range => LspJson.Range((JsonElement?)range))
            .Where(range => range is not null)
            .Select(range => range!.Value)
            .ToArray();
}
