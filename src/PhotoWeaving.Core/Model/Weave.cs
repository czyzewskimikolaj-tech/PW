using PhotoWeaving.Core.Collections;

namespace PhotoWeaving.Core.Model;

/// <summary>Weave patterns for a pair of sets; see <see cref="Weave.WeavePatterns"/>.</summary>
public enum WeavePattern
{
    Plain1x1,
    Twill2x1,
    Twill2x2,
    Basket2x2,
    Satin5,
}

/// <summary>
/// Strip address: set and strip number counted from the canvas centre.
/// For single Bézier strips <see cref="Set"/> is <see cref="StripSetId.BezierStrips"/> and <see cref="Number"/> is the strip id.
/// </summary>
public readonly record struct StripRef(StripSetId Set, int Number) : IComparable<StripRef>
{
    public static StripRef OfBezier(BezierStripId id) => new(StripSetId.BezierStrips, id.Value);
    public int CompareTo(StripRef other)
    {
        var c = Set.CompareTo(other.Set);
        return c != 0 ? c : Number.CompareTo(other.Number);
    }
    public override string ToString() => $"{Set}:{Number}";
}

/// <summary>Unordered pair of sets, stored normalised (<see cref="First"/> &lt; <see cref="Second"/>).</summary>
public readonly record struct SetPair
{
    public StripSetId First { get; }
    public StripSetId Second { get; }

    public SetPair(StripSetId a, StripSetId b)
    {
        if (a == b) throw new ArgumentException("A pair needs two different sets.");
        (First, Second) = a.CompareTo(b) < 0 ? (a, b) : (b, a);
    }

    public bool Contains(StripSetId id) => First == id || Second == id;
}

/// <summary>Unordered pair of strips, stored normalised (<see cref="First"/> &lt; <see cref="Second"/>).</summary>
public readonly record struct StripPair
{
    public StripRef First { get; }
    public StripRef Second { get; }

    public StripPair(StripRef a, StripRef b)
    {
        if (a == b) throw new ArgumentException("A pair needs two different strips.");
        (First, Second) = a.CompareTo(b) < 0 ? (a, b) : (b, a);
    }

    public bool Involves(StripSetId set) => First.Set == set || Second.Set == set;
    public bool Involves(StripRef strip) => First == strip || Second == strip;
}

/// <summary>Manual override of a strip pair: absolute result (which strip is on top) and its order.</summary>
public sealed record CrossingOverride(StripRef Top, long Sequence);

/// <summary>All manual overrides of the project; edited through <see cref="ProjectEdits.SetOverride"/> and related edits.</summary>
public sealed record OverrideMap(ValueMap<StripPair, CrossingOverride> Entries, long NextSequence)
{
    public static readonly OverrideMap Empty = new(ValueMap<StripPair, CrossingOverride>.Empty, 1);
}
