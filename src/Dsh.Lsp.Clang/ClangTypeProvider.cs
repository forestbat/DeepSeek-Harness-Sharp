using Dsh.Lsp.Analysis;
using Dsh.Lsp.Client;
using Dsh.Lsp.Model;
using Dsh.Lsp.Protocol;

namespace Dsh.Lsp.Clang;

/** 类型来自 clang AST 节点上的 qualType: 指针、引用、typedef 去糖都是编译器算的。 */
public sealed class ClangTypeProvider(ClangAnalyzer analyzer) : IStructuredTypeProvider
{
    public string Name => analyzer.Name;

    public async Task<TypeExpression?> ResolveAsync(
        LspDocument document,
        LspRange range,
        CancellationToken cancellationToken = default)
    {
        if (!ClangSemantics.IsC(document.LanguageId) && !ClangSemantics.IsCpp(document.LanguageId))
            return null;
        var path = ClangPositions.PathOf(document);
        if (path is null)
            return null;
        var root = await analyzer.ParseAsync(path, cancellationToken).ConfigureAwait(false);
        if (root is null)
            return null;
        var node = ClangSemantics.Typed(root, ClangPositions.Offset(document, range.Start));
        if (node is null)
            return null;
        var declared = ClangSemantics.IsDeclaration(node.Kind);
        var expression = ClangSemantics.Type(node, declared);
        if (expression is null)
            return null;
        var record = ClangSemantics.Find(root, candidate => candidate.Name == expression.Display && candidate.Children.Count > 0);
        var members = record is null ? [] : ClangSemantics.Members(record);
        return members.Count == 0 ? expression : expression with { Members = members };
    }
}
