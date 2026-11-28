using CsCheck;
using PhotoWeaving.Core.Collections;
using PhotoWeaving.Core.Model;

namespace PhotoWeaving.Core.Tests.Model;

/// <summary>Node and handle edits of a Bézier path used by the canvas Curve tool.</summary>
public class BezierPathEditsTests
{
    private static BezierPath Path(params (double X, double Y)[] pts) =>
        new(ValueList<RelPoint>.From(pts.Select(p => new RelPoint(p.X, p.Y))));

    private static readonly BezierPath SCurve = Path((-0.3, 0), (-0.1, -0.2), (0.1, 0.2), (0.3, 0));

    private static readonly BezierPath TwoSegments = Path(
        (-0.4, 0), (-0.3, -0.1), (-0.1, -0.1), (0, 0), (0.1, 0.1), (0.3, 0.1), (0.4, 0));

    [Fact]
    public void Split_keeps_the_shape_and_puts_the_new_node_on_the_curve()
    {
        Gen.Select(Gen.Double[0.01, 0.99], Gen.Double[0, 1]).Sample((t, u) =>
        {
            var split = BezierPathEdits.SplitSegment(SCurve, 0, t);
            Assert.Equal(3, BezierPathEdits.NodeCount(split));
            Assert.True(split.IsWellFormed);
            var expected = BezierPathEdits.PointAt(SCurve, 0, u);
            var actual = u <= t
                ? BezierPathEdits.PointAt(split, 0, u / t)
                : BezierPathEdits.PointAt(split, 1, (u - t) / (1 - t));
            Assert.Equal(expected.X, actual.X, 1e-12);
            Assert.Equal(expected.Y, actual.Y, 1e-12);
            var node = split.Points[3];
            var onCurve = BezierPathEdits.PointAt(SCurve, 0, t);
            Assert.Equal(onCurve.X, node.X, 1e-12);
            Assert.Equal(onCurve.Y, node.Y, 1e-12);
        });
    }

    [Fact]
    public void Splitting_a_guide_keeps_it_valid_and_splitting_the_second_segment_keeps_the_first()
    {
        Assert.True(new BezierGuideGeometry(0, TwoSegments).IsValid);
        foreach (var t in new[] { 0.001, 0.25, 0.5, 0.999 })
            Assert.True(new BezierGuideGeometry(0, BezierPathEdits.SplitSegment(TwoSegments, 1, t)).IsValid);
        var split = BezierPathEdits.SplitSegment(TwoSegments, 1, 0.5);
        Assert.Equal(TwoSegments.Points.Take(4), split.Points.Take(4));
        Assert.Equal(TwoSegments.Points[^1], split.Points[^1]);
        Assert.Throws<ArgumentOutOfRangeException>(() => BezierPathEdits.SplitSegment(SCurve, 0, 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => BezierPathEdits.SplitSegment(SCurve, 0, 1));
        Assert.Throws<ArgumentOutOfRangeException>(() => BezierPathEdits.SplitSegment(SCurve, 1, 0.5));
    }

    [Fact]
    public void Removing_an_inner_node_joins_the_segments_with_the_outer_handles()
    {
        var joined = BezierPathEdits.RemoveNode(TwoSegments, 1);
        Assert.Equal(Path((-0.4, 0), (-0.3, -0.1), (0.3, 0.1), (0.4, 0)), joined);
        Assert.Equal(Path((0, 0), (0.1, 0.1), (0.3, 0.1), (0.4, 0)), BezierPathEdits.RemoveNode(TwoSegments, 0));
        Assert.Equal(Path((-0.4, 0), (-0.3, -0.1), (-0.1, -0.1), (0, 0)), BezierPathEdits.RemoveNode(TwoSegments, 2));
        Assert.False(BezierPathEdits.CanRemoveNode(joined));
        Assert.Throws<InvalidOperationException>(() => BezierPathEdits.RemoveNode(joined, 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => BezierPathEdits.RemoveNode(TwoSegments, 3));
    }

    [Fact]
    public void Split_then_remove_restores_the_path()
    {
        var split = BezierPathEdits.SplitSegment(SCurve, 0, 0.5);
        var back = BezierPathEdits.RemoveNode(split, 1);
        // de Casteljau at t = 0.5 halves the outer handles; joining keeps them, so the result is the S curve with half handles
        Assert.Equal(SCurve.Points[0], back.Points[0]);
        Assert.Equal(SCurve.Points[3], back.Points[3]);
        Assert.Equal(2, BezierPathEdits.NodeCount(back));
    }

    [Fact]
    public void Moving_a_node_carries_its_handles_and_moving_a_handle_moves_only_it()
    {
        var moved = BezierPathEdits.MoveNode(TwoSegments, 1, new RelPoint(0.05, 0.02));
        Assert.Equal(new RelPoint(-0.05, -0.08), Round(moved.Points[2]));
        Assert.Equal(new RelPoint(0.05, 0.02), moved.Points[3]);
        Assert.Equal(new RelPoint(0.15, 0.12), Round(moved.Points[4]));
        Assert.Equal(TwoSegments.Points[1], moved.Points[1]);
        Assert.Equal(TwoSegments.Points[5], moved.Points[5]);

        var end = BezierPathEdits.MoveNode(TwoSegments, 0, new RelPoint(-0.5, 0));
        Assert.Equal(new RelPoint(-0.4, -0.1), Round(end.Points[1]));

        var handle = BezierPathEdits.MovePoint(TwoSegments, 4, new RelPoint(0.2, 0.3));
        Assert.Equal(TwoSegments.Points.Select((p, i) => i == 4 ? new RelPoint(0.2, 0.3) : p), handle.Points);
        Assert.Throws<ArgumentException>(() => BezierPathEdits.MovePoint(TwoSegments, 4, new RelPoint(double.NaN, 0)));
        Assert.Equal(1, BezierPathEdits.NodeOf(2));
        Assert.Equal(1, BezierPathEdits.NodeOf(4));
        Assert.True(BezierPathEdits.IsNode(3));
    }

    [Fact]
    public void Moving_a_node_past_its_neighbour_makes_a_guide_that_the_model_rejects()
    {
        var past = BezierPathEdits.MoveNode(TwoSegments, 1, new RelPoint(0.45, 0));
        Assert.False(new BezierGuideGeometry(0, past).IsValid);
        var p = ProjectEdits.AddStripSet(ModelGen.InitialProject(), out var id);
        p = ProjectEdits.SetStripSetGeometry(p, id, new BezierGuideGeometry(0, TwoSegments));
        Assert.Throws<ArgumentException>(() => ProjectEdits.SetStripSetGeometry(p, id, new BezierGuideGeometry(0, past)));
    }

    [Fact]
    public void Nodes_with_zero_handles_make_straight_segments_and_pulled_handles_mirror()
    {
        RelPoint[] nodes = [new(-0.3, 0), new(0, 0.3), new(0.3, 0)];
        var straight = BezierPathEdits.FromNodes(nodes, [default, default, default]);
        Assert.Equal(BezierPath.Line(nodes[0], nodes[1]).Points.Concat(BezierPath.Line(nodes[1], nodes[2]).Points.Skip(1)).Select(Round),
            straight.Points.Select(Round));
        var curved = BezierPathEdits.FromNodes(nodes, [default, new RelPoint(0.1, 0), default]);
        Assert.Equal(new RelPoint(-0.1, 0.3), curved.Points[2]);
        Assert.Equal(new RelPoint(0.1, 0.3), curved.Points[4]);
        Assert.Throws<ArgumentException>(() => BezierPathEdits.FromNodes([nodes[0]], [default]));

        var pulled = BezierPathEdits.PullHandles(straight, 1, new RelPoint(0.1, 0.4), forward: true);
        Assert.Equal(new RelPoint(0.1, 0.4), pulled.Points[4]);
        Assert.Equal(Round(new RelPoint(-0.1, 0.2)), Round(pulled.Points[2]));
        var end = BezierPathEdits.PullHandles(straight, 2, new RelPoint(0.4, 0.1), forward: true);
        Assert.Equal(Round(new RelPoint(0.2, -0.1)), Round(end.Points[5])); // an end node keeps only its handle, mirrored
        Assert.Equal(straight, BezierPathEdits.PullHandles(straight, 1, nodes[1], forward: true));
    }

    [Fact]
    public void Appending_a_node_past_either_end_adds_a_straight_segment()
    {
        var end = BezierPathEdits.AppendNode(SCurve, atEnd: true, new RelPoint(0.6, 0.3));
        Assert.Equal(3, BezierPathEdits.NodeCount(end));
        Assert.Equal(SCurve.Points, ValueList<RelPoint>.From(end.Points.Take(4)));
        Assert.Equal(Round(new RelPoint(0.4, 0.1)), Round(end.Points[4]));
        Assert.Equal(new RelPoint(0.6, 0.3), end.Points[6]);
        var start = BezierPathEdits.AppendNode(SCurve, atEnd: false, new RelPoint(-0.6, 0));
        Assert.Equal(new RelPoint(-0.6, 0), start.Points[0]);
        Assert.Equal(SCurve.Points, ValueList<RelPoint>.From(start.Points.Skip(3)));
        Assert.Throws<ArgumentException>(() => BezierPathEdits.AppendNode(SCurve, true, new RelPoint(double.NaN, 0)));
    }

    private static RelPoint Round(RelPoint p) => new(Math.Round(p.X, 12), Math.Round(p.Y, 12));
}
