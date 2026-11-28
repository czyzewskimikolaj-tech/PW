using PhotoWeaving.Core.Collections;
using PhotoWeaving.Core.Model;
using PhotoWeaving.Core.Weave;
using static PhotoWeaving.Core.Tests.Weave.WeaveTestData;

namespace PhotoWeaving.Core.Tests.Weave;

/// <summary>Covering strips and stacks from geometry.</summary>
public class WeaveSceneTests
{
    [Fact]
    public void Gap_does_not_cover_and_two_sets_stack_by_pattern()
    {
        var p = NewProject(2, widthPx: 1000, heightPx: 1000);
        p = ProjectEdits.SetStripSetGap(p, p.StripSets[0].Id, new GapSettings(true, new RelLength(0.05))); // pitch 100 px
        var scene = WeaveScene.Create(p);
        Assert.DoesNotContain(scene.CoveringAt(510, 560), l => l.Strip.Set == p.StripSets[0].Id);
        var stack = scene.StackAt(510, 500); // strip 0 of both sets: plain, first set on top
        Assert.Equal(new[] { Strip(p, 1, 0), Strip(p, 0, 0) }, stack.Select(l => l.Strip));
        Assert.All(stack, l => Assert.True(l.SignedDistancePx > 0));

        var flipped = WeaveScene.Create(ProjectEdits.FlipCrossing(p, new StripPair(Strip(p, 0, 0), Strip(p, 1, 0)), Strip(p, 0, 0)));
        Assert.Equal(new[] { Strip(p, 0, 0), Strip(p, 1, 0) }, flipped.StackAt(510, 500).Select(l => l.Strip));
    }

    [Fact]
    public void Self_crossing_strip_is_one_layer_with_the_later_pass_on_top()
    {
        var p = NewProject(1, bezierStrips: 1, widthPx: 1000, heightPx: 1000);
        RelPoint[] pts =
        [
            new(-0.3, 0), new(-0.1, 0), new(0.1, 0), new(0.3, 0),   // horizontal through the centre
            new(0.3, -0.2), new(0.2, -0.3), new(0, -0.3),            // turn back
            new(0, -0.1), new(0, 0.1), new(0, 0.3),                  // vertical through the centre
        ];
        p = ProjectEdits.SetBezierStripPath(p, p.BezierStrips[0].Id, new BezierPath(ValueList<RelPoint>.From(pts)));
        p = ProjectEdits.SetStripSetGap(p, p.StripSets[0].Id, new GapSettings(true, new RelLength(0.2)));
        var scene = WeaveScene.Create(p);

        var centre = scene.StackAt(503, 498);
        var layer = Assert.Single(centre, l => l.Strip.Set.IsBezierStrips);
        Assert.Equal(2, layer.Laps.Count);
        Assert.True(layer.Laps[1].FirstSegment > layer.Laps[0].LastSegment);
        Assert.Equal(layer.SignedDistancePx, layer.Laps.Max(l => l.SignedDistancePx), 9);

        var horizontalOnly = Assert.Single(scene.StackAt(650, 502), l => l.Strip.Set.IsBezierStrips);
        Assert.Single(horizontalOnly.Laps);
        Assert.Equal(0, horizontalOnly.Laps[0].FirstSegment);
        Assert.DoesNotContain(scene.CoveringAt(650, 520), l => l.Strip.Set.IsBezierStrips); // half width 10 px
    }

    [Fact]
    public void Single_strips_over_a_set_follow_pattern_and_list()
    {
        var p = NewProject(1, bezierStrips: 2, widthPx: 1000, heightPx: 1000); // both default strips: horizontal through the centre
        var scene = WeaveScene.Create(p);
        var stack = scene.StackAt(500, 500).Select(l => l.Strip).ToList();
        // plain: B1 (id 1) + strip 0 odd → set on top of B1; B2 (id 2) even → B2 on top of the set; list: B2 over B1
        Assert.Equal(new[] { Bez(p, 0), Strip(p, 0, 0), Bez(p, 1) }, stack);
    }
}
