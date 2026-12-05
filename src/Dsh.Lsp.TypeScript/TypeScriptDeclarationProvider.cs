using Dsh.Lsp.Analysis;
using Dsh.Lsp.Client;
using Dsh.Lsp.Model;

namespace Dsh.Lsp.TypeScript;

/** 声明骨架来自编译器解析出的 AST, 所以 range 与真实语法一致。 */
public sealed class TypeScriptDeclarationProvider(TypeScriptAnalyzer analyzer) : IDeclarationProvider
{
    public string Name => analyzer.Name;

    public async Task<IReadOnlyList<StubDeclaration>> ExtractAsync(
        LspDocument document,
        CstNode? cst,
        SymbolGraph symbols,
        CancellationToken cancellationToken = default)
    {
        if (!TypeScriptSemantics.IsTypeScriptOrJavaScript(document.LanguageId))
            return [];
        var path = TypeScriptSemantics.PathOf(document);
        if (path is null)
            return [];
        var result = await analyzer.InvokeAsync("declarations", path, 0, 0, cancellationToken)
            .ConfigureAwait(false);
        return result is null
            ? []
            : TypeScriptSemantics.Declarations(document.Uri, document.Version, result.Value);
    }
}
