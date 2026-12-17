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
public sealed class DisposeBag(params IReadOnlyList<IDisposable> disposables) : IDisposable
{
    private readonly Lock _gate = new();
    private readonly List<IDisposable> _items = [.. disposables];
    private bool _disposed;

    public DisposeBag() : this([])
    {
    }

    public void Add(IDisposable disposable)
    {
        ArgumentNullException.ThrowIfNull(disposable);
        lock (_gate)
        {
            if (!_disposed)
            {
                _items.Add(disposable);
                return;
            }
        }
        disposable.Dispose();
    }

    public void Dispose()
    {
        List<IDisposable> snapshot;
        lock (_gate)
        {
            if (_disposed)
                return;
            _disposed = true;
            snapshot = [.. _items];
            _items.Clear();
        }
        foreach (var item in snapshot)
            item.Dispose();
    }
}
