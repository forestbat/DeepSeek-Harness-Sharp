namespace Dsh.Runtime;

/** Maintains a fixed-capacity set with FIFO eviction of earliest inserted entries. */
public sealed class BoundedSet<T>(int maxEntries, IEqualityComparer<T>? comparer = null) where T : notnull
{
    private readonly int _maxEntries = maxEntries >= 1 ? maxEntries : throw new ArgumentOutOfRangeException(nameof(maxEntries));
    private readonly HashSet<T> _set = new(comparer);
    private readonly Queue<T> _order = new();

    public bool Contains(T item) => _set.Contains(item);

    public bool Add(T item)
    {
        if (!_set.Add(item))
            return false;
        _order.Enqueue(item);
        while (_set.Count > _maxEntries && _order.Count > 0)
            _set.Remove(_order.Dequeue());
        return true;
    }

    public bool Remove(T item) => _set.Remove(item);

    public void Clear()
    {
        _set.Clear();
        _order.Clear();
    }
}

/** Maintains a fixed-capacity thread-safe map, evicting preferred stale entries before FIFO oldest. */
public sealed class BoundedCache<TKey, TValue>(int maxEntries, IEqualityComparer<TKey>? comparer = null) where TKey : notnull
{
    private readonly int _maxEntries = maxEntries >= 1 ? maxEntries : throw new ArgumentOutOfRangeException(nameof(maxEntries));
    private readonly Lock _gate = new();
    private readonly Dictionary<TKey, TValue> _map = new(comparer);
    private readonly Queue<TKey> _order = new();

    public bool TryGetValue(TKey key, out TValue value)
    {
        lock (_gate)
            return _map.TryGetValue(key, out value!);
    }

    public void Set(TKey key, TValue value, Func<TValue, bool>? isEvictableFirst = null)
    {
        lock (_gate)
        {
            if (!_map.ContainsKey(key))
            {
                if (_map.Count >= _maxEntries && isEvictableFirst is not null)
                {
                    foreach (var (k, v) in _map.ToList())
                    {
                        if (isEvictableFirst(v))
                            _map.Remove(k);
                    }
                }
                while (_map.Count >= _maxEntries && _order.Count > 0)
                    _map.Remove(_order.Dequeue());
                _order.Enqueue(key);
            }
            _map[key] = value;
        }
    }

    public void Clear()
    {
        lock (_gate)
        {
            _map.Clear();
            _order.Clear();
        }
    }
}
