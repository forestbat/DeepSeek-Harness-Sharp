using Dsh.Lsp.Analysis;
using Dsh.Lsp.Client;
using Dsh.Lsp.Model;
using Dsh.Lsp.Protocol;

namespace Dsh.Lsp.Clang;

/** clang 的位置是文件里的字节偏移, LSP 要行与 UTF-16 列; 换算集中在这里。 */
internal static class ClangPositions
{
    public static string? PathOf(LspDocument document)
        => LspDocumentUri.TryGetPath(document.Uri, out var path) && File.Exists(path) ? Path.GetFullPath(path) : null;

    public static LspRange Range(LspDocument document, ClangNode node)
    {
        var start = SourceColumns.At(document, node.Offset ?? 0);
        var end = SourceColumns.At(document, node.EndOffset ?? node.Offset ?? 0);
        return new LspRange(start, end);
    }

    /** 请求位置换成字节偏移, 与 clang 的 loc.offset 同一套坐标。 */
    public static int Offset(LspDocument document, LspPosition position)
        => SourceColumns.Offset(document, position);
}
