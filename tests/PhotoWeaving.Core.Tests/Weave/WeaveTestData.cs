using CsCheck;
using PhotoWeaving.Core.Model;
using PhotoWeaving.Core.Weave;

namespace PhotoWeaving.Core.Tests.Weave;

internal static class WeaveTestData
{
    public static Project NewProject(int sets, int bezierStrips = 0, int widthPx = 4000, int heightPx = 3000)
    {
        var p = Project.Create(Canvas.TryCreate(widthPx, heightPx).Canvas!);
        for (var i = 0; i < sets; i++) p = ProjectEdits.AddStripSet(p, out _);
        for (var i = 0; i < bezierStrips; i++) p = ProjectEdits.AddBezierStrip(p, new RelLength(0.02), null, out _);
        return p;
    }

    public static StripRef Bez(Project p, int listIndex) => StripRef.OfBezier(p.BezierStrips[listIndex].Id);

    public static StripRef Strip(Project p, int setIndex, int number) => new(p.StripSets[setIndex].Id, number);

    /// <summary>All pairs of the given strips that may carry an override.</summary>
    public static IEnumerable<StripPair> OverridablePairs(IReadOnlyList<StripRef> strips) =>
        from a in Enumerable.Range(0, strips.Count)
        from b in Enumerable.Range(a + 1, strips.Count - a - 1)
        let pair = new StripPair(strips[a], strips[b])
        where WeaveOrder.CanOverride(pair)
        select pair;

    /// <summary>
    /// Random project with 2–4 sets, 0–5 single strips (random list order), random patterns and random overrides among
    /// the covering strips, plus that covering list: one strip per chosen set (small numbers) and a subset of single strips.
    /// </summary>
    public static readonly Gen<(Project Project, StripRef[] Covering)> Scenario =
        from sets in Gen.Int[2, 4]
        from beziers in Gen.Int[0, 5]
        from moves in Gen.Int[0, 100].Array[beziers]
        from patterns in Gen.Enum<WeavePattern>().Array[(sets + 1) * sets / 2]
        from setMask in Gen.Int[0, (1 << sets) - 1]
        from numbers in Gen.Int[-6, 6].Array[sets]
        from bezMask in Gen.Int[0, (1 << beziers) - 1]
        from overrides in Gen.Select(Gen.Int[0, 1000], Gen.Bool).Array[0, 12]
        select Build(sets, beziers, moves, patterns, setMask, numbers, bezMask, overrides);

    private static (Project, StripRef[]) Build(int sets, int beziers, int[] moves, WeavePattern[] patterns, int setMask,
        int[] numbers, int bezMask, (int Index, bool FirstOnTop)[] overrides)
    {
        var p = NewProject(sets, beziers);
        for (var k = 0; k < beziers; k++)
            p = ProjectEdits.MoveBezierStrip(p, p.BezierStrips[k].Id, moves[k] % beziers);
        var ids = p.StripSets.Select(s => s.Id).Append(StripSetId.BezierStrips).ToArray();
        var n = 0;
        for (var a = 0; a < ids.Length; a++)
            for (var b = a + 1; b < ids.Length; b++)
                p = ProjectEdits.SetPairPattern(p, new SetPair(ids[a], ids[b]), patterns[n++]);
        var covering = new List<StripRef>();
        for (var s = 0; s < sets; s++)
            if ((setMask & (1 << s)) != 0) covering.Add(Strip(p, s, numbers[s]));
        for (var k = 0; k < beziers; k++)
            if ((bezMask & (1 << k)) != 0) covering.Add(Bez(p, k));
        var pairs = OverridablePairs(covering).ToList();
        if (pairs.Count > 0)
            foreach (var (index, firstOnTop) in overrides)
            {
                var pair = pairs[index % pairs.Count];
                p = ProjectEdits.SetOverride(p, pair, firstOnTop ? pair.First : pair.Second);
            }
        return (p, covering.ToArray());
    }
}
