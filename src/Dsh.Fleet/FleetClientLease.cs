using Dsh.Workspace;

namespace Dsh.Fleet;

/** Shares lazy workspace client startup, settled waits, active lookups, and disposal across Fleet callers. */
internal sealed class FleetClientLease(Func<IWorkspaceClient> connect) : IDisposable
{
    private readonly Lock _gate = new();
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

    public async Task<IWorkspaceClient> GetOrStartAsync(CancellationToken cancellationToken)
    {
        IWorkspaceClient client;
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_client is null)
            {
                client = connect();
                client.Start();
                _client = client;
            }
            else
            {
                client = _client;
            }
        }
        await client.WaitSettledAsync(cancellationToken).ConfigureAwait(false);
        return client;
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
