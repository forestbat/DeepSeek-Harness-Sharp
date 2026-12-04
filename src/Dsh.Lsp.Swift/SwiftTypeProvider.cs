using Dsh.Lsp.Analysis;
using Dsh.Lsp.Client;
using Dsh.Lsp.Model;
using Dsh.Lsp.Protocol;

namespace Dsh.Lsp.Swift;

/** 类型来自 swiftc AST 节点上的 interface_type / type: 推断、泛型实参与可空都是编译器算的。 */
public sealed class SwiftTypeProvider(SwiftAnalyzer analyzer) : IStructuredTypeProvider
{
    public string Name => analyzer.Name;

    public async Task<TypeExpression?> ResolveAsync(
        LspDocument document,
        LspRange range,
        CancellationToken cancellationToken = default)
    {
        if (SwiftSemantics.IsSwift(document.LanguageId) is false)
            return null;
        var path = SwiftPositions.PathOf(document);
        if (path is null)
            return null;
        var root = await analyzer.ParseAsync(path, cancellationToken).ConfigureAwait(false);
        if (root is null)
            return null;
        var node = SwiftSemantics.Typed(root, SwiftPositions.Point(document, range.Start));
        if (node is null)
            return null;
        var declared = SwiftSemantics.IsDeclaration(node.Kind);
        var expression = SwiftSemantics.Type(node, declared);
        if (expression is null)
            return null;

        // 类型落在同一份 dump 里的某个声明上时把成员补上; 标准库类型(Int、String)没有源码, 不补。
        var record = expression.Name is { } name
            ? SwiftSemantics.Find(root, candidate => SwiftSemantics.IsRecord(candidate.Kind) && candidate.Name == name)
            : null;
        if (record is null)
            return expression;
        var members = SwiftSemantics.Members(record);
        return members.Count == 0 ? expression : expression with { Members = members };
    }
}
