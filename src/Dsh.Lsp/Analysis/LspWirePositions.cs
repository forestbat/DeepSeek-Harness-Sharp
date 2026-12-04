using System.Text;
using Dsh.Lsp.Protocol;

namespace Dsh.Lsp.Client;

public enum LspPositionEncodingKind
{
    Utf16,
    Utf8,
    Utf32,
}

/**
 * LSP 的 character 是「该编码下的码元数」, 而本仓库内部一律用 UTF-16 偏移。
 *
 * 服务器声明 utf-8/utf-32 时, 含非 ASCII 的行上列号会算错; 出入两个方向都要转。
 * 换算以行为单位: 行内没有多字节字符时两种编码的列号相同, 直接返回即可。
 */
public sealed class LspWirePositions(LspDocument document, LspPositionEncodingKind encoding)
{
    public LspPositionEncodingKind Encoding => encoding;

    /** 服务器给的列号 → 内部 UTF-16 列号。 */
    public LspPosition FromWire(LspPosition position)
        => encoding == LspPositionEncodingKind.Utf16
            ? position
            : new LspPosition(position.Line, Utf16Offset(position.Line, position.Character, toWire: false));

    /** 内部 UTF-16 列号 → 发给服务器的列号。 */
    public LspPosition ToWire(LspPosition position)
        => encoding == LspPositionEncodingKind.Utf16
            ? position
            : new LspPosition(position.Line, Utf16Offset(position.Line, position.Character, toWire: true));

    public LspRange FromWire(LspRange range) => new(FromWire(range.Start), FromWire(range.End));

    public LspRange ToWire(LspRange range) => new(ToWire(range.Start), ToWire(range.End));

    /** 语义 token 的 length 同样是服务器编码下的码元数。 */
    public LspRange FromWire(LspPosition start, int length)
        => FromWire(new LspRange(start, new LspPosition(start.Line, start.Character + length)));

    /**
     * 同一个行内偏移在两种编码下的换算。
     * toWire=false: 参数是编码单位数, 返回 UTF-16 下标; toWire=true 反之。
     * 按 rune 走, 代理对在 UTF-32 里算一个码点、在 UTF-8 里算四个字节。
     */
    private int Utf16Offset(int line, int offset, bool toWire)
    {
        var text = LineText(line);
        if (text.Length == 0 || Encoding.UnitsInLine(text) == text.Length)
            return offset;
        var utf16 = 0;
        var units = 0;
        foreach (var rune in text.EnumerateRunes())
        {
            if (toWire)
            {
                if (utf16 >= offset)
                    return units;
                utf16 += rune.Utf16SequenceLength;
                units += Encoding.UnitsIn(rune);
            }
            else
            {
                if (units >= offset)
                    return utf16;
                units += Encoding.UnitsIn(rune);
                utf16 += rune.Utf16SequenceLength;
            }
        }

        return toWire ? units : utf16;
    }

    private string LineText(int line)
    {
        if (line < 0 || line >= document.LineCount)
            return string.Empty;
        var length = document.LineLength(line);
        return length <= 0
            ? string.Empty
            : document.Slice(new LspRange(new LspPosition(line, 0), new LspPosition(line, length)));
    }
}

public static class LspPositionEncodingParser
{
    public static LspPositionEncodingKind Parse(string? encoding)
        => encoding switch
        {
            "utf-8" => LspPositionEncodingKind.Utf8,
            "utf-32" => LspPositionEncodingKind.Utf32,
            _ => LspPositionEncodingKind.Utf16,
        };
}

file static class EncodingExtensions
{
    /** 整行在该编码下的码元数; 与 UTF-16 长度相等时说明这一行不需要换算。 */
    public static int UnitsInLine(this LspPositionEncodingKind encoding, string text)
        => encoding switch
        {
            LspPositionEncodingKind.Utf8 => Encoding.UTF8.GetByteCount(text),
            LspPositionEncodingKind.Utf32 => text.EnumerateRunes().Count(),
            _ => text.Length,
        };

    public static int UnitsIn(this LspPositionEncodingKind encoding, Rune rune)
        => encoding == LspPositionEncodingKind.Utf8 ? rune.Utf8SequenceLength : 1;
}
