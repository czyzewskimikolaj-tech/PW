namespace PhotoWeaving.Core.Model;

/// <summary>Canvas limits.</summary>
public static class CanvasLimits
{
    /// <summary>150 Mpx, decimal megapixels.</summary>
    // "150 Mpx" read as 150 000 000 px (decimal, not binary).
    public const long MaxPixels = 150_000_000;
    public const int MaxSidePx = 30_000;
}

/// <summary>Reasons a requested canvas is rejected. Flags, so every violated limit can be explained at once.</summary>
[Flags]
public enum CanvasErrors
{
    None = 0,
    /// <summary>Width or height below 1 px (after conversion from physical units), or not a finite number.</summary>
    NonPositiveSize = 1,
    /// <summary>Width or height above <see cref="CanvasLimits.MaxSidePx"/>.</summary>
    SideTooLong = 2,
    /// <summary>Width × height above <see cref="CanvasLimits.MaxPixels"/>.</summary>
    TooManyPixels = 4,
    /// <summary>DPI not a finite positive number.</summary>
    InvalidDpi = 8,
}

/// <summary>
/// Outcome of a canvas request with the data needed to explain a rejection.
/// The user-facing text is built by the UI from these fields (PL/EN resources).
/// </summary>
public sealed record CanvasRequestResult(
    Canvas? Canvas,
    CanvasErrors Errors,
    double RequestedWidthPx,
    double RequestedHeightPx,
    double Dpi)
{
    public bool IsValid => Errors == CanvasErrors.None;
    public double RequestedPixels => RequestedWidthPx * RequestedHeightPx;
    public long MaxPixels => CanvasLimits.MaxPixels;
    public int MaxSidePx => CanvasLimits.MaxSidePx;
}

/// <summary>
/// Output canvas: size in pixels and DPI (DPI is used for mm/cm display and entry).
/// Instances exist only within limits; create them through <see cref="TryCreate"/>.
/// </summary>
public sealed record Canvas
{
    // Default DPI when the user has not entered one.
    public const double DefaultDpi = 300;

    public int WidthPx { get; }
    public int HeightPx { get; }
    public double Dpi { get; }

    private Canvas(int widthPx, int heightPx, double dpi)
    {
        WidthPx = widthPx;
        HeightPx = heightPx;
        Dpi = dpi;
    }

    public int LongSidePx => Math.Max(WidthPx, HeightPx);
    public long PixelCount => (long)WidthPx * HeightPx;

    public static CanvasErrors Validate(double widthPx, double heightPx, double dpi)
    {
        var errors = CanvasErrors.None;
        if (!double.IsFinite(dpi) || dpi <= 0)
            errors |= CanvasErrors.InvalidDpi;
        if (!double.IsFinite(widthPx) || !double.IsFinite(heightPx) || widthPx < 1 || heightPx < 1)
            return errors | CanvasErrors.NonPositiveSize;
        if (widthPx > CanvasLimits.MaxSidePx || heightPx > CanvasLimits.MaxSidePx)
            errors |= CanvasErrors.SideTooLong;
        if (widthPx * heightPx > CanvasLimits.MaxPixels)
            errors |= CanvasErrors.TooManyPixels;
        return errors;
    }

    /// <summary>Canvas from a size in pixels.</summary>
    public static CanvasRequestResult TryCreate(long widthPx, long heightPx, double dpi = DefaultDpi)
    {
        double w = widthPx, h = heightPx;
        var errors = Validate(w, h, dpi);
        var canvas = errors == CanvasErrors.None ? new Canvas((int)widthPx, (int)heightPx, dpi) : null;
        return new(canvas, errors, w, h, dpi);
    }

    /// <summary>Canvas from a physical size and DPI; pixels are rounded to the nearest integer.</summary>
    // Rounding of physical size to pixels: nearest, midpoint away from zero.
    public static CanvasRequestResult TryCreate(double width, double height, PhysicalUnit unit, double dpi)
    {
        var dpiOk = double.IsFinite(dpi) && dpi > 0;
        var w = dpiOk ? RoundPx(Units.PhysicalToPixels(width, unit, dpi)) : double.NaN;
        var h = dpiOk ? RoundPx(Units.PhysicalToPixels(height, unit, dpi)) : double.NaN;
        var errors = Validate(w, h, dpi);
        var canvas = errors == CanvasErrors.None ? new Canvas((int)w, (int)h, dpi) : null;
        return new(canvas, errors, w, h, dpi);
    }

    /// <summary>Default canvas: the pixel size of the chosen base source.</summary>
    public static CanvasRequestResult TryCreateFromSource(Source baseSource, double dpi = DefaultDpi) =>
        TryCreate(baseSource.WidthPx, baseSource.HeightPx, dpi);

    /// <summary>Same pixel size, different DPI (pixels stay, physical size changes).</summary>
    public CanvasRequestResult WithDpi(double dpi) => TryCreate(WidthPx, HeightPx, dpi);

    public double WidthIn(PhysicalUnit unit) => Units.PixelsToPhysical(WidthPx, unit, Dpi);
    public double HeightIn(PhysicalUnit unit) => Units.PixelsToPhysical(HeightPx, unit, Dpi);

    private static double RoundPx(double px) => double.IsFinite(px) ? Math.Round(px, MidpointRounding.AwayFromZero) : px;

    public override string ToString() => $"{WidthPx}x{HeightPx}@{Dpi:R}dpi";
}
