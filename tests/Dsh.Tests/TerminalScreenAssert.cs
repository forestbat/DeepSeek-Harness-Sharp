using Dsh.Pty;
using Dsh.Tui;

namespace Dsh.Tests;

/** 落屏断言: 把 AnsiRenderer 的输出喂进生产 VT 屏(VtScreen)之后, 逐格与 CellGrid 比对。 */
internal static class TerminalScreenAssert
{
    /**
     * 网格的期望值按落屏映射(宽字符续格为空, 界面自绘符号换成等宽 ASCII —— 见 TerminalSafeGlyphs),
     * 屏幕侧把宽字符续格的 '\0' 读成空格; 一格不对就报出前三行差异的坐标与前后的值。
     */
    public static void MatchesGrid(VtScreen screen, CellGrid grid)
    {
        var mismatches = new List<string>();
        for (var y = 0; y < grid.Height; y++)
        {
            var row = screen.Row(y);
            for (var x = 0; x < grid.Width; x++)
            {
                var raw = grid[x, y].Character;
                var expected = raw == '\0' ? ' ' : TerminalSafeGlyphs.AsciiSafe(raw);
                var actual = row[x].Character == '\0' ? ' ' : row[x].Character;
                if (expected != actual)
                    mismatches.Add($"({x},{y}): expected '{expected}' but was '{actual}'");
            }
        }
        Assert.True(mismatches.Count == 0, string.Join('\n', mismatches.Take(10)));
    }
}
