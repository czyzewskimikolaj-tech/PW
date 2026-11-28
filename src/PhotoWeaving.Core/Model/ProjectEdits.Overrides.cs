using PhotoWeaving.Core.Weave;

namespace PhotoWeaving.Core.Model;

/// <summary>Brush result for the crossings of the active set (brush „góra” or „dół”).</summary>
public enum BrushMode
{
    /// <summary>The active set's strip goes on top.</summary>
    Up,
    /// <summary>The active set's strip goes below.</summary>
    Down,
}

public static partial class ProjectEdits
{
    // ---- Manual overrides ----
    // An override stores the absolute result (which strip is on top) and a sequence number; the newest wins conflicts.
    // Keys are strip numbers from the centre (or Bézier ids), so width, angle, gap and pattern changes keep them;
    // pairs that are currently off the canvas stay stored ("poza kadrem czeka").

    /// <summary>Sets the absolute result of a pair and makes it the newest override.</summary>
    public static Project SetOverride(Project p, StripPair pair, StripRef top)
    {
        CheckOverridePair(p, pair);
        if (!pair.Involves(top)) throw new ArgumentException($"{top} is not part of {pair}.", nameof(top));
        var o = p.Overrides;
        return p with
        {
            Overrides = new OverrideMap(o.Entries.SetItem(pair, new CrossingOverride(top, o.NextSequence)), o.NextSequence + 1),
        };
    }

    /// <summary>
    /// Click: puts the strip shown below on top. <paramref name="shownOnTop"/> is the pair member that is
    /// currently on top at the clicked point, which with three or more sets may differ from the pair relation.
    /// </summary>
    public static Project FlipCrossing(Project p, StripPair pair, StripRef shownOnTop)
    {
        if (!pair.Involves(shownOnTop)) throw new ArgumentException($"{shownOnTop} is not part of {pair}.", nameof(shownOnTop));
        return SetOverride(p, pair, shownOnTop == pair.First ? pair.Second : pair.First);
    }

    /// <summary>Flips the pair relation (<see cref="WeaveOrder.Relation"/>): the click where only these two strips meet.</summary>
    public static Project FlipCrossing(Project p, StripPair pair)
    {
        CheckOverridePair(p, pair);
        return FlipCrossing(p, pair, WeaveOrder.Relation(p, pair).Top);
    }

    /// <summary>
    /// Brush: sets every pair that involves <paramref name="activeSet"/> so that its strip lies on top
    /// (<see cref="BrushMode.Up"/>) or below; pairs without the active set, and pairs that cannot be overridden
    /// (<see cref="WeaveOrder.CanOverride"/>: two strips of one set, e.g. two single Bézier strips), are ignored. Pairs are stamped in the given
    /// order, each becoming newer than all earlier overrides. One call is one undo step.
    /// </summary>
    // The brush is relative to the active set (selected in the UI).
    public static Project BrushOverrides(Project p, IEnumerable<StripPair> pairs, StripSetId activeSet, BrushMode mode)
    {
        ArgumentNullException.ThrowIfNull(pairs);
        if (!Enum.IsDefined(mode)) throw new ArgumentOutOfRangeException(nameof(mode));
        if (!activeSet.IsBezierStrips) IndexOfSet(p, activeSet);
        var result = p;
        foreach (var pair in pairs.Distinct())
        {
            if (!pair.Involves(activeSet) || !WeaveOrder.CanOverride(pair)) continue;
            var active = pair.First.Set == activeSet ? pair.First : pair.Second;
            var other = active == pair.First ? pair.Second : pair.First;
            result = SetOverride(result, pair, mode == BrushMode.Up ? active : other);
        }
        return result;
    }

    /// <summary>"Wyczyść wszystkie". The sequence counter keeps running, so numbers are never reused.</summary>
    public static Project ClearOverrides(Project p) =>
        p with { Overrides = p.Overrides with { Entries = Collections.ValueMap<StripPair, CrossingOverride>.Empty } };

    private static void CheckOverridePair(Project p, StripPair pair)
    {
        if (!WeaveOrder.CanOverride(pair))
            throw new ArgumentException($"No override between strips of one set: {pair}.", nameof(pair));
        foreach (var s in new[] { pair.First, pair.Second })
        {
            if (s.Set.IsBezierStrips) IndexOfBezier(p, new BezierStripId(s.Number));
            else IndexOfSet(p, s.Set);
        }
    }
}
