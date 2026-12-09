using Dsh.Core;
using Dsh.Sdk;

namespace Dsh.Tui;

/**
 * 只读子代理查看窗格: 绑定一个子会话, 跟踪渲染其事件流, 底部提供 Parent/Prev/Next 兄弟导航。
 * 不持有输入缓冲; 除导航键外的按键由 ChatWindow 继续路由到主交互窗格。
 */
internal sealed class SubagentPane : ITuiPane
{
    private const int FooterHeight = 1;

    private readonly ChatWindow _window;
    private readonly ScrollWheel _wheel = new();
    private readonly SubagentDirectory _directory;
    private Session _session;
    private int _wrapVersion = -1;
    private int _wrapWidth = -1;
    private List<string>? _wrapLines;

    public SubagentPane(ChatWindow window, int id, Session session, SubagentDirectory directory, IDisposable? lifetime = null)
    {
        _window = window;
        _directory = directory;
        _session = session;
        _lifetime = lifetime;
        Id = id;
        ReplayEvents();
    }

    /** 会话视图的生命周期(客户端的投影要在这里断开); 本地会话由 store 持有, 传 null。 */
    private IDisposable? _lifetime;

    public int Id { get; }

    public TuiPaneKind Kind => TuiPaneKind.Subagent;

    public Session Session => _session;

    private TranscriptRenderer Renderer { get; set; } = new();

    private long RenderedSeq { get; set; }

    public bool StickToBottom { get; set; } = true;

    public int ScrollOffset { get; set; }

    public string PaneTitle => $"子代理 {Label}";

    public string StatusText => "子代理查看: </> 兄弟 - ^ 父会话 - Esc 关闭";

    private string Label => SubagentDescriptorPayload.IdentityOf(_session)?.Label ?? _session.Id.Value;

    /** 窗格目录/读取工具用的稳定标签(与页脚展示的 Label 同一来源)。 */
    internal string SubagentLabel => Label;

    public IReadOnlyList<string> SnapshotLines() => Renderer.SnapshotLines();

    public bool HasOverlay => false;

    public void DrawOverlay(CellGrid grid, ConsoleRect rect)
    {
    }

    public void ProcessSessionEvent(SessionEvent sessionEvent, bool replay = false)
    {
        if (sessionEvent.Seq < RenderedSeq)
            return;
        RenderedSeq = sessionEvent.Seq + 1;
        Renderer.AppendSessionEvent(sessionEvent, replay);
    }

    /** 按日志整段重画(与回退同一入口): 事件被收掉或整体换号之后, 界面必须与日志重新对齐。 */
    public void RedrawFromLog()
    {
        RenderedSeq = 0;
        ReplayEvents();
    }

    public void ReplayEvents()
    {
        // 子代理转录整段回放: 行缓冲有驻留上限(超了从头部裁), 所以这里不必自己限定窗口,
        // 用户往上滚就能看到子代理最早的输出。
        foreach (var sessionEvent in _session.SnapshotEvents())
            ProcessSessionEvent(sessionEvent, replay: true);
    }

    public bool HandleKey(ConsoleKeyInfo key)
    {
        switch (key.Key)
        {
            case ConsoleKey.LeftArrow:
                GoSibling(-1);
                return true;
            case ConsoleKey.RightArrow:
                GoSibling(1);
                return true;
            case ConsoleKey.UpArrow:
                GoParent();
                return true;
            case ConsoleKey.Escape:
                _window.CloseSubagentView(this);
                return true;
            case ConsoleKey.Home:
                StickToBottom = false;
                ScrollOffset = 0;
                return true;
            case ConsoleKey.End:
                ScrollOffset = 0;
                StickToBottom = true;
                return true;
            default:
                return false;
        }
    }

    /** 只读子会话窗格不参与折叠交互。 */
    public bool TryToggleFoldAt(int cellY, ConsoleRect rect) => false;

    public void HandleMouseWheel(float delta)
    {
        var lines = _wheel.Scroll(delta);
        if (lines > 0)
        {
            StickToBottom = false;
            ScrollOffset = Math.Max(0, ScrollOffset - lines);
        }
        else if (lines < 0)
        {
            ScrollOffset += -lines;
        }
    }

    public void DrawTranscript(CellGrid grid, ConsoleRect rect)
    {
        if (rect.Width <= 0 || rect.Height <= 0)
            return;

        var bodyHeight = Math.Max(0, rect.Height - FooterHeight);
        if (bodyHeight > 0)
            DrawBody(grid, new ConsoleRect(rect.X, rect.Y, rect.Width, bodyHeight));
        DrawFooter(grid, new ConsoleRect(rect.X, rect.Bottom - 1, rect.Width, 1));
    }

    private void DrawBody(CellGrid grid, ConsoleRect rect)
    {
        var wrapped = Wrapped(rect.Width);
        var maxOffset = Math.Max(0, wrapped.Count - rect.Height);
        if (StickToBottom)
            ScrollOffset = maxOffset;
        ScrollOffset = Math.Clamp(ScrollOffset, 0, maxOffset);
        for (var row = 0; row < rect.Height; row++)
        {
            var index = ScrollOffset + row;
            if (index >= wrapped.Count)
                break;
            CellText.Draw(grid, rect.X, rect.Y + row, wrapped[index]);
        }
    }

    private void DrawFooter(CellGrid grid, ConsoleRect rect)
    {
        if (rect.Width <= 0 || rect.Height <= 0)
            return;
        var state = _window.IsLive(_session.Id) ? "* live" : "o ended";
        CellText.Draw(
            grid,
            rect.X,
            rect.Y,
            $"子代理 {Label} [{state}]{SiblingPosition()} - ◀/> 兄弟 - ^ 父会话 - Esc 关闭",
            AnsiColor.Default,
            AnsiColor.Default,
            CellStyle.Dim);
    }

    /** 兄弟序号对齐 kilocode SubagentFooter 的 N of M; 根级或无兄弟时不显示。 */
    private string SiblingPosition()
    {
        if (_session.Header.ParentSession is not { } parentId)
            return "";
        var siblings = _directory.Children(parentId);
        if (siblings.Count <= 1)
            return "";
        for (var index = 0; index < siblings.Count; index++)
        {
            if (siblings[index].Id == _session.Id)
                return $" - 兄弟 {index + 1}/{siblings.Count}";
        }
        return "";
    }

    private IReadOnlyList<string> Wrapped(int width)
    {
        var version = Renderer.Version;
        if (_wrapLines is not null && _wrapVersion == version && _wrapWidth == width)
            return _wrapLines;

        var lines = new List<string>();
        for (var index = 0; index < Renderer.LineCount; index += 1)
            ChatPane.WrapSingleLine(new string(Renderer.LineSpan(index)), width, lines);
        var tail = Renderer.TailSpan;
        if (tail.Length > 0)
            ChatPane.WrapSingleLine(new string(tail), width, lines);
        if (lines.Count == 0)
            lines.Add("");

        _wrapLines = lines;
        _wrapVersion = version;
        _wrapWidth = width;
        return lines;
    }

    private void GoParent()
    {
        if (_session.Header.ParentSession is not { } parentId)
            return;
        if (_window.TryOpenSession(parentId) is { } parent && SubagentDescriptorPayload.IdentityOf(parent) is not null)
            NavigateTo(parent);
        else
            _window.CloseSubagentView(this, parentId);
    }

    private void GoSibling(int step)
    {
        if (_session.Header.ParentSession is not { } parentId)
            return;
        var siblings = _directory.Children(parentId);
        if (siblings.Count <= 1)
            return;
        var index = -1;
        for (var position = 0; position < siblings.Count; position++)
        {
            if (siblings[position].Id == _session.Id)
            {
                index = position;
                break;
            }
        }
        if (index < 0)
            return;
        var target = siblings[(index + step + siblings.Count) % siblings.Count];
        if (_window.TryOpenSession(target.Id) is { } session)
            NavigateTo(session);
    }

    private void NavigateTo(Session session)
    {
        _session = session;
        Renderer = new TranscriptRenderer(_window.MaintenancePresenter);
        RenderedSeq = 0;
        ScrollOffset = 0;
        StickToBottom = true;
        _wrapLines = null;
        _wrapVersion = -1;
        _wrapWidth = -1;
        ReplayEvents();
    }

    /** 关窗即断开这条投影: 远端会话的订阅与登记都在 Lifetime 里, 不释放就一直在收事件。 */
    public void Dispose()
    {
        _lifetime?.Dispose();
        _lifetime = null;
    }
}
