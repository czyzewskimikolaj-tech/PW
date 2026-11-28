using System.Runtime.InteropServices;
using PhotoWeaving.Render.Sources;

namespace PhotoWeaving.Render.Tests.Scenes;

/// <summary>Small generated source images (never stored in the repo). Values are encoded working-space colour.</summary>
internal static class SyntheticSources
{
    /// <summary>Straight-alpha RGBA in [0, 1] per pixel.</summary>
    public delegate (double R, double G, double B, double A) Pattern(int x, int y);

    /// <summary>Smooth gradient with a coarse checker so that misplaced sampling shows; <paramref name="hue"/> varies the tint.</summary>
    public static Pattern Gradient(int width, int height, int hue) => (x, y) =>
    {
        var checker = ((x / 16 + y / 16) & 1) == 0 ? 0.08 : 0.0;
        var r = 0.15 + 0.7 * x / Math.Max(1, width - 1);
        var g = 0.15 + 0.7 * y / Math.Max(1, height - 1);
        var b = (hue % 4) * 0.25 + 0.1;
        return hue % 2 == 0 ? (r + checker, g, b, 1) : (b, r, g + checker, 1);
    };

    /// <summary>Flat opaque colour.</summary>
    public static Pattern Flat(double r, double g, double b) => (_, _) => (r, g, b, 1);

    /// <summary>
    /// <paramref name="inner"/> with alpha: fully transparent left third, a soft ramp in the middle third, a transparent
    /// disc in the right third (PNG/WebP/TIFF alpha).
    /// </summary>
    public static Pattern WithAlpha(Pattern inner, int width, int height) => (x, y) =>
    {
        var (r, g, b, _) = inner(x, y);
        double a;
        if (x < width / 3) a = 0;
        else if (x < 2 * width / 3) a = (x - width / 3 + 0.5) / (width / 3.0);
        else
        {
            double dx = x - 5 * width / 6.0, dy = y - height / 2.0, rad = Math.Min(width / 8.0, height / 4.0);
            a = dx * dx + dy * dy < rad * rad ? 0 : 1;
        }
        return (r, g, b, a);
    };

    /// <summary>Source with alpha 0 everywhere (still a valid image).</summary>
    public static Pattern Empty => (_, _) => (0, 0, 0, 0);

    public static MemorySourceImage Create(int width, int height, Pattern pattern,
        SourceSampleType type = SourceSampleType.UInt8, SourceAlphaMode alpha = SourceAlphaMode.Straight)
    {
        var bpp = SourceImages.BytesPerPixel(type);
        var bytes = new byte[width * height * bpp];
        for (var y = 0; y < height; y++)
            for (var x = 0; x < width; x++)
            {
                var (r, g, b, a) = pattern(x, y);
                (r, g, b, a) = (Math.Clamp(r, 0, 1), Math.Clamp(g, 0, 1), Math.Clamp(b, 0, 1), Math.Clamp(a, 0, 1));
                var px = bytes.AsSpan((y * width + x) * bpp, bpp);
                if (alpha == SourceAlphaMode.Premultiplied)
                    Write(px, type, Q(r, type) * Q(a, type), Q(g, type) * Q(a, type), Q(b, type) * Q(a, type), Q(a, type));
                else
                    Write(px, type, Q(r, type), Q(g, type), Q(b, type), Q(a, type));
            }
        return new MemorySourceImage(width, height, bytes, type, alpha);
    }

    /// <summary>
    /// Proxy-like copy of <paramref name="image"/> at half size per axis: 2×2 box average of premultiplied encoded values
    /// (downscaling works on premultiplied values), stored as premultiplied <paramref name="type"/>.
    /// The image size must be even.
    /// </summary>
    public static MemorySourceImage Downscale2x(ISourceImage image, SourceSampleType type = SourceSampleType.UInt8)
    {
        if (image.Width % 2 != 0 || image.Height % 2 != 0) throw new ArgumentException("Even size expected.", nameof(image));
        var bppIn = SourceImages.BytesPerPixel(image.SampleType);
        var raw = new byte[image.Width * image.Height * bppIn];
        image.ReadRegion(0, 0, image.Width, image.Height, raw, image.Width * bppIn);
        int w = image.Width / 2, h = image.Height / 2;
        var bpp = SourceImages.BytesPerPixel(type);
        var bytes = new byte[w * h * bpp];
        for (var y = 0; y < h; y++)
            for (var x = 0; x < w; x++)
            {
                double r = 0, g = 0, b = 0, a = 0;
                for (var k = 0; k < 4; k++)
                {
                    var (pr, pg, pb, pa) = ReadPremultiplied(image, raw, (2 * y + k / 2) * image.Width + 2 * x + k % 2);
                    (r, g, b, a) = (r + pr / 4, g + pg / 4, b + pb / 4, a + pa / 4);
                }
                Write(bytes.AsSpan((y * w + x) * bpp, bpp), type, r, g, b, a);
            }
        return new MemorySourceImage(w, h, bytes, type, SourceAlphaMode.Premultiplied, 2 * image.ScaleX, 2 * image.ScaleY);
    }

    private static (double R, double G, double B, double A) ReadPremultiplied(ISourceImage image, byte[] raw, int index)
    {
        var bpp = SourceImages.BytesPerPixel(image.SampleType);
        var px = raw.AsSpan(index * bpp, bpp);
        var v = new double[4];
        for (var k = 0; k < 4; k++)
            v[k] = image.SampleType switch
            {
                SourceSampleType.UInt8 => px[k] / 255.0,
                SourceSampleType.UInt16 => MemoryMarshal.Read<ushort>(px.Slice(2 * k)) / 65535.0,
                _ => MemoryMarshal.Read<float>(px.Slice(4 * k)),
            };
        return image.AlphaMode == SourceAlphaMode.Premultiplied ? (v[0], v[1], v[2], v[3]) : (v[0] * v[3], v[1] * v[3], v[2] * v[3], v[3]);
    }

    /// <summary>Value quantised to the sample type, back in [0, 1], so premultiplying the stored values is exact.</summary>
    private static double Q(double v, SourceSampleType type) => type switch
    {
        SourceSampleType.UInt8 => Math.Round(v * 255) / 255,
        SourceSampleType.UInt16 => Math.Round(v * 65535) / 65535,
        _ => (float)v,
    };

    private static void Write(Span<byte> px, SourceSampleType type, double r, double g, double b, double a)
    {
        double[] v = [r, g, b, a];
        for (var k = 0; k < 4; k++)
            switch (type)
            {
                case SourceSampleType.UInt8:
                    px[k] = (byte)Math.Round(v[k] * 255);
                    break;
                case SourceSampleType.UInt16:
                    MemoryMarshal.Write(px.Slice(2 * k), (ushort)Math.Round(v[k] * 65535));
                    break;
                default:
                    MemoryMarshal.Write(px.Slice(4 * k), (float)v[k]);
                    break;
            }
    }
}
