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

    // Longest name a user may give a set.
    public const int MaxNameLength = 60;

    /// <summary>Number given at creation, shown in the default name "Set N". Unique among the sets; reordering, removing
    /// or adding other sets keeps it.</summary>
    public int Number { get; init; }

    /// <summary>Name given by the user; null shows the default name built from <see cref="Number"/>.</summary>
    public string? Name { get; init; }

    /// <summary>Whether the set's strips cast the project shadow onto lower strips of other sets (when the project
    /// shadow is on).</summary>
    public bool CastsShadow { get; init; } = true;

    /// <summary>Null (default name) or a trimmed, non-empty, well-formed UTF-16 name of at most
    /// <see cref="MaxNameLength"/> characters.</summary>
    public static bool IsValidName(string? name) =>
        name is null || (name.Length is > 0 and <= MaxNameLength && name == name.Trim() && IsWellFormedUtf16(name));

    // A lone surrogate cannot be written to the UTF-8 project file.
    private static bool IsWellFormedUtf16(string text)
    {
        for (var i = 0; i < text.Length; i++)
        {
            if (char.IsHighSurrogate(text[i]) && i + 1 < text.Length && char.IsLowSurrogate(text[i + 1])) i++;
            else if (char.IsSurrogate(text[i])) return false;
        }
        return true;
    }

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

    /// <summary>Whether the strip casts the project shadow onto lower strips (when the project shadow is on).</summary>
    public bool CastsShadow { get; init; } = true;
}
