using Dsh.RemoteHost;
using Dsh.Workspace;

namespace Dsh.Tui;

/**
 * 窗格发布: 把本窗口的窗格目录与尾行送给宿主, 再把宿主排队的输入套用到本窗口。
 *
 * 会话与 agent 在宿主里, 所以 pane_list/pane_read/pane_send 也在宿主里; 窗格却只在本进程,
 * 于是走两条单向通道: 目录推上去(每秒一次, 内容没变就不发), 输入拖下来(长轮询, 到了就套用)。
 * 宿主不支持该能力时(连上的是不提供窗格工具的老宿主)不挂载, 窗格照常可用。
 */
internal sealed class PanePublisher : IDisposable
{
    /** 每窗格发布的行数上限: 工具读的是"最近这段", 不必把整份 transcript 搬进宿主。 */
    public const int MaxPublishedLines = 200;

    public static readonly TimeSpan PublishInterval = TimeSpan.FromSeconds(1);

    /** 一次长轮询的等待上限: 到点重开一轮, 让发布循环与连接状态都能正常收尾。 */
    private static readonly TimeSpan PollTimeout = TimeSpan.FromSeconds(30);

    private static readonly TimeSpan DisposeTimeout = TimeSpan.FromSeconds(2);

    private readonly IWorkspacePanes _panes;
    private readonly ChatWindow _window;
    private readonly CancellationTokenSource _stop = new();
    private readonly Task _publishLoop;
    private readonly Task _pollLoop;
    private int _lastHash;

    private PanePublisher(IWorkspacePanes panes, ChatWindow window)
    {
        _panes = panes;
        _window = window;
        _publishLoop = Task.Run(PublishLoopAsync);
        _pollLoop = Task.Run(PollLoopAsync);
    }

    /** 宿主提供窗格通道就挂上, 否则返回 null(窗格工具由宿主自己的能力决定)。 */
    public static PanePublisher? Mount(IWorkspaceHost? host, ChatWindow window)
        => host?.GetCapability<IWorkspacePanes>() is { } panes ? new PanePublisher(panes, window) : null;

    public string WindowId { get; } = $"w{Guid.NewGuid():N}";

    private async Task PublishLoopAsync()
    {
        try
        {
            while (!_stop.IsCancellationRequested)
            {
                await PublishOnceAsync().ConfigureAwait(false);
                await Task.Delay(PublishInterval, _stop.Token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    private async Task PublishOnceAsync()
    {
        try
        {
            var window = await SnapshotAsync().ConfigureAwait(false);
            var hash = Hash(window);
            if (hash == _lastHash)
                return;
            await _panes.PublishPanesAsync(window, _stop.Token).ConfigureAwait(false);
            _lastHash = hash;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception)
        {
            // 宿主暂时不可达: 下一拍重发, 发布失败不影响本进程的界面。
        }
    }

    private async Task<RemotePaneWindow> SnapshotAsync()
    {
        var panes = await _window.SnapshotPaneSnapshotsAsync(MaxPublishedLines).ConfigureAwait(false);
        return new RemotePaneWindow(WindowId, _window.AgentSessionId, [.. panes.Select(ToRemotePane)]);
    }

    private static RemotePane ToRemotePane(PaneSnapshot pane) => new(
        pane.Id,
        pane.Kind,
        pane.Title,
        pane.Focused,
        pane.SessionId,
        pane.PtyId,
        pane.Command,
        pane.Exited,
        pane.Lines);

    private async Task PollLoopAsync()
    {
        try
        {
            while (!_stop.IsCancellationRequested)
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token);
                timeout.CancelAfter(PollTimeout);
                var inputs = await _panes.PollPaneInputsAsync(WindowId, timeout.Token).ConfigureAwait(false);
                foreach (var input in inputs)
                    await ApplyAsync(input).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception)
        {
            // 连接断了: 发布循环会先失败, 这里同样退出, 宿主重连后由新的窗口实例重新发布。
        }
    }

    private async Task ApplyAsync(RemotePaneInput input)
    {
        try
        {
            await _window.DispatchAsync(() => _window.ApplyPaneInput(input.Kind, input.PaneId, input.Payload)).ConfigureAwait(false);
        }
        catch (InvalidOperationException)
        {
            // 窗格已经关掉: 丢弃这条输入, 不打断循环。
        }
    }

    private static int Hash(RemotePaneWindow window)
    {
        var hash = new HashCode();
        hash.Add(window.SessionId, StringComparer.Ordinal);
        foreach (var pane in window.Panes)
        {
            hash.Add(pane.Id);
            hash.Add(pane.Title, StringComparer.Ordinal);
            hash.Add(pane.Focused);
            hash.Add(pane.Exited);
            if (pane.Lines is not { } lines)
                continue;
            hash.Add(lines.Count);
            if (lines.Count > 0)
                hash.Add(lines[^1], StringComparer.Ordinal);
        }
        return hash.ToHashCode();
    }

    public void Dispose()
    {
        if (_stop.IsCancellationRequested)
            return;
        _stop.Cancel();
        using var retractTimeout = new CancellationTokenSource(DisposeTimeout);
        try
        {
            _panes.RetractPanesAsync(WindowId, retractTimeout.Token).GetAwaiter().GetResult();
        }
        catch (Exception)
        {
            // 宿主已断开或超时: 它那边的窗口表会随连接一并清掉。
        }
        try
        {
            Task.WhenAll(_publishLoop, _pollLoop).WaitAsync(DisposeTimeout).GetAwaiter().GetResult();
        }
        catch (Exception)
        {
            // 循环内部的取消与收尾超限均不阻断 TUI 退出。
        }
        _stop.Dispose();
    }
}
