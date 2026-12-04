using Dsh.Lsp.Analysis;
using Dsh.Lsp.Client;
using Dsh.Lsp.Model;
using Dsh.Lsp.Protocol;

namespace Dsh.Lsp.TypeScript;

/** 类型来自 TypeChecker: display 与结构都是编译器算出来的, 不是从 hover 文本里猜的。 */
public sealed class TypeScriptTypeProvider(TypeScriptAnalyzer analyzer) : IStructuredTypeProvider
{
    public string Name => analyzer.Name;

    public async Task<TypeExpression?> ResolveAsync(
        LspDocument document,
        LspRange range,
        CancellationToken cancellationToken = default)
    {
        if (!TypeScriptSemantics.IsTypeScriptOrJavaScript(document.LanguageId))
            return null;
        var path = TypeScriptSemantics.PathOf(document);
        if (path is null)
            return null;
        var (line, character) = (range.Start.Line, range.Start.Character);
        var result = await analyzer.InvokeAsync("type", path, line, character, cancellationToken)
            .ConfigureAwait(false);
        return result is null ? null : TypeScriptSemantics.Type(result.Value);
    }
}
