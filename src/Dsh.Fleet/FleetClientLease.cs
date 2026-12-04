using Dsh.Workspace;

namespace Dsh.Fleet;

/** Shares lazy workspace client startup, settled waits, active lookups, and disposal across Fleet callers. */
internal sealed class FleetClientLease(Func<IWorkspaceClient> connect) : IDisposable
{
    private readonly Lock _gate = new();
    private readonly SemaphoreSlim _startGate = new(1, 1);
    private IWorkspaceClient? _client;
    private bool _disposed;

    public IWorkspaceClient? Current
    {
        get
        {
            lock (_gate)
                return _client;
        }
    }

    public void ThrowIfDisposed(object owner)
    {
        lock (_gate)
            ObjectDisposedException.ThrowIf(_disposed, owner);
    }

    public async Task<IWorkspaceClient> GetOrStartAsync(CancellationToken cancellationToken, TimeSpan? settleTimeout = null)
    {
        IWorkspaceClient? existing;
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            existing = _client;
        }
        if (existing is not null)
        {
            await SettleAsync(existing, settleTimeout, cancellationToken).ConfigureAwait(false);
            return existing;
        }

        IWorkspaceClient client;
        await _startGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            lock (_gate)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                existing = _client;
            }
            if (existing is not null)
            {
                client = existing;
            }
            else
            {
                var started = connect();
                started.Start();
                lock (_gate)
                {
                    if (_disposed)
                    {
                        started.DisposeAsync().AsTask().GetAwaiter().GetResult();
                        throw new ObjectDisposedException(nameof(FleetClientLease));
                    }
                    _client = started;
                    client = started;
                }
            }
        }
        finally
        {
            _startGate.Release();
        }
        await SettleAsync(client, settleTimeout, cancellationToken).ConfigureAwait(false);
        return client;
    }

    private static async Task SettleAsync(IWorkspaceClient client, TimeSpan? settleTimeout, CancellationToken cancellationToken)
    {
        if (settleTimeout is not { } limit)
        {
            await client.WaitSettledAsync(cancellationToken).ConfigureAwait(false);
            return;
        }
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(limit);
        try
        {
            await client.WaitSettledAsync(deadline.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
        }
    }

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
        if (client is not null)
            client.DisposeAsync().AsTask().GetAwaiter().GetResult();
    }
}
