using Dsh.Lsp.Client;
using Dsh.Lsp.Protocol;

namespace Dsh.Tests;

/**
 * 服务器声明 utf-8/utf-32 时, character 是那个编码下的码元数, 不是 UTF-16 下标。
 *
 * 这些用例锁的是换算本身: 出入两个方向都要能来回, 且纯 ASCII 行必须零变化。
 */
public sealed class LspWirePositionTests
{
    [Fact]
    public void Utf16Encoding_LeavesPositionsUnchanged()
    {
        var document = Document();
        var wire = new LspWirePositions(document, LspPositionEncodingKind.Utf16);
        var position = new LspPosition(1, 3);

        Assert.Equal(position, wire.ToWire(position));
        Assert.Equal(position, wire.FromWire(position));
    }

    [Fact]
    public void Utf8Encoding_CountsBytesInsteadOfUtf16Units()
    {
        // 第二行 "aé中b": a=1 字节, é=2, 中=3, b=1
        var document = Document();
        var wire = new LspWirePositions(document, LspPositionEncodingKind.Utf8);

        // UTF-16 下标 3 正好越过 "aé中", 对应 6 个 UTF-8 字节
        Assert.Equal(6, wire.ToWire(new LspPosition(1, 3)).Character);
        Assert.Equal(3, wire.FromWire(new LspPosition(1, 6)).Character);
    }

    [Fact]
    public void Utf32Encoding_CountsCodePointsInsteadOfUtf16Units()
    {
        // 第三行 "a😀b": emoji 在 UTF-16 占两个码元, 在 UTF-32 占一个
        var document = Document();
        var wire = new LspWirePositions(document, LspPositionEncodingKind.Utf32);

        // UTF-16 下标 3 越过整个 "a😀", 对应 2 个码点
        Assert.Equal(2, wire.ToWire(new LspPosition(2, 3)).Character);
        Assert.Equal(3, wire.FromWire(new LspPosition(2, 2)).Character);
    }

    [Fact]
    public void AsciiLines_AreIdenticalInEveryEncoding()
    {
        var document = Document();
        foreach (var encoding in Enum.GetValues<LspPositionEncodingKind>())
        {
            var wire = new LspWirePositions(document, encoding);
            var position = new LspPosition(0, 5);
            Assert.Equal(position, wire.ToWire(position));
            Assert.Equal(position, wire.FromWire(position));
        }
    }

    [Fact]
    public void RangesAndLengths_ConvertOnBothEnds()
    {
        var document = Document();
        var wire = new LspWirePositions(document, LspPositionEncodingKind.Utf8);

        var converted = wire.FromWire(new LspPosition(1, 0), 4);
        Assert.Equal(new LspPosition(1, 0), converted.Start);
        Assert.Equal(new LspPosition(1, 3), converted.End);
    }

    [Theory]
    [InlineData("utf-8", LspPositionEncodingKind.Utf8)]
    [InlineData("utf-32", LspPositionEncodingKind.Utf32)]
    [InlineData("utf-16", LspPositionEncodingKind.Utf16)]
    [InlineData(null, LspPositionEncodingKind.Utf16)]
    [InlineData("unknown", LspPositionEncodingKind.Utf16)]
    public void Parser_DefaultsToUtf16(string? encoding, LspPositionEncodingKind expected)
        => Assert.Equal(expected, LspPositionEncodingParser.Parse(encoding));

    private static LspDocument Document()
        => LspDocument.Create(
            "file:///wire.txt",
            "plaintext",
            "plain ascii line\naé中b\na😀b\n");
}
