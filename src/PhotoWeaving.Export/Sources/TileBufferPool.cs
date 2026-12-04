using System.Numerics;

namespace PhotoWeaving.Export.Sources;

/// <summary>
/// Bounded pool of 16-bit source tile buffers. A rented buffer may be longer than asked for and holds stale samples.
/// Lengths are rounded up to powers of two, so the smaller edge tiles share a few size classes; each class keeps at most
/// <see cref="MaxArraysPerSize"/> idle buffers and drops the rest to the GC. Unlike <c>ArrayPool.Create</c>, a rent
/// never takes a buffer of a larger class, so a tile never pins more memory than its own class. Thread-safe.
/// </summary>
internal sealed class TileBufferPool
{
    /// <summary>Default idle buffers kept per size class (32 × 512 KiB for full 256² RGBA16 tiles).</summary>
    public const int DefaultMaxArraysPerSize = 32;

    private const int MinLength = 16;

    private readonly Stack<ushort[]>?[] _idle = new Stack<ushort[]>?[32];
    private long _outstanding;

    /// <param name="maxArraysPerSize">Idle buffers kept per size class; 0 keeps none, so every rent allocates.</param>
    public TileBufferPool(int maxArraysPerSize = DefaultMaxArraysPerSize)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(maxArraysPerSize);
        MaxArraysPerSize = maxArraysPerSize;
    }

    public int MaxArraysPerSize { get; }

    /// <summary>Buffers rented and not yet returned.</summary>
    public long Outstanding => Interlocked.Read(ref _outstanding);

    public ushort[] Rent(int length)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(length);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(length, 1 << 30);
        var size = (int)BitOperations.RoundUpToPowerOf2((uint)Math.Max(length, MinLength));
        ushort[]? buffer = null;
        lock (_idle)
            if (_idle[BitOperations.Log2((uint)size)] is { Count: > 0 } stack)
                buffer = stack.Pop();
        Interlocked.Increment(ref _outstanding);
        return buffer ?? new ushort[size];
    }

    /// <summary>Takes back a buffer from <see cref="Rent"/>.</summary>
    public void Return(ushort[] buffer)
    {
        ArgumentNullException.ThrowIfNull(buffer);
        if (buffer.Length < MinLength || !BitOperations.IsPow2(buffer.Length))
            throw new ArgumentException("The buffer did not come from this pool.", nameof(buffer));
        Interlocked.Decrement(ref _outstanding);
        if (MaxArraysPerSize == 0) return;
        var index = BitOperations.Log2((uint)buffer.Length);
        lock (_idle)
        {
            var stack = _idle[index] ??= new Stack<ushort[]>(MaxArraysPerSize);
            if (stack.Count < MaxArraysPerSize) stack.Push(buffer);
        }
    }
}
