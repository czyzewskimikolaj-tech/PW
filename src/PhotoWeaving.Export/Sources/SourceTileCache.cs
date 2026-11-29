namespace PhotoWeaving.Export.Sources;

internal readonly record struct SourceTileKey(int Image, int Tile);

/// <summary>
/// Bounded LRU of converted source tiles shared by the images of one render (256² straight RGBA16 = 512 KiB per tile).
/// The renderer reads sources in 64² blocks and again for every tile it renders, so without the cache each block read
/// decodes and converts its pyramid tile anew. A tile being loaded is loaded once; concurrent readers wait for it.
/// Thread-safe.
/// </summary>
public sealed class SourceTileCache
{
    /// <summary>Default budget: 128 tiles of 256², enough for the source footprint of a band of 1024 px tiles.</summary>
    public const long DefaultCapacityBytes = 64L << 20;

    private readonly object _gate = new();
    private readonly Dictionary<SourceTileKey, LinkedListNode<Entry>> _map = new();
    private readonly LinkedList<Entry> _lru = new();
    private long _bytes;
    private long _hits;
    private long _misses;

    public SourceTileCache(long capacityBytes = DefaultCapacityBytes)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(capacityBytes);
        CapacityBytes = capacityBytes;
    }

    public long CapacityBytes { get; }

    public long Hits => Interlocked.Read(ref _hits);

    public long Misses => Interlocked.Read(ref _misses);

    /// <summary>Bytes held by loaded tiles.</summary>
    public long Bytes
    {
        get
        {
            lock (_gate) return _bytes;
        }
    }

    internal ushort[] GetOrAdd(SourceTileKey key, Func<ushort[]> load)
    {
        Entry entry;
        lock (_gate)
        {
            if (_map.TryGetValue(key, out var node))
            {
                _lru.Remove(node);
                _lru.AddFirst(node);
                entry = node.Value;
                Interlocked.Increment(ref _hits);
            }
            else
            {
                entry = new Entry(key, new Lazy<ushort[]>(load, LazyThreadSafetyMode.ExecutionAndPublication));
                _map[key] = _lru.AddFirst(entry);
                Interlocked.Increment(ref _misses);
            }
        }

        ushort[] value;
        try
        {
            value = entry.Value.Value;
        }
        catch
        {
            lock (_gate)
                if (_map.TryGetValue(key, out var node) && ReferenceEquals(node.Value, entry))
                {
                    _map.Remove(key);
                    _lru.Remove(node);
                }
            throw;
        }

        lock (_gate)
        {
            if (!entry.Counted && _map.TryGetValue(key, out var node) && ReferenceEquals(node.Value, entry))
            {
                entry.Counted = true;
                _bytes += value.LongLength * sizeof(ushort);
            }

            // Evict least recently used loaded tiles; the newest entry always stays, so a zero budget still dedups
            // concurrent loads of one tile but keeps nothing for later.
            var last = _lru.Last;
            while (_bytes > CapacityBytes && last is not null && last != _lru.First)
            {
                var prev = last.Previous;
                if (last.Value.Counted)
                {
                    _bytes -= last.Value.Value.Value.LongLength * sizeof(ushort);
                    _map.Remove(last.Value.Key);
                    _lru.Remove(last);
                }
                last = prev;
            }
        }

        return value;
    }

    private sealed class Entry(SourceTileKey key, Lazy<ushort[]> value)
    {
        public SourceTileKey Key { get; } = key;
        public Lazy<ushort[]> Value { get; } = value;
        public bool Counted { get; set; }
    }
}
