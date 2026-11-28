using PhotoWeaving.Core.Collections;
using PhotoWeaving.Core.Model;

namespace PhotoWeaving.Core.Geometry;

/// <summary>Pixel rectangle [X, X + Width) × [Y, Y + Height) on a frame.</summary>
public readonly record struct TileRect(int X, int Y, int Width, int Height)
{
    public long Area => (long)Width * Height;
}

/// <summary>
/// One render tile. <see cref="Size"/> is the nominal edge (1024, or 512/256 after an atlas overflow);
/// edge tiles are clipped to the frame. <see cref="BezierStrips"/> lists the single Bézier strips whose reach
/// (half width + shadow limit) touches the tile, in stacking order. <see cref="Layers"/> is the tile's layer demand: the
/// most layers on one pixel where the touching strips exceed the capacity, else their number (an upper bound that fits). <see cref="Passes"/> &gt; 1 means the layers do not fit the
/// atlas even at the smallest tile size and are drawn in that many passes.
/// </summary>
public sealed record PlannedTile(TileRect Rect, int Size, ValueList<BezierStripId> BezierStrips, int Layers, int Passes)
{
    /// <summary>Canvas pixel coordinates to coordinates relative to the tile origin (uniforms are tile-relative).</summary>
    public (double X, double Y) ToLocal(double x, double y) => (x - Rect.X, y - Rect.Y);

    public (double X, double Y) ToCanvas(double localX, double localY) => (localX + Rect.X, localY + Rect.Y);
}

/// <summary>Atlas capacity used for splitting.</summary>
/// <param name="LayerCapacityAt1024">Strip layers of a 1024 px tile that fit the layer atlases; smaller tiles fit proportionally more.
/// Default 8 = the slots of the two 4096 × 2048 layer atlases (Render <c>BezierLayerAtlas</c>: one texel per layer in each).</param>
public sealed record TilePlanOptions(int LayerCapacityAt1024 = 8)
{
    public static readonly TilePlanOptions Default = new();

    public int CapacityAt(int size) => checked(LayerCapacityAt1024 * (TilePlan.BaseTileSize / size) * (TilePlan.BaseTileSize / size));
}

/// <summary>
/// Tile plan of a frame: 1024 px tiles row by row; a tile whose single Bézier strips need more layers than the atlas holds
/// is split into 512 px and then 256 px quadrants, and a 256 px tile that still overflows gets extra passes,
/// so no layer is dropped. The layer demand of a tile comes from the caller (Render: the actual overlap per pixel); without
/// it, the number of strips touching the tile (an upper bound). Tiles cover the frame without gaps or overlap.
/// </summary>
public sealed class TilePlan
{
    public const int BaseTileSize = 1024;
    public static readonly IReadOnlyList<int> SplitSizes = [512, 256];

    public PixelFrame Frame { get; }
    public IReadOnlyList<PlannedTile> Tiles { get; }

    private TilePlan(PixelFrame frame, IReadOnlyList<PlannedTile> tiles)
    {
        Frame = frame;
        Tiles = tiles;
    }

    /// <param name="layerDemand">Most layers on one pixel of a tile (0 .. strips touching it); asked only for tiles with more
    /// touching strips than the capacity, each 1024 px tile before its quadrants. Null = the number of touching strips.</param>
    public static TilePlan Create(PixelFrame frame, BezierStripIndex? strips = null, TilePlanOptions? options = null,
        Func<TileRect, int>? layerDemand = null)
    {
        options ??= TilePlanOptions.Default;
        if (options.LayerCapacityAt1024 < 1) throw new ArgumentOutOfRangeException(nameof(options));
        if (strips is not null && strips.Frame != frame) throw new ArgumentException("Index was built for another frame.", nameof(strips));
        var tiles = new List<PlannedTile>();
        for (var y = 0; y < frame.HeightPx; y += BaseTileSize)
            for (var x = 0; x < frame.WidthPx; x += BaseTileSize)
                Plan(frame, strips, options, layerDemand, x, y, BaseTileSize, 0, tiles);
        return new TilePlan(frame, tiles);
    }

    private static void Plan(PixelFrame frame, BezierStripIndex? strips, TilePlanOptions options, Func<TileRect, int>? layerDemand,
        int x, int y, int size, int splitLevel, List<PlannedTile> output)
    {
        var rect = new TileRect(x, y, Math.Min(size, frame.WidthPx - x), Math.Min(size, frame.HeightPx - y));
        var touching = strips is null
            ? ValueList<BezierStripId>.Empty
            : ValueList<BezierStripId>.From(strips.StripsTouching(rect.X, rect.Y, rect.X + rect.Width, rect.Y + rect.Height));
        var capacity = options.CapacityAt(size);
        var layers = touching.Count <= capacity || layerDemand is null ? touching.Count : layerDemand(rect);
        if (layers < 0 || layers > touching.Count)
            throw new InvalidOperationException($"Layer demand {layers} of {rect} outside 0..{touching.Count} touching strips.");
        if (layers <= capacity)
        {
            output.Add(new PlannedTile(rect, size, touching, layers, 1));
            return;
        }
        if (splitLevel < SplitSizes.Count)
        {
            var sub = SplitSizes[splitLevel];
            for (var sy = y; sy < rect.Y + rect.Height; sy += sub)
                for (var sx = x; sx < rect.X + rect.Width; sx += sub)
                    Plan(frame, strips, options, layerDemand, sx, sy, sub, splitLevel + 1, output);
            return;
        }
        output.Add(new PlannedTile(rect, size, touching, layers, (layers + capacity - 1) / capacity));
    }
}
