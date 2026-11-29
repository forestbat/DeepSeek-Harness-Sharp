using System.Text;
using Dsh.Lsp.Client;
using Dsh.Lsp.Protocol;

namespace Dsh.Lsp.Go;

/**
 * Go 工具链报 0-based 行 + 字节列, LSP 要 UTF-16 列。
 *
 * 纯 ASCII 行两者相等; 含非 ASCII 时必须换算, 否则一个汉字之后的列号全错。
 */
public static class GoColumns
{
    /** LSP 的 UTF-16 列 → 该行内的字节列。 */
    public static int ToBytes(LspDocument document, LspPosition position)
    {
        if (position.Line < 0 || position.Line >= document.LineCount)
            return 0;
        var (start, end) = Line(document, position.Line);
        var units = 0;
        var bytes = 0;
        var index = start;
        while (index < end && units < position.Character)
        {
            var width = RuneWidth(document.Text, index, out var byteWidth);
            units += width;
            bytes += byteWidth;
            index += width;
        }

        return bytes;
    }

    /** 该行内的字节列 → LSP 的 UTF-16 列。 */
    public static LspPosition ToPosition(LspDocument document, int line, int byteColumn)
    {
        if (line < 0 || line >= document.LineCount)
            return new LspPosition(Math.Max(0, line), 0);
        var (start, end) = Line(document, line);
        var bytes = 0;
        var units = 0;
        var index = start;
        while (index < end && bytes < byteColumn)
        {
            var width = RuneWidth(document.Text, index, out var byteWidth);
            bytes += byteWidth;
            units += width;
            index += width;
        }

        return new LspPosition(line, units);
    }

    private static (int Start, int End) Line(LspDocument document, int line)
    {
        var text = document.Text;
        var start = 0;
        for (var index = 0; index < line; index++)
        {
            start = text.IndexOf('\n', start) + 1;
            if (start == 0)
                return (0, 0);
        }

        var end = text.IndexOf('\n', start);
        return (start, end < 0 ? text.Length : end);
    }

    private static int RuneWidth(string text, int index, out int byteWidth)
    {
        if (Rune.TryGetRuneAt(text, index, out var rune))
        {
            byteWidth = rune.Utf8SequenceLength;
            return rune.Utf16SequenceLength;
        }

        byteWidth = Encoding.UTF8.GetByteCount(text.AsSpan(index, 1));
        return 1;
    }
}
