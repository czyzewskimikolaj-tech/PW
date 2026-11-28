using PhotoWeaving.Core.Collections;

namespace PhotoWeaving.Core.Model;

/// <summary>
/// A set of strips: width, gap and the sources applied cyclically to consecutive strips.
/// <see cref="Geometry"/> holds the direction or curve. An empty <see cref="SourceIds"/> renders as fully transparent strips.
/// The pitch (distance between neighbouring strips) is <see cref="Width"/> + effective gap.
/// </summary>
public sealed record StripSet(StripSetId Id, RelLength Width, GapSettings Gap, ValueList<SourceId> SourceIds)
{
    // Default strip width for a new set.
    public static readonly RelLength DefaultWidth = new(0.05);

    // Default geometry of a new set is straight, no shift; ProjectEdits.AddStripSet sets the angle.
    public SetGeometry Geometry { get; init; } = new StraightGeometry(0, RelLength.Zero);

    /// <summary>Strip width + effective gap (a disabled gap counts as zero but keeps its value).</summary>
    // The gap widens the pitch (strips keep their width) rather than narrowing the strips.
    public RelLength Pitch => new(Width.Value + Gap.EffectiveWidth.Value);
}

/// <summary>
/// A single Bézier strip with a persistent id, own width and one of the project sources.
/// <see cref="SourceId"/> is null when its source was removed (renders transparent). <see cref="Path"/> may turn back
/// and cross itself.
/// </summary>
public sealed record BezierStrip(BezierStripId Id, RelLength Width, SourceId? SourceId)
{
    public BezierPath Path { get; init; } = BezierPath.DefaultStrip;
}
