using System.Diagnostics;
using Dsh.RemoteHost;
using Dsh.Transport;

namespace Dsh.Fleet;

/**
 * The single connection a client keeps to one machine; every session on that machine shares it.
 * A background loop connects (deploying first when needed), keeps the link alive with a heartbeat, and reconnects with exponential backoff after a drop.
 * Each connection starts with ordered Host snapshots, then applies their changes without another query or replay cache.
 * The last authoritative projections remain visible while the machine is not connected.
 */
public sealed class MachineConnection : IWorkspaceMachine
{
    private readonly FleetOptions _options;
    private readonly Lock _gate = new();
    private readonly Dictionary<string, RemoteSessionSummary> _sessions = new(StringComparer.Ordinal);
    private RemotePendingList _pending = new([], []);
    private RemoteNotifyPage? _notifications;
    private readonly RemoteHostSubscriptions _subscriptions;
    private readonly CancellationTokenSource _lifetime = new();
    private readonly TaskCompletionSource _settled = new(TaskCreationOptions.RunContinuationsAsynchronously);
    /** 触顶后停在离线, 一次用户动作放行一轮; 容量 1 让连点不会攒出多轮重连。 */
    private readonly SemaphoreSlim _retry = new(0, 1);
    /** 是否正停在上限之后: 只有这时才接受"重新开始一轮"。 */
    private volatile bool _parked;
    private TaskCompletionSource<HostLease> _connected = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private string? _commandPath;
    private Task? _loop;
    private bool _forceRedeploy;
    private bool _autoRedeployUsed;

    public MachineConnection(MachineSpec machine, FleetOptions options)
    {
        Machine = machine;
        Network = new FleetNetwork(this);
        _options = options;
        // 订阅在后台自己转, 不能由它反复把上限清零; 只有用户发起的等待才允许重新开始一轮。
        _subscriptions = new RemoteHostSubscriptions(token => WaitInternalAsync(token), _lifetime.Token);
    }

    public MachineSpec Machine { get; }

    public IWorkspaceMachineNetwork Network { get; }

    public MachineConnectionState State { get; private set; } = MachineConnectionState.Offline;

    /** The last failure, or the deployment step in progress. */
    public string? Detail { get; private set; }

    public HostInfo? Info { get; private set; }

    public HostHelloResponse? Hello { get; private set; }

    /** The ssh process of the current link (SSH machines only). */
    internal Process? LinkProcess { get; private set; }

    public event Action<IWorkspaceMachine>? StateChanged;

    public event Action<IWorkspaceMachine>? SessionsChanged;

    public event Action<IWorkspaceMachine>? SubagentsChanged;

    public event Action<IWorkspaceMachine>? PendingChanged;

    public event Action<IWorkspaceMachine, RemoteNotificationChange?>? NotificationsChanged;

    public RemoteNotifyPage? Notifications
    {
        get
        {
            lock (_gate)
                return _notifications;
        }
    }

    public int UnreadNotifications => Notifications?.UnreadCount ?? 0;

    public IReadOnlyList<RemoteSessionSummary> Sessions
    {
        get
        {
            lock (_gate)
                return [.. _sessions.Values];
        }
    }

    public RemotePendingList Pending
    {
        get
        {
            lock (_gate)
                return _pending;
        }
    }

    public void Start() => _loop ??= RunAsync(_lifetime.Token);

    /** 放行一轮重连: 只有确实停在上限之后才有效, 因此后台轮询不会把上限顶穿。 */
    public void RequestReconnect()
    {
        if (!_parked)
            return;
        try
        {
            if (_retry.CurrentCount == 0)
                _retry.Release();
        }
        catch (Exception error) when (error is SemaphoreFullException or ObjectDisposedException)
        {
        }
    }

    /** Completes once the first attempt has connected, failed, or ended during disposal. */
    public Task WaitSettledAsync(CancellationToken cancellationToken) => _settled.Task.WaitAsync(cancellationToken);

    /** 用户发起的等待: 若机器停在上限之后, 这一次等待会先放行一轮重连。 */
    public Task<HostLease> WaitConnectedAsync(CancellationToken cancellationToken)
        => WaitInternalAsync(cancellationToken, userInitiated: true);

    /** 后台订阅用: 只等, 不复位上限, 否则轮询会把"不再无限重连"这条规则架空。 */
    private Task<HostLease> WaitInternalAsync(CancellationToken cancellationToken, bool userInitiated = false)
    {
        if (userInitiated)
            RequestReconnect();
        lock (_gate)
            return _connected.Task.WaitAsync(cancellationToken);
    }

    async Task<WorkspaceHostLease> IWorkspaceMachine.WaitConnectedAsync(CancellationToken cancellationToken)
    {
        var lease = await WaitConnectedAsync(cancellationToken).ConfigureAwait(false);
        return new(lease.Client, lease.Lifetime, lease.Closed);
    }

    /** Borrows only the currently published lease; never waits for a future reconnect. */
    internal HostLease? CurrentLease
    {
        get
        {
            lock (_gate)
                return _connected.Task.IsCompletedSuccessfully ? _connected.Task.Result : null;
        }
    }

    /** Captures the published connection and its Host identity under the same lock. */
    internal (HostLease Lease, HostInfo Info)? CurrentHostLease
    {
        get
        {
            lock (_gate)
                return _connected.Task.IsCompletedSuccessfully && Info is { } info
                    ? (_connected.Task.Result, info) : null;
        }
    }

    /** 每个读者使用共享 RemoteHost 续订语义，不保存另一份历史或去重记忆。 */
    public IAsyncEnumerable<RemoteSessionEvent> SubscribeAsync(string sessionId, long fromSeq, CancellationToken cancellationToken)
        => _subscriptions.SubscribeAsync(sessionId, fromSeq, cancellationToken);


    /**
     * Attaches to a PTY across reconnections: after a drop the next link attaches again and the host starts over with a full-screen snapshot.
     * Returns when the PTY ends; fails when the host does not know the PTY (for example it exited while the machine was unreachable).
     */
    public Task AttachPtyAsync(string ptyId, Stream input, Stream output, CancellationToken cancellationToken,
        Func<IWorkspaceHost, CancellationToken, Task>? prepare = null)
        => _subscriptions.AttachPtyAsync(ptyId, input, output, cancellationToken, prepare);


    public async ValueTask DisposeAsync()
    {
        await _lifetime.CancelAsync().ConfigureAwait(false);
        try
        {
            if (_loop is { } loop)
                await loop.ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // Disposing while an attempt is still connecting cancels it; that ended FleetClient.DisposeAsync before the other machines were released.
        }
        finally
        {
            _settled.TrySetResult();
            _lifetime.Dispose();
            _retry.Dispose();
        }
    }

    private async Task RunAsync(CancellationToken cancellationToken)
    {
        var failures = 0;
        var everConnected = false;
        while (!cancellationToken.IsCancellationRequested)
        {
            // A reconnect keeps showing why the previous link dropped until the new attempt settles.
            SetState(everConnected ? MachineConnectionState.Reconnecting : MachineConnectionState.Connecting, everConnected ? Detail : null);
            var link = await TryOpenAsync(cancellationToken).ConfigureAwait(false);
            if (link is null)
                failures++;
            else
            {
                // 只有报错或心跳超时才算失败: 用户/LLM 随时可能断开, 正常结束不该消耗重连次数。
                failures = await ServeAsync(link, cancellationToken).ConfigureAwait(false) ? failures + 1 : 0;
                everConnected |= State == MachineConnectionState.Connected;
            }

            SetState(_options.AutoReconnect && everConnected ? MachineConnectionState.Reconnecting : MachineConnectionState.Offline, Detail);
            _settled.TrySetResult();
            if (!_options.AutoReconnect)
                break;
            if (_options.ReconnectMaxAttempts > 0 && failures >= _options.ReconnectMaxAttempts)
            {
                // 连续失败触顶: 停下密集重连, 只留"用户动作"与"低频探测"两条回来的路。
                // 先置标志再公告状态: 看到"已停止重试"的调用方那一刻就应该能放行下一轮。
                _parked = true;
                SetState(MachineConnectionState.Offline, $"连续 {failures} 次重连失败，已停止重试（{Detail}）");
                _options.Log?.Warn("%s", $"machine {Machine.Name}: parked after {failures} consecutive failures; probe every {_options.ReconnectProbeInterval}");
                try
                {
                    await WaitForNextRoundAsync(cancellationToken).ConfigureAwait(false);
                }
                finally
                {
                    _parked = false;
                }
                _options.Log?.Info("%s", $"machine {Machine.Name}: starting another reconnect round");
                failures = 0;
                continue;
            }
            if (!await DelayAsync(_options.Backoff(failures), cancellationToken).ConfigureAwait(false))
                break;
        }

        SetState(MachineConnectionState.Offline, Detail);
    }

    /** 触顶后等两条之一: 用户放行一轮, 或低频探测到点; 探测间隔配 0 时只有用户能唤醒。 */
    private async Task WaitForNextRoundAsync(CancellationToken cancellationToken)
    {
        var probe = _options.ReconnectProbeInterval;
        if (probe <= TimeSpan.Zero)
        {
            await _retry.WaitAsync(cancellationToken).ConfigureAwait(false);
            return;
        }
        using var round = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var retry = _retry.WaitAsync(round.Token);
        var timer = Task.Delay(probe, round.Token);
        await Task.WhenAny(retry, timer).ConfigureAwait(false);
        // 让输掉的那一边退出等待: 用户先放行时不留一个到点就重复触发一轮的计时器。
        await round.CancelAsync().ConfigureAwait(false);
        try
        {
            await Task.WhenAll(retry, timer).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }
    }

    private async Task<HostLink?> TryOpenAsync(CancellationToken cancellationToken)
    {
        try
        {
            if (Machine.IsLocal)
                return await HostLink.OpenLocalAsync(Machine, _options, cancellationToken).ConfigureAwait(false);
            if (Machine.IsShare)
            {
                var shareCommandPath = await ResolveCommandPathAsync(cancellationToken).ConfigureAwait(false);
                return await HostLink.OpenShareAsync(Machine, shareCommandPath, _options, cancellationToken).ConfigureAwait(false);
            }
            var commandPath = await ResolveCommandPathAsync(cancellationToken).ConfigureAwait(false);
            return await HostLink.OpenSshAsync(Machine, commandPath, _options, cancellationToken).ConfigureAwait(false);
        }
        catch (HostProtocolMismatchException error)
        {
            _commandPath = null;
            if (error.RemoteIsNewer)
            {
                SetState(MachineConnectionState.Offline, $"客户端协议 v{error.LocalVersion} 过旧，远端为 v{error.RemoteVersion}；请升级本机 dsharp");
                return null;
            }
            if (_options.Deploy.AutoDeploy && !_autoRedeployUsed)
            {
                _autoRedeployUsed = true;
                return await RedeployAndOpenAsync(cancellationToken).ConfigureAwait(false);
            }
            SetState(MachineConnectionState.Offline, error.Message);
            return null;
        }
        // A cancelled attempt can also fail with its own error: an ssh killed by the cancellation exits with 255, which surfaced from DisposeAsync.
        catch (Exception error) when (error is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            // The deployed path may be stale (removed or replaced); resolve it again on the next attempt.
            _commandPath = null;
            SetState(MachineConnectionState.Offline, error.Message);
            return null;
        }
    }

    private async Task<HostLink?> RedeployAndOpenAsync(CancellationToken cancellationToken)
    {
        try
        {
            _forceRedeploy = true;
            var commandPath = await ResolveCommandPathAsync(cancellationToken).ConfigureAwait(false);
            return await HostLink.OpenSshAsync(Machine, commandPath, _options, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception error) when (error is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            SetState(MachineConnectionState.Offline, error.Message);
            return null;
        }
    }

    /** The remote dsharp to run: deploy or upgrade it when automatic deployment is on, otherwise use whatever the probe finds (null falls back to PATH or the remote directory). */
    private async Task<string?> ResolveCommandPathAsync(CancellationToken cancellationToken)
    {
        if (_commandPath is not null)
            return _commandPath;
        if (_options.Deploy.AutoDeploy)
        {
            var force = _forceRedeploy;
            _forceRedeploy = false;
            SetState(MachineConnectionState.Deploying, force ? "协议不兼容，正在重新部署…" : null);
            var deployed = await new RemoteDsharpInstaller(new SshTransport(Machine, _options.SshTransportAdapter), _options.SshTransportAdapter).EnsureAsync(
                _options.Deploy, step => SetState(MachineConnectionState.Deploying, step), cancellationToken, _options.ArchiveFactory, force,
                localProxy: _options.LocalProxy, localHome: _options.LocalHome).ConfigureAwait(false);
            return _commandPath = deployed.CommandPath;
        }

        try
        {
            return _commandPath = (await new RemoteDsharpInstaller(new SshTransport(Machine, _options.SshTransportAdapter), _options.SshTransportAdapter).InspectAsync(cancellationToken).ConfigureAwait(false)).CommandPath;
        }
        catch (NotSupportedException)
        {
            return null;
        }
    }

    /** Publishes the lease only after all provided domains supplied their initial authoritative projection. */
    /** 返回 true 表示这次连接以报错或心跳超时结束, 应计入连续失败; 正常断开返回 false。 */
    private async Task<bool> ServeAsync(HostLink link, CancellationToken cancellationToken)
    {
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task[] pumps = [];
        var failed = false;
        var heartbeatsLost = false;
        try
        {
            var opened = Stopwatch.StartNew();
            Info = await WithinAsync(link.Client.InfoAsync(lifetime.Token), "host.info", _options.HandshakeTimeout, lifetime.Token).ConfigureAwait(false);
            Hello = link.Client.Hello;
            var projections = StartPumps(link, lifetime.Token);
            pumps = projections.Pumps;
            var ended = Task.WhenAny(pumps);
            if (await WithinAsync(Task.WhenAny(projections.Ready, ended), "its initial projection", _options.ReadyTimeout, lifetime.Token).ConfigureAwait(false) == ended)
            {
                await (await ended.ConfigureAwait(false)).ConfigureAwait(false);
                throw new IOException("host connection ended before its initial projection");
            }
            await projections.Ready.ConfigureAwait(false);
            Publish(new HostLease(link.Client, lifetime.Token, closed.Task), link.Process);
            _options.Log?.Info("%s", $"machine {Machine.Name}: ready in {opened.ElapsedMilliseconds} ms (host {Info?.HostVersion} {Info?.Platform})");
            await (await ended.ConfigureAwait(false)).ConfigureAwait(false);
            heartbeatsLost = projections.Watch.IsCompletedSuccessfully && projections.Watch.Result;
            Detail = heartbeatsLost ? "host stopped answering heartbeats" : "connection lost";
            _options.Log?.Warn("%s", $"machine {Machine.Name}: link ended ({Detail})");
        }
        catch (Exception error) when (!cancellationToken.IsCancellationRequested)
        {
            Detail = error.Message;
            failed = true;
        }
        finally
        {
            Unpublish();
            await lifetime.CancelAsync().ConfigureAwait(false);
            closed.TrySetResult();
            await link.DisposeAsync().ConfigureAwait(false);
            await Task.WhenAll(pumps).ConfigureAwait(false);
        }
        return failed || heartbeatsLost;
    }

    private (Task[] Pumps, Task Ready, Task<bool> Watch) StartPumps(HostLink link, CancellationToken cancellationToken)
    {
        var client = link.Client;
        if (!client.Supports(HostProtocol.SessionRegistryCapability) || !client.Supports(HostProtocol.PendingBroadcastCapability))
            throw new NotSupportedException("the Host does not provide core session and pending projections");
        var hasNotifications = client.Supports(NotificationsProtocol.Capability);
        var ready = new Task[hasNotifications ? 3 : 2];
        var pumps = new Task[ready.Length + 2];
        (pumps[0], ready[0]) = StartPump(client.PendingChangesAsync(cancellationToken), change => ReplacePending(change.Pending));
        (pumps[1], ready[1]) = StartPump(client.HostSessionChangesAsync(cancellationToken), ApplySession);
        if (hasNotifications)
            (pumps[2], ready[2]) = StartPump(client.Notifications.NotificationChangesAsync(cancellationToken), ApplyNotifications);
        else
            ApplyNotifications(null);
        // 子代理推送没有"初始快照"这一步: 它的第一条可能永远不来(没有子代理就什么都不发),
        // 所以它只当数据来源, 不参与"连接已就绪"的判定 —— 否则老宿主上会永远等在就绪上。
        (pumps[^2], _) = StartPump(client.SubagentChangesAsync(cancellationToken), ApplySubagent);
        var watch = WatchAsync(link, cancellationToken);
        pumps[^1] = watch;
        return (pumps, Task.WhenAll(ready), watch);
    }

    private static (Task Pump, Task Ready) StartPump<T>(IAsyncEnumerable<T> source, Action<T> apply)
    {
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        return (PumpAsync(source, apply, ready), ready.Task);
    }

    private static async Task PumpAsync<T>(IAsyncEnumerable<T> source, Action<T> apply, TaskCompletionSource ready)
    {
        try
        {
            await foreach (var item in source.ConfigureAwait(false))
            {
                apply(item);
                ready.TrySetResult();
            }
        }
        catch (Exception error) when (error is OperationCanceledException or IOException or ObjectDisposedException)
        {
            if (!ready.Task.IsCompleted)
                ready.TrySetException(error);
        }
        finally
        {
            if (!ready.Task.IsCompleted)
                ready.TrySetException(new EndOfStreamException("host projection ended before its initial snapshot"));
        }
    }

    /**
     * Returns when the ssh process exits, the host keeps missing heartbeats, or the client is shutting down.
     * 返回 true 表示连续心跳探测都失败(超时或报错), 这是需要计入连续失败的断线原因。
     */
    private async Task<bool> WatchAsync(HostLink link, CancellationToken cancellationToken)
    {
        var exited = link.Exited;
        var limit = Math.Max(1, _options.HeartbeatFailureLimit);
        var missed = 0;
        while (!cancellationToken.IsCancellationRequested)
        {
            var tick = Task.Delay(_options.HeartbeatInterval, cancellationToken);
            if (await Task.WhenAny(tick, exited).ConfigureAwait(false) == exited || tick.IsCanceled)
                return false;
            var started = Stopwatch.StartNew();
            if (await PingAsync(link.Client, cancellationToken).ConfigureAwait(false))
            {
                if (missed > 0)
                    _options.Log?.Info("%s", $"machine {Machine.Name}: heartbeat back after {missed} miss(es) in {started.ElapsedMilliseconds} ms");
                else if (started.Elapsed >= _options.HeartbeatTimeout / 2)
                    _options.Log?.Info("%s", $"machine {Machine.Name}: slow heartbeat {started.ElapsedMilliseconds} ms");
                missed = 0;
                continue;
            }
            missed++;
            _options.Log?.Warn("%s", $"machine {Machine.Name}: heartbeat {missed}/{limit} failed after {started.ElapsedMilliseconds} ms");
            if (missed >= limit)
                return true;
        }
        return false;
    }

    /** 单次心跳只判"这一次有没有回话"; 连续多少次算断链由 WatchAsync 按 HeartbeatFailureLimit 决定。 */
    private async Task<bool> PingAsync(RemoteHostClient client, CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(_options.HeartbeatTimeout);
        try
        {
            await client.PingAsync(timeout.Token).ConfigureAwait(false);
            return true;
        }
        catch (Exception error) when (error is OperationCanceledException or IOException or JsonRpcException or StreamJsonRpc.RemoteRpcException or ObjectDisposedException)
        {
            return false;
        }
    }

    /** 等一步在 deadline 内完成: 超时报出是哪一步, 而不是让调用方无限等或误以为是连接断了。 */
    private static async Task<T> WithinAsync<T>(Task<T> step, string what, TimeSpan timeout, CancellationToken cancellationToken)
    {
        try
        {
            return await step.WaitAsync(timeout, cancellationToken).ConfigureAwait(false);
        }
        catch (TimeoutException error)
        {
            throw new IOException($"host did not answer {what} within {timeout.TotalSeconds:F0}s", error);
        }
    }

    private void Publish(HostLease lease, Process? process)
    {
        lock (_gate)
            _connected.TrySetResult(lease);
        LinkProcess = process;
        _autoRedeployUsed = false;
        SetState(MachineConnectionState.Connected, null);
        _settled.TrySetResult();
    }

    private void Unpublish()
    {
        lock (_gate)
        {
            if (_connected.Task.IsCompleted)
                _connected = new TaskCompletionSource<HostLease>(TaskCreationOptions.RunContinuationsAsynchronously);
        }

        LinkProcess = null;
    }

    private static async Task<bool> DelayAsync(TimeSpan delay, CancellationToken cancellationToken)
    {
        try
        {
            await Task.Delay(delay, cancellationToken).ConfigureAwait(false);
            return true;
        }
        catch (OperationCanceledException)
        {
            return false;
        }
    }

    private void SetState(MachineConnectionState state, string? detail)
    {
        var previous = State;
        State = state;
        Detail = detail;
        if (previous != state)
            _options.Log?.Info("%s", $"machine {Machine.Name}: {previous} -> {state}{(detail is null ? "" : $" ({detail})")}");
        StateChanged?.Invoke(this);
    }

    private void ApplySession(RemoteSessionChange change)
    {
        lock (_gate)
        {
            if (change.Snapshot is { } snapshot)
            {
                _sessions.Clear();
                foreach (var session in snapshot)
                    _sessions[session.SessionId] = session;
            }
            if (change.Session is { } updated)
            {
                if (updated.Deleted)
                    _sessions.Remove(updated.SessionId);
                else
                    _sessions[updated.SessionId] = updated;
            }
        }
        SessionsChanged?.Invoke(this);
    }

    /** 子代理树变了: 与 SessionsChanged 分开报, 只有真正关心子树的地方(会话页的子代理面板)会重建。 */
    private void ApplySubagent(RemoteSubagentChange change) => SubagentsChanged?.Invoke(this);

    private void ApplyNotifications(RemoteNotificationChange? change)
    {
        lock (_gate)
            _notifications = change?.Page;
        NotificationsChanged?.Invoke(this, change);
    }

    private void ReplacePending(RemotePendingList pending)
    {
        lock (_gate)
            _pending = pending;
        PendingChanged?.Invoke(this);
    }
}
