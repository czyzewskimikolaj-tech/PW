using System.Collections;
using System.Collections.Immutable;
using System.Diagnostics.CodeAnalysis;

namespace PhotoWeaving.Core.Collections;

/// <summary>
/// Immutable dictionary with structural (content) equality. Enumeration order is unspecified:
/// serializers must sort keys themselves.
/// </summary>
public sealed class ValueMap<TKey, TValue> : IReadOnlyDictionary<TKey, TValue>, IEquatable<ValueMap<TKey, TValue>>
    where TKey : notnull
{
    public static readonly ValueMap<TKey, TValue> Empty = new(ImmutableDictionary<TKey, TValue>.Empty);

    private readonly ImmutableDictionary<TKey, TValue> _items;

    private ValueMap(ImmutableDictionary<TKey, TValue> items) => _items = items;

    public int Count => _items.Count;
    public TValue this[TKey key] => _items[key];
    public IEnumerable<TKey> Keys => _items.Keys;
    public IEnumerable<TValue> Values => _items.Values;

    public bool ContainsKey(TKey key) => _items.ContainsKey(key);
    public bool TryGetValue(TKey key, [MaybeNullWhen(false)] out TValue value) => _items.TryGetValue(key, out value);

    public ValueMap<TKey, TValue> SetItem(TKey key, TValue value)
    {
        var next = _items.SetItem(key, value);
        return ReferenceEquals(next, _items) ? this : new(next);
    }

    public ValueMap<TKey, TValue> Remove(TKey key)
    {
        var next = _items.Remove(key);
        return ReferenceEquals(next, _items) ? this : new(next);
    }

    public ValueMap<TKey, TValue> RemoveWhere(Func<TKey, TValue, bool> match)
    {
        var doomed = _items.Where(kv => match(kv.Key, kv.Value)).Select(kv => kv.Key).ToList();
        return doomed.Count == 0 ? this : new(_items.RemoveRange(doomed));
    }

    public IEnumerator<KeyValuePair<TKey, TValue>> GetEnumerator() => _items.GetEnumerator();
    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();

    public bool Equals(ValueMap<TKey, TValue>? other)
    {
        if (other is null) return false;
        if (ReferenceEquals(this, other) || ReferenceEquals(_items, other._items)) return true;
        if (_items.Count != other._items.Count) return false;
        var cmp = EqualityComparer<TValue>.Default;
        foreach (var (key, value) in _items)
            if (!other._items.TryGetValue(key, out var otherValue) || !cmp.Equals(value, otherValue))
                return false;
        return true;
    }

    public override bool Equals(object? obj) => obj is ValueMap<TKey, TValue> other && Equals(other);

    public override int GetHashCode()
    {
        // Order-independent combination.
        var h = _items.Count;
        foreach (var (key, value) in _items)
            h ^= HashCode.Combine(key, value);
        return h;
    }

    public static bool operator ==(ValueMap<TKey, TValue>? a, ValueMap<TKey, TValue>? b) => a is null ? b is null : a.Equals(b);
    public static bool operator !=(ValueMap<TKey, TValue>? a, ValueMap<TKey, TValue>? b) => !(a == b);

    public override string ToString() => $"{{{string.Join(", ", _items.Select(kv => $"{kv.Key}: {kv.Value}"))}}}";
}
