using PhotoWeaving.Core.Model;

namespace PhotoWeaving.Core.Weave;

/// <summary>What decided a pair relation.</summary>
public enum RelationSource
{
    /// <summary>Pattern of the pair of sets.</summary>
    Pattern,
    /// <summary>Manual override; <see cref="PairRelation.Sequence"/> is its order.</summary>
    Override,
    /// <summary>Two single Bézier strips: stacking list, later on top.</summary>
    List,
}

public readonly record struct PairRelation(StripRef Top, StripRef Bottom, RelationSource Source, long Sequence);

/// <summary>
/// Over/under rules: relation of a strip pair and the stacking order of all strips covering a point.
/// </summary>
public static class WeaveOrder
{
    /// <summary>
    /// Whether a manual override may exist for the pair: strips of different sets, which also excludes two single Bézier
    /// strips (no manual overrides). Strips of one regular set never cross.
    /// </summary>
    public static bool CanOverride(StripPair pair) => pair.First.Set != pair.Second.Set;

    /// <summary>Relation of a pair: override first, then the pair pattern; two single Bézier strips follow the list.</summary>
    public static PairRelation Relation(Project p, StripPair pair) => Relation(p, pair, null);

    /// <summary>
    /// Bottom-to-top order of strips covering one point by geometry. Each override among the covering pairs
    /// is a hard constraint, newest first, skipped only if it contradicts the Bézier list order or a newer override;
    /// the remaining freedom is filled by the number of pairs won, ties by set number (single Bézier strips count as
    /// the last set, among themselves by list position). Input order does not matter; at most one strip per regular set.
    /// </summary>
    public static IReadOnlyList<StripRef> Resolve(Project p, IEnumerable<StripRef> covering)
    {
        ArgumentNullException.ThrowIfNull(covering);
        var ranks = RankTable(p);
        var layers = covering.Distinct().ToArray();
        foreach (var s in layers)
            if (!ranks.ContainsKey(s.Set.IsBezierStrips ? s : new StripRef(s.Set, 0)))
                throw new KeyNotFoundException($"Unknown strip {s}.");
        if (layers.Where(s => !s.Set.IsBezierStrips).GroupBy(s => s.Set).Any(g => g.Count() > 1))
            throw new ArgumentException("At most one strip per regular set covers a point.", nameof(covering));

        Array.Sort(layers, (a, b) => Rank(ranks, a).CompareTo(Rank(ranks, b)));
        var n = layers.Length;
        if (n < 2) return layers;

        var wins = new int[n];
        var below = new bool[n, n]; // below[a, b]: a must lie below b (transitively closed)
        var overrides = new List<(long Sequence, int Bottom, int Top)>();
        for (var a = 0; a < n; a++)
            for (var b = a + 1; b < n; b++)
            {
                var r = Relation(p, new StripPair(layers[a], layers[b]), ranks);
                var (top, bottom) = r.Top == layers[a] ? (a, b) : (b, a);
                wins[top]++;
                if (r.Source == RelationSource.List) AddBelow(below, n, bottom, top);
                else if (r.Source == RelationSource.Override) overrides.Add((r.Sequence, bottom, top));
            }

        // Conflicting overrides — the newest wins; an older one that would close a cycle is ignored
        // at this point only. The Bézier list beats any override chain.
        foreach (var (_, bottom, top) in overrides.OrderByDescending(o => o.Sequence))
            if (!below[top, bottom]) AddBelow(below, n, bottom, top);

        // Kahn's algorithm from the bottom: the lowest key among strips whose required lower strips are placed.
        // Layers are sorted by rank, so the index is the tie-break.
        // On equal wins the higher set number lies on top.
        var result = new StripRef[n];
        var placed = new bool[n];
        for (var k = 0; k < n; k++)
        {
            var pick = -1;
            for (var v = 0; v < n; v++)
            {
                if (placed[v] || !Ready(below, placed, n, v)) continue;
                if (pick < 0 || wins[v] < wins[pick]) pick = v;
            }
            placed[pick] = true;
            result[k] = layers[pick];
        }
        return result;
    }

    private static bool Ready(bool[,] below, bool[] placed, int n, int v)
    {
        for (var u = 0; u < n; u++)
            if (below[u, v] && !placed[u]) return false;
        return true;
    }

    private static void AddBelow(bool[,] below, int n, int bottom, int top)
    {
        for (var x = 0; x < n; x++)
        {
            if (x != bottom && !below[x, bottom]) continue;
            for (var y = 0; y < n; y++)
                if (y == top || below[top, y]) below[x, y] = true;
        }
    }

    /// <summary>
    /// Rank used for ties: position of a regular set in <see cref="Project.StripSets"/> ("numer zestawu"), single Bézier
    /// strips after all sets in list order. Key: regular set → (set, 0), Bézier strip → its <see cref="StripRef"/>.
    /// </summary>
    // "Set number" read as the position in the set list (what the UI shows), not the persistent id.
    private static Dictionary<StripRef, int> RankTable(Project p)
    {
        var ranks = new Dictionary<StripRef, int>(p.StripSets.Count + p.BezierStrips.Count);
        for (var i = 0; i < p.StripSets.Count; i++) ranks[new StripRef(p.StripSets[i].Id, 0)] = i;
        for (var i = 0; i < p.BezierStrips.Count; i++) ranks[StripRef.OfBezier(p.BezierStrips[i].Id)] = p.StripSets.Count + i;
        return ranks;
    }

    private static int Rank(Dictionary<StripRef, int> ranks, StripRef s) => ranks[s.Set.IsBezierStrips ? s : new StripRef(s.Set, 0)];

    private static PairRelation Relation(Project p, StripPair pair, Dictionary<StripRef, int>? ranks)
    {
        var (a, b) = (pair.First, pair.Second);
        if (a.Set == b.Set)
        {
            if (!a.Set.IsBezierStrips) throw new ArgumentException($"Strips of one set never cross: {a}, {b}.", nameof(pair));
            ranks ??= RankTable(p);
            if (!ranks.ContainsKey(a) || !ranks.ContainsKey(b)) throw new KeyNotFoundException($"Unknown Bézier strip in {a}, {b}.");
            return ranks[a] > ranks[b] ? new(a, b, RelationSource.List, 0) : new(b, a, RelationSource.List, 0);
        }
        if (p.Overrides.Entries.TryGetValue(pair, out var ov))
            return new(ov.Top, ov.Top == a ? b : a, RelationSource.Override, ov.Sequence);
        var pattern = WeavePatterns.PatternOf(p, new SetPair(a.Set, b.Set));
        return WeavePatterns.FirstOnTop(pattern, a.Number, b.Number)
            ? new(a, b, RelationSource.Pattern, 0)
            : new(b, a, RelationSource.Pattern, 0);
    }
}
