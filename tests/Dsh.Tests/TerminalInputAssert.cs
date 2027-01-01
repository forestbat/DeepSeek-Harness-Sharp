using Dsh.Tui;

namespace Dsh.Tests;

/** 三个终端输入解析用例共用的断言: 孤立 ESC 必须先挂起再冲刷成 Esc 键 —— 契约与静默期由调用方决定。 */
internal static class TerminalInputAssert
{
    /**
     * 孤立 ESC 不许立刻当 Esc 键上报: 被读边界切开的鼠标报文(ESC 单独一段)会把剩下的 `[M`+3 / `[<…M`
     * 字节漏成键入文本。静默期由调用方用 TryFlushPendingEscape 冲刷成真正的 Esc 键。
     */
    public static void LoneEscapeIsHeldThenFlushedAsEscapeKey(TerminalInputParser parser)
    {
        parser.Append([0x1b]);

        Assert.True(parser.HasPendingEscape);
        Assert.False(parser.TryParse(out _));
        Assert.True(parser.TryFlushPendingEscape(out var escape));
        Assert.Equal(ConsoleKey.Escape, escape.Key.Key);
        Assert.False(parser.HasPendingEscape);
    }
}
