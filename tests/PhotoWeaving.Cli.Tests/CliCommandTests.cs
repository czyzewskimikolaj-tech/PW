using PhotoWeaving.Cli.Commands;
using PhotoWeaving.Core.Model;
using Xunit.Abstractions;

namespace PhotoWeaving.Cli.Tests;

/// <summary>Cli commands on small generated scenes.</summary>
public sealed class CliCommandTests(ITestOutputHelper output)
{
    private CliResult Run(params string[] args) => CliRunner.Run(output, args);

    private string Scene(TempDir dir, params string[] options)
    {
        var r = Run(["scene", dir.File("scene"), .. options]);
        Assert.True(r.Code == ExitCodes.Ok, r.ToString());
        return r.Out.Trim();
    }

    [Fact]
    public void Version_prints_the_libraries_and_help_lists_the_commands()
    {
        var v = Run("version");
        Assert.Equal(ExitCodes.Ok, v.Code);
        Assert.StartsWith("PhotoWeaving.Cli ", v.Out);
        Assert.Contains("vips=", v.Out);
        var help = Run("help");
        Assert.Equal(ExitCodes.Ok, help.Code);
        foreach (var c in new[] { "scene", "render", "export", "inspect" }) Assert.Contains(c + " ", help.Out);
    }

    [Theory]
    [InlineData("frobnicate")]
    [InlineData("export")]
    [InlineData("export", "p.pweave")]
    [InlineData("export", "p.pweave", "--long-side", "10")]
    [InlineData("export", "p.pweave", "--target", "a.bmp")]
    [InlineData("export", "p.pweave", "--target", "a.png", "--bogus", "1")]
    [InlineData("export", "p.pweave", "--target", "a.png", "--long-side", "10", "--fragment", "0.5")]
    [InlineData("export", "p.pweave", "--target", "a.png", "--renderer", "gpu")]
    [InlineData("render", "p.pweave", "out.png", "--bits", "16")]
    [InlineData("render", "p.pweave", "out.png", "--rect", "1,2,3")]
    [InlineData("scene", "dir", "--mpx", "1", "--size", "10x10")]
    [InlineData("scene", "dir", "--sources", "5")]
    [InlineData("inspect", "x.png", "--alpha", "maybe")]
    public void Usage_errors_exit_2_with_a_message(params string[] args)
    {
        var r = Run(args);
        Assert.Equal(ExitCodes.Usage, r.Code);
        Assert.NotEmpty(r.Err.Trim());
    }

    [Fact]
    public void Export_writes_every_target_with_its_size_profile_and_alpha_and_leaves_sources_untouched()
    {
        using var dir = new TempDir();
        var project = Scene(dir, "--size", "300x200", "--sources", "3", "--source-format", "png", "--source-alpha");
        var sources = Directory.GetFiles(dir.File("scene"), "source*").Order().ToArray();
        var sums = sources.Select(TestImages.Sha256).ToArray();
        var r = Run("export", project, "--cache", dir.File("cache"), "--stats",
            "--target", dir.File("full.png"),
            "--target", dir.File("small.jpg"), "--long-side", "150", "--profile", "adobergb", "--background", "#ffffff", "--quality", "80",
            "--target", dir.File("full16.tif"), "--format", "tiff16",
            "--target", dir.File("small.webp"), "--format", "webp-lossless", "--long-side", "120");
        Assert.True(r.Code == ExitCodes.Ok, r.ToString());
        Assert.Equal(4, r.Out.Split('\n').Count(l => l.StartsWith("wrote ", StringComparison.Ordinal)));
        var stats = Assert.Single(r.Lines("stats"));
        Assert.Equal("shader", stats["renderer"]);
        Assert.True(long.Parse(stats["peak_ram_mb"]) > 0);

        Assert.Equal(new Inspect.Facts(300, 200, 4, 8, true, "srgb"), Inspect.Read(dir.File("full.png")));
        Assert.Equal(new Inspect.Facts(150, 100, 3, 8, false, "adobergb"), Inspect.Read(dir.File("small.jpg")));
        Assert.Equal(new Inspect.Facts(300, 200, 4, 16, true, "srgb"), Inspect.Read(dir.File("full16.tif")));
        Assert.Equal((120, 80), (Inspect.Read(dir.File("small.webp")).Width, Inspect.Read(dir.File("small.webp")).Height));
        Assert.Equal(sums, sources.Select(TestImages.Sha256).ToArray());
    }

    [Fact]
    public void Inspect_exits_6_on_a_mismatch_and_0_when_everything_matches()
    {
        using var dir = new TempDir();
        var project = Scene(dir, "--size", "240x160");
        var out16 = dir.File("o.tif");
        Assert.Equal(ExitCodes.Ok, Run("export", project, "--cache", dir.File("cache"), "--target", out16, "--format", "tiff16").Code);
        Assert.Equal(ExitCodes.Ok, Run("inspect", out16, "--width", "240", "--height", "160", "--bits", "16", "--alpha", "yes", "--profile", "srgb").Code);
        var bad = Run("inspect", out16, "--width", "241", "--bits", "8", "--alpha", "no", "--profile", "adobergb");
        Assert.Equal(ExitCodes.Mismatch, bad.Code);
        Assert.Equal(4, bad.Err.Split('\n').Count(l => l.StartsWith("mismatch:", StringComparison.Ordinal)));
        Assert.Equal(ExitCodes.Failure, Run("inspect", dir.File("none.png")).Code);
    }

    [Fact]
    public void Render_of_a_rectangle_equals_that_region_of_the_full_render()
    {
        using var dir = new TempDir();
        var project = Scene(dir, "--size", "320x200", "--kind", "sine");
        var cache = dir.File("cache");
        Assert.Equal(ExitCodes.Ok, Run("render", project, dir.File("full.tif"), "--bits", "16", "--cache", cache).Code);
        Assert.Equal(ExitCodes.Ok, Run("render", project, dir.File("part.tif"), "--bits", "16", "--rect", "70,30,150,110", "--cache", cache).Code);
        var full = Decoded.Load(dir.File("full.tif"));
        var part = Decoded.Load(dir.File("part.tif"));
        Assert.Equal((150, 110, 4, 16), (part.Width, part.Height, part.Bands, part.Bits));
        var diff = 0;
        for (var y = 0; y < part.Height; y++)
            for (var x = 0; x < part.Width; x++)
                for (var c = 0; c < 4; c++)
                    if (part.At(x, y, c) != full.At(x + 70, y + 30, c)) diff++;
        Assert.Equal(0, diff);
        var outside = Run("render", project, dir.File("x.png"), "--rect", "300,0,30,10", "--cache", cache);
        Assert.Equal(ExitCodes.Usage, outside.Code);
    }

    [Fact]
    public void Shader_and_reference_renderers_give_the_same_picture()
    {
        using var dir = new TempDir();
        var project = Scene(dir, "--size", "300x200", "--sources", "2");
        var cache = dir.File("cache");
        var s = Run("export", project, "--cache", cache, "--stats", "--target", dir.File("s.png"));
        var r = Run("export", project, "--cache", cache, "--stats", "--renderer", "reference", "--target", dir.File("r.png"));
        Assert.Equal("shader", Assert.Single(s.Lines("stats"))["renderer"]);
        Assert.Equal("reference", Assert.Single(r.Lines("stats"))["renderer"]);
        var a = Decoded.Load(dir.File("s.png"));
        var b = Decoded.Load(dir.File("r.png"));
        double sum = 0;
        for (var i = 0; i < a.Samples.Length; i++) sum += Math.Abs(a.Samples[i] - b.Samples[i]);
        var mean = sum / a.Samples.Length;
        output.WriteLine($"mean |shader - reference| = {mean:F4} levels");
        Assert.True(mean < 0.5, $"mean difference {mean:F3} levels");
    }

    [Fact]
    public void Blocked_exports_exit_5_and_write_nothing()
    {
        using var dir = new TempDir();
        var project = Scene(dir, "--size", "240x160");
        var cache = dir.File("cache");
        var jpeg = Run("export", project, "--cache", cache, "--target", dir.File("a.jpg"));
        Assert.Equal(ExitCodes.Blocked, jpeg.Code);
        Assert.Contains("JpegNeedsBackground", jpeg.Err);
        var missingDir = Run("export", project, "--cache", cache, "--target", Path.Combine(dir.Path, "no", "a.png"));
        Assert.Equal(ExitCodes.Blocked, missingDir.Code);
        var overSource = Run("export", project, "--cache", cache, "--target", dir.File("scene/source1.jpg"), "--background", "white");
        Assert.Equal(ExitCodes.Blocked, overSource.Code);
        Assert.Contains("TargetIsProjectSource", overSource.Err);
        Assert.False(File.Exists(dir.File("a.jpg")));
    }

    [Fact]
    public void Fragment_exports_a_centred_band_and_reports_the_extrapolated_time()
    {
        using var dir = new TempDir();
        var project = Scene(dir, "--size", "300x400");
        var r = Run("export", project, "--cache", dir.File("cache"), "--stats", "--fragment", "0.25", "--repeat", "3",
            "--target", dir.File("f.jpg"), "--background", "white");
        Assert.True(r.Code == ExitCodes.Ok, r.ToString());
        Assert.Equal((300, 100), (Inspect.Read(dir.File("f.jpg")).Width, Inspect.Read(dir.File("f.jpg")).Height));
        var stats = r.Lines("stats");
        Assert.Equal(3, stats.Count);
        Assert.All(stats, s => Assert.Equal("300x400", s["canvas"]));
        var estimate = double.Parse(stats[0]["export_s_full_estimate"], System.Globalization.CultureInfo.InvariantCulture);
        var part = double.Parse(stats[0]["export_s"], System.Globalization.CultureInfo.InvariantCulture);
        // canvas 400 rows, fragment 100 rows: estimate = 4 x part; both are printed with 2 decimals
        Assert.InRange(estimate, (part - 0.005) * 4 - 0.006, (part + 0.005) * 4 + 0.006);
        Assert.Equal("3", Assert.Single(r.Lines("stats-median"))["runs"]);
    }

    [Theory]
    [InlineData(108, 108_000_000, 108_020_000)]
    [InlineData(150, 149_990_000, 150_000_000)]
    [InlineData(0.06, 60_000, 60_500)]
    public void Scene_canvas_for_megapixels(double mpx, long min, long max)
    {
        var (w, h) = SceneSpec.CanvasFor(mpx);
        output.WriteLine($"{mpx} Mpx -> {w}x{h}");
        Assert.InRange((long)w * h, min, max);
        Assert.InRange(w / (double)h, 1.49, 1.51);
        Assert.NotNull(Canvas.TryCreate(w, h).Canvas);
    }
}
