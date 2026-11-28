using CsCheck;
using PhotoWeaving.Core.Geometry;
using PhotoWeaving.Core.Model;
using PhotoWeaving.Core.Tests.Model;
using PhotoWeaving.Core.Weave;
using static PhotoWeaving.Core.Tests.Weave.WeaveTestData;

namespace PhotoWeaving.Core.Tests.Weave;

/// <summary>CPU bake of the order map and its partial update after override edits.</summary>
public class OrderMapTests
{
    private static int WindowMin(Project p, int setPosition) =>
        StripSetLayout.Create(p.StripSets[setPosition], PixelFrame.Of(p.Canvas)).NumberRange.Min;

    private static int StripAt(int min, int texel) => min + OrderMap.TexelOf(texel - min);

    [Fact]
    public void Layout_matches_spec()
    {
        Assert.Equal((2048, 1120, 1088), (OrderMap.Width, OrderMap.Height, OrderMap.GuardBandTop));
        Assert.Equal(new TexelRect(0, 0, 512, 512), OrderMap.SetPairTile(0, 1));
        Assert.Equal(new TexelRect(1536, 0, 512, 512), OrderMap.SetPairTile(1, 2));
        Assert.Equal(new TexelRect(512, 512, 512, 512), OrderMap.SetPairTile(2, 3));
        Assert.Equal(new TexelRect(1536, 1024, 512, 64), OrderMap.BezierTile(3));
        Assert.Equal(new TexelRect(0, 1088, 514, 1), OrderMap.SetPairGuard(0, 1, GuardLine.XBefore));
        Assert.Equal(new TexelRect(0, 1111, 514, 1), OrderMap.SetPairGuard(2, 3, GuardLine.YAfter));
        Assert.Equal(new TexelRect(0, 1112, 64, 1), OrderMap.BezierGuard(0, GuardLine.XBefore));
        Assert.Equal(new TexelRect(0, 1119, 64, 1), OrderMap.BezierGuard(3, GuardLine.XAfter));
        Assert.Equal(511, OrderMap.TexelOf(-1));
        Assert.Equal(1, OrderMap.TexelOf(513));
        Assert.Equal(OrderMap.Width * OrderMap.Height * 3, OrderMap.Bake(NewProject(0)).Rgb.Length);
        var packed = new OrderTexel(true, true, OrderTexel.MaxRank).Pack();
        Assert.Equal(0xFFFFFF, packed);
        Assert.Equal(new OrderTexel(false, true, 5), OrderTexel.Unpack(new OrderTexel(false, true, 5).Pack()));
    }

    /// <summary>Random project: 1–4 sets with random width and geometry, 0–3 single strips, random patterns and overrides.</summary>
    private static readonly Gen<Project> AnyProject =
        from sets in Gen.Int[1, 4]
        from beziers in Gen.Int[0, 3]
        from widths in Gen.Double[0.01, 0.2].Array[4]
        from geometries in ModelGen.Geometry.Array[4]
        from patterns in Gen.Enum<WeavePattern>().Array[10]
        from overrides in Gen.Select(Gen.Int[0, 9], Gen.Int[-40, 40], Gen.Int[-40, 40], Gen.Bool).Array[0, 30]
        select BuildProject(sets, beziers, widths, geometries, patterns, overrides);

    private static Project BuildProject(int sets, int beziers, double[] widths, SetGeometry[] geometries, WeavePattern[] patterns,
        (int Pair, int I, int J, bool FirstOnTop)[] overrides)
    {
        var p = NewProject(sets, beziers, 1200, 900);
        for (var k = 0; k < sets; k++)
        {
            p = Try(p, q => ProjectEdits.SetStripSetWidth(q, q.StripSets[k].Id, new RelLength(widths[k])));
            p = Try(p, q => ProjectEdits.SetStripSetGeometry(q, q.StripSets[k].Id, geometries[k]));
        }
        var ids = p.StripSets.Select(s => s.Id).Append(StripSetId.BezierStrips).ToArray();
        var n = 0;
        for (var a = 0; a < ids.Length; a++)
            for (var b = a + 1; b < ids.Length; b++)
                p = ProjectEdits.SetPairPattern(p, new SetPair(ids[a], ids[b]), patterns[n++ % patterns.Length]);
        foreach (var (pairIndex, i, j, firstOnTop) in overrides)
            if (RandomPair(p, pairIndex, i, j) is { } pair)
                p = ProjectEdits.SetOverride(p, pair, firstOnTop ? pair.First : pair.Second);
        return p;
    }

    /// <summary>An overridable pair: two regular sets, or a set and a Bézier strip (i picks the list index).</summary>
    private static StripPair? RandomPair(Project p, int pairIndex, int i, int j)
    {
        var sets = p.StripSets.Count;
        var options = new List<(StripRef, StripRef)>();
        for (var a = 0; a < sets; a++)
        {
            for (var b = a + 1; b < sets; b++) options.Add((Strip(p, a, i), Strip(p, b, j)));
            if (p.BezierStrips.Count > 0) options.Add((Strip(p, a, j), Bez(p, Math.Abs(i) % p.BezierStrips.Count)));
        }
        if (options.Count == 0) return null;
        var (x, y) = options[pairIndex % options.Count];
        return new StripPair(x, y);
    }

    private static Project Try(Project p, Func<Project, Project> edit)
    {
        try { return edit(p); }
        catch (InvalidOperationException) { return p; } // over 512 strips
    }

    /// <summary>
    /// Sampled texels of every used tile agree with <see cref="WeaveOrder.Relation"/> for the strips they stand for;
    /// rank = sequence; unused tiles and rows are zero; every override in the canvas window has its texel.
    /// </summary>
    [Fact]
    public void Texels_agree_with_pair_relations()
    {
        Gen.Select(AnyProject, Gen.Int[0, 511].Array[2].Array[150]).Sample((p, samples) =>
        {
            var map = OrderMap.Bake(p);
            Assert.False(map.DenseRanks);
            var sets = p.StripSets.Count;
            for (var a = 0; a < OrderMap.BezierTileCount; a++)
            {
                for (var b = a + 1; b < ProjectLimits.MaxStripSets; b++)
                    foreach (var s in samples)
                        Check(map, OrderMap.SetPairTile(a, b), s[0], s[1], b < sets
                            ? (Strip(p, a, StripAt(WindowMin(p, a), s[0])), Strip(p, b, StripAt(WindowMin(p, b), s[1])))
                            : null);
                for (var b = a + 1; b < ProjectLimits.MaxStripSets; b++)
                    foreach (var line in Enum.GetValues<GuardLine>())
                        foreach (var s in samples)
                        {
                            var e = (s[0] + s[1]) % OrderMap.GuardLineLength;
                            Check(map, OrderMap.SetPairGuard(a, b, line), e, 0, b < sets ? GuardStrips(p, a, b, line, e) : null);
                        }
                foreach (var line in new[] { GuardLine.XBefore, GuardLine.XAfter })
                    for (var k = 0; k < OrderMap.BezierTileHeight; k++)
                        Check(map, OrderMap.BezierGuard(a, line), k, 0, a < sets && k < p.BezierStrips.Count
                            ? (Strip(p, a, line == GuardLine.XBefore ? WindowMin(p, a) - 1 : WindowMin(p, a) + 512), Bez(p, k))
                            : null);
                foreach (var s in samples)
                {
                    var v = s[1] % OrderMap.BezierTileHeight;
                    Check(map, OrderMap.BezierTile(a), s[0], v, a < sets && v < p.BezierStrips.Count
                        ? (Strip(p, a, StripAt(WindowMin(p, a), s[0])), Bez(p, v))
                        : null);
                }
            }
            foreach (var (pair, ov) in p.Overrides.Entries)
            {
                var at = map.TexelFor(pair);
                var inWindow = new[] { pair.First, pair.Second }.All(s => s.Set.IsBezierStrips
                    || s.Number - WindowMin(p, p.StripSets.FindIndex(x => x.Id == s.Set)) is >= -1 and <= 512);
                Assert.Equal(inWindow, at is not null);
                foreach (var t in map.TexelsFor(pair))
                    Assert.Equal(new OrderTexel(ov.Top == t.XStrip, true, (int)ov.Sequence), map.Read(t.X, t.Y));
            }

            void Check(OrderMap map, TexelRect tile, int u, int v, (StripRef X, StripRef Y)? strips)
            {
                var texel = map.Read(tile.X + u, tile.Y + v);
                if (strips is not { } st)
                {
                    Assert.Equal(default, texel);
                    return;
                }
                var r = WeaveOrder.Relation(p, new StripPair(st.X, st.Y));
                Assert.Equal(r.Top == st.X, texel.XOnTop);
                Assert.Equal(r.Source == RelationSource.Override, texel.IsOverride);
                Assert.Equal(r.Source == RelationSource.Override ? r.Sequence : 0, texel.Rank);
            }
        }, iter: 40);
    }

    /// <summary>Strips of texel e in a guard row of the set-pair tile (a, b).</summary>
    private static (StripRef X, StripRef Y) GuardStrips(Project p, int a, int b, GuardLine line, int e)
    {
        var (ma, mb) = (WindowMin(p, a), WindowMin(p, b));
        return line switch
        {
            GuardLine.XBefore => (Strip(p, a, ma - 1), Strip(p, b, mb - 1 + e)),
            GuardLine.XAfter => (Strip(p, a, ma + 512), Strip(p, b, mb - 1 + e)),
            GuardLine.YBefore => (Strip(p, a, ma - 1 + e), Strip(p, b, mb - 1)),
            _ => (Strip(p, a, ma - 1 + e), Strip(p, b, mb + 512)),
        };
    }

    /// <summary>Set 0 with exactly 512 strips on the canvas: the narrowest width whose number range has 512 strips.</summary>
    private static Project With512Strips(Project p)
    {
        // Strip 0 through the canvas centre gives a symmetric, odd count; an offset of a fraction of the width breaks it.
        for (var w = 0.0040; w > 0.0005; w *= 0.999)
        {
            var q = Try(p, x => ProjectEdits.SetStripSetGeometry(x, x.StripSets[0].Id, new StraightGeometry(0, new RelLength(w * 0.37))));
            q = Try(q, x => ProjectEdits.SetStripSetWidth(x, x.StripSets[0].Id, new RelLength(w)));
            if (StripSetLayout.Create(q.StripSets[0], PixelFrame.Of(q.Canvas)).NumberRange.Count == 512) return q;
        }
        throw new InvalidOperationException("No width gives 512 strips.");
    }

    /// <summary>
    /// The strips just outside the window, Min − 1 and Min + 512 (which n mod 512 aliases with Min + 511 and Min), read
    /// their own relations from the guard rows, including overrides, for a set with 512 strips and a smaller one.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Guard_rows_keep_strips_outside_the_window_apart(bool fullSet)
    {
        var p = NewProject(2, bezierStrips: 1, widthPx: 1200, heightPx: 900);
        if (fullSet) p = With512Strips(p);
        var (s0, s1) = (p.StripSets[0].Id, p.StripSets[1].Id);
        p = ProjectEdits.SetPairPattern(p, new SetPair(s0, s1), WeavePattern.Satin5);
        p = ProjectEdits.SetPairPattern(p, new SetPair(s0, StripSetId.BezierStrips), WeavePattern.Twill2x1);
        var count = StripSetLayout.Create(p.StripSets[0], PixelFrame.Of(p.Canvas)).NumberRange.Count;
        Assert.True(fullSet ? count == 512 : count < 512, $"count {count}");
        var (m0, m1) = (WindowMin(p, 0), WindowMin(p, 1));
        var map = OrderMap.Bake(p);

        OrderTexel Expected(StripPair pair, StripRef x)
        {
            var r = WeaveOrder.Relation(p, pair);
            return new(r.Top == x, r.Source == RelationSource.Override, (int)r.Sequence);
        }
        var aliasDiffers = 0;
        foreach (var (outside, alias) in new[] { (m0 - 1, m0 + 511), (m0 + 512, m0) })
        {
            for (var j = m1; j < m1 + 20; j++)
            {
                var x = Strip(p, 0, outside);
                var pair = new StripPair(x, Strip(p, 1, j));
                var t = Assert.Single(map.TexelsFor(pair));
                Assert.True(t.Y >= OrderMap.GuardBandTop);
                Assert.Equal(Expected(pair, x), map.Read(t.X, t.Y));
                var aliased = new StripPair(Strip(p, 0, alias), Strip(p, 1, j));
                if (Expected(aliased, Strip(p, 0, alias)).XOnTop != Expected(pair, x).XOnTop) aliasDiffers++;
            }
            var bezPair = new StripPair(Strip(p, 0, outside), Bez(p, 0));
            var bt = Assert.Single(map.TexelsFor(bezPair));
            Assert.Equal(OrderMap.BezierGuard(0, outside == m0 - 1 ? GuardLine.XBefore : GuardLine.XAfter).Y, bt.Y);
            Assert.Equal(Expected(bezPair, Strip(p, 0, outside)), map.Read(bt.X, bt.Y));
        }
        Assert.True(aliasDiffers > 0, "the scene must make aliasing visible");
        Assert.Empty(map.TexelsFor(new StripPair(Strip(p, 0, m0 - 2), Strip(p, 1, m1))));
        Assert.Empty(map.TexelsFor(new StripPair(Strip(p, 0, m0 + 513), Bez(p, 0))));

        var corner = new StripPair(Strip(p, 0, m0 - 1), Strip(p, 1, m1 + 512));
        var q = ProjectEdits.FlipCrossing(p, corner);
        var aliasTexel = map.TexelFor(new StripPair(Strip(p, 0, m0 + 511), Strip(p, 1, m1)))!.Value;
        var aliasBefore = map.Read(aliasTexel.X, aliasTexel.Y);
        var dirty = map.Update(q);
        Assert.Equal(2, dirty.Count);
        var texels = map.TexelsFor(corner);
        Assert.Equal(2, texels.Count);
        Assert.All(texels, t => Assert.Contains(new TexelRect(t.X, t.Y, 1, 1), dirty));
        Assert.All(texels, t => Assert.Equal(new OrderTexel(WeaveOrder.Relation(q, corner).Top == t.XStrip, true, (int)WeaveOrder.Relation(q, corner).Sequence), map.Read(t.X, t.Y)));
        Assert.Equal(aliasBefore, map.Read(aliasTexel.X, aliasTexel.Y));
        Assert.Equal(OrderMap.Bake(q).Rgb.ToArray(), map.Rgb.ToArray());
    }

    [Fact]
    public void One_override_updates_one_texel()
    {
        var p = NewProject(3, bezierStrips: 2, widthPx: 1200, heightPx: 900);
        var map = OrderMap.Bake(p);
        var pair = new StripPair(Strip(p, 2, -3), Bez(p, 1));
        var q = ProjectEdits.FlipCrossing(p, pair);
        var dirty = map.Update(q);
        var at = map.TexelFor(pair)!.Value;
        Assert.Equal(new TexelRect(at.X, at.Y, 1, 1), Assert.Single(dirty));
        Assert.Equal(OrderMap.BezierTile(2).Y + 1, at.Y);
        Assert.True(map.Read(at.X, at.Y).IsOverride);
        Assert.Equal(OrderMap.Bake(q).Rgb.ToArray(), map.Rgb.ToArray());

        Assert.Empty(map.Update(q));
        Assert.Single(map.Update(p));            // undo: back to the pattern texel
        Assert.Equal(OrderMap.Bake(p).Rgb.ToArray(), map.Rgb.ToArray());
    }

    private sealed record Op(string Name, Func<Project, Project> Apply)
    {
        public override string ToString() => Name;
    }

    private static readonly Gen<Op> EditOp = Gen.Frequency(
        (6, Gen.Select(Gen.Int[0, 9], Gen.Int[-30, 30], Gen.Int[-30, 30], Gen.Bool, (k, i, j, top) => new Op($"Set({k},{i},{j},{top})",
            p => RandomPair(p, k, i, j) is { } pair ? ProjectEdits.SetOverride(p, pair, top ? pair.First : pair.Second) : p))),
        (2, Gen.Select(Gen.Int[0, 9], Gen.Int[-5, 5], Gen.Bool, (k, i, up) => new Op($"Brush({k},{i},{up})",
            p => p.StripSets.Count == 0 ? p : ProjectEdits.BrushOverrides(p,
                Enumerable.Range(i, 6).Select(n => RandomPair(p, k, n, -n)).OfType<StripPair>(),
                p.StripSets[k % p.StripSets.Count].Id, up ? BrushMode.Up : BrushMode.Down)))),
        (1, Gen.Const(new Op("Clear", ProjectEdits.ClearOverrides))),
        (1, Gen.Select(Gen.Int[0, 3], Gen.Double[0.01, 0.2], (k, w) => new Op($"Width({k},{w:F3})",
            p => p.StripSets.Count == 0 ? p : Try(p, q => ProjectEdits.SetStripSetWidth(q, q.StripSets[k % q.StripSets.Count].Id, new RelLength(w)))))),
        (1, Gen.Select(Gen.Int[0, 3], ModelGen.Geometry, (k, g) => new Op($"Geometry({k},{g})",
            p => p.StripSets.Count == 0 ? p : Try(p, q => ProjectEdits.SetStripSetGeometry(q, q.StripSets[k % q.StripSets.Count].Id, g))))),
        (1, Gen.Select(Gen.Int[0, 3], Gen.Enum<WeavePattern>(), (k, pat) => new Op($"Pattern({k},{pat})",
            p => p.StripSets.Count == 0 ? p
                : ProjectEdits.SetPairPattern(p, new SetPair(p.StripSets[k % p.StripSets.Count].Id, StripSetId.BezierStrips), pat)))),
        (1, Gen.Select(Gen.Int[0, 3], Gen.Int[0, 3], (k, to) => new Op($"MoveBezier({k},{to})",
            p => p.BezierStrips.Count == 0 ? p
                : ProjectEdits.MoveBezierStrip(p, p.BezierStrips[k % p.BezierStrips.Count].Id, to % p.BezierStrips.Count)))),
        (1, Gen.Select(Gen.Int[0, 3], k => new Op($"RemoveSet({k})",
            p => p.StripSets.Count == 0 ? p : ProjectEdits.RemoveStripSet(p, p.StripSets[k % p.StripSets.Count].Id)))),
        (1, Gen.Const(new Op("AddBezier", p => p.BezierStrips.Count >= 4 ? p : ProjectEdits.AddBezierStrip(p, new RelLength(0.02), null, out _)))),
        (2, Gen.Const(new Op("Undo", p => p))));

    /// <summary>
    /// After any edit, including undo to an earlier state, the updated map equals a full bake, and every byte that
    /// changed lies in a returned rectangle.
    /// </summary>
    [Fact]
    public void Partial_update_equals_full_bake()
    {
        Gen.Select(AnyProject, EditOp.List[1, 12]).Sample((p0, ops) =>
        {
            var map = OrderMap.Bake(p0);
            var history = new Stack<Project>();
            var p = p0;
            foreach (var op in ops)
            {
                if (op.Name == "Undo") p = history.Count > 0 ? history.Pop() : p;
                else
                {
                    history.Push(p);
                    p = op.Apply(p);
                }
                var before = map.Rgb.ToArray();
                var dirty = map.Update(p);
                var after = map.Rgb.ToArray();
                Assert.Equal(OrderMap.Bake(p).Rgb.ToArray(), after);
                for (var i = 0; i < after.Length; i++)
                {
                    if (before[i] == after[i]) continue;
                    var (x, y) = (i / 3 % OrderMap.Width, i / 3 / OrderMap.Width);
                    Assert.Contains(dirty, r => r.Contains(x, y));
                }
            }
        }, iter: 15);
    }

    /// <summary>Sequences beyond 22 bits: dense ranks in sequence order, and an override change rebakes the whole map.</summary>
    [Fact]
    public void Dense_ranks_keep_sequence_order()
    {
        var p = NewProject(2, bezierStrips: 1, widthPx: 1200, heightPx: 900);
        p = p with { Overrides = p.Overrides with { NextSequence = OrderTexel.MaxRank + 10L } };
        var pairs = new[]
        {
            new StripPair(Strip(p, 0, 1), Strip(p, 1, 2)),
            new StripPair(Strip(p, 0, -4), Bez(p, 0)),
            new StripPair(Strip(p, 0, 3), Strip(p, 1, -1)),
        };
        foreach (var pair in pairs) p = ProjectEdits.FlipCrossing(p, pair);
        p = ProjectEdits.FlipCrossing(p, pairs[0], WeaveOrder.Relation(p, pairs[0]).Top); // pairs[0] becomes the newest
        Assert.True(p.Validate().Count == 0);

        var map = OrderMap.Bake(p);
        Assert.True(map.DenseRanks);
        int RankAt(StripPair pair) => map.TexelFor(pair) is { } t ? map.Read(t.X, t.Y).Rank : -1;
        Assert.Equal(new[] { 1, 2, 3 }, new[] { pairs[1], pairs[2], pairs[0] }.Select(RankAt));

        var q = ProjectEdits.FlipCrossing(p, pairs[1]);
        Assert.Equal(new TexelRect(0, 0, OrderMap.Width, OrderMap.Height), Assert.Single(map.Update(q)));
        Assert.Equal(OrderMap.Bake(q).Rgb.ToArray(), map.Rgb.ToArray());
        Assert.Equal(new[] { 1, 2, 3 }, new[] { pairs[2], pairs[0], pairs[1] }.Select(RankAt));
    }
}
