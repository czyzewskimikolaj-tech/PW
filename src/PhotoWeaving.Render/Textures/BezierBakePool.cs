using System.Collections.Concurrent;

namespace PhotoWeaving.Render.Textures;

/// <summary>Baker scratch and layer atlas of one Bézier bake (about 92 MiB, rented whole).</summary>
internal sealed class BezierBakeBuffers
{
    public BezierBakeScratch Scratch { get; } = new();
    public BezierLayerAtlas Atlas { get; } = new();
}

/// <summary>
/// Free <see cref="BezierBakeBuffers"/>. A shader rents one per bake and returns it once the layers are copied, so shaders
/// sharing a pool (preview frames of successive zoom levels) reuse the buffers instead of allocating new ones. A returned
/// buffer keeps no reference to its last baker (and through it to that scene's strip index).
/// </summary>
internal sealed class BezierBakePool
{
    private readonly ConcurrentBag<BezierBakeBuffers> _free = new();
    private int _created;

    /// <summary>Buffers allocated by this pool so far.</summary>
    public int Created => Volatile.Read(ref _created);

    public BezierBakeBuffers Rent()
    {
        if (_free.TryTake(out var buffers)) return buffers;
        Interlocked.Increment(ref _created);
        return new BezierBakeBuffers();
    }

    public void Return(BezierBakeBuffers buffers)
    {
        buffers.Scratch.DemandOwner = null;
        buffers.Scratch.DemandTile = null;
        _free.Add(buffers);
    }

    /// <summary>Free buffers held now.</summary>
    public int FreeCount => _free.Count;

    /// <summary>Drops the free buffers (a scene without Bézier strips needs none); rented ones come back as usual.</summary>
    public void Clear()
    {
        while (_free.TryTake(out _)) { }
    }
}
