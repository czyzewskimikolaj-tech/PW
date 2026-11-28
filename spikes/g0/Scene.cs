using System.Diagnostics;
using System.Text;
using System.Text.Json.Nodes;
using SkiaSharp;

namespace G0;

public enum StripKind { Straight, Sine, Guide }

public sealed class StripSet
{
    public StripKind Kind;
    public double AngleRad;     // direction of the across axis (normal)
    public double Pitch;        // strip width + gap, canvas px
    public double Width;        // strip width, canvas px
    public double Phase;        // shift across, canvas px
    public double Amp, Omega, SinPhase; // sine
    public int GuideRow;        // guide table row (two texture rows per guide)
    public int[] Cycle = [];    // sources applied cyclically to consecutive strips
}

/// <summary>Individual Bézier strip: any cubic (may turn back and cross itself), own width, source = id mod sources.</summary>
public sealed class BezStrip
{
    public (double X, double Y)[] Ctrl = new (double, double)[4];
    public double Width;
    public int Version;
    public (double X, double Y)[] Pts = [];
    public double MinX, MinY, MaxX, MaxY; // bounding box of Pts (canvas px)
}

/// <summary>Timing and extent of the last Bézier bake (preview).</summary>
public sealed class BakeStats
{
    public double DistMs, PackMs;
    public bool Full;
    public long PackedPixels;
    public List<SKRectI> Dirty = []; // region px rectangles repacked (when not Full), for a partial GPU upload
}

/// <summary>Static count of texture reads emitted in the scene shader (upper bound: every conditional taken).</summary>
public sealed class SampleCount
{
    public int Sources, ShadowAlpha, Order, Guide, BezAtlas;
    public int CpuEvalSites; // every eval call site, each srcSel branch counted: Skia's CPU raster pipeline runs all of them
    public int Total => Sources + ShadowAlpha + Order + Guide + BezAtlas;

    public JsonObject ToJson() => new()
    {
        ["upperBoundPerPixel"] = Total,
        ["sourceColor"] = Sources,
        ["shadowAlpha"] = ShadowAlpha,
        ["orderMap"] = Order,
        ["guideTable"] = Guide,
        ["bezAtlas"] = BezAtlas,
        ["cpuEvalSites"] = CpuEvalSites,
        ["note"] = "upperBoundPerPixel: texture reads with every conditional taken and one source per selection (GPU); " +
                   "cpuEvalSites: all child eval sites incl. every selection branch (Skia CPU raster pipeline does not skip untaken branches)",
    };
}

/// <summary>
/// One G0 scene: N strip sets with N sources (each set cycles 2 sources), gap, drop shadow scaled by the caster's
/// alpha, and 4 overlapping individual Bézier strips baked into 2 layer atlases. One SkSL shader renders it on CPU
/// (tiles) and GPU (preview); all layers are composited bottom-up with premultiplied alpha.
/// </summary>
public sealed class Scene
{
    public const int GuideTableN = 4096;
    public const int MaxBezSegments = 64;
    public const int MaxBezLayers = 4; // layers per pixel in the two atlases (2 per atlas)
    public const int AlphaSource = 1; // proxy with an alpha channel
    public const int EdgeSource = 0;  // proxy rotated and shrunk so its edge crosses the canvas

    public int Sets;
    public int CanvasW, CanvasH;
    public double L => Math.Max(CanvasW, CanvasH);
    public StripSet[] Set = [];
    public SKImage[] Sources = [];
    public double[][] SrcTransform = []; // per source: 2x3 canvas->source px, row-major
    public (double PanX, double PanY, double Rot, double Zoom)[] SrcBase = [];
    public double GapScale = 1.0;        // multiplies gap; 0 = gap off
    public double ShadowDx, ShadowDy, ShadowBlur, ShadowOpacity;
    public bool ShadowOn = true;
    public float[] Background = [0, 0, 0, 0]; // linear, premultiplied
    public BezStrip[] Bez = [];
    public SampleCount Samples = new();
    /// <summary>--opaque: opaque sources, none with its edge in view, clamped source sampling, no shadow alpha reads.</summary>
    public bool Opaque;
    /// <summary>Per-tile shader: each CPU tile uses the variant with only the Bézier layers of strips that reach it.</summary>
    public bool PerTileShader;
    public readonly long[] TilesByLayers = new long[MaxBezLayers + 1];

    public SKImage OrderMap = null!;
    public SKImage GuideTable = null!;
    SKRuntimeEffect _effect = null!;
    readonly Dictionary<int, (SKRuntimeEffect effect, SampleCount count)> _variants = [];

    public static readonly string[] PatternNames = ["plain1x1", "twill2x1", "twill2x2", "basket2x2", "satin5"];

    /// <param name="opaque">--opaque: pass proxies from <see cref="MakeProxies"/> with opaque = true</param>
    public static Scene Create(int sets, int canvasW, int canvasH, SKImage[] sources, bool opaqueBackground, int bezStrips = 4, bool opaque = false)
    {
        var s = new Scene { Sets = sets, CanvasW = canvasW, CanvasH = canvasH, Sources = sources.Take(sets).ToArray(), Opaque = opaque };
        double L = s.L;
        var all = new[]
        {
            new StripSet { Kind = StripKind.Straight, AngleRad = Deg(30), Pitch = 0.050 * L, Width = 0.85 * 0.050 * L },
            new StripSet { Kind = StripKind.Sine, AngleRad = Deg(120), Pitch = 0.060 * L, Width = 0.80 * 0.060 * L,
                           Amp = 0.010 * L, Omega = 2 * Math.PI / (0.15 * L), SinPhase = 0.3 },
            new StripSet { Kind = StripKind.Guide, AngleRad = Deg(75), Pitch = 0.055 * L, Width = 0.82 * 0.055 * L, GuideRow = 0 },
            new StripSet { Kind = StripKind.Straight, AngleRad = Deg(-45), Pitch = 0.045 * L, Width = 0.75 * 0.045 * L, Phase = 0.01 * L },
        };
        s.Set = all.Take(sets).ToArray();
        for (int k = 0; k < sets; k++) s.Set[k].Cycle = [k, (k + 1) % sets];
        s.ShadowDx = 0.004 * L; s.ShadowDy = 0.006 * L; s.ShadowBlur = 0.006 * L; s.ShadowOpacity = 0.5;
        s.Background = opaqueBackground ? [0.18f, 0.18f, 0.18f, 1f] : [0, 0, 0, 0];

        // 4 overlapping strips; strip 2 loops over itself. Width >= 2 * (blur + offset).
        (double, double)[][] ctrl =
        [
            [(0.05, 0.20), (0.40, 1.10), (0.60, -0.10), (0.95, 0.80)],
            [(0.10, 0.85), (0.35, 0.10), (0.70, 0.20), (0.92, 0.95)],
            [(0.20, 0.50), (0.90, 0.10), (0.90, 0.90), (0.35, 0.40)],
            [(0.50, 0.02), (0.30, 0.45), (0.75, 0.55), (0.55, 0.98)],
        ];
        double[] widths = [0.035, 0.032, 0.030, 0.034];
        s.Bez = new BezStrip[Math.Clamp(bezStrips, 0, MaxBezLayers)];
        for (int i = 0; i < s.Bez.Length; i++)
        {
            s.Bez[i] = new BezStrip { Width = widths[i] * L };
            for (int c = 0; c < 4; c++) s.Bez[i].Ctrl[c] = (ctrl[i][c].Item1 * canvasW, ctrl[i][c].Item2 * canvasH);
            s.RebuildBez(i);
        }

        s.SrcBase = new (double, double, double, double)[sets];
        s.SrcTransform = new double[sets][];
        for (int k = 0; k < sets; k++)
        {
            s.SrcBase[k] = k == EdgeSource && !opaque ? (0.04 * L, -0.03 * L, Deg(17), 0.80) : (0.0, 0.0, Deg(k * 4 - 6), 1.05 + 0.03 * k);
            var b = s.SrcBase[k];
            s.SetSourceTransform(k, b.PanX, b.PanY, b.Rot, b.Zoom);
        }
        s.OrderMap = BuildOrderMap(sets);
        s.GuideTable = BuildGuideTable(s, out _);
        s._effect = CompileEffect(s.Set, s.Bez.Length, s.Samples, opaque);
        s._variants[s.Bez.Length] = (s._effect, s.Samples);
        return s;
    }

    static double Deg(double d) => d * Math.PI / 180;

    /// <summary>Source k fills the canvas, then pan (canvas px), rotation and extra zoom.</summary>
    public void SetSourceTransform(int k, double panX, double panY, double rot, double zoom)
    {
        var img = Sources[k];
        double fill = Math.Max((double)CanvasW / img.Width, (double)CanvasH / img.Height) * zoom; // canvas px per source px
        double inv = 1.0 / fill, c = Math.Cos(rot), sn = Math.Sin(rot);
        double cx = CanvasW / 2.0 + panX, cy = CanvasH / 2.0 + panY;
        // src = R(-rot) * (p - center) / fill + srcCenter
        double a = c * inv, b = sn * inv, d = -sn * inv, e = c * inv;
        double sx = img.Width / 2.0, sy = img.Height / 2.0;
        SrcTransform[k] = [a, b, sx - a * cx - b * cy, d, e, sy - d * cx - e * cy];
    }

    // ---------- weave patterns and the order map ----------

    /// <summary>True when strip ia of set a lies over strip ib of set b.</summary>
    public static bool Weave(int pattern, int ia, int ib) => pattern switch
    {
        0 => Mod(ia + ib, 2) == 0,
        1 => Mod(ia + ib, 3) < 2,
        2 => Mod(ia + ib, 4) < 2,
        3 => Mod(ia / 2 + ib / 2 - (ia < 0 ? 1 : 0) - (ib < 0 ? 1 : 0), 2) == 0,
        4 => Mod(2 * ia - ib, 5) != 0,
        _ => throw new ArgumentOutOfRangeException(nameof(pattern)),
    };

    static int Mod(int a, int m) => ((a % m) + m) % m;

    public static int PairIndex(int a, int b) => (a, b) switch
    {
        (0, 1) => 0, (0, 2) => 1, (0, 3) => 2, (1, 2) => 3, (1, 3) => 4, (2, 3) => 5,
        _ => throw new ArgumentException("pair"),
    };

    /// <summary>Atlas 2048x1088: six 512x512 set pairs, then four 512x64 "set x individual strips" blocks.</summary>
    static SKImage BuildOrderMap(int sets)
    {
        const int W = 2048, H = 1088;
        var px = new byte[W * H * 4];
        for (int a = 0; a < sets; a++)
            for (int b = a + 1; b < sets; b++)
            {
                int p = PairIndex(a, b), pattern = p % PatternNames.Length;
                int x0 = (p % 4) * 512, y0 = (p / 4) * 512;
                for (int jb = 0; jb < 512; jb++)
                    for (int ja = 0; ja < 512; ja++)
                    {
                        int o = ((y0 + jb) * W + x0 + ja) * 4;
                        px[o] = Weave(pattern, ja - 256, jb - 256) ? (byte)255 : (byte)0;
                        px[o + 3] = 255;
                    }
            }
        for (int k = 0; k < sets; k++)
            for (int id = 0; id < 64; id++)
                for (int j = 0; j < 512; j++)
                {
                    int o = ((1024 + id) * W + k * 512 + j) * 4;
                    px[o] = Weave(0, j - 256, id) ? (byte)255 : (byte)0;
                    px[o + 3] = 255;
                }
        return RawImage(px, W, H);
    }

    /// <summary>Zero-copy raster image over a pinned array; valid until the array is rewritten.</summary>
    static unsafe SKImage WrapPinned(byte[] pinned, int w, int h)
    {
        var info = new SKImageInfo(w, h, SKColorType.Rgba8888, SKAlphaType.Opaque, null);
        fixed (byte* p = pinned)
        {
            using var pm = new SKPixmap(info, (IntPtr)p, w * 4);
            return SKImage.FromPixels(pm) ?? throw new InvalidOperationException("atlas image");
        }
    }

    public static SKImage RawImage(byte[] rgba, int w, int h)
    {
        var info = new SKImageInfo(w, h, SKColorType.Rgba8888, SKAlphaType.Opaque, null);
        using var data = SKData.CreateCopy(new ReadOnlySpan<byte>(rgba, 0, w * h * 4));
        return SKImage.FromPixels(info, data, w * 4) ?? throw new InvalidOperationException("table image");
    }

    // ---------- guide (Bézier guide line as a function of the along coordinate) ----------

    public double GuideT0 => -Math.Sqrt((double)CanvasW * CanvasW + (double)CanvasH * CanvasH) / 2 - 2;
    public double GuideStep => -2 * GuideT0 / (GuideTableN - 1);

    /// <summary>Exact guide offset and slope at along-coordinate t: a monotone cubic Bézier in (t, offset).</summary>
    public (double v, double dv) GuideExact(double t)
    {
        double t0 = GuideT0, t1 = -t0, A = 0.08 * L;
        // control points (t, y): x is monotone, so solve x(u) = t by bisection then Newton
        double X(double u) => Cubic(t0, t0 + (t1 - t0) * 0.45, t0 + (t1 - t0) * 0.55, t1, u);
        double Y(double u) => Cubic(0, 2.2 * A, -2.2 * A, 0.5 * A, u);
        double lo = 0, hi = 1;
        for (int i = 0; i < 80; i++) { double m = (lo + hi) / 2; if (X(m) < t) lo = m; else hi = m; }
        double u0 = (lo + hi) / 2;
        double dx = CubicD(t0, t0 + (t1 - t0) * 0.45, t0 + (t1 - t0) * 0.55, t1, u0);
        double dy = CubicD(0, 2.2 * A, -2.2 * A, 0.5 * A, u0);
        return (Y(u0), dy / dx);
    }

    static double Cubic(double p0, double p1, double p2, double p3, double u)
    {
        double v = 1 - u;
        return v * v * v * p0 + 3 * v * v * u * p1 + 3 * v * u * u * p2 + u * u * u * p3;
    }

    static double CubicD(double p0, double p1, double p2, double p3, double u)
    {
        double v = 1 - u;
        return 3 * v * v * (p1 - p0) + 6 * v * u * (p2 - p1) + 3 * u * u * (p3 - p2);
    }

    /// <summary>Guide table: row 0 offsets, row 1 slopes (24-bit fixed point). Also returns the quantized values.</summary>
    public static SKImage BuildGuideTable(Scene s, out (double[] pos, double[] slope) quantized)
    {
        int n = GuideTableN;
        var px = new byte[n * 2 * 4];
        var qp = new double[n];
        var qs = new double[n];
        for (int i = 0; i < n; i++)
        {
            var (v, dv) = s.GuideExact(s.GuideT0 + i * s.GuideStep);
            uint kp = Fixed24.EncodePos(v), ks = Fixed24.EncodeSlope(dv);
            Fixed24.Put(px, i, kp);
            Fixed24.Put(px, n + i, ks);
            qp[i] = Fixed24.DecodePos(kp);
            qs[i] = Fixed24.DecodeSlope(ks);
        }
        quantized = (qp, qs);
        return RawImage(px, n, 2);
    }

    public const string GuideSksl = """
        float2 guideAt(float t, float row, float t0, float step, float n) {
            float u = clamp((t - t0) / step, 0.0, n - 1.001);
            float i = floor(u);
            float f = u - i;
            float y0 = 2.0 * row + 0.5;
            float y1 = y0 + 1.0;
            float p0 = decPos(uGuide.eval(float2(i + 0.5, y0)));
            float p1 = decPos(uGuide.eval(float2(i + 1.5, y0)));
            float m0 = decSlope(uGuide.eval(float2(i + 0.5, y1))) * step;
            float m1 = decSlope(uGuide.eval(float2(i + 1.5, y1))) * step;
            float f2 = f * f;
            float f3 = f2 * f;
            float v = (2.0 * f3 - 3.0 * f2 + 1.0) * p0 + (f3 - 2.0 * f2 + f) * m0 + (3.0 * f2 - 2.0 * f3) * p1 + (f3 - f2) * m1;
            float dv = ((6.0 * f2 - 6.0 * f) * p0 + (3.0 * f2 - 4.0 * f + 1.0) * m0 + (6.0 * f - 6.0 * f2) * p1 + (3.0 * f2 - 2.0 * f) * m1) / step;
            return float2(v, dv);
        }
        """;

    // ---------- individual Bézier strips ----------

    public void RebuildBez(int i)
    {
        var b = Bez[i];
        int n = MaxBezSegments;
        var pts = new (double X, double Y)[n + 1];
        for (int j = 0; j <= n; j++)
        {
            double u = (double)j / n;
            pts[j] = (Cubic(b.Ctrl[0].X, b.Ctrl[1].X, b.Ctrl[2].X, b.Ctrl[3].X, u), Cubic(b.Ctrl[0].Y, b.Ctrl[1].Y, b.Ctrl[2].Y, b.Ctrl[3].Y, u));
        }
        b.Pts = pts;
        b.MinX = pts.Min(q => q.X); b.MaxX = pts.Max(q => q.X);
        b.MinY = pts.Min(q => q.Y); b.MaxY = pts.Max(q => q.Y);
        b.Version++;
    }

    /// <summary>Per-strip distance fields of one output region, reused while the region and strip versions match (preview).</summary>
    public sealed class BezCache
    {
        public double Ox = double.NaN, Oy, Scale;
        public int W, H;
        public bool Half;
        public float[][] Dist = [];
        public int[] Versions = [];
        public int Rebuilt;
        // pinned (never moved by the GC): the preview atlases wrap them without a copy, so an atlas image
        // returned by BakeBez must be disposed before the next BakeBez call with the same cache
        public byte[] AtlasA = [], AtlasB = [];
        // per strip and band (index strip * 2 + band): distance-grid rectangles written by the last bake (--bez-dirty)
        public List<SKRectI>[] Footprint = [];
        public BakeStats Last = new();
    }

    const float Far = 30000f;
    const int IdShift = 18;            // 24-bit texel: (id + 1) << 18 | signed edge distance in 1/256 px, biased by 512
    const double EdgeRange = 512.0;
    public const int DirtyTile = 32;   // repack granularity of --bez-dirty, region px
    [ThreadStatic] static float[][]? _tDist;
    [ThreadStatic] static byte[]? _tAtlasA, _tAtlasB;

    double BezMargin(double scale) => Math.Max(ShadowBlur, scale) + 4 * scale;

    /// <summary>
    /// Strips whose layers can be non-empty in the region: polyline bounding box grown by half width + bake margin,
    /// united with the same box moved by the shadow offset (layer at q = p - offset), against the region.
    /// </summary>
    public int[] TouchingStrips(double originX, double originY, double scale, int w, int h)
    {
        var (sdx, sdy) = ShadowOn ? (ShadowDx, ShadowDy) : (0.0, 0.0);
        double rx0 = originX, ry0 = originY, rx1 = originX + w * scale, ry1 = originY + h * scale;
        var list = new List<int>();
        for (int i = 0; i < Bez.Length; i++)
        {
            var b = Bez[i];
            double e = b.Width / 2 + BezMargin(scale) + scale;
            double x0 = Math.Min(b.MinX, b.MinX + sdx) - e, x1 = Math.Max(b.MaxX, b.MaxX + sdx) + e;
            double y0 = Math.Min(b.MinY, b.MinY + sdy) - e, y1 = Math.Max(b.MaxY, b.MaxY + sdy) + e;
            if (x1 >= rx0 && x0 <= rx1 && y1 >= ry0 && y0 <= ry1) list.Add(i);
        }
        return list.ToArray();
    }

    /// <summary>
    /// CPU bake of the individual Bézier strips for one output region (pixel (x,y) centre = origin + (x+0.5)*scale).
    /// Each pixel gets up to 4 layers, in list order: (strip id, half width - distance) at p and at p - shadow offset.
    /// Atlas A holds layers 0-1, atlas B layers 2-3; each atlas has 4 bands of h rows: layer even @p, odd @p, even @q, odd @q.
    /// Only pixels near each segment are evaluated; everything else stays "far" (empty layer).
    /// </summary>
    /// <param name="strips">only these strips (list order kept; ids stay the list indices); null = all.
    /// Exact when the others cannot reach the region (<see cref="TouchingStrips"/>).</param>
    /// <param name="half">--bez-half: distance field on a half-resolution grid, bilinear at packing</param>
    /// <param name="dirty">--bez-dirty (with a cache): only the area a changed strip covered before or covers now
    /// is reset, recomputed and repacked; the rest of the atlases is kept</param>
    public (SKImage A, SKImage B) BakeBez(double originX, double originY, double scale, int w, int h, BezCache? cache = null,
                                          int[]? strips = null, bool half = false, bool dirty = false)
    {
        var clock = Stopwatch.StartNew();
        var stats = new BakeStats();
        if (cache != null) cache.Last = stats;
        strips ??= Enumerable.Range(0, Bez.Length).ToArray();
        int n = strips.Length;
        if (n == 0) { stats.Full = true; return (RawImage(new byte[16], 1, 4), RawImage(new byte[16], 1, 4)); }
        int gw = half ? (w + 1) / 2 : w, gh = half ? (h + 1) / 2 : h;
        double gscale = half ? 2 * scale : scale;
        int plane = gw * gh, count = 2 * plane;
        float[][] dist;
        bool[] rebuild = new bool[n];
        bool incremental = false;
        if (cache != null)
        {
            bool same = cache.Ox == originX && cache.Oy == originY && cache.Scale == scale && cache.W == w && cache.H == h
                        && cache.Dist.Length == n && cache.Half == half;
            if (!same)
            {
                cache.Ox = originX; cache.Oy = originY; cache.Scale = scale; cache.W = w; cache.H = h; cache.Half = half;
                cache.Dist = Enumerable.Range(0, n).Select(_ => new float[count]).ToArray();
                cache.Versions = Enumerable.Repeat(-1, n).ToArray();
                cache.Footprint = Enumerable.Range(0, 2 * n).Select(_ => new List<SKRectI>()).ToArray();
            }
            incremental = same && dirty;
            dist = cache.Dist;
            for (int j = 0; j < n; j++)
            {
                rebuild[j] = cache.Versions[j] != Bez[strips[j]].Version;
                if (rebuild[j]) cache.Rebuilt++;
                cache.Versions[j] = Bez[strips[j]].Version;
            }
        }
        else
        {
            if (_tDist == null || _tDist.Length != n || _tDist[0].Length < count) _tDist = Enumerable.Range(0, n).Select(_ => new float[count]).ToArray();
            dist = _tDist;
            Array.Fill(rebuild, true);
        }
        stats.Full = !incremental;

        double margin = BezMargin(scale);
        // half grid: also evaluate the neighbours a full-resolution pixel interpolates from
        double gridExtra = half ? 1.5 * gscale : 0;
        var (sdx, sdy) = ShadowOn ? (ShadowDx, ShadowDy) : (0.0, 0.0);
        int tilesX = (w + DirtyTile - 1) / DirtyTile, tilesY = (h + DirtyTile - 1) / DirtyTile;
        var mask = incremental ? new bool[tilesX * tilesY] : null;
        void Mark(SKRectI r) // grid rectangle (inclusive) -> dirty region tiles
        {
            int x0 = half ? 2 * r.Left - 1 : r.Left, x1 = half ? 2 * r.Right + 2 : r.Right;
            int y0 = half ? 2 * r.Top - 1 : r.Top, y1 = half ? 2 * r.Bottom + 2 : r.Bottom;
            x0 = Math.Max(0, x0) / DirtyTile; x1 = Math.Min(w - 1, x1) / DirtyTile;
            y0 = Math.Max(0, y0) / DirtyTile; y1 = Math.Min(h - 1, y1) / DirtyTile;
            for (int ty = y0; ty <= y1; ty++)
                for (int tx = x0; tx <= x1; tx++) mask![ty * tilesX + tx] = true;
        }
        var jobs = Enumerable.Range(0, n * 2).Where(j => rebuild[j / 2]).ToArray();
        // export tiles are already rendered in parallel: nested parallel loops there make the pool inject threads,
        // each with its own [ThreadStatic] buffers, so the tile bake runs sequentially
        var po = new ParallelOptions { MaxDegreeOfParallelism = cache != null ? -1 : 1 };
        Parallel.ForEach(jobs, po, job =>
        {
            int j = job / 2, layer = job % 2;
            var strip = Bez[strips[j]];
            var d = dist[j];
            int rowBase = layer * gh;
            List<SKRectI>? foot = cache?.Footprint[job];
            if (!incremental) Array.Fill(d, Far, rowBase * gw, plane);
            else
            {
                foreach (var r in foot!)
                {
                    for (int y = r.Top; y <= r.Bottom; y++) Array.Fill(d, Far, (rowBase + y) * gw + r.Left, r.Right - r.Left + 1);
                    Mark(r);
                }
            }
            foot?.Clear();
            double offX = layer == 0 ? 0 : sdx, offY = layer == 0 ? 0 : sdy;
            double reach = strip.Width / 2 + margin + gridExtra;
            var pts = strip.Pts;
            for (int s = 0; s + 1 < pts.Length; s++)
            {
                var (ax, ay) = pts[s];
                var (bx, by) = pts[s + 1];
                double x0 = Math.Min(ax, bx) - reach + offX, x1 = Math.Max(ax, bx) + reach + offX;
                double y0 = Math.Min(ay, by) - reach + offY, y1 = Math.Max(ay, by) + reach + offY;
                int px0 = Math.Max(0, (int)Math.Floor((x0 - originX) / gscale - 0.5)), px1 = Math.Min(gw - 1, (int)Math.Ceiling((x1 - originX) / gscale - 0.5));
                int py0 = Math.Max(0, (int)Math.Floor((y0 - originY) / gscale - 0.5)), py1 = Math.Min(gh - 1, (int)Math.Ceiling((y1 - originY) / gscale - 0.5));
                if (px0 > px1 || py0 > py1) continue;
                var rect = new SKRectI(px0, py0, px1, py1);
                foot?.Add(rect);
                if (incremental) Mark(rect);
                double abx = bx - ax, aby = by - ay, l2 = Math.Max(abx * abx + aby * aby, 1e-9);
                for (int y = py0; y <= py1; y++)
                {
                    double qy = originY + (y + 0.5) * gscale - offY;
                    int row = (rowBase + y) * gw;
                    for (int x = px0; x <= px1; x++)
                    {
                        double qx = originX + (x + 0.5) * gscale - offX;
                        double t = Math.Clamp(((qx - ax) * abx + (qy - ay) * aby) / l2, 0, 1);
                        double dx = qx - ax - abx * t, dy = qy - ay - aby * t;
                        float dd = (float)Math.Sqrt(dx * dx + dy * dy);
                        if (dd < d[row + x]) d[row + x] = dd;
                    }
                }
            }
        });
        stats.DistMs = clock.Elapsed.TotalMilliseconds;

        int atlasBytes = w * 4 * h * 4;
        byte[] A, B;
        if (cache != null)
        {
            if (cache.AtlasA.Length != atlasBytes)
            {
                cache.AtlasA = GC.AllocateUninitializedArray<byte>(atlasBytes, pinned: true);
                cache.AtlasB = GC.AllocateUninitializedArray<byte>(atlasBytes, pinned: true);
            }
            A = cache.AtlasA; B = cache.AtlasB;
        }
        else
        {
            if (_tAtlasA == null || _tAtlasA.Length < atlasBytes) { _tAtlasA = new byte[atlasBytes]; _tAtlasB = new byte[atlasBytes]; }
            A = _tAtlasA; B = _tAtlasB!;
        }
        var halfW = strips.Select(i => Bez[i].Width / 2).ToArray();
        var ids = strips;
        float reachF = (float)margin;
        if (!incremental)
        {
            Parallel.For(0, h, po, y => PackRow(y, 0, w));
            stats.PackedPixels = (long)w * h;
        }
        else
        {
            var tiles = Enumerable.Range(0, mask!.Length).Where(i => mask[i]).ToArray();
            Parallel.ForEach(tiles, po, ti =>
            {
                int x0 = ti % tilesX * DirtyTile, y0 = ti / tilesX * DirtyTile;
                int x1 = Math.Min(w, x0 + DirtyTile), y1 = Math.Min(h, y0 + DirtyTile);
                for (int y = y0; y < y1; y++) PackRow(y, x0, x1);
            });
            // upload rectangles: per tile row, one run per group of consecutive dirty tiles
            for (int ty = 0; ty < tilesY; ty++)
                for (int tx = 0; tx < tilesX; tx++)
                {
                    if (!mask[ty * tilesX + tx]) continue;
                    int t0 = tx;
                    while (tx + 1 < tilesX && mask[ty * tilesX + tx + 1]) tx++;
                    var r = new SKRectI(t0 * DirtyTile, ty * DirtyTile, Math.Min(w, (tx + 1) * DirtyTile), Math.Min(h, (ty + 1) * DirtyTile));
                    stats.Dirty.Add(r);
                    stats.PackedPixels += (long)r.Width * r.Height;
                }
        }
        stats.PackMs = clock.Elapsed.TotalMilliseconds - stats.DistMs;
        return cache != null ? (WrapPinned(A, w, 4 * h), WrapPinned(B, w, 4 * h)) : (RawImage(A, w, 4 * h), RawImage(B, w, 4 * h));

        void PackRow(int y, int xa, int xb)
        {
            for (int band = 0; band < 2; band++)
                for (int x = xa; x < xb; x++)
                {
                    int src = (band * h + y) * w + x, layer = 0;
                    for (int j = 0; j < n; j++)
                    {
                        float dd = half ? Interp(dist[j], band, x, y) : dist[j][src];
                        if (dd >= halfW[j] + reachF) continue;
                        if (layer >= MaxBezLayers) throw new InvalidOperationException("more than 4 Bézier layers in a pixel (spike limit)");
                        double v = Math.Clamp(halfW[j] - dd, -EdgeRange, EdgeRange - 1.0 / 256);
                        uint k = ((uint)(ids[j] + 1) << IdShift) | (uint)Math.Round((v + EdgeRange) * 256);
                        PutLayer(layer, band, y, x, k);
                        layer++;
                    }
                    for (; layer < MaxBezLayers; layer++) PutLayer(layer, band, y, x, 0); // texel 0 = empty layer
                }
        }

        // full-resolution pixel x has its centre at grid coordinate x/2 - 1/4; far if any neighbour is far
        float Interp(float[] d, int band, int x, int y)
        {
            double ux = x * 0.5 - 0.25, uy = y * 0.5 - 0.25;
            int x0 = (int)Math.Floor(ux), y0 = (int)Math.Floor(uy);
            double fx = ux - x0, fy = uy - y0;
            if (x0 < 0) { x0 = 0; fx = 0; }
            if (y0 < 0) { y0 = 0; fy = 0; }
            int x1 = Math.Min(x0 + 1, gw - 1), y1 = Math.Min(y0 + 1, gh - 1);
            int r0 = (band * gh + y0) * gw, r1 = (band * gh + y1) * gw;
            float a = d[r0 + x0], b = d[r0 + x1], c = d[r1 + x0], e = d[r1 + x1];
            if (a >= Far || b >= Far || c >= Far || e >= Far) return Far;
            return (float)((a * (1 - fx) + b * fx) * (1 - fy) + (c * (1 - fx) + e * fx) * fy);
        }

        void PutLayer(int layer, int band, int y, int x, uint k)
        {
            var dst = layer < 2 ? A : B;
            int row = (band * 2 + (layer & 1)) * h + y;
            Fixed24.Put(dst, row * w + x, k);
        }
    }

    // ---------- shader ----------

    static SKRuntimeEffect CompileEffect(StripSet[] sets, int bezLayers, SampleCount count, bool opaque)
    {
        string src = BuildSksl(sets, bezLayers, count, opaque);
        var effect = SKRuntimeEffect.CreateShader(src, out var errors);
        if (effect == null) throw new InvalidOperationException("SkSL compile failed: " + errors + "\n" + src);
        return effect;
    }

    /// <summary>Effect and sample count for a shader with the given number of Bézier layers (compiled once, then cached).</summary>
    public (SKRuntimeEffect effect, SampleCount count) Variant(int bezLayers)
    {
        lock (_variants)
        {
            if (!_variants.TryGetValue(bezLayers, out var v))
            {
                var c = new SampleCount();
                v = (CompileEffect(Set, bezLayers, c, Opaque), c);
                _variants[bezLayers] = v;
            }
            return v;
        }
    }

    /// <param name="opaque">--opaque: sources are opaque, so the shadow is not scaled by the caster's alpha (no reads)</param>
    public static string BuildSksl(StripSet[] sets, int bezLayers, SampleCount count, bool opaque = false)
    {
        int n = sets.Length, nl = n + bezLayers; // layers: sets 0..n-1, Bézier layers n..n+bezLayers-1
        bool IsBez(int k) => k >= n;
        var sb = new StringBuilder();
        sb.AppendLine("""
            uniform float2 uOrigin;
            uniform float uScale;
            uniform float4 uBg;
            uniform float4 uShadow;
            uniform float uBezH;
            uniform shader uOrder;
            uniform shader uGuide;
            uniform shader uBezA;
            uniform shader uBezB;
            """);
        for (int k = 0; k < n; k++)
            sb.AppendLine($"uniform float4 uA{k}; uniform float4 uB{k}; uniform float4 uC{k}; uniform float4 uD{k}; uniform float3 uM{k}0; uniform float3 uM{k}1; uniform shader uSrc{k};");
        sb.AppendLine(Fixed24.Sksl);
        sb.AppendLine(GuideSksl);
        sb.AppendLine("""
            float3 toLin(float3 c) { return mix(c / 12.92, pow((c + 0.055) / 1.055, float3(2.4)), step(0.04045, c)); }
            float3 toSrgb(float3 c) { c = max(c, float3(1e-7)); return mix(c * 12.92, 1.055 * pow(c, float3(1.0 / 2.4)) - 0.055, step(0.0031308, c)); }
            float4 lin4(float4 c) { float3 u = c.a > 0.0 ? c.rgb / c.a : float3(0.0); return float4(toLin(u) * c.a, c.a); }
            float overPair(float x0, float y0, float ia, float ib) {
                float2 t = float2(x0 + mod(ia + 256.0, 512.0) + 0.5, y0 + mod(ib + 256.0, 512.0) + 0.5);
                return uOrder.eval(t).r > 0.5 ? 1.0 : 0.0;
            }
            float overBez(float k, float ia, float id) {
                float2 t = float2(k * 512.0 + mod(ia + 256.0, 512.0) + 0.5, 1024.0 + id + 0.5);
                return uOrder.eval(t).r > 0.5 ? 1.0 : 0.0;
            }
            float2 bezAt(half4 c) {
                float k = dec24(c);
                float id1 = floor(k / 262144.0);
                return float2(id1 - 1.0, (k - id1 * 262144.0) * (1.0 / 256.0) - 512.0);
            }
            """);
        // srcSel: one source read, chosen by index (only the taken branch samples)
        sb.AppendLine("float4 srcSel(float s, float2 p) {");
        sb.AppendLine("    float3 ph = float3(p, 1.0);");
        sb.AppendLine("    float4 c = float4(0.0);");
        for (int k = 0; k < n; k++)
        {
            string cond = k == 0 ? "if (s < 0.5)" : k == n - 1 ? "else" : $"else if (s < {k}.5)";
            sb.AppendLine($"    {cond} {{ c = float4(uSrc{k}.eval(float2(dot(uM{k}0, ph), dot(uM{k}1, ph)))); }}");
        }
        sb.AppendLine("    return c;");
        sb.AppendLine("}");
        // a set's strip reads one of its two cycle sources
        for (int k = 0; k < n; k++)
        {
            int a = sets[k].Cycle[0], b = sets[k].Cycle[1];
            sb.AppendLine($"float4 srcSet{k}(float idx, float2 p) {{");
            sb.AppendLine("    float3 ph = float3(p, 1.0);");
            sb.AppendLine("    float4 c = float4(0.0);");
            sb.AppendLine($"    if (mod(idx, 2.0) < 0.5) {{ c = float4(uSrc{a}.eval(float2(dot(uM{a}0, ph), dot(uM{a}1, ph)))); }}");
            sb.AppendLine($"    else {{ c = float4(uSrc{b}.eval(float2(dot(uM{b}0, ph), dot(uM{b}1, ph)))); }}");
            sb.AppendLine("    return c;");
            sb.AppendLine("}");
        }

        for (int k = 0; k < n; k++)
        {
            var st = sets[k];
            sb.AppendLine($"float2 geo{k}(float2 q) {{");
            sb.AppendLine($"    float2 r = q - uA{k}.zw;");
            sb.AppendLine($"    float s = dot(r, uA{k}.xy);");
            sb.AppendLine($"    float t = dot(r, float2(-uA{k}.y, uA{k}.x));");
            switch (st.Kind)
            {
                case StripKind.Straight:
                    sb.AppendLine("    float disp = 0.0; float slope = 0.0;");
                    break;
                case StripKind.Sine:
                    sb.AppendLine($"    float ang = uC{k}.y * t + uC{k}.z; float disp = uC{k}.x * sin(ang); float slope = uC{k}.x * uC{k}.y * cos(ang);");
                    break;
                case StripKind.Guide:
                    sb.AppendLine($"    float2 g = guideAt(t, uC{k}.w, uD{k}.x, uD{k}.y, uD{k}.z); float disp = g.x; float slope = g.y;");
                    break;
            }
            sb.AppendLine($"    float sc = s - disp - uB{k}.z;");
            sb.AppendLine($"    float idx = floor(sc / uB{k}.x + 0.5);");
            sb.AppendLine($"    float loc = sc - idx * uB{k}.x;");
            sb.AppendLine($"    float d = (uB{k}.y - abs(loc)) / sqrt(1.0 + slope * slope);");
            sb.AppendLine("    return float2(idx, d);");
            sb.AppendLine("}");
        }
        // colour of layer k at point pt: sets cycle two sources by strip number, Bézier strips use id mod sources
        string Src(int k, string idx, string pt)
        {
            count.CpuEvalSites += IsBez(k) ? n : 2;
            return IsBez(k) ? $"srcSel(mod({idx}, {n}.0), {pt})" : $"srcSet{k}({idx}, {pt})";
        }

        sb.AppendLine("half4 main(float2 xy) {");
        sb.AppendLine("    float2 p = uOrigin + xy * uScale;");
        sb.AppendLine("    float2 q = p - uShadow.xy;");
        sb.AppendLine("    float aa = uScale;");
        sb.AppendLine("    float blur = max(uShadow.z, aa);");
        sb.AppendLine("    float br = 0.5 * uShadow.z;");
        for (int k = 0; k < n; k++)
        {
            sb.AppendLine($"    float2 g{k} = geo{k}(p); float2 h{k} = geo{k}(q);");
            if (sets[k].Kind == StripKind.Guide) { count.Guide += 8; count.CpuEvalSites += 8; }
            sb.AppendLine($"    float cov{k} = clamp(g{k}.y / aa + 0.5, 0.0, 1.0);");
            sb.AppendLine($"    float sh{k} = clamp(h{k}.y / blur + 0.5, 0.0, 1.0) * uShadow.w;");
        }
        for (int l = 0; l < bezLayers; l++)
        {
            int k = n + l;
            string tex = l < 2 ? "uBezA" : "uBezB";
            int bandP = l & 1, bandQ = 2 + (l & 1);
            sb.AppendLine($"    float2 g{k} = bezAt({tex}.eval(xy + float2(0.0, {bandP}.0 * uBezH))); float2 h{k} = bezAt({tex}.eval(xy + float2(0.0, {bandQ}.0 * uBezH)));");
            count.BezAtlas += 2;
            count.CpuEvalSites += 2;
            sb.AppendLine($"    float cov{k} = g{k}.x >= 0.0 ? clamp(g{k}.y / aa + 0.5, 0.0, 1.0) : 0.0;");
            sb.AppendLine($"    float sh{k} = h{k}.x >= 0.0 ? clamp(h{k}.y / blur + 0.5, 0.0, 1.0) * uShadow.w : 0.0;");
        }
        // over relation of layer a (strip ia) against layer b (strip ib)
        string O(int a, int b, string ia, string ib)
        {
            if (IsBez(a) && IsBez(b)) return $"({ia} > {ib} ? 1.0 : 0.0)"; // list order: later strip on top
            count.Order++;
            count.CpuEvalSites++;
            if (IsBez(a)) return $"(1.0 - overBez({b}.0, {ib}, {ia}))";
            if (IsBez(b)) return $"overBez({a}.0, {ia}, {ib})";
            if (a < b)
            {
                int pi = PairIndex(a, b);
                return $"overPair({(pi % 4) * 512}.0, {(pi / 4) * 512}.0, {ia}, {ib})";
            }
            int pj = PairIndex(b, a);
            return $"(1.0 - overPair({(pj % 4) * 512}.0, {(pj / 4) * 512}.0, {ib}, {ia}))";
        }
        for (int a = 0; a < nl; a++)
            for (int b = a + 1; b < nl; b++)
                sb.AppendLine($"    float o{a}_{b} = 0.0; if (cov{a} > 0.0 && cov{b} > 0.0) {{ o{a}_{b} = {O(a, b, $"g{a}.x", $"g{b}.x")}; }} float o{b}_{a} = 1.0 - o{a}_{b};");
        // shadow relation: caster j at q (its strip there) over receiver k at p; same strip as at p -> relation at p
        for (int j = 0; j < nl; j++)
        {
            for (int k = 0; k < nl; k++)
                if (j != k)
                    sb.AppendLine($"    float s{j}_{k} = 0.0; if (sh{j} > 0.0 && cov{k} > 0.0) {{ if (cov{j} > 0.0 && h{j}.x == g{j}.x) {{ s{j}_{k} = o{j}_{k}; }} else {{ s{j}_{k} = {O(j, k, $"h{j}.x", $"g{k}.x")}; }} }}");
            if (opaque) continue; // opaque sources: caster alpha is 1 wherever the caster covers q
            // shadow strength scales with the caster's alpha at the shifted point; read only when it shades something
            var shades = string.Join(" + ", Enumerable.Range(0, nl).Where(k => k != j).Select(k => $"s{j}_{k}"));
            var taps = string.Join(" + ", new[] { "-br, -br", "br, -br", "-br, br", "br, br" }.Select(o => Src(j, $"h{j}.x", $"q + float2({o})") + ".a"));
            sb.AppendLine($"    if ({shades} > 0.0) {{ sh{j} *= 0.25 * ({taps}); }}");
            count.ShadowAlpha += 4;
        }

        // order: wins among covering layers, tie -> lower layer number on top; Bézier layers forced into list order
        for (int k = 0; k < nl; k++)
        {
            var wins = string.Join(" + ", Enumerable.Range(0, nl).Where(j => j != k).Select(j => $"(cov{j} > 0.0 ? o{k}_{j} : 0.0)"));
            sb.AppendLine($"    float key{k} = cov{k} > 0.0 ? ({wins}) * 8.0 + {7 - k}.0 : -1.0;");
        }
        sb.AppendLine("    float prevB = -1.0;");
        for (int k = n; k < nl; k++)
            sb.AppendLine($"    if (key{k} >= 0.0) {{ key{k} = max(key{k}, prevB + 0.25); prevB = key{k}; }}");
        for (int k = 0; k < nl; k++)
        {
            var below = string.Join(" + ", Enumerable.Range(0, nl).Where(j => j != k).Select(j => $"(key{j} >= 0.0 && key{j} < key{k} ? 1.0 : 0.0)"));
            sb.AppendLine($"    float pos{k} = {below};");
            var shadow = string.Join(" * ", Enumerable.Range(0, nl).Where(j => j != k).Select(j => $"(1.0 - sh{j} * s{j}_{k})"));
            sb.AppendLine($"    float lit{k} = {shadow};");
        }
        for (int k = 0; k < nl; k++)
        {
            sb.AppendLine($"    float4 c{k} = float4(0.0);");
            sb.AppendLine($"    if (cov{k} > 0.0) {{ c{k} = lin4({Src(k, $"g{k}.x", "p")}); c{k} = float4(c{k}.rgb * lit{k}, c{k}.a) * cov{k}; }}");
            count.Sources++;
        }
        sb.AppendLine("    float4 o = uBg;");
        // pos is unique among covered layers; uncovered layers have zero colour, so selecting by sum is exact
        for (int pos = 0; pos < nl; pos++)
        {
            var sel = string.Join(" + ", Enumerable.Range(0, nl).Select(k => $"c{k} * (pos{k} == {pos}.0 ? 1.0 : 0.0)"));
            sb.AppendLine($"    float4 l{pos} = {sel}; o = l{pos} + o * (1.0 - l{pos}.a);");
        }
        sb.AppendLine("    if (o.a > 0.0) { o.rgb = toSrgb(o.rgb / o.a) * o.a; }");
        sb.AppendLine("    return half4(o);");
        sb.AppendLine("}");
        return sb.ToString();
    }

    /// <summary>Shader for an output region whose pixel (0,0) maps to canvas (originX, originY), scale canvas px per output px.</summary>
    /// <param name="owned">receives the child shaders; the caller disposes them after drawing (otherwise they keep
    /// native image memory alive until the GC finalizes them)</param>
    /// <param name="bezLayers">shader variant (Bézier layers read); null = all strips</param>
    public SKShader MakeShader(double originX, double originY, double scale, (SKImage A, SKImage B) bez, int regionH, List<IDisposable> owned,
                               SKImage[]? gpuSources = null, SKImage? orderMap = null, SKImage? guide = null, int? bezLayers = null)
    {
        var effect = bezLayers is int bl && bl != Bez.Length ? Variant(bl).effect : _effect;
        var u = new SKRuntimeEffectUniforms(effect);
        u["uOrigin"] = new[] { (float)originX, (float)originY };
        u["uScale"] = (float)scale;
        u["uBg"] = Background;
        u["uShadow"] = ShadowOn
            ? new[] { (float)ShadowDx, (float)ShadowDy, (float)ShadowBlur, (float)ShadowOpacity }
            : new[] { 0f, 0f, 1f, 0f };
        u["uBezH"] = (float)regionH;
        double cx = CanvasW / 2.0, cy = CanvasH / 2.0;
        for (int k = 0; k < Sets; k++)
        {
            var st = Set[k];
            double gap = st.Pitch - st.Width;
            double width = st.Pitch - gap * GapScale;
            u[$"uA{k}"] = new[] { (float)Math.Cos(st.AngleRad), (float)Math.Sin(st.AngleRad), (float)cx, (float)cy };
            u[$"uB{k}"] = new[] { (float)st.Pitch, (float)(width / 2), (float)st.Phase, 0f };
            u[$"uC{k}"] = new[] { (float)st.Amp, (float)st.Omega, (float)st.SinPhase, (float)st.GuideRow };
            u[$"uD{k}"] = new[] { (float)GuideT0, (float)GuideStep, (float)GuideTableN, 0f };
            var m = SrcTransform[k];
            u[$"uM{k}0"] = new[] { (float)m[0], (float)m[1], (float)m[2] };
            u[$"uM{k}1"] = new[] { (float)m[3], (float)m[4], (float)m[5] };
        }
        var c = new SKRuntimeEffectChildren(effect);
        var nearest = new SKSamplingOptions(SKFilterMode.Nearest, SKMipmapMode.None);
        var linear = new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.None);
        SKShader Own(SKShader sh) { owned.Add(sh); return sh; }
        c["uOrder"] = Own((orderMap ?? OrderMap).ToShader(SKShaderTileMode.Clamp, SKShaderTileMode.Clamp, nearest));
        c["uGuide"] = Own((guide ?? GuideTable).ToShader(SKShaderTileMode.Clamp, SKShaderTileMode.Clamp, nearest));
        c["uBezA"] = Own(bez.A.ToShader(SKShaderTileMode.Clamp, SKShaderTileMode.Clamp, nearest));
        c["uBezB"] = Own(bez.B.ToShader(SKShaderTileMode.Clamp, SKShaderTileMode.Clamp, nearest));
        for (int k = 0; k < Sets; k++)
        {
            // --opaque: clamped sampling keeps the source covering the view in motion and at shadow taps past the canvas
            var tile = Opaque ? SKShaderTileMode.Clamp : SKShaderTileMode.Decal;
            c[$"uSrc{k}"] = Own((gpuSources?[k] ?? Sources[k]).ToShader(tile, tile, linear));
        }
        return effect.ToShader(u, c);
    }

    /// <summary>Renders a canvas region on the CPU into a new raster surface (8-bit or F32, premultiplied).</summary>
    public byte[] RenderCpu(int originX, int originY, int w, int h, bool f32, byte[]? dest = null) =>
        RenderCpu(originX, originY, 1.0, w, h, f32, dest);

    /// <param name="perTile">null = <see cref="PerTileShader"/>; true: shader variant with only the strips reaching this region</param>
    /// <param name="bezHalf">half-resolution Bézier distance field (--bez-half)</param>
    public byte[] RenderCpu(double originX, double originY, double scale, int w, int h, bool f32, byte[]? dest = null,
                            bool? perTile = null, bool bezHalf = false)
    {
        var info = new SKImageInfo(w, h, f32 ? SKColorType.RgbaF32 : SKColorType.Rgba8888, SKAlphaType.Premul, null);
        using var surface = SKSurface.Create(info) ?? throw new InvalidOperationException("raster surface");
        int[]? strips = perTile ?? PerTileShader ? TouchingStrips(originX, originY, scale, w, h) : null;
        int layers = strips == null ? Bez.Length : Math.Min(strips.Length, MaxBezLayers);
        if (strips != null) Interlocked.Increment(ref TilesByLayers[layers]);
        var bez = BakeBez(originX, originY, scale, w, h, null, strips, bezHalf);
        var owned = new List<IDisposable>();
        try
        {
            using var shader = MakeShader(originX, originY, scale, bez, h, owned, bezLayers: layers);
            using var paint = new SKPaint { Shader = shader, BlendMode = SKBlendMode.Src };
            surface.Canvas.DrawRect(0, 0, w, h, paint);
        }
        finally
        {
            foreach (var o in owned) o.Dispose();
            bez.A.Dispose(); bez.B.Dispose();
        }
        var bytes = dest != null && dest.LongLength >= info.BytesSize64 ? dest : new byte[info.BytesSize64];
        unsafe
        {
            fixed (byte* ptr = bytes)
                if (!surface.ReadPixels(info, (IntPtr)ptr, info.RowBytes, 0, 0)) throw new InvalidOperationException("read pixels");
        }
        return bytes;
    }

    /// <summary>
    /// 8-bit CPU render of a whole region with one bake and one shader, drawn in parallel bands (the shader sees
    /// region coordinates through a translation, so the result equals a single draw). Used for ΔE checks.
    /// </summary>
    public byte[] RenderCpuWhole(double originX, double originY, double scale, int w, int h, bool bezHalf)
    {
        const int Rows = 32;
        var bez = BakeBez(originX, originY, scale, w, h, null, null, bezHalf);
        var owned = new List<IDisposable>();
        var outPx = new byte[(long)w * h * 4];
        try
        {
            using var shader = MakeShader(originX, originY, scale, bez, h, owned);
            Parallel.For(0, (h + Rows - 1) / Rows, band =>
            {
                int y0 = band * Rows, rows = Math.Min(Rows, h - y0);
                var info = new SKImageInfo(w, rows, SKColorType.Rgba8888, SKAlphaType.Premul, null);
                using var surface = SKSurface.Create(info) ?? throw new InvalidOperationException("raster surface");
                using var paint = new SKPaint { Shader = shader, BlendMode = SKBlendMode.Src };
                surface.Canvas.Translate(0, -y0);
                surface.Canvas.DrawRect(0, y0, w, rows, paint);
                unsafe
                {
                    fixed (byte* ptr = &outPx[(long)y0 * w * 4])
                        if (!surface.ReadPixels(info, (IntPtr)ptr, info.RowBytes, 0, 0)) throw new InvalidOperationException("read pixels");
                }
            });
        }
        finally
        {
            foreach (var o in owned) o.Dispose();
            bez.A.Dispose(); bez.B.Dispose();
        }
        return outPx;
    }

    // ---------- procedural proxies ----------

    /// <summary>
    /// Deterministic 8-bit proxy (integer math only, identical on every platform), premultiplied.
    /// Proxy <see cref="AlphaSource"/> has an alpha channel: transparent holes with soft rims and a half-transparent band.
    /// </summary>
    /// <summary>Proxies for sources 0..n-1; opaque (--opaque): no source has an alpha channel.</summary>
    public static SKImage[] MakeProxies(int n, bool opaque = false) =>
        Enumerable.Range(0, n).Select(i => MakeProxy(i, opaque: opaque)).ToArray();

    public static SKImage MakeProxy(int index, int w = 2560, int h = 1920, bool opaque = false)
    {
        var px = new byte[w * h * 4];
        int[][] tint = [[255, 140, 60], [60, 170, 255], [120, 230, 90], [235, 90, 200]];
        var t = tint[index % 4];
        bool withAlpha = index == AlphaSource && !opaque;
        Parallel.For(0, h, y =>
        {
            for (int x = 0; x < w; x++)
            {
                int o = (y * w + x) * 4;
                int gx = x * 255 / w, gy = y * 255 / h;
                int cx = (x % 320) - 160, cy = (y % 320) - 160;
                int ring = ((cx * cx + cy * cy) / (90 + index * 30)) & 31;
                uint hsh = (uint)(x * 73856093) ^ (uint)(y * 19349663) ^ (uint)(index * 83492791);
                hsh = (hsh ^ (hsh >> 13)) * 0x5bd1e995u;
                int noise = (int)((hsh >> 24) & 15) - 8;
                int baseV = (gx + gy) / 2 + ring * 2 + noise;
                int r = Clamp8(baseV * t[0] / 255 + ((x / 160 + y / 160) % 2) * 20);
                int g = Clamp8(baseV * t[1] / 255 + noise);
                int b = Clamp8((255 - baseV) * t[2] / 255 + ring);
                int a = 255;
                if (withAlpha)
                {
                    int ax = (x % 640) - 320, ay = (y % 480) - 240, r2 = ax * ax + ay * ay;
                    const int r0 = 110 * 110, r1 = 190 * 190;
                    a = r2 <= r0 ? 0 : r2 >= r1 ? 255 : (r2 - r0) * 255 / (r1 - r0);
                    if (y >= h * 6 / 10 && y < h * 7 / 10) a = a / 2;
                }
                px[o + 0] = (byte)((r * a + 127) / 255);
                px[o + 1] = (byte)((g * a + 127) / 255);
                px[o + 2] = (byte)((b * a + 127) / 255);
                px[o + 3] = (byte)a;
            }
        });
        var info = new SKImageInfo(w, h, SKColorType.Rgba8888, withAlpha ? SKAlphaType.Premul : SKAlphaType.Opaque, null);
        using var data = SKData.CreateCopy(px);
        return SKImage.FromPixels(info, data, w * 4)!;
    }

    static byte Clamp8(int v) => (byte)Math.Clamp(v, 0, 255);
}
