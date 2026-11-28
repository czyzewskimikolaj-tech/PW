using PhotoWeaving.Core.Model;

namespace PhotoWeaving.Core.Geometry;

/// <summary>
/// Pixel grid on which geometry is evaluated: the canvas at export resolution or a proxy-scaled copy with the same aspect.
/// Pixel coordinates have the origin in the top-left corner, +X right, +Y down; pixel (i, j) covers [i, i + 1) × [j, j + 1).
/// Relative model coordinates (<see cref="RelPoint"/>, <see cref="RelLength"/>) map through the frame centre and longer side.
/// </summary>
public readonly record struct PixelFrame
{
    public int WidthPx { get; }
    public int HeightPx { get; }

    public PixelFrame(int widthPx, int heightPx)
    {
        if (widthPx < 1 || heightPx < 1) throw new ArgumentOutOfRangeException(nameof(widthPx), "Frame size must be positive.");
        WidthPx = widthPx;
        HeightPx = heightPx;
    }

    public static PixelFrame Of(Canvas canvas) => new(canvas.WidthPx, canvas.HeightPx);

    public int LongSidePx => Math.Max(WidthPx, HeightPx);
    public double CentreX => WidthPx / 2.0;
    public double CentreY => HeightPx / 2.0;

    public double ToPixels(RelLength length) => length.Value * LongSidePx;

    /// <summary>Offset from the frame centre in pixels (not shifted to the top-left origin).</summary>
    public (double X, double Y) ToCentredPixels(RelPoint p) => (p.X * LongSidePx, p.Y * LongSidePx);

    public (double X, double Y) ToPixels(RelPoint p) => (CentreX + p.X * LongSidePx, CentreY + p.Y * LongSidePx);
}

/// <summary>
/// Unit axes of a set: <see cref="AlongX"/>/<see cref="AlongY"/> point along the strips (angle clockwise from +X on screen),
/// the across axis is the along axis turned 90° clockwise on screen; strip numbers grow along it.
/// </summary>
public readonly record struct SetAxes(double AlongX, double AlongY)
{
    public double AcrossX => -AlongY;
    public double AcrossY => AlongX;

    public static SetAxes FromAngle(double angleDeg)
    {
        var r = Math.IEEERemainder(angleDeg, 360) * Math.PI / 180;
        return new SetAxes(Math.Cos(r), Math.Sin(r));
    }

    public double Along(double dx, double dy) => dx * AlongX + dy * AlongY;
    public double Across(double dx, double dy) => dx * AcrossX + dy * AcrossY;
}
