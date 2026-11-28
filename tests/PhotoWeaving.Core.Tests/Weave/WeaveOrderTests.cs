using CsCheck;
using PhotoWeaving.Core.Model;
using PhotoWeaving.Core.Weave;
using static PhotoWeaving.Core.Tests.Weave.WeaveTestData;

namespace PhotoWeaving.Core.Tests.Weave;

/// <summary>Stacking order at a point with three or more sets and single Bézier strips.</summary>
public class WeaveOrderTests
{
    private static int Pos(IReadOnlyList<StripRef> order, StripRef s) => order.ToList().IndexOf(s);

    /// <summary>Plain for A/B and B/C, twill 2x2 for A/C: at A0, B0, C2 the pairs form the cycle A over B over C over A.</summary>
    private static (Project P, StripRef A, StripRef B, StripRef C) Cycle()
    {
        var p = NewProject(3);
        var (a, b, c) = (Strip(p, 0, 0), Strip(p, 1, 0), Strip(p, 2, 2));
        p = ProjectEdits.SetPairPattern(p, new SetPair(a.Set, c.Set), WeavePattern.Twill2x2);
        Assert.Equal(a, WeaveOrder.Relation(p, new StripPair(a, b)).Top);
        Assert.Equal(b, WeaveOrder.Relation(p, new StripPair(b, c)).Top);
        Assert.Equal(c, WeaveOrder.Relation(p, new StripPair(a, c)).Top);
        return (p, a, b, c);
    }

    [Fact]
    public void Cycle_of_three_sets_is_broken_by_set_number_higher_on_top()
    {
        var (p, a, b, c) = Cycle();
        Assert.Equal(new[] { a, b, c }, WeaveOrder.Resolve(p, [c, a, b]));
    }

    [Fact]
    public void Override_beats_the_number_of_wins()
    {
        var p = NewProject(3);
        var (a, b, c) = (Strip(p, 0, 0), Strip(p, 1, 0), Strip(p, 2, 0)); // plain: A over B, A over C, B over C
        Assert.Equal(new[] { c, b, a }, WeaveOrder.Resolve(p, [a, b, c]));
        p = ProjectEdits.SetOverride(p, new StripPair(a, c), c);
        var order = WeaveOrder.Resolve(p, [a, b, c]);
        Assert.True(Pos(order, c) > Pos(order, a));
    }

    [Fact]
    public void Newest_override_wins_a_cycle_of_overrides()
    {
        var p = NewProject(3);
        var (a, b, c) = (Strip(p, 0, 1), Strip(p, 1, 4), Strip(p, 2, -3));
        p = ProjectEdits.SetOverride(p, new StripPair(a, b), a);
        p = ProjectEdits.SetOverride(p, new StripPair(b, c), b);
        p = ProjectEdits.SetOverride(p, new StripPair(a, c), c);
        Assert.Equal(new[] { a, c, b }, WeaveOrder.Resolve(p, [a, b, c])); // c over a, b over c; a over b (oldest) loses
        p = ProjectEdits.SetOverride(p, new StripPair(a, b), a);   // renewed: now b over c loses
        var order = WeaveOrder.Resolve(p, [a, b, c]);
        Assert.True(Pos(order, a) > Pos(order, b) && Pos(order, c) > Pos(order, a));
    }

    [Fact]
    public void Single_strips_keep_list_order_against_an_override_chain()
    {
        var p = NewProject(1, bezierStrips: 2);
        var (s, b1, b2) = (Strip(p, 0, 0), Bez(p, 0), Bez(p, 1));
        p = ProjectEdits.SetOverride(p, new StripPair(s, b2), s);  // older: s over b2
        p = ProjectEdits.SetOverride(p, new StripPair(s, b1), b1); // newer: b1 over s; with b2 over b1 the older loses
        Assert.Equal(new[] { s, b1, b2 }, WeaveOrder.Resolve(p, [b2, s, b1]));
        p = ProjectEdits.MoveBezierStrip(p, new BezierStripId(b2.Number), 0);
        Assert.Equal(new[] { b2, s, b1 }, WeaveOrder.Resolve(p, [b2, s, b1]));
    }

    [Fact]
    public void Single_strips_follow_the_list_even_when_wins_disagree()
    {
        var p = NewProject(2, bezierStrips: 2);
        var (s1, s2, b1, b2) = (Strip(p, 0, 0), Strip(p, 1, 0), Bez(p, 0), Bez(p, 1));
        // b1 wins both sets and b2 loses both, so by wins b1 would lie above b2; the list keeps b2 above b1.
        p = ProjectEdits.SetOverride(p, new StripPair(b1, s1), b1);
        p = ProjectEdits.SetOverride(p, new StripPair(b1, s2), b1);
        p = ProjectEdits.SetOverride(p, new StripPair(b2, s1), s1);
        p = ProjectEdits.SetOverride(p, new StripPair(b2, s2), s2);
        var order = WeaveOrder.Resolve(p, [s1, s2, b1, b2]);
        Assert.True(Pos(order, b2) > Pos(order, b1));
        Assert.Equal(b1, WeaveOrder.Relation(p, new StripPair(b1, s1)).Top);
    }

    [Fact]
    public void Two_strips_follow_their_pair_relation_and_strips_of_one_set_are_rejected()
    {
        Scenario.Where(x => x.Covering.Length == 2).Sample(x =>
        {
            var order = WeaveOrder.Resolve(x.Project, x.Covering);
            Assert.Equal(WeaveOrder.Relation(x.Project, new StripPair(x.Covering[0], x.Covering[1])).Top, order[1]);
        });
        var p = NewProject(2);
        Assert.Throws<ArgumentException>(() => WeaveOrder.Resolve(p, [Strip(p, 0, 0), Strip(p, 0, 1)]));
        Assert.Throws<ArgumentException>(() => WeaveOrder.Relation(p, new StripPair(Strip(p, 0, 0), Strip(p, 0, 1))));
        Assert.Throws<KeyNotFoundException>(() => WeaveOrder.Resolve(p, [new StripRef(new StripSetId(99), 0), Strip(p, 0, 0)]));
    }

    [Fact]
    public void Order_is_a_permutation_independent_of_input_order()
    {
        Gen.Select(Scenario, Gen.Int.Array[8]).Sample((x, keys) =>
        {
            var order = WeaveOrder.Resolve(x.Project, x.Covering);
            Assert.Equal(x.Covering.OrderBy(s => s), order.OrderBy(s => s));
            var shuffled = x.Covering.Select((s, i) => (s, k: keys[i % keys.Length] ^ i)).OrderBy(t => t.k).Select(t => t.s);
            Assert.Equal(order, WeaveOrder.Resolve(x.Project, shuffled));
        });
    }

    [Fact]
    public void Single_strips_always_follow_the_list()
    {
        Scenario.Sample(x =>
        {
            var listIndex = x.Project.BezierStrips.Select((b, i) => (b.Id.Value, i)).ToDictionary(t => t.Value, t => t.i);
            var bez = WeaveOrder.Resolve(x.Project, x.Covering).Where(s => s.Set.IsBezierStrips).Select(s => listIndex[s.Number]).ToList();
            Assert.Equal(bez.Order(), bez);
        });
    }

    /// <summary>
    /// Every override among the covering strips holds, unless the list order and newer overrides that do hold force the
    /// opposite (checked by an independent reachability search). The newest one always holds.
    /// </summary>
    [Fact]
    public void Overrides_hold_unless_newer_constraints_force_the_opposite()
    {
        Scenario.Sample(x =>
        {
            var p = x.Project;
            var order = WeaveOrder.Resolve(p, x.Covering);
            var listIndex = p.BezierStrips.Select((b, i) => (b.Id.Value, i)).ToDictionary(t => t.Value, t => t.i);
            var ovs = OverridablePairs(x.Covering)
                .Where(pair => p.Overrides.Entries.ContainsKey(pair))
                .Select(pair => (pair, ov: p.Overrides.Entries[pair]))
                .OrderByDescending(t => t.ov.Sequence).ToList();
            var edges = new List<(StripRef Below, StripRef Above)>();
            foreach (var a in x.Covering.Where(s => s.Set.IsBezierStrips))
                foreach (var b in x.Covering.Where(s => s.Set.IsBezierStrips && listIndex[s.Number] > listIndex[a.Number]))
                    edges.Add((a, b));
            for (var k = 0; k < ovs.Count; k++)
            {
                var (pair, ov) = ovs[k];
                var bottom = ov.Top == pair.First ? pair.Second : pair.First;
                if (Pos(order, ov.Top) > Pos(order, bottom))
                    edges.Add((bottom, ov.Top));
                else
                {
                    Assert.True(k > 0, "newest override must hold");
                    Assert.True(Reaches(edges, ov.Top, bottom), $"override {pair} -> {ov.Top} dropped without a forcing chain");
                }
            }
        });
    }

    private static bool Reaches(List<(StripRef Below, StripRef Above)> edges, StripRef from, StripRef to)
    {
        var seen = new HashSet<StripRef> { from };
        var queue = new Queue<StripRef>([from]);
        while (queue.Count > 0)
        {
            var v = queue.Dequeue();
            if (v == to) return true;
            foreach (var e in edges.Where(e => e.Below == v && seen.Add(e.Above))) queue.Enqueue(e.Above);
        }
        return false;
    }

    [Fact]
    public void Without_cycles_and_overrides_every_pair_relation_holds()
    {
        Scenario.Select(x => x with { Project = ProjectEdits.ClearOverrides(x.Project) }).Sample(x =>
        {
            var pairs = x.Covering.SelectMany((a, i) => x.Covering.Skip(i + 1).Select(b => WeaveOrder.Relation(x.Project, new StripPair(a, b)))).ToList();
            var wins = x.Covering.ToDictionary(s => s, s => pairs.Count(r => r.Top == s));
            var acyclic = wins.Values.Distinct().Count() == x.Covering.Length; // a tournament is transitive iff its scores differ
            var order = WeaveOrder.Resolve(x.Project, x.Covering);
            if (acyclic)
                foreach (var r in pairs) Assert.True(Pos(order, r.Top) > Pos(order, r.Bottom), $"{r}");
            if (!x.Covering.Any(s => s.Set.IsBezierStrips))
                for (var k = 1; k < order.Count; k++)
                {
                    Assert.True(wins[order[k - 1]] <= wins[order[k]]);
                    if (wins[order[k - 1]] == wins[order[k]])
                        Assert.True(SetIndex(x.Project, order[k - 1]) < SetIndex(x.Project, order[k]));
                }
        });
    }

    private static int SetIndex(Project p, StripRef s) => p.StripSets.FindIndex(set => set.Id == s.Set);

    [Fact]
    public void Flipping_the_shown_pair_always_changes_the_order()
    {
        Gen.Select(Scenario.Where(x => OverridablePairs(x.Covering).Any()), Gen.Int[0, 1000]).Sample((x, k) =>
        {
            var pairs = OverridablePairs(x.Covering).ToList();
            var pair = pairs[k % pairs.Count];
            var before = WeaveOrder.Resolve(x.Project, x.Covering);
            var shownTop = Pos(before, pair.First) > Pos(before, pair.Second) ? pair.First : pair.Second;
            var flipped = ProjectEdits.FlipCrossing(x.Project, pair, shownTop);
            var after = WeaveOrder.Resolve(flipped, x.Covering);
            var other = shownTop == pair.First ? pair.Second : pair.First;
            Assert.True(Pos(after, other) > Pos(after, shownTop));
        });
    }

    [Fact]
    public void Four_sets_with_a_cycle_put_the_loser_at_the_bottom_and_break_the_cycle_by_set_number()
    {
        var (p0, _, _, _) = Cycle();
        var p = ProjectEdits.AddStripSet(p0, out _);
        var (a, b, c, d) = (Strip(p, 0, 0), Strip(p, 1, 0), Strip(p, 2, 2), Strip(p, 3, 0)); // plain: d loses to all
        Assert.Equal(new[] { d, a, b, c }, WeaveOrder.Resolve(p, [b, d, c, a]));
        p = ProjectEdits.SetOverride(p, new StripPair(b, d), d);
        var order = WeaveOrder.Resolve(p, [b, d, c, a]);
        Assert.True(Pos(order, d) > Pos(order, b));
    }
}
