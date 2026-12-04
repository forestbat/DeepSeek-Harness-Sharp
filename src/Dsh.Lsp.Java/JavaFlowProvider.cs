using System.Text.Json;
using Dsh.Lsp.Analysis;
using Dsh.Lsp.Client;
using Dsh.Lsp.Model;
using Dsh.Lsp.Protocol;

namespace Dsh.Lsp.Java;

/**
 * 控制流来自 javac 解析出的方法体: 语句与分支是编译器给的树,
 * def-use 来自同一次分析里的声明与使用, 不是按名字匹配。
 */
public sealed class JavaFlowProvider(JavaAnalyzer analyzer) : IFlowProvider
{
    public string Name => analyzer.Name;

    public async Task<FlowGraph?> BuildAsync(
        LspDocument document,
        LspRange range,
        CancellationToken cancellationToken = default)
    {
        if (!JavaSemantics.IsJava(document.LanguageId))
            return null;
        var path = JavaSemantics.PathOf(document);
        if (path is null)
            return null;
        var result = await analyzer.InvokeAsync(
            "flow",
            path,
            range.Start.Line,
            range.Start.Character,
            cancellationToken).ConfigureAwait(false);
        return result is null ? null : Parse(result.Value);
    }

    private static FlowGraph? Parse(JsonElement element)
    {
        if (element.ValueKind != JsonValueKind.Object)
            return null;
        var nodes = LspJson.Items(LspJson.Property(element, "nodes"))
            .Select(node => new FlowNode(
                LspJson.Int32(node, "id") ?? -1,
                LspJson.String(node, "kind") ?? "Statement",
                Operations(LspJson.Property(node, "range"))))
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
            nodes.Length == 0 ? null : nodes[0].Id,
            nodes.Length == 0 ? null : nodes[^1].Id,
            nodes,
            edges,
            variables.Length == 0 ? null : variables);
    }

    private static IReadOnlyList<FlowOperation> Operations(JsonElement? range)
        => LspJson.Range(range) is { } located
            ? [new FlowOperation("Statement", located, false)]
            : [];

    private static IReadOnlyList<LspRange> Ranges(JsonElement? element)
        => LspJson.Items(element)
            .Select(item => LspJson.Range((JsonElement?)item))
            .Where(range => range is not null)
            .Select(range => range!.Value)
            .ToArray();
}
