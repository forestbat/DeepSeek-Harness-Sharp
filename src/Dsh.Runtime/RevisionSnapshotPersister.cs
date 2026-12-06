namespace Dsh.Runtime;

/** Coordinates monotonically versioned snapshot flushing so stale writers never overwrite newer state. */
public sealed class RevisionSnapshotPersister<T>(SemaphoreSlim? sharedPersistLock = null) : IDisposable
    where T : class
{
    private readonly Lock _revGate = new();
    private readonly SemaphoreSlim _persistLock = sharedPersistLock ?? new SemaphoreSlim(1, 1);
    private readonly bool _ownsPersistLock = sharedPersistLock is null;
    private long _currentRevision;
    private long _persistedRevision;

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
        if (path is null)
            return;
        _persistLock.Wait();
        try
        {
            var capturedRevision = PendingRevision(targetRevision);
            if (capturedRevision is not { } rev)
                return;
            if (captureSnapshot() is not { } snapshot)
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
        CancellationToken cancellationToken)
    {
        if (path is null)
            return;
        await _persistLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var capturedRevision = PendingRevision(targetRevision);
            if (capturedRevision is not { } rev)
                return;
            if (captureSnapshot() is not { } snapshot)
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
        if (_ownsPersistLock)
            _persistLock.Dispose();
    }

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
