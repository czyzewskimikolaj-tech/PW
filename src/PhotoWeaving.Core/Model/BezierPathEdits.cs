using PhotoWeaving.Core.Collections;

namespace PhotoWeaving.Core.Model;

/// <summary>
/// Editing operations on a <see cref="BezierPath"/> for the canvas Curve tool. Node k is point 3k; its handles are
/// points 3k − 1 (towards the previous node) and 3k + 1 (towards the next one). Every operation returns a new path and
/// keeps it well formed; whether a guide may take the result (no turning back) is checked by the caller with
/// <see cref="BezierGuideGeometry.IsValid"/>.
/// </summary>
public static class BezierPathEdits
{
    /// <summary>A path keeps at least one segment.</summary>
    public const int MinNodes = 2;

    public static int NodeCount(BezierPath path) => path.SegmentCount + 1;

    public static bool IsNode(int pointIndex) => pointIndex % 3 == 0;

    /// <summary>Node that owns point <paramref name="pointIndex"/> (a node owns itself and its two handles).</summary>
    public static int NodeOf(int pointIndex) => (pointIndex + 1) / 3;

    /// <summary>Moves one point (a node alone or a handle) to <paramref name="to"/>.</summary>
    public static BezierPath MovePoint(BezierPath path, int pointIndex, RelPoint to)
    {
        CheckPoint(path, pointIndex);
        if (!to.IsFinite) throw new ArgumentException("Point must be finite.", nameof(to));
        return new BezierPath(path.Points.SetItem(pointIndex, to));
    }

    /// <summary>Moves node <paramref name="node"/> to <paramref name="to"/> and its handles by the same vector, so the
    /// tangents at the node keep their direction and length.</summary>
    public static BezierPath MoveNode(BezierPath path, int node, RelPoint to)
    {
        CheckNode(path, node);
        if (!to.IsFinite) throw new ArgumentException("Point must be finite.", nameof(to));
        var points = path.Points;
        var at = points[3 * node];
        double dx = to.X - at.X, dy = to.Y - at.Y;
        for (var i = Math.Max(0, 3 * node - 1); i <= Math.Min(points.Count - 1, 3 * node + 1); i++)
            points = points.SetItem(i, i == 3 * node ? to : new RelPoint(points[i].X + dx, points[i].Y + dy));
        return new BezierPath(points);
    }

    /// <summary>Point of segment <paramref name="segment"/> at parameter <paramref name="t"/> ∈ [0, 1].</summary>
    public static RelPoint PointAt(BezierPath path, int segment, double t)
    {
        CheckSegment(path, segment);
        var (p0, c1, c2, p1) = Segment(path, segment);
        var u = 1 - t;
        double b0 = u * u * u, b1 = 3 * u * u * t, b2 = 3 * u * t * t, b3 = t * t * t;
        return new RelPoint(b0 * p0.X + b1 * c1.X + b2 * c2.X + b3 * p1.X, b0 * p0.Y + b1 * c1.Y + b2 * c2.Y + b3 * p1.Y);
    }

    /// <summary>
    /// Inserts a node at parameter <paramref name="t"/> ∈ (0, 1) of segment <paramref name="segment"/> (de Casteljau split):
    /// the curve keeps its shape, the new node is node <paramref name="segment"/> + 1.
    /// </summary>
    public static BezierPath SplitSegment(BezierPath path, int segment, double t)
    {
        CheckSegment(path, segment);
        if (!(t > 0 && t < 1)) throw new ArgumentOutOfRangeException(nameof(t), "t must lie strictly inside (0, 1).");
        var (p0, c1, c2, p1) = Segment(path, segment);
        var a = Lerp(p0, c1, t);
        var b = Lerp(c1, c2, t);
        var c = Lerp(c2, p1, t);
        var d = Lerp(a, b, t);
        var e = Lerp(b, c, t);
        var m = Lerp(d, e, t);
        var i = 3 * segment;
        var points = path.Points.AsImmutableArray();
        var result = points.Take(i + 1).Concat([a, d, m, e, c]).Concat(points.Skip(i + 3));
        return new BezierPath(ValueList<RelPoint>.From(result));
    }

    public static bool CanRemoveNode(BezierPath path) => NodeCount(path) > MinNodes;

    /// <summary>
    /// Removes node <paramref name="node"/>. An inner node joins its two segments into one that keeps the outer handles
    /// (the handle after the previous node and the one before the next node); an end node drops its segment.
    /// </summary>
    public static BezierPath RemoveNode(BezierPath path, int node)
    {
        CheckNode(path, node);
        if (!CanRemoveNode(path)) throw new InvalidOperationException($"A path keeps at least {MinNodes} nodes.");
        var last = NodeCount(path) - 1;
        var first = node == 0 ? 0 : node == last ? 3 * node - 2 : 3 * node - 1;
        var points = path.Points;
        for (var k = 0; k < 3; k++) points = points.RemoveAt(first);
        return new BezierPath(points);
    }

    /// <summary>
    /// Path through <paramref name="nodes"/> (at least <see cref="MinNodes"/>) as drawn with a pen tool: the handle after
    /// node i is node i + <paramref name="handles"/>[i] and the one before it node i − handles[i]; a zero handle gives a
    /// straight start (1/3 of the chord) instead.
    /// </summary>
    public static BezierPath FromNodes(IReadOnlyList<RelPoint> nodes, IReadOnlyList<RelPoint> handles)
    {
        ArgumentNullException.ThrowIfNull(nodes);
        ArgumentNullException.ThrowIfNull(handles);
        if (nodes.Count < MinNodes) throw new ArgumentException($"A path needs at least {MinNodes} nodes.", nameof(nodes));
        if (handles.Count != nodes.Count) throw new ArgumentException("One handle per node.", nameof(handles));
        var points = new List<RelPoint>(3 * nodes.Count - 2) { nodes[0] };
        for (var i = 0; i + 1 < nodes.Count; i++)
        {
            RelPoint a = nodes[i], b = nodes[i + 1], third = new((b.X - a.X) / 3, (b.Y - a.Y) / 3);
            var ha = IsZero(handles[i]) ? third : handles[i];
            var hb = IsZero(handles[i + 1]) ? third : handles[i + 1];
            points.Add(new RelPoint(a.X + ha.X, a.Y + ha.Y));
            points.Add(new RelPoint(b.X - hb.X, b.Y - hb.Y));
            points.Add(b);
        }
        var path = new BezierPath(ValueList<RelPoint>.From(points));
        if (!path.IsWellFormed) throw new ArgumentException("Points must be finite.", nameof(nodes));
        return path;
    }

    /// <summary>
    /// Adds node <paramref name="to"/> after the last node (<paramref name="atEnd"/>) or before the first one with a
    /// straight new segment (handles at 1/3 of the chord). The new node is the last one, or node 0.
    /// </summary>
    public static BezierPath AppendNode(BezierPath path, bool atEnd, RelPoint to)
    {
        CheckNode(path, 0);
        if (!to.IsFinite) throw new ArgumentException("Point must be finite.", nameof(to));
        var points = path.Points;
        var end = atEnd ? points[points.Count - 1] : points[0];
        var near = Lerp(end, to, 1.0 / 3);
        var far = Lerp(end, to, 2.0 / 3);
        return new BezierPath(atEnd
            ? points.Add(near).Add(far).Add(to)
            : points.Insert(0, near).Insert(0, far).Insert(0, to));
    }

    /// <summary>
    /// Pulls the handles of <paramref name="node"/> like a pen-tool drag: the handle in the drawing direction (after the
    /// node when <paramref name="forward"/>, else before it) goes to <paramref name="toward"/> and the other one mirrors
    /// it through the node. Handles an end node does not have are skipped; <paramref name="toward"/> at the node leaves
    /// the path unchanged.
    /// </summary>
    public static BezierPath PullHandles(BezierPath path, int node, RelPoint toward, bool forward)
    {
        CheckNode(path, node);
        if (!toward.IsFinite) throw new ArgumentException("Point must be finite.", nameof(toward));
        var at = path.Points[3 * node];
        if (toward == at) return path;
        var mirror = new RelPoint(2 * at.X - toward.X, 2 * at.Y - toward.Y);
        var points = path.Points;
        int after = 3 * node + 1, before = 3 * node - 1;
        if (after < points.Count) points = points.SetItem(after, forward ? toward : mirror);
        if (before >= 0) points = points.SetItem(before, forward ? mirror : toward);
        return new BezierPath(points);
    }

    private static bool IsZero(RelPoint v) => v.X == 0 && v.Y == 0;

    private static (RelPoint P0, RelPoint C1, RelPoint C2, RelPoint P1) Segment(BezierPath path, int segment)
    {
        var i = 3 * segment;
        return (path.Points[i], path.Points[i + 1], path.Points[i + 2], path.Points[i + 3]);
    }

    private static RelPoint Lerp(RelPoint a, RelPoint b, double t) => new(a.X + (b.X - a.X) * t, a.Y + (b.Y - a.Y) * t);

    private static void CheckPoint(BezierPath path, int pointIndex)
    {
        ArgumentNullException.ThrowIfNull(path);
        if (path.SegmentCount == 0) throw new ArgumentException("Path is not well formed.", nameof(path));
        if (pointIndex < 0 || pointIndex >= path.Points.Count) throw new ArgumentOutOfRangeException(nameof(pointIndex));
    }

    private static void CheckNode(BezierPath path, int node)
    {
        ArgumentNullException.ThrowIfNull(path);
        if (path.SegmentCount == 0) throw new ArgumentException("Path is not well formed.", nameof(path));
        if (node < 0 || node >= NodeCount(path)) throw new ArgumentOutOfRangeException(nameof(node));
    }

    private static void CheckSegment(BezierPath path, int segment)
    {
        ArgumentNullException.ThrowIfNull(path);
        if (segment < 0 || segment >= path.SegmentCount) throw new ArgumentOutOfRangeException(nameof(segment));
    }
}
