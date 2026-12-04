using Dsh.Lsp.Analysis;
using Dsh.Lsp.Client;
using Dsh.Lsp.Model;
using Dsh.Lsp.Protocol;

namespace Dsh.Lsp.Clang;

/** 引用按 clang 的 referencedDecl 指向的声明 id 找: 同名但不同作用域的符号不会混进来。 */
public sealed class ClangReferenceProvider(ClangAnalyzer analyzer) : IReferenceProvider
{
    public string Name => analyzer.Name;

    public async Task<IReadOnlyList<SymbolEdge>> ResolveAsync(
        string rootPath,
        LspDocument document,
        LspRange range,
        CancellationToken cancellationToken = default)
    {
        if (!ClangSemantics.IsC(document.LanguageId) && !ClangSemantics.IsCpp(document.LanguageId))
            return [];
        var path = ClangPositions.PathOf(document);
        if (path is null)
            return [];
        var root = await analyzer.ParseAsync(path, cancellationToken).ConfigureAwait(false);
        if (root is null)
            return [];
        var node = ClangSemantics.NodeAt(root, ClangPositions.Offset(document, range.Start));
        if (node is null)
            return [];
        // 位置落在使用处时取它指向的声明; 落在声明处时就是自己。
        var target = node.ReferencedId ?? node.Id;
        if (target is null)
            return [];

        var source = $"{document.Uri}|{range.Start.Line}:{range.Start.Character}";
        var edges = new List<SymbolEdge>();
        var declaration = ClangSemantics.Find(root, candidate => candidate.Id == target);
        if (declaration is not null)
        {
            edges.Add(new SymbolEdge(
                source,
                SymbolEdgeKind.Definition,
                new LspLocation(document.Uri, ClangPositions.Range(document, declaration)),
                Name));
        }

        foreach (var candidate in ClangSemantics.Descendants(root))
        {
            if (candidate.ReferencedId != target)
                continue;
            edges.Add(new SymbolEdge(
                source,
                SymbolEdgeKind.Reference,
                new LspLocation(document.Uri, ClangPositions.Range(document, candidate)),
                Name));
        }

        return edges
            .DistinctBy(edge => $"{edge.Kind}|{edge.Target.Range.Start.Line}:{edge.Target.Range.Start.Character}")
            .ToArray();
    }
}
