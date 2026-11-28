using NetVips;
using PhotoWeaving.Core.Model;
using PhotoWeaving.Imaging.Export;

namespace PhotoWeaving.Imaging.Tests.Export;

/// <summary>Embedded profiles and the working space → profile conversion, checked against lcms (libvips icc_transform).</summary>
public class IccProfileTests
{
    /// <summary>Largest difference to lcms, in output levels (measured values in the report).</summary>
    private const int MaxDiff8 = 1, MaxDiff16 = 32, MaxDiffModel16 = 2, LcmsFloor16 = 8192;

    [Fact]
    public void Adobe_compatible_profile_has_adobe_rgb_colorants_and_gamma()
    {
        byte[] p = IccProfiles.AdobeRgbCompatible;
        Assert.Equal(IccProfiles.AdobeRgbCompatibleDescription, IccProfiles.Description(p));
        double[] m = IccProfiles.Colorants(p);
        // D50-adapted colorants published for Adobe RGB (1998) (columns r, g, b).
        double[] published = [0.6097, 0.2053, 0.1492, 0.3111, 0.6257, 0.0632, 0.0195, 0.0609, 0.7446];
        for (int i = 0; i < 9; i++) Assert.True(Math.Abs(m[i] - published[i]) < 3e-4, $"colorant {i}: {m[i]:F5} vs {published[i]}");
        Assert.InRange(m[0] + m[1] + m[2], 0.9637, 0.9647);
        Assert.InRange(m[6] + m[7] + m[8], 0.8244, 0.8254);
        Assert.Equal("sRGB", IccProfiles.Description(IccProfiles.Srgb));
    }

    [Fact]
    public void Lcms_accepts_the_generated_profile()
    {
        using var dir = new TempDir();
        string path = dir.File("a98.icc");
        File.WriteAllBytes(path, IccProfiles.AdobeRgbCompatible);
        using var image = (Image.Black(4, 4, bands: 3) + new double[] { 200, 100, 50 }).Cast(Enums.BandFormat.Uchar).Copy(interpretation: Enums.Interpretation.Srgb);
        using var converted = image.IccTransform(path, inputProfile: "srgb", intent: Enums.Intent.Relative);
        Assert.Equal(3, converted.Bands);
    }

    [Fact]
    public void Adobe_working_space_to_srgb_png_matches_lcms()
    {
        using var dir = new TempDir();
        var src = new SyntheticTileSource(700, 500, TilePixelFormat.Rgba8Premultiplied, WorkingColorSpace.AdobeRgb, alpha: false);
        string png = dir.File("srgb.png");
        Exporter.Run(new ExportJob(src, [new ExportTarget(png, ExportFormat.Png, WorkingColorSpace.Srgb)]));
        var d = Decoded.Load(png);
        Assert.Equal(4, d.Bands);
        Assert.Equal(IccProfiles.Srgb, d.Icc);

        string a98 = dir.File("a98.icc");
        File.WriteAllBytes(a98, IccProfiles.AdobeRgbCompatible);
        var input = new byte[src.Width * src.Height * 3];
        for (int y = 0; y < src.Height; y++)
            for (int x = 0; x < src.Width; x++)
            {
                var p = src.Premultiplied8(x, y);
                int o = (y * src.Width + x) * 3;
                (input[o], input[o + 1], input[o + 2]) = (p.R, p.G, p.B);
            }

        using var img = Image.NewFromMemory(input, src.Width, src.Height, 3, Enums.BandFormat.Uchar).Copy(interpretation: Enums.Interpretation.Srgb);
        using var lcms = img.IccTransform("srgb", inputProfile: a98, intent: Enums.Intent.Relative, depth: 8);
        var reference = lcms.WriteToMemory<byte>();
        int max = 0;
        for (int i = 0; i < src.Width * src.Height; i++)
            for (int c = 0; c < 3; c++)
                max = Math.Max(max, Math.Abs(d.Samples[i * 4 + c] - reference[i * 3 + c]));
        Console.WriteLine($"::notice::Adobe RGB -> sRGB, 8 bit, max diff to lcms {max}");
        Assert.InRange(max, 0, MaxDiff8);
    }

    [Fact]
    public void Srgb_working_space_to_adobe_tiff16_matches_lcms()
    {
        using var dir = new TempDir();
        var src = new SyntheticTileSource(600, 400, TilePixelFormat.RgbaF32Premultiplied, WorkingColorSpace.Srgb, alpha: false);
        string tif = dir.File("a98.tif");
        Exporter.Run(new ExportJob(src, [new ExportTarget(tif, ExportFormat.Tiff16, WorkingColorSpace.AdobeRgb)]));
        var d = Decoded.Load(tif);
        Assert.Equal(IccProfiles.AdobeRgbCompatible, d.Icc);

        string a98 = dir.File("a98.icc");
        File.WriteAllBytes(a98, IccProfiles.AdobeRgbCompatible);
        var input = new ushort[src.Width * src.Height * 3];
        for (int y = 0; y < src.Height; y++)
            for (int x = 0; x < src.Width; x++)
            {
                var e = ExportFormatTests.Expected16(src.PremultipliedF(x, y).R, src.PremultipliedF(x, y).G, src.PremultipliedF(x, y).B, 1f);
                int o = (y * src.Width + x) * 3;
                (input[o], input[o + 1], input[o + 2]) = ((ushort)e[0], (ushort)e[1], (ushort)e[2]);
            }

        using var img = Image.NewFromMemory(input, src.Width, src.Height, 3, Enums.BandFormat.Ushort).Copy(interpretation: Enums.Interpretation.Rgb16);
        using var lcms = img.IccTransform(a98, inputProfile: "srgb", intent: Enums.Intent.Relative, depth: 16);
        var reference = lcms.WriteToMemory<ushort>();
        // lcms 16-bit transforms use tabulated curves, coarse where the Adobe RGB gamma is steep (near black):
        // lcms is the reference above 1/8 of the range (measured max diff: 878 levels above 1/32, 125 above 1/16,
        // 26 above 1/8, 10 above 1/2); everywhere, a double-precision evaluation of the same model.
        double[] m = IccProfiles.Mul(IccProfiles.Invert(IccProfiles.Colorants(IccProfiles.AdobeRgbCompatible)), IccProfiles.Colorants(IccProfiles.Srgb));
        int maxLcms = 0, maxExact = 0;
        for (int y = 0; y < src.Height; y++)
            for (int x = 0; x < src.Width; x++)
            {
                int i = y * src.Width + x;
                var (r, g, b, _) = src.Straight(x, y);
                double[] lin = [SrgbToLinear(r), SrgbToLinear(g), SrgbToLinear(b)];
                for (int c = 0; c < 3; c++)
                {
                    int ours = d.Samples[i * 4 + c];
                    if (reference[i * 3 + c] >= LcmsFloor16) maxLcms = Math.Max(maxLcms, Math.Abs(ours - reference[i * 3 + c]));
                    double l = Math.Clamp(m[c * 3] * lin[0] + m[c * 3 + 1] * lin[1] + m[c * 3 + 2] * lin[2], 0, 1);
                    int exact = (int)Math.Round(Math.Pow(l, 256.0 / 563.0) * 65535);
                    maxExact = Math.Max(maxExact, Math.Abs(ours - exact));
                }
            }

        Console.WriteLine($"::notice::sRGB -> Adobe RGB, 16 bit, max diff to lcms {maxLcms} (lcms >= {LcmsFloor16}), to double model {maxExact}");
        Assert.InRange(maxLcms, 0, MaxDiff16);
        Assert.InRange(maxExact, 0, MaxDiffModel16);
    }

    private static double SrgbToLinear(double v) => v <= 0.04045 ? v / 12.92 : Math.Pow((v + 0.055) / 1.055, 2.4);
}
