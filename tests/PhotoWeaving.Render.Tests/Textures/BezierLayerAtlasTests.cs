using CsCheck;
using PhotoWeaving.Core.Collections;
using PhotoWeaving.Core.Geometry;
using PhotoWeaving.Core.Model;
using PhotoWeaving.Core.Weave;
using PhotoWeaving.Render.Textures;
using SkiaSharp;

namespace PhotoWeaving.Render.Tests.Textures;

public class BezierLayerAtlasTests
{
    private const double DistanceTolerance = BezierLayerAtlas.DistanceStepPx + 1e-9;
    private const double RampTolerance = 1.0 / BezierLayerAtlas.RampMax + 1e-9;

    private static readonly Gen<RelPoint> Point = Gen.Select(Gen.Double[-0.6, 0.6], Gen.Double[-0.6, 0.6], (x, y) => new RelPoint(x, y));

    private static readonly Gen<BezierStrip[]> Strips =
        Gen.Select(Point.Array[4], Point.Array[3], Gen.Bool, Gen.Double[0.002, 0.06], (a, b, two, w) => (a, b, two, w)).Array[0, 10]
            .Select(a => a.Select((s, i) => Strip(i + 1, s.w, s.two ? [.. s.a, .. s.b] : s.a)).ToArray());

    private static readonly Gen<PixelFrame> Frame = Gen.Select(Gen.Int[64, 2600], Gen.Int[64, 2600], (w, h) => new PixelFrame(w, h));

    internal static BezierStrip Strip(int id, double width, RelPoint[] points) =>
        new(new BezierStripId(id), new RelLength(width), null) { Path = new BezierPath(ValueList<RelPoint>.From(points)) };

    /// <summary>Caster samples within the shadow limit: offset and ramp width scaled so ramp / 2 + |offset| ≤ half width.</summary>
    private static BezierCasterSample[] Casters(BezierStripIndex index, double ox, double oy, double ramp) =>
        index.Strips.Select(s =>
        {
            var k = Math.Min(1, s.ShadowLimitPx / (ramp / 2 + Math.Sqrt(ox * ox + oy * oy) + 1e-12));
            return new BezierCasterSample(ox * k, oy * k, Math.Max(ramp * k, 1e-3));
        }).ToArray();

    /// <summary>Bakes every pass of the tile and returns the decoder's layers of each pass concatenated.</summary>
    private static List<BezierLayerTexel>[] BakeAll(BezierLayerAtlasBaker baker, PlannedTile t, BezierLayerAtlas atlas, IReadOnlyList<(int X, int Y)> pixels)
    {
        var result = pixels.Select(_ => new List<BezierLayerTexel>()).ToArray();
        var cap = baker.Options.CapacityAt(t.Size);
        for (var pass = 0; pass < t.Passes; pass++)
        {
            var bake = baker.Bake(t, pass, atlas);
            // The plan's demand is exact where the touching strips overflow, else an upper bound.
            if (t.BezierStrips.Count > cap) Assert.Equal(t.Layers, bake.MaxOverlap);
            else Assert.InRange(bake.MaxOverlap, 0, t.Layers);
            Assert.Equal(Math.Clamp(bake.MaxOverlap - pass * cap, 0, cap), bake.SlotCount);
            for (var n = 0; n < pixels.Count; n++)
                result[n].AddRange(atlas.ReadLayers(t.Size, bake.SlotCount, pixels[n].X - t.Rect.X, pixels[n].Y - t.Rect.Y));
        }
        return result;
    }

    /// <summary>Decoded layers of canvas pixel (x, y) equal the index query at its centre; caster ramps equal the query at q.</summary>
    private static void AssertLayers(BezierStripIndex index, IReadOnlyList<BezierCasterSample>? casters, int x, int y, List<BezierLayerTexel> decoded)
    {
        var hits = index.Query(x + 0.5, y + 0.5);
        Assert.True(hits.Select(h => h.ListIndex).SequenceEqual(decoded.Select(l => l.ListIndex)),
            $"({x}, {y}): query [{string.Join(", ", hits.Select(h => h.ListIndex))}] vs atlas [{string.Join(", ", decoded.Select(l => l.ListIndex))}]");
        for (var n = 0; n < hits.Count; n++)
        {
            var expected = Math.Clamp(hits[n].SignedDistancePx, BezierLayerAtlas.MinDistancePx, BezierLayerAtlas.MaxDistancePx);
            Assert.True(Math.Abs(expected - decoded[n].SignedDistancePx) <= DistanceTolerance, $"({x}, {y}) strip {hits[n].ListIndex}: {hits[n].SignedDistancePx} vs {decoded[n].SignedDistancePx}");
            var ramp = 0.0;
            if (casters is not null)
            {
                var c = casters[hits[n].ListIndex];
                var q = index.Query(x + 0.5 - c.OffsetXPx, y + 0.5 - c.OffsetYPx).Where(h => h.ListIndex == hits[n].ListIndex).ToList();
                if (q.Count == 1) ramp = Math.Clamp(q[0].SignedDistancePx / c.RampWidthPx + 0.5, 0, 1);
            }
            Assert.True(Math.Abs(ramp - decoded[n].CasterRamp) <= RampTolerance, $"({x}, {y}) strip {hits[n].ListIndex}: ramp {ramp} vs {decoded[n].CasterRamp}");
        }
    }

    /// <summary>Random pixels of the tile plus pixels near each strip's polyline, inside and around its reach.</summary>
    private static List<(int X, int Y)> Samples(BezierStripIndex index, TileRect r, Random rng, int count)
    {
        var pixels = new List<(int X, int Y)>();
        for (var n = 0; n < count; n++) pixels.Add((r.X + rng.Next(r.Width), r.Y + rng.Next(r.Height)));
        foreach (var s in index.Strips)
            for (var n = 0; n < count; n++)
            {
                var p = s.Polyline[rng.Next(s.Polyline.Count)];
                var d = s.ReachPx * 1.2 * Math.Sqrt(rng.NextDouble());
                var a = rng.NextDouble() * 2 * Math.PI;
                int x = (int)Math.Floor(p.X + d * Math.Cos(a)), y = (int)Math.Floor(p.Y + d * Math.Sin(a));
                if (x >= r.X && x < r.X + r.Width && y >= r.Y && y < r.Y + r.Height) pixels.Add((x, y));
            }
        return pixels;
    }

    [Fact]
    public void Layout_matches_the_tile_plan_capacity_and_the_encoding_round_trips()
    {
        Assert.Equal(BezierLayerAtlas.CapacityAt1024, TilePlanOptions.Default.LayerCapacityAt1024);
        Assert.All(new[] { 1024, 512, 256 }, s => Assert.Equal(TilePlanOptions.Default.CapacityAt(s), BezierLayerAtlas.SlotsAt(s)));
        Assert.Equal(64L << 20, BezierLayerAtlas.BytesTotal);
        Assert.Equal((3072, 1024), BezierLayerAtlas.SlotOrigin(7, 1024));
        Assert.Equal((3840, 1792), BezierLayerAtlas.SlotOrigin(127, 256));
        Assert.Throws<ArgumentOutOfRangeException>(() => BezierLayerAtlas.SlotOrigin(8, 1024));
        Assert.Throws<ArgumentOutOfRangeException>(() => BezierLayerAtlas.SlotsAt(300));
        Gen.Double[-40000, 40000].Sample(d =>
        {
            var decoded = BezierLayerAtlas.DecodeDistance(BezierLayerAtlas.EncodeDistance(d));
            Assert.True(Math.Abs(Math.Clamp(d, BezierLayerAtlas.MinDistancePx, BezierLayerAtlas.MaxDistancePx) - decoded) <= BezierLayerAtlas.DistanceStepPx / 2 + 1e-12);
        });
        Assert.Equal(-32768.0, BezierLayerAtlas.MinDistancePx);
        Assert.Equal(0, BezierLayerAtlas.EncodeRamp(-1));
        Assert.Equal(BezierLayerAtlas.RampMax, BezierLayerAtlas.EncodeRamp(2));
    }

    [Fact]
    public void Decoded_layers_equal_the_index_query_on_random_scenes()
    {
        // CsCheck samples in parallel: one atlas per thread.
        using var atlases = new ThreadLocal<BezierLayerAtlas>(() => new BezierLayerAtlas());
        Gen.Select(Strips, Frame, Gen.Select(Gen.Double[-60, 60], Gen.Double[-60, 60], Gen.Double[0.5, 80]), Gen.Int[1, 8], Gen.Int)
            .Sample((strips, f, shadow, capacity, seed) =>
            {
                var index = BezierStripIndex.Build(strips, f);
                var casters = seed % 3 == 0 ? null : Casters(index, shadow.Item1, shadow.Item2, shadow.Item3);
                var baker = new BezierLayerAtlasBaker(index, casters, new TilePlanOptions(capacity));
                var plan = baker.Plan();
                var rng = new Random(seed);
                foreach (var t in plan.Tiles)
                {
                    var pixels = Samples(index, t.Rect, rng, 40);
                    var layers = BakeAll(baker, t, atlases.Value!, pixels);
                    for (var n = 0; n < pixels.Count; n++) AssertLayers(index, casters, pixels[n].X, pixels[n].Y, layers[n]);
                }
            }, iter: 40);
    }

    [Fact]
    public void Self_crossing_strip_is_one_layer_with_the_nearest_segment_distance()
    {
        // A loop: the curve crosses itself near (0, -0.08) of a 1024 frame.
        var f = new PixelFrame(1024, 1024);
        var strip = Strip(1, 0.03, [new(-0.3, 0.2), new(0.6, -0.5), new(-0.6, -0.5), new(0.3, 0.2)]);
        var index = BezierStripIndex.Build([strip], f);
        var shape = index.Strips[0];
        var baker = new BezierLayerAtlasBaker(index);
        var plan = baker.Plan();
        var t = Assert.Single(plan.Tiles);
        Assert.Equal(1, t.Layers);
        var atlas = new BezierLayerAtlas();
        Assert.Equal(new BezierLayerBake(1, 1), baker.Bake(t, 0, atlas));
        var crossings = 0;
        for (var y = 0; y < f.HeightPx; y++)
            for (var x = 0; x < f.WidthPx; x++)
            {
                var decoded = atlas.ReadLayers(t.Size, 1, x, y);
                var laps = WeaveScene.Laps(shape, x + 0.5, y + 0.5);
                if (laps.Count == 0) continue;
                // Covered by the strip: one layer whose distance is that of the nearest lap.
                var l = Assert.Single(decoded);
                Assert.True(Math.Abs(laps.Max(p => p.SignedDistancePx) - l.SignedDistancePx) <= DistanceTolerance);
                if (laps.Count < 2) continue;
                crossings++;
                if (crossings % 50 == 1) AssertLayers(index, null, x, y, [.. decoded]);
            }
        Assert.True(crossings > 100, $"{crossings} self-crossing pixels");
    }

    [Fact]
    public void Twenty_strips_through_one_spot_split_the_tile_and_keep_every_layer()
    {
        var f = new PixelFrame(2048, 2048);
        var strips = Enumerable.Range(0, 20).Select(i =>
        {
            var a = Math.PI * i / 20;
            double c = 0.45 * Math.Cos(a), s = 0.45 * Math.Sin(a);
            return Strip(i + 1, 0.004, [new(-0.2 - c, -0.2 - s), new(-0.2 - c / 3, -0.2 - s / 3), new(-0.2 + c / 3, -0.2 + s / 3), new(-0.2 + c, -0.2 + s)]);
        }).ToArray();
        var index = BezierStripIndex.Build(strips, f);
        var spot = ((int)f.ToPixels(new RelPoint(-0.2, -0.2)).X, (int)f.ToPixels(new RelPoint(-0.2, -0.2)).Y);
        var atlas = new BezierLayerAtlas();
        foreach (var (capacity, size, passes) in new[] { (8, 512, 1), (1, 256, 2) })
        {
            var casters = Casters(index, 3, -2, 2);
            var baker = new BezierLayerAtlasBaker(index, casters, new TilePlanOptions(capacity));
            var plan = baker.Plan();
            var hot = Assert.Single(plan.Tiles, t => t.Rect.X <= spot.Item1 && spot.Item1 < t.Rect.X + t.Rect.Width && t.Rect.Y <= spot.Item2 && spot.Item2 < t.Rect.Y + t.Rect.Height);
            Assert.Equal((size, passes, 20), (hot.Size, hot.Passes, hot.Layers));
            var rng = new Random(capacity);
            foreach (var t in plan.Tiles)
            {
                var pixels = Samples(index, t.Rect, rng, 10);
                if (t == hot)
                    for (var dy = -12; dy <= 12; dy++)
                        for (var dx = -12; dx <= 12; dx++)
                            pixels.Add((spot.Item1 + dx, spot.Item2 + dy));
                var layers = BakeAll(baker, t, atlas, pixels);
                for (var n = 0; n < pixels.Count; n++) AssertLayers(index, casters, pixels[n].X, pixels[n].Y, layers[n]);
                if (t == hot) Assert.Equal(20, layers[pixels.IndexOf(spot)].Count);
            }
        }
    }

    [Fact]
    public void Demand_is_the_actual_overlap_not_the_touching_count()
    {
        // Two strips in opposite corners of one 1024 tile: both touch it, no pixel has both.
        var f = new PixelFrame(1024, 1024);
        var index = BezierStripIndex.Build(
            [Strip(1, 0.01, [new(-0.5, -0.45), new(-0.4, -0.45), new(-0.3, -0.45), new(-0.2, -0.45)]),
             Strip(2, 0.01, [new(0.2, 0.45), new(0.3, 0.45), new(0.4, 0.45), new(0.5, 0.45)])], f);
        var baker = new BezierLayerAtlasBaker(index, null, new TilePlanOptions(1));
        var t = Assert.Single(baker.Plan().Tiles);
        Assert.Equal((1024, 1, 2, 1), (t.Size, t.Layers, t.BezierStrips.Count, t.Passes));
        Assert.Equal(0, baker.LayerDemand(new TileRect(512, 0, 512, 512)));
        Assert.Throws<ArgumentException>(() => baker.LayerDemand(new TileRect(512, 0, 1024, 512)));
    }

    [Fact]
    public void Atlas_images_keep_the_bytes()
    {
        var f = new PixelFrame(900, 700);
        var index = BezierStripIndex.Build([Strip(1, 0.05, [new(-0.5, 0), new(-0.1, 0.3), new(0.1, -0.3), new(0.5, 0)])], f);
        var baker = new BezierLayerAtlasBaker(index, Casters(index, 4, 4, 6));
        var atlas = new BezierLayerAtlas();
        var t = Assert.Single(baker.Plan().Tiles);
        baker.Bake(t, 0, atlas);
        foreach (var texture in new[] { BezierLayerTexture.Distance, BezierLayerTexture.Identity })
        {
            using var image = atlas.ToImage(texture);
            var info = new SKImageInfo(BezierLayerAtlas.Width, BezierLayerAtlas.Height, SKColorType.Rgba8888, SKAlphaType.Opaque);
            var bytes = new byte[BezierLayerAtlas.BytesPerTexture];
            unsafe
            {
                fixed (byte* p = bytes) Assert.True(image.ReadPixels(info, (IntPtr)p, info.RowBytes, 0, 0));
            }
            Assert.True(atlas.Pixels(texture).SequenceEqual(bytes));
        }
    }
}
