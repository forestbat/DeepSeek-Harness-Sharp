using Dsh.Core;

namespace Dsh.Agent;

/// <summary>Shared remote execution session driver that coordinates router dispatch, bounded wait, steer, and cancellation.</summary>
public sealed class RemoteAgentExecutionSession : IAsyncDisposable
{
    private readonly AgentExecutionRouter _router;
    private readonly CancellationTokenSource _ownAbort = new();
    private readonly CancellationTokenRegistration _parentRegistration;
    private readonly TaskCompletionSource<IAgentExecutionHandle> _handleReady = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly bool _cancelOnDispose;
    private IAgentExecutionHandle? _handle;
    private Task? _lateCleanupTask;
    private volatile bool _cancelled;
    private int _settled;
    private int _disposed;

    /// <summary>Initializes a remote execution session bound optionally to an external cancellation signal.</summary>
    public RemoteAgentExecutionSession(
        AgentExecutionRouter router,
        CancellationToken parentSignal = default,
        bool bindParentSignal = true,
        bool cancelOnDispose = false)
    {
        ArgumentNullException.ThrowIfNull(router);
        _router = router;
        _cancelOnDispose = cancelOnDispose;
        if (bindParentSignal && parentSignal.CanBeCanceled)
        {
            _parentRegistration = parentSignal.Register(Cancel);
        }
    }

    /// <summary>Gets whether cancellation has been requested for this execution session.</summary>
    public bool IsCancellationRequested => _cancelled || _ownAbort.IsCancellationRequested;

    /// <summary>Requests cooperative cancellation of dispatch and the active remote handle.</summary>
    public void Cancel()
    {
        if (Volatile.Read(ref _disposed) != 0)
            return;
        _cancelled = true;
        try
        {
            _ownAbort.Cancel();
        }
        catch (ObjectDisposedException)
        {
            return;
        }
        if (Volatile.Read(ref _handle) is { } handle)
            _ = BestEffortCancelAsync(handle);
    }

    /// <summary>Waits until the execution handle is created and sends a steering message, returning false if cancelled or already settled.</summary>
    public async Task<bool> SendSteerAsync(string message)
    {
        if (_handleReady.Task.IsFaulted)
        {
            await _handleReady.Task.ConfigureAwait(false);
        }

        if (_cancelled || _ownAbort.IsCancellationRequested || _handleReady.Task.IsCanceled || Volatile.Read(ref _settled) != 0)
            return false;

        IAgentExecutionHandle handle;
        try
        {
            handle = await _handleReady.Task.WaitAsync(_ownAbort.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (_ownAbort.IsCancellationRequested || _handleReady.Task.IsCanceled)
        {
            return false;
        }

        if (_cancelled || _ownAbort.IsCancellationRequested || Volatile.Read(ref _settled) != 0)
            return false;

        try
        {
            await handle.SendAsync(message, AgentMessageIntent.Steer, cancellationToken: _ownAbort.Token).ConfigureAwait(false);
            return true;
        }
        catch (OperationCanceledException) when (_ownAbort.IsCancellationRequested)
        {
            return false;
        }
    }

    /// <summary>Dispatches the request through the router and waits within the bounded execution timeout.</summary>
    public async Task<AgentExecutionSnapshot> DispatchAndWaitAsync(
        AgentDispatchRequest request,
        TimeSpan? waitTimeout = null)
    {
        ArgumentNullException.ThrowIfNull(request);
        var effectiveTimeout = waitTimeout ?? request.WaitTimeout ?? AgentExecutionHandlePolling.DefaultWaitTimeout;
        var effectiveRequest = request.WaitTimeout is null && waitTimeout is not null
            ? request with { WaitTimeout = waitTimeout }
            : request;
        var deadlineCts = CancellationTokenSource.CreateLinkedTokenSource(_ownAbort.Token);
        if (effectiveTimeout != Timeout.InfiniteTimeSpan)
            deadlineCts.CancelAfter(effectiveTimeout);
        Task<IAgentExecutionHandle>? dispatchTask = null;
        Task<AgentExecutionSnapshot>? waitTask = null;
        var ctsOwnershipTransferred = false;
        try
        {
            dispatchTask = _router.DispatchAsync(effectiveRequest, deadlineCts.Token);
            var handle = effectiveTimeout == Timeout.InfiniteTimeSpan
                ? await dispatchTask.ConfigureAwait(false)
                : await dispatchTask.WaitAsync(effectiveTimeout, _ownAbort.Token).ConfigureAwait(false);
            Volatile.Write(ref _handle, handle);
            _handleReady.TrySetResult(handle);
            if (_cancelled || _ownAbort.IsCancellationRequested)
            {
                await BestEffortCancelAsync(handle).ConfigureAwait(false);
                throw new OperationCanceledException(_ownAbort.Token);
            }

            waitTask = handle.WaitForCompletionAsync(deadlineCts.Token);
            return effectiveTimeout == Timeout.InfiniteTimeSpan
                ? await waitTask.ConfigureAwait(false)
                : await waitTask.WaitAsync(effectiveTimeout, _ownAbort.Token).ConfigureAwait(false);
        }
        catch (TimeoutException error)
        {
            deadlineCts.Cancel();
            ctsOwnershipTransferred = FailBeforeHandleOrCancel(error, dispatchTask, waitTask, deadlineCts);
            if (Volatile.Read(ref _handle) is { } handle)
                await BestEffortCancelAsync(handle).ConfigureAwait(false);
            throw;
        }
        catch (OperationCanceledException) when (!_ownAbort.IsCancellationRequested && effectiveTimeout != Timeout.InfiniteTimeSpan)
        {
            var timeoutError = new TimeoutException($"Timed out waiting for remote agent execution (target {effectiveRequest.TargetId ?? "unknown"}) after {effectiveTimeout}.");
            deadlineCts.Cancel();
            ctsOwnershipTransferred = FailBeforeHandleOrCancel(timeoutError, dispatchTask, waitTask, deadlineCts);
            if (Volatile.Read(ref _handle) is { } handle)
                await BestEffortCancelAsync(handle).ConfigureAwait(false);
            throw timeoutError;
        }
        catch (OperationCanceledException)
        {
            _handleReady.TrySetCanceled(_ownAbort.Token);
            ctsOwnershipTransferred = TrackLateCleanup(dispatchTask, waitTask, deadlineCts);
            if (Volatile.Read(ref _handle) is { } handle)
                await BestEffortCancelAsync(handle).ConfigureAwait(false);
            throw;
        }
        catch (Exception error)
        {
            deadlineCts.Cancel();
            ctsOwnershipTransferred = FailBeforeHandleOrCancel(error, dispatchTask, waitTask, deadlineCts);
            throw;
        }
        finally
        {
            Interlocked.Exchange(ref _settled, 1);
            if (!ctsOwnershipTransferred)
                deadlineCts.Dispose();
        }
    }

    /// <summary>Cancels and disposes owned execution resources.</summary>
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;
        _cancelled = true;
        await _parentRegistration.DisposeAsync().ConfigureAwait(false);
        await _ownAbort.CancelAsync().ConfigureAwait(false);
        if (Volatile.Read(ref _handle) is { } handle)
        {
            if (_cancelOnDispose)
                await BestEffortCancelAsync(handle).ConfigureAwait(false);
            try
            {
                await handle.DisposeAsync().ConfigureAwait(false);
            }
            catch (Exception)
            {
                // Best-effort cleanup during teardown.
            }
        }
        if (Volatile.Read(ref _lateCleanupTask) is { } lateCleanup)
        {
            try
            {
                await lateCleanup.WaitAsync(TimeSpan.FromMilliseconds(200)).ConfigureAwait(false);
            }
            catch (Exception)
            {
                // Bounded grace for cooperative late dispatch or wait teardown before releasing _ownAbort.
            }
        }
        _ownAbort.Dispose();
    }

    private bool FailBeforeHandleOrCancel(
        Exception error,
        Task<IAgentExecutionHandle>? dispatchTask,
        Task<AgentExecutionSnapshot>? waitTask,
        CancellationTokenSource deadlineCts)
    {
        _handleReady.TrySetException(error);
        return TrackLateCleanup(dispatchTask, waitTask, deadlineCts);
    }

    private bool TrackLateCleanup(
        Task<IAgentExecutionHandle>? dispatchTask,
        Task<AgentExecutionSnapshot>? waitTask,
        CancellationTokenSource deadlineCts)
    {
        if (Volatile.Read(ref _handle) is null && dispatchTask is not null)
        {
            Volatile.Write(ref _lateCleanupTask, CleanupLateHandleAsync(dispatchTask, deadlineCts));
            return true;
        }
        if (waitTask is not null && !waitTask.IsCompleted)
        {
            Volatile.Write(ref _lateCleanupTask, DisposeCtsWhenCompletedAsync(waitTask, deadlineCts));
            return true;
        }
        return false;
    }

    private static async Task CleanupLateHandleAsync(Task<IAgentExecutionHandle> dispatchTask, CancellationTokenSource deadlineCts)
    {
        try
        {
            var lateHandle = await dispatchTask.ConfigureAwait(false);
            await BestEffortCancelAsync(lateHandle).ConfigureAwait(false);
            try
            {
                await lateHandle.DisposeAsync().ConfigureAwait(false);
            }
            catch (Exception)
            {
                // Best-effort cleanup when late dispatch settles after abort or timeout.
            }
        }
        catch (Exception)
        {
            // Dispatch itself failed or honored cancellation before creating a handle.
        }
        finally
        {
            deadlineCts.Dispose();
        }
    }

    private static async Task DisposeCtsWhenCompletedAsync(Task task, CancellationTokenSource deadlineCts)
    {
        try
        {
            await task.ConfigureAwait(false);
        }
        catch (Exception)
        {
            // Best-effort observation of remaining wait before releasing its linked CancellationTokenSource.
        }
        finally
        {
            deadlineCts.Dispose();
        }
    }

    private static async Task BestEffortCancelAsync(IAgentExecutionHandle handle)
    {
        try
        {
            await handle.CancelAsync(CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception)
        {
            // Best-effort remote cancellation when caller aborts or disposes.
        }
    }
}
