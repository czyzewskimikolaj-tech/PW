using PhotoWeaving.Imaging.Import;

namespace PhotoWeaving.Imaging.Tests.Import;

/// <summary>Lossless proxy serialisation for the cache and detection of damaged data.</summary>
public class ProxyImageTests
{
    private static ProxyImage Sample(SourceColorProfile profile)
    {
        var pixels = new byte[37 * 23 * 4];
        new Random(7).NextBytes(pixels);
        for (var i = 0; i < pixels.Length; i += 4)
        {
            pixels[i] = Math.Min(pixels[i], pixels[i + 3]);
            pixels[i + 1] = Math.Min(pixels[i + 1], pixels[i + 3]);
            pixels[i + 2] = Math.Min(pixels[i + 2], pixels[i + 3]);
        }
        return new ProxyImage(37, 23, pixels, profile, 3700, 2300);
    }

    [Fact]
    public void Round_trip_is_lossless()
    {
        foreach (var profile in new[] { SourceColorProfile.AssumedSrgb, SourceColorProfile.Embedded(TestImages.P3Profile()) })
        {
            var proxy = Sample(profile);
            var bytes = proxy.ToBytes();
            Assert.Equal(proxy.SerializedLength, bytes.Length);
            var back = ProxyImage.FromBytes(bytes);
            Assert.Equal((proxy.Width, proxy.Height), (back.Width, back.Height));
            Assert.Equal((proxy.SourceWidthPx, proxy.SourceHeightPx), (back.SourceWidthPx, back.SourceHeightPx));
            Assert.Equal(proxy.PixelFormat, back.PixelFormat);
            Assert.Equal(proxy.Profile, back.Profile);
            Assert.Equal(proxy.Profile.IsEmbedded, back.Profile.IsEmbedded);
            Assert.True(proxy.Pixels.Span.SequenceEqual(back.Pixels.Span));
        }
    }

    [Fact]
    public void Imported_proxy_round_trips()
    {
        using var dir = new TempDir();
        var path = TestImages.WriteNoise(dir, "n", 3000, 1000, SourceFormat.Png);
        var proxy = SourceImporter.Import(path).Proxy;
        var back = ProxyImage.FromBytes(proxy.ToBytes());
        Assert.True(proxy.Pixels.Span.SequenceEqual(back.Pixels.Span));
    }

    [Fact]
    public void Damaged_or_truncated_data_is_rejected()
    {
        var bytes = Sample(SourceColorProfile.Embedded(TestImages.P3Profile())).ToBytes();
        Assert.Throws<InvalidDataException>(() => ProxyImage.FromBytes([]));
        Assert.Throws<InvalidDataException>(() => ProxyImage.FromBytes(bytes.AsSpan(0, bytes.Length / 2)));
        Assert.Throws<InvalidDataException>(() => ProxyImage.FromBytes(bytes.AsSpan(0, bytes.Length - 1)));
        Assert.Throws<InvalidDataException>(() => ProxyImage.FromBytes([.. bytes, 0]));
        foreach (var offset in new[] { 0, 9, 20, 44, 100, bytes.Length / 2, bytes.Length - 1 })
        {
            var copy = (byte[])bytes.Clone();
            copy[offset] ^= 0x10;
            Assert.Throws<InvalidDataException>(() => ProxyImage.FromBytes(copy));
        }
    }

    [Fact]
    public void Constructor_validates_buffer()
    {
        Assert.Throws<ArgumentException>(() => new ProxyImage(2, 2, new byte[15], SourceColorProfile.AssumedSrgb, 2, 2));
        Assert.Throws<ArgumentOutOfRangeException>(() => new ProxyImage(4, 2, new byte[32], SourceColorProfile.AssumedSrgb, 2, 2));
        Assert.Throws<ArgumentException>(() => SourceColorProfile.Embedded([]));
    }
}
