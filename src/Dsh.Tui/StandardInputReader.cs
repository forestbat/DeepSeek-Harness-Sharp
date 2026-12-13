using System.Net.Sockets;
using Dsh.Pty;
using System.Threading.Channels;

namespace Dsh.Tui;

/**
 * 标准输入的原始字节读取器: 键盘/粘贴字节直接来自本进程的终端, 与 Unix 的 fd 0 走同一个
 * TerminalInputParser, 因此 ESC[200~ 粘贴、CSI-u / modifyOtherKeys 修饰键、中文标点都是同一条解码路径。
 *
 * 为什么不读控制台记录: 记录是从终端字节翻译出来的二手形态, 实测这条路上中文引号/省略号这类东亚歧义标点、
 * 带修饰键的按键编码与括号粘贴标记都无法完整到达(表现就是"标点打不进去""Shift+Enter 没反应""多行粘贴变多条消息")。
 * 鼠标仍由代理注入控制台记录, 所以记录这一路只取鼠标事件。
 */
internal sealed class StandardInputReader : ITerminalInputSource
{
    /** 挂起的孤立 ESC 等这么久没有后续字节就当用户按了 Esc。 */
    private const int EscapeFlushMilliseconds = 30;

    /** 空闲时的读超时: 只为及时看到停止信号, 不影响延迟(有字节立刻返回)。 */
    private const int IdleReadMilliseconds = 250;

    private const int MouseRecordReadMilliseconds = 200;

    private readonly Stream _bytes;
    private readonly WindowsConsoleInputReader? _records;
    private readonly TerminalInputParser _parser = new();
    private readonly MouseReportParser _mouse = new();
    private readonly List<PtyMouseEvent> _mouseEvents = [];
    private readonly Channel<TerminalInputEvent> _ready = Channel.CreateUnbounded<TerminalInputEvent>();
    private readonly ManualResetEvent _signal = new(false);
    private readonly CancellationTokenSource _stop = new();
    private bool _wakePending;
    private bool _disposed;

    internal StandardInputReader(Stream bytes, WindowsConsoleInputReader? records)
    {
        _bytes = bytes;
        _records = records;
        _ = Task.Factory.StartNew(PumpBytes, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        if (records is not null)
            _ = Task.Factory.StartNew(PumpRecords, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
    }

    public bool EndOfStream { get; private set; }

    /** 输入是终端原始字节: 终端要按 kitty/modifyOtherKeys 编码修饰键时我们认得出(见 TerminalInputModes)。 */
    public bool DecodesEscapeSequences => true;

    /**
     * 从本进程的标准输入取终端原始字节。
     * 这条路上 ESC[200~ 粘贴、CSI-u / modifyOtherKeys 修饰键、中文标点与鼠标报文都走同一个 TerminalInputParser,
     * 与 Unix 的 fd 0 完全一致; 控制台记录只补鼠标(Win32 记录里的键无法完整表达修饰键与括号粘贴)。
     */
    internal static StandardInputReader? TryOpen(out string reason)
    {
        try
        {
            // 只用终端原始字节: 控制台记录里的键无法完整表达修饰键与括号粘贴, 鼠标也由 MouseReportParser 从字节里还原。
            reason = "";
            return new StandardInputReader(Console.OpenStandardInput(), records: null);
        }
        catch (Exception error)
        {
            reason = $"{error.GetType().Name}: {error.Message}";
            return null;
        }
    }

    public TerminalInputEvent? Read(int timeoutMs)
    {
        if (Volatile.Read(ref _wakePending))
        {
            Volatile.Write(ref _wakePending, false);
            return null;
        }

        if (_ready.Reader.TryRead(out var immediate))
            return immediate;
        _signal.WaitOne(timeoutMs);
        _signal.Reset();
        if (Volatile.Read(ref _wakePending))
        {
            Volatile.Write(ref _wakePending, false);
            return null;
        }

        return _ready.Reader.TryRead(out var next) ? next : null;
    }

    public void Wake()
    {
        Volatile.Write(ref _wakePending, true);
        _signal.Set();
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        _stop.Cancel();
        _signal.Set();
        _bytes.Dispose();
        _records?.Dispose();
        _ready.Writer.TryComplete();
        _signal.Dispose();
    }

    /** 终端字节泵: 按协议解码成按键/粘贴/鼠标事件; 读超时用来冲刷挂起的孤立 ESC。 */
    private void PumpBytes()
    {
        var buffer = new byte[4096];
        var timed = _bytes.CanTimeout;
        while (!_stop.IsCancellationRequested)
        {
            var timeout = _parser.HasPendingEscape ? EscapeFlushMilliseconds : IdleReadMilliseconds;
            if (timed)
            {
                try
                {
                    _bytes.ReadTimeout = timeout;
                }
                catch (InvalidOperationException)
                {
                    timed = false;
                }
            }

            int read;
            try
            {
                read = _bytes.Read(buffer, 0, buffer.Length);
            }
            catch (IOException error) when (error.InnerException is SocketException { SocketErrorCode: SocketError.TimedOut })
            {
                FlushPendingEscape();
                continue;
            }
            catch (Exception)
            {
                EndOfStream = true;
                _signal.Set();
                return;
            }

            if (read <= 0)
            {
                EndOfStream = true;
                _signal.Set();
                return;
            }

            // 先整条识别鼠标报文: 报文里的字节一个都不许落成"键入文本", 认出来的还原成鼠标事件。
            var rest = _mouse.Push(buffer.AsSpan(0, read), _mouseEvents);
            foreach (var mouse in _mouseEvents)
                Publish(TerminalInputEvent.FromMouse(MapMouse(mouse)));
            _mouseEvents.Clear();
            if (rest.Length > 0)
                _parser.Append(rest);
            while (_parser.TryParse(out var input))
                Publish(input);
        }
    }

    /**
     * Win32 位域 → 界面事件: 低 16 位是按键状态(bit0 左键), MOUSE_MOVED 表示拖动。
     *
     * 滚轮单独走一条: 报文里"滚了"放在高 16 位(带符号增量), 低 16 位是 0 —— 直接按按键状态翻译就成了
     * "左键按下", 滚一下等于在指针处点一下(正文里表现为完全没滚动)。
     */
    internal static TerminalMouseEvent MapMouse(PtyMouseEvent mouse)
    {
        if ((mouse.EventFlags & MouseWheeledFlag) != 0)
        {
            var delta = (short)(mouse.ButtonState >> 16);
            return new TerminalMouseEvent(mouse.X, mouse.Y, delta >= 0 ? WheelUpButton : WheelDownButton, true);
        }

        var button = (int)(mouse.ButtonState & 0xFFFF);
        return new TerminalMouseEvent(mouse.X, mouse.Y, button & 0x0F, Pressed: button != 0, IsMove: (mouse.EventFlags & MouseMovedFlag) != 0);
    }

    /** Win32 MOUSE_EVENT_FLAGS 里的 MOUSE_MOVED / MOUSE_WHEELED。 */
    private const uint MouseMovedFlag = 0x0001;

    private const uint MouseWheeledFlag = 0x0004;

    /** SGR 报文里滚轮的按钮号(与终端编码一致: 64 上 / 65 下)。 */
    private const int WheelUpButton = 64;

    private const int WheelDownButton = 65;

    /** 孤立 ESC 在读超时后当按键交出: 那说明后续字节没有跟上, 用户按的就是 Esc。 */
    private void FlushPendingEscape()
    {
        if (_parser.TryFlushPendingEscape(out var escape))
            Publish(escape);
    }

    /** 记录泵: 只转发鼠标(键盘与粘贴走字节旁路, 记录里那份是同一批按键的降级翻译)。 */
    private void PumpRecords()
    {
        var records = _records!;
        while (!_stop.IsCancellationRequested)
        {
            TerminalInputEvent? input;
            try
            {
                input = records.Read(MouseRecordReadMilliseconds);
            }
            catch (Exception)
            {
                return;
            }

            if (input is null)
            {
                if (records.EndOfStream)
                    return;
                continue;
            }

            if (input.Value.IsMouse)
                Publish(input.Value);
        }
    }

    private void Publish(TerminalInputEvent input)
    {
        _ready.Writer.TryWrite(input);
        _signal.Set();
    }
}





