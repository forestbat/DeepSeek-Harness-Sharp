namespace Dsh.Core;

/// <summary>Thread-safe bounded key-value cache supporting targeted eviction before oldest-entry FIFO eviction.</summary>
public sealed class BoundedCache<TKey, TValue>
    where TKey : notnull
    where TValue : class
{
    private readonly int _maxEntries;
    private readonly Lock _gate = new();
    private readonly Dictionary<TKey, (TValue Value, LinkedListNode<TKey> Node)> _map;
    private readonly LinkedList<TKey> _order = [];

    /// <summary>Initializes a bounded cache with a positive capacity and optional key comparer.</summary>
    public BoundedCache(int maxEntries, IEqualityComparer<TKey>? comparer = null)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(maxEntries, 1);
        _maxEntries = maxEntries;
        _map = new(comparer);
    }

    /// <summary>Gets the number of cached entries.</summary>
    public int Count
    {
        get
        {
            lock (_gate)
                return _map.Count;
        }
    }

    /// <summary>Returns the cached value for <paramref name="key"/> or <see langword="null"/> when absent.</summary>
    public TValue? TryGet(TKey key)
    {
        lock (_gate)
            return _map.TryGetValue(key, out var entry) ? entry.Value : null;
    }

    /// <summary>Inserts or updates <paramref name="key"/>, evicting evictable entries first and then oldest entries when full.</summary>
    public void Set(TKey key, TValue value, Func<TValue, bool>? isEvictableFirst = null)
    {
        ArgumentNullException.ThrowIfNull(value);
        lock (_gate)
        {
            if (_map.TryGetValue(key, out var existing))
            {
                _order.Remove(existing.Node);
                var updatedNode = _order.AddLast(key);
                _map[key] = (value, updatedNode);
                return;
            }

            EvictIfFullLocked(isEvictableFirst);
            var node = _order.AddLast(key);
            _map[key] = (value, node);
        }
    }

    /// <summary>Removes <paramref name="key"/> from both the lookup map and eviction order.</summary>
    public bool Remove(TKey key)
    {
        lock (_gate)
        {
            if (!_map.Remove(key, out var entry))
                return false;
            _order.Remove(entry.Node);
            return true;
        }
    }

    /// <summary>Removes all entries from the cache.</summary>
    public void Clear()
    {
        lock (_gate)
        {
            _map.Clear();
            _order.Clear();
        }
    }

    private void EvictIfFullLocked(Func<TValue, bool>? isEvictableFirst)
    {
        if (_map.Count < _maxEntries)
            return;

        if (isEvictableFirst is not null)
        {
            var cursor = _order.First;
            while (cursor is not null && _map.Count >= _maxEntries)
            {
                var next = cursor.Next;
                if (_map.TryGetValue(cursor.Value, out var entry) && isEvictableFirst(entry.Value))
                {
                    _order.Remove(cursor);
                    _map.Remove(cursor.Value);
                }
                cursor = next;
            }
        }

        while (_map.Count >= _maxEntries && _order.First is { } oldest)
        {
            _order.RemoveFirst();
            _map.Remove(oldest.Value);
        }
    }
}
