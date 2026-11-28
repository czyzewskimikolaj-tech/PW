using CsCheck;
using PhotoWeaving.Core.Collections;
using PhotoWeaving.Core.Geometry;
using PhotoWeaving.Core.Model;

namespace PhotoWeaving.Core.Tests.Geometry;

public class TilePlanTests
{
    private const int Cell = 256;

    private static readonly PixelFrame[] Frames =
        [new(1, 1), new(1366, 768), new(1024, 1024), new(30000, 1), new(1, 30000), new(30000, 5000), new(12247, 12247)];

    private static readonly Gen<PixelFrame> AnyFrame = Gen.OneOf(Gen.Int[0, Frames.Length - 1].Select(i => Frames[i]), GeoGen.Frame);

    /// <summary>
    /// Tiles lie on a 256 px grid aligned to their own size and are clipped only by the frame, so counting how often each
    /// 256 px cell is covered checks that the tiles partition the frame (no gaps, no overlap).
    /// </summary>
    private static void AssertPartition(TilePlan plan)
    {
        var f = plan.Frame;
        int cols = (f.WidthPx + Cell - 1) / Cell, rows = (f.HeightPx + Cell - 1) / Cell;
        var cover = new int[cols * rows];
        long area = 0;
        foreach (var t in plan.Tiles)
        {
            var r = t.Rect;
            Assert.Contains(t.Size, new[] { 1024, 512, 256 });
            Assert.True(r.X % t.Size == 0 && r.Y % t.Size == 0, $"{r} not aligned to {t.Size}");
            Assert.Equal(Math.Min(t.Size, f.WidthPx - r.X), r.Width);
            Assert.Equal(Math.Min(t.Size, f.HeightPx - r.Y), r.Height);
            Assert.True(r.Width > 0 && r.Height > 0, $"{r} empty");
            area += r.Area;
            for (var cy = r.Y / Cell; cy * Cell < r.Y + r.Height; cy++)
                for (var cx = r.X / Cell; cx * Cell < r.X + r.Width; cx++)
                    cover[cy * cols + cx]++;
        }
        Assert.Equal((long)f.WidthPx * f.HeightPx, area);
        Assert.All(cover, n => Assert.Equal(1, n));
    }

    [Fact]
    public void Plan_without_strips_is_a_1024_grid_covering_the_frame()
    {
        AnyFrame.Sample(f =>
        {
            var plan = TilePlan.Create(f);
            AssertPartition(plan);
            Assert.Equal((long)((f.WidthPx + 1023) / 1024) * ((f.HeightPx + 1023) / 1024), plan.Tiles.Count);
            Assert.All(plan.Tiles, t =>
            {
                Assert.Equal(1024, t.Size);
                Assert.Equal(1, t.Passes);
                Assert.Empty(t.BezierStrips);
            });
        }, iter: 200);
    }

    [Fact]
    public void Overflow_splits_or_adds_passes_and_never_drops_a_layer()
    {
        Gen.Select(GeoGen.Strips, AnyFrame, Gen.Int[1, 3]).Sample((strips, f, capacity) =>
        {
            var index = BezierStripIndex.Build(strips, f);
            var options = new TilePlanOptions(capacity);
            var plan = TilePlan.Create(f, index, options);
            AssertPartition(plan);
            var seen = new HashSet<BezierStripId>();
            // Full scan as the reference where affordable; elsewhere the index, which matches it (BezierStripIndexTests).
            var fullScan = (long)index.SegmentCount * plan.Tiles.Count <= 300_000;
            foreach (var t in plan.Tiles)
            {
                var r = t.Rect;
                // Each tile lists exactly the strips whose reach touches it, in stacking order.
                Assert.Equal(fullScan
                    ? index.StripsTouchingFullScan(r.X, r.Y, r.X + r.Width, r.Y + r.Height)
                    : index.StripsTouching(r.X, r.Y, r.X + r.Width, r.Y + r.Height), t.BezierStrips);
                seen.UnionWith(t.BezierStrips);
                var cap = options.CapacityAt(t.Size);
                Assert.True((long)t.Passes * cap >= t.BezierStrips.Count, $"{t}: {t.Passes} × {cap} < {t.BezierStrips.Count}");
                if (t.Passes > 1)
                {
                    Assert.Equal(256, t.Size);
                    Assert.True((long)(t.Passes - 1) * cap < t.BezierStrips.Count);
                }
                if (t.Size < 1024)
                {
                    // Split only on overflow: the parent tile (clipped to the frame) did not fit.
                    var p = 2 * t.Size;
                    int px = r.X / p * p, py = r.Y / p * p;
                    var parent = index.StripsTouching(px, py, Math.Min(px + p, f.WidthPx), Math.Min(py + p, f.HeightPx));
                    Assert.True(parent.Count > options.CapacityAt(p), $"{t} split from a parent with {parent.Count} strips");
                }
            }
            Assert.Equal(index.StripsTouchingFullScan(0, 0, f.WidthPx, f.HeightPx).ToHashSet(), seen);
        }, iter: 100);
    }

    private static BezierStrip Horizontal(int id, double y, double width) =>
        new(new BezierStripId(id), new RelLength(width), null)
        {
            Path = new BezierPath(ValueList<RelPoint>.From([new(-0.5, y), new(-0.2, y), new(0.2, y), new(0.5, y)])),
        };

    [Theory]
    [InlineData(1, 1024, 1)]
    [InlineData(3, 512, 1)]
    [InlineData(10, 256, 1)]
    [InlineData(20, 256, 2)]
    [InlineData(33, 256, 3)]
    public void Strips_across_the_whole_tile_set_its_size_and_passes(int count, int size, int passes)
    {
        // Capacity 1 at 1024 px means 4 at 512 px and 16 at 256 px.
        var f = new PixelFrame(1024, 1024);
        var strips = Enumerable.Range(1, count).Select(i => Horizontal(i, 0, 1.0)).ToArray();
        var plan = TilePlan.Create(f, BezierStripIndex.Build(strips, f), new TilePlanOptions(1));
        AssertPartition(plan);
        Assert.All(plan.Tiles, t =>
        {
            Assert.Equal(size, t.Size);
            Assert.Equal(passes, t.Passes);
            Assert.Equal(strips.Select(s => s.Id), t.BezierStrips);
        });
    }

    [Fact]
    public void Demand_function_sets_layers_split_and_passes()
    {
        // 33 strips touch the whole 1024 frame; the demand function decides: 1 layer fits, 10 split to 256, 20 need 2 passes.
        var f = new PixelFrame(1024, 1024);
        var strips = Enumerable.Range(1, 33).Select(i => Horizontal(i, 0, 1.0)).ToArray();
        var index = BezierStripIndex.Build(strips, f);
        foreach (var (demand, size, passes) in new[] { (1, 1024, 1), (4, 512, 1), (10, 256, 1), (20, 256, 2), (0, 1024, 1) })
        {
            var asked = new List<TileRect>();
            var plan = TilePlan.Create(f, index, new TilePlanOptions(1), r => { asked.Add(r); return demand; });
            AssertPartition(plan);
            Assert.Equal(new TileRect(0, 0, 1024, 1024), asked[0]);
            Assert.All(plan.Tiles, t =>
            {
                Assert.Equal(size, t.Size);
                Assert.Equal(passes, t.Passes);
                Assert.Equal(demand, t.Layers);
                Assert.Equal(33, t.BezierStrips.Count);
            });
        }
    }

    [Fact]
    public void Demand_outside_the_touching_strips_is_rejected_and_fitting_tiles_are_not_asked()
    {
        var f = new PixelFrame(2048, 1024);
        var strips = Enumerable.Range(1, 3).Select(i => Horizontal(i, 0, 0.01) with { Path = new BezierPath(ValueList<RelPoint>.From([new(-0.5, 0), new(-0.4, 0), new(-0.3, 0), new(-0.26, 0)])) }).ToArray();
        var index = BezierStripIndex.Build(strips, f);
        var options = new TilePlanOptions(2);
        Assert.Throws<InvalidOperationException>(() => TilePlan.Create(f, index, options, _ => 4));
        Assert.Throws<InvalidOperationException>(() => TilePlan.Create(f, index, options, _ => -1));
        var asked = new List<TileRect>();
        var plan = TilePlan.Create(f, index, options, r => { asked.Add(r); return 2; });
        // Only the overflowing tile is asked; the empty one keeps its touching count.
        Assert.Equal([new TileRect(0, 0, 1024, 1024)], asked);
        Assert.Equal([2, 0], plan.Tiles.Select(t => t.Layers));
        Assert.Equal(3, TilePlan.Create(f, index, new TilePlanOptions(3), _ => throw new InvalidOperationException("not asked")).Tiles[0].Layers);
    }

    [Fact]
    public void Only_overflowing_tiles_are_split()
    {
        // Three thin strips near the top of a 2048 × 2048 frame: only the top 1024 tiles overflow capacity 1,
        // and of their 512 quadrants only the top row holds the strips.
        var f = new PixelFrame(2048, 2048);
        var strips = Enumerable.Range(1, 3).Select(i => Horizontal(i, -0.45, 0.001)).ToArray();
        var plan = TilePlan.Create(f, BezierStripIndex.Build(strips, f), new TilePlanOptions(1));
        AssertPartition(plan);
        Assert.Equal(2 + 2 * 4, plan.Tiles.Count);
        Assert.All(plan.Tiles.Where(t => t.Rect.Y >= 1024), t => Assert.Equal(1024, t.Size));
        Assert.All(plan.Tiles.Where(t => t.Rect.Y < 1024), t => Assert.Equal(512, t.Size));
        Assert.All(plan.Tiles.Where(t => t.Rect.Y == 0), t => Assert.Equal(3, t.BezierStrips.Count));
        Assert.All(plan.Tiles.Where(t => t.Rect.Y == 512), t => Assert.Empty(t.BezierStrips));
    }

    [Fact]
    public void Large_frames_are_partitioned_with_strips()
    {
        foreach (var f in new PixelFrame[] { new(30000, 1), new(12247, 12247), new(5000, 30000) })
        {
            var strips = Enumerable.Range(1, 40).Select(i => Horizontal(i, -0.5 + i * 0.002, 0.0005))
                .Select(s => s with { Path = new BezierPath(ValueList<RelPoint>.From(s.Path.Points.Select(p => new RelPoint(p.X, p.Y * f.HeightPx / f.LongSidePx)))) })
                .ToArray();
            var index = BezierStripIndex.Build(strips, f);
            var plan = TilePlan.Create(f, index, new TilePlanOptions(2));
            AssertPartition(plan);
            Assert.Equal(index.StripsTouchingFullScan(0, 0, f.WidthPx, f.HeightPx).ToHashSet(), plan.Tiles.SelectMany(t => t.BezierStrips).ToHashSet());
            Assert.Contains(plan.Tiles, t => t.Size < 1024);
        }
    }

    [Fact]
    public void To_local_is_relative_to_the_tile_origin()
    {
        var f = new PixelFrame(5000, 3000);
        var plan = TilePlan.Create(f);
        Gen.Select(Gen.Int[0, plan.Tiles.Count - 1], Gen.Double[0, 1], Gen.Double[0, 1]).Sample((i, u, v) =>
        {
            var t = plan.Tiles[i];
            var (x, y) = (t.Rect.X + u * t.Rect.Width, t.Rect.Y + v * t.Rect.Height);
            var (lx, ly) = t.ToLocal(x, y);
            Assert.Equal(x - t.Rect.X, lx);
            Assert.Equal(y - t.Rect.Y, ly);
            Assert.InRange(lx, 0, t.Rect.Width);
            Assert.InRange(ly, 0, t.Rect.Height);
            Assert.Equal((x, y), t.ToCanvas(lx, ly));
        });
        Assert.Equal((0.0, 0.0), plan.Tiles[^1].ToLocal(plan.Tiles[^1].Rect.X, plan.Tiles[^1].Rect.Y));
    }

    [Fact]
    public void Invalid_options_and_foreign_index_are_rejected()
    {
        var f = new PixelFrame(2000, 1000);
        Assert.Throws<ArgumentOutOfRangeException>(() => TilePlan.Create(f, null, new TilePlanOptions(0)));
        Assert.Throws<ArgumentException>(() => TilePlan.Create(f, BezierStripIndex.Build([], new PixelFrame(1000, 2000))));
        Assert.Equal(new[] { 8, 32, 128 }, new[] { 1024, 512, 256 }.Select(TilePlanOptions.Default.CapacityAt));
    }
}
