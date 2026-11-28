using PhotoWeaving.Core.Geometry;
using PhotoWeaving.Core.Model;
using PhotoWeaving.Render.Reference;
using PhotoWeaving.Render.Sources;
using PhotoWeaving.Render.Tests.Scenes;

namespace PhotoWeaving.Render.Tests.Reference;

/// <summary>Adobe RGB working space (linearisation and encoding) and 16-bit / float sources without 8-bit truncation.</summary>
public class WorkingSpaceAndDepthTests
{
    [Fact]
    public void Adobe_rgb_curve_is_the_pure_power_563_256()
    {
        // Adobe RGB (1998) §4.3.4.2: gamma 2 51/256 = 2.19921875; 0.5 → 0.217756 linear, linear 0.5 → 0.729658 encoded
        Assert.Equal(0.217756, TransferCurve.AdobeRgb.ToLinear(0.5), 6);
        Assert.Equal(0.729658, TransferCurve.AdobeRgb.ToEncoded(0.5), 6);
        Assert.Same(TransferCurve.AdobeRgb, TransferCurve.For(WorkingColorSpace.AdobeRgb));
    }

    [Theory]
    [InlineData(WorkingColorSpace.Srgb, 0.735357)]
    [InlineData(WorkingColorSpace.AdobeRgb, 0.729658)]
    public void Half_covered_edge_blends_in_linear_light_of_the_working_space(WorkingColorSpace space, double expected)
    {
        // white strip edge over black: linear 0.5, written with the working space's curve
        var builder = new SceneBuilder(64, 64);
        var white = builder.Source(SyntheticSources.Create(64, 64, SyntheticSources.Flat(1, 1, 1)));
        builder.Background(0, 0, 0).Edit(p => ProjectEdits.SetColorSpace(p, space));
        builder.Set(new StraightGeometry(0, new RelLength(0.5 / 64)), 10.0 / 64, 20.0 / 64, white);
        var r = builder.Build("linear-" + space).Renderer();
        var px = r.RenderF32(new TileRect(10, 27, 1, 1)); // strip 0 spans y ∈ [27.5, 37.5]
        Assert.Equal(expected, px[0], 5);
        Assert.Equal(1.0, px[3], 6);
    }

    [Fact]
    public void Adobe_rgb_mixes_two_sources_in_its_own_linear_light()
    {
        // strip edge of a 0.3 source over a 0.9 background: 50/50 in Adobe RGB linear light, not in sRGB linear light
        var builder = new SceneBuilder(64, 64);
        var grey = builder.Source(SyntheticSources.Create(64, 64, SyntheticSources.Flat(0.3, 0.3, 0.3)));
        builder.Background(0, 0, 0).Edit(p => ProjectEdits.SetColorSpace(p, WorkingColorSpace.AdobeRgb))
            .Edit(p => ProjectEdits.SetBackground(p, new Background(false, new ColorRgb8(230, 230, 230))));
        builder.Set(new StraightGeometry(0, new RelLength(0.5 / 64)), 10.0 / 64, 20.0 / 64, grey);
        var r = builder.Build("adobe-mix").Renderer();
        const double g = 563.0 / 256;
        var v = 0.3 * 255;
        double source = Math.Round(v) / 255, bg = 230 / 255.0;
        var expected = Math.Pow(0.5 * Math.Pow(source, g) + 0.5 * Math.Pow(bg, g), 1 / g);
        var half = r.RenderF32(new TileRect(10, 27, 1, 1));
        var full = r.RenderF32(new TileRect(10, 32, 1, 1));
        Assert.Equal(expected, half[0], 5);
        Assert.Equal(source, full[0], 6); // encoding is the inverse of linearisation
        var srgb = TransferCurve.Srgb.ToEncoded(0.5 * TransferCurve.Srgb.ToLinear(source) + 0.5 * TransferCurve.Srgb.ToLinear(bg));
        Assert.True(Math.Abs(srgb - expected) > 1e-3, "the test would not tell the curves apart");
    }

    public static TheoryData<SourceSampleType, SourceAlphaMode, double, double> HighDepthCases() => new()
    {
        // step below one 8-bit level (1/255): 8-bit truncation would leave at most 2 distinct values in 64 columns
        { SourceSampleType.UInt16, SourceAlphaMode.Straight, 3 / 65535.0, 2e-6 },
        { SourceSampleType.UInt16, SourceAlphaMode.Premultiplied, 3 / 65535.0, 2e-6 },
        // step below one 16-bit level (1/65535): 16-bit truncation would leave at most 2 distinct values
        { SourceSampleType.Float32, SourceAlphaMode.Straight, 1.0 / (1 << 21), 1e-7 },
        { SourceSampleType.Float32, SourceAlphaMode.Premultiplied, 1.0 / (1 << 21), 1e-7 },
    };

    [Theory, MemberData(nameof(HighDepthCases))]
    public void High_depth_source_is_not_truncated_to_8_bit(SourceSampleType type, SourceAlphaMode mode, double step, double tolerance)
    {
        const int w = 64, h = 8;
        var source = SyntheticSources.Create(w, h, (x, _) => (0.4 + x * step, 0.6 - x * step, 0.2, 1), type, mode);
        var builder = new SceneBuilder(w, h);
        var id = builder.Source(source); // same size as the canvas: source pixel centres on output pixel centres
        builder.Background(0, 0, 0).Shadow(0, 0, 0, 0, enabled: false);
        builder.Set(new StraightGeometry(0, RelLength.Zero), 3, null, id);
        var image = builder.Build("depth-" + type).Renderer().RenderF32(new TileRect(0, 0, w, h));

        var stored = new byte[w * h * SourceImages.BytesPerPixel(type)];
        source.ReadRegion(0, 0, w, h, stored, w * SourceImages.BytesPerPixel(type));
        var reds = new HashSet<float>();
        for (var x = 0; x < w; x++)
        {
            var o = (3 * w + x) * 4;
            double expectedR = Stored(stored, type, 3 * w + x, 0), expectedG = Stored(stored, type, 3 * w + x, 1);
            Assert.InRange(image[o] - expectedR, -tolerance, tolerance);
            Assert.InRange(image[o + 1] - expectedG, -tolerance, tolerance);
            Assert.Equal(1.0, image[o + 3], 6);
            reds.Add(image[o]);
        }
        Assert.Equal(w, reds.Count);
    }

    private static double Stored(byte[] pixels, SourceSampleType type, int index, int channel) => type switch
    {
        SourceSampleType.UInt16 => BitConverter.ToUInt16(pixels, index * 8 + 2 * channel) / 65535.0,
        _ => BitConverter.ToSingle(pixels, index * 16 + 4 * channel),
    };
}
