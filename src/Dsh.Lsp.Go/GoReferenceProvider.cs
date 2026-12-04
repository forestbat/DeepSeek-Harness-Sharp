using System.Text.Json;
using Dsh.Lsp.Analysis;
using Dsh.Lsp.Client;
using Dsh.Lsp.Model;
using Dsh.Lsp.Protocol;

namespace Dsh.Lsp.Go;

/** 引用按 go/types 的对象同一性找: 同名但不同包、被遮蔽的同名变量都不会混进来。 */
public sealed class GoReferenceProvider(GoAnalyzer analyzer) : IReferenceProvider
{
    public string Name => analyzer.Name;

    public async Task<IReadOnlyList<SymbolEdge>> ResolveAsync(
        string rootPath,
        LspDocument document,
        LspRange range,
        CancellationToken cancellationToken = default)
    {
        if (!GoSemantics.IsGo(document.LanguageId))
            return [];
        var path = GoSemantics.PathOf(document);
        if (path is null)
            return [];
        var result = await analyzer.InvokeAsync(
            "references",
            path,
            range.Start.Line,
            SourceColumns.ToBytes(document, range.Start),
            cancellationToken).ConfigureAwait(false);
        if (result is null)
            return [];

        var source = $"{document.Uri}|{range.Start.Line}:{range.Start.Character}";
        var edges = new List<SymbolEdge>();
        foreach (var item in LspJson.Items(result.Value))
        {
            var name = LspJson.String(item, "name") ?? "?";
            var range_ = GoSemantics.ToLsp(document, LspJson.Property(item, "range"));
            edges.Add(new SymbolEdge(source, SymbolEdgeKind.Reference, new LspLocation(document.Uri, range_), Name));
            if (LspJson.Property(item, "definition") is not null)
            {
                edges.Add(new SymbolEdge(
                    $"{source}|{name}",
                    SymbolEdgeKind.Definition,
                    new LspLocation(document.Uri, GoSemantics.ToLsp(document, LspJson.Property(item, "definition"))),
                    Name));
            }
        }

        return edges
            .DistinctBy(edge => $"{edge.Kind}|{edge.Target.Range.Start.Line}:{edge.Target.Range.Start.Character}")
            .ToArray();
    }
}
