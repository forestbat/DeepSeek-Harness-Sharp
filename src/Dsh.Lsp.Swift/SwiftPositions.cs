using Dsh.Lsp.Analysis;
using Dsh.Lsp.Client;
using Dsh.Lsp.Protocol;

namespace Dsh.Lsp.Swift;

/** swiftc 的位置是 1 起始的行与字节列, LSP 要 0 起始的行与 UTF-16 列; 换算集中在这里。 */
internal static class SwiftPositions
{
    public static string? PathOf(LspDocument document)
        => LspDocumentUri.TryGetPath(document.Uri, out var path) && File.Exists(path) ? Path.GetFullPath(path) : null;

    /** 请求位置换成 dump 的坐标, 与 swiftc 的 `文件:行:列` 同一套。 */
    public static SwiftPoint Point(LspDocument document, LspPosition position)
        => new(PathOf(document) ?? string.Empty, position.Line + 1, SourceColumns.ToBytes(document, position) + 1);

    public static LspPosition Position(LspDocument document, SwiftPoint point)
        => SourceColumns.ToPosition(document, point.Line - 1, point.Column - 1);

    public static LspRange Range(LspDocument document, SwiftNode node)
        => new(Position(document, node.Start), Position(document, node.End));
}
