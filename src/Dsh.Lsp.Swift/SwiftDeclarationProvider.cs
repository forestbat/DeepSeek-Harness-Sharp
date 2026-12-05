using Dsh.Lsp.Analysis;
using Dsh.Lsp.Client;
using Dsh.Lsp.Model;

namespace Dsh.Lsp.Swift;

/** 声明骨架来自 swiftc AST: 类型、属性、方法、构造器与类型别名都在同一棵树里。 */
public sealed class SwiftDeclarationProvider(SwiftAnalyzer analyzer) : IDeclarationProvider
{
    public string Name => analyzer.Name;

    public async Task<IReadOnlyList<StubDeclaration>> ExtractAsync(
        LspDocument document,
        CstNode? cst,
        SymbolGraph symbols,
        CancellationToken cancellationToken = default)
    {
        if (SwiftSemantics.IsSwift(document.LanguageId) is false)
            return [];
        var path = SwiftPositions.PathOf(document);
        if (path is null)
            return [];
        var root = await analyzer.ParseAsync(path, cancellationToken).ConfigureAwait(false);
        if (root is null)
            return [];

        var declarations = new List<StubDeclaration>();
        Collect(document, path, root, null, declarations);
        return declarations;
    }

    private static void Collect(
        LspDocument document,
        string path,
        SwiftNode node,
        string? container,
        List<StubDeclaration> declarations)
    {
        var scope = container;
        // 一次 dump 覆盖同目录的多个文件, 只报当前文件里的声明。
        var local = node.Start.IsKnown && string.Equals(Path.GetFullPath(node.Start.File), path, StringComparison.OrdinalIgnoreCase);
        if (local
            && SwiftSemantics.IsDeclaration(node.Kind)
            && node.Name is { Length: > 0 } name
            && !node.IsImplicit)
        {
            var range = SwiftPositions.Range(document, node);
            declarations.Add(new StubDeclaration(
                $"{document.Uri}#{node.Start.Line}:{node.Start.Column}:{name}",
                name,
                node.Kind,
                document.Uri,
                range,
                range,
                document.Version,
                "swiftc-ast",
                container,
                Visibility: node.Access));
            scope = $"{container}{(container is null ? string.Empty : "/")}{node.Kind}:{name}";
        }

        foreach (var child in node.Children)
            Collect(document, path, child, scope, declarations);
    }
}
