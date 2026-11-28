using PhotoWeaving.Core.Model;

namespace PhotoWeaving.Core.Geometry;

/// <summary>
/// Result of a strip query at a point: the nearest strip's number and the signed distance from its edge,
/// positive inside the strip, negative in the gap (distance to the nearest strip edge).
/// </summary>
public readonly record struct StripHit(int Number, double SignedDistancePx)
{
    public bool IsInside => SignedDistancePx > 0;
}

/// <summary>Inclusive range of strip numbers that occur on a frame.</summary>
public readonly record struct StripNumberRange(int Min, int Max)
{
    public int Count => Max - Min + 1;
    public bool Contains(int number) => number >= Min && number <= Max;
}

/// <summary>
/// A strip set evaluated on a pixel frame. Strip k's centreline is g(v) + k · pitch across the set, where v and u are the
/// along/across coordinates of the point relative to the frame centre. Numbering starts at the canvas centre:
/// strip 0 is the one through the set's anchor, so changing width or gap never renumbers it.
/// </summary>
public sealed class StripSetLayout
{
    /// <summary>Number of evenly spaced samples along the frame used for <see cref="NumberRange"/> (plus corners and joints).</summary>
    public const int RangeSamples = 256;

    public StripSetId SetId { get; }
    public PixelFrame Frame { get; }
    public SetAxes Axes { get; }
    public Centreline Centreline { get; }

    private readonly bool isStraight;
    public double PitchPx { get; }
    public double HalfWidthPx { get; }

    /// <summary>Blur + offset of the casting set is limited to half its pitch.</summary>
    public double ShadowLimitPx => PitchPx / 2;

    public double AlongMin { get; }
    public double AlongMax { get; }

    private StripSetLayout(StripSet set, PixelFrame frame)
    {
        if (!set.Geometry.IsValid) throw new ArgumentException($"{set.Id}: invalid geometry.", nameof(set));
        SetId = set.Id;
        Frame = frame;
        Axes = SetAxes.FromAngle(set.Geometry.AngleDeg);
        Centreline = Centreline.Create(set.Geometry, frame);
        isStraight = set.Geometry is StraightGeometry;
        PitchPx = frame.ToPixels(set.Pitch);
        HalfWidthPx = frame.ToPixels(set.Width) / 2;
        (AlongMin, AlongMax) = AlongExtent(frame, Axes);
    }

    public static StripSetLayout Create(StripSet set, PixelFrame frame) => new(set, frame);

    /// <summary>Nearest strip and signed distance at canvas pixel coordinates (x, y).</summary>
    public StripHit Hit(double x, double y)
    {
        var dx = x - Frame.CentreX;
        var dy = y - Frame.CentreY;
        var (g, slope) = Centreline.Evaluate(Axes.Along(dx, dy));
        return HitAcross(Axes.Across(dx, dy) - g, slope, PitchPx, HalfWidthPx);
    }

    /// <summary>
    /// Shared rule for exact and table-based evaluation: w = across offset from strip 0's centreline.
    /// The across distance to the edge is scaled by 1/√(1 + slope²), the first-order Euclidean distance for curves
    /// (exact for straight strips).
    /// </summary>
    public static StripHit HitAcross(double w, double slope, double pitchPx, double halfWidthPx)
    {
        var k = Math.Floor(w / pitchPx + 0.5);
        var across = halfWidthPx - Math.Abs(w - k * pitchPx);
        return new StripHit(checked((int)k), across / Math.Sqrt(1 + slope * slope));
    }

    /// <summary>
    /// Strip numbers the frame can return from <see cref="Hit"/>, conservatively: w = u − g(v) is bounded on each interval
    /// between samples (frame corners, curve joints, <see cref="RangeSamples"/> even steps). The frame's u-interval is linear
    /// there, so its extremes are at the ends; g is bounded by <see cref="Centreline.Bounds"/> (exact for sine sets).
    /// </summary>
    public StripNumberRange NumberRange
    {
        get
        {
            if (isStraight) return StraightNumberRange();
            var vs = new List<double>(RangeSamples + 8);
            for (var i = 0; i <= RangeSamples; i++)
                vs.Add(AlongMin + (AlongMax - AlongMin) * i / RangeSamples);
            foreach (var (cx, cy) in Corners(Frame))
                vs.Add(Math.Clamp(Axes.Along(cx, cy), AlongMin, AlongMax));
            foreach (var b in Centreline.Breakpoints)
                if (b > AlongMin && b < AlongMax) vs.Add(b);
            vs.Sort();

            double wMin = double.PositiveInfinity, wMax = double.NegativeInfinity;
            var (uMinPrev, uMaxPrev) = AcrossInterval(vs[0]);
            for (var i = 1; i < vs.Count; i++)
            {
                var (uMin, uMax) = AcrossInterval(vs[i]);
                var (gMin, gMax) = Centreline.Bounds(vs[i - 1], vs[i]);
                wMin = Math.Min(wMin, Math.Min(uMin, uMinPrev) - gMax);
                wMax = Math.Max(wMax, Math.Max(uMax, uMaxPrev) - gMin);
                (uMinPrev, uMaxPrev) = (uMin, uMax);
            }
            // A few ulps of slack for the differing arithmetic of Hit and AcrossInterval at a number boundary.
            var slack = 1e-14 * (Frame.LongSidePx + Math.Max(Math.Abs(wMin), Math.Abs(wMax)));
            // Clamped so absurdly small pitches report a huge count instead of overflowing.
            static int ToNumber(double x) => (int)Math.Clamp(Math.Floor(x + 0.5), -1e9, 1e9);
            return new StripNumberRange(ToNumber((wMin - slack) / PitchPx), ToNumber((wMax + slack) / PitchPx));
        }
    }

    /// <summary>
    /// Straight sets: w = u − g is linear, so its extremes over the frame are at the corners. The corner numbers use the
    /// arithmetic of <see cref="Hit"/> (corner offsets ±W/2, ±H/2 are exact), so the range equals the numbers Hit returns there.
    /// </summary>
    private StripNumberRange StraightNumberRange()
    {
        var (g, _) = Centreline.Evaluate(0);
        int min = int.MaxValue, max = int.MinValue;
        foreach (var (cx, cy) in Corners(Frame))
        {
            var w = Axes.Across(cx, cy) - g;
            var k = (int)Math.Clamp(Math.Floor(w / PitchPx + 0.5), -1e9, 1e9);
            min = Math.Min(min, k);
            max = Math.Max(max, k);
        }
        return new StripNumberRange(min, max);
    }

    /// <summary>Across interval of the frame rectangle on the line at along position <paramref name="v"/> (centred coordinates).</summary>
    public (double Min, double Max) AcrossInterval(double v)
    {
        // Point = v·a + u·n; constrain x to [-W/2, W/2] and y to [-H/2, H/2].
        double lo = double.NegativeInfinity, hi = double.PositiveInfinity;
        Clip(v * Axes.AlongX, Axes.AcrossX, Frame.WidthPx / 2.0, ref lo, ref hi);
        Clip(v * Axes.AlongY, Axes.AcrossY, Frame.HeightPx / 2.0, ref lo, ref hi);
        if (lo > hi) lo = hi = 0.5 * (lo + hi);
        return (lo, hi);

        static void Clip(double baseValue, double dir, double half, ref double lo, ref double hi)
        {
            if (Math.Abs(dir) < 1e-15) return;
            var t0 = (-half - baseValue) / dir;
            var t1 = (half - baseValue) / dir;
            if (t0 > t1) (t0, t1) = (t1, t0);
            lo = Math.Max(lo, t0);
            hi = Math.Min(hi, t1);
        }
    }

    internal static (double Min, double Max) AlongExtent(PixelFrame frame, SetAxes axes)
    {
        double min = double.PositiveInfinity, max = double.NegativeInfinity;
        foreach (var (cx, cy) in Corners(frame))
        {
            var v = axes.Along(cx, cy);
            min = Math.Min(min, v);
            max = Math.Max(max, v);
        }
        return (min, max);
    }

    internal static IEnumerable<(double X, double Y)> Corners(PixelFrame f)
    {
        double hx = f.WidthPx / 2.0, hy = f.HeightPx / 2.0;
        yield return (-hx, -hy);
        yield return (hx, -hy);
        yield return (hx, hy);
        yield return (-hx, hy);
    }
}

/// <summary>Strip count limit per set (at most 512 strips per set), evaluated on the project canvas.</summary>
public static class StripLimits
{
    public const int MaxStripsPerSet = 512;

    /// <summary>Number of strip numbers the set produces on the canvas (conservative, see <see cref="StripSetLayout.NumberRange"/>).</summary>
    public static int StripCount(StripSet set, Canvas canvas) =>
        StripSetLayout.Create(set, PixelFrame.Of(canvas)).NumberRange.Count;

    public static bool Fits(StripSet set, Canvas canvas) =>
        set.Geometry.IsValid && set.Pitch.Value > 0 && StripCount(set, canvas) <= MaxStripsPerSet;

    /// <summary>
    /// False when the guide table of a sine or Bézier guide set would exceed <see cref="GuideTable.MaxAllowedErrorPx"/> on
    /// the canvas. Straight sets are exact.
    /// </summary>
    // The model rejects sine parameters whose table error would exceed 0.1 px; guides get the same check.
    public static bool TableFits(StripSet set, Canvas canvas) =>
        set.Geometry is StraightGeometry || !set.Geometry.IsValid
        || GuideTable.ErrorPx(set, PixelFrame.Of(canvas)) <= GuideTable.MaxAllowedErrorPx;
}
