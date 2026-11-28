using System.Collections;
using System.Collections.Immutable;

namespace PhotoWeaving.Core.Collections;

/// <summary>
/// Immutable list with structural (element-wise) equality, so records holding it compare by value.
/// </summary>
public sealed class ValueList<T> : IReadOnlyList<T>, IEquatable<ValueList<T>>
{
    public static readonly ValueList<T> Empty = new(ImmutableArray<T>.Empty);

    private readonly ImmutableArray<T> _items;

    private ValueList(ImmutableArray<T> items) => _items = items.IsDefault ? ImmutableArray<T>.Empty : items;

    public static ValueList<T> From(IEnumerable<T> items) => new(items.ToImmutableArray());

    public int Count => _items.Length;
    public T this[int index] => _items[index];
    public ImmutableArray<T> AsImmutableArray() => _items;

    public ValueList<T> Add(T item) => new(_items.Add(item));
    public ValueList<T> Insert(int index, T item) => new(_items.Insert(index, item));
    public ValueList<T> RemoveAt(int index) => new(_items.RemoveAt(index));
    public ValueList<T> SetItem(int index, T item) => new(_items.SetItem(index, item));
    public ValueList<T> RemoveAll(Predicate<T> match) => new(_items.RemoveAll(match));
    public int FindIndex(Predicate<T> match)
    {
        for (var i = 0; i < _items.Length; i++)
            if (match(_items[i]))
                return i;
        return -1;
    }

    public ImmutableArray<T>.Enumerator GetEnumerator() => _items.GetEnumerator();
    IEnumerator<T> IEnumerable<T>.GetEnumerator() => ((IEnumerable<T>)_items).GetEnumerator();
    IEnumerator IEnumerable.GetEnumerator() => ((IEnumerable)_items).GetEnumerator();

    public bool Equals(ValueList<T>? other)
    {
        if (other is null) return false;
        if (ReferenceEquals(this, other) || _items == other._items) return true;
        if (_items.Length != other._items.Length) return false;
        var cmp = EqualityComparer<T>.Default;
        for (var i = 0; i < _items.Length; i++)
            if (!cmp.Equals(_items[i], other._items[i]))
                return false;
        return true;
    }

    public override bool Equals(object? obj) => obj is ValueList<T> other && Equals(other);

    public override int GetHashCode()
    {
        var hc = new HashCode();
        foreach (var item in _items)
            hc.Add(item);
        return hc.ToHashCode();
    }

    public static bool operator ==(ValueList<T>? a, ValueList<T>? b) => a is null ? b is null : a.Equals(b);
    public static bool operator !=(ValueList<T>? a, ValueList<T>? b) => !(a == b);

    public override string ToString() => $"[{string.Join(", ", _items)}]";
}

public static class ValueList
{
    public static ValueList<T> Of<T>(params T[] items) => ValueList<T>.From(items);
}
