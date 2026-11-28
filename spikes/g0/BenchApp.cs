using System.Diagnostics;
using System.Globalization;
using System.Text.Json.Nodes;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Media;
using Avalonia.Platform;
using Avalonia.Rendering.SceneGraph;
using Avalonia.Skia;
using Avalonia.Themes.Fluent;
using Avalonia.Threading;
using SkiaSharp;

namespace G0;

/// <summary>Bench variants; all off = the baseline bench.</summary>
public sealed class BenchOptions
{
    public bool Opaque, NoBez, Fill, BezDirty, BezHalf;
    public double MotionScale = 1.0; // < 1: motion and drag frames at this fraction of the resolution
    public bool Scaled => MotionScale < 1.0;

    public string Suffix =>
        (Opaque ? "-opaque" : "") + (NoBez ? "-nobez" : "") + (Fill ? "-fill" : "") +
        (Scaled ? "-ms" + MotionScale.ToString("0.##", CultureInfo.InvariantCulture) : "") +
        (BezDirty ? "-dirty" : "") + (BezHalf ? "-half" : "");

    public JsonObject ToJson() => new()
    {
        ["opaque"] = Opaque, ["nobez"] = NoBez, ["fill"] = Fill, ["motionScale"] = MotionScale,
        ["bezDirty"] = BezDirty, ["bezHalf"] = BezHalf,
    };
}

public static class BenchApp
{
    public static int Sets;
    public static bool Bench, Software;
    public static BenchOptions Opt = new();
    public static string OutDir = "g0-out";
    public static int ExitCode;

    public static int Run(int sets, bool bench, bool software, string outDir, string[] args, BenchOptions? opt = null)
    {
        Sets = Math.Clamp(sets, 2, 4);
        Bench = bench;
        Software = software;
        OutDir = outDir;
        Opt = opt ?? new BenchOptions();
        AppBuilder.Configure<App>()
            .UsePlatformDetect()
            .With(new Win32PlatformOptions
            {
                RenderingMode = software ? [Win32RenderingMode.Software] : [Win32RenderingMode.AngleEgl],
            })
            .With(new X11PlatformOptions
            {
                RenderingMode = software ? [X11RenderingMode.Software] : [X11RenderingMode.Glx, X11RenderingMode.Egl],
            })
            .StartWithClassicDesktopLifetime(args);
        return ExitCode;
    }
}

public sealed class App : Application
{
    public override void Initialize() => Styles.Add(new FluentTheme());

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            var view = new SceneView();
            desktop.MainWindow = new Window
            {
                Title = $"G0 — {BenchApp.Sets} sets{(BenchApp.Software ? " (software)" : "")}{BenchApp.Opt.Suffix}",
                Width = 1366,
                Height = 768,
                WindowState = WindowState.Maximized,
                Background = new SolidColorBrush(Color.FromRgb(30, 30, 30)),
                Content = view,
            };
            view.Finished += () => Dispatcher.UIThread.Post(() => desktop.Shutdown(BenchApp.ExitCode));
        }
        base.OnFrameworkInitializationCompleted();
    }
}

/// <summary>Full-window preview of the scene. In bench mode: 1 s warm-up, 10 s motion, 10 s Bézier drag.</summary>
public sealed class SceneView : Control
{
    public event Action? Finished;
    readonly SceneState _state = new();

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        Tick(TimeSpan.Zero);
    }

    void Tick(TimeSpan _)
    {
        if (_state.Done)
        {
            _state.WriteResults();
            Finished?.Invoke();
            return;
        }
        InvalidateVisual();
        TopLevel.GetTopLevel(this)?.RequestAnimationFrame(Tick);
    }

    public override void Render(DrawingContext context)
    {
        double scaling = TopLevel.GetTopLevel(this)?.RenderScaling ?? 1;
        context.Custom(new SceneDrawOp(new Rect(Bounds.Size), scaling, _state));
    }
}

/// <summary>Bézier atlases of one output region: CPU bake (pinned arrays in the cache) and their GPU copies.</summary>
public sealed class AtlasHolder
{
    public readonly Scene.BezCache Cache = new();
    public (SKImage A, SKImage B)? Raster;
    public SKImage? TexA, TexB;     // full upload per bake
    public SKSurface? SurfA, SurfB; // --bez-dirty: persistent GPU atlases, only repacked rectangles are uploaded
    int _surfW, _surfH;
    public (int w, int h, double scale, double ox, double oy) Key = (-1, -1, 0, 0, 0);

    public void DisposeRaster()
    {
        Raster?.A.Dispose();
        Raster?.B.Dispose();
        Raster = null;
    }

    /// <summary>Sends the last bake to the GPU (followed by a synchronous flush); returns the bytes sent.</summary>
    public unsafe long Upload(GRContext gr, bool dirty)
    {
        var (ra, rb) = Raster!.Value;
        long full = 2L * ra.Width * ra.Height * 4;
        if (!dirty)
        {
            TexA?.Dispose(); TexB?.Dispose();
            TexA = ra.ToTextureImage(gr);
            TexB = rb.ToTextureImage(gr);
            gr.Flush(true, true);
            return full;
        }
        using var paint = new SKPaint { BlendMode = SKBlendMode.Src };
        var st = Cache.Last;
        if (st.Full || SurfA == null || _surfW != ra.Width || _surfH != ra.Height)
        {
            SurfA?.Dispose(); SurfB?.Dispose();
            var info = new SKImageInfo(ra.Width, ra.Height, SKColorType.Rgba8888, SKAlphaType.Premul, null);
            SurfA = SKSurface.Create(gr, false, info) ?? throw new InvalidOperationException("GPU atlas surface");
            SurfB = SKSurface.Create(gr, false, info) ?? throw new InvalidOperationException("GPU atlas surface");
            _surfW = ra.Width; _surfH = ra.Height;
            SurfA.Canvas.DrawImage(ra, 0, 0, paint);
            SurfB.Canvas.DrawImage(rb, 0, 0, paint);
            gr.Flush(true, true);
            return full;
        }
        // repacked rectangles, in each of the 4 bands of both atlases, as zero-copy views of the pinned arrays
        int w = Cache.W, h = Cache.H;
        long bytes = 0;
        var views = new List<SKImage>();
        foreach (var (surf, arr) in new[] { (SurfA, Cache.AtlasA), (SurfB!, Cache.AtlasB) })
            fixed (byte* p = arr)
                foreach (var r in st.Dirty)
                    for (int band = 0; band < 4; band++)
                    {
                        var info = new SKImageInfo(r.Width, r.Height, SKColorType.Rgba8888, SKAlphaType.Opaque, null);
                        using var pm = new SKPixmap(info, (IntPtr)(p + ((long)(band * h + r.Top) * w + r.Left) * 4), w * 4);
                        var img = SKImage.FromPixels(pm) ?? throw new InvalidOperationException("atlas view");
                        views.Add(img);
                        surf.Canvas.DrawImage(img, r.Left, band * h + r.Top, paint);
                        bytes += (long)r.Width * r.Height * 4;
                    }
        gr.Flush(true, true); // the views read the pinned arrays: send them before the next bake rewrites them
        foreach (var v in views) v.Dispose();
        return bytes;
    }
}

/// <summary>One frame's timing split (milliseconds).</summary>
public sealed record FrameRec(double Frame, double Dist, double Pack, double Upload, double Render, int RenderW, int RenderH, long UploadBytes)
{
    public JsonObject ToJson() => new()
    {
        ["frameMs"] = Math.Round(Frame, 3), ["bakeDistCpuMs"] = Math.Round(Dist, 3), ["bakePackCpuMs"] = Math.Round(Pack, 3),
        ["atlasUploadMs"] = Math.Round(Upload, 3), ["gpuRenderMs"] = Math.Round(Render, 3),
        ["renderPixels"] = new JsonArray(RenderW, RenderH), ["atlasUploadMB"] = Math.Round(UploadBytes / 1048576.0, 2),
    };
}

/// <summary>State shared between UI thread and render thread.</summary>
public sealed class SceneState
{
    public const double Warmup = 1.0, MotionEnd = 11.0, BezEnd = 21.0;
    public Scene? Scene;
    public SKImage[]? GpuSources;
    public SKImage? GpuOrder, GpuGuide;
    public readonly AtlasHolder Main = new();
    public AtlasHolder? Settle;
    public SKSurface? Reduced;
    public int BakeCount;
    public readonly List<double> BakeMs = [], DistMs = [], PackMs = [], UploadMs = [], RenderMs = [], MotionRenderMs = [];
    public readonly List<double> PackedFraction = [], UploadMB = [];
    public readonly Stopwatch Clock = new();
    public readonly List<double> MotionMs = [], BezMs = [], MotionInterval = [], BezInterval = [];
    public double LastFrameAt = -1;
    public string Backend = "?";
    public int PixelW, PixelH, DrawnW, DrawnH, ReducedW, ReducedH;
    public (double ox, double oy, double scale, int w, int h) LastFullView;
    public bool MotionSettled, BezSettled;
    public FrameRec? MotionSettle, BezSettle;
    public JsonObject? HalfDeltaE, DirtyCheck;
    public JsonArray? GpuTables;
    public string? Error;
    public volatile bool Done;
    bool _written;

    public SKSurface EnsureReduced(GRContext? gr, int w, int h)
    {
        if (Reduced != null && Reduced.Canvas.DeviceClipBounds.Width == w && Reduced.Canvas.DeviceClipBounds.Height == h) return Reduced;
        Reduced?.Dispose();
        var info = new SKImageInfo(w, h, SKColorType.Rgba8888, SKAlphaType.Premul, null);
        Reduced = (gr != null ? SKSurface.Create(gr, false, info) : SKSurface.Create(info)) ?? throw new InvalidOperationException("reduced surface");
        return Reduced;
    }

    public void WriteResults()
    {
        if (_written || !BenchApp.Bench) return;
        _written = true;
        var opt = BenchApp.Opt;
        var m = Program.Stats(MotionMs);
        var b = Program.Stats(BezMs);
        var mi = Program.Stats(MotionInterval);
        var bi = Program.Stats(BezInterval);
        static double? R(double v) => double.IsNaN(v) ? null : Math.Round(v, 3); // empty phase (very slow frames)
        JsonObject S((double p50, double p95, double max, double mean) s, int n) => new()
        {
            ["frames"] = n, ["p50"] = R(s.p50), ["p95"] = R(s.p95), ["max"] = R(s.max), ["mean"] = R(s.mean),
        };
        JsonObject L(List<double> v) => S(Program.Stats(v), v.Count);
        bool gpu = Backend != "software";
        bool hasBez = (Scene?.Bez.Length ?? 0) > 0;
        double motionLimit = BenchApp.Sets <= 3 ? 16.7 : 33.0;
        var o = new JsonObject
        {
            ["mode"] = "bench",
            ["variant"] = opt.ToJson(),
            ["sets"] = BenchApp.Sets,
            ["sources"] = BenchApp.Sets,
            ["software"] = BenchApp.Software,
            ["backend"] = Backend,
            ["pixels"] = new JsonArray(PixelW, PixelH),
            ["drawnPixels"] = new JsonArray(DrawnW, DrawnH),
            ["drawnPixelsNote"] = "full-resolution area the scene is drawn into (window px); --fill: the whole window",
            ["motionRenderPixels"] = opt.Scaled ? new JsonArray(ReducedW, ReducedH) : null,
            ["canvas"] = new JsonArray(Scene?.CanvasW ?? 0, Scene?.CanvasH ?? 0),
            ["frameMs"] = "CPU+GPU: from draw start to GRContext flush+submit(synchronous)",
            ["motion"] = S(m, MotionMs.Count),
            ["bezierDrag"] = hasBez ? S(b, BezMs.Count) : null,
            ["motionIntervalMs"] = S(mi, MotionInterval.Count),
            ["bezierIntervalMs"] = hasBez ? S(bi, BezInterval.Count) : null,
            ["thresholdMotionP95"] = motionLimit,
            ["thresholdBezierP95"] = 33.0,
            ["okMotion"] = gpu && m.p95 <= motionLimit,
            ["okBezier"] = hasBez ? gpu && b.p95 <= 33.0 : null,
            ["motionGpuRenderMs"] = L(MotionRenderMs),
            ["bezierBakeCpuMs"] = L(BakeMs),
            ["bezierSplit"] = hasBez ? new JsonObject
            {
                ["bakeDistCpuMs"] = L(DistMs),
                ["bakePackCpuMs"] = L(PackMs),
                ["atlasUploadMs"] = L(UploadMs),
                ["gpuRenderMs"] = L(RenderMs),
                ["packedPixelFraction"] = L(PackedFraction),
                ["atlasUploadMB"] = L(UploadMB),
                ["note"] = "per drag frame: distance field and packing on the CPU; atlas upload = ToTextureImage (or --bez-dirty: " +
                           "draw of the repacked rectangles into GPU atlases) + synchronous flush; GPU render = draw (and upscale) + synchronous flush",
            } : null,
            ["settleAfterMotion"] = MotionSettle?.ToJson(),
            ["settleAfterBezier"] = BezSettle?.ToJson(),
            ["settleNote"] = opt.Scaled ? "first frame after the phase at full resolution: fresh full BakeBez, upload, render, synchronous flush" : null,
            ["bezHalfDeltaE"] = HalfDeltaE,
            ["bezDirtyCheck"] = DirtyCheck,
            ["bezierStrips"] = Scene?.Bez.Length ?? 0,
            ["bezierDragged"] = hasBez ? "strip 1 of 4 (control point 1); only its distance field is re-baked per frame" : null,
            ["bezierStripRebakes"] = Main.Cache.Rebuilt,
            ["textureSamplesPerPixel"] = Scene?.Samples.ToJson(),
            ["sceneNotes"] = opt.Opaque
                ? "--opaque: all sources opaque, none with an edge in view (clamped sampling), shadow without caster alpha reads; each set cycles 2 sources"
                : $"source {G0.Scene.AlphaSource} has alpha; source {G0.Scene.EdgeSource} rotated and shrunk (edge in view); each set cycles 2 sources; shadow x caster alpha (4 samples)",
            ["gpuTables24"] = GpuTables,
            ["error"] = Error,
            ["modules"] = Program.ModuleReport(),
        };
        string name = $"bench-{BenchApp.Sets}{(BenchApp.Software ? "-software" : "")}{opt.Suffix}.json";
        string Ms(FrameRec? f) => f == null ? "" : $"; settle {f.Frame:F1} ms";
        Program.WriteJson(BenchApp.OutDir, name, o,
            $"{BenchApp.Sets} sets{opt.Suffix}, {Backend}, drawn {DrawnW}x{DrawnH}: motion p50 {m.p50:F2} p95 {m.p95:F2} max {m.max:F2} ms ({MotionMs.Count} fr){Ms(MotionSettle)}; " +
            (hasBez ? $"bezier p50 {b.p50:F2} p95 {b.p95:F2} max {b.max:F2} ms ({BezMs.Count} fr){Ms(BezSettle)}; " +
                      $"split p50 dist {Program.Stats(DistMs).p50:F1} pack {Program.Stats(PackMs).p50:F1} upload {Program.Stats(UploadMs).p50:F1} render {Program.Stats(RenderMs).p50:F1} ms; " : "") +
            $"interval p95 {mi.p95:F1}/{bi.p95:F1} ms; tex samples/px <= {Scene?.Samples.Total} (cpu sites {Scene?.Samples.CpuEvalSites}); " +
            (HalfDeltaE != null ? $"half bake dE mean {HalfDeltaE["mean"]} p99 {HalfDeltaE["p99"]}; " : "") +
            $"gpu tables {(GpuTables == null ? "n/a" : string.Join(",", GpuTables.Select(t => t!["maxErrPx"]!.GetValue<double>().ToString("G3"))))}" +
            (Error != null ? "; error " + Error : ""));
        if (Error != null) BenchApp.ExitCode = 3;
    }
}

sealed class SceneDrawOp(Rect bounds, double scaling, SceneState state) : ICustomDrawOperation
{
    public Rect Bounds => bounds;
    public bool HitTest(Point p) => false;
    public bool Equals(ICustomDrawOperation? other) => false;
    public void Dispose() { }

    public void Render(ImmediateDrawingContext context)
    {
        if (state.Done) return;
        var feature = context.TryGetFeature<ISkiaSharpApiLeaseFeature>();
        if (feature == null) { state.Error = "no ISkiaSharpApiLeaseFeature"; state.Done = true; return; }
        using var lease = feature.Lease();
        var canvas = lease.SkCanvas;
        var gr = lease.GrContext;
        try
        {
            Draw(canvas, gr);
        }
        catch (Exception e)
        {
            state.Error = e.GetType().Name + ": " + e.Message;
            Console.Error.WriteLine(e);
            state.Done = true;
        }
    }

    void Draw(SKCanvas canvas, GRContext? gr)
    {
        var sw = Stopwatch.StartNew();
        var opt = BenchApp.Opt;
        if (state.Scene == null)
        {
            var proxies = Scene.MakeProxies(BenchApp.Sets, opt.Opaque);
            state.Scene = Scene.Create(BenchApp.Sets, Write150.W, Write150.H, proxies, opaqueBackground: true,
                                       bezStrips: opt.NoBez ? 0 : 4, opaque: opt.Opaque);
            state.Backend = gr == null ? "software" : gr.Backend.ToString();
            if (gr != null)
            {
                state.GpuSources = proxies.Select(p => p.ToTextureImage(gr)).ToArray();
                state.GpuOrder = state.Scene.OrderMap.ToTextureImage(gr);
                state.GpuGuide = state.Scene.GuideTable.ToTextureImage(gr);
                var tables = new JsonArray();
                foreach (var (name, w, h) in SelfTest.TableCanvases)
                    tables.Add(SelfTest.TableCase(name, w, h, 1024,
                        info => SKSurface.Create(gr, false, info) ?? throw new InvalidOperationException("GPU surface"), "gpu"));
                state.GpuTables = tables;
                gr.Flush(true, true);
            }
            state.Clock.Start();
            return;
        }

        double t = state.Clock.Elapsed.TotalSeconds;
        var s = state.Scene;
        int pw = (int)Math.Round(bounds.Width * scaling), ph = (int)Math.Round(bounds.Height * scaling);
        state.PixelW = pw; state.PixelH = ph;
        bool hasBez = s.Bez.Length > 0;
        bool afterMotion = t >= SceneState.MotionEnd;
        bool end = t >= (hasBez ? SceneState.BezEnd : SceneState.MotionEnd);
        // --motion-scale: the first frame after each phase is the full-resolution frame shown when the mouse is released
        string? settle = null;
        if (opt.Scaled && BenchApp.Bench)
        {
            if (afterMotion && !state.MotionSettled) { settle = "motion"; state.MotionSettled = true; }
            else if (end && hasBez && !state.BezSettled) { settle = "bezier"; state.BezSettled = true; }
        }
        bool drag = hasBez && afterMotion && !end && settle == null;

        // animate: sources pan/rotate/zoom and strip angles in motion; Bézier control point in drag phase
        double L = s.L;
        double tt = afterMotion ? SceneState.MotionEnd : t;
        for (int k = 0; k < s.Sets; k++)
        {
            var bs = s.SrcBase[k];
            s.SetSourceTransform(k, bs.PanX + Math.Sin(tt * 0.7 + k) * 0.03 * L, bs.PanY + Math.Cos(tt * 0.5 + k) * 0.03 * L,
                bs.Rot + 0.1 * Math.Sin(tt * 0.3 + k), bs.Zoom * (1 + 0.05 * Math.Sin(tt * 0.4 + k)));
            s.Set[k].Phase = tt * 0.01 * L * (k + 1);
        }
        // fit the canvas into the view (--fill: cover the whole view, centred)
        double scale, vw, vh, vx, vy, ox = 0, oy = 0;
        if (opt.Fill)
        {
            scale = Math.Min((double)s.CanvasW / pw, (double)s.CanvasH / ph);
            vw = pw; vh = ph; vx = 0; vy = 0;
            ox = (s.CanvasW - pw * scale) / 2; oy = (s.CanvasH - ph * scale) / 2;
        }
        else
        {
            scale = Math.Max((double)s.CanvasW / pw, (double)s.CanvasH / ph);
            vw = s.CanvasW / scale; vh = s.CanvasH / scale;
            vx = Math.Floor((pw - vw) / 2); vy = Math.Floor((ph - vh) / 2);
        }
        int bw = (int)Math.Ceiling(vw), bh = (int)Math.Ceiling(vh);
        state.DrawnW = bw; state.DrawnH = bh;
        double ms = settle != null || !opt.Scaled ? 1.0 : opt.MotionScale;
        int rw = ms < 1 ? Math.Max(1, (int)Math.Ceiling(vw * ms)) : bw, rh = ms < 1 ? Math.Max(1, (int)Math.Ceiling(vh * ms)) : bh;
        double rscale = scale / ms;
        if (ms < 1) { state.ReducedW = rw; state.ReducedH = rh; }
        else state.LastFullView = (ox, oy, scale, bw, bh);
        if (drag)
        {
            s.Bez[1].Ctrl[1] = (0.35 * s.CanvasW + Math.Cos(t * 2) * 0.15 * s.CanvasW, 0.4 * s.CanvasH + Math.Sin(t * 2) * 0.35 * s.CanvasH);
            s.RebuildBez(1);
        }

        // Bézier atlases: a settle frame bakes everything afresh at full resolution
        AtlasHolder holder;
        if (settle != null)
        {
            state.Settle?.DisposeRaster();
            state.Settle = new AtlasHolder();
            holder = state.Settle;
        }
        else holder = state.Main;
        var key = (rw, rh, rscale, ox, oy);
        double distMs = 0, packMs = 0, uploadMs = 0;
        long uploadBytes = 0;
        if (drag || holder.Raster == null || holder.Key != key)
        {
            holder.DisposeRaster(); // wraps the cache's pinned arrays: release before they are rewritten
            holder.Raster = s.BakeBez(ox, oy, rscale, rw, rh, holder.Cache, half: opt.BezHalf, dirty: opt.BezDirty);
            holder.Key = key;
            state.BakeCount++;
            var st = holder.Cache.Last;
            distMs = st.DistMs; packMs = st.PackMs;
            if (drag) state.PackedFraction.Add(st.PackedPixels / ((double)rw * rh));
            if (gr != null)
            {
                var u = Stopwatch.StartNew();
                uploadBytes = holder.Upload(gr, opt.BezDirty);
                uploadMs = u.Elapsed.TotalMilliseconds;
            }
        }
        var owned = new List<IDisposable>();
        (SKImage A, SKImage B) atlas;
        if (gr == null) atlas = holder.Raster!.Value;
        else if (opt.BezDirty)
        {
            var a = holder.SurfA!.Snapshot();
            var b = holder.SurfB!.Snapshot();
            owned.Add(a); owned.Add(b);
            atlas = (a, b);
        }
        else atlas = (holder.TexA!, holder.TexB!);

        var rsw = Stopwatch.StartNew();
        using (var shader = s.MakeShader(ox, oy, rscale, atlas, rh, owned, state.GpuSources, state.GpuOrder, state.GpuGuide))
        using (var paint = new SKPaint { Shader = shader, BlendMode = SKBlendMode.Src })
        {
            canvas.Save();
            canvas.ResetMatrix();
            if (ms >= 1)
            {
                canvas.Translate((float)vx, (float)vy);
                canvas.DrawRect(0, 0, (float)vw, (float)vh, paint);
            }
            else
            {
                // reduced frame: render into a smaller surface, upscale with bilinear filtering
                var surf = state.EnsureReduced(gr, rw, rh);
                surf.Canvas.DrawRect(0, 0, rw, rh, paint);
                var img = surf.Snapshot();
                owned.Add(img);
                canvas.ClipRect(SKRect.Create((float)vx, (float)vy, (float)vw, (float)vh));
                canvas.DrawImage(img, SKRect.Create((float)vx, (float)vy, (float)(rw / ms), (float)(rh / ms)),
                    new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.None));
            }
            canvas.Restore();
        }
        if (gr != null) gr.Flush(true, true);
        else canvas.Flush();
        double renderMs = rsw.Elapsed.TotalMilliseconds;
        foreach (var o in owned) o.Dispose();
        double frame = sw.Elapsed.TotalMilliseconds;

        if (!BenchApp.Bench) return;
        if (settle != null)
        {
            var rec = new FrameRec(frame, distMs, packMs, uploadMs, renderMs, rw, rh, uploadBytes);
            if (settle == "motion") state.MotionSettle = rec;
            else state.BezSettle = rec;
            state.LastFrameAt = double.NegativeInfinity; // the next interval would include the settle frame
            if (settle == "bezier") Finish(s, gr);
            return;
        }
        if (t >= SceneState.Warmup && t < SceneState.MotionEnd)
        {
            state.MotionMs.Add(frame);
            state.MotionRenderMs.Add(renderMs);
            if (state.LastFrameAt >= SceneState.Warmup) state.MotionInterval.Add((t - state.LastFrameAt) * 1000);
        }
        else if (drag)
        {
            state.BezMs.Add(frame);
            state.BakeMs.Add(distMs + packMs);
            state.DistMs.Add(distMs); state.PackMs.Add(packMs);
            state.UploadMs.Add(uploadMs); state.RenderMs.Add(renderMs);
            state.UploadMB.Add(uploadBytes / 1048576.0);
            if (state.LastFrameAt >= SceneState.MotionEnd) state.BezInterval.Add((t - state.LastFrameAt) * 1000);
        }
        else if (end) { Finish(s, gr); return; }
        state.LastFrameAt = t;
    }

    /// <summary>End of the bench; --bez-half: CPU renders of the last full-resolution view, half vs full bake (ΔE2000).</summary>
    void Finish(Scene s, GRContext? gr)
    {
        if (BenchApp.Opt.BezDirty && s.Bez.Length > 0) state.DirtyCheck = CheckDirty(s, gr);
        if (BenchApp.Opt.BezHalf && s.Bez.Length > 0)
        {
            var v = state.LastFullView;
            state.HalfDeltaE = SelfTest.HalfBakeDeltaE(s, v.ox, v.oy, v.scale, v.w, v.h);
        }
        state.Done = true;
    }

    /// <summary>--bez-dirty: incrementally updated atlases vs a fresh full bake (CPU) and vs their GPU copies.</summary>
    unsafe JsonObject CheckDirty(Scene s, GRContext? gr)
    {
        var h = state.Main;
        var c = h.Cache;
        var fresh = new Scene.BezCache();
        var (fa, fb) = s.BakeBez(c.Ox, c.Oy, c.Scale, c.W, c.H, fresh, half: c.Half, dirty: false);
        long cpuDiff = 0;
        for (int i = 0; i < c.AtlasA.Length; i++) { if (c.AtlasA[i] != fresh.AtlasA[i]) cpuDiff++; if (c.AtlasB[i] != fresh.AtlasB[i]) cpuDiff++; }
        fa.Dispose(); fb.Dispose();
        long? gpuDiff = null;
        if (gr != null && h.SurfA != null)
        {
            gpuDiff = 0;
            foreach (var (surf, arr) in new[] { (h.SurfA, c.AtlasA), (h.SurfB!, c.AtlasB) })
            {
                var info = new SKImageInfo(c.W, 4 * c.H, SKColorType.Rgba8888, SKAlphaType.Premul, null);
                var buf = new byte[info.BytesSize];
                fixed (byte* p = buf)
                    if (!surf.ReadPixels(info, (IntPtr)p, info.RowBytes, 0, 0)) throw new InvalidOperationException("atlas readback");
                for (int i = 0; i < buf.Length; i++) if (buf[i] != arr[i]) gpuDiff++;
            }
        }
        return new JsonObject
        {
            ["region"] = new JsonArray(c.W, c.H),
            ["cpuVsFreshBakeDiffBytes"] = cpuDiff,
            ["gpuVsCpuDiffBytes"] = gpuDiff,
            ["ok"] = cpuDiff == 0 && (gpuDiff ?? 0) == 0,
            ["note"] = "after the drag phase: atlases updated only in repacked rectangles vs a fresh full bake, and the GPU atlases read back",
        };
    }
}
