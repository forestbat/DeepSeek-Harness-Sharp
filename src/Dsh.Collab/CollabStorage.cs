using System.Text;
using Dsh.Runtime;

namespace Dsh.Collab;

internal static class CollabStorage
{
    public static string? ResolveCollabDirectory(Context ctx, string? overrideDirectory = null)
    {
        if (!string.IsNullOrWhiteSpace(overrideDirectory))
            return Path.GetFullPath(overrideDirectory);
        if (DshPaths.FromContext(ctx) is { } paths)
            return paths.Path("collab");
        return null;
    }

    public static string SanitizeFileSegment(string value)
    {
        var builder = new StringBuilder(value.Length);
        foreach (var ch in value)
            builder.Append(char.IsLetterOrDigit(ch) || ch is '-' or '_' or '.' ? ch : '_');
        return builder.Length > 0 ? builder.ToString() : "default";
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
            if (PendingRevision(targetRevision) is not { } rev || captureSnapshot() is not { } snapshot)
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
            if (PendingRevision(targetRevision) is not { } rev || captureSnapshot() is not { } snapshot)
                return;
            await writeAsync(path, snapshot, cancellationToken).ConfigureAwait(false);
            MarkPersisted(rev);
        }
        finally
        {
            _persistLock.Release();
        }
    }

    public void Dispose() => _persistLock.Dispose();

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
