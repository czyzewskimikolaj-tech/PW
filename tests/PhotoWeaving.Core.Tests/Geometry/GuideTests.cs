using CsCheck;
using PhotoWeaving.Core.Collections;
using PhotoWeaving.Core.Geometry;
using PhotoWeaving.Core.Model;
using PhotoWeaving.Core.Tests.Model;

namespace PhotoWeaving.Core.Tests.Geometry;

public class GuideTests
{
    private static BezierPath Path(params (double X, double Y)[] pts) =>
        new(ValueList<RelPoint>.From(pts.Select(p => new RelPoint(p.X, p.Y))));

    [Fact]
    public void Guide_that_turns_back_is_rejected_by_the_model()
    {
        var uTurn = Path((-0.3, 0), (0.4, 0), (0.4, 0.2), (-0.3, 0.2));
        var sCurve = Path((-0.3, 0), (0, -0.2), (0, 0.2), (0.3, 0));
        Assert.False(new BezierGuideGeometry(0, uTurn).IsValid);
        Assert.True(new BezierGuideGeometry(0, sCurve).IsValid);
        // The same S curve turns back along a vertical set direction.
        Assert.False(new BezierGuideGeometry(90, sCurve).IsValid);
        // Collapsed handle: zero tangent at the start counts as turning (slope undefined).
        Assert.False(new BezierGuideGeometry(0, Path((-0.3, 0), (-0.3, 0), (0.1, 0.1), (0.3, 0))).IsValid);

        var p = ProjectEdits.AddStripSet(ModelGen.InitialProject(), out var id);
        Assert.Throws<ArgumentException>(() => ProjectEdits.SetStripSetGeometry(p, id, new BezierGuideGeometry(0, uTurn)));
        p = ProjectEdits.SetStripSetGeometry(p, id, new BezierGuideGeometry(0, sCurve));
        Assert.Empty(p.Validate());
        var bypass = p with { StripSets = ValueList.Of(p.StripSets[0] with { Geometry = new BezierGuideGeometry(0, uTurn) }) };
        Assert.Contains(bypass.Validate(), e => e.Contains("geometry"));
    }

    [Fact]
    public void Monotonicity_check_agrees_with_dense_sampling()
    {
        Gen.Select(ModelGen.AnyPath, Gen.Double[-180, 180]).Sample((path, angle) =>
        {
            var r = angle * Math.PI / 180;
            double ax = Math.Cos(r), ay = Math.Sin(r);
            // Margin of the condition |across'| < S·along' over t, normalised by the derivative size.
            var margin = double.PositiveInfinity;
            for (var s = 0; s < path.SegmentCount; s++)
                foreach (var t in Enumerable.Range(0, 2001).Select(i => i / 2000.0).Concat(Vertices(path, s, ax, ay)))
                {
                    var (dx, dy) = Derivative(path, s, t);
                    var along = dx * ax + dy * ay;
                    var across = -dx * ay + dy * ax;
                    var size = Math.Sqrt(dx * dx + dy * dy) + 1e-12;
                    margin = Math.Min(margin, (SetGeometry.MaxSlope * along - Math.Abs(across)) / size);
                }
            var valid = new BezierGuideGeometry(angle, path).IsValid;
            if (margin < -1e-9) Assert.False(valid);
            if (margin > 1e-3) Assert.True(valid);
        }, iter: 5000);
    }

    [Fact]
    public void Generated_monotone_guides_are_valid_and_evaluate_on_the_curve()
    {
        Gen.Double[-360, 360].SelectMany(a => ModelGen.MonotoneGuide(a).Select(p => (a, p))).Sample(c =>
        {
            var g = new BezierGuideGeometry(c.a, c.p);
            Assert.True(g.IsValid);
            var frame = new PixelFrame(30000, 5000);
            var curve = GuideCurve.Create(c.p, c.a, frame);
            var axes = SetAxes.FromAngle(c.a);
            for (var s = 0; s < c.p.SegmentCount; s++)
                foreach (var t in new[] { 0.0, 0.13, 0.5, 0.77, 1.0 })
                {
                    var (x, y) = GeoGen.CurvePoint(c.p, frame, s, t);
                    double dx = x - frame.CentreX, dy = y - frame.CentreY;
                    var (pos, _) = curve.Evaluate(axes.Along(dx, dy));
                    Assert.Equal(axes.Across(dx, dy), pos, 1e-6);
                }
            // Slope is the derivative of the position.
            var v = 0.5 * (curve.AlongStart + curve.AlongEnd) + 0.123;
            var (p0, slope) = curve.Evaluate(v);
            var (p1, _) = curve.Evaluate(v + 1e-3);
            Assert.Equal(slope, (p1 - p0) / 1e-3, 1e-2 * Math.Max(1, Math.Abs(slope)));
            // Beyond the ends the guide follows the end tangents.
            var (e0, s0) = curve.Evaluate(curve.AlongStart);
            var (eOut, sOut) = curve.Evaluate(curve.AlongStart - 1000);
            Assert.Equal(s0, sOut);
            Assert.Equal(e0 - 1000 * s0, eOut, 1e-6 * Math.Max(1, Math.Abs(eOut)));
        }, iter: 500);
    }

    /// <summary>
    /// Parameters in (0, 1) where S·along'(t) ± across'(t) (quadratics in t) reach an extreme. A grid alone misses a
    /// negative dip narrower than its step (seed 5TSFk-H9G-p2: dip of width ~1.5e-4 near t = 1).
    /// </summary>
    private static IEnumerable<double> Vertices(BezierPath path, int s, double ax, double ay)
    {
        var p = Enumerable.Range(3 * s, 4).Select(i => path.Points[i]).ToArray();
        for (var sign = -1; sign <= 1; sign += 2)
        {
            // Bernstein coefficients of the quadratic, from the control-point differences.
            var b = new double[3];
            for (var k = 0; k < 3; k++)
            {
                double dx = p[k + 1].X - p[k].X, dy = p[k + 1].Y - p[k].Y;
                b[k] = SetGeometry.MaxSlope * (dx * ax + dy * ay) + sign * (-dx * ay + dy * ax);
            }
            var denom = b[0] - 2 * b[1] + b[2];
            if (denom == 0) continue;
            var t = (b[0] - b[1]) / denom;
            if (t > 0 && t < 1) yield return t;
        }
    }

    private static (double X, double Y) Derivative(BezierPath path, int s, double t)
    {
        var p = Enumerable.Range(3 * s, 4).Select(i => path.Points[i]).ToArray();
        var u = 1 - t;
        double c0 = 3 * u * u, c1 = 6 * u * t, c2 = 3 * t * t;
        return (c0 * (p[1].X - p[0].X) + c1 * (p[2].X - p[1].X) + c2 * (p[3].X - p[2].X),
            c0 * (p[1].Y - p[0].Y) + c1 * (p[2].Y - p[1].Y) + c2 * (p[3].Y - p[2].Y));
    }
}
