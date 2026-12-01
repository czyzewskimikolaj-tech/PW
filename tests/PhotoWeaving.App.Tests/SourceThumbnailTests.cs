using PhotoWeaving.App.ViewModels;
using PhotoWeaving.Core.Model;
using PhotoWeaving.Imaging.Color;
using PhotoWeaving.Imaging.Export;
using PhotoWeaving.Imaging.Import;

namespace PhotoWeaving.App.Tests;

/// <summary>Thumbnails of the sources list: size, aspect ratio, colour and memory.</summary>
public sealed class SourceThumbnailTests
{
    [Theory]
    [InlineData(2560, 1707, 32, 21)]
    [InlineData(1280, 2560, 16, 32)]
    [InlineData(2000, 2000, 32, 32)]
    [InlineData(2560, 40, 32, 1)]
    [InlineData(20, 10, 20, 10)]
    public void Longer_side_is_32_px_and_the_aspect_ratio_is_kept(int proxyW, int proxyH, int w, int h)
    {
        Assert.Equal((w, h), SourceThumbnail.SizeFor(proxyW, proxyH));
        if (proxyW > SourceThumbnail.SizePx || proxyH > SourceThumbnail.SizePx)
        {
            double proxyRatio = (double)proxyW / proxyH, thumbRatio = (double)w / h;
            Assert.True(Math.Abs(Math.Max(w, h) * (proxyRatio > 1 ? 1 / proxyRatio : proxyRatio) - Math.Min(w, h)) <= 0.5 + 1e-9,
                $"{w}x{h} does not keep the ratio of {proxyW}x{proxyH} ({thumbRatio:0.###} vs {proxyRatio:0.###})");
        }
    }

    [Fact]
    public void Downscaling_averages_each_area_and_keeps_premultiplied_alpha()
    {
        // Left half opaque red, right half half-transparent blue (premultiplied: 0,0,128,128).
        var proxy = Proxy(640, 320, (x, _) => x < 320 ? new byte[] { 255, 0, 0, 255 } : [0, 0, 128, 128]);
        var pixels = SourceThumbnail.Downscale(proxy, out int w, out int h);

        Assert.Equal((32, 16), (w, h));
        Assert.Equal(w * h * ProxyImage.BytesPerPixel, pixels.Length);
        Assert.Equal(new byte[] { 255, 0, 0, 255 }, pixels.AsSpan(0, 4).ToArray());
        Assert.Equal(new byte[] { 0, 0, 128, 128 }, pixels.AsSpan((w - 1) * 4, 4).ToArray());
        for (int i = 0; i < pixels.Length; i += 4)
            Assert.True(pixels[i] <= pixels[i + 3] && pixels[i + 1] <= pixels[i + 3] && pixels[i + 2] <= pixels[i + 3],
                $"Pixel {i / 4} is not premultiplied");
    }

    [Fact]
    public void A_thumbnail_holds_at_most_4_KB_of_pixels_and_releases_its_bitmap() => Ui.Run(() =>
    {
        var proxy = Proxy(2560, 1707, (_, _) => [40, 90, 200, 255]);
        var thumbnail = SourceThumbnail.FromProxy(proxy);

        Assert.Equal((32, 21), (thumbnail.Width, thumbnail.Height));
        Assert.True(thumbnail.Bytes <= 4096, $"{thumbnail.Bytes} B");
        Assert.NotNull(thumbnail.Image);
        Assert.Equal(new Avalonia.PixelSize(32, 21), thumbnail.Image.PixelSize);

        thumbnail.Dispose();
        Assert.True(thumbnail.IsDisposed);
        Assert.Null(thumbnail.Image);
        thumbnail.Dispose();
    });

    /// <summary>
    /// A thumbnail of an Adobe RGB proxy shows the colour the canvas shows: the proxy converted to the working space,
    /// within one 8-bit level; in an Adobe RGB project the pixels need no conversion.
    /// </summary>
    [Fact]
    public void Adobe_rgb_thumbnail_matches_the_proxy_in_the_working_space()
    {
        var profile = SourceColorProfile.Embedded(IccProfiles.AdobeRgbCompatible);
        var proxy = Proxy(640, 320, (_, _) => [40, 200, 90, 255], profile);
        var converted = WorkingSpaceProxy.Convert(proxy, WorkingColorSpace.Srgb)!;
        var expected = converted.Samples.Span.Slice(0, 4).ToArray().Select(v => (v + 128) / 257).ToArray();

        var small = SourceThumbnail.Downscale(proxy, out int w, out int h);
        var srgb = SourceThumbnail.InWorkingSpace(proxy, small.ToArray(), w, h, WorkingColorSpace.Srgb);
        for (int i = 0; i < srgb.Length; i += 4)
            for (int c = 0; c < 4; c++)
                Assert.True(Math.Abs(srgb[i + c] - expected[c]) <= 1, $"pixel {i / 4} channel {c}: {srgb[i + c]} vs {expected[c]}");
        Assert.True(Math.Abs(small[1] - expected[1]) + Math.Abs(small[0] - expected[0]) > 10,
            $"unconverted ({small[0]}, {small[1]}) is already close to ({expected[0]}, {expected[1]}): the colour does not test the conversion");

        Assert.Equal(small, SourceThumbnail.InWorkingSpace(proxy, small.ToArray(), w, h, WorkingColorSpace.AdobeRgb));
    }

    private static ProxyImage Proxy(int width, int height, Func<int, int, byte[]> colour, SourceColorProfile? profile = null)
    {
        var pixels = new byte[width * height * ProxyImage.BytesPerPixel];
        for (int y = 0; y < height; y++)
            for (int x = 0; x < width; x++)
                colour(x, y).CopyTo(pixels, (y * width + x) * ProxyImage.BytesPerPixel);
        return new ProxyImage(width, height, pixels, profile ?? SourceColorProfile.AssumedSrgb, width, height);
    }
}
