namespace PhotoWeaving.Core.Model;

/// <summary>
/// Length stored relative to the longer canvas side: 1.0 = the longer side.
/// Changing canvas size therefore keeps the composition.
/// </summary>
public readonly record struct RelLength(double Value)
{
    public static readonly RelLength Zero = new(0);
    public bool IsFinite => double.IsFinite(Value);
    public override string ToString() => $"{Value:R}L";
}

/// <summary>Point or offset relative to the longer canvas side; origin and direction are defined by the user of the type.</summary>
public readonly record struct RelPoint(double X, double Y)
{
    public static readonly RelPoint Zero = new(0, 0);
    public bool IsFinite => double.IsFinite(X) && double.IsFinite(Y);
    public override string ToString() => $"({X:R}, {Y:R})L";
}

/// <summary>Units shown in the UI (px, mm or %; cm for canvas entry).</summary>
public enum LengthUnit
{
    Pixel,
    Millimeter,
    Centimeter,
    /// <summary>Percent of the longer canvas side.</summary>
    Percent,
}

/// <summary>Physical units accepted for canvas size entry together with DPI.</summary>
public enum PhysicalUnit
{
    Millimeter,
    Centimeter,
}

/// <summary>Pure unit conversions. Pixels are canvas pixels.</summary>
public static class Units
{
    public const double MillimetersPerInch = 25.4;

    public static double MillimetersPer(PhysicalUnit unit) => unit switch
    {
        PhysicalUnit.Millimeter => 1.0,
        PhysicalUnit.Centimeter => 10.0,
        _ => throw new ArgumentOutOfRangeException(nameof(unit), unit, null),
    };

    public static double PhysicalToPixels(double value, PhysicalUnit unit, double dpi) =>
        value * MillimetersPer(unit) / MillimetersPerInch * dpi;

    public static double PixelsToPhysical(double pixels, PhysicalUnit unit, double dpi) =>
        pixels / dpi * MillimetersPerInch / MillimetersPer(unit);

    /// <summary>Converts a value in <paramref name="unit"/> to a length relative to the longer side of <paramref name="canvas"/>.</summary>
    public static RelLength ToRelative(double value, LengthUnit unit, Canvas canvas) => unit switch
    {
        LengthUnit.Pixel => new(value / canvas.LongSidePx),
        LengthUnit.Millimeter => new(PhysicalToPixels(value, PhysicalUnit.Millimeter, canvas.Dpi) / canvas.LongSidePx),
        LengthUnit.Centimeter => new(PhysicalToPixels(value, PhysicalUnit.Centimeter, canvas.Dpi) / canvas.LongSidePx),
        LengthUnit.Percent => new(value / 100.0),
        _ => throw new ArgumentOutOfRangeException(nameof(unit), unit, null),
    };

    /// <summary>Converts a relative length to <paramref name="unit"/> on <paramref name="canvas"/>.</summary>
    public static double FromRelative(RelLength length, LengthUnit unit, Canvas canvas) => unit switch
    {
        LengthUnit.Pixel => length.Value * canvas.LongSidePx,
        LengthUnit.Millimeter => PixelsToPhysical(length.Value * canvas.LongSidePx, PhysicalUnit.Millimeter, canvas.Dpi),
        LengthUnit.Centimeter => PixelsToPhysical(length.Value * canvas.LongSidePx, PhysicalUnit.Centimeter, canvas.Dpi),
        LengthUnit.Percent => length.Value * 100.0,
        _ => throw new ArgumentOutOfRangeException(nameof(unit), unit, null),
    };

    public static double ToPixels(RelLength length, Canvas canvas) => length.Value * canvas.LongSidePx;
    public static RelLength FromPixels(double pixels, Canvas canvas) => new(pixels / canvas.LongSidePx);
}
