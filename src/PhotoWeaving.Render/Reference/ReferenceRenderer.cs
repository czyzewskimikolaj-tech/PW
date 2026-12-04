using System.Collections.Concurrent;
using PhotoWeaving.Core.Geometry;
using PhotoWeaving.Core.Model;
using PhotoWeaving.Core.Weave;
using PhotoWeaving.Render.Sources;

namespace PhotoWeaving.Render.Reference;

/// <summary>One composited layer of a pixel, bottom to top: a regular set (its strips summed) or one single Bézier strip.</summary>
/// <param name="Primary">Strip that represents the layer in the order: the set's nearest strip, or the Bézier strip.</param>
/// <param name="Strips">Strips summed into the layer (neighbours of one set at its edges).</param>
/// <param name="Color">Linear premultiplied colour after coverage, source alpha and received shadow.</param>
/// <param name="Weight">Share of the layer in the pixel: alpha × Π(1 − alpha above).</param>
public sealed record LayerBreakdown(StripRef Primary, IReadOnlyList<StripRef> Strips, Rgba Color, double Weight);

/// <summary>How a pixel was composed (<see cref="ReferenceRenderer.Explain"/>); weights and background weight sum to 1.</summary>
public sealed record PixelBreakdown(IReadOnlyList<LayerBreakdown> Layers, double BackgroundWeight, Rgba LinearResult);

/// <summary>
/// Slow, exact CPU render of a project: the semantic reference for the shader and the
/// export. Double precision, no textures, no layer limit. Geometry and order come only from Core
/// (<see cref="StripSetLayout"/>, <see cref="BezierStripIndex"/>, <see cref="WeaveOrder.Resolve"/>,
/// <see cref="Framing.SourceToCanvas"/>); every pixel is computed independently at its centre, so a tile is
/// byte-identical to the same region of a full render. Immutable and thread-safe.
/// <para>Per pixel: each regular set contributes the strips whose 1 px edge ramp reaches the pixel, summed into one
/// layer placed by the set's nearest strip; each single Bézier strip is its own layer (self-crossings composite once).
/// Layers are ordered by <see cref="WeaveOrder.Resolve"/>, lit by shadows, and composited bottom-up over the background
/// with premultiplied "over" in linear light. Output is premultiplied, encoded in the working space.</para>
/// <para>Shadow of caster C on lower strip R: at q = p − offset, mask = opacity · ramp(sd_C(q) / B) · ᾱ_C(q),
/// B = max(2·blur, 1 px) (blur is a radius), ᾱ = mean source alpha (with source edge) of C at q + (±blur/2, ±blur/2);
/// blur and offset are scaled together so blur + |offset| ≤ the caster's limit. Shadows of several casters multiply:
/// R's colour × Π(1 − mask_C), alpha unchanged, so it falls in proportion to R's alpha and never on the background.
/// C is above R when it lies above R in the order of the pixel's stack with C and R put in their sets' places.</para>
/// </summary>
public sealed class ReferenceRenderer
{
    private const double EdgeThreshold = 0.5;

    /// <summary>
    /// A strip is a layer of the pixel's stack when its edge ramp exceeds this (the shader takes the same
    /// constant). Above 0 so that a ramp end hit exactly (sd = −0.5, an edge on a pixel boundary) is outside in double
    /// and float32 alike: float32 sd at |d| ≤ 7500 px (150 Mpx) errs by up to ca. 1.5e-3 px. Not a power of 2, which
    /// pixel-aligned geometry could hit exactly; ca. 1.3 levels of 8 bit at the outermost edge pixel.
    /// </summary>
    public const double PresenceThreshold = 0.005;

    private readonly WeaveScene _scene;
    private readonly SetData[] _sets;
    private readonly BezierData[] _beziers;
    private readonly (ShadowGeometry Geometry, int[] Strips)[] _bezierShadowGroups;
    private readonly Dictionary<SourceId, SourceBinding> _sources;
    private readonly TransferCurve _curve;
    private readonly Rgba _background;
    private readonly bool _shadowOn;
    private readonly double _shadowOpacity;
    private readonly ConcurrentDictionary<StackKey, StripRef[]> _orders = new();

    public Project Project { get; }
    public PixelFrame Frame { get; }

    private ReferenceRenderer(Project project, IReadOnlyDictionary<SourceId, ISourceImage> sources, PixelFrame frame)
    {
        Project = project;
        Frame = frame;
        _scene = WeaveScene.Create(project, frame);
        _curve = TransferCurve.For(project.ColorSpace);
        var shadow = project.Shadow;
        _shadowOn = shadow.Enabled && shadow.Opacity > 0
            && (project.StripSets.Any(s => s.CastsShadow) || project.BezierStrips.Any(b => b.CastsShadow));
        _shadowOpacity = shadow.Opacity;

        _sets = project.StripSets.Select(s =>
        {
            var layout = StripSetLayout.Create(s, frame);
            return new SetData(s.Id, layout, s.SourceIds.ToArray(), ShadowGeometry.Limited(shadow, frame, layout.ShadowLimitPx),
                s.CastsShadow);
        }).ToArray();
        _beziers = _scene.BezierIndex.Strips.Select(shape => new BezierData(StripRef.OfBezier(shape.Id), shape.SourceId,
            ShadowGeometry.Limited(shadow, frame, shape.ShadowLimitPx), project.BezierStrips[shape.ListIndex].CastsShadow)).ToArray();
        _bezierShadowGroups = _beziers.Select((b, i) => (b.Shadow, i)).Where(t => _beziers[t.i].CastsShadow).GroupBy(t => t.Shadow)
            .Select(g => (g.Key, g.Select(t => t.i).ToArray())).ToArray();

        var bg = project.Background;
        _background = bg.IsTransparent
            ? Rgba.Transparent
            : new Rgba(_curve.ToLinear(bg.Color.R / 255.0), _curve.ToLinear(bg.Color.G / 255.0), _curve.ToLinear(bg.Color.B / 255.0), 1);

        // canvas pixels → frame pixels: same centre, scaled by the longer side (as PixelFrame maps model coordinates)
        var canvas = project.Canvas;
        var k = (double)frame.LongSidePx / canvas.LongSidePx;
        _sources = new Dictionary<SourceId, SourceBinding>();
        foreach (var source in project.Sources)
        {
            if (!sources.TryGetValue(source.Id, out var image)) continue;
            SourceImages.Validate(image, source);
            var s = Framing.SourceToCanvas(canvas, source);
            var toFrame = new Affine2D(k * s.M11, k * s.M12, k * s.M21, k * s.M22,
                k * s.Dx + frame.CentreX - k * canvas.WidthPx / 2.0, k * s.Dy + frame.CentreY - k * canvas.HeightPx / 2.0);
            _sources[source.Id] = new SourceBinding(source, image, toFrame.Inverse(), k * Framing.PixelMagnification(canvas, source));
        }
    }

    /// <summary>
    /// Renderer of <paramref name="project"/> on <paramref name="frame"/> (default: the canvas at full size; a smaller
    /// frame of the same aspect renders a scaled copy, for example at proxy size). Sources missing from
    /// <paramref name="sources"/> render fully transparent.
    /// </summary>
    public static ReferenceRenderer Create(Project project, IReadOnlyDictionary<SourceId, ISourceImage> sources, PixelFrame? frame = null)
    {
        ArgumentNullException.ThrowIfNull(project);
        ArgumentNullException.ThrowIfNull(sources);
        return new ReferenceRenderer(project, sources, frame ?? PixelFrame.Of(project.Canvas));
    }

    /// <summary>Rectangle as RGBA float32, premultiplied, encoded in the working space; packed rows.</summary>
    public float[] RenderF32(TileRect rect) => RenderF32(rect, -1);

    /// <summary><see cref="RenderF32(TileRect)"/> on at most <paramref name="maxDegreeOfParallelism"/> threads (−1: no limit).</summary>
    public float[] RenderF32(TileRect rect, int maxDegreeOfParallelism)
    {
        CheckRect(rect);
        var result = new float[rect.Width * rect.Height * 4];
        var context = new RenderContext(this);
        try
        {
            Parallel.For(0, rect.Height, new ParallelOptions { MaxDegreeOfParallelism = maxDegreeOfParallelism },
                () => new PixelScratch(), (row, _, scratch) =>
                {
                    for (var col = 0; col < rect.Width; col++)
                    {
                        var c = Encode(Shade(rect.X + col + 0.5, rect.Y + row + 0.5, context, scratch, null));
                        var o = (row * rect.Width + col) * 4;
                        result[o] = (float)c.R;
                        result[o + 1] = (float)c.G;
                        result[o + 2] = (float)c.B;
                        result[o + 3] = (float)c.A;
                    }
                    return scratch;
                }, _ => { });
        }
        finally
        {
            context.Release();
        }
        return result;
    }

    /// <summary><see cref="RenderF32(TileRect)"/> into <paramref name="destination"/> with a row stride in floats.</summary>
    public void RenderF32(TileRect rect, Span<float> destination, int strideFloats)
    {
        var pixels = RenderF32(rect);
        for (var row = 0; row < rect.Height; row++)
            pixels.AsSpan(row * rect.Width * 4, rect.Width * 4).CopyTo(destination.Slice(row * strideFloats));
    }

    /// <summary>Rectangle as RGBA 8 bit, premultiplied, encoded; each channel is the float32 value × 255, rounded.</summary>
    public byte[] Render8(TileRect rect) => Render8(rect, -1);

    /// <summary><see cref="Render8(TileRect)"/> on at most <paramref name="maxDegreeOfParallelism"/> threads (−1: no limit).</summary>
    public byte[] Render8(TileRect rect, int maxDegreeOfParallelism)
    {
        var pixels = RenderF32(rect, maxDegreeOfParallelism);
        var result = new byte[pixels.Length];
        for (var i = 0; i < pixels.Length; i++) result[i] = To8(pixels[i]);
        return result;
    }

    /// <summary><see cref="Render8(TileRect)"/> into <paramref name="destination"/> with a row stride in bytes.</summary>
    public void Render8(TileRect rect, Span<byte> destination, int strideBytes)
    {
        var pixels = Render8(rect);
        for (var row = 0; row < rect.Height; row++)
            pixels.AsSpan(row * rect.Width * 4, rect.Width * 4).CopyTo(destination.Slice(row * strideBytes));
    }

    /// <summary>Composition of frame pixel (x, y), evaluated at its centre.</summary>
    public PixelBreakdown Explain(int x, int y)
    {
        CheckRect(new TileRect(x, y, 1, 1));
        var layers = new List<LayerBreakdown>();
        var context = new RenderContext(this);
        Rgba result;
        try
        {
            result = Shade(x + 0.5, y + 0.5, context, new PixelScratch(), layers);
        }
        finally
        {
            context.Release();
        }
        var background = 1.0;
        for (var i = layers.Count - 1; i >= 0; i--)
        {
            layers[i] = layers[i] with { Weight = layers[i].Color.A * background };
            background *= 1 - layers[i].Color.A;
        }
        return new PixelBreakdown(layers, background, result);
    }

    internal static byte To8(float value) => (byte)Math.Round(Math.Clamp((double)value, 0, 1) * 255.0, MidpointRounding.AwayFromZero);

    private void CheckRect(TileRect r)
    {
        if (r.Width < 1 || r.Height < 1 || r.X < 0 || r.Y < 0 || r.X + r.Width > Frame.WidthPx || r.Y + r.Height > Frame.HeightPx)
            throw new ArgumentOutOfRangeException(nameof(r), $"Rectangle {r} outside frame {Frame.WidthPx}x{Frame.HeightPx}.");
    }

    private Rgba Encode(Rgba linear)
    {
        var a = Math.Clamp(linear.A, 0, 1);
        if (a <= 0) return Rgba.Transparent;
        return new Rgba(_curve.ToEncoded(linear.R / a) * a, _curve.ToEncoded(linear.G / a) * a, _curve.ToEncoded(linear.B / a) * a, a);
    }

    private static double Ramp(double d) => Math.Clamp(d + 0.5, 0, 1);

    // ---- per pixel ----

    private readonly record struct Contribution(StripRef Strip, StripRef Layer, Rgba Color);

    private readonly record struct Caster(StripRef Strip, double Mask);

    private Rgba Shade(double x, double y, RenderContext ctx, PixelScratch scratch, List<LayerBreakdown>? explain)
    {
        var contributions = scratch.Contributions;
        var stack = scratch.Stack;
        var near = scratch.Near;
        contributions.Clear();
        stack.Clear();

        foreach (var set in _sets)
        {
            var primary = set.Layout.Hit(x, y);
            if (Ramp(primary.SignedDistancePx) <= PresenceThreshold) continue;
            var layer = new StripRef(set.Id, primary.Number);
            stack.Add(layer);
            var (w, slope) = AcrossAt(set.Layout, x, y);
            StripsNear(set.Layout, w, slope, EdgeThreshold, near);
            var sum = 0.0;
            foreach (var n in near) sum += Ramp(n.Distance);
            var norm = sum > 1 ? 1 / sum : 1;
            foreach (var (number, distance) in near)
                contributions.Add(new Contribution(new StripRef(set.Id, number), layer,
                    SourceColor(set.SourceOf(number), x, y, ctx).Scale(Ramp(distance) * norm)));
        }
        var hits = _scene.BezierIndex.Query(x, y, scratch.Bezier);
        for (var h = 0; h < hits.Count; h++)
        {
            var hit = hits[h];
            var cov = Ramp(hit.SignedDistancePx);
            if (cov <= PresenceThreshold) continue;
            var b = _beziers[hit.ListIndex];
            stack.Add(b.Ref);
            contributions.Add(new Contribution(b.Ref, b.Ref, SourceColor(b.Source, x, y, ctx).Scale(cov)));
        }
        if (contributions.Count == 0)
            return _background;

        if (_shadowOn)
        {
            var casters = Casters(x, y, ctx, scratch);
            if (casters.Count > 0)
                for (var i = 0; i < contributions.Count; i++)
                {
                    var r = contributions[i];
                    var lit = 1.0;
                    foreach (var c in casters)
                        if (CastsOn(c.Strip, r.Strip) && IsAbove(c.Strip, r.Strip, stack, scratch)) lit *= 1 - c.Mask;
                    if (lit < 1) contributions[i] = r with { Color = r.Color.ScaleColor(lit) };
                }
        }

        var result = _background;
        foreach (var layerRef in Order(stack, scratch))
        {
            var color = Rgba.Transparent;
            List<StripRef>? strips = explain is null ? null : new List<StripRef>();
            foreach (var c in contributions)
                if (c.Layer == layerRef)
                {
                    color += c.Color;
                    strips?.Add(c.Strip);
                }
            result = color + result.Scale(1 - color.A);
            explain?.Add(new LayerBreakdown(layerRef, strips!, color, 0));
        }
        return result;
    }

    /// <summary>Strips whose shadow reaches (x, y), with their mask (opacity × edge ramp × blurred alpha).</summary>
    private List<Caster> Casters(double x, double y, RenderContext ctx, PixelScratch scratch)
    {
        var casters = scratch.Casters;
        var near = scratch.Near;
        casters.Clear();
        foreach (var set in _sets)
        {
            if (!set.CastsShadow) continue;
            var g = set.Shadow;
            double qx = x - g.OffsetX, qy = y - g.OffsetY;
            var (w, slope) = AcrossAt(set.Layout, qx, qy);
            StripsNear(set.Layout, w, slope, g.RampWidth / 2, near);
            foreach (var (number, distance) in near)
            {
                var ramp = Math.Clamp(distance / g.RampWidth + 0.5, 0, 1);
                var mask = ramp <= 0 ? 0 : _shadowOpacity * ramp * BlurredAlpha(set.SourceOf(number), qx, qy, g.Radius, ctx);
                if (mask > 0) casters.Add(new Caster(new StripRef(set.Id, number), mask));
            }
        }
        foreach (var (g, strips) in _bezierShadowGroups)
        {
            double qx = x - g.OffsetX, qy = y - g.OffsetY;
            var hits = _scene.BezierIndex.Query(qx, qy, scratch.Bezier);
            for (var h = 0; h < hits.Count; h++)
            {
                var hit = hits[h];
                if (Array.IndexOf(strips, hit.ListIndex) < 0) continue;
                var ramp = Math.Clamp(hit.SignedDistancePx / g.RampWidth + 0.5, 0, 1);
                if (ramp <= 0) continue;
                var b = _beziers[hit.ListIndex];
                var mask = _shadowOpacity * ramp * BlurredAlpha(b.Source, qx, qy, g.Radius, ctx);
                if (mask > 0) casters.Add(new Caster(b.Ref, mask));
            }
        }
        return casters;
    }

    /// <summary>No shadow within one strip (also a self-crossing Bézier strip) or between strips of one regular set.</summary>
    private static bool CastsOn(StripRef caster, StripRef receiver) =>
        caster != receiver && (caster.Set.IsBezierStrips || caster.Set != receiver.Set);

    /// <summary>Whether <paramref name="caster"/> lies above <paramref name="receiver"/> in the pixel's stack with both put in their sets' places.</summary>
    private bool IsAbove(StripRef caster, StripRef receiver, List<StripRef> stack, PixelScratch scratch)
    {
        var refs = scratch.Refs;
        refs.Clear();
        foreach (var s in stack)
        {
            if (s.Set.IsBezierStrips) { if (s != caster) refs.Add(s); }
            else if (s.Set != caster.Set && s.Set != receiver.Set) refs.Add(s);
        }
        refs.Add(caster);
        if (!refs.Contains(receiver)) refs.Add(receiver);
        var order = Order(refs, scratch);
        return Array.IndexOf(order, caster) > Array.IndexOf(order, receiver);
    }

    /// <summary><see cref="WeaveOrder.Resolve"/>, memoised by the set of strips; a known set is looked up without allocating.</summary>
    private StripRef[] Order(List<StripRef> strips, PixelScratch scratch)
    {
        var probe = scratch.Key;
        probe.Assign(strips);
        if (_orders.TryGetValue(probe, out var order)) return order;
        var key = probe.Copy();
        return _orders.GetOrAdd(key, WeaveOrder.Resolve(Project, key.Strips).ToArray());
    }

    private double BlurredAlpha(SourceId? id, double qx, double qy, double radius, RenderContext ctx)
    {
        if (radius <= 0) return SourceAlpha(id, qx, qy, ctx);
        var h = radius / 2;
        return 0.25 * (SourceAlpha(id, qx - h, qy - h, ctx) + SourceAlpha(id, qx + h, qy - h, ctx)
            + SourceAlpha(id, qx - h, qy + h, ctx) + SourceAlpha(id, qx + h, qy + h, ctx));
    }

    private double SourceAlpha(SourceId? id, double x, double y, RenderContext ctx)
    {
        if (id is not { } sid || !_sources.TryGetValue(sid, out var b)) return 0;
        var (sx, sy) = b.FrameToSource.Apply(x, y);
        var edge = b.EdgeCoverage(sx, sy);
        return edge <= 0 ? 0 : edge * ctx.Sampler(sid).SampleEncoded(sx, sy).A;
    }

    /// <summary>Linear premultiplied colour of a source under frame point (x, y), with the source edge ramp.</summary>
    private Rgba SourceColor(SourceId? id, double x, double y, RenderContext ctx)
    {
        if (id is not { } sid || !_sources.TryGetValue(sid, out var b)) return Rgba.Transparent;
        var (sx, sy) = b.FrameToSource.Apply(x, y);
        var edge = b.EdgeCoverage(sx, sy);
        if (edge <= 0) return Rgba.Transparent;
        var e = ctx.Sampler(sid).SampleEncoded(sx, sy);
        if (e.A <= 0) return Rgba.Transparent;
        return new Rgba(_curve.ToLinear(e.R / e.A) * e.A, _curve.ToLinear(e.G / e.A) * e.A, _curve.ToLinear(e.B / e.A) * e.A, e.A)
            .Scale(edge);
    }

    // ---- regular set geometry ----

    /// <summary>Across offset w from strip 0's centreline and the centreline slope at (x, y), as in <see cref="StripSetLayout.Hit"/>.</summary>
    private static (double W, double Slope) AcrossAt(StripSetLayout l, double x, double y)
    {
        var dx = x - l.Frame.CentreX;
        var dy = y - l.Frame.CentreY;
        var (g, slope) = l.Centreline.Evaluate(l.Axes.Along(dx, dy));
        return (l.Axes.Across(dx, dy) - g, slope);
    }

    /// <summary>
    /// Signed distance from strip <paramref name="number"/>'s edge: the expression of <see cref="StripSetLayout.HitAcross"/>
    /// for a given strip instead of the nearest one (equal to <see cref="StripSetLayout.Hit"/> for the nearest).
    /// </summary>
    internal static double StripDistance(StripSetLayout l, double w, double slope, int number) =>
        (l.HalfWidthPx - Math.Abs(w - (double)number * l.PitchPx)) / Math.Sqrt(1 + slope * slope);

    /// <summary>Strips of the set with signed distance above −<paramref name="threshold"/> at across offset w.</summary>
    internal static void StripsNear(StripSetLayout l, double w, double slope, double threshold, List<(int Number, double Distance)> output)
    {
        output.Clear();
        var reach = l.HalfWidthPx + threshold * Math.Sqrt(1 + slope * slope);
        var lo = (int)Math.Floor((w - reach) / l.PitchPx) - 1;
        var hi = (int)Math.Ceiling((w + reach) / l.PitchPx) + 1;
        for (var m = lo; m <= hi; m++)
        {
            var d = StripDistance(l, w, slope, m);
            if (d > -threshold) output.Add((m, d));
        }
    }

    // ---- data ----

    private sealed record SetData(StripSetId Id, StripSetLayout Layout, SourceId[] Sources, ShadowGeometry Shadow, bool CastsShadow)
    {
        /// <summary>Sources cycle over strip numbers: strip n uses Sources[n mod count] (floor modulo, strip 0 = first).</summary>
        public SourceId? SourceOf(int number) =>
            Sources.Length == 0 ? null : Sources[((number % Sources.Length) + Sources.Length) % Sources.Length];
    }

    private sealed record BezierData(StripRef Ref, SourceId? Source, ShadowGeometry Shadow, bool CastsShadow);

    /// <summary>Shadow offset and blur radius of one caster after the shadow limit, and the edge ramp width.</summary>
    private sealed record ShadowGeometry(double OffsetX, double OffsetY, double Radius, double RampWidth)
    {
        public static ShadowGeometry Limited(ShadowSettings s, PixelFrame f, double limitPx)
        {
            double r = f.ToPixels(s.Blur), ox = f.ToPixels(s.OffsetX), oy = f.ToPixels(s.OffsetY);
            var total = r + Math.Sqrt(ox * ox + oy * oy);
            var k = total > limitPx ? (limitPx > 0 ? limitPx / total : 0) : 1;
            return new ShadowGeometry(ox * k, oy * k, r * k, Math.Max(2 * r * k, 1));
        }
    }

    private sealed record SourceBinding(Source Model, ISourceImage Image, Affine2D FrameToSource, double OutputPxPerSourcePx)
    {
        /// <summary>Alpha factor of the source rectangle edge: 1 px output ramp on each side.</summary>
        public double EdgeCoverage(double sx, double sy) =>
            Ramp(Math.Min(sx, Model.WidthPx - sx) * OutputPxPerSourcePx) * Ramp(Math.Min(sy, Model.HeightPx - sy) * OutputPxPerSourcePx);
    }

    /// <summary>Per-call state: source samplers with their block caches.</summary>
    private sealed class RenderContext(ReferenceRenderer owner)
    {
        private readonly ConcurrentDictionary<SourceId, SourceSampler> _samplers = new();

        public SourceSampler Sampler(SourceId id) =>
            _samplers.TryGetValue(id, out var sampler) ? sampler
                : _samplers.GetOrAdd(id, static (i, o) => new SourceSampler(o._sources[i].Image), owner);

        /// <summary>Hands the sampler blocks back to the pool; the context is not used afterwards.</summary>
        public void Release()
        {
            foreach (var sampler in _samplers.Values) sampler.Release();
            _samplers.Clear();
        }
    }

    /// <summary>Per-thread lists of <see cref="Shade"/>, reused from pixel to pixel.</summary>
    private sealed class PixelScratch
    {
        public readonly List<Contribution> Contributions = new(8);
        public readonly List<StripRef> Stack = new(8);
        public readonly List<(int Number, double Distance)> Near = new(8);
        public readonly List<Caster> Casters = new(8);
        public readonly List<StripRef> Refs = new(8);
        public readonly BezierStripIndex.QueryBuffer Bezier = new();

        /// <summary>Lookup key of <see cref="Order"/>; never stored in the dictionary.</summary>
        public readonly StackKey Key = new();
    }

    /// <summary>
    /// Set of strips as a dictionary key (order-independent). Keys stored in the dictionary are copies; a thread's
    /// lookup key is reassigned for each lookup.
    /// </summary>
    private sealed class StackKey : IEquatable<StackKey>
    {
        private StripRef[] _items = [];
        private int _count;
        private int _hash;

        /// <summary>The sorted strips of a copied key.</summary>
        public StripRef[] Strips => _items;

        public void Assign(List<StripRef> strips)
        {
            if (_items.Length < strips.Count) _items = new StripRef[Math.Max(strips.Count, 2 * _items.Length)];
            strips.CopyTo(_items);
            _count = strips.Count;
            var span = _items.AsSpan(0, _count);
            span.Sort();
            var h = new HashCode();
            foreach (var s in span) h.Add(s);
            _hash = h.ToHashCode();
        }

        public StackKey Copy() => new() { _items = _items.AsSpan(0, _count).ToArray(), _count = _count, _hash = _hash };

        public bool Equals(StackKey? other) =>
            other is not null && _items.AsSpan(0, _count).SequenceEqual(other._items.AsSpan(0, other._count));
        public override bool Equals(object? obj) => Equals(obj as StackKey);
        public override int GetHashCode() => _hash;
    }
}
