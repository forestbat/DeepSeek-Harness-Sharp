using Dsh.Runtime;

namespace Dsh.Channels;

internal static class ChannelStorage
{
    public static string? ResolveChannelsDirectory(Context ctx, string? overrideDirectory = null)
    {
        if (!string.IsNullOrWhiteSpace(overrideDirectory))
            return Path.GetFullPath(overrideDirectory);
        if (DshPaths.FromContext(ctx) is { } paths)
            return paths.Path("channels");
        return null;
    }
}

/** Coordinates monotonically versioned snapshot flushing so stale writers never overwrite newer state. */
internal sealed class RevisionSnapshotPersister<T> : IDisposable
    where T : class
{
    private readonly Lock _revGate = new();
    private readonly SemaphoreSlim _persistLock = new(1, 1);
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
            long? capturedRevision;
            lock (_revGate)
                capturedRevision = _persistedRevision < targetRevision && _persistedRevision < _currentRevision ? _currentRevision : null;
            if (capturedRevision is not { } rev || captureSnapshot() is not { } snapshot)
                return;
            write(path, snapshot);
            lock (_revGate)
            {
                if (rev > _persistedRevision)
                    _persistedRevision = rev;
            }
        }
        finally
        {
            _persistLock.Release();
        }
    }

    public void Dispose() => _persistLock.Dispose();
}
