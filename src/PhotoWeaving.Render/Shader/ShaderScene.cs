using PhotoWeaving.Core.Collections;
using PhotoWeaving.Core.Geometry;
using PhotoWeaving.Core.Model;
using PhotoWeaving.Core.Weave;
using PhotoWeaving.Render.Reference;
using PhotoWeaving.Render.Sources;

namespace PhotoWeaving.Render.Shader;

/// <summary>Kind of centreline a set's shader code evaluates.</summary>
public enum CentrelineKind
{
    /// <summary>Constant offset (exact).</summary>
    Straight,
    /// <summary>A · sin(ω · along + φ), evaluated in the shader (exact up to float32).</summary>
    Sine,
    /// <summary>Bézier guide read from the guide table (<see cref="GuideTable"/>, error ≤ 0.1 px).</summary>
    Guide,
}

/// <summary>
/// Shadow geometry of one caster after the shadow limit: offset and blur
/// scaled together, blur is a radius, edge ramp width B = max(2 · radius, 1 px). Same formula as the reference.
/// </summary>
internal readonly record struct ShadowShape(double OffsetX, double OffsetY, double Radius, double RampWidth)
{
    public static ShadowShape Limited(ShadowSettings s, PixelFrame f, double limitPx)
    {
        double r = f.ToPixels(s.Blur), ox = f.ToPixels(s.OffsetX), oy = f.ToPixels(s.OffsetY);
        var total = r + Math.Sqrt(ox * ox + oy * oy);
        var k = total > limitPx ? (limitPx > 0 ? limitPx / total : 0) : 1;
        return new ShadowShape(ox * k, oy * k, r * k, Math.Max(2 * r * k, 1));
    }

    /// <summary>Distance from a receiving pixel within which the caster's shadow ramp can be non-zero.</summary>
    public double Reach => Math.Sqrt(OffsetX * OffsetX + OffsetY * OffsetY) + RampWidth / 2;

    /// <summary>Distance from a receiving pixel within which the caster's alpha is sampled.</summary>
    public double SampleReach => Math.Sqrt(OffsetX * OffsetX + OffsetY * OffsetY) + Radius / 2;
}

/// <summary>One regular set as the shader sees it.</summary>
/// <param name="Position">Index in <see cref="Project.StripSets"/> (order map tiles, tie-break, guide table row).</param>
/// <param name="Sources">Cycle of source slots (index in <see cref="ShaderScene.Sources"/>, −1 = transparent).</param>
/// <param name="Min">Lowest strip number on the canvas frame (order map window).</param>
internal sealed record SetSlot(int Position, StripSetLayout Layout, CentrelineKind Kind, int[] Sources, ShadowShape Shadow, int Min)
{
    /// <summary>The set's strips cast the project shadow (<see cref="StripSet.CastsShadow"/>).</summary>
    public bool CastsShadow { get; init; } = true;

    public double PitchPx => Layout.PitchPx;
    public double HalfWidthPx => Layout.HalfWidthPx;
}

/// <summary>One single Bézier strip (list index), its source slot (−1 = transparent) and limited shadow.</summary>
internal sealed record BezierSlot(int ListIndex, int Source, ShadowShape Shadow)
{
    /// <summary>The strip casts the project shadow (<see cref="BezierStrip.CastsShadow"/>).</summary>
    public bool CastsShadow { get; init; } = true;
}

/// <summary>One project source with pixels: centred frame coordinates → source (model) pixels, edge and image scale.</summary>
internal sealed record SourceSlot(int Index, SourceId Id, ISourceImage Image, Affine2D CentredToModel, double ModelWidth,
    double ModelHeight, double OutputPxPerSourcePx);

/// <summary>
/// Everything about a project and frame that the shader needs and that does not depend on the tile: set layouts and
/// centrelines, shadow limits, source mappings, order map windows. Built once per project version.
/// </summary>
internal sealed class ShaderScene
{
    public Project Project { get; }
    public PixelFrame Frame { get; }
    public IReadOnlyList<SetSlot> Sets { get; }
    public IReadOnlyList<SourceSlot?> Sources { get; }
    public bool ShadowOn { get; }
    public double ShadowOpacity { get; }
    public bool HasOverrides { get; }

    /// <summary>
    /// Whether the overrides contain a directed cycle (bottom → top) of 3 or 4 strips of different sets. Without one no
    /// stack of the shader (one strip per set) holds a cycle, so <see cref="WeaveOrder.Resolve"/> keeps every override
    /// and the order follows from the override edges directly (<see cref="ShaderVariant.OverrideCycles"/>).
    /// </summary>
    public bool HasOverrideCycles { get; }
    public WorkingColorSpace ColorSpace { get; }

    /// <summary>
    /// Bit p: the strips ±1 of set p's nearest strip can cover a pixel. Their signed distance is at most −(gap / 2) / G.y
    /// (the nearest strip is within half a pitch), so their 1 px ramp is zero wherever gap ≥ G.y (+ a float32 margin);
    /// G.y = √(1 + slope²) is bounded for straight and sine sets, guide sets keep the bit.
    /// </summary>
    public int ReceiverNeighbours { get; }

    /// <summary>Bit p: the strips ±1 of set p's nearest strip at q can cast (shadow ramp width B: zero wherever gap ≥ G.y · B).</summary>
    public int CasterNeighbours { get; }

    /// <summary>Index of the single Bézier strips (null without strips); atlases are baked from it.</summary>
    public BezierStripIndex? BezierIndex { get; }

    /// <summary>Single Bézier strips in list order.</summary>
    public IReadOnlyList<BezierSlot> Beziers { get; } = [];

    /// <summary>Bit j: source slot j is shown by a single Bézier strip.</summary>
    public int BezierSources { get; }

    /// <summary>Linear premultiplied background (transparent: all zero).</summary>
    public (double R, double G, double B, double A) Background { get; }

    private ShaderScene(Project project, IReadOnlyDictionary<SourceId, ISourceImage> images, PixelFrame frame)
    {
        Project = project;
        Frame = frame;
        ColorSpace = project.ColorSpace;
        var shadow = project.Shadow;
        ShadowOn = shadow.Enabled && shadow.Opacity > 0
            && (project.StripSets.Any(s => s.CastsShadow) || project.BezierStrips.Any(b => b.CastsShadow));
        ShadowOpacity = shadow.Opacity;
        HasOverrides = project.Overrides.Entries.Count > 0;
        HasOverrideCycles = HasOverrides && OverrideCycle(project.Overrides.Entries);

        var canvasFrame = PixelFrame.Of(project.Canvas);
        var canvas = project.Canvas;
        var k = (double)frame.LongSidePx / canvas.LongSidePx;
        var sources = new SourceSlot?[project.Sources.Count];
        for (var i = 0; i < project.Sources.Count; i++)
        {
            var source = project.Sources[i];
            if (!images.TryGetValue(source.Id, out var image)) continue;
            SourceImages.Validate(image, source);
            var s = Framing.SourceToCanvas(canvas, source);
            var toFrame = new Affine2D(k * s.M11, k * s.M12, k * s.M21, k * s.M22,
                k * s.Dx + frame.CentreX - k * canvas.WidthPx / 2.0, k * s.Dy + frame.CentreY - k * canvas.HeightPx / 2.0);
            var inv = toFrame.Inverse();
            var centred = inv with
            {
                Dx = inv.M11 * frame.CentreX + inv.M12 * frame.CentreY + inv.Dx,
                Dy = inv.M21 * frame.CentreX + inv.M22 * frame.CentreY + inv.Dy,
            };
            sources[i] = new SourceSlot(i, source.Id, image, centred, source.WidthPx, source.HeightPx,
                k * Framing.PixelMagnification(canvas, source));
        }
        Sources = sources;

        var slotOf = new Dictionary<SourceId, int>();
        for (var i = 0; i < sources.Length; i++)
            if (sources[i] is { } src) slotOf[src.Id] = i;
        Sets = project.StripSets.Select((set, position) =>
        {
            var layout = StripSetLayout.Create(set, frame);
            var kind = set.Geometry switch
            {
                StraightGeometry => CentrelineKind.Straight,
                SineGeometry => CentrelineKind.Sine,
                BezierGuideGeometry => CentrelineKind.Guide,
                _ => throw new NotSupportedException(set.Geometry.GetType().Name),
            };
            var cycle = set.SourceIds.Select(id => slotOf.TryGetValue(id, out var slot) ? slot : -1).ToArray();
            var min = StripSetLayout.Create(set, canvasFrame).NumberRange.Min;
            return new SetSlot(position, layout, kind, cycle, ShadowShape.Limited(shadow, frame, layout.ShadowLimitPx), min)
            {
                CastsShadow = set.CastsShadow,
            };
        }).ToArray();
        if (project.BezierStrips.Count > 0)
        {
            BezierIndex = WeaveScene.Create(project, frame).BezierIndex;
            Beziers = BezierIndex.Strips.Select(shape => new BezierSlot(shape.ListIndex,
                shape.SourceId is { } id && slotOf.TryGetValue(id, out var j) ? j : -1,
                ShadowShape.Limited(shadow, frame, shape.ShadowLimitPx))
            {
                CastsShadow = project.BezierStrips[shape.ListIndex].CastsShadow,
            }).ToArray();
            foreach (var b in Beziers)
                if (b.Source >= 0) BezierSources |= 1 << b.Source;
        }

        // float32 error of |G.x − m · pitch| grows with the frame coordinates
        _margin = 0.01 + 1e-5 * Math.Max(frame.WidthPx, frame.HeightPx);
        var margin = _margin;
        foreach (var set in Sets)
        {
            var gap = set.PitchPx - 2 * set.HalfWidthPx;
            var gy = MaxGy(set);
            if (!(gap >= gy + margin)) ReceiverNeighbours |= 1 << set.Position;
            if (!(gap >= gy * set.Shadow.RampWidth + margin)) CasterNeighbours |= 1 << set.Position;
        }

        var curve = TransferCurve.For(project.ColorSpace);
        var bg = project.Background;
        Background = bg.IsTransparent
            ? (0, 0, 0, 0)
            : (curve.ToLinear(bg.Color.R / 255.0), curve.ToLinear(bg.Color.G / 255.0), curve.ToLinear(bg.Color.B / 255.0), 1);
    }

    public static ShaderScene Create(Project project, IReadOnlyDictionary<SourceId, ISourceImage> sources, PixelFrame frame) =>
        new(project, sources, frame);

    /// <summary>A directed cycle of 3 or 4 override edges (bottom → top) through strips of pairwise different sets.</summary>
    private static bool OverrideCycle(IEnumerable<KeyValuePair<StripPair, CrossingOverride>> overrides)
    {
        var up = new Dictionary<StripRef, List<StripRef>>();
        var edges = new HashSet<(StripRef, StripRef)>();
        foreach (var (pair, ov) in overrides)
        {
            var bottom = ov.Top == pair.First ? pair.Second : pair.First;
            if (!up.TryGetValue(bottom, out var list)) up[bottom] = list = [];
            list.Add(ov.Top);
            edges.Add((bottom, ov.Top));
        }
        List<StripRef> Up(StripRef s) => up.TryGetValue(s, out var l) ? l : [];
        foreach (var (a, b) in edges)
            foreach (var c in Up(b))
            {
                if (c.Set == a.Set || c.Set == b.Set) continue;
                if (edges.Contains((c, a))) return true;
                foreach (var d in Up(c))
                    if (d.Set != a.Set && d.Set != b.Set && d.Set != c.Set && edges.Contains((d, a))) return true;
            }
        return false;
    }

    public bool AnyGuide => Sets.Any(s => s.Kind == CentrelineKind.Guide);

    private readonly double _margin;

    /// <summary>Upper bound of G.y = √(1 + slope²) as the shader computes it; guide sets: unbounded (table slopes).</summary>
    private static double MaxGy(SetSlot set) => set.Kind == CentrelineKind.Guide ? double.PositiveInfinity
        : Math.Sqrt(1 + Math.Pow(set.Layout.Centreline.MaxAbsSlope(double.NegativeInfinity, double.PositiveInfinity), 2)) * (1 + 1e-5);

    /// <summary>
    /// <paramref name="v"/> (a tile's variant, its crops opaque per <paramref name="cropOpaque"/>) reduced to what
    /// <paramref name="block"/> contains, rendering the same bytes there:
    /// <list type="bullet">
    /// <item>sets that reach the block (<see cref="Touches"/>) and their sources;</item>
    /// <item>opaque sources: the crop has alpha 1 and every sample point of the block (shadow taps included) lies at
    /// least ½ output px inside the source, so alpha and edge weight are exactly 1;</item>
    /// <item>casters: a set whose switch is off casts nothing; a set casts nothing into the block when every q = p − offset lies in a gap at least B / 2 · G.y
    /// from the strips, and its shadow is invisible when every p lies inside one strip h (full coverage, opaque source)
    /// and every q has h nearest: the shadow then only darkens layers below h's opaque layer (no receiver neighbour
    /// slots, no caster neighbour slots);</item>
    /// <item>overrides: only if an override pairs two strips the block can evaluate (cycles likewise);</item>
    /// <item>cycle sites: a stack runs the cycle resolution only if the strips it can show in the block (nearest strip
    /// n of each set at p, the neighbour n ± 1 of a receiver, the caster's strip h + s at q) carry an override cycle.</item>
    /// </list>
    /// </summary>
    public ShaderVariant Reduce(ShaderVariant v, TileRect block, int cropOpaque)
    {
        var sets = v.Sets.Where(p => Touches(Sets[p], block)).ToArray();
        var reach = 1.0;
        if (v.Shadow)
            foreach (var p in sets)
                if (Sets[p].CastsShadow) reach = Math.Max(reach, Sets[p].Shadow.SampleReach + 1);
        var sources = sets.SelectMany(p => Sets[p].Sources).Where(j => j >= 0).Distinct().Order().ToArray();
        var opaque = 0;
        foreach (var j in sources)
            if ((cropOpaque >> j & 1) != 0 && InsideSource(Sources[j]!, block, reach)) opaque |= 1 << j;

        var casters = 0;
        if (v.Shadow)
            foreach (var p in sets)
                if (Sets[p].CastsShadow && !ShadowInvisible(v, sets, p, block, opaque)) casters |= 1 << p;
        var (overrides, cycles) = v.Overrides ? OverridesIn(sets, block, v.OverrideCycles) : (false, false);
        var sites = v.CycleSites;
        if (cycles)
        {
            sites = CycleSitesIn(sets, block, v.CycleSites == default ? ShaderVariant.AllSites : v.CycleSites);
            if (sites == UInt128.Zero) (cycles, sites) = (false, default);
        }
        return v with
        {
            Sets = ValueList<int>.From(sets), Sources = ValueList<int>.From(sources), Shadow = v.Shadow && casters != 0,
            Casters = v.Shadow && casters != 0 ? casters : -1, OpaqueSources = opaque, Overrides = overrides, OverrideCycles = cycles,
            CycleSites = cycles ? sites : default,
        };
    }

    /// <summary>
    /// Stacks (<see cref="ShaderVariant.CycleSites"/>, within <paramref name="allowed"/>) whose strips in
    /// <paramref name="block"/> carry an override cycle: per variant slot the range of the nearest strip n at p and h at
    /// q = p − offset (pixel centres, float32 margin and 1 px for the guide table error), receiver neighbours n ± 1,
    /// caster strips h + s − 1, clamped to the guard strips of the order map window as the shader reads them.
    /// </summary>
    private UInt128 CycleSitesIn(int[] sets, TileRect block, UInt128 allowed)
    {
        var n = sets.Length;
        var near = new (long Lo, long Hi)[n];
        var cast = new (long Lo, long Hi)[n];
        (long, long) Strips(SetSlot s, (double Min, double Max) w)
        {
            var slack = _margin + 1;
            return ((long)Math.Floor((w.Min - slack) / s.PitchPx + 0.5), (long)Math.Floor((w.Max + slack) / s.PitchPx + 0.5));
        }
        for (var i = 0; i < n; i++)
        {
            var s = Sets[sets[i]];
            var p = AcrossRange(s, Corners(block, 0.5, 0, 0));
            var q = AcrossRange(s, Corners(block, 0.5, s.Shadow.OffsetX, s.Shadow.OffsetY));
            if (!double.IsFinite(p.Min) || !double.IsFinite(p.Max) || !double.IsFinite(q.Min) || !double.IsFinite(q.Max)) return allowed;
            near[i] = Strips(s, p);
            cast[i] = Strips(s, q);
        }
        var entries = Project.Overrides.Entries.ToArray();
        bool Cycle((long Lo, long Hi)[] ranges)
        {
            var ids = new Dictionary<StripSetId, (long Lo, long Hi)>();
            for (var i = 0; i < n; i++)
            {
                // outside the window the shader reads the guard texels of strips Min − 1 and Min + size
                var min = Sets[sets[i]].Min;
                long Clamp(long v) => Math.Clamp(v, min - 1, min + OrderMap.SetTileSize);
                ids[Project.StripSets[sets[i]].Id] = (Clamp(ranges[i].Lo), Clamp(ranges[i].Hi));
            }
            bool In(StripRef r) => ids.TryGetValue(r.Set, out var range) && r.Number >= range.Lo && r.Number <= range.Hi;
            return OverrideCycle(entries.Where(e => In(e.Key.First) && In(e.Key.Second)));
        }
        static (long, long) Shift((long Lo, long Hi) r, int by) => (r.Lo + by, r.Hi + by);

        var result = UInt128.Zero;
        void Site(int site, (long Lo, long Hi)[] ranges)
        {
            if ((allowed >> site & UInt128.One) != UInt128.Zero && Cycle(ranges)) result |= UInt128.One << site;
        }
        Site(ShaderVariant.MainSite, near);
        for (var c = 0; c < n; c++)
            for (var sl = 0; sl < 3; sl++)
            {
                var ranges = (((long Lo, long Hi)[])near.Clone());
                ranges[c] = Shift(cast[c], sl - 1);
                Site(ShaderVariant.CasterSite(c, sl), ranges);
                for (var r = 0; r < n; r++)
                    if (r != c)
                        foreach (var t in new[] { 0, 2 })
                        {
                            var lit = ((long Lo, long Hi)[])ranges.Clone();
                            lit[r] = Shift(near[r], t - 1);
                            Site(ShaderVariant.LitSite(r, t, c, sl), lit);
                        }
            }
        return result;
    }

    private bool InsideSource(SourceSlot src, TileRect block, double reach)
    {
        var eps = 0.02 + 1e-5 * Math.Max(src.ModelWidth, src.ModelHeight);
        var inner = 0.5 / src.OutputPxPerSourcePx + eps;
        foreach (var (x, y) in Corners(block, reach, 0, 0))
        {
            var (mx, my) = src.CentredToModel.Apply(x, y);
            if (!(Math.Min(mx, src.ModelWidth - mx) >= inner && Math.Min(my, src.ModelHeight - my) >= inner)) return false;
        }
        return true;
    }

    private bool ShadowInvisible(ShaderVariant v, int[] sets, int p, TileRect block, int opaque)
    {
        var c = Sets[p];
        if (c.Kind == CentrelineKind.Guide) return false;
        double gy = MaxGy(c), pitch = c.PitchPx, hw = c.HalfWidthPx, m = _margin, b = c.Shadow.RampWidth;
        var (qMin, qMax) = AcrossRange(c, Corners(block, 0.5, c.Shadow.OffsetX, c.Shadow.OffsetY));
        // every q in one gap, at least B / 2 · G.y from both strips: all ramps zero
        var g = Math.Floor(qMin / pitch);
        if (qMin >= g * pitch + hw + b / 2 * gy + m && qMax <= (g + 1) * pitch - hw - b / 2 * gy - m) return true;

        if ((v.CasterNeighbours >> p & 1) != 0 || sets.Any(r => r != p && (v.ReceiverNeighbours >> r & 1) != 0)) return false;
        var (wMin, wMax) = AcrossRange(c, Corners(block, 0.5, 0, 0));
        var h = Math.Floor((wMin + wMax) / 2 / pitch + 0.5);
        if (!(wMin >= h * pitch - hw + 0.5 * gy + m && wMax <= h * pitch + hw - 0.5 * gy - m)) return false;
        if (!(qMin >= (h - 0.5) * pitch + m && qMax <= (h + 0.5) * pitch - m)) return false;
        if (c.Sources.Length == 0) return false;
        var j = c.Sources[(int)(((long)h % c.Sources.Length + c.Sources.Length) % c.Sources.Length)];
        return j >= 0 && (opaque >> j & 1) != 0;
    }

    /// <summary>Whether an override (and an override cycle) pairs strips that the block evaluates, ±2 strips of slack.</summary>
    private (bool Overrides, bool Cycles) OverridesIn(int[] sets, TileRect block, bool cycles)
    {
        var reach = 2.0;
        foreach (var p in sets) reach = Math.Max(reach, Sets[p].Shadow.Reach + 2);
        var ranges = new Dictionary<StripSetId, (long Min, long Max)>();
        foreach (var p in sets)
        {
            var s = Sets[p];
            var (wMin, wMax) = AcrossRange(s, Corners(block, reach, 0, 0));
            if (!double.IsFinite(wMin) || !double.IsFinite(wMax)) return (true, cycles);
            long lo = (long)Math.Floor(wMin / s.PitchPx + 0.5) - 2, hi = (long)Math.Floor(wMax / s.PitchPx + 0.5) + 2;
            // outside the order map window the shader reads guard texels: keep the project's flags
            if (lo < s.Min || hi > s.Min + OrderMap.SetTileSize - 1) return (true, cycles);
            ranges[Project.StripSets[p].Id] = (lo, hi);
        }
        bool In(StripRef r) => ranges.TryGetValue(r.Set, out var range) && r.Number >= range.Min && r.Number <= range.Max;
        var inBlock = Project.Overrides.Entries.Where(e => In(e.Key.First) && In(e.Key.Second)).ToArray();
        if (inBlock.Length == 0) return (false, false);
        return (true, cycles && OverrideCycle(inBlock));
    }

    /// <summary>Corners of <paramref name="block"/> grown by <paramref name="grow"/>, shifted by −offset, relative to the frame centre.</summary>
    private (double X, double Y)[] Corners(TileRect block, double grow, double offsetX, double offsetY)
    {
        double x0 = block.X - grow - offsetX - Frame.CentreX, x1 = block.X + block.Width + grow - offsetX - Frame.CentreX;
        double y0 = block.Y - grow - offsetY - Frame.CentreY, y1 = block.Y + block.Height + grow - offsetY - Frame.CentreY;
        return [(x0, y0), (x1, y0), (x0, y1), (x1, y1)];
    }

    /// <summary>Range of across − centreline over the convex hull of <paramref name="corners"/> (conservative).</summary>
    private static (double Min, double Max) AcrossRange(SetSlot s, (double X, double Y)[] corners)
    {
        var axes = s.Layout.Axes;
        double vMin = double.PositiveInfinity, vMax = double.NegativeInfinity, uMin = double.PositiveInfinity, uMax = double.NegativeInfinity;
        foreach (var (x, y) in corners)
        {
            var v = axes.Along(x, y);
            var u = axes.Across(x, y);
            (vMin, vMax, uMin, uMax) = (Math.Min(vMin, v), Math.Max(vMax, v), Math.Min(uMin, u), Math.Max(uMax, u));
        }
        var (gMin, gMax) = s.Layout.Centreline.Bounds(vMin, vMax);
        return (uMin - gMax, uMax - gMin);
    }

    /// <summary>
    /// Whether set <paramref name="s"/> can cover a pixel centre of <paramref name="tile"/> or cast a shadow into it:
    /// some strip lies within half width + reach of the across range of the tile (conservative, variant per tile).
    /// </summary>
    public bool Touches(SetSlot s, TileRect tile)
    {
        var reach = Math.Max(0.5, ShadowOn && s.CastsShadow ? s.Shadow.Reach : 0) + 1;
        double x0 = tile.X - reach - Frame.CentreX, x1 = tile.X + tile.Width + reach - Frame.CentreX;
        double y0 = tile.Y - reach - Frame.CentreY, y1 = tile.Y + tile.Height + reach - Frame.CentreY;
        var axes = s.Layout.Axes;
        double vMin = double.PositiveInfinity, vMax = double.NegativeInfinity, uMin = double.PositiveInfinity, uMax = double.NegativeInfinity;
        foreach (var (x, y) in new[] { (x0, y0), (x1, y0), (x0, y1), (x1, y1) })
        {
            var v = axes.Along(x, y);
            var u = axes.Across(x, y);
            (vMin, vMax, uMin, uMax) = (Math.Min(vMin, v), Math.Max(vMax, v), Math.Min(uMin, u), Math.Max(uMax, u));
        }
        var line = s.Layout.Centreline;
        var (gMin, gMax) = line.Bounds(vMin, vMax);
        var slope = line.MaxAbsSlope(vMin, vMax);
        var band = s.HalfWidthPx + reach * Math.Sqrt(1 + slope * slope);
        double wMin = uMin - gMax - band, wMax = uMax - gMin + band;
        if (!double.IsFinite(wMin) || !double.IsFinite(wMax)) return true;
        return Math.Ceiling(wMin / s.PitchPx) <= Math.Floor(wMax / s.PitchPx);
    }
}
