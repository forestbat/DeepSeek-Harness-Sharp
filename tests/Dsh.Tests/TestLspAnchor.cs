using Dsh.Lsp.Client;
using Dsh.Lsp.Protocol;

namespace Dsh.Tests;

/**
 * LSP 夹具的锚点定位: 源码里的一段文字换算成 LSP 的行列。
 *
 * 行列换算走产品自己的 LspDocument, 夹具不重算一遍; 各语言夹具都是多行源码,
 * 不能只填 line=0, 所以位置一律从源码里找, 找不到就当场失败。
 */
internal static class TestLspAnchor
{
    /** 锚点所在的位置: 0-based 行列, 列按 UTF-16 单元计。 */
    public static LspPosition Position(LspDocument document, string anchor, int offset = 0)
    {
        var index = document.Text.IndexOf(anchor, StringComparison.Ordinal);
        Assert.True(index >= 0, $"anchor '{anchor}' is missing from the fixture");
        return document.PositionAt(index + offset);
    }

    /** 锚点那一个字符占的区间: 点查询要的是区间。 */
    public static LspRange Range(LspDocument document, string anchor, int offset = 0)
    {
        var start = Position(document, anchor, offset);
        return new LspRange(start, new LspPosition(start.Line, start.Character + 1));
    }
}
