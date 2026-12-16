namespace Dsh.Core;

/// <summary>Thread-safe bounded FIFO set with O(1) lookup and removal.</summary>
public sealed class BoundedSet<T>(int maxEntries, IEqualityComparer<T>? comparer = null) where T : notnull
{
    private readonly int _maxEntries = maxEntries >= 1 ? maxEntries : throw new ArgumentOutOfRangeException(nameof(maxEntries));
    private readonly Lock _gate = new();
    private readonly Dictionary<T, LinkedListNode<T>> _nodes = new(comparer);
    private readonly LinkedList<T> _order = [];

    /// <summary>Gets the number of tracked items.</summary>
    public int Count
    {
        get
        {
            lock (_gate)
                return _nodes.Count;
        }
    }

    /// <summary>Determines whether the set currently tracks <paramref name="item"/>.</summary>
    public bool Contains(T item)
    {
        lock (_gate)
            return _nodes.ContainsKey(item);
    }

    /// <summary>Adds <paramref name="item"/>, evicting oldest items when capacity is reached.</summary>
    public bool Add(T item)
    {
        lock (_gate)
        {
            if (_nodes.ContainsKey(item))
                return false;
            while (_nodes.Count >= _maxEntries && _order.First is { } oldest)
            {
                _order.RemoveFirst();
                _nodes.Remove(oldest.Value);
            }
            _nodes[item] = _order.AddLast(item);
            return true;
        }
    }

    /// <summary>Removes <paramref name="item"/> from both the set and eviction queue.</summary>
    public bool Remove(T item)
    {
        lock (_gate)
        {
            if (!_nodes.Remove(item, out var node))
                return false;
            _order.Remove(node);
            return true;
        }
    }

    /// <summary>Removes all items from the set.</summary>
    public void Clear()
    {
        lock (_gate)
        {
            _nodes.Clear();
            _order.Clear();
        }
    }
}
