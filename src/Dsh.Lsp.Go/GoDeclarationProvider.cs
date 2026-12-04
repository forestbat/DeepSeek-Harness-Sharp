using Dsh.Lsp.Analysis;
using Dsh.Lsp.Client;
using Dsh.Lsp.Model;

namespace Dsh.Lsp.Go;

/** 声明骨架来自 go/ast, 作用域按接收者类型与函数名串起来。 */
public sealed class GoDeclarationProvider(GoAnalyzer analyzer) : IDeclarationProvider
{
    public string Name => analyzer.Name;

    public async Task<IReadOnlyList<StubDeclaration>> ExtractAsync(
        LspDocument document,
        CstNode? cst,
        SymbolGraph symbols,
        CancellationToken cancellationToken = default)
    {
        if (!GoSemantics.IsGo(document.LanguageId))
            return [];
        var path = GoSemantics.PathOf(document);
        if (path is null)
            return [];
        var result = await analyzer.InvokeAsync("declarations", path, 0, 0, cancellationToken)
            .ConfigureAwait(false);
        return result is null ? [] : GoSemantics.Declarations(document, result.Value);
    }
}
