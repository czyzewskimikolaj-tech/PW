namespace PhotoWeaving.Core.Model;

/// <summary>Working colour space of the project. Blending happens in linear light of this space.</summary>
public enum WorkingColorSpace
{
    Srgb,
    AdobeRgb,
}

/// <summary>8-bit colour in the working colour space.</summary>
public readonly record struct ColorRgb8(byte R, byte G, byte B);

/// <summary>What shows where no opaque strip pixel covers the canvas: a solid colour or transparency.</summary>
public sealed record Background(bool IsTransparent, ColorRgb8 Color)
{
    // Default background.
    public static readonly Background Default = new(false, new ColorRgb8(255, 255, 255));
}

/// <summary>
/// Gap between strips of a set. Turning it off keeps <see cref="Width"/>.
/// Geometry treats a disabled gap as zero.
/// </summary>
public sealed record GapSettings(bool Enabled, RelLength Width)
{
    // Default gap state and width.
    public static readonly GapSettings Default = new(false, new RelLength(0.005));
    public RelLength EffectiveWidth => Enabled ? Width : RelLength.Zero;
}

/// <summary>
/// Shadow cast by the upper strip onto the lower one; one set of parameters per project.
/// The blur + offset limit (half the casting set's pitch) is applied by geometry/render, not stored here.
/// </summary>
public sealed record ShadowSettings(bool Enabled, RelLength Blur, double Opacity, RelLength OffsetX, RelLength OffsetY)
{
    // Default shadow parameters.
    public static readonly ShadowSettings Default =
        new(false, new RelLength(0.002), 0.5, new RelLength(0.001), new RelLength(0.001));

    public bool IsValid => Blur.IsFinite && Blur.Value >= 0 && double.IsFinite(Opacity) && Opacity is >= 0 and <= 1
        && OffsetX.IsFinite && OffsetY.IsFinite;

    /// <summary>Blur + |offset|, the length the shadow limit applies to.</summary>
    public RelLength Reach => new(Blur.Value + Math.Sqrt(OffsetX.Value * OffsetX.Value + OffsetY.Value * OffsetY.Value));

    /// <summary>
    /// Factor in [0, 1] by which blur and offset are scaled together for a caster whose limit is <paramref name="limit"/>
    ///; the formula of the renderers (<c>ShadowShape.Limited</c>), in relative units.
    /// </summary>
    public double LimitFactor(RelLength limit)
    {
        var total = Reach.Value;
        return total > limit.Value ? (limit.Value > 0 ? limit.Value / total : 0) : 1;
    }
}

/// <summary>Caster whose shadow is scaled down by the shadow limit; Bézier strips are one entry with their smallest factor.</summary>
/// <param name="Set">Regular set, or <see cref="StripSetId.BezierStrips"/>.</param>
/// <param name="Factor">Working blur and offset as a fraction of the set values, in [0, 1).</param>
public readonly record struct ShadowClamp(StripSetId Set, double Factor);

public static class ShadowLimits
{
    /// <summary>
    /// Casters of <paramref name="p"/> whose shadow is limited: a regular set by half its pitch, a single
    /// Bézier strip by half its width. Sets in list order, then the Bézier strips. Independent of the project switch;
    /// casters whose own switch is off are left out.
    /// </summary>
    public static IReadOnlyList<ShadowClamp> Clamps(Project p)
    {
        ArgumentNullException.ThrowIfNull(p);
        var s = p.Shadow;
        var result = new List<ShadowClamp>();
        foreach (var set in p.StripSets.Where(x => x.CastsShadow))
        {
            var k = s.LimitFactor(new RelLength(set.Pitch.Value / 2));
            if (k < 1) result.Add(new ShadowClamp(set.Id, k));
        }
        if (p.BezierStrips.Any(b => b.CastsShadow))
        {
            var k = p.BezierStrips.Where(b => b.CastsShadow).Min(b => s.LimitFactor(new RelLength(b.Width.Value / 2)));
            if (k < 1) result.Add(new ShadowClamp(StripSetId.BezierStrips, k));
        }
        return result;
    }
}
