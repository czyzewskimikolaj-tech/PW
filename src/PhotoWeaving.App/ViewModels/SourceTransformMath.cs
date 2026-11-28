using PhotoWeaving.Core.Model;

namespace PhotoWeaving.App.ViewModels;

/// <summary>
/// Source placement edits shared by the source panel (numeric fields, buttons) and the canvas gestures (TRN2).
/// Pure functions on <see cref="SourceTransform"/>: the offset is the source centre relative to the canvas
/// centre in units of the longer canvas side, so rotating or scaling with the source centre as pivot keeps the offset.
/// Fill and Fit come from <see cref="Framing"/>; results are validated by <see cref="ProjectEdits.SetSourceTransform"/>.
/// </summary>
public static class SourceTransformMath
{
    public static SourceTransform Fill(Canvas canvas, Source source) => Framing.Fill(canvas, source);

    public static SourceTransform Fit(Canvas canvas, Source source) => Framing.Fit(canvas, source);

    /// <summary>Placement right after import: no rotation, centred, covering the canvas (<see cref="ProjectEdits.AddSource"/>).</summary>
    // "Wyzeruj" returns to the import placement, not to SourceTransform.Default.
    public static SourceTransform Reset(Canvas canvas, Source source) =>
        Framing.Fill(canvas, source with { Transform = SourceTransform.Default });

    /// <summary>Canvas pixels per source pixel in percent (100 % = no resampling; above 100 % the source is upscaled).</summary>
    public static double MagnificationPercent(Canvas canvas, Source source) => Framing.PixelMagnification(canvas, source) * 100.0;

    /// <summary>Scale set from a magnification in percent, about the source centre.</summary>
    public static SourceTransform WithMagnificationPercent(Canvas canvas, Source source, double percent) =>
        source.Transform with { Scale = percent / 100.0 * source.LongSidePx / canvas.LongSidePx };

    /// <summary>Absolute rotation about the source centre (the offset stays).</summary>
    public static SourceTransform WithRotation(SourceTransform t, double rotationDeg) => t with { RotationDeg = rotationDeg };

    public static SourceTransform WithOffset(SourceTransform t, RelPoint offset) => t with { Offset = offset };

    public static SourceTransform MoveBy(SourceTransform t, RelPoint delta) =>
        t with { Offset = new RelPoint(t.Offset.X + delta.X, t.Offset.Y + delta.Y) };

    /// <summary>Rotates by <paramref name="deltaDeg"/> (clockwise on screen) about <paramref name="pivot"/> (canvas-relative, like the offset).</summary>
    public static SourceTransform RotateAbout(SourceTransform t, RelPoint pivot, double deltaDeg)
    {
        var rad = deltaDeg * Math.PI / 180.0;
        double c = Math.Cos(rad), s = Math.Sin(rad);
        double dx = t.Offset.X - pivot.X, dy = t.Offset.Y - pivot.Y;
        return t with
        {
            Offset = new RelPoint(pivot.X + c * dx - s * dy, pivot.Y + s * dx + c * dy),
            RotationDeg = t.RotationDeg + deltaDeg,
        };
    }

    /// <summary>Scales by <paramref name="factor"/> about <paramref name="pivot"/> (canvas-relative); the pivot stays on the same source point.</summary>
    public static SourceTransform ZoomAbout(SourceTransform t, RelPoint pivot, double factor) => t with
    {
        Offset = new RelPoint(pivot.X + factor * (t.Offset.X - pivot.X), pivot.Y + factor * (t.Offset.Y - pivot.Y)),
        Scale = t.Scale * factor,
    };

    /// <summary>Canvas pixel position to the canvas-relative point used by offsets and pivots.</summary>
    public static RelPoint ToRelative(Canvas canvas, double xPx, double yPx) =>
        new((xPx - canvas.WidthPx / 2.0) / canvas.LongSidePx, (yPx - canvas.HeightPx / 2.0) / canvas.LongSidePx);
}
