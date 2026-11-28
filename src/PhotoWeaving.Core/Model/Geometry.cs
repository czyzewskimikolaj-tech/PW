using PhotoWeaving.Core.Collections;
using PhotoWeaving.Core.Geometry;

namespace PhotoWeaving.Core.Model;

/// <summary>
/// Composite cubic Bézier path as data: points P0, C1, C2, P1, C1, C2, P2, … (3n + 1 points, n ≥ 1 segments).
/// Coordinates are <see cref="RelPoint"/> relative to the canvas centre (+X right, +Y down, 1.0 = longer canvas side).
/// </summary>
public sealed record BezierPath(ValueList<RelPoint> Points)
{
    public int SegmentCount => Points.Count >= 4 && (Points.Count - 1) % 3 == 0 ? (Points.Count - 1) / 3 : 0;

    public bool IsWellFormed => SegmentCount > 0 && Points.All(p => p.IsFinite);

    /// <summary>Straight path from <paramref name="a"/> to <paramref name="b"/> as one cubic segment.</summary>
    public static BezierPath Line(RelPoint a, RelPoint b) => new(ValueList.Of(
        a,
        new RelPoint(a.X + (b.X - a.X) / 3, a.Y + (b.Y - a.Y) / 3),
        new RelPoint(a.X + 2 * (b.X - a.X) / 3, a.Y + 2 * (b.Y - a.Y) / 3),
        b));

    // Default curve of a new single Bézier strip: horizontal, through the centre, half the longer side long.
    public static readonly BezierPath DefaultStrip = Line(new RelPoint(-0.25, 0), new RelPoint(0.25, 0));
}

/// <summary>
/// Geometry of a strip set. <see cref="AngleDeg"/> is the strip direction (the "along" axis), measured
/// clockwise on screen from +X (y down), like <see cref="SourceTransform.RotationDeg"/>. Strips are copies of one
/// centreline shifted across the set by the pitch (width + effective gap); strip 0 is the one at the set's anchor
/// (canvas centre, shifted by <see cref="StraightGeometry.Offset"/> or following the curve), so width changes keep numbers.
/// </summary>
public abstract record SetGeometry(double AngleDeg)
{
    /// <summary>Largest |d across / d along| allowed for sine and guide sets; see <see cref="GuideCurve"/>.</summary>
    // A guide must not turn back; 256 (tangent within 89.78° of the set direction) bounds the table slope range.
    public const double MaxSlope = 256;

    /// <summary>True when the geometry can be evaluated: finite values, and for curves no turning back.</summary>
    public abstract bool IsValid { get; }
}

/// <summary>Straight strips at any angle with a phase shift.</summary>
/// <param name="Offset">Shift of strip 0 across the set from the canvas centre.</param>
// Phase shift stored as a length (strip 0 moves with it, numbers move with the strips), not as a fraction of the pitch.
public sealed record StraightGeometry(double AngleDeg, RelLength Offset) : SetGeometry(AngleDeg)
{
    public override bool IsValid => double.IsFinite(AngleDeg) && Offset.IsFinite;
}

/// <summary>Sinusoidal strips: centreline displaced across by Amplitude · sin(2π · Frequency · along + Phase).</summary>
/// <param name="Amplitude">Peak displacement across the set.</param>
/// <param name="Frequency">Cycles per longer canvas side, measured along the set.</param>
/// <param name="PhaseDeg">Phase of the wave in degrees at the canvas centre.</param>
public sealed record SineGeometry(double AngleDeg, RelLength Amplitude, double Frequency, double PhaseDeg) : SetGeometry(AngleDeg)
{
    /// <summary>Largest slope of the centreline, 2π · Amplitude · Frequency.</summary>
    public double MaxAbsSlope => 2 * Math.PI * Math.Abs(Amplitude.Value) * Math.Abs(Frequency);

    public override bool IsValid => double.IsFinite(AngleDeg) && Amplitude.IsFinite && Amplitude.Value >= 0
        && double.IsFinite(Frequency) && Frequency >= 0 && double.IsFinite(PhaseDeg) && MaxAbsSlope <= MaxSlope;
}

/// <summary>
/// Bézier guide: one drawn curve copied across the set. Strip 0 follows the curve as drawn.
/// The curve must be a function of the position along <see cref="SetGeometry.AngleDeg"/> (no turning back);
/// outside its ends it continues along the end tangents.
/// </summary>
// Continuation beyond the curve ends: end tangents.
public sealed record BezierGuideGeometry(double AngleDeg, BezierPath Path) : SetGeometry(AngleDeg)
{
    public override bool IsValid => double.IsFinite(AngleDeg) && Path.IsWellFormed && GuideCurve.IsMonotone(Path, AngleDeg, MaxSlope);
}
