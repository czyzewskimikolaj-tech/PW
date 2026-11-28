using NetVips;
using PhotoWeaving.Imaging.Import;
using PhotoWeaving.Imaging.Pyramid;
using PhotoWeaving.Imaging.Tests.Import;
using static PhotoWeaving.Imaging.Tests.Pyramid.PyramidTestSupport;

namespace PhotoWeaving.Imaging.Tests.Pyramid;

/// <summary>Level 0 is a lossless full-depth copy, higher levels premultiplied box means.</summary>
public class PyramidContentTests
{
    // 5121 × 301: odd sizes (partial blocks and tiles); level 1 is 2561 px wide (> proxy), so the pyramid has 2 levels.
    private const int W = 5121;
    private const int H = 301;

    [Theory]
    [InlineData(SourceFormat.Png, 8, 3, 1)]
    [InlineData(SourceFormat.Png, 8, 4, 1)]
    [InlineData(SourceFormat.Png, 16, 3, 1)]
    [InlineData(SourceFormat.Png, 16, 4, 6)]
    [InlineData(SourceFormat.Tiff, 16, 4, 1)]
    [InlineData(SourceFormat.Tiff, 8, 4, 8)]
    [InlineData(SourceFormat.Tiff, 16, 3, 5)]
    [InlineData(SourceFormat.Png, 8, 2, 3)]
    [InlineData(SourceFormat.Tiff, 16, 1, 7)]
    public void Level_0_equals_decoded_source_bit_for_bit(SourceFormat format, int bits, int channels, int orientation)
    {
        using var dir = new TempDir();
        var (w, h) = (1100, 530);
        var pixels = RandomPixels(w, h, channels, bits, seed: bits * 10 + channels);
        var path = TestImages.Write(dir, "src", pixels, format, orientation: orientation == 1 ? null : orientation);

        var (reader, _, info) = BuildInMemory(path);
        using var _ = reader;
        Assert.Single(reader.Info.Levels);
        Assert.Equal((info.WidthPx, info.HeightPx), (reader.Info.WidthPx, reader.Info.HeightPx));
        Assert.Equal((bits, channels, channels is 2 or 4), (reader.Info.BitsPerChannel, reader.Info.Channels, reader.Info.HasAlpha));
        Assert.False(reader.Info.Levels[0].IsPremultiplied);

        // Reference: what libvips decodes, oriented by libvips' own autorot.
        using var decoded = Image.NewFromFile(path);
        using var rotated = decoded.Autorot();
        var expected = Samples(rotated);
        var actual = Samples(reader.ReadRegion(0, 0, 0, reader.Info.WidthPx, reader.Info.HeightPx), bits / 8);
        Assert.Equal((rotated.Width, rotated.Height), (reader.Info.WidthPx, reader.Info.HeightPx));
        Assert.Equal(expected, actual);
        Assert.Equal(pixels.Data.Length, actual.Length);
    }

    [Theory]
    [InlineData(8, 4, 1)]
    [InlineData(16, 4, 1)]
    [InlineData(16, 3, 1)]
    [InlineData(8, 2, 1)]
    [InlineData(16, 4, 6)]
    [InlineData(8, 4, 7)]
    public void Higher_levels_are_premultiplied_block_means(int bits, int channels, int orientation)
    {
        using var dir = new TempDir();
        var pixels = RandomPixels(W, H, channels, bits, seed: 7 + bits + channels);
        var path = TestImages.Write(dir, "src", pixels, SourceFormat.Png, orientation: orientation == 1 ? null : orientation);

        var (reader, _, _) = BuildInMemory(path);
        using var _ = reader;
        Assert.Equal(2, reader.Info.Levels.Count);
        var level = reader.Info.Levels[1];
        Assert.Equal(channels is 2 or 4, level.IsPremultiplied);

        var exact = ExpectedLevel(pixels.Data, W, H, channels, bits, 1, out var lw, out var lh);
        var rounded = Array.ConvertAll(exact, v => (int)Math.Round(v));
        var (expected, ew, eh) = Autorot(rounded, lw, lh, channels, bits, orientation);
        Assert.Equal((ew, eh), (level.Width, level.Height));

        var actual = Samples(reader.ReadRegion(1, 0, 0, level.Width, level.Height), bits / 8);
        Assert.Equal(expected.Length, actual.Length);
        var worst = 0;
        for (var i = 0; i < actual.Length; i++) worst = Math.Max(worst, Math.Abs(actual[i] - expected[i]));
        Assert.True(worst <= 1, $"level 1 differs from the premultiplied reference by {worst}");
        if (channels is 2 or 4)
        {
            var colour = channels - 1;
            for (var i = 0; i < actual.Length; i += channels)
                for (var c = 0; c < colour; c++)
                    Assert.True(actual[i + c] <= actual[i + colour], "premultiplied colour exceeds alpha");
        }
    }

    [Fact]
    public void Icc_profile_is_kept_byte_for_byte()
    {
        using var dir = new TempDir();
        var icc = TestImages.P3Profile();
        var path = TestImages.Write(dir, "p3", RandomPixels(700, 400, 4, 16, 3), SourceFormat.Png, icc: icc);
        var (reader, _, _) = BuildInMemory(path);
        using var _ = reader;
        Assert.True(reader.Info.Profile.IsEmbedded);
        Assert.Equal(icc, reader.Info.Profile.IccBytes.ToArray());

        var plain = TestImages.Write(dir, "plain", RandomPixels(300, 200, 3, 8, 4), SourceFormat.Tiff);
        var (noProfile, _, _) = BuildInMemory(plain);
        using var __ = noProfile;
        Assert.False(noProfile.Info.Profile.IsEmbedded);
    }

    [Theory]
    [InlineData(1, 0)]
    [InlineData(1, 1)]
    [InlineData(8, 0)]
    [InlineData(8, 1)]
    [InlineData(5, 1)]
    public void Region_across_tile_boundaries_equals_crop_of_whole_image(int orientation, int levelIndex)
    {
        using var dir = new TempDir();
        const int channels = 4, bits = 16;
        var pixels = RandomPixels(W, H, channels, bits, seed: 99);
        var path = TestImages.Write(dir, "src", pixels, SourceFormat.Tiff, orientation: orientation == 1 ? null : orientation);
        var (reader, _, _) = BuildInMemory(path);
        using var _ = reader;

        int[] whole;
        int ww, wh;
        if (levelIndex == 0)
        {
            (whole, ww, wh) = Autorot(pixels.Data, W, H, channels, bits, orientation);
        }
        else
        {
            var exact = ExpectedLevel(pixels.Data, W, H, channels, bits, 1, out var lw, out var lh);
            (whole, ww, wh) = Autorot(Array.ConvertAll(exact, v => (int)Math.Round(v)), lw, lh, channels, bits, orientation);
        }
        var level = reader.Info.Levels[levelIndex];
        Assert.Equal((ww, wh), (level.Width, level.Height));

        var rng = new Random(5);
        (int, int, int, int) R(int x, int y, int w, int h)
        {
            x = Math.Min(x, level.Width - 1);
            y = Math.Min(y, level.Height - 1);
            return (x, y, Math.Min(w, level.Width - x), Math.Min(h, level.Height - y));
        }
        var rects = new List<(int X, int Y, int W, int H)>
        {
            R(250, 140, 20, 20), R(255, 0, 2, 1), R(0, 255, 1, 2), R(0, 0, level.Width, level.Height),
            R(level.Width - 1, level.Height - 1, 1, 1), R(100, 10, 700, 600), R(130, 250, 300, 300),
        };
        for (var i = 0; i < 20; i++)
        {
            var x = rng.Next(level.Width - 1);
            var y = rng.Next(level.Height - 1);
            rects.Add((x, y, 1 + rng.Next(Math.Min(600, level.Width - x)), 1 + rng.Next(Math.Min(600, level.Height - y))));
        }
        foreach (var (x, y, w, h) in rects)
        {
            var expected = Crop(whole, ww, channels, x, y, w, h);
            var actual = Samples(reader.ReadRegion(levelIndex, x, y, w, h), bits / 8);
            var worst = 0;
            for (var i = 0; i < actual.Length; i++) worst = Math.Max(worst, Math.Abs(actual[i] - expected[i]));
            Assert.True(levelIndex == 0 ? worst == 0 : worst <= 1, $"rect {x},{y} {w}x{h}: difference {worst}");
        }

        // Strided destination: the rectangle lands at its place inside a larger buffer, the rest untouched.
        var bpp = reader.Info.BytesPerPixel;
        var (rw, rh) = (Math.Min(200, level.Width), Math.Min(50, level.Height - 3));
        var stride = (rw + 100) * bpp;
        var buffer = new byte[stride * rh];
        Array.Fill(buffer, (byte)0xAB);
        reader.ReadRegion(levelIndex, 0, 3, rw, rh, buffer, stride);
        var packed = reader.ReadRegion(levelIndex, 0, 3, rw, rh);
        for (var r = 0; r < rh; r++)
        {
            Assert.Equal(packed.AsSpan(r * rw * bpp, rw * bpp).ToArray(), buffer.AsSpan(r * stride, rw * bpp).ToArray());
            Assert.All(buffer.AsSpan(r * stride + rw * bpp, 100 * bpp).ToArray(), b => Assert.Equal(0xAB, b));
        }
    }

    [Fact]
    public void Tile_grid_covers_the_level_and_parallel_reads_agree()
    {
        using var dir = new TempDir();
        var pixels = RandomPixels(W, H, 3, 8, seed: 12);
        var path = TestImages.Write(dir, "src", pixels, SourceFormat.Png);
        var (reader, _, _) = BuildInMemory(path);
        using var _ = reader;
        var whole = reader.ReadRegion(0, 0, 0, W, H);
        var bpp = reader.Info.BytesPerPixel;
        var tiles = PyramidFormat.TilesAcross(W) * PyramidFormat.TilesAcross(H);
        var failures = 0;
        Parallel.For(0, tiles * 4, new ParallelOptions { MaxDegreeOfParallelism = 8 }, i =>
        {
            var t = i % tiles;
            var (col, row) = (t % PyramidFormat.TilesAcross(W), t / PyramidFormat.TilesAcross(W));
            var (data, x, y, w, h) = reader.ReadTile(0, col, row);
            for (var r = 0; r < h; r++)
                if (!data.AsSpan(r * w * bpp, w * bpp).SequenceEqual(whole.AsSpan(((y + r) * W + x) * bpp, w * bpp)))
                    Interlocked.Increment(ref failures);
        });
        Assert.Equal(0, failures);
    }

    [Theory]
    [InlineData(14_142, 10_607, 3)]
    [InlineData(12_000, 9_000, 3)]
    [InlineData(5_121, 301, 2)]
    [InlineData(5_120, 5_120, 1)]
    [InlineData(2_000, 1_000, 1)]
    public void Levels_go_down_to_the_proxy_size(int w, int h, int count)
    {
        Assert.Equal(count, PyramidFormat.LevelCount(w, h));
        var sizes = PyramidFormat.StoredLevelSizes(w, h, count);
        Assert.True(sizes.Skip(1).All(s => Math.Max(s.Width, s.Height) > SourceImporter.ProxyLongSidePx));
        var (lw, lh) = sizes[^1];
        Assert.True(Math.Max((lw + 1) / 2, (lh + 1) / 2) <= SourceImporter.ProxyLongSidePx);
    }

    [Theory]
    [InlineData(SourceFormat.Png, 16, 4)]
    [InlineData(SourceFormat.Tiff, 8, 3)]
    public void Estimate_is_an_upper_bound_of_the_payload(SourceFormat format, int bits, int channels)
    {
        using var dir = new TempDir();
        var smooth = TestImages.Write(dir, "smooth", TestPixels.Create(W, H, channels, bits, (x, y, c) => (x + y + c) % 200),
            format);
        var noisy = TestImages.Write(dir, "noisy", RandomPixels(W, H, channels, bits, 8), format);
        foreach (var path in new[] { smooth, noisy })
        {
            var (reader, payload, info) = BuildInMemory(path);
            reader.Dispose();
            var estimate = PyramidCache.EstimatePayloadBytes(info);
            Assert.True(payload <= estimate, $"payload {payload} > estimate {estimate}");
            Assert.True(payload > 0);
        }
    }
}
