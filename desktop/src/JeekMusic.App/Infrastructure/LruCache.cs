namespace JeekMusic.Infrastructure;

/// <summary>Thread-safe bounded LRU cache.</summary>
internal sealed class LruCache<TKey, TValue> where TKey : notnull
{
    readonly int _capacity;
    readonly Lock _lock = new();
    readonly LinkedList<(TKey Key, TValue Value)> _list = new();
    readonly Dictionary<TKey, LinkedListNode<(TKey Key, TValue Value)>> _index;

    public LruCache(int capacity, IEqualityComparer<TKey>? comparer = null)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(capacity, 1);
        _capacity = capacity;
        _index = new Dictionary<TKey, LinkedListNode<(TKey Key, TValue Value)>>(comparer);
    }

    public int Capacity => _capacity;

    public int Count
    {
        get { lock (_lock) return _index.Count; }
    }

    public bool TryGet(TKey key, out TValue value)
    {
        lock (_lock)
        {
            if (!_index.TryGetValue(key, out var node))
            {
                value = default!;
                return false;
            }
            if (node != _list.First)
            {
                _list.Remove(node);
                _list.AddFirst(node);
            }
            value = node.Value.Value;
            return true;
        }
    }

    public void Set(TKey key, TValue value)
    {
        lock (_lock)
        {
            if (_index.TryGetValue(key, out var existing))
            {
                existing.Value = (key, value);
                if (existing != _list.First)
                {
                    _list.Remove(existing);
                    _list.AddFirst(existing);
                }
                return;
            }
            var node = _list.AddFirst((key, value));
            _index[key] = node;
            while (_list.Count > _capacity)
            {
                var last = _list.Last!;
                _index.Remove(last.Value.Key);
                _list.RemoveLast();
            }
        }
    }

    public bool Remove(TKey key)
    {
        lock (_lock)
        {
            if (!_index.Remove(key, out var node)) return false;
            _list.Remove(node);
            return true;
        }
    }

    public bool Remove(TKey key, out TValue value)
    {
        lock (_lock)
        {
            if (!_index.Remove(key, out var node))
            {
                value = default!;
                return false;
            }
            value = node.Value.Value;
            _list.Remove(node);
            return true;
        }
    }

    public void RemoveWhere(Func<TKey, TValue, bool> predicate, Action<TKey>? onRemoved = null)
    {
        lock (_lock)
        {
            for (var node = _list.First; node is not null;)
            {
                var next = node.Next;
                if (predicate(node.Value.Key, node.Value.Value))
                {
                    var key = node.Value.Key;
                    _index.Remove(key);
                    _list.Remove(node);
                    onRemoved?.Invoke(key);
                }
                node = next;
            }
        }
    }

    public void Clear()
    {
        lock (_lock)
        {
            _index.Clear();
            _list.Clear();
        }
    }
}
