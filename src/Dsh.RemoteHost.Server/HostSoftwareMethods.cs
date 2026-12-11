using Dsh.RemoteHost.Rpc;
using Dsh.RemoteHost.Share;
using Dsh.Transport;
using StreamJsonRpc;
using StreamJsonRpc.Protocol;

namespace Dsh.RemoteHost;

/** host.software.* requests and streaming run progress notifications. */
internal sealed class HostSoftwareMethods(
    IRemoteSoftwareBackend backend,
    Func<HostShareAccessRequest, HostShareAccessGrant> authorize,
    Func<IHostPush?> pushAccessor,
    CancellationToken lifetime)
    : ISoftwareRpc, IAsyncDisposable
{
    private readonly object _gate = new();
    private readonly Dictionary<string, RunOperation> _runs = new(StringComparer.Ordinal);
    private bool _disposed;

    public async Task<RemoteSoftwareEnsureResult> EnsureAsync(RemoteSoftwareEnsureRequest request, CancellationToken cancellationToken)
    {
        _ = authorize(HostShareAccessRequest.OwnerRequired);
        return await backend.EnsureAsync(request.InstallIfMissing, progress: null, cancellationToken).ConfigureAwait(false);
    }

    public async Task<RemoteSoftwareSnapshot> StatusAsync(RemoteSoftwareStatusRequest request, CancellationToken cancellationToken)
    {
        _ = authorize(HostShareAccessRequest.OwnerRequired);
        return await backend.StatusAsync(request.RefreshLatest, cancellationToken).ConfigureAwait(false);
    }

    public async Task<RemoteSoftwarePlan> PlanAsync(RemoteSoftwarePlanRequest request, CancellationToken cancellationToken)
    {
        _ = authorize(HostShareAccessRequest.OwnerRequired);
        return await backend.PlanAsync(request.Operation, request.Items, cancellationToken).ConfigureAwait(false);
    }

    public async Task<RemoteSoftwareRunResult> RunAsync(RemoteSoftwareRunRequest request, CancellationToken cancellationToken)
    {
        _ = authorize(HostShareAccessRequest.OwnerRequired);
        if (string.IsNullOrWhiteSpace(request.RunId))
            throw new LocalRpcException("software.run requires runId") { ErrorCode = JsonRpcException.InvalidParams };

        RunOperation operation;
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_runs.ContainsKey(request.RunId))
                throw new LocalRpcException($"software.run '{request.RunId}' is already active") { ErrorCode = JsonRpcException.InvalidParams };
            operation = new RunOperation(lifetime, cancellationToken);
            _runs.Add(request.RunId, operation);
        }

        try
        {
            operation.Token.ThrowIfCancellationRequested();
            return await backend.RunAsync(
                request.RunId,
                request.Operation,
                request.Items,
                request.Force,
                PushEvent,
                request.PlanId,
                operation.Token).ConfigureAwait(false);
        }
        finally
        {
            Exception? cleanupFailure = null;
            try
            {
                await operation.FinishAsync().ConfigureAwait(false);
            }
            catch (Exception error)
            {
                cleanupFailure = error;
                throw;
            }
            finally
            {
                lock (_gate)
                    _runs.Remove(request.RunId);
                if (cleanupFailure is null)
                    operation.Completion.TrySetResult();
                else
                    operation.Completion.TrySetException(cleanupFailure);
            }
        }
    }

    public async Task<bool> CancelAsync(RemoteSoftwareCancelRequest request, CancellationToken cancellationToken)
    {
        _ = authorize(HostShareAccessRequest.OwnerRequired);
        if (string.IsNullOrWhiteSpace(request.RunId))
            return false;

        RunOperation? operation;
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            _runs.TryGetValue(request.RunId, out operation);
        }

        if (operation is not null)
        {
            await WaitForCancellationAsync(operation, operation.Cancel()).ConfigureAwait(false);
            return true;
        }

        return await backend.CancelAsync(request.RunId, cancellationToken).ConfigureAwait(false);
    }

    public async Task<RemoteSoftwareExplain> ExplainAsync(RemoteSoftwareExplainRequest request, CancellationToken cancellationToken)
    {
        _ = authorize(HostShareAccessRequest.OwnerRequired);
        return await backend.ExplainAsync(request.ItemId, cancellationToken).ConfigureAwait(false);
    }

    private void PushEvent(RemoteSoftwareEvent frame)
    {
        if (pushAccessor() is { } push)
            _ = SendEventAsync(push, frame);
    }

    private async Task SendEventAsync(IHostPush push, RemoteSoftwareEvent frame)
    {
        try
        {
            await push.SoftwareEventAsync(frame, lifetime).ConfigureAwait(false);
        }
        catch (Exception error) when (error is OperationCanceledException or IOException or ObjectDisposedException or ConnectionLostException)
        {
        }
    }

    private static async Task WaitForCancellationAsync(RunOperation operation, Task callbacks)
    {
        try
        {
            await callbacks.ConfigureAwait(false);
        }
        finally
        {
            await operation.Completion.Task.ConfigureAwait(false);
        }
    }

    public async ValueTask DisposeAsync()
    {
        List<Task> pending;
        lock (_gate)
        {
            if (_disposed)
                return;
            _disposed = true;
            pending = new List<Task>(_runs.Count);
            foreach (var operation in _runs.Values)
                pending.Add(WaitForCancellationAsync(operation, operation.Cancel()));
        }
        await Task.WhenAll(pending).ConfigureAwait(false);
    }

    private sealed class RunOperation
    {
        private readonly object _gate = new();
        private readonly CancellationTokenSource _source = new();
        private readonly CancellationTokenRegistration _lifetimeCancellation;
        private readonly CancellationTokenRegistration _requestCancellation;
        private Task? _cancellation;
        private bool _finishing;

        public RunOperation(CancellationToken lifetime, CancellationToken request)
        {
            _lifetimeCancellation = lifetime.UnsafeRegister(static state => _ = ((RunOperation)state!).Cancel(), this);
            _requestCancellation = request.UnsafeRegister(static state => _ = ((RunOperation)state!).Cancel(), this);
        }

        public CancellationToken Token => _source.Token;
        public TaskCompletionSource Completion { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task Cancel()
        {
            lock (_gate)
            {
                if (!_finishing)
                    return _cancellation ??= _source.CancelAsync();
                return _cancellation ?? Task.CompletedTask;
            }
        }

        public async Task FinishAsync()
        {
            Task callbacks;
            lock (_gate)
            {
                _finishing = true;
                callbacks = _cancellation ?? Task.CompletedTask;
            }
            try
            {
                await callbacks.ConfigureAwait(false);
            }
            finally
            {
                _lifetimeCancellation.Dispose();
                _requestCancellation.Dispose();
                _source.Dispose();
            }
        }
    }
}
