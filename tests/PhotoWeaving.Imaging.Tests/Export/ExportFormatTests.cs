using PhotoWeaving.Core.Model;
using PhotoWeaving.Imaging.Export;

namespace PhotoWeaving.Imaging.Tests.Export;

/// <summary>Every format, dimensions, embedded profile, alpha, pixels after reading back.</summary>
public class ExportFormatTests
{
    // 3 tiles across with a partial edge tile, 2 bands of 1024 rows (or 6 of 256).
    private const int W = 2500, H = 1300;

    /// <summary>JPEG Q 92 and lossy WebP Q 92 on the synthetic scene, 8-bit samples; measured 47.5 and 48.4 dB.</summary>
    internal const double LossyPsnrThresholdDb = 40;

    private static ExportResult Export(ITileSource src, TempDir dir, params ExportTarget[] targets) =>
        Exporter.Run(new ExportJob(src, targets) { Options = ExportOptions.Default with { BandHeight = 256 } });

    [Theory]
    [InlineData(ExportFormat.Png, WorkingColorSpace.Srgb)]
    [InlineData(ExportFormat.Tiff8, WorkingColorSpace.AdobeRgb)]
    [InlineData(ExportFormat.WebPLossless, WorkingColorSpace.Srgb)]
    public void Lossless_8bit_with_alpha_reads_back_equal(ExportFormat format, WorkingColorSpace space)
    {
        using var dir = new TempDir();
        // WebP is limited to 16 383 px per side and 20 Mpx; the canvas fits.
        var src = new SyntheticTileSource(W, H, TilePixelFormat.Rgba8Premultiplied, space);
        string path = dir.File("out" + format);
        var result = Export(src, dir, new ExportTarget(path, format, Profile: space));

        var d = Decoded.Load(path);
        Assert.Equal((W, H, 4, 8), (d.Width, d.Height, d.Bands, d.Bits));
        Assert.Equal(IccProfiles.For(space), d.Icc);
        Assert.Equal(space == WorkingColorSpace.Srgb ? "sRGB" : IccProfiles.AdobeRgbCompatibleDescription, IccProfiles.Description(d.Icc));
        int mismatches = 0, transparent = 0, partial = 0;
        for (int y = 0; y < H; y++)
            for (int x = 0; x < W; x++)
            {
                var p = src.Premultiplied8(x, y);
                int a = d.At(x, y, 3);
                if (a == 0) transparent++;
                else if (a < 255) partial++;
                if (a != p.A || Pre(d.At(x, y, 0), a) != p.R || Pre(d.At(x, y, 1), a) != p.G || Pre(d.At(x, y, 2), a) != p.B) mismatches++;
            }

        Assert.Equal(0, mismatches);
        Assert.True(transparent > 1000 && partial > 1000, $"alpha coverage: {transparent} transparent, {partial} partial");
        Assert.Single(result.Files);
        Assert.Equal(new[] { Path.GetFileName(path) }, dir.Entries());
    }

    [Fact]
    public void Tiff16_from_float_keeps_16_bits_and_alpha()
    {
        using var dir = new TempDir();
        var src = new SyntheticTileSource(W, H, TilePixelFormat.RgbaF32Premultiplied);
        string path = dir.File("out16.tif");
        Export(src, dir, new ExportTarget(path, ExportFormat.Tiff16));

        var d = Decoded.Load(path);
        Assert.Equal((W, H, 4, 16), (d.Width, d.Height, d.Bands, d.Bits));
        Assert.Equal(IccProfiles.Srgb, d.Icc);
        int mismatches = 0, not8bit = 0;
        var distinct = new HashSet<int>();
        for (int y = 0; y < H; y++)
            for (int x = 0; x < W; x++)
            {
                var (r, g, b, a) = src.PremultipliedF(x, y);
                int[] expected = Expected16(r, g, b, a);
                for (int c = 0; c < 4; c++)
                {
                    int v = d.At(x, y, c);
                    if (v != expected[c]) mismatches++;
                    if (v % 257 != 0) not8bit++;
                    if (c == 2) distinct.Add(v);
                }
            }

        Assert.Equal(0, mismatches);
        Assert.True(not8bit > W * H, $"only {not8bit} samples off the 8-bit grid");
        Assert.True(distinct.Count > 4096, $"blue has {distinct.Count} levels");
    }

    [Fact]
    public void Png_with_background_is_flattened_to_rgb()
    {
        using var dir = new TempDir();
        var src = new SyntheticTileSource(W, H, TilePixelFormat.Rgba8Premultiplied);
        var bg = new ExportBackground(0.2, 0.4, 0.9);
        string path = dir.File("flat.png");
        Export(src, dir, new ExportTarget(path, ExportFormat.Png, Background: bg));

        var d = Decoded.Load(path);
        Assert.Equal((W, H, 3), (d.Width, d.Height, d.Bands));
        int mismatches = 0;
        for (int y = 0; y < H; y++)
            for (int x = 0; x < W; x++)
            {
                var e = Flat8(src.Premultiplied8(x, y), bg);
                if (d.At(x, y, 0) != e[0] || d.At(x, y, 1) != e[1] || d.At(x, y, 2) != e[2]) mismatches++;
            }

        Assert.Equal(0, mismatches);
    }

    [Fact]
    public void Jpeg_is_rgb_on_background_with_profile_and_psnr_above_threshold()
    {
        using var dir = new TempDir();
        var src = new SyntheticTileSource(W, H, TilePixelFormat.Rgba8Premultiplied, WorkingColorSpace.AdobeRgb);
        string path = dir.File("out.jpg");
        Export(src, dir, new ExportTarget(path, ExportFormat.Jpeg, WorkingColorSpace.AdobeRgb, Quality: 92, Background: ExportBackground.White));

        var d = Decoded.Load(path);
        Assert.Equal((W, H, 3), (d.Width, d.Height, d.Bands));
        Assert.Equal(IccProfiles.AdobeRgbCompatible, d.Icc);
        var got = new List<double>();
        var want = new List<double>();
        for (int y = 0; y < H; y++)
            for (int x = 0; x < W; x++)
            {
                var e = Flat8(src.Premultiplied8(x, y), ExportBackground.White);
                for (int c = 0; c < 3; c++)
                {
                    got.Add(d.At(x, y, c));
                    want.Add(e[c]);
                }
            }

        double psnr = Metrics.Psnr(got, want, 255);
        Console.WriteLine($"::notice::JPEG Q92 PSNR {psnr:F2} dB");
        Assert.True(psnr > LossyPsnrThresholdDb, $"PSNR {psnr:F2} dB");
    }

    [Fact]
    public void WebP_lossy_keeps_alpha_and_psnr_above_threshold()
    {
        using var dir = new TempDir();
        var src = new SyntheticTileSource(W, H, TilePixelFormat.Rgba8Premultiplied);
        string path = dir.File("out.webp");
        Export(src, dir, new ExportTarget(path, ExportFormat.WebPLossy, Quality: 92));

        var d = Decoded.Load(path);
        Assert.Equal((W, H, 4), (d.Width, d.Height, d.Bands));
        Assert.Equal(IccProfiles.Srgb, d.Icc);
        var got = new List<double>();
        var want = new List<double>();
        for (int y = 0; y < H; y++)
            for (int x = 0; x < W; x++)
            {
                var p = src.Premultiplied8(x, y);
                int a = d.At(x, y, 3);
                got.AddRange([Pre(d.At(x, y, 0), a), Pre(d.At(x, y, 1), a), Pre(d.At(x, y, 2), a), a]);
                want.AddRange([p.R, p.G, p.B, p.A]);
            }

        double psnr = Metrics.Psnr(got, want, 255);
        Console.WriteLine($"::notice::WebP Q92 PSNR (premultiplied RGBA) {psnr:F2} dB");
        Assert.True(psnr > LossyPsnrThresholdDb, $"PSNR {psnr:F2} dB");
    }

    internal static int Pre(int u, int a) => (u * a + 127) / 255;

    /// <summary>Same float operations as the exporter's row encoder.</summary>
    internal static int[] Expected16(float r, float g, float b, float a)
    {
        a = Math.Clamp(a, 0f, 1f);
        float inv = a > 0f ? 1f / a : 0f;
        int Q(float v) => Math.Clamp((int)(v * 65535f + 0.5f), 0, 65535);
        return a > 0f
            ? [Q(Math.Clamp(r * inv, 0f, 1f)), Q(Math.Clamp(g * inv, 0f, 1f)), Q(Math.Clamp(b * inv, 0f, 1f)), Q(a)]
            : [0, 0, 0, 0];
    }

    internal static int[] Flat8((byte R, byte G, byte B, byte A) p, ExportBackground bg)
    {
        float k = 1f - p.A * (1f / 255f);
        int Q(float v) => Math.Clamp((int)(Math.Clamp(v, 0f, 1f) * 255f + 0.5f), 0, 255);
        return
        [
            Q(p.R * (1f / 255f) + (float)bg.R * k),
            Q(p.G * (1f / 255f) + (float)bg.G * k),
            Q(p.B * (1f / 255f) + (float)bg.B * k),
        ];
    }
}
