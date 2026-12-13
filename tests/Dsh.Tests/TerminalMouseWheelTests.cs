using Dsh.Pty;
using Dsh.Tui;

namespace Dsh.Tests;

/**
 * 终端字节里的鼠标报文必须先翻成界面事件(滚轮/按下/拖动), 再交给窗格路由。
 *
 * 滚轮曾经被当成"左键按下": 报文里"滚了"放在高 16 位、低 16 位是 0, 按按键状态翻译就成了在指针处点一下,
 * 于是滚一下等于什么都没滚。
 */
public sealed class TerminalMouseWheelTests
{
    private const uint MouseWheeled = 0x0004;
    private const int WheelDelta = 120;

    [Fact]
    public void WheelUpAndDown_SurviveTheByteParser()
    {
        foreach (var (report, notches) in new[]
                 {
                     ("\u001b[<64;10;5M", 1),
                     ("\u001b[<65;10;5M", -1),
                 })
        {
            var events = new List<PtyMouseEvent>();
            var passthrough = new MouseReportParser().Push(System.Text.Encoding.ASCII.GetBytes(report), events);

            Assert.Empty(passthrough);
            var mouse = Assert.Single(events);
            Assert.True((mouse.EventFlags & MouseWheeled) != 0, "滚轮报文必须带 MOUSE_WHEELED 标记");
            Assert.Equal(WheelDelta * notches, (short)(mouse.ButtonState >> 16));
        }
    }

    [Fact]
    public void WheelReport_TurnsIntoWheelNotches_NotAClick()
    {
        var events = new List<PtyMouseEvent>();
        _ = new MouseReportParser().Push(System.Text.Encoding.ASCII.GetBytes("\u001b[<64;10;5M"), events);

        var mouse = StandardInputReader.MapMouse(events[0]);

        Assert.True(mouse.IsWheel, "滚轮必须识别成滚轮事件, 而不是按键");
        Assert.Equal(1, mouse.WheelDelta);
    }

    [Fact]
    public void LeftButtonReport_StaysAPress()
    {
        var events = new List<PtyMouseEvent>();
        _ = new MouseReportParser().Push(System.Text.Encoding.ASCII.GetBytes("\u001b[<0;10;5M"), events);

        var mouse = StandardInputReader.MapMouse(events[0]);

        Assert.False(mouse.IsWheel);
        Assert.True(mouse.Pressed);
    }
}
