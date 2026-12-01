namespace PhotoWeaving.Export.Sources;

internal readonly record struct SourceTileKey(int Image, int Tile);

/// <summary>
/// Bounded LRU of converted source tiles shared by the images of one render (256² straight RGBA16 = 512 KiB per tile).
/// The renderer reads sources in 64² blocks and again for every tile it renders, so without the cache each block read
/// decodes and converts its pyramid tile anew. A tile being loaded is loaded once; concurrent readers wait for it.
/// Tile buffers come from <see cref="Buffers"/> and go back to it once a tile is evicted and no reader holds it.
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
        : this(capacityBytes, new TileBufferPool())
    {
    }

    internal SourceTileCache(long capacityBytes, TileBufferPool buffers)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(capacityBytes);
        ArgumentNullException.ThrowIfNull(buffers);
        CapacityBytes = capacityBytes;
        Buffers = buffers;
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

    /// <summary>Pool of the tile buffers; loaders rent the tiles they return from it.</summary>
    internal TileBufferPool Buffers { get; }

    /// <summary>
    /// The tile under <paramref name="key"/>, loaded by <paramref name="load"/> (a buffer rented from <see cref="Buffers"/>)
    /// when missing. The tile stays valid until the lease is disposed.
    /// </summary>
    internal SourceTileLease Acquire(SourceTileKey key, Func<ushort[]> load)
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

            entry.Readers++;
        }

        ushort[] value;
        try
        {
            value = entry.Value.Value;
        }
        catch
        {
            lock (_gate)
            {
                entry.Readers--;
                if (_map.TryGetValue(key, out var node) && ReferenceEquals(node.Value, entry))
                {
                    _map.Remove(key);
                    _lru.Remove(node);
                }
            }

            throw;
        }

        lock (_gate)
        {
            if (!entry.Counted)
            {
                // A tile loaded after Clear dropped its entry is not counted; its last reader returns the buffer.
                entry.Counted = true;
                if (!entry.Evicted) _bytes += value.LongLength * sizeof(ushort);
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
                    Evict(last.Value);
                }

                last = prev;
            }
        }

        return new SourceTileLease(value, this, entry);
    }

    /// <summary>Drops every tile; buffers of tiles still being read go back to the pool when their readers finish.</summary>
    public void Clear()
    {
        lock (_gate)
        {
            foreach (var entry in _lru)
            {
                if (entry.Counted) Evict(entry);
                else entry.Evicted = true;
            }

            _map.Clear();
            _lru.Clear();
            _bytes = 0;
        }
    }

    internal void Release(Entry entry)
    {
        lock (_gate)
        {
            entry.Readers--;
            if (entry.Evicted && entry.Readers == 0) Buffers.Return(entry.Value.Value);
        }
    }

    private void Evict(Entry entry)
    {
        entry.Evicted = true;
        if (entry.Readers == 0) Buffers.Return(entry.Value.Value);
    }

    internal sealed class Entry(SourceTileKey key, Lazy<ushort[]> value)
    {
        public SourceTileKey Key { get; } = key;
        public Lazy<ushort[]> Value { get; } = value;
        public bool Counted { get; set; }
        public bool Evicted { get; set; }
        public int Readers { get; set; }
    }
}

/// <summary>A source tile borrowed from <see cref="SourceTileCache"/> or a <see cref="TileBufferPool"/>; dispose once.</summary>
internal readonly struct SourceTileLease : IDisposable
{
    private readonly SourceTileCache? _cache;
    private readonly SourceTileCache.Entry? _entry;
    private readonly TileBufferPool? _pool;

    public SourceTileLease(ushort[] samples, SourceTileCache cache, SourceTileCache.Entry entry)
    {
        Samples = samples;
        _cache = cache;
        _entry = entry;
    }

    public SourceTileLease(ushort[] samples, TileBufferPool pool)
    {
        Samples = samples;
        _pool = pool;
    }

    public ushort[] Samples { get; }

    public void Dispose()
    {
        if (_entry is not null) _cache!.Release(_entry);
        else _pool?.Return(Samples);
    }
}
