using Dsh.Core;

namespace Dsh.Agent;

/// <summary>Shared remote execution session driver that coordinates router dispatch, bounded wait, steer, and cancellation.</summary>
public sealed class RemoteAgentExecutionSession : IAsyncDisposable
{
    private readonly IAgentExecutionRouter _router;
    private readonly CancellationTokenSource _ownAbort = new();
    private readonly CancellationTokenRegistration _parentRegistration;
    private readonly TaskCompletionSource<IAgentExecutionHandle> _handleReady = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly bool _cancelOnDispose;
    private IAgentExecutionHandle? _handle;
    private volatile bool _cancelled;
    private int _disposed;

    /// <summary>Initializes a remote execution session bound optionally to an external cancellation signal.</summary>
    public RemoteAgentExecutionSession(
        IAgentExecutionRouter router,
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

    /// <summary>Waits until the execution handle is created and sends a steering message.</summary>
    public async Task SendSteerAsync(string message)
    {
        try
        {
            var handle = await _handleReady.Task.WaitAsync(_ownAbort.Token).ConfigureAwait(false);
            await handle.SendAsync(message, AgentMessageIntent.Steer, cancellationToken: _ownAbort.Token).ConfigureAwait(false);
        }
        catch (Exception)
        {
            // Steering may race with completion or teardown.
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
        try
        {
            var handle = await _router.DispatchAsync(effectiveRequest, _ownAbort.Token).ConfigureAwait(false);
            Volatile.Write(ref _handle, handle);
            _handleReady.TrySetResult(handle);
            if (_cancelled || _ownAbort.IsCancellationRequested)
            {
                await BestEffortCancelAsync(handle).ConfigureAwait(false);
                throw new OperationCanceledException(_ownAbort.Token);
            }

            return await handle.WaitForCompletionAsync(_ownAbort.Token)
                .WaitAsync(effectiveTimeout, _ownAbort.Token)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            _handleReady.TrySetCanceled();
            if (Volatile.Read(ref _handle) is { } handle)
                await BestEffortCancelAsync(handle).ConfigureAwait(false);
            throw;
        }
        catch (Exception)
        {
            _handleReady.TrySetCanceled();
            throw;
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
        _ownAbort.Dispose();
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
