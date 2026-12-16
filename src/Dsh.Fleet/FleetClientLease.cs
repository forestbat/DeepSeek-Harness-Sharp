using Dsh.Workspace;

namespace Dsh.Fleet;

/// <summary>Shares lazy workspace client startup, bounded settle waits, active lookups, and disposal across Fleet callers.</summary>
internal sealed class FleetClientLease(
    Func<IWorkspaceClient> connect,
    TimeSpan? defaultSettleTimeout = null) : IDisposable
{
    private readonly Lock _gate = new();
    private readonly SemaphoreSlim _startGate = new(1, 1);
    private readonly TimeSpan _defaultSettleTimeout = defaultSettleTimeout ?? SessionToolSettings.DefaultConnectWait;
    private IWorkspaceClient? _client;
    private bool _disposed;

    /// <summary>Gets the already-started client without waiting, or <see langword="null"/> if not started.</summary>
    public IWorkspaceClient? Current
    {
        get
        {
            lock (_gate)
                return _client;
        }
    }

    /// <summary>Throws <see cref="ObjectDisposedException"/> if this lease has been disposed.</summary>
    public void ThrowIfDisposed(object owner)
    {
        lock (_gate)
            ObjectDisposedException.ThrowIf(_disposed, owner);
    }

    /// <summary>Returns the shared workspace client, starting it on first use and settling within the bounded timeout.</summary>
    public async Task<IWorkspaceClient> GetOrStartAsync(CancellationToken cancellationToken, TimeSpan? settleTimeout = null)
    {
        var effectiveSettleTimeout = settleTimeout ?? _defaultSettleTimeout;
        var existing = TryGetActiveOrThrow();
        if (existing is not null)
        {
            await SettleAsync(existing, effectiveSettleTimeout, cancellationToken).ConfigureAwait(false);
            return existing;
        }

        var client = await StartOrGetUnderGateAsync(cancellationToken).ConfigureAwait(false);
        await SettleAsync(client, effectiveSettleTimeout, cancellationToken).ConfigureAwait(false);
        return client;
    }

    private IWorkspaceClient? TryGetActiveOrThrow()
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            return _client;
        }
    }

    private async Task<IWorkspaceClient> StartOrGetUnderGateAsync(CancellationToken cancellationToken)
    {
        try
        {
            await _startGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (ObjectDisposedException)
        {
            throw new ObjectDisposedException(nameof(FleetClientLease));
        }

        IWorkspaceClient? abortedStart = null;
        try
        {
            if (TryGetActiveOrThrow() is { } existing)
                return existing;

            var started = connect();
            try
            {
                started.Start();
            }
            catch
            {
                await started.DisposeAsync().ConfigureAwait(false);
                throw;
            }

            lock (_gate)
            {
                if (_disposed)
                {
                    abortedStart = started;
                }
                else
                {
                    _client = started;
                    return started;
                }
            }
        }
        finally
        {
            try
            {
                _startGate.Release();
            }
            catch (ObjectDisposedException)
            {
                // Dispose may tear down _startGate concurrently with cancellation.
            }
        }

        await abortedStart.DisposeAsync().ConfigureAwait(false);
        throw new ObjectDisposedException(nameof(FleetClientLease));
    }

    private static async Task SettleAsync(IWorkspaceClient client, TimeSpan settleTimeout, CancellationToken cancellationToken)
    {
        if (settleTimeout == Timeout.InfiniteTimeSpan)
        {
            await client.WaitSettledAsync(cancellationToken).ConfigureAwait(false);
            return;
        }
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(settleTimeout);
        try
        {
            await client.WaitSettledAsync(deadline.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            // One slow machine must not stall other connected machines indefinitely.
        }
    }

    /// <summary>Disposes the underlying workspace client and startup synchronization gate.</summary>
    public void Dispose()
    {
        IWorkspaceClient? client;
        lock (_gate)
        {
            if (_disposed)
                return;
            _disposed = true;
            client = _client;
            _client = null;
        }
        client?.DisposeAsync().AsTask().GetAwaiter().GetResult();
        _startGate.Dispose();
    }
}
