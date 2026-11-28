using CsCheck;
using PhotoWeaving.Core.Collections;
using PhotoWeaving.Core.Geometry;
using PhotoWeaving.Core.Model;
using PhotoWeaving.Core.Tests.Model;

namespace PhotoWeaving.Core.Tests.Geometry;

internal static class GeoGen
{
    /// <summary>Frames within the canvas limits.</summary>
    public static readonly Gen<PixelFrame> Frame =
        from w in Gen.Int[1, CanvasLimits.MaxSidePx]
        from h in Gen.Int[1, (int)Math.Min(CanvasLimits.MaxSidePx, CanvasLimits.MaxPixels / w)]
        select new PixelFrame(w, h);

    public static readonly Gen<GapSettings> Gap =
        Gen.Select(Gen.Bool, Gen.Double[0, 0.05], (on, w) => new GapSettings(on, new RelLength(w)));

    /// <summary>Strip set with random geometry; width ≥ 0.004 L keeps it under 512 strips on any canvas.</summary>
    public static readonly Gen<StripSet> Set =
        Gen.Select(ModelGen.Geometry, Gen.Double[0.004, 0.4], Gap, (g, w, gap) =>
            new StripSet(new StripSetId(1), new RelLength(w), gap, ValueList<SourceId>.Empty) { Geometry = g });

    public static Gen<(double X, double Y)> PointIn(PixelFrame f) =>
        Gen.Select(Gen.Double[0, f.WidthPx], Gen.Double[0, f.HeightPx], (x, y) => (x, y));

    public static readonly Gen<BezierStrip[]> Strips =
        Gen.Select(ModelGen.AnyPath, Gen.Double[0.001, 0.1], (path, w) => (path, w)).Array[0, 12]
            .Select(a => a.Select((s, i) => new BezierStrip(new BezierStripId(i + 1), new RelLength(s.w), null) { Path = s.path }).ToArray());

    /// <summary>Cubic Bézier point of segment s at t, in frame pixels; independent of the code under test.</summary>
    public static (double X, double Y) CurvePoint(BezierPath path, PixelFrame f, int s, double t)
    {
        var p = Enumerable.Range(3 * s, 4).Select(i => f.ToPixels(path.Points[i])).ToArray();
        var u = 1 - t;
        double b0 = u * u * u, b1 = 3 * u * u * t, b2 = 3 * u * t * t, b3 = t * t * t;
        return (b0 * p[0].X + b1 * p[1].X + b2 * p[2].X + b3 * p[3].X, b0 * p[0].Y + b1 * p[1].Y + b2 * p[2].Y + b3 * p[3].Y);
    }

    public static double DistanceToPolyline((double X, double Y) q, IReadOnlyList<(double X, double Y)> poly)
    {
        var best = double.PositiveInfinity;
        for (var i = 0; i + 1 < poly.Count; i++)
        {
            double ax = poly[i].X, ay = poly[i].Y, ex = poly[i + 1].X - ax, ey = poly[i + 1].Y - ay;
            var len2 = ex * ex + ey * ey;
            var t = len2 > 0 ? Math.Clamp(((q.X - ax) * ex + (q.Y - ay) * ey) / len2, 0, 1) : 0;
            double dx = q.X - ax - t * ex, dy = q.Y - ay - t * ey;
            best = Math.Min(best, Math.Sqrt(dx * dx + dy * dy));
        }
        return best;
    }
}
