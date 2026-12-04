using System.Text;
using Dsh.Lsp.Client;
using Dsh.Lsp.Protocol;

namespace Dsh.Lsp.Analysis;

/**
 * 有些语言工具链按字节数列报位置 (Go 的 token.File, clang 的 col), LSP 按 UTF-16。
 *
 * 纯 ASCII 行两者相等; 含非 ASCII 时一个汉字的字节列会跳 3, 列号必须换算。
 */
public static class SourceColumns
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
            var width = Width(document.Text, index, out var byteWidth);
            units += width;
            bytes += byteWidth;
            index += width;
        }

        return bytes;
    }

    /** LSP 位置 → 文件内的字节偏移; clang 的 loc.offset 就是这种偏移。 */
    public static int Offset(LspDocument document, LspPosition position)
    {
        if (position.Line < 0 || position.Line >= document.LineCount)
            return 0;
        var text = document.Text;
        var lineStart = 0;
        for (var line = 0; line < position.Line; line++)
        {
            lineStart = text.IndexOf('\n', lineStart) + 1;
            if (lineStart == 0)
                return 0;
        }

        var bytes = Encoding.UTF8.GetByteCount(text.AsSpan(0, lineStart));
        var units = 0;
        var lineBytes = 0;
        var index = lineStart;
        while (index < text.Length && text[index] != '\n' && units < position.Character)
        {
            var width = Width(text, index, out var byteWidth);
            units += width;
            lineBytes += byteWidth;
            index += width;
        }

        return bytes + lineBytes;
    }

    /** 文件内的字节偏移 → LSP 位置。clang 的 loc.offset 就是这种偏移。 */
    public static LspPosition At(LspDocument document, int byteOffset)
    {
        if (byteOffset <= 0)
            return new LspPosition(0, 0);
        var text = document.Text;
        var bytes = 0;
        var units = 0;
        var line = 0;
        var lineUnits = 0;
        var index = 0;
        while (index < text.Length && bytes < byteOffset)
        {
            var width = Width(text, index, out var byteWidth);
            if (text[index] == '\n')
            {
                line++;
                lineUnits = 0;
                bytes += byteWidth;
                index += width;
                continue;
            }

            bytes += byteWidth;
            lineUnits += width;
            units += width;
            index += width;
        }

        return new LspPosition(line, lineUnits);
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
            var width = Width(document.Text, index, out var byteWidth);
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

    private static int Width(string text, int index, out int byteWidth)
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
