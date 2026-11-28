namespace PhotoWeaving.Core.Model;

/// <summary>2D affine map: (x, y) → (M11·x + M12·y + Dx, M21·x + M22·y + Dy).</summary>
public readonly record struct Affine2D(double M11, double M12, double M21, double M22, double Dx, double Dy)
{
    public (double X, double Y) Apply(double x, double y) => (M11 * x + M12 * y + Dx, M21 * x + M22 * y + Dy);

    public Affine2D Inverse()
    {
        var det = M11 * M22 - M12 * M21;
        if (det == 0 || !double.IsFinite(det))
            throw new InvalidOperationException("Affine map is not invertible.");
        var i11 = M22 / det;
        var i12 = -M12 / det;
        var i21 = -M21 / det;
        var i22 = M11 / det;
        return new(i11, i12, i21, i22, -(i11 * Dx + i12 * Dy), -(i21 * Dx + i22 * Dy));
    }
}

/// <summary>Pure computations of source placement: mapping, "Wypełnij kadr" (fill), "Dopasuj" (fit), upscale check.</summary>
public static class Framing
{
    /// <summary>Tolerance for the &gt; 100 % upscale warning, so Fill/Fit results equal to 1 within rounding do not warn.</summary>
    public const double UpscaleTolerance = 1e-9;

    /// <summary>Canvas pixels per source pixel. Above 1 the source is upscaled.</summary>
    public static double PixelMagnification(Canvas canvas, Source source) =>
        source.Transform.Scale * canvas.LongSidePx / source.LongSidePx;

    /// <summary>Maps source pixel coordinates (origin top-left, y down) to canvas pixel coordinates.</summary>
    public static Affine2D SourceToCanvas(Canvas canvas, Source source)
    {
        var t = source.Transform;
        var k = PixelMagnification(canvas, source);
        var rad = t.RotationDeg * Math.PI / 180.0;
        var c = Math.Cos(rad) * k;
        var s = Math.Sin(rad) * k;
        var cx = canvas.WidthPx / 2.0 + t.Offset.X * canvas.LongSidePx;
        var cy = canvas.HeightPx / 2.0 + t.Offset.Y * canvas.LongSidePx;
        var sx = source.WidthPx / 2.0;
        var sy = source.HeightPx / 2.0;
        // canvas = R·k·(p − sourceCentre) + canvasPoint
        return new(c, -s, s, c, cx - (c * sx - s * sy), cy - (s * sx + c * sy));
    }

    /// <summary>
    /// "Wypełnij kadr": centred, rotation kept, the smallest scale at which the source covers the whole canvas.
    /// </summary>
    // Fill and Fit reset the offset to the canvas centre and keep the rotation.
    public static SourceTransform Fill(Canvas canvas, Source source)
    {
        var (ac, as_) = AbsCosSin(source.Transform.RotationDeg);
        double w = canvas.WidthPx, h = canvas.HeightPx;
        var k = Math.Max((w * ac + h * as_) / source.WidthPx, (w * as_ + h * ac) / source.HeightPx);
        return source.Transform with { Offset = RelPoint.Zero, Scale = ScaleFor(k, canvas, source) };
    }

    /// <summary>"Dopasuj": centred, rotation kept, the largest scale at which the whole source lies inside the canvas.</summary>
    public static SourceTransform Fit(Canvas canvas, Source source)
    {
        var (ac, as_) = AbsCosSin(source.Transform.RotationDeg);
        double sw = source.WidthPx, sh = source.HeightPx;
        var k = Math.Min(canvas.WidthPx / (sw * ac + sh * as_), canvas.HeightPx / (sw * as_ + sh * ac));
        return source.Transform with { Offset = RelPoint.Zero, Scale = ScaleFor(k, canvas, source) };
    }

    /// <summary>Sources that would be upscaled above 100 % (upscale warning), with their magnification.</summary>
    public static IReadOnlyList<(SourceId Id, double Magnification)> UpscaledSources(Project project) =>
        project.Sources
            .Select(s => (s.Id, Magnification: PixelMagnification(project.Canvas, s)))
            .Where(x => x.Magnification > 1 + UpscaleTolerance)
            .ToList();

    private static double ScaleFor(double magnification, Canvas canvas, Source source) =>
        magnification * source.LongSidePx / canvas.LongSidePx;

    private static (double AbsCos, double AbsSin) AbsCosSin(double deg)
    {
        var rad = deg * Math.PI / 180.0;
        return (Math.Abs(Math.Cos(rad)), Math.Abs(Math.Sin(rad)));
    }
}
