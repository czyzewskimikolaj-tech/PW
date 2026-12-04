using System.Diagnostics;
using System.Text.Json;
using PhotoWeaving.Core.Geometry;
using PhotoWeaving.Core.Model;
using PhotoWeaving.Render.Preview;
using PhotoWeaving.Render.Reference;
using PhotoWeaving.Render.Shader;
using PhotoWeaving.Render.Sources;
using PhotoWeaving.Render.Tiles;
using SkiaSharp;

namespace PhotoWeaving.App.Diagnostics;

/// <summary>CIEDE2000 statistics of two images of the same pixels.</summary>
internal readonly record struct ImageDifference(int Pixels, int DifferingPixels, double Mean, double P99, double Max, int MaxX, int MaxY,
    double MaxAlphaDifference);

/// <summary>
/// Diagnostics: with <c>PW_GPU_DUMP=&lt;folder&gt;</c> the first complete preview frame at canvas resolution (zoom 100 %,
/// render scale 1.0, at rest, no placeholder, no piece waiting for a new shader program) is written to the folder; the
/// zoom condition keeps the frames shown before the user picks the view (start-up scene, fitted view) out of the dump:
/// <list type="bullet">
/// <item><c>preview.png</c>: the canvas part of the image read back from the preview surface (GPU when the canvas has a
/// GRContext, raster otherwise) with <see cref="PreviewRenderer.ReadPixels"/>;</item>
/// <item><c>cpu.png</c>: the same frame pixels rendered on the CPU by <see cref="CpuTileRenderer"/> with the weave shader
/// of the same project, sources and frame, cells over the SkSL limit computed by the reference renderer (as in the export);</item>
/// <item><c>preview-vs-cpu.json</c>: frame, scale, backend and the CIEDE2000 statistics of the two images.</item>
/// </list>
/// Both images are RGBA 8 bit premultiplied, encoded in the working space; colours are compared as linear premultiplied
/// values (over black), the CPU render being the reference. PNG encoding unpremultiplies, so semi-transparent pixels of
/// the files are not exact: the statistics come from the raw pixels. One dump per instance; the read-back runs on the
/// render thread, the CPU render and comparison on the thread pool.
/// </summary>
internal sealed class PreviewFrameDump
{
    public const string Variable = "PW_GPU_DUMP";
    public const string PreviewFile = "preview.png";
    public const string CpuFile = "cpu.png";
    public const string ResultFile = "preview-vs-cpu.json";

    private int _taken;

    private PreviewFrameDump(string folder) => Folder = Path.GetFullPath(folder);

    /// <summary>The dump of the process: null unless <see cref="Variable"/> names a folder.</summary>
    public static PreviewFrameDump? Shared { get; } = FromVariable(Environment.GetEnvironmentVariable(Variable));

    public static PreviewFrameDump? FromVariable(string? folder) => string.IsNullOrWhiteSpace(folder) ? null : new PreviewFrameDump(folder);

    public string Folder { get; }

    /// <summary>The comparison and file writes of the captured frame; null until a frame qualifies.</summary>
    public Task? Completion { get; private set; }

    /// <summary>
    /// Whether <paramref name="frame"/> is complete at the resolution of <paramref name="canvas"/>: every visible cell
    /// drawn with its final pixels.
    /// </summary>
    public static bool Qualifies(PreviewFrame frame, double renderScale, bool inMotion, Canvas canvas) =>
        renderScale == 1.0 && !inMotion && frame.Frame.LongSidePx == Math.Max(canvas.WidthPx, canvas.HeightPx) && frame.PendingCells == 0 && frame.DeferredCells == 0 && frame.FailedCells == 0
        && frame.NewProgramCells == 0 && frame.Content.Width > 0 && frame.Content.Height > 0;

    /// <summary>
    /// Called on the render thread right after <paramref name="renderer"/> rendered <paramref name="frame"/> of
    /// <paramref name="project"/> and <paramref name="sources"/>: captures the first qualifying frame.
    /// </summary>
    public void Offer(PreviewRenderer renderer, PreviewFrame frame, double renderScale, bool inMotion, Project project,
        IReadOnlyDictionary<SourceId, ISourceImage> sources, GRContext? gpu)
    {
        if (Volatile.Read(ref _taken) != 0 || !Qualifies(frame, renderScale, inMotion, project.Canvas)) return;
        if (Interlocked.Exchange(ref _taken, 1) != 0) return;
        try
        {
            var image = new byte[checked(frame.Width * frame.Height * 4)];
            renderer.ReadPixels(frame, image);
            var preview = Crop(image, frame);
            var backend = gpu is null ? "raster" : gpu.Backend.ToString();
            var scene = new Dictionary<SourceId, ISourceImage>(sources); // the caller may reuse its dictionary
            Completion = Task.Run(() => Write(preview, frame, renderScale, project, scene, backend));
        }
        catch (Exception e)
        {
            Completion = Task.Run(() => WriteError(e));
        }
    }

    /// <summary>CIEDE2000 of every pixel of two RGBA 8 bit premultiplied images, as linear premultiplied colours (over black).</summary>
    public static ImageDifference Compare(byte[] expected, byte[] actual, int width, TransferCurve curve)
    {
        if (expected.Length != actual.Length || expected.Length % 4 != 0)
            throw new ArgumentException($"Images differ in size: {expected.Length} and {actual.Length} bytes.");
        var n = expected.Length / 4;
        var d = new double[n];
        double max = -1, maxAlpha = 0;
        int maxAt = 0, differing = 0;
        for (var i = 0; i < n; i++)
        {
            var o = 4 * i;
            if (expected[o] != actual[o] || expected[o + 1] != actual[o + 1] || expected[o + 2] != actual[o + 2] || expected[o + 3] != actual[o + 3])
                differing++;
            var p = Linear(expected, o, curve);
            var q = Linear(actual, o, curve);
            d[i] = ColorDifference.DeltaE2000(ColorDifference.FromLinearSrgb(p.R, p.G, p.B), ColorDifference.FromLinearSrgb(q.R, q.G, q.B));
            maxAlpha = Math.Max(maxAlpha, Math.Abs(p.A - q.A));
            if (d[i] > max) (max, maxAt) = (d[i], i);
        }
        if (n == 0) return new ImageDifference(0, 0, 0, 0, 0, 0, 0, 0);
        var mean = d.Average();
        Array.Sort(d);
        return new ImageDifference(n, differing, mean, d[(int)Math.Ceiling(0.99 * n) - 1], max, maxAt % width, maxAt / width, maxAlpha);
    }

    private static (double R, double G, double B, double A) Linear(byte[] image, int o, TransferCurve curve)
    {
        double a = image[o + 3] / 255f;
        if (a <= 0) return (0, 0, 0, 0);
        return (curve.ToLinear(image[o] / 255f / a) * a, curve.ToLinear(image[o + 1] / 255f / a) * a,
            curve.ToLinear(image[o + 2] / 255f / a) * a, a);
    }

    /// <summary>The canvas part (<see cref="PreviewFrame.Content"/>) of the frame image, packed rows.</summary>
    private static byte[] Crop(byte[] image, PreviewFrame frame)
    {
        var c = frame.Content;
        var result = new byte[c.Width * c.Height * 4];
        for (var row = 0; row < c.Height; row++)
            image.AsSpan(((c.Y - frame.ImageY + row) * frame.Width + c.X - frame.ImageX) * 4, c.Width * 4)
                .CopyTo(result.AsSpan(row * c.Width * 4));
        return result;
    }

    private void Write(byte[] preview, PreviewFrame frame, double renderScale, Project project,
        IReadOnlyDictionary<SourceId, ISourceImage> sources, string backend)
    {
        try
        {
            var c = frame.Content;
            var clock = Stopwatch.StartNew();
            byte[] cpu;
            using (var shader = WeaveShader.Create(project, sources, frame.Frame))
                cpu = new CpuTileRenderer(shader, fallback: () => ReferenceRenderer.Create(project, sources, frame.Frame))
                    .Render8Tiled(new TileRect(c.X, c.Y, c.Width, c.Height));
            var cpuMilliseconds = clock.Elapsed.TotalMilliseconds;
            var stats = Compare(cpu, preview, c.Width, TransferCurve.For(project.ColorSpace));

            Directory.CreateDirectory(Folder);
            SavePng(Path.Combine(Folder, PreviewFile), preview, c.Width, c.Height);
            SavePng(Path.Combine(Folder, CpuFile), cpu, c.Width, c.Height);
            WriteJson(w =>
            {
                w.WriteString("backend", backend);
                w.WriteNumber("canvasWidth", project.Canvas.WidthPx);
                w.WriteNumber("canvasHeight", project.Canvas.HeightPx);
                w.WriteNumber("frameWidth", frame.Frame.WidthPx);
                w.WriteNumber("frameHeight", frame.Frame.HeightPx);
                w.WriteNumber("zoom", (double)frame.Frame.LongSidePx / Math.Max(project.Canvas.WidthPx, project.Canvas.HeightPx));
                w.WriteNumber("renderScale", renderScale);
                w.WriteNumber("x", c.X);
                w.WriteNumber("y", c.Y);
                w.WriteNumber("width", c.Width);
                w.WriteNumber("height", c.Height);
                w.WriteString("colorSpace", project.ColorSpace.ToString());
                w.WriteString("pixelFormat", "RGBA 8 bit premultiplied, working space");
                w.WriteNumber("visibleCells", frame.VisibleCells);
                w.WriteNumber("referenceCells", frame.ReferenceCells);
                w.WriteNumber("pixels", stats.Pixels);
                w.WriteNumber("differingPixels", stats.DifferingPixels);
                w.WriteStartObject("deltaE2000");
                w.WriteNumber("mean", stats.Mean);
                w.WriteNumber("p99", stats.P99);
                w.WriteNumber("max", stats.Max);
                w.WriteNumber("maxX", c.X + stats.MaxX);
                w.WriteNumber("maxY", c.Y + stats.MaxY);
                w.WriteEndObject();
                w.WriteNumber("maxAlphaDifference", stats.MaxAlphaDifference);
                w.WriteNumber("cpuRenderMilliseconds", cpuMilliseconds);
                w.WriteString("previewImage", PreviewFile);
                w.WriteString("cpuImage", CpuFile);
            });
        }
        catch (Exception e)
        {
            WriteError(e);
        }
    }

    private void WriteError(Exception e)
    {
        try
        {
            Directory.CreateDirectory(Folder);
            WriteJson(w => w.WriteString("error", e.ToString()));
        }
        catch (Exception again)
        {
            Trace.TraceError($"Preview frame dump: {e}; writing the error failed: {again}");
        }
    }

    private void WriteJson(Action<Utf8JsonWriter> body)
    {
        using var stream = File.Create(Path.Combine(Folder, ResultFile));
        using var w = new Utf8JsonWriter(stream, new JsonWriterOptions { Indented = true });
        w.WriteStartObject();
        body(w);
        w.WriteEndObject();
    }

    private static void SavePng(string path, byte[] pixels, int width, int height)
    {
        var info = new SKImageInfo(width, height, SKColorType.Rgba8888, SKAlphaType.Premul);
        using var data = SKData.CreateCopy(pixels);
        using var image = SKImage.FromPixels(info, data, info.RowBytes) ?? throw new InvalidOperationException("Image from pixels failed.");
        using var png = image.Encode(SKEncodedImageFormat.Png, 100) ?? throw new InvalidOperationException("PNG encoding failed.");
        using var file = File.Create(path);
        png.SaveTo(file);
    }
}
