using NetVips;
using PhotoWeaving.Imaging.Import;
using PhotoWeaving.Imaging.Pyramid;
using PhotoWeaving.Imaging.Tests.Import;

namespace PhotoWeaving.Imaging.Tests.Pyramid;

internal static class PyramidTestSupport
{
    /// <summary>Builds the pyramid of a file into memory and opens it.</summary>
    public static (PyramidReader Reader, long PayloadBytes, SourceInfo Info) BuildInMemory(string path)
    {
        var info = SourceImporter.Inspect(path);
        using var ms = new MemoryStream();
        var written = PyramidBuilder.Build(path, info, ms, null, CancellationToken.None);
        Assert.Equal(ms.Length, written);
        return (PyramidReader.Open(new PyramidReader.MemoryPayload(ms.ToArray())), written, info);
    }

    /// <summary>Random straight pixels; alpha covers 0, max and values between.</summary>
    public static TestPixels RandomPixels(int width, int height, int channels, int bits, int seed)
    {
        var rng = new Random(seed);
        var max = bits == 16 ? 65535 : 255;
        var alphaChannel = channels is 2 or 4 ? channels - 1 : -1;
        return TestPixels.Create(width, height, channels, bits, (x, y, c) =>
        {
            if (c == alphaChannel)
                return ((x + y) % 7) switch { 0 => 0, 1 => max, _ => rng.Next(max + 1) };
            // Smooth gradient plus noise: realistic for the delta filter, not trivially compressible.
            return Math.Clamp((x * 3 + y * 5 + c * 40) % (max + 1) + rng.Next(-max / 16, max / 16), 0, max);
        });
    }

    /// <summary>Samples of an image (stored orientation unless already rotated) as ints.</summary>
    public static int[] Samples(Image image)
    {
        if (image.Format == Enums.BandFormat.Ushort) return Array.ConvertAll(image.WriteToMemory<ushort>(), v => (int)v);
        return Array.ConvertAll(image.WriteToMemory<byte>(), v => (int)v);
    }

    public static int[] Samples(byte[] data, int bytesPerSample)
    {
        if (bytesPerSample == 1) return Array.ConvertAll(data, v => (int)v);
        var result = new int[data.Length / 2];
        for (var i = 0; i < result.Length; i++) result[i] = data[2 * i] | data[2 * i + 1] << 8;
        return result;
    }

    /// <summary>
    /// Expected level k in stored orientation: mean of the premultiplied level-0 pixels in each 2^k block (fewer at the
    /// right and bottom edges), in double precision.
    /// </summary>
    public static double[] ExpectedLevel(int[] level0, int width, int height, int channels, int bits, int k, out int lw, out int lh)
    {
        var max = bits == 16 ? 65535.0 : 255.0;
        var hasAlpha = channels is 2 or 4;
        var colour = hasAlpha ? channels - 1 : channels;
        var block = 1 << k;
        lw = (width + block - 1) / block;
        lh = (height + block - 1) / block;
        var result = new double[lw * lh * channels];
        for (var by = 0; by < lh; by++)
        for (var bx = 0; bx < lw; bx++)
        {
            var sums = new double[channels];
            var n = 0;
            for (var y = by * block; y < Math.Min(height, (by + 1) * block); y++)
            for (var x = bx * block; x < Math.Min(width, (bx + 1) * block); x++)
            {
                var i = (y * width + x) * channels;
                var a = hasAlpha ? level0[i + colour] : max;
                for (var c = 0; c < colour; c++) sums[c] += level0[i + c] * a / max;
                if (hasAlpha) sums[colour] += a;
                n++;
            }
            for (var c = 0; c < channels; c++) result[(by * lw + bx) * channels + c] = sums[c] / n;
        }
        return result;
    }

    public static Image ToImage(int[] samples, int width, int height, int channels, int bits)
    {
        if (bits == 16)
            return Image.NewFromMemory(Array.ConvertAll(samples, v => (ushort)v), width, height, channels, Enums.BandFormat.Ushort);
        return Image.NewFromMemory(Array.ConvertAll(samples, v => (byte)v), width, height, channels, Enums.BandFormat.Uchar);
    }

    /// <summary>Applies EXIF orientation with libvips (independent of the reader's own mapping).</summary>
    public static (int[] Samples, int Width, int Height) Autorot(int[] samples, int width, int height, int channels, int bits,
        int orientation)
    {
        using var image = ToImage(samples, width, height, channels, bits);
        using var tagged = image.Mutate(m => m.Set(GValue.GIntType, "orientation", orientation));
        using var rotated = tagged.Autorot();
        return (Samples(rotated), rotated.Width, rotated.Height);
    }

    public static int[] Crop(int[] samples, int width, int channels, int x, int y, int w, int h)
    {
        var result = new int[w * h * channels];
        for (var r = 0; r < h; r++)
            Array.Copy(samples, ((y + r) * width + x) * channels, result, r * w * channels, w * channels);
        return result;
    }
}
