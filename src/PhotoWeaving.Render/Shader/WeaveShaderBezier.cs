using System.Collections.Concurrent;
using PhotoWeaving.Core.Collections;
using PhotoWeaving.Core.Geometry;
using PhotoWeaving.Render.Textures;
using SkiaSharp;

namespace PhotoWeaving.Render.Shader;

public sealed partial class WeaveShader
{
    private readonly ConcurrentBag<(BezierLayerAtlasBaker Baker, BezierLayerAtlas Atlas)> _bakers = new();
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
                var (baker, atlas) = RentBaker();
                try { _plan = baker.Plan(); }
                finally { _bakers.Add((baker, atlas)); }
                return _plan;
            }
        }
    }

    private (BezierLayerAtlasBaker, BezierLayerAtlas) RentBaker()
    {
        if (_bakers.TryTake(out var b)) return b;
        var casters = _scene.ShadowOn
            ? _scene.Beziers.Select(s => new BezierCasterSample(s.Shadow.OffsetX, s.Shadow.OffsetY, s.Shadow.RampWidth)).ToArray()
            : null;
        return (new BezierLayerAtlasBaker(_scene.BezierIndex!, casters, LayerOptions), new BezierLayerAtlas());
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
        var (baker, atlas) = RentBaker();
        var planned = tile with { Rect = piece };
        var capacity = LayerOptions.CapacityAt(tile.Size);
        var slots = 0;
        for (var pass = 0; pass < planned.Passes; pass++)
        {
            var bake = baker.Bake(planned, pass, atlas, pass * capacity);
            if (bake.SlotCount == 0) break;
            slots = pass * capacity + bake.SlotCount;
            if (bake.SlotCount < capacity) break;
        }
        var layers = new BezierTileLayers(this, baker, atlas, piece, tile.Size, slots);
        owned.Add(layers);
        return layers;
    }

    internal void Return(BezierLayerAtlasBaker baker, BezierLayerAtlas atlas) => _bakers.Add((baker, atlas));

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

/// <summary>Layer atlases of one tile as shader children; returns the atlas to the pool when disposed.</summary>
internal sealed class BezierTileLayers : IDisposable
{
    private readonly WeaveShader _owner;
    private readonly BezierLayerAtlasBaker _baker;
    private BezierLayerAtlas? _atlas;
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

    public BezierTileLayers(WeaveShader owner, BezierLayerAtlasBaker baker, BezierLayerAtlas atlas, TileRect tile, int size, int slots)
    {
        (_owner, _baker, _atlas, _tile, Size, SlotCount) = (owner, baker, atlas, tile, size, slots);
        var cols = BezierLayerAtlas.Width / size;
        var rows = Math.Max(1, (slots + cols - 1) / cols) * size;
        _identity = atlas.Pixels(BezierLayerTexture.Identity)[..(BezierLayerAtlas.Width * rows * BezierLayerAtlas.BytesPerTexel)].ToArray();
        if (slots == 0) return;
        _identityImage = atlas.ToImage(BezierLayerTexture.Identity, rows);
        _distanceImage = atlas.ToImage(BezierLayerTexture.Distance, rows);
        var nearest = new SKSamplingOptions(SKFilterMode.Nearest, SKMipmapMode.None);
        Identity = _identityImage.ToRawShader(SKShaderTileMode.Clamp, SKShaderTileMode.Clamp, nearest);
        Distance = _distanceImage.ToRawShader(SKShaderTileMode.Clamp, SKShaderTileMode.Clamp, nearest);
        _owner.Return(_baker, _atlas);
        _atlas = null;
    }

    /// <summary>Most layers on one pixel of <paramref name="block"/> and the list indices in its slots.</summary>
    public (int Layers, int[] Strips) Block(TileRect block)
    {
        var strips = new SortedSet<int>();
        var layers = 0;
        for (var k = 0; k < SlotCount; k++)
        {
            var (ox, oy) = BezierLayerAtlas.SlotOrigin(k, Size);
            var any = false;
            for (var y = block.Y - _tile.Y; y < block.Y - _tile.Y + block.Height; y++)
            {
                var row = ((oy + y) * BezierLayerAtlas.Width + ox) * BezierLayerAtlas.BytesPerTexel;
                for (var x = block.X - _tile.X; x < block.X - _tile.X + block.Width; x++)
                {
                    var id = _identity[row + x * BezierLayerAtlas.BytesPerTexel];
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
        if (_atlas is not null) _owner.Return(_baker, _atlas);
        _atlas = null;
    }
}
