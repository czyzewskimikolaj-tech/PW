using System.Text.Json;
using Avalonia.Media;
using PhotoWeaving.App.CanvasView;
using PhotoWeaving.App.Diagnostics;
using PhotoWeaving.Render.Preview;
using SkiaSharp;
using Xunit.Abstractions;

namespace PhotoWeaving.App.Tests;

/// <summary>
/// The preview frame dump: off without the variable; with a folder, the first complete frame of the canvas host at
/// canvas resolution (zoom 100 %, render scale 1.0) is written with its CPU render and the CIEDE2000 statistics. Headless, the host has no GRContext, so the raster
/// preview stands in for the GPU surface and the two images must match.
/// </summary>
public class PreviewFrameDumpTests(ITestOutputHelper output)
{
    private const int Width = 320;
    private const int Height = 200;
    private static readonly CanvasChrome Chrome = new(Colors.Black, Colors.Gray, Colors.DarkGray, 8);

    [Fact]
    public void Dump_is_off_without_a_folder()
    {
        Assert.Null(PreviewFrameDump.FromVariable(null));
        Assert.Null(PreviewFrameDump.FromVariable(""));
        Assert.Null(PreviewFrameDump.FromVariable("  "));
        if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(PreviewFrameDump.Variable)))
            Assert.Null(PreviewFrameDump.Shared);
    }

    [Fact]
    public void Host_without_a_dump_renders_complete_frames()
    {
        using var host = Host(null);
        using var surface = SKSurface.Create(new SKImageInfo(Width, Height));
        string? error = "no frame";
        host.FrameRendered += info => error = info.Error;
        for (var i = 0; i < 3; i++) host.Draw(surface.Canvas, null, Request(1.0, false));
        Assert.Null(error);
    }

    [Fact]
    public async Task First_complete_full_scale_frame_is_written_with_its_cpu_render()
    {
        var root = Directory.CreateTempSubdirectory("pw-dump-");
        var folder = Path.Combine(root.FullName, "dump");
        try
        {
            var dump = PreviewFrameDump.FromVariable(folder)!;
            using var host = Host(dump);
            using var surface = SKSurface.Create(new SKImageInfo(Width, Height));

            host.Draw(surface.Canvas, null, Request(0.5, true));
            host.Draw(surface.Canvas, null, Request(1.0, true));
            for (var i = 0; i < 20; i++) host.Draw(surface.Canvas, null, Request(1.0, false, zoom: 0.5));
            Assert.Null(dump.Completion);
            Assert.False(Directory.Exists(folder));

            var deadline = DateTime.UtcNow.AddSeconds(60);
            while (dump.Completion is null)
            {
                Assert.True(DateTime.UtcNow < deadline, "no complete frame within 60 s");
                host.Draw(surface.Canvas, null, Request(1.0, false));
                if (dump.Completion is null) await Task.Delay(50);
            }
            await dump.Completion.WaitAsync(TimeSpan.FromSeconds(60));

            using var json = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(folder, PreviewFrameDump.ResultFile)));
            var r = json.RootElement;
            output.WriteLine(r.ToString());
            Assert.False(r.TryGetProperty("error", out var error), error.ToString());
            Assert.Equal("raster", r.GetProperty("backend").GetString());
            Assert.Equal(1.0, r.GetProperty("renderScale").GetDouble());
            var (w, h) = (r.GetProperty("width").GetInt32(), r.GetProperty("height").GetInt32());
            Assert.Equal((Width, Height), (w, h));
            Assert.Equal(w * h, r.GetProperty("pixels").GetInt32());
            // Not exactly zero: the preview samples half-float source textures, the CPU render float32 crops
            // (measured 2026-12-02: mean 0.025, p99 0.50).
            var e = r.GetProperty("deltaE2000");
            Assert.True(e.GetProperty("mean").GetDouble() < 0.05, $"mean {e.GetProperty("mean").GetDouble()}");
            Assert.True(e.GetProperty("p99").GetDouble() < 1, $"p99 {e.GetProperty("p99").GetDouble()}");

            foreach (var file in new[] { PreviewFrameDump.PreviewFile, PreviewFrameDump.CpuFile })
            {
                using var image = SKBitmap.Decode(Path.Combine(folder, file));
                Assert.NotNull(image);
                Assert.Equal((w, h), (image.Width, image.Height));
            }

            // one dump per instance
            var written = File.GetLastWriteTimeUtc(Path.Combine(folder, PreviewFrameDump.ResultFile));
            var completion = dump.Completion;
            host.Draw(surface.Canvas, null, Request(1.0, false));
            Assert.Same(completion, dump.Completion);
            Assert.Equal(written, File.GetLastWriteTimeUtc(Path.Combine(folder, PreviewFrameDump.ResultFile)));
        }
        finally
        {
            try { root.Delete(recursive: true); } catch (IOException) { }
        }
    }

    [Fact]
    public void Identical_images_differ_by_zero_and_one_level_is_measured()
    {
        var a = new byte[] { 200, 100, 50, 255, 0, 0, 0, 0 };
        var same = PreviewFrameDump.Compare(a, (byte[])a.Clone(), 2, Render.Reference.TransferCurve.For(Core.Model.WorkingColorSpace.Srgb));
        Assert.Equal((2, 0, 0.0, 0.0), (same.Pixels, same.DifferingPixels, same.Mean, same.Max));
        var b = (byte[])a.Clone();
        b[0] = 201;
        var one = PreviewFrameDump.Compare(a, b, 2, Render.Reference.TransferCurve.For(Core.Model.WorkingColorSpace.Srgb));
        Assert.Equal(1, one.DifferingPixels);
        Assert.InRange(one.Max, 0.01, 1);
        Assert.Equal((0, 0), (one.MaxX, one.MaxY));
    }

    private static CanvasRenderHost Host(PreviewFrameDump? dump)
    {
        var host = new CanvasRenderHost(dump);
        var (project, sources) = DemoScene.Create(Width, Height);
        host.SetScene(project, sources);
        return host;
    }

    private static CanvasDrawRequest Request(double scale, bool motion, double zoom = 1.0) =>
        new(new PreviewView(Width, Height, zoom, 0, 0), scale, motion, Chrome, 1.0, Width, Height);
}
