using NetVips;
using PhotoWeaving.Imaging.Import;

namespace PhotoWeaving.Imaging.Tests.Import;

/// <summary>The proxy keeps alpha and is downscaled on premultiplied values.</summary>
public class PremultiplyTests
{
    /// <summary>
    /// Opaque red stripes next to fully transparent pure green. In premultiplied space R equals A and G is 0 everywhere,
    /// and any linear resampling keeps that. Resampling straight colour would mix green into edge pixels.
    /// </summary>
    [Theory]
    [InlineData(SourceFormat.Png, 8)]
    [InlineData(SourceFormat.Png, 16)]
    [InlineData(SourceFormat.WebP, 8)]
    [InlineData(SourceFormat.Tiff, 8)]
    [InlineData(SourceFormat.Tiff, 16)]
    public void Opaque_transparent_edge_has_no_colour_fringe(SourceFormat format, int bits)
    {
        using var dir = new TempDir();
        var max = bits == 16 ? 65535 : 255;
        var pixels = TestPixels.Create(3001, 700, 4, bits, (x, y, c) =>
        {
            var opaque = (x / 37 + y / 53) % 2 == 0;
            return c switch { 0 => opaque ? max : 0, 1 => opaque ? 0 : max, 2 => 0, _ => opaque ? max : 0 };
        });
        var path = TestImages.Write(dir, "edge", pixels, format);

        var proxy = SourceImporter.Import(path).Proxy;
        Assert.Equal(SourceImporter.ProxySize(3001, 700), (proxy.Width, proxy.Height));
        var span = proxy.Pixels.Span;
        var partial = 0;
        for (var i = 0; i < span.Length; i += 4)
        {
            Assert.True(Math.Abs(span[i] - span[i + 3]) <= 1, $"R {span[i]} != A {span[i + 3]} at byte {i}");
            Assert.Equal(0, span[i + 1]);
            Assert.Equal(0, span[i + 2]);
            if (span[i + 3] is > 0 and < 255) partial++;
        }
        Assert.True(partial > 1000, "the downscale should produce partially transparent edge pixels");
    }

    /// <summary>Proxy equals a reference built in the test: premultiply, the same Lanczos3 resize, round (±1).</summary>
    [Theory]
    [InlineData(SourceFormat.Png, 4, 8)]
    [InlineData(SourceFormat.Png, 4, 16)]
    [InlineData(SourceFormat.Tiff, 2, 16)]
    [InlineData(SourceFormat.WebP, 4, 8)]
    public void Downscaled_proxy_matches_premultiplied_reference(SourceFormat format, int channels, int bits)
    {
        using var dir = new TempDir();
        var max = bits == 16 ? 65535 : 255;
        var random = new Random(1234);
        var pixels = TestPixels.Create(2900, 1100, channels, bits, (x, y, c) =>
            c == channels - 1
                ? ((x / 9 + y / 7) % 3) switch { 0 => 0, 1 => max, _ => random.Next(max + 1) }
                : random.Next(max + 1));
        var path = TestImages.Write(dir, "ref", pixels, format);

        var proxy = SourceImporter.Import(path).Proxy;
        var (pw, ph) = SourceImporter.ProxySize(2900, 1100);
        Assert.Equal((pw, ph), (proxy.Width, proxy.Height));

        var colours = channels - 1;
        var premultiplied = new float[pixels.Data.Length];
        for (var p = 0; p < pixels.Width * pixels.Height; p++)
        {
            var a = pixels.Data[p * channels + colours];
            for (var c = 0; c < colours; c++)
                premultiplied[p * channels + c] = (float)(pixels.Data[p * channels + c] * (double)a / max);
            premultiplied[p * channels + colours] = a;
        }
        using var raw = Image.NewFromMemory(premultiplied, pixels.Width, pixels.Height, channels, Enums.BandFormat.Float);
        using var resized = raw.Resize((double)pw / pixels.Width, kernel: Enums.Kernel.Lanczos3,
            vscale: (double)ph / pixels.Height);
        var reference = resized.WriteToMemory<float>();
        var depth = bits == 16 ? 257.0 : 1.0;

        var span = proxy.Pixels.Span;
        var worst = 0.0;
        for (var p = 0; p < pw * ph; p++)
        {
            var alpha = Math.Clamp(Math.Round(reference[p * channels + colours] / depth), 0, 255);
            var colour = Math.Clamp(Math.Round(reference[p * channels] / depth), 0, alpha);
            worst = Math.Max(worst, Math.Abs(span[p * 4 + 3] - alpha));
            for (var c = 0; c < 3; c++)
            {
                var expected = colours == 1 ? colour : Math.Clamp(Math.Round(reference[p * channels + c] / depth), 0, alpha);
                worst = Math.Max(worst, Math.Abs(span[p * 4 + c] - expected));
            }
        }
        Assert.True(worst <= 1, $"largest difference from the premultiplied reference: {worst}");
    }
}
