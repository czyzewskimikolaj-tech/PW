using CsCheck;
using PhotoWeaving.Core.Collections;
using PhotoWeaving.Core.Geometry;
using PhotoWeaving.Core.Model;
using PhotoWeaving.Core.Tests.Model;

namespace PhotoWeaving.Core.Tests.Geometry;

public class StripSetLayoutTests
{
    private static StripSet Straight(double angle, double offset, double width, GapSettings? gap = null) =>
        new(new StripSetId(1), new RelLength(width), gap ?? new GapSettings(false, RelLength.Zero), ValueList<SourceId>.Empty)
        {
            Geometry = new StraightGeometry(angle, new RelLength(offset)),
        };

    /// <summary>A point on strip 0's centreline, computed from the model data, not from the evaluator.</summary>
    private static (double X, double Y) Anchor(SetGeometry g, PixelFrame f)
    {
        var r = g.AngleDeg * Math.PI / 180;
        double nx = -Math.Sin(r), ny = Math.Cos(r);
        return g switch
        {
            StraightGeometry s => (f.CentreX + f.ToPixels(s.Offset) * nx, f.CentreY + f.ToPixels(s.Offset) * ny),
            SineGeometry s => (f.CentreX + f.ToPixels(s.Amplitude) * Math.Sin(s.PhaseDeg * Math.PI / 180) * nx,
                f.CentreY + f.ToPixels(s.Amplitude) * Math.Sin(s.PhaseDeg * Math.PI / 180) * ny),
            BezierGuideGeometry b => f.ToPixels(b.Path.Points[0]),
            _ => throw new ArgumentOutOfRangeException(nameof(g)),
        };
    }

    [Fact]
    public void Strip_at_the_anchor_keeps_number_zero_for_any_width_and_gap()
    {
        Gen.Select(ModelGen.Geometry, Gen.Double[0.004, 0.5], Gen.Double[0.004, 0.5], GeoGen.Gap, GeoGen.Gap, GeoGen.Frame)
            .Sample((g, w1, w2, gap1, gap2, frame) =>
            {
                var anchor = Anchor(g, frame);
                foreach (var (w, gap) in new[] { (w1, gap1), (w2, gap2) })
                {
                    var set = Straight(0, 0, w, gap) with { Geometry = g };
                    var hit = StripSetLayout.Create(set, frame).Hit(anchor.X, anchor.Y);
                    Assert.Equal(0, hit.Number);
                    Assert.True(hit.IsInside);
                }
            }, iter: 2000);
    }

    [Fact]
    public void Canvas_centre_is_strip_zero_for_unshifted_straight_sets()
    {
        Gen.Select(Gen.Double[-720, 720], Gen.Double[1e-4, 2], GeoGen.Gap, GeoGen.Frame).Sample((angle, w, gap, frame) =>
        {
            var hit = StripSetLayout.Create(Straight(angle, 0, w, gap), frame).Hit(frame.CentreX, frame.CentreY);
            Assert.Equal(0, hit.Number);
            Assert.Equal(frame.ToPixels(new RelLength(w)) / 2, hit.SignedDistancePx, 9);
        }, iter: 1000);
    }

    [Fact]
    public void Numbers_and_distances_do_not_depend_on_frame_resolution()
    {
        // Proxy and full-resolution frames with the same aspect map the same relative point to the same strip.
        Gen.Select(GeoGen.Set, Gen.Int[1, 8], Gen.Int[1, 8], Gen.Double[0, 1], Gen.Double[0, 1], Gen.Int[2, 30])
            .Sample((set, aw, ah, fx, fy, scale) =>
            {
                var small = new PixelFrame(aw * 100, ah * 100);
                var big = new PixelFrame(aw * 100 * scale, ah * 100 * scale);
                var ls = StripSetLayout.Create(set, small);
                double x = fx * small.WidthPx, y = fy * small.HeightPx;
                var a = ls.Hit(x, y);
                var b = StripSetLayout.Create(set, big).Hit(fx * big.WidthPx, fy * big.HeightPx);
                // Skip points on the boundary between two numbers (middle of the gap), where rounding may pick either.
                double dx = x - small.CentreX, dy = y - small.CentreY;
                var m = (ls.Axes.Across(dx, dy) - ls.Centreline.Evaluate(ls.Axes.Along(dx, dy)).Position) / ls.PitchPx + 0.5;
                if (Math.Abs(m - Math.Round(m)) < 1e-7) return;
                Assert.Equal(a.Number, b.Number);
                Assert.Equal(a.SignedDistancePx * scale, b.SignedDistancePx, 1e-6 * big.LongSidePx);
            }, iter: 2000);
    }

    [Fact]
    public void Straight_signed_distance_matches_projection_on_the_nearest_centreline()
    {
        Gen.Select(Gen.Double[-360, 360], Gen.Double[-0.5, 0.5], Gen.Double[0.004, 0.5], GeoGen.Gap, GeoGen.Frame)
            .SelectMany((angle, offset, w, gap, frame) => GeoGen.PointIn(frame).Array[20]
                .Select(points => (angle, offset, w, gap, frame, points)))
            .Sample(c =>
            {
                var set = Straight(c.angle, c.offset, c.w, c.gap);
                var layout = StripSetLayout.Create(set, c.frame);
                var r = c.angle * Math.PI / 180;
                double ax = Math.Cos(r), ay = Math.Sin(r), nx = -ay, ny = ax;
                var pitch = c.frame.ToPixels(set.Pitch);
                var half = c.frame.ToPixels(set.Width) / 2;
                var kMax = (int)Math.Ceiling((Math.Sqrt(2) * c.frame.LongSidePx + Math.Abs(c.frame.ToPixels(set.Geometry is StraightGeometry s ? s.Offset : RelLength.Zero))) / pitch) + 2;
                foreach (var (x, y) in c.points)
                {
                    int bestK = 0;
                    var best = double.PositiveInfinity;
                    for (var k = -kMax; k <= kMax; k++)
                    {
                        // Distance from the point to centreline k: a line through c_k with direction a.
                        var ck = c.frame.ToPixels(new RelLength(c.offset)) + k * pitch;
                        double px = x - (c.frame.CentreX + ck * nx), py = y - (c.frame.CentreY + ck * ny);
                        var d = Math.Abs(px * ay - py * ax);
                        if (d < best) (best, bestK) = (d, k);
                    }
                    var hit = layout.Hit(x, y);
                    var tol = 1e-9 * c.frame.LongSidePx;
                    Assert.Equal(half - best, hit.SignedDistancePx, tol);
                    if (Math.Abs(best - pitch / 2) > tol) Assert.Equal(bestK, hit.Number);
                }
            }, iter: 300);
    }

    [Fact]
    public void Gap_widens_the_pitch_and_a_disabled_gap_counts_as_zero()
    {
        var frame = new PixelFrame(4000, 3000);
        var withGap = StripSetLayout.Create(Straight(0, 0, 0.01, new GapSettings(true, new RelLength(0.005))), frame);
        var disabled = StripSetLayout.Create(Straight(0, 0, 0.01, new GapSettings(false, new RelLength(0.005))), frame);
        var zero = StripSetLayout.Create(Straight(0, 0, 0.01, new GapSettings(true, RelLength.Zero)), frame);
        Assert.Equal(60, withGap.PitchPx, 9);
        Assert.Equal(40, disabled.PitchPx, 9);
        Assert.Equal(30, withGap.ShadowLimitPx, 9);

        // Angle 0: strips run along +X, numbers grow along +Y. Strip 1 is centred 60 px below the centre, 40 px wide.
        double cx = frame.CentreX, cy = frame.CentreY;
        Assert.Equal(new StripHit(1, 20), withGap.Hit(cx, cy + 60));
        Assert.Equal(1, withGap.Hit(cx, cy + 79.9).Number);
        Assert.True(withGap.Hit(cx, cy + 79.9).IsInside);
        Assert.False(withGap.Hit(cx, cy + 80.1).IsInside);
        Assert.Equal(-10, withGap.Hit(cx, cy + 90).SignedDistancePx, 9);
        Assert.Equal(2, withGap.Hit(cx, cy + 91).Number);

        for (var y = 0.5; y < frame.HeightPx; y += 7.3)
            Assert.Equal(zero.Hit(cx + 3, y), disabled.Hit(cx + 3, y));
    }

    [Fact]
    public void Number_range_contains_every_hit_and_equals_the_corner_numbers_for_straight_sets()
    {
        Gen.Select(GeoGen.Set, GeoGen.Frame).SelectMany((set, frame) => GeoGen.PointIn(frame).Array[200]
                .Select(points => (set, frame, points)))
            .Sample(c =>
            {
                var layout = StripSetLayout.Create(c.set, c.frame);
                var range = layout.NumberRange;
                var corners = new[] { (0.0, 0.0), (c.frame.WidthPx, 0.0), (0.0, c.frame.HeightPx), (c.frame.WidthPx, c.frame.HeightPx) };
                foreach (var (x, y) in c.points.Concat(corners))
                    Assert.True(range.Contains(layout.Hit(x, y).Number), $"{layout.Hit(x, y).Number} outside {range}");
                if (c.set.Geometry is StraightGeometry)
                {
                    var numbers = corners.Select(p => layout.Hit(p.Item1, p.Item2).Number).ToList();
                    Assert.Equal(new StripNumberRange(numbers.Min(), numbers.Max()), range);
                }
            }, iter: 500);
    }

    private static StripSet WithGeometry(SetGeometry g, double width) =>
        new(new StripSetId(1), new RelLength(width), new GapSettings(false, RelLength.Zero), ValueList<SourceId>.Empty) { Geometry = g };

    /// <summary>Sines up to the slope limit and up to 200 cycles per longer side.</summary>
    private static readonly Gen<SetGeometry> SteepSine =
        Gen.Select(Gen.Double[-360, 360], Gen.Double[0, SetGeometry.MaxSlope], Gen.Double[0.5, 200], Gen.Double[-360, 360],
            (a, slope, f, ph) => (SetGeometry)new SineGeometry(a, new RelLength(slope / (2 * Math.PI * f)), f, ph))
            .Where(g => g.IsValid); // rounding can put slope/(2πf)·2πf just over MaxSlope

    /// <summary>Guides with short steps and large across offsets (slopes up to the limit).</summary>
    private static readonly Gen<SetGeometry> SteepGuide =
        Gen.Double[-360, 360].SelectMany(a => Gen.Int[1, 6].SelectMany(n => Gen.Select(
            Gen.Double[-0.8, 0], Gen.Double[0.0005, 0.1].Array[3 * n], Gen.Double[-0.4, 0.4].Array[3 * n + 1], (start, steps, across) =>
            {
                var r = a * Math.PI / 180;
                double ax = Math.Cos(r), ay = Math.Sin(r), nx = -ay, ny = ax;
                var pts = new RelPoint[3 * n + 1];
                var along = start;
                for (var k = 0; k < pts.Length; k++)
                {
                    if (k > 0) along += steps[k - 1];
                    pts[k] = new RelPoint(along * ax + across[k] * nx, along * ay + across[k] * ny);
                }
                return (SetGeometry)new BezierGuideGeometry(a, new BezierPath(ValueList<RelPoint>.From(pts)));
            }))).Where(g => g.IsValid);

    [Fact]
    public void Number_range_contains_every_pixel_for_steep_sines_and_guides()
    {
        var frames = Gen.Select(Gen.Int[1, 320], Gen.Int[1, 320], (w, h) => new PixelFrame(w, h));
        Gen.Select(Gen.OneOf(SteepSine, SteepGuide), Gen.Double[0.002, 0.05], frames).Sample((g, width, frame) =>
        {
            var layout = StripSetLayout.Create(WithGeometry(g, width), frame);
            var range = layout.NumberRange;
            for (var y = 0; y < frame.HeightPx; y++)
                for (var x = 0; x < frame.WidthPx; x++)
                {
                    var n = layout.Hit(x + 0.5, y + 0.5).Number;
                    if (!range.Contains(n)) Assert.Fail($"pixel ({x}, {y}) has strip {n} outside {range}");
                }
        }, iter: 150);
    }

    [Fact]
    public void Number_range_contains_sampled_points_of_steep_sets_on_large_frames()
    {
        Gen.Select(Gen.OneOf(SteepSine, SteepGuide), Gen.Double[0.002, 0.05], GeoGen.Frame)
            .SelectMany((g, width, frame) => GeoGen.PointIn(frame).Array[2000].Select(points => (g, width, frame, points)))
            .Sample(c =>
            {
                var layout = StripSetLayout.Create(WithGeometry(c.g, c.width), c.frame);
                var range = layout.NumberRange;
                foreach (var (x, y) in c.points)
                    Assert.True(range.Contains(layout.Hit(x, y).Number), $"{layout.Hit(x, y).Number} outside {range}");
            }, iter: 300);
    }

    [Fact]
    public void Steep_sine_number_range_stays_close_to_the_strips_on_the_canvas()
    {
        // Amplitude 0.4, 100 cycles, width 0.003 on 30000×5000 at 0°: |w| ≤ 2500 + 12000 px, pitch 90 px → 323 strips.
        var canvas = Canvas.TryCreate(30000, 5000).Canvas!;
        var steep = WithGeometry(new SineGeometry(0, new RelLength(0.4), 100, 0), 0.003);
        var count = StripLimits.StripCount(steep, canvas);
        Assert.InRange(count, 323, 360);
        Assert.True(StripLimits.Fits(steep, canvas));
        Assert.InRange(StripLimits.StripCount(WithGeometry(new SineGeometry(0, new RelLength(0.05), 100, 0), 0.003), canvas), 89, 100);

        // Every pixel row of a column through a crest and a trough, so the extreme numbers really occur.
        var layout = StripSetLayout.Create(steep, PixelFrame.Of(canvas));
        var seen = new SortedSet<int>();
        foreach (var x in new[] { 15000 + 75, 15000 + 225 })
            for (var y = 0; y < 5000; y++)
                seen.Add(layout.Hit(x + 0.5, y + 0.5).Number);
        Assert.Equal(323, seen.Max - seen.Min + 1);
    }

    [Fact]
    public void Sets_over_512_strips_are_rejected()
    {
        var canvas = Canvas.TryCreate(4000, 3000).Canvas!;
        // Angle 0 on 4000×3000: across extent 3000 px = 0.75 L; pitch 30 px gives numbers -50..50.
        Assert.Equal(101, StripLimits.StripCount(Straight(0, 0, 0.75 / 100), canvas));
        Assert.True(StripLimits.Fits(Straight(0, 0, 0.75 / 500), canvas));
        Assert.False(StripLimits.Fits(Straight(0, 0, 0.75 / 520), canvas));

        var p = ProjectEdits.AddStripSet(Project.Create(canvas), out var id);
        Assert.Throws<ProjectEditException>(() => ProjectEdits.SetStripSetWidth(p, id, new RelLength(0.75 / 520)));
        p = ProjectEdits.SetStripSetWidth(p, id, new RelLength(0.75 / 500));
        Assert.Empty(p.Validate());

        // Turning the gap off shrinks the pitch; a wider canvas adds strips across a vertical set.
        p = ProjectEdits.SetStripSetGap(p, id, new GapSettings(true, new RelLength(0.75 / 600)));
        p = ProjectEdits.SetStripSetWidth(p, id, new RelLength(0.75 / 600));
        Assert.Throws<ProjectEditException>(() => ProjectEdits.SetStripSetGap(p, id, new GapSettings(false, new RelLength(0.75 / 600))));
        var tall = Canvas.TryCreate(3000, 4000).Canvas!;
        p = ProjectEdits.SetStripSetWidth(p, id, new RelLength(0.75 / 300));
        p = ProjectEdits.SetStripSetGap(p, id, GapSettings.Default);
        Assert.True(ProjectEdits.CanSetCanvas(p, tall));
        var tooNarrow = ProjectEdits.SetStripSetWidth(p, id, new RelLength(0.75 / 510));
        Assert.False(ProjectEdits.CanSetCanvas(tooNarrow, tall));
        Assert.Throws<ProjectEditException>(() => ProjectEdits.SetCanvas(tooNarrow, tall));

        // The rejection names only the offending set, not one that still fits.
        var two = ProjectEdits.AddStripSet(tooNarrow, out var fitting);
        Assert.Equal(new[] { id }, ProjectEdits.SetsOverStripLimit(two, tall));
        Assert.Empty(ProjectEdits.SetsOverStripLimit(two, canvas));
        var ex = Assert.Throws<ProjectEditException>(() => ProjectEdits.SetCanvas(two, tall));
        Assert.Equal(ProjectEditError.StripLimit, ex.Error);
        Assert.Equal(new[] { id }, ex.Sets);
        Assert.Contains($"{id.Value} would exceed", ex.Message);
        Assert.DoesNotContain($"{fitting.Value} would", ex.Message);

        var bypass = p with { StripSets = ValueList.Of(p.StripSets[0] with { Width = new RelLength(1e-4) }) };
        Assert.Contains(bypass.Validate(), e => e.Contains("512"));
    }

    [Fact]
    public void New_sets_get_straight_geometry_with_distinct_angles()
    {
        var p = ModelGen.InitialProject();
        for (var i = 0; i < ProjectLimits.MaxStripSets; i++)
            p = ProjectEdits.AddStripSet(p, out _);
        var angles = p.StripSets.Select(s => Assert.IsType<StraightGeometry>(s.Geometry).AngleDeg).ToList();
        Assert.Equal(angles.Count, angles.Distinct().Count());
    }
}
