using Dsh.Lsp.Analysis;
using Dsh.Lsp.Client;
using Dsh.Lsp.Model;

namespace Dsh.Lsp.Java;

/** 声明骨架来自 javac 解析出的类树, 作用域按嵌套类型串起来。 */
public sealed class JavaDeclarationProvider(JavaAnalyzer analyzer) : IDeclarationProvider
{
    public string Name => analyzer.Name;

    public async Task<IReadOnlyList<StubDeclaration>> ExtractAsync(
        LspDocument document,
        CstNode? cst,
        SymbolGraph symbols,
        CancellationToken cancellationToken = default)
    {
        if (!JavaSemantics.IsJava(document.LanguageId))
            return [];
        var path = JavaSemantics.PathOf(document);
        if (path is null)
            return [];
        var result = await analyzer.InvokeAsync("declarations", path, 0, 0, cancellationToken)
            .ConfigureAwait(false);
        return result is null ? [] : JavaSemantics.Declarations(document, result.Value);
    }
}
