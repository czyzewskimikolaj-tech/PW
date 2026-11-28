using CsCheck;
using PhotoWeaving.Core.Collections;
using PhotoWeaving.Core.Geometry;
using PhotoWeaving.Core.History;
using PhotoWeaving.Core.Model;
using PhotoWeaving.Core.Tests.Geometry;
using PhotoWeaving.Core.Tests.Model;
using PhotoWeaving.Core.Weave;
using static PhotoWeaving.Core.Tests.Weave.WeaveTestData;

namespace PhotoWeaving.Core.Tests.Weave;

/// <summary>Manual overrides: operations, undo/redo, persistence.</summary>
public class OverrideTests
{
    [Fact]
    public void Override_stores_the_absolute_result_and_survives_a_pattern_change()
    {
        var p = NewProject(2);
        var pair = new StripPair(Strip(p, 0, 3), Strip(p, 1, 5)); // plain: 3 + 5 even → first on top
        Assert.Equal(pair.First, WeaveOrder.Relation(p, pair).Top);
        p = ProjectEdits.SetOverride(p, pair, pair.First);   // equal to the pattern, still stored
        Assert.Equal(new CrossingOverride(pair.First, 1), p.Overrides.Entries[pair]);
        p = ProjectEdits.SetPairPattern(p, new SetPair(pair.First.Set, pair.Second.Set), WeavePattern.Twill2x2); // (8 mod 4) < 2 → first
        p = ProjectEdits.SetPairPattern(p, new SetPair(pair.First.Set, pair.Second.Set), WeavePattern.Satin5);   // 3 − 10 ≡ 3 → first
        p = ProjectEdits.SetPairPattern(p, new SetPair(pair.First.Set, pair.Second.Set), WeavePattern.Basket2x2); // 1 + 2 odd → second
        Assert.False(WeavePatterns.FirstOnTop(WeavePattern.Basket2x2, 3, 5));
        var r = WeaveOrder.Relation(p, pair);
        Assert.Equal((pair.First, RelationSource.Override, 1L), (r.Top, r.Source, r.Sequence));
    }

    [Fact]
    public void Flip_toggles_the_relation_and_each_flip_is_the_newest()
    {
        var p = NewProject(2, bezierStrips: 1);
        var pair = new StripPair(Bez(p, 0), Strip(p, 1, -2));
        var start = WeaveOrder.Relation(p, pair).Top;
        p = ProjectEdits.FlipCrossing(p, pair);
        Assert.NotEqual(start, WeaveOrder.Relation(p, pair).Top);
        p = ProjectEdits.FlipCrossing(p, pair);
        Assert.Equal(start, WeaveOrder.Relation(p, pair).Top);
        Assert.Equal(RelationSource.Override, WeaveOrder.Relation(p, pair).Source);
        Assert.Equal(2, p.Overrides.Entries[pair].Sequence);
        Assert.Equal(3, p.Overrides.NextSequence);
        // the shown top may differ from the pair relation (three sets): the flip follows what is shown
        p = ProjectEdits.FlipCrossing(p, pair, shownOnTop: pair.First == start ? pair.Second : pair.First);
        Assert.Equal(start, WeaveOrder.Relation(p, pair).Top);
    }

    [Fact]
    public void Brush_sets_pairs_of_the_active_set_in_order_and_clear_removes_all()
    {
        var p = NewProject(3, bezierStrips: 1);
        var (a, b, c, z) = (Strip(p, 0, 0), Strip(p, 1, 1), Strip(p, 2, 2), Bez(p, 0));
        StripPair[] pairs = [new(a, b), new(b, c), new(a, c), new(b, z), new(a, b)];
        var up = ProjectEdits.BrushOverrides(p, pairs, b.Set, BrushMode.Up);
        Assert.Equal(3, up.Overrides.Entries.Count);
        Assert.Equal(new[] { (b, 1L), (b, 2L), (b, 3L) },
            new[] { new StripPair(a, b), new StripPair(b, c), new StripPair(b, z) }.Select(k => (up.Overrides.Entries[k].Top, up.Overrides.Entries[k].Sequence)));
        var down = ProjectEdits.BrushOverrides(up, pairs, b.Set, BrushMode.Down);
        Assert.Equal(new[] { a, c, z }, new[] { new StripPair(a, b), new StripPair(b, c), new StripPair(b, z) }.Select(k => down.Overrides.Entries[k].Top));
        var bez = ProjectEdits.BrushOverrides(p, pairs, StripSetId.BezierStrips, BrushMode.Up);
        Assert.Equal(z, bez.Overrides.Entries.Single().Value.Top);

        var cleared = ProjectEdits.ClearOverrides(down);
        Assert.Empty(cleared.Overrides.Entries);
        Assert.Equal(down.Overrides.NextSequence, cleared.Overrides.NextSequence);
        Assert.Empty(cleared.Validate());
    }

    [Fact]
    public void Brush_skips_pairs_within_one_set_and_keeps_the_rest_of_the_stroke()
    {
        var p = NewProject(2, bezierStrips: 2);
        var (a, a2, b, z1, z2) = (Strip(p, 0, 0), Strip(p, 0, 1), Strip(p, 1, 0), Bez(p, 0), Bez(p, 1));
        StripPair[] pairs = [new(a, z1), new(z1, z2), new(a, a2), new(b, z2)];

        var bez = ProjectEdits.BrushOverrides(p, pairs, StripSetId.BezierStrips, BrushMode.Up);
        Assert.Equal(new[] { (new StripPair(a, z1), z1), (new StripPair(b, z2), z2) },
            bez.Overrides.Entries.OrderBy(e => e.Value.Sequence).Select(e => (e.Key, e.Value.Top)));
        Assert.Empty(bez.Validate());

        var set = ProjectEdits.BrushOverrides(p, pairs, a.Set, BrushMode.Down);
        Assert.Equal(z1, set.Overrides.Entries.Single().Value.Top);
    }

    [Fact]
    public void Invalid_overrides_are_rejected()
    {
        var p = NewProject(2, bezierStrips: 2);
        var (a, b) = (Strip(p, 0, 0), Strip(p, 1, 0));
        Assert.Throws<ArgumentException>(() => ProjectEdits.SetOverride(p, new StripPair(a, Strip(p, 0, 1)), a));
        Assert.Throws<ArgumentException>(() => ProjectEdits.SetOverride(p, new StripPair(Bez(p, 0), Bez(p, 1)), Bez(p, 0)));
        Assert.Throws<ArgumentException>(() => ProjectEdits.SetOverride(p, new StripPair(a, b), Strip(p, 1, 7)));
        Assert.Throws<KeyNotFoundException>(() => ProjectEdits.SetOverride(p, new StripPair(a, new StripRef(new StripSetId(9), 0)), a));
        Assert.Throws<KeyNotFoundException>(() => ProjectEdits.SetOverride(p, new StripPair(a, StripRef.OfBezier(new BezierStripId(77))), a));
        Assert.Throws<KeyNotFoundException>(() => ProjectEdits.BrushOverrides(p, [new StripPair(a, b)], new StripSetId(9), BrushMode.Up));
        var bad = p with { Overrides = OverrideMap.Empty with { Entries = OverrideMap.Empty.Entries.SetItem(new StripPair(a, Strip(p, 0, 2)), new CrossingOverride(a, 0)) } };
        Assert.Contains(bad.Validate(), e => e.Contains("one set"));
    }

    private static readonly Gen<Op> OverrideOp =
        Gen.Select(Gen.Int[0, 3], Gen.Int[0, 1000], Gen.Int[0, 1000], Gen.Int[-8, 8], Gen.Int[-8, 8], Gen.Bool, (kind, i, j, n, m, up) =>
            new Op($"{kind}({i}, {j}, {n}, {m}, {up})", p =>
            {
                var strips = p.StripSets.SelectMany(s => new[] { new StripRef(s.Id, n), new StripRef(s.Id, m) })
                    .Concat(p.BezierStrips.Select(b => StripRef.OfBezier(b.Id))).Distinct().ToList();
                var pairs = OverridablePairs(strips).ToList();
                if (pairs.Count == 0) return p;
                var pair = pairs[i % pairs.Count];
                return kind switch
                {
                    0 => ProjectEdits.SetOverride(p, pair, up ? pair.First : pair.Second),
                    1 => ProjectEdits.FlipCrossing(p, pair),
                    2 => ProjectEdits.BrushOverrides(p, pairs.Skip(j % pairs.Count).Take(5), pair.First.Set, up ? BrushMode.Up : BrushMode.Down),
                    _ => ProjectEdits.ClearOverrides(p),
                };
            }));

    [Fact]
    public void Override_operations_undo_and_redo_by_value()
    {
        Gen.Select(Gen.Int[2, 4], Gen.Int[0, 3], OverrideOp.List[1, 40]).Sample((sets, bez, ops) =>
        {
            var start = NewProject(sets, bez);
            var history = new ProjectHistory(start);
            var states = new List<Project> { start };
            foreach (var op in ops)
            {
                var next = op.Apply(states[^1]);
                if (history.Apply(op.Apply)) states.Add(next);
                Assert.Equal(states[^1], history.Current);
                Assert.Empty(history.Current.Validate());
            }
            for (var k = states.Count - 2; k >= 0; k--)
            {
                Assert.True(history.Undo());
                Assert.Equal(states[k], history.Current);
            }
            for (var k = 1; k < states.Count; k++)
            {
                Assert.True(history.Redo());
                Assert.Equal(states[k], history.Current);
            }
        });
    }

    [Fact]
    public void Brush_stroke_in_a_group_is_one_undo_step()
    {
        var p = NewProject(2);
        var history = new ProjectHistory(p);
        var group = history.BeginGroup();
        for (var n = 0; n < 10; n++)
            history.Apply(q => ProjectEdits.BrushOverrides(q, [new StripPair(Strip(q, 0, n), Strip(q, 1, -n))], q.StripSets[0].Id, BrushMode.Up));
        group.Commit();
        Assert.Equal(1, history.UndoCount);
        Assert.Equal(10, history.Current.Overrides.Entries.Count);
        history.Undo();
        Assert.Equal(p, history.Current);
    }

    /// <summary>Random edits of width, angle/geometry, gap and pattern, never touching the overrides.</summary>
    private static readonly Gen<Op> LookOp = Gen.OneOf(
        Gen.Select(Gen.Int[0, 3], Gen.Double[0.01, 0.3], (i, w) => new Op($"Width({i}, {w:F3})",
            p => Try(p, q => ProjectEdits.SetStripSetWidth(q, q.StripSets[i % q.StripSets.Count].Id, new RelLength(w))))),
        Gen.Select(Gen.Int[0, 3], GeoGen.Gap, (i, g) => new Op($"Gap({i}, {g})",
            p => Try(p, q => ProjectEdits.SetStripSetGap(q, q.StripSets[i % q.StripSets.Count].Id, g)))),
        Gen.Select(Gen.Int[0, 3], ModelGen.Geometry, (i, g) => new Op($"Geometry({i}, {g})",
            p => Try(p, q => ProjectEdits.SetStripSetGeometry(q, q.StripSets[i % q.StripSets.Count].Id, g)))),
        Gen.Select(Gen.Int[0, 3], Gen.Int[0, 3], Gen.Enum<WeavePattern>(), (i, j, pat) => new Op($"Pattern({i}, {j}, {pat})",
            p =>
            {
                var ids = p.StripSets.Select(s => s.Id).Append(StripSetId.BezierStrips).ToList();
                var a = ids[i % ids.Count];
                var b = ids.Where(x => x != a).ToList()[j % (ids.Count - 1)];
                return ProjectEdits.SetPairPattern(p, new SetPair(a, b), pat);
            })),
        Gen.Select(Gen.Int[0, 3], Gen.Double[0.005, 0.1], (i, w) => new Op($"BezierWidth({i}, {w:F3})",
            p => p.BezierStrips.Count == 0 ? p : ProjectEdits.SetBezierStripWidth(p, p.BezierStrips[i % p.BezierStrips.Count].Id, new RelLength(w)))));

    private static Project Try(Project p, Func<Project, Project> edit)
    {
        try { return edit(p); }
        catch (InvalidOperationException) { return p; } // over 512 strips
    }

    private static readonly Gen<Project> SceneProject =
        Gen.Select(Gen.Int[2, 3], Gen.Int[0, 2], ModelGen.AnyPath.Array[2], (sets, bez, paths) =>
        {
            var p = NewProject(sets, bez, 600, 400);
            for (var k = 0; k < bez; k++) p = ProjectEdits.SetBezierStripPath(p, p.BezierStrips[k].Id, paths[k]);
            for (var k = 0; k < sets; k++) p = ProjectEdits.SetStripSetWidth(p, p.StripSets[k].Id, new RelLength(0.08));
            return p;
        });

    /// <summary>
    /// Override persistence: a flip made where two strips meet keeps its result through random width, angle,
    /// gap and pattern changes; wherever both strips cover a point afterwards, the newest override decides their order.
    /// The override map is unchanged, also while the pair is off the canvas.
    /// </summary>
    [Fact]
    public void Flips_persist_through_width_angle_gap_and_pattern_changes()
    {
        Gen.Select(SceneProject, GeoGen.PointIn(new PixelFrame(600, 400)).Array[8], LookOp.List[1, 12], GeoGen.PointIn(new PixelFrame(600, 400)).Array[60])
            .Sample((p0, clicks, changes, probes) =>
            {
                var p = p0;
                foreach (var (x, y) in clicks)
                {
                    var stack = WeaveScene.Create(p).StackAt(x, y);
                    if (stack.Count < 2) continue;
                    var (lower, upper) = (stack[^2].Strip, stack[^1].Strip);
                    var pair = new StripPair(lower, upper);
                    if (!WeaveOrder.CanOverride(pair)) continue;
                    p = ProjectEdits.FlipCrossing(p, pair, upper);
                    var after = WeaveScene.Create(p).StackAt(x, y).Select(l => l.Strip).ToList();
                    Assert.True(after.IndexOf(lower) > after.IndexOf(upper), "a click changes the image");
                }
                var overrides = p.Overrides;
                foreach (var op in changes) p = op.Apply(p);
                Assert.Equal(overrides, p.Overrides);

                var newest = overrides.Entries.OrderByDescending(e => e.Value.Sequence).FirstOrDefault();
                if (newest.Value is null) return;
                var scene = WeaveScene.Create(p);
                foreach (var (x, y) in probes)
                {
                    var order = scene.StackAt(x, y).Select(l => l.Strip).ToList();
                    var (top, pairKey) = (newest.Value.Top, newest.Key);
                    var bottom = top == pairKey.First ? pairKey.Second : pairKey.First;
                    if (order.Contains(top) && order.Contains(bottom))
                        Assert.True(order.IndexOf(top) > order.IndexOf(bottom));
                }
            }, iter: 150);
    }

    [Fact]
    public void Override_of_a_pair_off_the_canvas_waits_and_returns()
    {
        var p = NewProject(2, widthPx: 1000, heightPx: 1000);
        var (a, b) = (p.StripSets[0].Id, p.StripSets[1].Id); // 0° and 90°
        var pair = new StripPair(new StripRef(a, 8), new StripRef(b, 8)); // width 0.05: strip 8 lies 400 px from the centre
        p = ProjectEdits.FlipCrossing(p, pair);
        var top = p.Overrides.Entries[pair].Top;
        var widened = ProjectEdits.SetStripSetWidth(ProjectEdits.SetStripSetWidth(p, a, new RelLength(0.2)), b, new RelLength(0.2));
        var range = StripSetLayout.Create(widened.GetStripSet(a), PixelFrame.Of(widened.Canvas)).NumberRange;
        Assert.False(range.Contains(8));
        Assert.Equal(p.Overrides, widened.Overrides);
        var back = ProjectEdits.SetStripSetWidth(ProjectEdits.SetStripSetWidth(widened, a, new RelLength(0.05)), b, new RelLength(0.05));
        var scene = WeaveScene.Create(back);
        var (x, y) = (500 - 8 * 50.0, 500 + 8 * 50.0); // 0°: numbers grow along +y; 90°: along −x
        var order = scene.StackAt(x, y).Select(l => l.Strip).ToList();
        Assert.Equal(new[] { pair.First, pair.Second }.OrderBy(s => s == top), order);
    }
}
