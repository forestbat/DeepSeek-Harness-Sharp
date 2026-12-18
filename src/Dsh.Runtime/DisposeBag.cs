using System.Runtime.CompilerServices;

namespace Dsh.Runtime;

/** Invokes an idempotent cleanup callback at most once when disposed. */
public sealed class CallbackDisposable(Action dispose) : IDisposable
{
    private int _disposed;

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 0)
            dispose();
    }
}

/** Owns a group of disposables and disposes each added handle once in order. */
public sealed class DisposeBag(params IReadOnlyList<IDisposable> disposables) : IAsyncDisposable, IDisposable
{
    private readonly Lock _gate = new();
    private readonly List<object> _items = [.. disposables.Cast<object>()];
    private bool _disposed;

    public DisposeBag() : this([])
    {
    }

    [OverloadResolutionPriority(1)]
    public void Add(IDisposable disposable)
    {
        ArgumentNullException.ThrowIfNull(disposable);
        if (!TryTrack(disposable))
            disposable.Dispose();
    }

    public void Add(IAsyncDisposable disposable)
    {
        ArgumentNullException.ThrowIfNull(disposable);
        if (!TryTrack(disposable))
            DisposeItemSync(disposable);
    }

    public async ValueTask DisposeAsync()
    {
        if (TakeSnapshot() is not { } snapshot)
            return;
        foreach (var item in snapshot)
        {
            if (item is IAsyncDisposable asyncDisposable)
                await asyncDisposable.DisposeAsync().ConfigureAwait(false);
            else if (item is IDisposable disposable)
                disposable.Dispose();
        }
    }

    public void Dispose()
    {
        if (TakeSnapshot() is not { } snapshot)
            return;
        foreach (var item in snapshot)
            DisposeItemSync(item);
    }

    private bool TryTrack(object item)
    {
        lock (_gate)
        {
            if (_disposed)
                return false;
            _items.Add(item);
            return true;
        }
    }

    private List<object>? TakeSnapshot()
    {
        lock (_gate)
        {
            if (_disposed)
                return null;
            _disposed = true;
            var snapshot = new List<object>(_items);
            _items.Clear();
            return snapshot;
        }
    }

    private static void DisposeItemSync(object item)
    {
        if (item is IDisposable disposable)
            disposable.Dispose();
        else if (item is IAsyncDisposable asyncDisposable)
            asyncDisposable.DisposeAsync().AsTask().GetAwaiter().GetResult();
    }
}
