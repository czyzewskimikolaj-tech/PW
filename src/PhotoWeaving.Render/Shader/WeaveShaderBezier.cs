using PhotoWeaving.Core.Collections;
using PhotoWeaving.Core.Geometry;
using PhotoWeaving.Render.Textures;
using SkiaSharp;

namespace PhotoWeaving.Render.Shader;

public sealed partial class WeaveShader
{
    private readonly BezierBakePool _bakePool;
    private BezierCasterSample[]? _casters;
    private TilePlan? _plan;
    private readonly object _planLock = new();

    /// <summary>Atlas capacity of the tile plan.</summary>
    public TilePlanOptions LayerOptions { get; }

    /// <summary>The project has single Bézier strips: tiles are rendered per <see cref="LayerPlan"/> tile.</summary>
    public bool HasBeziers => _scene.Beziers.Count > 0;

    /// <summary>Tile plan of the frame with the actual layer overlap (scenes with single Bézier strips).</summary>
    public TilePlan LayerPlan
    {
        get
        {
            lock (_planLock)
            {
                if (_plan is not null) return _plan;
                var (baker, buffers) = RentBaker();
                try { _plan = baker.Plan(); }
                finally { _bakePool.Return(buffers); }
                return _plan;
            }
        }
    }

    private (BezierLayerAtlasBaker, BezierBakeBuffers) RentBaker()
    {
        if (_scene.ShadowOn)
            _casters ??= _scene.Beziers.Select(s => new BezierCasterSample(s.Shadow.OffsetX, s.Shadow.OffsetY, s.Shadow.RampWidth, s.CastsShadow)).ToArray();
        var buffers = _bakePool.Rent();
        try
        {
            return (new BezierLayerAtlasBaker(_scene.BezierIndex!, _casters, LayerOptions, buffers.Scratch), buffers);
        }
        catch
        {
            _bakePool.Return(buffers);
            throw;
        }
    }

    /// <summary>Parts of <paramref name="rect"/> inside one plan tile each.</summary>
    internal IEnumerable<(TileRect Piece, PlannedTile Tile)> Pieces(TileRect rect)
    {
        foreach (var t in LayerPlan.Tiles)
        {
            var r = t.Rect;
            int x0 = Math.Max(r.X, rect.X), y0 = Math.Max(r.Y, rect.Y);
            int x1 = Math.Min(r.X + r.Width, rect.X + rect.Width), y1 = Math.Min(r.Y + r.Height, rect.Y + rect.Height);
            if (x1 > x0 && y1 > y0) yield return (new TileRect(x0, y0, x1 - x0, y1 - y0), t);
        }
    }

    /// <summary>
    /// Bakes the layers of <paramref name="piece"/> (inside plan tile <paramref name="tile"/>): every pass into its own
    /// slot range of one atlas pair, so one draw reads all layers (no layer dropped on overflow).
    /// </summary>
    internal BezierTileLayers BakeLayers(TileRect piece, PlannedTile tile, List<IDisposable> owned)
    {
        var (baker, buffers) = RentBaker();
        var slots = 0;
        try
        {
            var planned = tile with { Rect = piece };
            var capacity = LayerOptions.CapacityAt(tile.Size);
            for (var pass = 0; pass < planned.Passes; pass++)
            {
                var bake = baker.Bake(planned, pass, buffers.Atlas, pass * capacity);
                if (bake.SlotCount == 0) break;
                slots = pass * capacity + bake.SlotCount;
                if (bake.SlotCount < capacity) break;
            }
        }
        catch
        {
            _bakePool.Return(buffers);
            throw;
        }
        var layers = new BezierTileLayers(_bakePool, buffers, piece, tile.Size, slots);
        owned.Add(layers);
        return layers;
    }

    /// <summary><paramref name="v"/> with the Bézier layers of <paramref name="block"/>; unchanged without any.</summary>
    internal ShaderVariant WithLayers(ShaderVariant v, TileRect block, BezierTileLayers layers)
    {
        var (count, strips) = layers.Block(block);
        if (count == 0) return v;
        var bezSources = strips.Select(L => _scene.Beziers[L].Source).Where(j => j >= 0).ToArray();
        var mask = bezSources.Aggregate(0, (m, j) => m | 1 << j);
        return v with
        {
            BezierLayers = count, Beziers = ValueList<int>.From(strips), BezierShadow = _scene.ShadowOn,
            Sources = ValueList<int>.From(v.Sources.Concat(bezSources).Distinct().Order()), OpaqueSources = v.OpaqueSources & ~mask,
        };
    }

    private void BindLayers(ShaderVariant v, TileCrops crops, SKRuntimeEffectUniforms u, SKRuntimeEffectChildren children)
    {
        var layers = crops.Layers ?? throw new InvalidOperationException("Variant with Bézier layers needs the tile's atlases.");
        u["uBzA"] = new[] { (float)(BezierLayerAtlas.Width / layers.Size), (float)layers.Size, 0f, 0f };
        var beziers = v.Beziers ?? ValueList<int>.Empty;
        for (var b = 0; b < beziers.Count; b++)
        {
            var sh = _scene.Beziers[beziers[b]].Shadow;
            u[$"uBz{b}"] = new[] { (float)sh.OffsetX, (float)sh.OffsetY, (float)sh.Radius, (float)sh.RampWidth };
        }
        children["uBzI"] = layers.Identity;
        children["uBzD"] = layers.Distance;
    }
}

/// <summary>
/// Layer atlases of one tile as shader children. The used rows are copied into images and the strip ids of the slots
/// into a compact array, so the bake buffers go back to the pool as soon as the layers are built.
/// </summary>
internal sealed class BezierTileLayers : IDisposable
{
    private readonly SKImage? _identityImage;
    private readonly SKImage? _distanceImage;
    private readonly byte[] _identity;
    private readonly TileRect _tile;

    public int Size { get; }
    public int SlotCount { get; }

    /// <summary>Frame rectangle the layers were baked for.</summary>
    public TileRect Tile => _tile;
    public SKShader? Identity { get; }
    public SKShader? Distance { get; }

    public BezierTileLayers(BezierBakePool pool, BezierBakeBuffers buffers, TileRect tile, int size, int slots)
    {
        (_tile, Size, SlotCount) = (tile, size, slots);
        try
        {
            var atlas = buffers.Atlas;
            _identity = SlotIds(atlas.Pixels(BezierLayerTexture.Identity), size, slots);
            if (slots == 0) return;
            var cols = BezierLayerAtlas.Width / size;
            var rows = (slots + cols - 1) / cols * size;
            _identityImage = atlas.ToImage(BezierLayerTexture.Identity, rows);
            _distanceImage = atlas.ToImage(BezierLayerTexture.Distance, rows);
            var nearest = new SKSamplingOptions(SKFilterMode.Nearest, SKMipmapMode.None);
            Identity = _identityImage.ToRawShader(SKShaderTileMode.Clamp, SKShaderTileMode.Clamp, nearest);
            Distance = _distanceImage.ToRawShader(SKShaderTileMode.Clamp, SKShaderTileMode.Clamp, nearest);
        }
        finally
        {
            pool.Return(buffers);
        }
    }

    /// <summary>Strip id byte of every texel of the first <paramref name="slots"/> slots, slot by slot, row by row.</summary>
    private static byte[] SlotIds(ReadOnlySpan<byte> identity, int size, int slots)
    {
        var ids = new byte[slots * size * size];
        for (var k = 0; k < slots; k++)
        {
            var (ox, oy) = BezierLayerAtlas.SlotOrigin(k, size);
            for (var y = 0; y < size; y++)
            {
                var src = ((oy + y) * BezierLayerAtlas.Width + ox) * BezierLayerAtlas.BytesPerTexel;
                var dst = (k * size + y) * size;
                for (var x = 0; x < size; x++) ids[dst + x] = identity[src + x * BezierLayerAtlas.BytesPerTexel];
            }
        }
        return ids;
    }

    /// <summary>Most layers on one pixel of <paramref name="block"/> and the list indices in its slots.</summary>
    public (int Layers, int[] Strips) Block(TileRect block)
    {
        var strips = new SortedSet<int>();
        var layers = 0;
        for (var k = 0; k < SlotCount; k++)
        {
            var any = false;
            for (var y = block.Y - _tile.Y; y < block.Y - _tile.Y + block.Height; y++)
            {
                var row = (k * Size + y) * Size;
                for (var x = block.X - _tile.X; x < block.X - _tile.X + block.Width; x++)
                {
                    var id = _identity[row + x];
                    if (id == 0) continue;
                    any = true;
                    strips.Add(id - 1);
                }
            }
            if (!any) break;
            layers = k + 1;
        }
        return (layers, strips.ToArray());
    }

    public void Dispose()
    {
        Identity?.Dispose();
        Distance?.Dispose();
        _identityImage?.Dispose();
        _distanceImage?.Dispose();
    }
}
