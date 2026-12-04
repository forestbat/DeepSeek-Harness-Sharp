using System.Text.Json;
using Dsh.Lsp.Analysis;
using Dsh.Lsp.Client;
using Dsh.Lsp.Model;
using Dsh.Lsp.Protocol;

namespace Dsh.Lsp.Java;

/** 引用按 javac 的元素同一性找: 同名但不同类、被遮蔽的变量都不会混进来。 */
public sealed class JavaReferenceProvider(JavaAnalyzer analyzer) : IReferenceProvider
{
    public string Name => analyzer.Name;

    public async Task<IReadOnlyList<SymbolEdge>> ResolveAsync(
        string rootPath,
        LspDocument document,
        LspRange range,
        CancellationToken cancellationToken = default)
    {
        if (!JavaSemantics.IsJava(document.LanguageId))
            return [];
        var path = JavaSemantics.PathOf(document);
        if (path is null)
            return [];
        var result = await analyzer.InvokeAsync(
            "references",
            path,
            range.Start.Line,
            range.Start.Character,
            cancellationToken).ConfigureAwait(false);
        if (result is null)
            return [];

        var source = $"{document.Uri}|{range.Start.Line}:{range.Start.Character}";
        return LspJson.Items(result.Value)
            .Select(item => new SymbolEdge(
                source,
                SymbolEdgeKind.Reference,
                new LspLocation(document.Uri, JavaSemantics.Range(LspJson.Property(item, "range"))),
                Name))
            .DistinctBy(edge => $"{edge.Target.Range.Start.Line}:{edge.Target.Range.Start.Character}")
            .ToArray();
    }
}
