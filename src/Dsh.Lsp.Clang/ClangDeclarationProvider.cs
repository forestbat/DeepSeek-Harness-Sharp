using Dsh.Lsp.Analysis;
using Dsh.Lsp.Client;
using Dsh.Lsp.Model;

namespace Dsh.Lsp.Clang;

/** 声明骨架来自 clang AST: 嵌套类型、函数、字段与形参都在同一棵树里。 */
public sealed class ClangDeclarationProvider(ClangAnalyzer analyzer) : IDeclarationProvider
{
    public string Name => analyzer.Name;

    public async Task<IReadOnlyList<StubDeclaration>> ExtractAsync(
        LspDocument document,
        CstNode? cst,
        SymbolGraph symbols,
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

        var declarations = new List<StubDeclaration>();
        Collect(document, root, null, declarations);
        return declarations;
    }

    private static void Collect(LspDocument document, ClangNode node, string? container, List<StubDeclaration> declarations)
    {
        var scope = container;
        if (ClangSemantics.IsDeclaration(node.Kind) && node.Name is { Length: > 0 } name && !node.IsImplicit)
        {
            var range = ClangPositions.Range(document, node);
            declarations.Add(new StubDeclaration(
                node.Id ?? $"{document.Uri}#{name}",
                name,
                node.Kind,
                document.Uri,
                range,
                range,
                document.Version,
                "clang-ast",
                container,
                Visibility: node.Access));
            scope = $"{container}{(container is null ? string.Empty : "/")}{node.Kind}:{name}";
        }

        foreach (var child in node.Children)
            Collect(document, child, scope, declarations);
    }
}
