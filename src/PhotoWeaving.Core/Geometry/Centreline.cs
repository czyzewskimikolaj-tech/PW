using PhotoWeaving.Core.Model;

namespace PhotoWeaving.Core.Geometry;

/// <summary>
/// Centreline of strip 0 of a set as a function of the position along the set: across displacement g(v) and slope g'(v),
/// both in pixels of a <see cref="PixelFrame"/>, measured from the frame centre. Strip k is this line shifted by k · pitch.
/// </summary>
public abstract class Centreline
{
    public abstract (double Position, double Slope) Evaluate(double along);

    /// <summary>Upper bound of |g'| on [<paramref name="from"/>, <paramref name="to"/>].</summary>
    public abstract double MaxAbsSlope(double from, double to);

    /// <summary>
    /// Bounds of g on [<paramref name="from"/>, <paramref name="to"/>] that never exclude a value of <see cref="Evaluate"/>.
    /// Default: Lipschitz bound from the end values and <see cref="MaxAbsSlope"/>.
    /// </summary>
    public virtual (double Min, double Max) Bounds(double from, double to)
    {
        if (to < from) (from, to) = (to, from);
        var (ga, _) = Evaluate(from);
        var (gb, _) = Evaluate(to);
        var reach = MaxAbsSlope(from, to) * (to - from);
        return (Math.Min(Math.Min(ga, gb), 0.5 * (ga + gb - reach)), Math.Max(Math.Max(ga, gb), 0.5 * (ga + gb + reach)));
    }

    /// <summary>Positions along the set where g' may jump (segment joints); empty for smooth centrelines.</summary>
    public virtual IReadOnlyList<double> Breakpoints => [];

    /// <summary>One-sided slopes at <paramref name="along"/>; they differ only at a breakpoint where g' jumps.</summary>
    public virtual (double Left, double Right) SlopesAt(double along)
    {
        var (_, slope) = Evaluate(along);
        return (slope, slope);
    }

    public static Centreline Create(SetGeometry geometry, PixelFrame frame) => geometry switch
    {
        StraightGeometry s => new ConstantCentreline(frame.ToPixels(s.Offset)),
        SineGeometry s => new SineCentreline(frame.ToPixels(s.Amplitude), 2 * Math.PI * s.Frequency / frame.LongSidePx, s.PhaseDeg * Math.PI / 180),
        BezierGuideGeometry g => GuideCurve.Create(g.Path, g.AngleDeg, frame),
        _ => throw new ArgumentOutOfRangeException(nameof(geometry)),
    };
}

public sealed class ConstantCentreline(double positionPx) : Centreline
{
    public override (double Position, double Slope) Evaluate(double along) => (positionPx, 0);
    public override double MaxAbsSlope(double from, double to) => 0;
}

/// <summary>g(v) = A · sin(ω · v + φ).</summary>
public sealed class SineCentreline(double amplitudePx, double omegaPerPx, double phaseRad) : Centreline
{
    public override (double Position, double Slope) Evaluate(double along)
    {
        var x = omegaPerPx * along + phaseRad;
        return (amplitudePx * Math.Sin(x), amplitudePx * omegaPerPx * Math.Cos(x));
    }

    public override double MaxAbsSlope(double from, double to) => Math.Abs(amplitudePx * omegaPerPx);

    /// <summary>Exact range: the end values, widened to ±|A| where a crest or trough lies inside the interval.</summary>
    public override (double Min, double Max) Bounds(double from, double to)
    {
        if (to < from) (from, to) = (to, from);
        var a = Math.Abs(amplitudePx);
        var x0 = omegaPerPx * from + phaseRad;
        var x1 = omegaPerPx * to + phaseRad;
        if (x1 < x0) (x0, x1) = (x1, x0);
        var g0 = amplitudePx * Math.Sin(x0);
        var g1 = amplitudePx * Math.Sin(x1);
        double min = Math.Min(g0, g1), max = Math.Max(g0, g1);
        if (x1 - x0 >= 2 * Math.PI) return (-a, a);
        // sin reaches +1 at π/2 + 2πk and −1 at −π/2 + 2πk; with A ≥ 0 those are the crest and the trough.
        if (Contains(x0, x1, Math.PI / 2)) max = a;
        if (Contains(x0, x1, -Math.PI / 2)) min = -a;
        return (min, max);

        static bool Contains(double x0, double x1, double peak) =>
            peak + 2 * Math.PI * Math.Ceiling((x0 - peak) / (2 * Math.PI)) <= x1;
    }
}

/// <summary>
/// Bézier guide as g(v): every cubic segment is strictly monotone along the set, so v → t is inverted per segment.
/// Beyond the ends the guide continues along the end tangents.
/// </summary>
public sealed class GuideCurve : Centreline
{
    private readonly double[] _a; // along control values, 3n + 1
    private readonly double[] _c; // across control values, 3n + 1
    private readonly double[] _segmentSlopeBound;
    private readonly double[] _joints;
    private readonly double _startSlope, _endSlope;

    private GuideCurve(double[] a, double[] c)
    {
        _a = a;
        _c = c;
        var n = SegmentCount;
        _segmentSlopeBound = new double[n];
        for (var s = 0; s < n; s++)
        {
            var (da, dc) = Derivatives(s);
            var minA = Bernstein2.Min(da[0], da[1], da[2]);
            var maxC = Math.Max(Bernstein2.Max(dc[0], dc[1], dc[2]), -Bernstein2.Min(dc[0], dc[1], dc[2]));
            _segmentSlopeBound[s] = minA > 0 ? maxC / minA : double.PositiveInfinity;
        }
        _joints = Enumerable.Range(0, n + 1).Select(i => _a[3 * i]).ToArray();
        _startSlope = SlopeAt(0, 0);
        _endSlope = SlopeAt(n - 1, 1);
    }

    public int SegmentCount => (_a.Length - 1) / 3;
    public double AlongStart => _a[0];
    public double AlongEnd => _a[^1];
    public override IReadOnlyList<double> Breakpoints => _joints;

    public static GuideCurve Create(BezierPath path, double angleDeg, PixelFrame frame)
    {
        if (!path.IsWellFormed) throw new ArgumentException("Path needs 3n + 1 finite points, n >= 1.", nameof(path));
        var axes = SetAxes.FromAngle(angleDeg);
        var a = new double[path.Points.Count];
        var c = new double[path.Points.Count];
        for (var i = 0; i < a.Length; i++)
        {
            var (x, y) = frame.ToCentredPixels(path.Points[i]);
            a[i] = axes.Along(x, y);
            c[i] = axes.Across(x, y);
        }
        var curve = new GuideCurve(a, c);
        if (curve._segmentSlopeBound.Any(double.IsInfinity))
            throw new ArgumentException("Guide turns back along the set direction.", nameof(path));
        return curve;
    }

    /// <summary>
    /// True when every segment satisfies |d across/dt| &lt; maxSlope · d along/dt for all t (the guide does not turn back).
    /// The check is exact: both sides are quadratics in Bernstein form, tested for positivity on [0, 1].
    /// Scale-invariant, so it can run on relative coordinates.
    /// </summary>
    public static bool IsMonotone(BezierPath path, double angleDeg, double maxSlope)
    {
        if (!path.IsWellFormed || !double.IsFinite(angleDeg)) return false;
        var axes = SetAxes.FromAngle(angleDeg);
        var pts = path.Points;
        var a = new double[4];
        var c = new double[4];
        for (var s = 0; s < path.SegmentCount; s++)
        {
            for (var k = 0; k < 4; k++)
            {
                var p = pts[3 * s + k];
                a[k] = axes.Along(p.X, p.Y);
                c[k] = axes.Across(p.X, p.Y);
            }
            for (var sign = -1; sign <= 1; sign += 2)
            {
                double B(int k) => maxSlope * (a[k + 1] - a[k]) + sign * (c[k + 1] - c[k]);
                if (!(Bernstein2.Min(B(0), B(1), B(2)) > 0)) return false;
            }
        }
        return true;
    }

    public override (double Position, double Slope) Evaluate(double along)
    {
        if (along <= AlongStart) return (_c[0] + _startSlope * (along - AlongStart), _startSlope);
        if (along >= AlongEnd) return (_c[^1] + _endSlope * (along - AlongEnd), _endSlope);
        var s = FindSegment(along);
        var t = SolveT(s, along);
        return (Cubic(_c, s, t), SlopeAt(s, t));
    }

    public override (double Left, double Right) SlopesAt(double along)
    {
        var n = SegmentCount;
        int j;
        if (along == AlongEnd) j = n;
        else if (along >= AlongStart && along < AlongEnd && _a[3 * FindSegment(along)] == along) j = FindSegment(along);
        else return base.SlopesAt(along);
        return (j == 0 ? _startSlope : SlopeAt(j - 1, 1), j == n ? _endSlope : SlopeAt(j, 0));
    }

    public override double MaxAbsSlope(double from, double to)
    {
        if (to < from) (from, to) = (to, from);
        var bound = 0.0;
        if (from < AlongStart) bound = Math.Abs(_startSlope);
        if (to > AlongEnd) bound = Math.Max(bound, Math.Abs(_endSlope));
        if (to <= AlongStart || from >= AlongEnd) return bound;
        var s0 = FindSegment(Math.Max(from, AlongStart));
        var s1 = FindSegment(Math.Min(to, AlongEnd));
        for (var s = s0; s <= s1; s++)
            bound = Math.Max(bound, _segmentSlopeBound[s]);
        return bound;
    }

    /// <summary>Point of the guide at parameter t of segment s, as (along, across).</summary>
    public (double Along, double Across) PointAt(int segment, double t) => (Cubic(_a, segment, t), Cubic(_c, segment, t));

    private int FindSegment(double along)
    {
        int lo = 0, hi = SegmentCount - 1;
        while (lo < hi)
        {
            var mid = (lo + hi + 1) / 2;
            if (_a[3 * mid] <= along) lo = mid; else hi = mid - 1;
        }
        return lo;
    }

    /// <summary>Solves along(t) = v on a strictly increasing segment: Newton steps kept inside a bisection bracket.</summary>
    private double SolveT(int s, double v)
    {
        double lo = 0, hi = 1;
        var a0 = _a[3 * s];
        var a3 = _a[3 * s + 3];
        var t = (v - a0) / (a3 - a0);
        for (var it = 0; it < 100; it++)
        {
            var f = Cubic(_a, s, t) - v;
            if (f == 0) return t;
            if (f < 0) lo = t; else hi = t;
            var d = CubicDerivative(_a, s, t);
            var next = t - f / d;
            if (!(next > lo && next < hi)) next = 0.5 * (lo + hi);
            if (Math.Abs(next - t) <= 1e-15) return next;
            t = next;
        }
        return t;
    }

    private double SlopeAt(int s, double t) => CubicDerivative(_c, s, t) / CubicDerivative(_a, s, t);

    private (double[] Da, double[] Dc) Derivatives(int s)
    {
        var i = 3 * s;
        return (
            [3 * (_a[i + 1] - _a[i]), 3 * (_a[i + 2] - _a[i + 1]), 3 * (_a[i + 3] - _a[i + 2])],
            [3 * (_c[i + 1] - _c[i]), 3 * (_c[i + 2] - _c[i + 1]), 3 * (_c[i + 3] - _c[i + 2])]);
    }

    private static double Cubic(double[] v, int s, double t)
    {
        var i = 3 * s;
        var u = 1 - t;
        return u * u * u * v[i] + 3 * u * u * t * v[i + 1] + 3 * u * t * t * v[i + 2] + t * t * t * v[i + 3];
    }

    private static double CubicDerivative(double[] v, int s, double t)
    {
        var i = 3 * s;
        var u = 1 - t;
        return 3 * (u * u * (v[i + 1] - v[i]) + 2 * u * t * (v[i + 2] - v[i + 1]) + t * t * (v[i + 3] - v[i + 2]));
    }
}

/// <summary>Quadratic in Bernstein form b0(1-t)² + 2·b1·t(1-t) + b2·t², extremes on [0, 1].</summary>
internal static class Bernstein2
{
    public static double Eval(double b0, double b1, double b2, double t)
    {
        var u = 1 - t;
        return b0 * u * u + 2 * b1 * t * u + b2 * t * t;
    }

    public static double Min(double b0, double b1, double b2)
    {
        var m = Math.Min(b0, b2);
        var denom = b0 - 2 * b1 + b2;
        if (denom != 0)
        {
            var t = (b0 - b1) / denom;
            if (t > 0 && t < 1) m = Math.Min(m, Eval(b0, b1, b2, t));
        }
        return m;
    }

    public static double Max(double b0, double b1, double b2) => -Min(-b0, -b1, -b2);
}
