namespace Dsh.Runtime;

/** Coordinates monotonically versioned snapshot flushing so stale writers never overwrite newer state. */
public sealed class RevisionSnapshotPersister<T> : IAsyncDisposable, IDisposable
    where T : class
{
    private readonly Lock _revGate = new();
    private readonly SemaphoreSlim _persistLock = new(1, 1);
    private long _currentRevision;
    private long _persistedRevision;
    private int _disposedFlag;

    public long MarkDirty()
    {
        lock (_revGate)
            return ++_currentRevision;
    }

    public void FlushSync(
        long targetRevision,
        string? path,
        Func<T?> captureSnapshot,
        Action<string, T> write)
    {
        ArgumentNullException.ThrowIfNull(captureSnapshot);
        ArgumentNullException.ThrowIfNull(write);
        if (path is null || IsDisposed)
            return;
        _persistLock.Wait();
        try
        {
            if (IsDisposed || PendingRevision(targetRevision) is not { } rev || captureSnapshot() is not { } snapshot)
                return;
            write(path, snapshot);
            MarkPersisted(rev);
        }
        finally
        {
            _persistLock.Release();
        }
    }

    public async Task FlushAsync(
        long targetRevision,
        string? path,
        Func<T?> captureSnapshot,
        Func<string, T, CancellationToken, Task> writeAsync,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(captureSnapshot);
        ArgumentNullException.ThrowIfNull(writeAsync);
        if (path is null || IsDisposed)
            return;
        await _persistLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (IsDisposed || PendingRevision(targetRevision) is not { } rev || captureSnapshot() is not { } snapshot)
                return;
            await writeAsync(path, snapshot, cancellationToken).ConfigureAwait(false);
            MarkPersisted(rev);
        }
        finally
        {
            _persistLock.Release();
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposedFlag, 1) != 0)
            return;
        _persistLock.Wait();
        _persistLock.Dispose();
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposedFlag, 1) != 0)
            return;
        await _persistLock.WaitAsync().ConfigureAwait(false);
        _persistLock.Dispose();
    }

    private bool IsDisposed => Volatile.Read(ref _disposedFlag) != 0;

    private long? PendingRevision(long targetRevision)
    {
        lock (_revGate)
        {
            return _persistedRevision < targetRevision && _persistedRevision < _currentRevision
                ? _currentRevision
                : null;
        }
    }

    private void MarkPersisted(long revision)
    {
        lock (_revGate)
        {
            if (revision > _persistedRevision)
                _persistedRevision = revision;
        }
    }
}
