using CsCheck;
using PhotoWeaving.Core.Geometry;
using PhotoWeaving.Core.Model;
using PhotoWeaving.Core.Tests.Geometry;
using PhotoWeaving.Core.Tests.Model;
using PhotoWeaving.Core.Weave;
using static PhotoWeaving.Core.Tests.Weave.WeaveTestData;

namespace PhotoWeaving.Core.Tests.Weave;

/// <summary>Crossing under a point and the two highest visible strips; alpha from a stub.</summary>
public class CrossingQueryTests
{
    private sealed class StubAlpha(Func<StripRef, double> alpha) : IStripAlphaProbe
    {
        public int Calls { get; private set; }
        public double AlphaAt(StackLayer layer, double x, double y)
        {
            Calls++;
            return alpha(layer.Strip);
        }
    }

    private static int Pos(IReadOnlyList<StackLayer> stack, StripRef s) => stack.Select(l => l.Strip).ToList().IndexOf(s);

    [Fact]
    public void Click_where_two_strips_meet_flips_them()
    {
        var p = NewProject(2, widthPx: 1000, heightPx: 1000);
        var scene = WeaveScene.Create(p);
        var pick = CrossingQuery.CrossingAt(scene, 510, 500)!;
        Assert.Equal(Strip(p, 0, 0), pick.Top.Strip); // plain: first set on top at strip 0 × 0
        Assert.Equal(Strip(p, 1, 0), pick.Below.Strip);
        Assert.True(pick.CanOverride);

        var flipped = WeaveScene.Create(pick.Flip(p)!).StackAt(510, 500);
        Assert.Equal(Strip(p, 1, 0), flipped[^1].Strip);
    }

    [Fact]
    public void Transparent_top_strip_is_skipped_and_the_two_highest_visible_flip()
    {
        var p = NewProject(3, widthPx: 1000, heightPx: 1000); // angles 0, 90, 45: all three strips 0 cover the centre
        var scene = WeaveScene.Create(p);
        var stack = scene.StackAt(500, 500);
        Assert.Equal(3, stack.Count);
        var hidden = stack[^1].Strip;
        var probe = new StubAlpha(s => s == hidden ? 0 : 0.4);

        var pick = CrossingQuery.PickAt(scene, 500, 500, probe)!;
        Assert.Equal(stack[^2].Strip, pick.Top.Strip);
        Assert.Equal(stack[^3].Strip, pick.Below.Strip);

        var after = WeaveScene.Create(pick.Flip(p)!).StackAt(500, 500);
        Assert.True(Pos(after, pick.Below.Strip) > Pos(after, pick.Top.Strip));
    }

    [Fact]
    public void Fewer_than_two_visible_strips_give_no_crossing()
    {
        var p = NewProject(2, widthPx: 1000, heightPx: 1000);
        p = ProjectEdits.SetStripSetGap(p, p.StripSets[1].Id, new GapSettings(true, new RelLength(0.05))); // pitch 100 px
        var scene = WeaveScene.Create(p);
        Assert.Single(scene.StackAt(550, 500));
        Assert.Null(CrossingQuery.CrossingAt(scene, 550, 500));                     // gap of the second set
        var onlyFirst = new StubAlpha(s => s.Set == p.StripSets[0].Id ? 1 : 0);
        Assert.Null(CrossingQuery.PickAt(scene, 510, 500, onlyFirst));            // the other one transparent
        Assert.Null(CrossingQuery.PickAt(scene, 510, 500, new StubAlpha(_ => 0)));
    }

    [Fact]
    public void Two_single_strips_on_top_take_no_override()
    {
        var p = NewProject(1, bezierStrips: 2, widthPx: 1000, heightPx: 1000); // both on the default path through the centre
        var scene = WeaveScene.Create(p);
        Assert.Equal(3, scene.StackAt(500, 500).Count);
        var pick = CrossingQuery.PickAt(scene, 500, 500, new StubAlpha(s => s.Set.IsBezierStrips ? 1 : 0))!;
        Assert.Equal(Bez(p, 1), pick.Top.Strip); // list order: later on top
        Assert.Equal(Bez(p, 0), pick.Below.Strip);
        Assert.False(pick.CanOverride);
        Assert.Null(pick.Flip(p));
    }

    [Fact]
    public void Brush_disk_gives_the_pairs_of_the_active_set_under_it_once_each()
    {
        var p = NewProject(2, widthPx: 1000, heightPx: 1000);
        var scene = WeaveScene.Create(p);
        Assert.Equal([new StripPair(Strip(p, 0, 0), Strip(p, 1, 0))], CrossingQuery.PairsInDisk(scene, 510, 500, 0, 1, p.StripSets[0].Id));

        var a = p.StripSets[0].Id;
        var pairs = CrossingQuery.PairsInDisk(scene, 510, 500, 60, 4, a);
        Assert.True(pairs.Count >= 9, $"{pairs.Count} pairs");
        Assert.Equal(pairs.Count, pairs.Distinct().Count());
        Assert.All(pairs, q => Assert.True(q.Involves(a) && q.Involves(p.StripSets[1].Id)));
        Assert.Equal(pairs.ToHashSet(), CrossingQuery.PairsInDisk(scene, 510, 500, 60, 4, p.StripSets[1].Id).ToHashSet());
        Assert.Empty(CrossingQuery.PairsInDisk(scene, 510, 500, 60, 4, StripSetId.BezierStrips));

        var down = ProjectEdits.BrushOverrides(p, pairs, a, BrushMode.Down);
        Assert.Equal(pairs.Count, down.Overrides.Entries.Count);
        Assert.Equal(p.StripSets[1].Id, WeaveScene.Create(down).StackAt(510, 500)[^1].Strip.Set);
        Assert.Throws<ArgumentOutOfRangeException>(() => CrossingQuery.PairsInDisk(scene, 0, 0, 5, 0, a));
    }

    [Fact]
    public void Brush_disk_skips_pairs_of_two_single_Bezier_strips()
    {
        var p = NewProject(1, bezierStrips: 2, widthPx: 1000, heightPx: 1000);
        var scene = WeaveScene.Create(p);
        var bez = CrossingQuery.PairsInDisk(scene, 500, 500, 8, 2, StripSetId.BezierStrips);
        Assert.Contains(new StripPair(Bez(p, 0), Strip(p, 0, 0)), bez);
        Assert.Contains(new StripPair(Bez(p, 1), Strip(p, 0, 0)), bez);
        Assert.DoesNotContain(new StripPair(Bez(p, 0), Bez(p, 1)), bez);
        Assert.All(bez, q => Assert.True(q.Involves(p.StripSets[0].Id)));
    }

    private static readonly Gen<Project> SceneProject =
        Gen.Select(Gen.Int[2, 4], Gen.Int[0, 3], ModelGen.AnyPath.Array[3], Gen.Enum<WeavePattern>().Array[3], (sets, bez, paths, patterns) =>
        {
            var p = NewProject(sets, bez, 600, 400);
            for (var k = 0; k < bez; k++) p = ProjectEdits.SetBezierStripPath(p, p.BezierStrips[k].Id, paths[k]);
            for (var k = 0; k < sets; k++) p = ProjectEdits.SetStripSetWidth(p, p.StripSets[k].Id, new RelLength(0.08));
            p = ProjectEdits.SetStripSetGap(p, p.StripSets[0].Id, new GapSettings(true, new RelLength(0.05)));
            for (var k = 1; k < sets; k++) p = ProjectEdits.SetPairPattern(p, new SetPair(p.StripSets[0].Id, p.StripSets[k].Id), patterns[k - 1]);
            return p;
        });

    /// <summary>
    /// The pick is the two highest strips of the geometric stack that the probe reports visible; flipping it puts the
    /// lower one above, so the strip shown on top at the point changes (the click changes the image).
    /// </summary>
    [Fact]
    public void Pick_is_the_two_highest_visible_and_its_flip_changes_the_top_visible_strip()
    {
        Gen.Select(SceneProject, Gen.Int[0, 1 << 10], GeoGen.PointIn(new PixelFrame(600, 400)).Array[40]).Sample((p, mask, points) =>
        {
            var probe = new StubAlpha(s => (mask >> Math.Abs(s.Number * 3 + s.Set.Value) % 10 & 1) == 0 ? 1 : 0);
            var scene = WeaveScene.Create(p);
            foreach (var (x, y) in points)
            {
                var visible = scene.StackAt(x, y).Where(l => probe.AlphaAt(l, x, y) > 0).ToList();
                var pick = CrossingQuery.PickAt(scene, x, y, probe);
                if (visible.Count < 2)
                {
                    Assert.Null(pick);
                    continue;
                }
                Assert.NotNull(pick);
                Assert.Equal(visible[^1].Strip, pick.Top.Strip);
                Assert.Equal(visible[^2].Strip, pick.Below.Strip);
                if (!pick.CanOverride) continue;

                var after = WeaveScene.Create(pick.Flip(p)!).StackAt(x, y);
                Assert.True(Pos(after, pick.Below.Strip) > Pos(after, pick.Top.Strip));
                Assert.NotEqual(pick.Top.Strip, after.Last(l => probe.AlphaAt(l, x, y) > 0).Strip);
            }
        }, iter: 60);
    }
}
