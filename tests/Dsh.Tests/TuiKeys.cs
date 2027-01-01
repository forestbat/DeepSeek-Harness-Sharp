using Dsh.Tui;

namespace Dsh.Tests;

/** TUI 测试的按键助手: 把 ConsoleKeyInfo 直接喂给 ChatWindow, 与真实键盘路径同一条。 */
internal static class TuiKeys
{
    /** 逐字符键入(不含修饰键)。 */
    public static void Type(ChatWindow chat, string text)
    {
        foreach (var character in text)
            chat.HandleKey(new ConsoleKeyInfo(character, ConsoleKey.NoName, false, false, false));
    }

    public static void Press(ChatWindow chat, ConsoleKey key)
        => chat.HandleKey(new ConsoleKeyInfo('\0', key, false, false, false));

    public static void PressCtrl(ChatWindow chat, ConsoleKey key)
        => chat.HandleKey(new ConsoleKeyInfo('\0', key, false, false, true));
}
