using PhotoWeaving.Core.Model;

namespace PhotoWeaving.Core.Geometry;

/// <summary>Converts cubic Bézier paths to polylines in frame pixels.</summary>
public static class BezierFlattener
{
    /// <summary>Default maximum distance between the curve and its polyline, in frame pixels.</summary>
    public const double DefaultTolerancePx = 0.05;

    private const int MaxDepth = 24;

    /// <summary>
    /// Polyline in canvas pixel coordinates. Each segment is split until both inner control points lie within
    /// <paramref name="tolerancePx"/> of the chord; the curve stays inside the control hull, so it is within tolerance of the polyline.
    /// </summary>
    public static IReadOnlyList<(double X, double Y)> Flatten(BezierPath path, PixelFrame frame, double tolerancePx = DefaultTolerancePx)
    {
        if (!path.IsWellFormed) throw new ArgumentException("Path needs 3n + 1 finite points, n >= 1.", nameof(path));
        var pts = path.Points.Select(frame.ToPixels).ToArray();
        var result = new List<(double X, double Y)> { pts[0] };
        for (var s = 0; s < path.SegmentCount; s++)
            Subdivide(pts[3 * s], pts[3 * s + 1], pts[3 * s + 2], pts[3 * s + 3], tolerancePx, 0, result);
        return result;
    }

    private static void Subdivide((double X, double Y) p0, (double X, double Y) p1, (double X, double Y) p2, (double X, double Y) p3,
        double tol, int depth, List<(double X, double Y)> output)
    {
        if (depth >= MaxDepth || Math.Max(Geom.PointSegmentDistance(p1, p0, p3), Geom.PointSegmentDistance(p2, p0, p3)) <= tol)
        {
            output.Add(p3);
            return;
        }
        var p01 = Geom.Mid(p0, p1);
        var p12 = Geom.Mid(p1, p2);
        var p23 = Geom.Mid(p2, p3);
        var p012 = Geom.Mid(p01, p12);
        var p123 = Geom.Mid(p12, p23);
        var m = Geom.Mid(p012, p123);
        Subdivide(p0, p01, p012, m, tol, depth + 1, output);
        Subdivide(m, p123, p23, p3, tol, depth + 1, output);
    }
}

/// <summary>A single Bézier strip as a polyline in frame pixels.</summary>
/// <param name="ListIndex">Position in the project's stacking list (0 = bottom).</param>
/// <param name="ReachPx">Half width plus the shadow limit (half the strip width), i.e. the full width.</param>
public sealed record BezierStripShape(BezierStripId Id, int ListIndex, SourceId? SourceId, double HalfWidthPx, double ReachPx,
    IReadOnlyList<(double X, double Y)> Polyline)
{
    /// <summary>A single strip's blur + offset is limited to half its width.</summary>
    public double ShadowLimitPx => HalfWidthPx;
}

/// <summary>Single Bézier strip near a point: signed distance from its edge, positive inside.</summary>
public readonly record struct BezierStripHit(BezierStripId Id, int ListIndex, double SignedDistancePx);

/// <summary>
/// Spatial index of single Bézier strips: a bounding-volume hierarchy over polyline segments, each box inflated by its
/// strip's reach (half width + shadow limit). Queries return exactly what a full scan of all segments returns.
/// </summary>
public sealed class BezierStripIndex
{
    private const int LeafSize = 4;

    private readonly Segment[] _segments;
    private readonly Node[] _nodes;

    public PixelFrame Frame { get; }
    public IReadOnlyList<BezierStripShape> Strips { get; }
    public int SegmentCount => _segments.Length;

    private BezierStripIndex(PixelFrame frame, IReadOnlyList<BezierStripShape> strips, Segment[] segments, Node[] nodes)
    {
        Frame = frame;
        Strips = strips;
        _segments = segments;
        _nodes = nodes;
    }

    public static BezierStripIndex Build(IReadOnlyList<BezierStrip> strips, PixelFrame frame, double tolerancePx = BezierFlattener.DefaultTolerancePx)
    {
        var shapes = new List<BezierStripShape>(strips.Count);
        var segments = new List<Segment>();
        for (var i = 0; i < strips.Count; i++)
        {
            var s = strips[i];
            var half = frame.ToPixels(s.Width) / 2;
            var shape = new BezierStripShape(s.Id, i, s.SourceId, half, 2 * half, BezierFlattener.Flatten(s.Path, frame, tolerancePx));
            shapes.Add(shape);
            var poly = shape.Polyline;
            for (var k = 0; k + 1 < poly.Count; k++)
                segments.Add(new Segment(i, poly[k], poly[k + 1], Box.Of(poly[k], poly[k + 1]).Inflate(shape.ReachPx)));
        }
        var segs = segments.ToArray();
        var nodes = new List<Node>();
        if (segs.Length > 0) BuildNode(segs, 0, segs.Length, nodes);
        return new BezierStripIndex(frame, shapes, segs, nodes.ToArray());
    }

    public static BezierStripIndex Build(Project project, PixelFrame frame, double tolerancePx = BezierFlattener.DefaultTolerancePx) =>
        Build(project.BezierStrips, frame, tolerancePx);

    /// <summary>
    /// Strips whose reach covers canvas pixel coordinates (x, y), in list order (bottom first), each with the signed distance
    /// from its edge (half width − distance to the polyline).
    /// </summary>
    public IReadOnlyList<BezierStripHit> Query(double x, double y) => Query(x, y, new QueryBuffer());

    /// <summary>
    /// <see cref="Query(double, double)"/> into <paramref name="buffer"/>, without allocating once the buffer has grown:
    /// the returned list is the buffer's and holds until its next query. A buffer serves one thread.
    /// </summary>
    public IReadOnlyList<BezierStripHit> Query(double x, double y, QueryBuffer buffer)
    {
        ArgumentNullException.ThrowIfNull(buffer);
        var best = buffer.Best(Strips.Count);
        if (_nodes.Length > 0)
        {
            var stack = buffer.Nodes;
            stack.Clear();
            stack.Push(0);
            while (stack.Count > 0)
            {
                var n = _nodes[stack.Pop()];
                if (!n.Bounds.Contains(x, y)) continue;
                if (n.Count > 0)
                {
                    for (var i = n.Start; i < n.Start + n.Count; i++)
                        Consider(best, _segments[i], Geom.PointSegmentDistance((x, y), _segments[i].A, _segments[i].B));
                }
                else
                {
                    stack.Push(n.Left);
                    stack.Push(n.Right);
                }
            }
        }
        var hits = buffer.Hits;
        hits.Clear();
        for (var i = 0; i < best.Length; i++)
            if (!double.IsPositiveInfinity(best[i]))
                hits.Add(new BezierStripHit(Strips[i].Id, i, Strips[i].HalfWidthPx - best[i]));
        return hits;
    }

    /// <summary>Reusable state of <see cref="Query(double, double, QueryBuffer)"/> for one thread.</summary>
    public sealed class QueryBuffer
    {
        private double[] _best = [];

        internal Stack<int> Nodes { get; } = new();
        internal List<BezierStripHit> Hits { get; } = new();

        internal double[] Best(int count)
        {
            if (_best.Length != count) _best = new double[count];
            Array.Fill(_best, double.PositiveInfinity);
            return _best;
        }
    }

    /// <summary>Same result as <see cref="Query"/> by scanning every segment; reference for tests.</summary>
    public IReadOnlyList<BezierStripHit> QueryFullScan(double x, double y)
    {
        var best = NewBest();
        foreach (var s in _segments)
            Consider(best, s, Geom.PointSegmentDistance((x, y), s.A, s.B));
        return Hits(best);
    }

    /// <summary>Strips whose reach touches the closed rectangle [x0, x1] × [y0, y1], in list order.</summary>
    public IReadOnlyList<BezierStripId> StripsTouching(double x0, double y0, double x1, double y1)
    {
        var rect = new Box(x0, y0, x1, y1);
        var touched = new bool[Strips.Count];
        if (_nodes.Length > 0)
        {
            var stack = new Stack<int>();
            stack.Push(0);
            while (stack.Count > 0)
            {
                var n = _nodes[stack.Pop()];
                if (!n.Bounds.Intersects(rect)) continue;
                if (n.Count > 0)
                {
                    for (var i = n.Start; i < n.Start + n.Count; i++)
                        if (Touches(_segments[i], rect)) touched[_segments[i].Strip] = true;
                }
                else
                {
                    stack.Push(n.Left);
                    stack.Push(n.Right);
                }
            }
        }
        return Strips.Where((_, i) => touched[i]).Select(s => s.Id).ToList();
    }

    /// <summary>Same result as <see cref="StripsTouching"/> by scanning every segment; reference for tests.</summary>
    public IReadOnlyList<BezierStripId> StripsTouchingFullScan(double x0, double y0, double x1, double y1)
    {
        var rect = new Box(x0, y0, x1, y1);
        var touched = new bool[Strips.Count];
        foreach (var s in _segments)
            if (Touches(s, rect)) touched[s.Strip] = true;
        return Strips.Where((_, i) => touched[i]).Select(s => s.Id).ToList();
    }

    private bool Touches(Segment s, Box rect) => Geom.SegmentBoxDistance(s.A, s.B, rect) <= Strips[s.Strip].ReachPx;

    private double[] NewBest()
    {
        var best = new double[Strips.Count];
        Array.Fill(best, double.PositiveInfinity);
        return best;
    }

    private void Consider(double[] best, Segment s, double distance)
    {
        if (distance <= Strips[s.Strip].ReachPx && distance < best[s.Strip]) best[s.Strip] = distance;
    }

    private List<BezierStripHit> Hits(double[] best)
    {
        var hits = new List<BezierStripHit>();
        for (var i = 0; i < best.Length; i++)
            if (!double.IsPositiveInfinity(best[i]))
                hits.Add(new BezierStripHit(Strips[i].Id, i, Strips[i].HalfWidthPx - best[i]));
        return hits;
    }

    private static int BuildNode(Segment[] segs, int start, int count, List<Node> nodes)
    {
        var bounds = segs[start].Bounds;
        for (var i = start + 1; i < start + count; i++) bounds = bounds.Union(segs[i].Bounds);
        var index = nodes.Count;
        nodes.Add(default);
        if (count <= LeafSize)
        {
            nodes[index] = new Node(bounds, start, count, -1, -1);
            return index;
        }
        var wide = bounds.X1 - bounds.X0 >= bounds.Y1 - bounds.Y0;
        Array.Sort(segs, start, count, Comparer<Segment>.Create((a, b) =>
            (wide ? a.Bounds.CentreX : a.Bounds.CentreY).CompareTo(wide ? b.Bounds.CentreX : b.Bounds.CentreY)));
        var half = count / 2;
        var left = BuildNode(segs, start, half, nodes);
        var right = BuildNode(segs, start + half, count - half, nodes);
        nodes[index] = new Node(bounds, 0, 0, left, right);
        return index;
    }

    private readonly record struct Segment(int Strip, (double X, double Y) A, (double X, double Y) B, Box Bounds);

    private readonly record struct Node(Box Bounds, int Start, int Count, int Left, int Right);
}

/// <summary>Axis-aligned closed box.</summary>
internal readonly record struct Box(double X0, double Y0, double X1, double Y1)
{
    public static Box Of((double X, double Y) a, (double X, double Y) b) =>
        new(Math.Min(a.X, b.X), Math.Min(a.Y, b.Y), Math.Max(a.X, b.X), Math.Max(a.Y, b.Y));

    public Box Inflate(double r) => new(X0 - r, Y0 - r, X1 + r, Y1 + r);
    public Box Union(Box o) => new(Math.Min(X0, o.X0), Math.Min(Y0, o.Y0), Math.Max(X1, o.X1), Math.Max(Y1, o.Y1));
    public bool Contains(double x, double y) => x >= X0 && x <= X1 && y >= Y0 && y <= Y1;
    public bool Intersects(Box o) => X0 <= o.X1 && o.X0 <= X1 && Y0 <= o.Y1 && o.Y0 <= Y1;
    public double CentreX => 0.5 * (X0 + X1);
    public double CentreY => 0.5 * (Y0 + Y1);
}

internal static class Geom
{
    public static (double X, double Y) Mid((double X, double Y) a, (double X, double Y) b) => (0.5 * (a.X + b.X), 0.5 * (a.Y + b.Y));

    public static double PointSegmentDistance((double X, double Y) p, (double X, double Y) a, (double X, double Y) b)
    {
        double ex = b.X - a.X, ey = b.Y - a.Y;
        double len2 = ex * ex + ey * ey;
        var t = len2 > 0 ? Math.Clamp(((p.X - a.X) * ex + (p.Y - a.Y) * ey) / len2, 0, 1) : 0;
        double dx = p.X - (a.X + t * ex), dy = p.Y - (a.Y + t * ey);
        return Math.Sqrt(dx * dx + dy * dy);
    }

    public static double PointBoxDistance((double X, double Y) p, Box r)
    {
        var dx = Math.Max(Math.Max(r.X0 - p.X, 0), p.X - r.X1);
        var dy = Math.Max(Math.Max(r.Y0 - p.Y, 0), p.Y - r.Y1);
        return Math.Sqrt(dx * dx + dy * dy);
    }

    /// <summary>Distance between a segment and a closed box: 0 when they intersect, else the smallest endpoint/corner distance.</summary>
    public static double SegmentBoxDistance((double X, double Y) a, (double X, double Y) b, Box r)
    {
        if (SegmentIntersectsBox(a, b, r)) return 0;
        var d = Math.Min(PointBoxDistance(a, r), PointBoxDistance(b, r));
        d = Math.Min(d, PointSegmentDistance((r.X0, r.Y0), a, b));
        d = Math.Min(d, PointSegmentDistance((r.X1, r.Y0), a, b));
        d = Math.Min(d, PointSegmentDistance((r.X0, r.Y1), a, b));
        return Math.Min(d, PointSegmentDistance((r.X1, r.Y1), a, b));
    }

    /// <summary>Liang–Barsky clip of the segment against the box.</summary>
    private static bool SegmentIntersectsBox((double X, double Y) a, (double X, double Y) b, Box r)
    {
        double t0 = 0, t1 = 1;
        double dx = b.X - a.X, dy = b.Y - a.Y;
        return Clip(-dx, a.X - r.X0) && Clip(dx, r.X1 - a.X) && Clip(-dy, a.Y - r.Y0) && Clip(dy, r.Y1 - a.Y);

        bool Clip(double p, double q)
        {
            if (p == 0) return q >= 0;
            var t = q / p;
            if (p < 0)
            {
                if (t > t1) return false;
                if (t > t0) t0 = t;
            }
            else
            {
                if (t < t0) return false;
                if (t < t1) t1 = t;
            }
            return true;
        }
    }
}
