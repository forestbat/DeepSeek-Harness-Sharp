using Dsh.Lsp.Analysis;
using Dsh.Lsp.Client;
using Dsh.Lsp.Model;
using Dsh.Lsp.Protocol;

namespace Dsh.Lsp.Go;

/** 类型来自 go/types: 具名类型、指针、切片、映射、签名、接口方法都是工具链算出来的。 */
public sealed class GoTypeProvider(GoAnalyzer analyzer) : IStructuredTypeProvider
{
    public string Name => analyzer.Name;

    public async Task<TypeExpression?> ResolveAsync(
        LspDocument document,
        LspRange range,
        CancellationToken cancellationToken = default)
    {
        if (!GoSemantics.IsGo(document.LanguageId))
            return null;
        var path = GoSemantics.PathOf(document);
        if (path is null)
            return null;
        var result = await analyzer.InvokeAsync(
            "type",
            path,
            range.Start.Line,
            SourceColumns.ToBytes(document, range.Start),
            cancellationToken).ConfigureAwait(false);
        return result is null ? null : GoSemantics.Type(result.Value);
    }
}
