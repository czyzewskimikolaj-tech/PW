using CsCheck;
using PhotoWeaving.Core.Collections;
using PhotoWeaving.Core.Geometry;
using PhotoWeaving.Core.Model;
using PhotoWeaving.Core.Tests.Model;

namespace PhotoWeaving.Core.Tests.Geometry;

public class GuideTableTests
{
    /// <summary>Largest canvases allowed: 30 000 px long side, and a 150 Mpx square.</summary>
    private static readonly PixelFrame[] LargeFrames = [new(30000, 5000), new(5000, 30000), new(12247, 12247), new(30000, 1)];

    private static readonly Gen<StripSet[]> Sets = GeoGen.Set.Array[1, 4]
        .Select(a => a.Select((s, i) => s with { Id = new StripSetId(i + 1) }).ToArray());

    [Fact]
    public void Fixed_point_nodes_are_within_0_1_px_on_a_30000_px_canvas()
    {
        Gen.Select(Sets, Gen.Int[0, LargeFrames.Length - 1]).Sample((sets, fi) =>
        {
            var frame = LargeFrames[fi];
            var table = GuideTable.Build(sets, frame);
            Assert.Equal(sets.Length * GuideTable.BytesPerSet, table.Pixels.Length);
            for (var r = 0; r < sets.Length; r++)
            {
                var row = table.Rows[r];
                var line = StripSetLayout.Create(sets[r], frame).Centreline;
                Assert.True(row.MaxQuantizationErrorPx <= 0.1, $"quantisation {row.MaxQuantizationErrorPx}");
                for (var i = 0; i < GuideTable.NodesPerRow; i += 7)
                {
                    var (pos, slope) = line.Evaluate(row.AlongStartPx + i * row.NodeSpacingPx);
                    var decoded = row.PositionBasePx + table.ReadFixed(r, GuideTable.TexelsPerNode * i) * row.PositionStepPx;
                    Assert.True(Math.Abs(decoded - pos) <= 0.1, $"node {i}: {decoded} vs {pos}");
                    Assert.True(Math.Abs(decoded - pos) <= row.PositionStepPx / 2 * (1 + 1e-9));
                    Assert.Equal(slope, GuideTable.DecodeSlope(table.ReadFixed(r, GuideTable.TexelsPerNode * i + 1)), GuideTable.SlopeUnit);
                }
                for (var t = 0; t < GuideTable.TexelsPerSet; t += 997)
                    Assert.Equal(255, table.Pixels[r * GuideTable.BytesPerSet + t * GuideTable.BytesPerTexel + 3]);
            }
        }, iter: 60);
    }

    [Fact]
    public void Decoded_table_matches_exact_geometry_between_nodes()
    {
        // All geometries, including multi-segment guides with corners.
        Gen.Select(GeoGen.Set, Gen.Int[0, LargeFrames.Length - 1]).SelectMany((set, fi) =>
                GeoGen.PointIn(LargeFrames[fi]).Array[50].Select(points => (set, frame: LargeFrames[fi], points)))
            .Sample(c =>
            {
                var table = GuideTable.Build([c.set], c.frame);
                var layout = StripSetLayout.Create(c.set, c.frame);
                foreach (var (x, y) in c.points)
                {
                    var exact = layout.Hit(x, y);
                    var fromTable = table.Hit(0, x, y);
                    var dx = x - c.frame.CentreX;
                    var dy = y - c.frame.CentreY;
                    var (_, slope) = layout.Centreline.Evaluate(layout.Axes.Along(dx, dy));
                    // Position error measured across the strip edge (perpendicular), the quantity the render sees.
                    var (g, _) = layout.Centreline.Evaluate(layout.Axes.Along(dx, dy));
                    var (gt, _) = table.Evaluate(0, layout.Axes.Along(dx, dy));
                    Assert.True(Math.Abs(g - gt) / Math.Sqrt(1 + slope * slope) <= 0.1, $"{g} vs {gt}");
                    // Near the edge (anti-aliasing band); far inside, the slope error scales with the distance.
                    if (exact.Number == fromTable.Number && Math.Abs(exact.SignedDistancePx) <= 10)
                        Assert.True(Math.Abs(exact.SignedDistancePx - fromTable.SignedDistancePx) <= 0.1,
                            $"{exact} vs {fromTable}");
                }
                Assert.True(table.Rows[0].MaxInterpolationErrorPx >= 0);
            }, iter: 200);
    }

    /// <summary>Multi-segment guides: joints are corners (g' jumps) unless the handles happen to be collinear.</summary>
    private static readonly Gen<StripSet> CorneredGuide = GeoGen.Set.Where(s => s.Geometry is BezierGuideGeometry { Path.SegmentCount: > 1 });

    /// <summary>Largest perpendicular error |g − g_table| / √(1 + g′²) over the row, probing densely around every joint.</summary>
    private static double PerpendicularError(GuideTable table, StripSetLayout layout, IEnumerable<double> extraProbes)
    {
        var row = table.Rows[0];
        var h = row.NodeSpacingPx;
        var probes = layout.Centreline.Breakpoints
            .SelectMany(b => Enumerable.Range(-200, 401).Select(k => b + k * h / 100).Append(b - 1e-6).Append(b + 1e-6))
            .Concat(extraProbes)
            .Where(v => v >= layout.AlongMin && v <= layout.AlongMax);
        var worst = 0.0;
        foreach (var v in probes)
        {
            var (g, slope) = layout.Centreline.Evaluate(v);
            var (gt, _) = table.Evaluate(0, v);
            worst = Math.Max(worst, Math.Abs(g - gt) / Math.Sqrt(1 + slope * slope));
        }
        return worst;
    }

    [Fact]
    public void Decoded_table_is_within_0_1_px_at_guide_corners_on_a_30000_px_canvas()
    {
        var worst = 0.0;
        Gen.Select(CorneredGuide, Gen.Int[0, LargeFrames.Length - 1], Gen.Double[0, 1].Array[200]).Sample((set, fi, us) =>
        {
            var frame = LargeFrames[fi];
            var table = GuideTable.Build([set], frame);
            var layout = StripSetLayout.Create(set, frame);
            var err = PerpendicularError(table, layout, us.Select(u => layout.AlongMin + u * (layout.AlongMax - layout.AlongMin)));
            worst = Math.Max(worst, err);
            Assert.True(err <= 0.1, $"perpendicular error {err} px on {frame.WidthPx}x{frame.HeightPx}");
        }, iter: 300);
        Assert.True(worst <= 0.1, $"worst {worst}");
    }

    private static StripSet GuideSet(params (double Along, double Across)[] pts) =>
        new(new StripSetId(1), new RelLength(0.01), GapSettings.Default, ValueList<SourceId>.Empty)
        {
            Geometry = new BezierGuideGeometry(0, new BezierPath(ValueList<RelPoint>.From(pts.Select(p => new RelPoint(p.Along, p.Across))))),
        };

    /// <summary>Three-segment guide at 0°: flat, then <paramref name="midSlope"/> over <paramref name="midAlong"/>, then <paramref name="endSlope"/>.</summary>
    private static StripSet ThreeSegmentGuide(double joint, double midAlong, double midSlope, double endSlope)
    {
        var (j2, c2) = (joint + midAlong, midSlope * midAlong);
        return GuideSet(
            (-0.4, 0), (-0.3, 0), (joint - 0.1, 0), (joint, 0),
            (joint + midAlong / 3, c2 / 3), (joint + 2 * midAlong / 3, 2 * c2 / 3), (j2, c2),
            (j2 + 0.05, c2 + endSlope * 0.05), (j2 + 0.1, c2 + endSlope * 0.1), (j2 + 0.2, c2 + endSlope * 0.2));
    }

    [Theory]
    [InlineData(-1e-9)]
    [InlineData(0.0)]
    [InlineData(1e-9)]
    public void Corner_on_a_node_is_within_0_1_px(double offsetPx)
    {
        var frame = new PixelFrame(30000, 5000);
        var probe = StripSetLayout.Create(GuideSet((-0.4, 0), (-0.3, 0), (-0.2, 0), (0, 0)), frame);
        var h = (probe.AlongMax - probe.AlongMin) / (GuideTable.NodesPerRow - 1);
        var node = probe.AlongMin + 1000 * h + offsetPx;
        var set = ThreeSegmentGuide(node / frame.LongSidePx, 0.05, 3, -2);
        Assert.True(set.Geometry.IsValid);
        var table = GuideTable.Build([set], frame);
        var layout = StripSetLayout.Create(set, frame);
        Assert.True(PerpendicularError(table, layout, []) <= 0.1);
        Assert.True(table.Rows[0].MaxInterpolationErrorPx <= 0.1);
    }

    [Theory]
    [InlineData(1.0, 1.0, -1.0)]
    [InlineData(1.0, 200.0, 0.0)]
    [InlineData(0.1, 200.0, 0.0)]
    [InlineData(5.0, -150.0, 3.0)]
    [InlineData(14.0, 50.0, -50.0)]
    public void Two_corners_in_one_interval_are_within_0_1_px(double midPx, double midSlope, double endSlope)
    {
        // Regression: a middle segment shorter than the node spacing put two corners into one interval (1 px: 0.56 px,
        // step 0 → 200 → 0: 112 px). Breakpoints are now a variable-length list per interval.
        var frame = new PixelFrame(30000, 5000);
        var set = ThreeSegmentGuide(0, midPx / frame.LongSidePx, midSlope, endSlope);
        Assert.True(set.Geometry.IsValid);
        var table = GuideTable.Build([set], frame);
        var measured = PerpendicularError(table, StripSetLayout.Create(set, frame), []);
        Assert.True(measured <= 0.1, $"measured {measured}");
        Assert.True(table.Rows[0].MaxInterpolationErrorPx <= 0.1, $"row {table.Rows[0].MaxInterpolationErrorPx}");
        Assert.True(StripLimits.TableFits(set, Canvas.TryCreate(30000, 5000).Canvas!));
    }

    [Fact]
    public void Zigzag_of_one_pixel_segments_is_within_0_1_px()
    {
        // 40 corners 1 px apart: several per node interval.
        var frame = new PixelFrame(30000, 5000);
        var pts = new List<(double, double)> { (-0.4, 0), (-0.3, 0), (-0.1, 0), (0, 0) };
        var (a, c) = (0.0, 0.0);
        for (var k = 0; k < 40; k++)
        {
            var da = 1.0 / frame.LongSidePx;
            var dc = (k % 2 == 0 ? 30 : -30) * da;
            pts.Add((a + da / 3, c + dc / 3));
            pts.Add((a + 2 * da / 3, c + 2 * dc / 3));
            (a, c) = (a + da, c + dc);
            pts.Add((a, c));
        }
        pts.AddRange([(a + 0.05, c), (a + 0.1, c), (a + 0.3, c)]);
        var set = GuideSet(pts.ToArray());
        Assert.True(set.Geometry.IsValid);
        var table = GuideTable.Build([set], frame);
        Assert.True(table.BreakCount(0) >= 40);
        var layout = StripSetLayout.Create(set, frame);
        var probes = Enumerable.Range(0, 4001).Select(k => (k - 2000) * 0.01);
        var measured = PerpendicularError(table, layout, probes);
        Assert.True(measured <= 0.1, $"measured {measured}");
        Assert.True(table.Rows[0].MaxInterpolationErrorPx <= 0.1, $"row {table.Rows[0].MaxInterpolationErrorPx}");
    }

    [Fact]
    public void Guide_over_the_table_error_is_rejected_like_a_sine()
    {
        // More corners than the breakpoint list holds: the smallest jumps are dropped and the error exceeds 0.1 px.
        var frame = new PixelFrame(30000, 5000);
        var canvas = Canvas.TryCreate(30000, 5000).Canvas!;
        var n = GuideTable.MaxBreaks + 200;
        var pts = new List<(double, double)> { (-0.45, 0) };
        var da = 0.9 / n;
        for (var k = 0; k < n; k++)
        {
            var a0 = -0.45 + k * da;
            var dc = (k % 2 == 0 ? 2 : -2) * da;
            var c0 = k % 2 == 0 ? 0 : 2 * da;
            pts.Add((a0 + da / 3, c0 + dc / 3));
            pts.Add((a0 + 2 * da / 3, c0 + 2 * dc / 3));
            pts.Add((a0 + da, c0 + dc));
        }
        var set = GuideSet(pts.ToArray());
        Assert.True(set.Geometry.IsValid);
        Assert.True(GuideTable.ErrorPx(set, frame) > GuideTable.MaxAllowedErrorPx);
        Assert.False(StripLimits.TableFits(set, canvas));
        var p = ProjectEdits.AddStripSet(Project.Create(canvas), out var id);
        var ex = Assert.Throws<ProjectEditException>(() => ProjectEdits.SetStripSetGeometry(p, id, set.Geometry));
        Assert.Equal(ProjectEditError.TableError, ex.Error);
        Assert.Contains("guide table error", ex.Message);
    }

    [Fact]
    public void Position_scale_fits_24_bits_with_the_finest_power_of_two_step()
    {
        Gen.Select(Gen.Double[-1e6, 1e6], Gen.Double[0, 2e6]).Sample((min, range) =>
        {
            var (b, step) = GuideTable.PositionScale(min, min + range);
            Assert.True(b <= min);
            Assert.True((min + range - b) / step <= GuideTable.FixedMax);
            Assert.Equal(step, Math.ScaleB(1.0, Math.ILogB(step)));
            if (step > Math.ScaleB(1.0, GuideTable.MinPositionStepExponent))
                Assert.True((min + range - Math.Floor(min / (step / 2)) * (step / 2)) / (step / 2) > GuideTable.FixedMax);
        });
    }

    [Fact]
    public void Slope_encoding_round_trips_and_clamps()
    {
        Assert.Equal(GuideTable.SlopeZero, GuideTable.EncodeSlope(0));
        Assert.Equal(GuideTable.FixedMax, GuideTable.EncodeSlope(1e9));
        Assert.Equal(0, GuideTable.EncodeSlope(-1e9));
        Assert.True(GuideTable.MaxEncodableSlope >= SetGeometry.MaxSlope);
        Gen.Double[-SetGeometry.MaxSlope, SetGeometry.MaxSlope].Sample(s =>
            Assert.True(Math.Abs(GuideTable.DecodeSlope(GuideTable.EncodeSlope(s)) - s) <= GuideTable.SlopeUnit / 2));
    }

    [Fact]
    public void Straight_set_row_is_constant_with_zero_slope()
    {
        var set = new StripSet(new StripSetId(3), new RelLength(0.01), GapSettings.Default, ValueList<SourceId>.Empty)
        {
            Geometry = new StraightGeometry(30, new RelLength(0.1)),
        };
        var table = GuideTable.Build([set], new PixelFrame(30000, 20000));
        var row = table.Rows[0];
        Assert.Equal(new StripSetId(3), row.SetId);
        Assert.Equal(0, row.MaxQuantizationErrorPx);
        Assert.Equal(3000, table.Evaluate(0, 1234.5).Position, 9);
        Assert.Equal(0, table.Evaluate(0, -7000).Slope);
    }
}
