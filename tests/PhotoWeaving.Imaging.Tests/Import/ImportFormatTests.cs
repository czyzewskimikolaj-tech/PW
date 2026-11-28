using PhotoWeaving.Imaging.Import;

namespace PhotoWeaving.Imaging.Tests.Import;

/// <summary>Every input format and depth, alpha, ICC profile, sources at or below proxy size.</summary>
public class ImportFormatTests
{
    public static TheoryData<SourceFormat, int, int> Layouts() => new()
    {
        // format, channels (1 gray, 2 gray+alpha, 3 RGB, 4 RGBA), bits
        { SourceFormat.Jpeg, 3, 8 },
        { SourceFormat.Jpeg, 1, 8 },
        { SourceFormat.Png, 3, 8 },
        { SourceFormat.Png, 4, 8 },
        { SourceFormat.Png, 1, 8 },
        { SourceFormat.Png, 2, 8 },
        { SourceFormat.Png, 3, 16 },
        { SourceFormat.Png, 4, 16 },
        { SourceFormat.Png, 2, 16 },
        { SourceFormat.WebP, 3, 8 },
        { SourceFormat.WebP, 4, 8 },
        { SourceFormat.Tiff, 3, 8 },
        { SourceFormat.Tiff, 4, 8 },
        { SourceFormat.Tiff, 1, 8 },
        { SourceFormat.Tiff, 3, 16 },
        { SourceFormat.Tiff, 4, 16 },
        { SourceFormat.Tiff, 2, 16 },
    };

    private static TestPixels Pattern(int channels, int bits)
    {
        var max = bits == 16 ? 65535 : 255;
        var colours = channels <= 2 ? 1 : 3;
        // Smooth colour ramps (JPEG friendly) and an alpha ramp from 0 to opaque.
        return TestPixels.Create(96, 64, channels, bits, (x, y, c) => c < colours
            ? (int)Math.Round(max * ((x * (c + 1) + y * (3 - c)) % 97) / 96.0)
            : (int)Math.Round(max * x / 95.0));
    }

    [Theory]
    [MemberData(nameof(Layouts))]
    public void Metadata_and_proxy_match_the_source(SourceFormat format, int channels, int bits)
    {
        using var dir = new TempDir();
        var pixels = Pattern(channels, bits);
        var path = TestImages.Write(dir, $"src{channels}x{bits}", pixels, format);

        var info = SourceImporter.Inspect(path);
        Assert.Equal(format, info.Format);
        Assert.Equal((96, 64), (info.WidthPx, info.HeightPx));
        Assert.Equal((96, 64), (info.StoredWidthPx, info.StoredHeightPx));
        Assert.Equal(ExifOrientation.Normal, info.Orientation);
        Assert.Equal(bits, info.BitsPerChannel);
        Assert.Equal(pixels.HasAlpha, info.HasAlpha);
        Assert.Equal(pixels.IsGray, info.IsGrayscale);
        Assert.Equal(SourceColorProfile.AssumedSrgb, info.Profile);
        Assert.False(info.Profile.IsEmbedded);

        var result = SourceImporter.Import(path);
        Assert.Equal(info, result.Info);
        var proxy = result.Proxy;
        Assert.Equal((96, 64), (proxy.Width, proxy.Height));
        Assert.Equal((96, 64), (proxy.SourceWidthPx, proxy.SourceHeightPx));
        Assert.Equal(ProxyPixelFormat.Rgba8888Premultiplied, proxy.PixelFormat);
        Assert.Equal(96 * 64 * 4, proxy.Pixels.Length);

        // JPEG is lossy: the reference is libvips' own decode of the file.
        var reference = format == SourceFormat.Jpeg ? TestPixels.Decode(path) : pixels;
        for (var y = 0; y < 64; y += 7)
        for (var x = 0; x < 96; x += 5)
        {
            var expected = reference.ExpectedPremultiplied8(x, y);
            var actual = TestImages.ProxyPixel(proxy, x, y);
            Assert.True(Close(expected, actual, 1), $"({x},{y}) expected {expected}, got {actual}");
        }
    }

    [Theory]
    [InlineData(SourceFormat.Jpeg)]
    [InlineData(SourceFormat.Png)]
    [InlineData(SourceFormat.WebP)]
    [InlineData(SourceFormat.Tiff)]
    public void Embedded_icc_profile_is_kept_byte_for_byte(SourceFormat format)
    {
        using var dir = new TempDir();
        var icc = TestImages.P3Profile();
        var path = TestImages.Write(dir, "icc", Pattern(3, 8), format, icc);

        var info = SourceImporter.Inspect(path);
        Assert.True(info.Profile.IsEmbedded);
        Assert.Equal(icc, info.Profile.IccBytes.ToArray());

        var proxy = SourceImporter.Import(path).Proxy;
        Assert.Equal(icc, proxy.Profile.IccBytes.ToArray());
    }

    [Fact]
    public void Sixteen_bit_icc_profile_is_kept()
    {
        using var dir = new TempDir();
        var icc = TestImages.P3Profile();
        var path = TestImages.Write(dir, "icc16", Pattern(4, 16), SourceFormat.Tiff, icc);
        Assert.Equal(icc, SourceImporter.Import(path).Proxy.Profile.IccBytes.ToArray());
    }

    [Fact]
    public void Content_decides_the_format_not_the_extension()
    {
        using var dir = new TempDir();
        var png = TestImages.Write(dir, "really-png", Pattern(4, 8), SourceFormat.Png);
        var misnamed = dir.File("really-png.jpg");
        File.Move(png, misnamed);
        var result = SourceImporter.Import(misnamed);
        Assert.Equal(SourceFormat.Png, result.Info.Format);
        Assert.True(result.Info.HasAlpha);
    }

    [Theory]
    [InlineData(3000, 2000, 2560, 1707)]
    [InlineData(2000, 3000, 1707, 2560)]
    [InlineData(2560, 100, 2560, 100)]
    [InlineData(2561, 2561, 2560, 2560)]
    [InlineData(100_000, 10, 2560, 1)]
    [InlineData(12_000, 9_000, 2560, 1920)]
    [InlineData(17, 9, 17, 9)]
    public void Proxy_size_has_longer_side_2560_and_never_enlarges(int w, int h, int pw, int ph) =>
        Assert.Equal((pw, ph), SourceImporter.ProxySize(w, h));

    [Fact]
    public void Large_source_gets_a_2560_px_proxy()
    {
        using var dir = new TempDir();
        var path = TestImages.WriteNoise(dir, "big", 5000, 3000, SourceFormat.Jpeg);
        var result = SourceImporter.Import(path);
        Assert.Equal((5000, 3000), (result.Info.WidthPx, result.Info.HeightPx));
        Assert.Equal((2560, 1536), (result.Proxy.Width, result.Proxy.Height));
        Assert.Equal(2560.0 / 5000, result.Proxy.Scale, 6);
    }

    private static bool Close((int, int, int, int) a, (int, int, int, int) b, int tolerance) =>
        Math.Abs(a.Item1 - b.Item1) <= tolerance && Math.Abs(a.Item2 - b.Item2) <= tolerance
        && Math.Abs(a.Item3 - b.Item3) <= tolerance && Math.Abs(a.Item4 - b.Item4) <= 1;
}
