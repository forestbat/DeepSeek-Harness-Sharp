using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using Dsh.Pty;

namespace Dsh.RemoteHost;

/**
 * host.pty.* 的托管: PTY 由 host 进程自己持有。
 *
 * 每个连接 attach 时各开一条订阅(首帧是整屏快照, 多端互不抢字节); host 自己再为每个 PTY 保持一条订阅,
 * 用于跟踪活动时间与退出码, 并同步到会话登记表。
 * 代价写在 `plans/会话库与宿主拓扑-2026-12-08.md` §4.3: host 重启会带走它的终端子进程。
 */
public sealed class HostPtySessions(HostSessionRegistry registry, string? harnessHome) : IAsyncDisposable
{
    /** 远端终端由 GUI/Web 的 VT 控件显示: 声明 xterm 兼容真彩终端, systemd 等无终端环境起的 host 自身没有 TERM。 */
    private static readonly IReadOnlyDictionary<string, string?> TerminalEnvironment = new Dictionary<string, string?>
    {
        ["TERM"] = "xterm-256color",
        ["COLORTERM"] = "truecolor",
    };

    private readonly PtyHost _ptys = new();
    private readonly ConcurrentDictionary<string, PtySessionSubscription> _watchers = new(StringComparer.Ordinal);
    private readonly CancellationTokenSource _lifetime = new();

    public Task<string> StartAsync(RemotePtyStartRequest request, string workingDirectory, CancellationToken cancellationToken)
        => LaunchAsync(request, workingDirectory, HostSessionKinds.Terminal, null, request.Environment, cancellationToken);

    /** Starts a scoped PTY with pre-resolved working directory and explicit environment overrides (null removes sensitive keys). */
    public Task<string> StartAsync(
        RemotePtyStartRequest request,
        string workingDirectory,
        IReadOnlyDictionary<string, string?> environmentOverrides,
        CancellationToken cancellationToken)
        => LaunchAsync(request, workingDirectory, HostSessionKinds.Terminal, null, null, cancellationToken, environmentOverrides);

    /** Starts an external agent's TUI; status reflects the process, not guesses from screen text. */
    public Task<string> StartAgentAsync(
        RemotePtyStartRequest request,
        string workingDirectory,
        string agentKind,
        IReadOnlyDictionary<string, string>? environment,
        CancellationToken cancellationToken)
        => LaunchAsync(request, workingDirectory, HostSessionKinds.External, agentKind, environment, cancellationToken);

    private async Task<string> LaunchAsync(
        RemotePtyStartRequest request,
        string workingDirectory,
        string kind,
        string? agentKind,
        IReadOnlyDictionary<string, string>? environment,
        CancellationToken cancellationToken,
        IReadOnlyDictionary<string, string?>? environmentOverrides = null)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var variables = environmentOverrides is not null
            ? new Dictionary<string, string?>(environmentOverrides, StringComparer.OrdinalIgnoreCase)
            : new Dictionary<string, string?>(TerminalEnvironment);
        foreach (var (name, value) in environment ?? new Dictionary<string, string>())
            variables[name] = value;
        var session = await _ptys.StartAsync(new PtyStartInfo
        {
            FileName = request.FileName,
            Arguments = [.. request.Arguments],
            WorkingDirectory = workingDirectory,
            Environment = variables,
            Home = harnessHome,
            Columns = request.Columns ?? 80,
            Rows = request.Rows ?? 24,
        }, cancellationToken: cancellationToken).ConfigureAwait(false);
        var id = session.Id.Value;
        if (!request.Unlisted)
        {
            var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            registry.Register(new RemoteSessionSummary(
                id, kind, agentKind, workingDirectory, request.Title ?? session.Command, HostSessionStatuses.Running, now, now, 0, null),
                kind == HostSessionKinds.External ? new HostAgentLaunch(request.FileName, request.Arguments, environment) : null);
            await registry.FlushAsync().ConfigureAwait(false);
        }
        Watch(session);
        return id;
    }

    /** 任何连接的输入都写进 host 持有的那个 PTY。 */
    public async Task WriteAsync(string ptyId, byte[] data, CancellationToken cancellationToken)
    {
        var session = Require(ptyId);
        await session.WriteAsync(data, cancellationToken).ConfigureAwait(false);
    }

    public Task ResizeAsync(string ptyId, int columns, int rows, CancellationToken cancellationToken)
    {
        Require(ptyId).Resize(rows, columns);
        return Task.CompletedTask;
    }

    /** 结束 PTY 里的进程; 目标状态已经成立(进程早退)时不是失败。 */
    public async Task StopAsync(string ptyId, CancellationToken cancellationToken)
    {
        if (_ptys.Get(ptyId) is { } session)
            await session.StopAsync().ConfigureAwait(false);
        Forget(ptyId);
        registry.MarkExited(ptyId, _ptys.Get(ptyId)?.ExitCode);
    }

    /** 删除一个终端会话: 先结束进程, 再把它从登记里摘掉。 */
    public async Task DeleteAsync(string ptyId, CancellationToken cancellationToken)
    {
        await StopAsync(ptyId, cancellationToken).ConfigureAwait(false);
        await _ptys.StopAsync(ptyId).ConfigureAwait(false);
        registry.Remove(ptyId);
    }

    /** 记录目录: 旧版 daemon 留下的启动记录仍在这个位置, 删除会话时一并清掉。 */
    private string? RecordRoot() => harnessHome is { Length: > 0 } home
        ? Path.Combine(home, "run")
        : null;

    /** 连接已有 PTY: 首帧是整屏快照, 已退出会话在快照后以 Eof 结束; 不存在则在订阅时失败。 */
    public Task<RemoteHostStream<RemotePtyOutput>> AttachAsync(string ptyId, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var subscription = Require(ptyId).Subscribe();
        return Task.FromResult(new RemoteHostStream<RemotePtyOutput>(
            StreamAsync(ptyId, subscription, cancellationToken), () =>
            {
                subscription.Dispose();
                return ValueTask.CompletedTask;
            }));
    }

    /**
     * host 重启后的对账: 终端子进程随 host 一起结束, 因此登记表里的终端一律标成已退出。
     * 记录本身留着, 用户还能看到"这里曾经有一个终端"。
     */
    public Task RestoreAsync(CancellationToken cancellationToken)
    {
        foreach (var terminal in registry.List().Where(session => session.Kind is HostSessionKinds.Terminal or HostSessionKinds.External))
            registry.MarkExited(terminal.SessionId, null);
        return Task.CompletedTask;
    }

    /** host 退出即结束它持有的全部 PTY。 */
    public async ValueTask DisposeAsync()
    {
        await _lifetime.CancelAsync().ConfigureAwait(false);
        foreach (var watcher in _watchers.Values)
            watcher.Dispose();
        _watchers.Clear();
        _ptys.Dispose();
        _lifetime.Dispose();
    }

    /** 本 host 持有的 PTY(诊断与测试核对尺寸/存活用)。 */
    public IReadOnlyList<PtySessionInfo> List() => _ptys.List();

    /** Reads up to MaxLines of visible text from a live PTY screen without interrupting active subscribers. */
    public IReadOnlyList<string>? TryReadLines(string ptyId, int maxLines = 120)
        => _ptys.Get(ptyId)?.ReadTextLines(maxLines);

    private PtySession Require(string ptyId)
        => _ptys.Get(ptyId) ?? throw new InvalidOperationException($"PTY session not found: {ptyId}");

    /** host 自己那条订阅: 输出即活动; 订阅结束即 PTY 退出。 */
    private void Watch(PtySession session)
    {
        var subscription = session.Subscribe();
        _watchers[session.Id.Value] = subscription;
        _ = FollowAsync(session, subscription);
    }

    private async Task FollowAsync(PtySession session, PtySessionSubscription subscription)
    {
        var id = session.Id.Value;
        try
        {
            await foreach (var _ in subscription.Output.ReadAllAsync(_lifetime.Token).ConfigureAwait(false))
                registry.Touch(id, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        }
        catch (OperationCanceledException)
        {
            return;
        }
        Forget(id);
        if (_lifetime.IsCancellationRequested)
            return;
        // Wait for process reaping so ExitCode is populated before publishing Exited to clients.
        try
        {
            await session.WaitForExitAsync(_lifetime.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return;
        }
        catch (InvalidOperationException)
        {
        }
        registry.MarkExited(id, session.ExitCode);
    }

    private void Forget(string id)
    {
        if (_watchers.TryRemove(id, out var watcher))
            watcher.Dispose();
    }

    private static async IAsyncEnumerable<RemotePtyOutput> StreamAsync(
        string ptyId,
        PtySessionSubscription subscription,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        await foreach (var chunk in subscription.Output.ReadAllAsync(cancellationToken).ConfigureAwait(false))
            yield return new RemotePtyOutput(ptyId, Convert.ToBase64String(chunk), false);
        yield return new RemotePtyOutput(ptyId, "", true);
    }
}

