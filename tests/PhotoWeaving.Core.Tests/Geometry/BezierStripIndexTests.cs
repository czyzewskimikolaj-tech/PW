using CsCheck;
using PhotoWeaving.Core.Collections;
using PhotoWeaving.Core.Geometry;
using PhotoWeaving.Core.Model;
using PhotoWeaving.Core.Tests.Model;

namespace PhotoWeaving.Core.Tests.Geometry;

public class BezierStripIndexTests
{
    private static readonly PixelFrame[] Frames = [new(1366, 768), new(30000, 5000), new(5000, 30000), new(12247, 12247), new(30000, 1)];

    private static readonly Gen<PixelFrame> AnyFrame = Gen.OneOf(Gen.Int[0, Frames.Length - 1].Select(i => Frames[i]), GeoGen.Frame);

    /// <summary>Paths that turn back, cross themselves, have cusps or collapse to a point.</summary>
    private static readonly BezierPath[] Pathological =
    [
        Path((-0.3, 0), (0.4, 0.4), (-0.4, 0.4), (0.3, 0)),
        Path((0, 0), (0.5, 0), (-0.5, 0), (0.1, 0)),
        Path((-0.2, -0.2), (0.3, 0.3), (-0.3, 0.3), (0.2, -0.2), (0.6, -0.6), (-0.6, -0.6), (-0.2, -0.2)),
        Path((0.1, 0.1), (0.1, 0.1), (0.1, 0.1), (0.1, 0.1)),
        Path((-0.4, 0), (0.4, 0.3), (-0.4, 0.3), (0.4, 0)),
    ];

    private static readonly Gen<BezierStrip[]> StripsWithPathological =
        Gen.Select(GeoGen.Strips, Gen.Int[0, Pathological.Length - 1], Gen.Double[0.001, 0.1], (strips, k, w) =>
            strips.Append(new BezierStrip(new BezierStripId(strips.Length + 1), new RelLength(w), null) { Path = Pathological[k] }).ToArray());

    private static BezierPath Path(params (double X, double Y)[] pts) =>
        new(ValueList<RelPoint>.From(pts.Select(p => new RelPoint(p.X, p.Y))));

    /// <summary>Point at a controlled distance (0–1.5 reach) from a random curve point, so the probes cluster around strip edges.</summary>
    private static Gen<(double X, double Y)> NearStrip(BezierStrip[] strips, PixelFrame f) =>
        Gen.Select(Gen.Int[0, strips.Length - 1], Gen.Int[0, 1000], Gen.Double[0, 1], Gen.Double[0, 2 * Math.PI], Gen.Double[0, 1.5],
            (k, s, t, angle, r) =>
            {
                var path = strips[k].Path;
                var (x, y) = GeoGen.CurvePoint(path, f, s % path.SegmentCount, t);
                var d = r * f.ToPixels(strips[k].Width);
                return (x + d * Math.Cos(angle), y + d * Math.Sin(angle));
            });

    private static Gen<(double X, double Y)> Probe(BezierStrip[] strips, PixelFrame f) =>
        strips.Length == 0 ? GeoGen.PointIn(f) : Gen.OneOf(GeoGen.PointIn(f), NearStrip(strips, f));

    private static readonly Gen<(BezierStrip[] Strips, PixelFrame Frame, (double X, double Y)[] Points)> Case =
        Gen.Select(StripsWithPathological, AnyFrame).SelectMany((strips, f) =>
            Probe(strips, f).Array[40].Select(points => (strips, f, points)));

    [Fact]
    public void Query_matches_full_scan_and_reach_equals_strip_width()
    {
        Case.Sample(c =>
        {
            var index = BezierStripIndex.Build(c.Strips, c.Frame);
            for (var i = 0; i < c.Strips.Length; i++)
            {
                var shape = index.Strips[i];
                Assert.Equal(c.Strips[i].Id, shape.Id);
                Assert.Equal(i, shape.ListIndex);
                Assert.Equal(c.Frame.ToPixels(c.Strips[i].Width), shape.ReachPx, 9);
                Assert.Equal(shape.HalfWidthPx, shape.ShadowLimitPx);
            }
            foreach (var (x, y) in c.Points)
            {
                var hits = index.Query(x, y);
                Assert.Equal(index.QueryFullScan(x, y), hits);
                Assert.True(hits.Select(h => h.ListIndex).SequenceEqual(hits.Select(h => h.ListIndex).Order()));
                // Independent check: strip i is hit iff the distance to its polyline is within its reach (the full width).
                var byIndex = hits.ToDictionary(h => h.ListIndex);
                for (var i = 0; i < c.Strips.Length; i++)
                {
                    var shape = index.Strips[i];
                    var d = GeoGen.DistanceToPolyline((x, y), shape.Polyline);
                    if (Math.Abs(d - shape.ReachPx) <= 1e-9 * (1 + shape.ReachPx)) continue;
                    Assert.Equal(d < shape.ReachPx, byIndex.ContainsKey(i));
                    if (byIndex.TryGetValue(i, out var hit))
                        Assert.Equal(shape.HalfWidthPx - d, hit.SignedDistancePx, 1e-9 * (1 + shape.ReachPx));
                }
            }
        }, iter: 150);
    }

    [Fact]
    public void Strips_touching_matches_full_scan_and_contains_every_hit_inside_the_rectangle()
    {
        Case.SelectMany(c => Gen.Double[0, 3000].Array[c.Points.Length].Select(sizes => (c, sizes))).Sample(t =>
        {
            var (c, sizes) = t;
            var index = BezierStripIndex.Build(c.Strips, c.Frame);
            for (var k = 0; k < c.Points.Length; k++)
            {
                var (x, y) = c.Points[k];
                var (x1, y1) = (x + sizes[k], y + sizes[(k + 1) % sizes.Length]);
                var touching = index.StripsTouching(x, y, x1, y1);
                Assert.Equal(index.StripsTouchingFullScan(x, y, x1, y1), touching);
                // Every strip reaching a point of the rectangle touches it: corners, centre and a degenerate rectangle.
                foreach (var (px, py) in new[] { (x, y), (x1, y1), (x, y1), (x1, y), (0.5 * (x + x1), 0.5 * (y + y1)) })
                    foreach (var hit in index.Query(px, py))
                        Assert.Contains(hit.Id, touching);
                Assert.Equal(index.Query(x, y).Select(h => h.Id), index.StripsTouching(x, y, x, y));
            }
        }, iter: 100);
    }

    [Fact]
    public void Flattened_polyline_stays_within_tolerance_of_the_curve()
    {
        var paths = Gen.OneOf(ModelGen.AnyPath, Gen.Int[0, Pathological.Length - 1].Select(i => Pathological[i]));
        Gen.Select(paths, AnyFrame, Gen.Double[0.01, 2]).Sample((path, f, tol) =>
        {
            var poly = BezierFlattener.Flatten(path, f, tol);
            Assert.Equal(f.ToPixels(path.Points[0]), poly[0]);
            Assert.Equal(f.ToPixels(path.Points[^1]), poly[^1]);
            for (var s = 0; s < path.SegmentCount; s++)
                for (var i = 0; i <= 200; i++)
                {
                    var q = GeoGen.CurvePoint(path, f, s, i / 200.0);
                    var d = GeoGen.DistanceToPolyline(q, poly);
                    Assert.True(d <= tol * (1 + 1e-9) + 1e-9, $"segment {s}, t {i / 200.0}: {d} > {tol}");
                }
        }, iter: 150);
    }

    [Fact]
    public void Empty_index_returns_nothing_and_project_order_is_list_order()
    {
        var f = new PixelFrame(4000, 3000);
        var empty = BezierStripIndex.Build([], f);
        Assert.Equal(0, empty.SegmentCount);
        Assert.Empty(empty.Query(10, 10));
        Assert.Empty(empty.StripsTouching(0, 0, 4000, 3000));

        var strips = new[]
        {
            new BezierStrip(new BezierStripId(7), new RelLength(0.02), null) { Path = Path((-0.4, 0), (-0.1, 0), (0.1, 0), (0.4, 0)) },
            new BezierStrip(new BezierStripId(3), new RelLength(0.05), null) { Path = Path((0, -0.3), (0, -0.1), (0, 0.1), (0, 0.3)) },
        };
        var index = BezierStripIndex.Build(strips, f);
        var hits = index.Query(f.CentreX, f.CentreY);
        Assert.Equal([new BezierStripId(7), new BezierStripId(3)], hits.Select(h => h.Id));
        Assert.Equal(40, hits[0].SignedDistancePx, 9);
        Assert.Equal(100, hits[1].SignedDistancePx, 9);
        // 120 px from the horizontal strip: beyond its reach (80 px); 60 px: in its shadow band, outside its edge.
        Assert.Equal([new BezierStripId(3)], index.Query(f.CentreX, f.CentreY + 120).Select(h => h.Id));
        var nearEdge = index.Query(f.CentreX + 1000, f.CentreY + 60);
        Assert.Equal(-20, Assert.Single(nearEdge).SignedDistancePx, 9);
    }
}
