using PhotoWeaving.Cli.Commands;
using PhotoWeaving.Core.Files;
using PhotoWeaving.Core.Geometry;
using PhotoWeaving.Core.Model;
using PhotoWeaving.Render.Reference;
using PhotoWeaving.Render.Tests.Scenes;
using Xunit.Abstractions;

namespace PhotoWeaving.Cli.Tests;

/// <summary>
/// The shader is the default export renderer for every project (single Bézier strips, cells over the SkSL
/// limit): its exports match <c>--renderer reference</c> within the acceptance thresholds (ΔE2000 mean ≤ 1, p99 ≤ 3), 8 and 16 bit.
/// </summary>
public sealed class ShaderExportTests(ITestOutputHelper output)
{
    private CliResult Run(params string[] args) => CliRunner.Run(output, args);

    [Fact]
    public void Project_with_single_Bezier_strips_exports_with_the_shader()
    {
        using var dir = new TempDir();
        var r = Run("scene", dir.File("scene"), "--size", "384x288", "--kind", "bezier");
        Assert.True(r.Code == ExitCodes.Ok, r.ToString());
        AssertMatchesReference(dir, r.Out.Trim(), expectReferenceBlocks: false);
    }

    [Fact]
    public void Project_with_blocks_over_the_sksl_limit_exports_with_the_shader()
    {
        using var dir = new TempDir();
        var r = Run("scene", dir.File("scene"), "--size", "384x288", "--sources", "3");
        Assert.True(r.Code == ExitCodes.Ok, r.ToString());
        var project = FourSetsCycleTight(ProjectFile.Load(r.Out.Trim()).Project);
        var path = dir.File("scene/tight.pweave");
        ProjectFile.Save(project, path);
        AssertMatchesReference(dir, path, expectReferenceBlocks: true);
    }

    /// <summary>
    /// As the Render test scene <c>FourSetsCycleTight</c>: 4 sets (satin, basket, twill), an override cycle 0 ≺ 1 ≺ 2 ≺ 0,
    /// gaps of 0.002 and shadow, so some 128 px blocks of a 384×288 canvas exceed the SkSL size limit.
    /// </summary>
    private static Project FourSetsCycleTight(Project p)
    {
        foreach (var set in p.StripSets.ToArray()) p = ProjectEdits.RemoveStripSet(p, set.Id);
        var src = p.Sources.Select(s => s.Id).ToArray();
        StripSetId Add(SetGeometry geometry, double width, params SourceId[] sources)
        {
            p = ProjectEdits.AddStripSet(p, out var id);
            p = ProjectEdits.SetStripSetWidth(p, id, new RelLength(width));
            p = ProjectEdits.SetStripSetGap(p, id, new GapSettings(true, new RelLength(0.002)));
            p = ProjectEdits.SetStripSetGeometry(p, id, geometry);
            p = ProjectEdits.SetStripSetSources(p, id, sources);
            return id;
        }
        var s1 = Add(new StraightGeometry(0, RelLength.Zero), 0.07, src[0], src[1]);
        var s2 = Add(new StraightGeometry(90, RelLength.Zero), 0.06, src[1], src[2]);
        var s3 = Add(new SineGeometry(45, new RelLength(0.02), 2, 0), 0.05, src[2]);
        var s4 = Add(new StraightGeometry(135, new RelLength(0.02)), 0.05, src[0]);
        p = ProjectEdits.SetPairPattern(p, new SetPair(s1, s2), WeavePattern.Satin5);
        p = ProjectEdits.SetPairPattern(p, new SetPair(s1, s3), WeavePattern.Basket2x2);
        p = ProjectEdits.SetPairPattern(p, new SetPair(s2, s4), WeavePattern.Twill2x2);
        p = ProjectEdits.SetShadow(p, new ShadowSettings(true, new RelLength(0.004), 0.6, new RelLength(0.004), new RelLength(0.003)));
        StripRef S(StripSetId set, int number = 0) => new(set, number);
        p = ProjectEdits.FlipCrossing(p, new StripPair(S(s2, 1), S(s4)));
        p = ProjectEdits.SetOverride(p, new StripPair(S(s1), S(s2)), S(s2));
        p = ProjectEdits.SetOverride(p, new StripPair(S(s2), S(s3)), S(s3));
        p = ProjectEdits.SetOverride(p, new StripPair(S(s3), S(s1)), S(s1));
        var errors = p.Validate();
        if (errors.Count > 0) throw new InvalidOperationException(string.Join("; ", errors));
        return p;
    }

    private void AssertMatchesReference(TempDir dir, string project, bool expectReferenceBlocks)
    {
        var cache = dir.File("cache");
        var s = Run("export", project, "--cache", cache, "--stats",
            "--target", dir.File("s.png"), "--target", dir.File("s.tif"), "--format", "tiff16");
        Assert.True(s.Code == ExitCodes.Ok, s.ToString());
        var r = Run("export", project, "--cache", cache, "--stats", "--renderer", "reference",
            "--target", dir.File("r.png"), "--target", dir.File("r.tif"), "--format", "tiff16");
        Assert.True(r.Code == ExitCodes.Ok, r.ToString());
        var stats = Assert.Single(s.Lines("stats"));
        Assert.Equal("shader", stats["renderer"]);
        Assert.Equal("reference", Assert.Single(r.Lines("stats"))["renderer"]);
        var referenceBlocks = long.Parse(stats["reference_blocks"], System.Globalization.CultureInfo.InvariantCulture);
        var blocks = long.Parse(stats["blocks"], System.Globalization.CultureInfo.InvariantCulture);
        output.WriteLine($"reference blocks {referenceBlocks} of {blocks}");
        Assert.True(blocks > 0, "no blocks counted");
        if (expectReferenceBlocks) Assert.True(referenceBlocks > 0 && referenceBlocks < blocks, $"{referenceBlocks} of {blocks}");
        else Assert.Equal(0, referenceBlocks);
        var curve = TransferCurve.For(ProjectFile.Load(project).Project.ColorSpace);
        foreach (var (a, b) in new[] { ("s.png", "r.png"), ("s.tif", "r.tif") })
        {
            var (mean, p99) = DeltaE(Decoded.Load(dir.File(a)), Decoded.Load(dir.File(b)), curve);
            output.WriteLine($"{a} vs {b}: mean ΔE2000 {mean:F3}, p99 {p99:F3}");
            Assert.True(mean <= 1 && p99 <= 3, $"{a}: mean {mean:F3}, p99 {p99:F3}");
        }
    }

    private static (double Mean, double P99) DeltaE(Decoded a, Decoded b, TransferCurve curve)
    {
        Assert.Equal((a.Width, a.Height, a.Bands, a.Bits), (b.Width, b.Height, b.Bands, b.Bits));
        var max = (1 << a.Bits) - 1.0;
        var n = a.Width * a.Height;
        var d = new double[n];
        ColorDifference.Lab Lab(Decoded img, int o) => ColorDifference.FromLinearSrgb(curve.ToLinear(img.Samples[o] / max),
            curve.ToLinear(img.Samples[o + 1] / max), curve.ToLinear(img.Samples[o + 2] / max));
        for (var i = 0; i < n; i++) d[i] = ColorDifference.DeltaE2000(Lab(a, i * a.Bands), Lab(b, i * a.Bands));
        var mean = d.Average();
        Array.Sort(d);
        return (mean, d[(int)Math.Ceiling(0.99 * n) - 1]);
    }
}
