namespace PhotoWeaving.Core.Model;

/// <summary>Persistent source identifier, unique within a project, never reused.</summary>
public readonly record struct SourceId(int Value)
{
    public override string ToString() => $"S{Value}";
}

/// <summary>
/// Persistent strip-set identifier, unique within a project, never reused. Regular sets start at 1;
/// <see cref="BezierStrips"/> (0) denotes the group of single Bézier strips, which acts as a separate set.
/// </summary>
public readonly record struct StripSetId(int Value) : IComparable<StripSetId>
{
    public static readonly StripSetId BezierStrips = new(0);
    public bool IsBezierStrips => Value == 0;
    public int CompareTo(StripSetId other) => Value.CompareTo(other.Value);
    public override string ToString() => IsBezierStrips ? "SetB" : $"Set{Value}";
}

/// <summary>Persistent single-Bézier-strip identifier, unique within a project, never reused.</summary>
public readonly record struct BezierStripId(int Value)
{
    public override string ToString() => $"B{Value}";
}

/// <summary>Next free identifiers. Part of the project state, so undo restores it as well.</summary>
public sealed record IdAllocator(int NextSource = 1, int NextStripSet = 1, int NextBezierStrip = 1)
{
    public static readonly IdAllocator Initial = new();
}
