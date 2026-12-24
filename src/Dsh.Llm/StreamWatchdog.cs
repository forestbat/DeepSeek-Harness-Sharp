namespace Dsh.Llm;

/**
 * 给流式响应加 idle 与 lifetime 两个上界:
 * idle 每个 chunk 重置(含思考 delta), lifetime 只累计"阻塞在上游等待"的时间、不重置, 专抓滴流式永不完成的流。
 * 支持在首个 chunk 之前的文件上传阶段通过 `SuspendCurrent()` 暂停计时, 上传完成后恢复。
 * 超时取消底层请求并产出一个可重试的 Timeout finish; 调用方取消时直接结束, 由调用链按取消处理。
 */
public sealed class StreamWatchdog : IDisposable
{
    private enum TimeoutKind
    {
        None,
        Idle,
        Lifetime,
    }

    private static readonly AsyncLocal<StreamWatchdog?> Active = new();

    private readonly LlmStreamLimits _limits;
    private readonly CancellationToken _user;
    private readonly CancellationTokenSource _linked;
    private readonly Lock _gate = new();
    private readonly TaskCompletionSource<TimeoutKind> _timeoutSignal = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly CancellationTokenRegistration _userCancelRegistration;
    private readonly Timer _idleTimer;
    private readonly Timer _lifetimeTimer;
    private long _remainingLifetimeMs;
    private long _lifetimeArmedAtMs;
    private int _suspendDepth;
    private bool _idleArmed;
    private bool _disposed;
    private TimeoutKind _timedOut;

    public StreamWatchdog(LlmStreamLimits limits, CancellationToken user)
    {
        _limits = limits;
        _user = user;
        _linked = CancellationTokenSource.CreateLinkedTokenSource(user);
        _remainingLifetimeMs = limits.MaxLifetimeMs;
        _idleTimer = new Timer(static state => ((StreamWatchdog)state!).OnIdleTimer(), this, Timeout.Infinite, Timeout.Infinite);
        _lifetimeTimer = new Timer(static state => ((StreamWatchdog)state!).OnLifetimeTimer(), this, Timeout.Infinite, Timeout.Infinite);
        _userCancelRegistration = user.Register(static state => ((StreamWatchdog)state!).OnUserCanceled(), this);
    }

    /** 传给适配器的令牌: 超时或用户取消都会经它中止底层请求。 */
    public CancellationToken Token => _linked.Token;

    /** Temporarily suspends outer idle/lifetime timers while pre-stream file uploads run under their own upload budget. */
    public static IDisposable SuspendCurrent()
    {
        var current = Active.Value;
        return current is null || !current.AcquireSuspend()
            ? NoopDisposable.Instance
            : new SuspendLease(current);
    }

    public async IAsyncEnumerable<StreamChunk> Guard(IAsyncEnumerable<StreamChunk> source)
    {
        var previous = Active.Value;
        Active.Value = this;
        var enumerator = source.GetAsyncEnumerator(Token);
        Task? outstanding = null;
        try
        {
            ArmLifetime();
            while (true)
            {
                ArmIdle();
                var move = enumerator.MoveNextAsync().AsTask();
                var winner = await Task.WhenAny(move, _timeoutSignal.Task);
                if (winner == move)
                {
                    DisarmIdle();
                    bool has;
                    string? cancelTimeout = null;
                    try
                    {
                        has = await move;
                    }
                    catch (OperationCanceledException) when (Token.IsCancellationRequested)
                    {
                        has = false;
                        if (!_user.IsCancellationRequested)
                            cancelTimeout = TryReadTimeoutDetail();
                    }
                    if (cancelTimeout is not null)
                    {
                        yield return new StreamChunk.Finish(new FinishReason.Error(new LlmFailure(cancelTimeout, LlmFailureCodes.Timeout)));
                        yield break;
                    }
                    if (!has)
                        yield break;
                    yield return enumerator.Current;
                    continue;
                }
                outstanding = move;
                Observe(move);
                var kind = await _timeoutSignal.Task;
                if (_user.IsCancellationRequested || kind == TimeoutKind.None)
                    yield break;
                var detail = TimeoutMessage(kind);
                yield return new StreamChunk.Finish(new FinishReason.Error(new LlmFailure(detail, LlmFailureCodes.Timeout)));
                yield break;
            }
        }
        finally
        {
            Active.Value = previous;
            await ReleaseAsync(enumerator, outstanding);
        }
    }

    private void ArmLifetime()
    {
        if (_limits.MaxLifetimeMs <= 0)
            return;
        lock (_gate)
        {
            if (_disposed || _timedOut != TimeoutKind.None || _suspendDepth > 0 || _remainingLifetimeMs <= 0)
                return;
            _lifetimeArmedAtMs = Environment.TickCount64;
            _lifetimeTimer.Change(_remainingLifetimeMs, Timeout.Infinite);
        }
    }

    private void ArmIdle()
    {
        if (_limits.IdleTimeoutMs <= 0)
            return;
        lock (_gate)
        {
            if (_disposed || _timedOut != TimeoutKind.None)
                return;
            _idleArmed = true;
            if (_suspendDepth == 0)
                _idleTimer.Change(_limits.IdleTimeoutMs, Timeout.Infinite);
        }
    }

    private void DisarmIdle()
    {
        lock (_gate)
        {
            _idleArmed = false;
            if (!_disposed)
                _idleTimer.Change(Timeout.Infinite, Timeout.Infinite);
        }
    }

    private bool AcquireSuspend()
    {
        lock (_gate)
        {
            if (_disposed || _timedOut != TimeoutKind.None)
                return false;
            if (_suspendDepth == 0)
            {
                _idleTimer.Change(Timeout.Infinite, Timeout.Infinite);
                if (_limits.MaxLifetimeMs > 0)
                {
                    _lifetimeTimer.Change(Timeout.Infinite, Timeout.Infinite);
                    if (_lifetimeArmedAtMs > 0)
                    {
                        var elapsed = Math.Max(0L, Environment.TickCount64 - _lifetimeArmedAtMs);
                        _remainingLifetimeMs = Math.Max(1L, _remainingLifetimeMs - elapsed);
                        _lifetimeArmedAtMs = 0;
                    }
                }
            }
            _suspendDepth += 1;
            return true;
        }
    }

    private void ReleaseSuspend()
    {
        lock (_gate)
        {
            if (_suspendDepth <= 0)
                return;
            _suspendDepth -= 1;
            if (_suspendDepth > 0 || _disposed || _timedOut != TimeoutKind.None)
                return;
            if (_idleArmed && _limits.IdleTimeoutMs > 0)
                _idleTimer.Change(_limits.IdleTimeoutMs, Timeout.Infinite);
            if (_limits.MaxLifetimeMs > 0 && _remainingLifetimeMs > 0)
            {
                _lifetimeArmedAtMs = Environment.TickCount64;
                _lifetimeTimer.Change(_remainingLifetimeMs, Timeout.Infinite);
            }
        }
    }

    private void OnIdleTimer() => TriggerTimeout(TimeoutKind.Idle);

    private void OnLifetimeTimer() => TriggerTimeout(TimeoutKind.Lifetime);

    private void TriggerTimeout(TimeoutKind kind)
    {
        lock (_gate)
        {
            if (_disposed || _suspendDepth > 0 || _timedOut != TimeoutKind.None)
                return;
            if (kind == TimeoutKind.Idle && !_idleArmed)
                return;
            _timedOut = kind;
            _idleTimer.Change(Timeout.Infinite, Timeout.Infinite);
            _lifetimeTimer.Change(Timeout.Infinite, Timeout.Infinite);
        }
        _linked.Cancel();
        _timeoutSignal.TrySetResult(kind);
    }

    private void OnUserCanceled()
    {
        lock (_gate)
        {
            if (_disposed)
                return;
            _idleTimer.Change(Timeout.Infinite, Timeout.Infinite);
            _lifetimeTimer.Change(Timeout.Infinite, Timeout.Infinite);
        }
        _timeoutSignal.TrySetResult(TimeoutKind.None);
    }

    private string? TryReadTimeoutDetail()
    {
        TimeoutKind kind;
        lock (_gate)
            kind = _timedOut;
        return kind == TimeoutKind.None ? null : TimeoutMessage(kind);
    }

    private string TimeoutMessage(TimeoutKind kind)
        => kind == TimeoutKind.Lifetime
            ? $"stream exceeded the {_limits.MaxLifetimeMs}ms lifetime cap"
            : $"stream produced no data for {_limits.IdleTimeoutMs}ms";

    private sealed class SuspendLease(StreamWatchdog owner) : IDisposable
    {
        private int _disposed;
        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
                owner.ReleaseSuspend();
        }
    }

    private sealed class NoopDisposable : IDisposable
    {
        public static readonly NoopDisposable Instance = new();
        public void Dispose() { }
    }

    /** 编译器的异步迭代器在有未决 MoveNextAsync 时释放会抛 NotSupportedException, 并且不跑上游 finally。
     *  超时路径上的 move 随令牌取消落定, 落定后再释放; 上游无视取消时把释放交给后台任务后立即返回, 绝不阻塞收尾。 */
    private static ValueTask ReleaseAsync(IAsyncEnumerator<StreamChunk> enumerator, Task? outstanding)
    {
        if (outstanding is null || outstanding.IsCompleted)
            return enumerator.DisposeAsync();
        _ = ReleaseWhenSettledAsync(enumerator, outstanding);
        return ValueTask.CompletedTask;
    }

    private static async Task ReleaseWhenSettledAsync(IAsyncEnumerator<StreamChunk> enumerator, Task outstanding)
    {
        try
        {
            await outstanding;
        }
        catch (Exception)
        {
            // 上游的取消/错误已在超时路径上处理, 这里只等它可以被释放
        }
        try
        {
            await enumerator.DisposeAsync();
        }
        catch (Exception)
        {
            // 释放发生在收尾路径, 已没有可报告的对象
        }
    }

    private static void Observe(Task task)
        => _ = task.ContinueWith(
            static completed => { _ = completed.Exception; },
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed)
                return;
            _disposed = true;
            _idleTimer.Dispose();
            _lifetimeTimer.Dispose();
        }
        _userCancelRegistration.Dispose();
        _linked.Cancel();
        _linked.Dispose();
        _timeoutSignal.TrySetCanceled();
    }
}
