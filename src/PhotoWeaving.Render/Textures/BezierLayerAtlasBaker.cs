using PhotoWeaving.Core.Geometry;
using PhotoWeaving.Core.Model;

namespace PhotoWeaving.Render.Textures;

/// <summary>Result of baking one pass of a tile: <see cref="SlotCount"/> slots hold layers (the shader's loop bound).</summary>
public readonly record struct BezierLayerBake(int SlotCount, int MaxOverlap);

/// <summary>
/// CPU bake of the single Bézier strip layers of a tile into a <see cref="BezierLayerAtlas"/>, and the tile's
/// layer demand for <see cref="TilePlan"/>: the largest number of strips whose reach covers one pixel centre of the tile
/// (the actual overlap, not the number of strips touching it). Not thread-safe; one baker per render thread.
/// </summary>
public sealed class BezierLayerAtlasBaker
{
    private readonly BezierStripIndex _index;
    private readonly IReadOnlyList<BezierCasterSample>? _casters;
    private readonly Dictionary<BezierStripId, BezierStripShape> _byId;
    private readonly BezierBakeScratch _scratch;
    private readonly PolylineDistanceField _near;
    private readonly PolylineDistanceField _caster;
    private readonly ushort[] _count;
    private readonly ushort[] _demand;

    public TilePlanOptions Options { get; }

    /// <param name="casters">Per strip, in list order; null = no shadow (caster ramp 0).</param>
    /// <param name="options">Layer capacity; at most <see cref="BezierLayerAtlas.CapacityAt1024"/>.</param>
    public BezierLayerAtlasBaker(BezierStripIndex index, IReadOnlyList<BezierCasterSample>? casters = null, TilePlanOptions? options = null)
        : this(index, casters, options, new BezierBakeScratch())
    {
    }

    /// <summary>Baker on <paramref name="scratch"/>, which it uses exclusively until the caller hands it on.</summary>
    internal BezierLayerAtlasBaker(BezierStripIndex index, IReadOnlyList<BezierCasterSample>? casters, TilePlanOptions? options,
        BezierBakeScratch scratch)
    {
        _scratch = scratch ?? throw new ArgumentNullException(nameof(scratch));
        (_near, _caster, _count, _demand) = (scratch.Near, scratch.Caster, scratch.Count, scratch.Demand);
        _index = index ?? throw new ArgumentNullException(nameof(index));
        if (casters is not null && casters.Count != index.Strips.Count)
            throw new ArgumentException("One caster sample per strip.", nameof(casters));
        if (casters?.Any(c => !(c.RampWidthPx > 0) || !double.IsFinite(c.OffsetXPx) || !double.IsFinite(c.OffsetYPx)) == true)
            throw new ArgumentException("Caster ramp width must be positive and offsets finite.", nameof(casters));
        Options = options ?? TilePlanOptions.Default;
        if (Options.LayerCapacityAt1024 is < 1 or > BezierLayerAtlas.CapacityAt1024)
            throw new ArgumentOutOfRangeException(nameof(options), "Capacity exceeds the atlas slots.");
        _casters = casters;
        _byId = index.Strips.ToDictionary(s => s.Id);
    }

    /// <summary>CPU scratch of the baker (distance fields and counters), without the atlas.</summary>
    public long ScratchBytes => _near.ScratchBytes + _caster.ScratchBytes + 2L * _count.Length * sizeof(ushort);

    /// <summary>Tile plan of the index's frame with the actual overlap as layer demand.</summary>
    public TilePlan Plan() => TilePlan.Create(_index.Frame, _index, Options, LayerDemand);

    /// <summary>
    /// Largest number of layers on one pixel of <paramref name="rect"/>. A 1024 px tile is counted once and its 512/256
    /// quadrants read the cached counts, which is the order <see cref="TilePlan"/> asks in.
    /// </summary>
    public int LayerDemand(TileRect rect)
    {
        const int b = TilePlan.BaseTileSize;
        var frame = _index.Frame;
        int bx = rect.X / b * b, by = rect.Y / b * b;
        var baseTile = new TileRect(bx, by, Math.Min(b, frame.WidthPx - bx), Math.Min(b, frame.HeightPx - by));
        if (rect.X + rect.Width > bx + baseTile.Width || rect.Y + rect.Height > by + baseTile.Height)
            throw new ArgumentException($"{rect} crosses a {b} px tile.", nameof(rect));
        if (_scratch.DemandOwner != this || _scratch.DemandTile != baseTile)
        {
            _scratch.DemandOwner = null;
            Count(baseTile, _demand, null);
            (_scratch.DemandOwner, _scratch.DemandTile) = (this, baseTile);
        }
        var max = 0;
        for (var y = rect.Y - by; y < rect.Y - by + rect.Height; y++)
        {
            var row = y * baseTile.Width;
            for (var x = rect.X - bx; x < rect.X - bx + rect.Width; x++)
                if (_demand[row + x] > max) max = _demand[row + x];
        }
        return max;
    }

    /// <summary>Bakes pass <paramref name="pass"/> of <paramref name="tile"/> into <paramref name="atlas"/>; slots beyond <see cref="BezierLayerBake.SlotCount"/> are stale.</summary>
    /// <param name="firstSlot">Atlas slot of the pass's slot 0 (passes of one tile side by side, read by one shader draw).</param>
    public BezierLayerBake Bake(PlannedTile tile, int pass, BezierLayerAtlas atlas, int firstSlot = 0)
    {
        ArgumentNullException.ThrowIfNull(tile);
        ArgumentNullException.ThrowIfNull(atlas);
        if (pass < 0 || pass >= tile.Passes) throw new ArgumentOutOfRangeException(nameof(pass));
        var capacity = Options.CapacityAt(tile.Size);
        if (firstSlot < 0 || firstSlot + capacity > BezierLayerAtlas.SlotsAt(tile.Size)) throw new ArgumentOutOfRangeException(nameof(firstSlot));
        var sink = new AtlasSink(atlas, tile, pass * capacity, capacity, firstSlot);
        var max = Count(tile.Rect, _count, sink);
        return new BezierLayerBake(sink.Slots, max);
    }

    /// <summary>Writes layers [first, first + capacity) to slots from 0, clearing each slot's tile area on first use.</summary>
    private sealed class AtlasSink(BezierLayerAtlas atlas, PlannedTile tile, int first, int capacity, int firstSlot)
    {
        private readonly int[] _slotBase = new int[capacity];

        public int Slots { get; private set; }

        public void Write(int layer, int x, int y, int listIndex, double signedDistance, double casterRamp)
        {
            var slot = layer - first;
            if ((uint)slot >= (uint)capacity) return;
            while (Slots <= slot)
            {
                atlas.ClearSlot(firstSlot + Slots, tile.Size, tile.Rect.Width, tile.Rect.Height);
                _slotBase[Slots] = BezierLayerAtlas.TexelOffset(firstSlot + Slots, tile.Size, 0, 0);
                Slots++;
            }
            atlas.Write(_slotBase[slot] + (y * BezierLayerAtlas.Width + x) * BezierLayerAtlas.BytesPerTexel, listIndex, signedDistance, casterRamp);
        }
    }

    /// <summary>Visits the strips touching the tile in list order and counts, per pixel, the layers whose reach covers it.</summary>
    private int Count(TileRect rect, ushort[] count, AtlasSink? sink)
    {
        int w = rect.Width, h = rect.Height;
        Array.Clear(count, 0, w * h);
        var max = 0;
        double ox = rect.X + 0.5, oy = rect.Y + 0.5;
        foreach (var id in _index.StripsTouching(rect.X, rect.Y, rect.X + w, rect.Y + h))
        {
            var shape = _byId[id];
            _near.Rasterize(shape.Polyline, shape.ReachPx, ox, oy, w, h);
            var caster = sink is not null && _casters is not null ? _casters[shape.ListIndex] : (BezierCasterSample?)null;
            var casterReach = 0.0;
            if (caster is { Casts: true } c)
            {
                casterReach = shape.HalfWidthPx + c.RampWidthPx / 2;
                _caster.Rasterize(shape.Polyline, casterReach, ox - c.OffsetXPx, oy - c.OffsetYPx, w, h);
            }
            for (var j = 0; j < h; j++)
            {
                for (int i = _near.RowMin(j), end = _near.RowMax(j); i <= end; i++)
                {
                    var d = _near.At(i, j);
                    if (!(d <= shape.ReachPx)) continue;
                    var p = j * w + i;
                    var k = count[p]++;
                    if (k + 1 > max) max = k + 1;
                    if (sink is null) continue;
                    var ramp = 0.0;
                    if (caster is { Casts: true } cs)
                    {
                        var dq = _caster.At(i, j);
                        if (dq <= casterReach) ramp = Math.Clamp((shape.HalfWidthPx - dq) / cs.RampWidthPx + 0.5, 0, 1);
                    }
                    sink.Write(k, i, j, shape.ListIndex, shape.HalfWidthPx - d, ramp);
                }
            }
        }
        return max;
    }
}

/// <summary>
/// CPU scratch of <see cref="BezierLayerAtlasBaker"/>: distance fields, counters and the cached layer demand of one base
/// tile (valid only for <see cref="DemandOwner"/>, since bakers of other scenes may reuse the scratch).
/// </summary>
internal sealed class BezierBakeScratch
{
    public PolylineDistanceField Near { get; } = new(TilePlan.BaseTileSize, TilePlan.BaseTileSize);
    public PolylineDistanceField Caster { get; } = new(TilePlan.BaseTileSize, TilePlan.BaseTileSize);
    public ushort[] Count { get; } = new ushort[TilePlan.BaseTileSize * TilePlan.BaseTileSize];
    public ushort[] Demand { get; } = new ushort[TilePlan.BaseTileSize * TilePlan.BaseTileSize];
    public BezierLayerAtlasBaker? DemandOwner { get; set; }
    public TileRect? DemandTile { get; set; }
}
