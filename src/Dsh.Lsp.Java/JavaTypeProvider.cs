using System.Text.Json;
using Dsh.Lsp.Analysis;
using Dsh.Lsp.Client;
using Dsh.Lsp.Model;
using Dsh.Lsp.Protocol;

namespace Dsh.Lsp.Java;

/** 类型来自 javac 的 Types: 擦除、通配符、装箱与重载都是编译器算出来的。 */
public sealed class JavaTypeProvider(JavaAnalyzer analyzer) : IStructuredTypeProvider
{
    public string Name => analyzer.Name;

    public async Task<TypeExpression?> ResolveAsync(
        LspDocument document,
        LspRange range,
        CancellationToken cancellationToken = default)
    {
        if (!JavaSemantics.IsJava(document.LanguageId))
            return null;
        var path = JavaSemantics.PathOf(document);
        if (path is null)
            return null;
        var result = await analyzer.InvokeAsync(
            "type",
            path,
            range.Start.Line,
            range.Start.Character,
            cancellationToken).ConfigureAwait(false);
        return result is null ? null : JavaSemantics.Type(result.Value);
    }
}
