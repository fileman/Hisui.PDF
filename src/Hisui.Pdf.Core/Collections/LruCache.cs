using System.Diagnostics.CodeAnalysis;

namespace Hisui.Pdf.Core.Collections;

/// <summary>
/// A dictionary that remembers the order its entries were last used in, so a caller can drop the least recently used
/// ones (<see cref="TrimTo"/>) instead of letting the cache grow with everything ever looked at. Not thread-safe.
/// </summary>
public sealed class LruCache<TKey, TValue> where TKey : notnull
{
    // Most recently used at the front.
    private readonly LinkedList<KeyValuePair<TKey, TValue>> _order = new();
    private readonly Dictionary<TKey, LinkedListNode<KeyValuePair<TKey, TValue>>> _map;

    public LruCache(IEqualityComparer<TKey>? comparer = null) => _map = new(comparer);

    public int Count => _map.Count;

    /// <summary>The keys, most recently used first.</summary>
    public IEnumerable<TKey> Keys => _order.Select(e => e.Key);

    public bool ContainsKey(TKey key) => _map.ContainsKey(key);

    /// <summary>Looks <paramref name="key"/> up and, when found, marks it as the most recently used.</summary>
    public bool TryGetValue(TKey key, [MaybeNullWhen(false)] out TValue value)
    {
        if (!_map.TryGetValue(key, out var node))
        {
            value = default;
            return false;
        }
        Touch(node);
        value = node.Value.Value;
        return true;
    }

    /// <summary>Reading does not change the order (use <see cref="TryGetValue"/> for a use); writing adds or replaces
    /// the entry as the most recently used.</summary>
    public TValue this[TKey key]
    {
        get => _map[key].Value.Value;
        set
        {
            if (_map.TryGetValue(key, out var node))
            {
                node.Value = new(key, value);
                Touch(node);
            }
            else
            {
                _map[key] = _order.AddFirst(new KeyValuePair<TKey, TValue>(key, value));
            }
        }
    }

    public bool Remove(TKey key)
    {
        if (!_map.Remove(key, out var node)) return false;
        _order.Remove(node);
        return true;
    }

    public void Clear()
    {
        _map.Clear();
        _order.Clear();
    }

    /// <summary>
    /// Drops least recently used entries until at most <paramref name="capacity"/> are left, never dropping one that
    /// <paramref name="keep"/> accepts (so more can remain when too many are kept). Returns the dropped entries, oldest first.
    /// </summary>
    public IReadOnlyList<KeyValuePair<TKey, TValue>> TrimTo(int capacity, Func<TKey, TValue, bool>? keep = null)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(capacity);
        var dropped = new List<KeyValuePair<TKey, TValue>>();
        var node = _order.Last;
        while (_map.Count > capacity && node is not null)
        {
            var older = node.Previous;
            if (keep is null || !keep(node.Value.Key, node.Value.Value))
            {
                _order.Remove(node);
                _map.Remove(node.Value.Key);
                dropped.Add(node.Value);
            }
            node = older;
        }
        return dropped;
    }

    private void Touch(LinkedListNode<KeyValuePair<TKey, TValue>> node)
    {
        if (ReferenceEquals(_order.First, node)) return;
        _order.Remove(node);
        _order.AddFirst(node);
    }
}
