using Dsh.Tui;

namespace Dsh.Tests;

/** TUI 测试共用的画帧助手: 把 ChatWindow 按给定尺寸渲染到 CellGrid, 再折成逐行文本。 */
internal static class TuiFrame
{
    /** 泵空 UI 队列后在 100×30 终端上画一帧。 */
    public static void Draw(ChatWindow chat)
    {
        chat.DrainUi();
        var grid = new CellGrid(100, 30);
        chat.Draw(grid, LayoutEngine.Calculate(100, 30));
    }

    /** 按尺寸算布局后画一帧, 返回逐行文本(宽字符的续格换成空)。 */
    public static string Text(ChatWindow chat, int width = 120, int height = 40)
        => string.Join('\n', Lines(Grid(chat, LayoutEngine.Calculate(width, height), width, height)));

    /** 泵空 UI 队列后在给定布局上画一帧, 返回逐行文本。 */
    public static List<string> LayoutRows(ChatWindow chat, UiLayout layout)
    {
        chat.DrainUi();
        var grid = Grid(chat, layout,
            layout.Main.Width + layout.RightPanel.Width + 4,
            layout.Main.Height + layout.Input.Height + layout.Status.Height + 4);
        return Lines(grid);
    }

    /** 在给定布局上画到给定大小的格子并返回它。 */
    public static CellGrid Grid(ChatWindow chat, UiLayout layout, int width, int height)
    {
        var grid = new CellGrid(width, height);
        chat.Draw(grid, layout);
        return grid;
    }

    /** 逐行读回格子内容, 宽字符的续格换成空。 */
    public static List<string> Lines(CellGrid grid)
    {
        var lines = new List<string>(grid.Height);
        for (var y = 0; y < grid.Height; y++)
        {
            var chars = new char[grid.Width];
            for (var x = 0; x < grid.Width; x++)
                chars[x] = grid[x, y].Character;
            lines.Add(new string(chars).Replace("\0", ""));
        }
        return lines;
    }
}
