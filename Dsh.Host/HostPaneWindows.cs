using System.Threading.Channels;
using Dsh.RemoteHost;

namespace Dsh.Host;

/**
 * 窗格目录的宿主侧投影: UI 进程把窗格快照推上来, 宿主据此回答 pane_list/pane_read, 并把 pane_send 的输入排队等它取走。
 *
 * 窗格本体(控件、滚动位置、终端的字节流)始终只在 UI 进程里; 这里存的是一份可读副本与一个回程队列,
 * 所以宿主重启不会带走任何窗格状态, UI 重连后重新发布一遍即可。
 */
internal sealed class HostPaneWindows : IRemotePaneBackend
{
    private sealed class Window(string windowId)
    {
        public string WindowId { get; } = windowId;
        public string? SessionId { get; set; }
        public IReadOnlyList<RemotePane> Panes { get; set; } = [];
        public Channel<RemotePaneInput> Inputs { get; } = Channel.CreateUnbounded<RemotePaneInput>(
            new UnboundedChannelOptions { SingleReader = true });
    }

    private readonly Dictionary<string, Window> _windows = new(StringComparer.Ordinal);
    private readonly Lock _gate = new();

    /** 是否有 UI 窗口发布了窗格: 没有发布者时窗格工具从工具表里消失, 无 UI 的宿主不必为它付上下文。 */
    public bool HasWindows
    {
        get
        {
            lock (_gate)
                return _windows.Count > 0;
        }
    }

    /** 当前所有窗口发布的窗格(工具读取用): 每次发布覆盖式替换, 读到的总是一份完整快照。 */
    public IReadOnlyList<RemotePaneWindow> Snapshot()
    {
        lock (_gate)
            return [.. _windows.Values.Select(window => new RemotePaneWindow(window.WindowId, window.SessionId, window.Panes))];
    }

    /** 找拥有该窗格的窗口: 同一窗口内 Id 唯一, 跨窗口会重复, 因此可带窗口名消歧。 */
    public RemotePaneWindow? FindWindow(int paneId, string? windowId)
    {
        lock (_gate)
        {
            foreach (var window in _windows.Values)
            {
                if (windowId is not null && !string.Equals(window.WindowId, windowId, StringComparison.Ordinal))
                    continue;
                if (window.Panes.Any(pane => pane.Id == paneId))
                    return new RemotePaneWindow(window.WindowId, window.SessionId, window.Panes);
            }
            return null;
        }
    }

    public void PublishPanes(RemotePaneWindow window)
    {
        lock (_gate)
        {
            // 发布方每次带全量目录; 复用已有窗口的队列, 免得在途输入随发布一起丢掉。
            if (!_windows.TryGetValue(window.WindowId, out var existing))
            {
                existing = new Window(window.WindowId);
                _windows[window.WindowId] = existing;
            }
            existing.SessionId = window.SessionId;
            existing.Panes = window.Panes;
        }
    }

    public void RetractPanes(string windowId)
    {
        lock (_gate)
        {
            if (_windows.Remove(windowId, out var window))
                window.Inputs.Writer.TryComplete();
        }
    }

    /**
     * 长轮询: 有积压就立刻返回(一次把队列取空), 没有就等到下一批或客户端取消。
     * 客户端把 poll 当作空闲循环, 取消是它的正常收尾, 因此按空结果返回而不是抛错。
     */
    public async Task<IReadOnlyList<RemotePaneInput>> PollPaneInputsAsync(string windowId, CancellationToken cancellationToken)
    {
        Window? window;
        lock (_gate)
            _windows.TryGetValue(windowId, out window);
        if (window is null)
            return [];
        try
        {
            while (true)
            {
                var batch = Drain(window);
                if (batch.Count > 0)
                    return batch;
                if (!await window.Inputs.Reader.WaitToReadAsync(cancellationToken).ConfigureAwait(false))
                    return [];
            }
        }
        catch (OperationCanceledException)
        {
            return [];
        }
    }

    private static List<RemotePaneInput> Drain(Window window)
    {
        var batch = new List<RemotePaneInput>();
        while (window.Inputs.Reader.TryRead(out var input))
            batch.Add(input);
        return batch;
    }

    public string? QueuePaneInput(int paneId, string kind, string payload)
    {
        lock (_gate)
        {
            foreach (var window in _windows.Values)
            {
                if (!window.Panes.Any(pane => pane.Id == paneId))
                    continue;
                window.Inputs.Writer.TryWrite(new RemotePaneInput(paneId, kind, payload));
                return window.WindowId;
            }
            return null;
        }
    }
}
