using PhotoWeaving.Core.Geometry;
using PhotoWeaving.Core.Model;

namespace PhotoWeaving.Core.Weave;

/// <summary>
/// Pass of a single Bézier strip over a point: a run of consecutive polyline segments covering it. In a self-crossing
/// the later run lies on top.
/// </summary>
public readonly record struct BezierLap(int FirstSegment, int LastSegment, double SignedDistancePx);

/// <summary>
/// One strip in the stack at a point. <see cref="SignedDistancePx"/> is from the edge of the whole strip (positive inside).
/// For a single Bézier strip <see cref="Laps"/> lists its passes bottom to top; the strip is still one layer, so its
/// alpha is composited once. Empty for regular sets.
/// </summary>
public sealed record StackLayer(StripRef Strip, double SignedDistancePx, IReadOnlyList<BezierLap> Laps);

/// <summary>
/// Geometry of a project on a pixel frame for over/under queries: which strips cover a point (geometry only, alpha
/// does not count) and in which order they stack.
/// </summary>
public sealed class WeaveScene
{
    private readonly StripSetLayout[] _sets;

    public Project Project { get; }
    public PixelFrame Frame { get; }
    public BezierStripIndex BezierIndex { get; }

    private WeaveScene(Project project, PixelFrame frame)
    {
        Project = project;
        Frame = frame;
        _sets = project.StripSets.Select(s => StripSetLayout.Create(s, frame)).ToArray();
        BezierIndex = BezierStripIndex.Build(project, frame);
    }

    public static WeaveScene Create(Project project, PixelFrame frame) =>
        new(project ?? throw new ArgumentNullException(nameof(project)), frame);

    public static WeaveScene Create(Project project) => Create(project, PixelFrame.Of(project.Canvas));

    /// <summary>Strips whose geometry covers canvas pixel (x, y): the strip of each regular set (not in its gap) and each Bézier strip.</summary>
    public IReadOnlyList<StackLayer> CoveringAt(double x, double y)
    {
        var result = new List<StackLayer>();
        foreach (var layout in _sets)
        {
            var hit = layout.Hit(x, y);
            if (hit.IsInside) result.Add(new StackLayer(new StripRef(layout.SetId, hit.Number), hit.SignedDistancePx, []));
        }
        foreach (var hit in BezierIndex.Query(x, y))
            if (hit.SignedDistancePx > 0)
                result.Add(new StackLayer(StripRef.OfBezier(hit.Id), hit.SignedDistancePx, Laps(BezierIndex.Strips[hit.ListIndex], x, y)));
        return result;
    }

    /// <summary>Covering strips at (x, y), bottom to top (<see cref="WeaveOrder.Resolve"/>).</summary>
    public IReadOnlyList<StackLayer> StackAt(double x, double y)
    {
        var covering = CoveringAt(x, y);
        var byRef = covering.ToDictionary(l => l.Strip);
        return WeaveOrder.Resolve(Project, covering.Select(l => l.Strip)).Select(s => byRef[s]).ToArray();
    }

    /// <summary>Runs of consecutive polyline segments closer than half the width to (x, y), in path order.</summary>
    public static IReadOnlyList<BezierLap> Laps(BezierStripShape shape, double x, double y)
    {
        var laps = new List<BezierLap>();
        var poly = shape.Polyline;
        int start = -1;
        var best = double.PositiveInfinity;
        for (var k = 0; k + 1 < poly.Count; k++)
        {
            var d = Geom.PointSegmentDistance((x, y), poly[k], poly[k + 1]);
            if (shape.HalfWidthPx - d > 0)
            {
                if (start < 0) { start = k; best = d; }
                else best = Math.Min(best, d);
                continue;
            }
            if (start >= 0) laps.Add(new BezierLap(start, k - 1, shape.HalfWidthPx - best));
            start = -1;
        }
        if (start >= 0) laps.Add(new BezierLap(start, poly.Count - 2, shape.HalfWidthPx - best));
        return laps;
    }
}
