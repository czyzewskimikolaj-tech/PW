using PhotoWeaving.Core.Model;

namespace PhotoWeaving.Core.Weave;

/// <summary>
/// Alpha of a strip at a canvas point: the source alpha the renderer shows for that layer (framing applied). Supplied by
/// the renderer; geometry coverage is already decided by <see cref="WeaveScene"/>.
/// </summary>
public interface IStripAlphaProbe
{
    /// <summary>Alpha in [0, 1] of <paramref name="layer"/> at canvas pixel (x, y).</summary>
    double AlphaAt(StackLayer layer, double x, double y);
}

/// <summary>Probe that treats every covering strip as opaque: the crossing under a point by geometry alone.</summary>
public sealed class OpaqueAlphaProbe : IStripAlphaProbe
{
    public static readonly OpaqueAlphaProbe Instance = new();
    private OpaqueAlphaProbe() { }
    public double AlphaAt(StackLayer layer, double x, double y) => 1;
}

/// <summary>
/// The crossing a click at a point acts on: the two highest visible strips, <see cref="Top"/> shown above
/// <see cref="Below"/>. <see cref="CanOverride"/> is false for two single Bézier strips (list order, no overrides).
/// </summary>
public sealed record CrossingPick(StackLayer Top, StackLayer Below)
{
    public StripPair Pair => new(Top.Strip, Below.Strip);
    public bool CanOverride => WeaveOrder.CanOverride(Pair);

    /// <summary>The click: <see cref="Below"/> goes on top; null when the pair takes no override.</summary>
    public Project? Flip(Project p) => CanOverride ? ProjectEdits.FlipCrossing(p, Pair, Top.Strip) : null;
}

/// <summary>Over/under queries for the UI, without UI.</summary>
public static class CrossingQuery
{
    /// <summary>
    /// A layer is visible when its alpha exceeds this value. Transparent places are skipped, so a click there acts on
    /// the two highest visible strips.
    /// </summary>
    // Any alpha above zero counts as visible; a near-transparent fringe would make a strip clickable.
    public const double VisibleAlpha = 0;

    /// <summary>
    /// Two highest visible strips at canvas pixel (x, y) from the geometric stack (<see cref="WeaveScene.StackAt"/>);
    /// null when fewer than two covering strips are visible there.
    /// </summary>
    public static CrossingPick? PickAt(WeaveScene scene, double x, double y, IStripAlphaProbe alpha)
    {
        ArgumentNullException.ThrowIfNull(scene);
        ArgumentNullException.ThrowIfNull(alpha);
        var stack = scene.StackAt(x, y);
        StackLayer? top = null;
        for (var k = stack.Count - 1; k >= 0; k--)
        {
            if (!(alpha.AlphaAt(stack[k], x, y) > VisibleAlpha)) continue;
            if (top is null) top = stack[k];
            // When the two highest visible strips are both single Bézier strips the click does nothing
            // (no overrides among them) instead of reaching further down.
            else return new CrossingPick(top, stack[k]);
        }
        return null;
    }

    /// <summary>Crossing under (x, y) by geometry alone: the two highest covering strips.</summary>
    public static CrossingPick? CrossingAt(WeaveScene scene, double x, double y) =>
        PickAt(scene, x, y, OpaqueAlphaProbe.Instance);

    /// <summary>
    /// Brush footprint: pairs of a strip of <paramref name="activeSet"/> with another
    /// strip, both covering a sample of the disk at (<paramref name="cx"/>, <paramref name="cy"/>) with radius
    /// <paramref name="radiusPx"/>, sampled on a grid of <paramref name="stepPx"/> through the centre. Geometry only;
    /// pairs that take no override are left out. Each pair once, in sampling order.
    /// </summary>
    public static IReadOnlyList<StripPair> PairsInDisk(WeaveScene scene, double cx, double cy, double radiusPx, double stepPx,
        StripSetId activeSet)
    {
        ArgumentNullException.ThrowIfNull(scene);
        if (!(radiusPx >= 0) || !double.IsFinite(radiusPx)) throw new ArgumentOutOfRangeException(nameof(radiusPx));
        if (!(stepPx > 0) || !double.IsFinite(stepPx)) throw new ArgumentOutOfRangeException(nameof(stepPx));
        var seen = new HashSet<StripPair>();
        var result = new List<StripPair>();
        var n = (int)Math.Floor(radiusPx / stepPx);
        for (var j = -n; j <= n; j++)
            for (var i = -n; i <= n; i++)
            {
                double dx = i * stepPx, dy = j * stepPx;
                if (dx * dx + dy * dy > radiusPx * radiusPx) continue;
                var covering = scene.CoveringAt(cx + dx, cy + dy);
                foreach (var a in covering)
                {
                    if (a.Strip.Set != activeSet) continue;
                    foreach (var b in covering)
                    {
                        if (b.Strip.Set == activeSet) continue;
                        var pair = new StripPair(a.Strip, b.Strip);
                        if (WeaveOrder.CanOverride(pair) && seen.Add(pair)) result.Add(pair);
                    }
                }
            }
        return result;
    }
}
