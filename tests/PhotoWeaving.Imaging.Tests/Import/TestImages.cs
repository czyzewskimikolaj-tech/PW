using NetVips;
using PhotoWeaving.Imaging.Import;

namespace PhotoWeaving.Imaging.Tests.Import;

/// <summary>Temporary directory for one test; deleted on dispose.</summary>
internal sealed class TempDir : IDisposable
{
    public TempDir(string? name = null)
    {
        Path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "pw-import-tests", Guid.NewGuid().ToString("N"),
            name ?? "src");
        Directory.CreateDirectory(Path);
    }

    public string Path { get; }

    public string File(string name) => System.IO.Path.Combine(Path, name);

    public void Dispose()
    {
        try { Directory.Delete(System.IO.Path.GetDirectoryName(Path)!, recursive: true); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}

/// <summary>Straight (non-premultiplied) test pixels, channel values at the given depth.</summary>
internal sealed class TestPixels
{
    public TestPixels(int width, int height, int channels, int bits)
    {
        Width = width;
        Height = height;
        Channels = channels;
        Bits = bits;
        Data = new int[width * height * channels];
    }

    public int Width { get; }
    public int Height { get; }
    /// <summary>1 gray, 2 gray + alpha, 3 RGB, 4 RGBA.</summary>
    public int Channels { get; }
    public int Bits { get; }
    public int Max => Bits == 16 ? 65535 : 255;
    public bool HasAlpha => Channels is 2 or 4;
    public bool IsGray => Channels <= 2;
    public int[] Data { get; }

    public int this[int x, int y, int c]
    {
        get => Data[(y * Width + x) * Channels + c];
        set => Data[(y * Width + x) * Channels + c] = value;
    }

    public static TestPixels Create(int width, int height, int channels, int bits, Func<int, int, int, int> value)
    {
        var p = new TestPixels(width, height, channels, bits);
        for (var y = 0; y < height; y++)
        for (var x = 0; x < width; x++)
        for (var c = 0; c < channels; c++)
            p[x, y, c] = value(x, y, c);
        return p;
    }

    /// <summary>Expected proxy pixel without resampling: RGBA, colour premultiplied, 8 bit.</summary>
    public (int R, int G, int B, int A) ExpectedPremultiplied8(int x, int y)
    {
        var colours = IsGray ? 1 : 3;
        var a = HasAlpha ? this[x, y, colours] : Max;
        var scale = Bits == 16 ? 257.0 : 1.0;
        int P(int c) => (int)Math.Round(this[x, y, c] * (double)a / Max / scale, MidpointRounding.ToEven);
        var alpha = (int)Math.Round(a / scale, MidpointRounding.ToEven);
        return IsGray ? (P(0), P(0), P(0), alpha) : (P(0), P(1), P(2), alpha);
    }

    /// <summary>Pixels as libvips decodes the file (reference for lossy formats).</summary>
    public static TestPixels Decode(string path)
    {
        using var image = Image.NewFromFile(path);
        var bits = image.Format == Enums.BandFormat.Ushort ? 16 : 8;
        var p = new TestPixels(image.Width, image.Height, image.Bands, bits);
        if (bits == 16)
        {
            var data = image.WriteToMemory<ushort>();
            for (var i = 0; i < data.Length; i++) p.Data[i] = data[i];
        }
        else
        {
            var data = image.WriteToMemory<byte>();
            for (var i = 0; i < data.Length; i++) p.Data[i] = data[i];
        }
        return p;
    }

    public Image ToImage()
    {
        Image raw;
        if (Bits == 16)
        {
            var data = Array.ConvertAll(Data, v => (ushort)v);
            raw = Image.NewFromMemory(data, Width, Height, Channels, Enums.BandFormat.Ushort);
        }
        else
        {
            var data = Array.ConvertAll(Data, v => (byte)v);
            raw = Image.NewFromMemory(data, Width, Height, Channels, Enums.BandFormat.Uchar);
        }
        using (raw)
        {
            var interpretation = (IsGray, Bits) switch
            {
                (true, 16) => Enums.Interpretation.Grey16,
                (true, _) => Enums.Interpretation.Bw,
                (false, 16) => Enums.Interpretation.Rgb16,
                _ => Enums.Interpretation.Srgb,
            };
            return raw.Copy(interpretation: interpretation);
        }
    }
}

internal static class TestImages
{
    public static string Extension(SourceFormat format) => format switch
    {
        SourceFormat.Jpeg => ".jpg",
        SourceFormat.Png => ".png",
        SourceFormat.WebP => ".webp",
        SourceFormat.Tiff => ".tif",
        _ => throw new ArgumentOutOfRangeException(nameof(format)),
    };

    /// <summary>Saves losslessly where the format allows (PNG, WebP lossless, TIFF); JPEG at quality 95.</summary>
    public static void Save(Image image, string path, SourceFormat format, byte[]? icc = null, int? orientation = null)
    {
        using var tagged = image.Mutate(m =>
        {
            if (icc is not null) m.Set(GValue.BlobType, "icc-profile-data", icc);
            if (orientation is not null) m.Set(GValue.GIntType, "orientation", orientation.Value);
        });
        switch (format)
        {
            case SourceFormat.Jpeg: tagged.Jpegsave(path, q: 95); break;
            case SourceFormat.Png: tagged.Pngsave(path, compression: 1); break;
            case SourceFormat.WebP: tagged.Webpsave(path, lossless: true); break;
            case SourceFormat.Tiff: tagged.Tiffsave(path); break;
            default: throw new ArgumentOutOfRangeException(nameof(format));
        }
    }

    public static string Write(TempDir dir, string name, TestPixels pixels, SourceFormat format, byte[]? icc = null,
        int? orientation = null)
    {
        var path = dir.File(name + Extension(format));
        using var image = pixels.ToImage();
        Save(image, path, format, icc, orientation);
        return path;
    }

    /// <summary>Noisy RGB image of the given size, saved in the format (content that does not compress to nothing).</summary>
    public static string WriteNoise(TempDir dir, string name, int width, int height, SourceFormat format)
    {
        var path = dir.File(name + Extension(format));
        using var noise = Image.Gaussnoise(width, height, sigma: 40, mean: 128);
        using var x = Image.Xyz(width, height);
        using var gx = x[0] * (255.0 / width);
        using var gy = x[1] * (255.0 / height);
        using var rgb = gx.Bandjoin(gy, noise);
        using var u8 = rgb.Cast(Enums.BandFormat.Uchar);
        using var srgb = u8.Copy(interpretation: Enums.Interpretation.Srgb);
        Save(srgb, path, format);
        return path;
    }

    /// <summary>ICC bytes of a real profile (libvips' built-in Display P3), distinct from sRGB.</summary>
    public static byte[] P3Profile()
    {
        using var image = (Image.Black(4, 4, bands: 3) + 100).Cast(Enums.BandFormat.Uchar);
        using var p3 = image.IccTransform("p3", inputProfile: "srgb");
        return (byte[])p3.Get("icc-profile-data");
    }

    public static (int R, int G, int B, int A) ProxyPixel(ProxyImage proxy, int x, int y)
    {
        var span = proxy.Pixels.Span;
        var i = (y * proxy.Width + x) * 4;
        return (span[i], span[i + 1], span[i + 2], span[i + 3]);
    }
}
