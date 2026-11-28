using System.Runtime.InteropServices;
using PhotoWeaving.Cli.Export;
using PhotoWeaving.Core.Geometry;
using PhotoWeaving.Core.Model;
using PhotoWeaving.Imaging.Export;
using PhotoWeaving.Imaging.Sources;
using Xunit.Abstractions;

namespace PhotoWeaving.Cli.Tests;

/// <summary>Project export end to end through <see cref="Exporter.Run"/>.</summary>
public sealed class ProjectExportTests(ITestOutputHelper output)
{
    private const int W = 240, H = 160;

    private static (ProjectFixture Fixture, string[] Sums) Scene(TempDir dir, bool transparentBackground)
    {
        var pa = TestImages.Write(dir.File("a.tif"), 640, 420, sixteenBit: true);
        var pb = TestImages.Write(dir.File("b.tif"), 500, 520, alpha: true, profile: "p3", seed: 2);
        var sums = new[] { TestImages.Sha256(pa), TestImages.Sha256(pb) };
        var f = new ProjectFixture(dir, W, H);
        var a = f.AddSource(pa, 640, 420);
        var b = f.AddSource(pb, 500, 520, new SourceTransform(new RelPoint(0.05, 0.02), 0.8, 12));
        f.WovenScene(a, b, transparentBackground);
        f.WaitAll(SourceStage.Ready);
        return (f, sums);
    }

    [Fact]
    public void One_render_feeds_full_resolution_and_downscaled_targets()
    {
        using var dir = new TempDir();
        var (f, sums) = Scene(dir, transparentBackground: true);
        using var _ = f;
        var white = ExportBackground.White;
        ExportTarget[] targets =
        [
            new(dir.File("full16.tif"), ExportFormat.Tiff16),
            new(dir.File("full.png"), ExportFormat.Png),
            new(dir.File("small.jpg"), ExportFormat.Jpeg, WorkingColorSpace.AdobeRgb, LongSide: 120, Quality: 85, Background: white),
            new(dir.File("small.webp"), ExportFormat.WebPLossless, LongSide: 100),
            new(dir.File("small8.tif"), ExportFormat.Tiff8, WorkingColorSpace.AdobeRgb, LongSide: 180, Background: white),
            new(dir.File("lossy.webp"), ExportFormat.WebPLossy, LongSide: 90, Quality: 80),
        ];

        // Reference pixels from the same sources and renderer, rendered before the export.
        float[] reference;
        using (var src = ProjectRender.FromPyramids(f.Project, f.Sources, TilePixelFormat.RgbaF32Premultiplied))
        {
            var bytes = new byte[W * H * 16];
            src.RenderTile(new TileRect(0, 0, W, H), bytes, W * 16, CancellationToken.None);
            reference = MemoryMarshal.Cast<byte, float>(bytes).ToArray();
        }

        var options = ExportOptions.Default with { BandHeight = 64 };
        var result = ProjectExport.Run(new ProjectExportRequest(f.Project, f.Sources, targets) { Options = options });
        output.WriteLine($"export {W}x{H}, {targets.Length} targets: {result.Elapsed.TotalSeconds:F2} s, {result.TileCalls} tile calls");

        Assert.Equal((H + 63) / 64, result.TileCalls);
        Assert.Equal(sums, f.Paths.Select(TestImages.Sha256).ToArray());
        Assert.Equal(targets.Length, Directory.GetFiles(dir.Path).Length - 2);

        (int W, int H, int Bands, int Bits, WorkingColorSpace Profile)[] expected =
        [
            (W, H, 4, 16, WorkingColorSpace.Srgb), (W, H, 4, 8, WorkingColorSpace.Srgb), (120, 80, 3, 8, WorkingColorSpace.AdobeRgb),
            (100, 67, 4, 8, WorkingColorSpace.Srgb), (180, 120, 3, 8, WorkingColorSpace.AdobeRgb), (90, 60, 4, 8, WorkingColorSpace.Srgb),
        ];
        var decoded = targets.Select(t => Decoded.Load(t.Path)).ToArray();
        for (var i = 0; i < targets.Length; i++)
        {
            var d = decoded[i];
            Assert.Equal(expected[i], (d.Width, d.Height, d.Bands, d.Bits, expected[i].Profile));
            Assert.Equal(IccProfiles.For(expected[i].Profile), d.Icc);
        }

        // Full-resolution files hold the renderer's pixels: 16 bit exactly, 8 bit to one level.
        var tiff = decoded[0];
        var png = decoded[1];
        int mismatches16 = 0, max8 = 0, transparent = 0, partial = 0;
        for (var p = 0; p < W * H; p++)
        {
            var e16 = Expected(reference.AsSpan(p * 4, 4), 65535);
            var e8 = Expected(reference.AsSpan(p * 4, 4), 255);
            for (var c = 0; c < 4; c++)
            {
                if (tiff.Samples[p * 4 + c] != e16[c]) mismatches16++;
                max8 = Math.Max(max8, Math.Abs(png.Samples[p * 4 + c] - e8[c]));
            }

            if (e8[3] == 0) transparent++;
            else if (e8[3] < 255) partial++;
        }

        Assert.Equal(0, mismatches16);
        Assert.InRange(max8, 0, 1);
        Assert.True(transparent > 100 && partial > 100, $"alpha not exercised: {transparent} transparent, {partial} partial");
    }

    [Fact]
    public void Progress_is_reported_and_cancellation_leaves_no_files()
    {
        using var dir = new TempDir();
        var (f, sums) = Scene(dir, transparentBackground: false);
        using var _ = f;
        ExportTarget[] targets = [new(dir.File("full.tif"), ExportFormat.Tiff8), new(dir.File("small.png"), ExportFormat.Png, LongSide: 100)];
        var options = ExportOptions.Default with { BandHeight = 16 };

        var seen = new List<double>();
        var done = ProjectExport.Run(new ProjectExportRequest(f.Project, f.Sources, targets) { Options = options }, new SyncProgress(seen.Add));
        Assert.Equal(2, done.Files.Count);
        Assert.Equal(1.0, seen[^1]);
        Assert.True(seen.Count >= H / 16, $"{seen.Count} progress reports");
        Assert.Equal(seen.OrderBy(v => v), seen);
        foreach (var t in targets) File.Delete(t.Path);

        using var cts = new CancellationTokenSource();
        var reports = 0;
        var progress = new SyncProgress(v =>
        {
            if (++reports == 3) cts.Cancel();
        });
        Assert.ThrowsAny<OperationCanceledException>(() =>
            ProjectExport.Run(new ProjectExportRequest(f.Project, f.Sources, targets) { Options = options }, progress, cts.Token));
        Assert.Equal(new[] { "a.tif", "b.tif", "cache" }, Directory.GetFileSystemEntries(dir.Path).Select(p => Path.GetFileName(p)!).Order().ToArray());
        Assert.Equal(sums, f.Paths.Select(TestImages.Sha256).ToArray());
    }

    [Fact]
    public void Jpeg_needs_a_background()
    {
        using var dir = new TempDir();
        var (f, _) = Scene(dir, transparentBackground: true);
        using var __ = f;
        var e = Assert.Throws<ExportBlockedException>(() =>
            ProjectExport.Run(new ProjectExportRequest(f.Project, f.Sources, [new(dir.File("x.jpg"), ExportFormat.Jpeg)])));
        Assert.Contains(e.Blocks, b => b.Reason == ExportBlockReason.JpegNeedsBackground);
        Assert.False(File.Exists(dir.File("x.jpg")));
    }

    /// <summary>Straight samples at <paramref name="max"/> from a premultiplied float pixel, as the exporter quantises.</summary>
    internal static int[] Expected(ReadOnlySpan<float> px, int max)
    {
        var a = Math.Clamp(px[3], 0f, 1f);
        if (a <= 0f) return [0, 0, 0, 0];
        var inv = 1f / a;
        int Q(float v) => Math.Clamp((int)(v * max + 0.5f), 0, max);
        return [Q(Math.Clamp(px[0] * inv, 0f, 1f)), Q(Math.Clamp(px[1] * inv, 0f, 1f)), Q(Math.Clamp(px[2] * inv, 0f, 1f)), Q(a)];
    }

    private sealed class SyncProgress(Action<double> report) : IProgress<double>
    {
        public void Report(double value) => report(value);
    }
}
