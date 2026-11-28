using NetVips;

namespace PhotoWeaving.Imaging.Tests.Export;

/// <summary>Per-test temporary directory, deleted on dispose.</summary>
internal sealed class TempDir : IDisposable
{
    public TempDir()
    {
        Path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "pw-export-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path);
    }

    public string Path { get; }

    public string File(string name) => System.IO.Path.Combine(Path, name);

    public string[] Entries() => Directory.GetFileSystemEntries(Path).Select(System.IO.Path.GetFileName).ToArray()!;

    public void Dispose()
    {
        try
        {
            Directory.Delete(Path, recursive: true);
        }
        catch (IOException)
        {
        }
    }
}

/// <summary>Decoded file pixels as int samples (8 or 16 bit), interleaved.</summary>
internal sealed record Decoded(int Width, int Height, int Bands, int Bits, int[] Samples, byte[]? Icc)
{
    public static Decoded Load(string path)
    {
        using var image = Image.NewFromFile(path, access: Enums.Access.Random);
        int bits = image.Format == Enums.BandFormat.Ushort ? 16 : 8;
        Assert.True(image.Format is Enums.BandFormat.Uchar or Enums.BandFormat.Ushort, $"unexpected format {image.Format}");
        int[] samples = bits == 16
            ? Array.ConvertAll(image.WriteToMemory<ushort>(), v => (int)v)
            : Array.ConvertAll(image.WriteToMemory<byte>(), v => (int)v);
        byte[]? icc = image.Contains("icc-profile-data") ? (byte[])image.Get("icc-profile-data") : null;
        return new Decoded(image.Width, image.Height, image.Bands, bits, samples, icc);
    }

    public int At(int x, int y, int c) => Samples[(y * Width + x) * Bands + c];
}

internal static class Metrics
{
    /// <summary>PSNR in dB of two equally long sample arrays with the given peak value.</summary>
    public static double Psnr(IReadOnlyList<double> a, IReadOnlyList<double> b, double peak)
    {
        Assert.Equal(a.Count, b.Count);
        double se = 0;
        for (int i = 0; i < a.Count; i++)
        {
            double d = a[i] - b[i];
            se += d * d;
        }

        double mse = se / a.Count;
        return mse == 0 ? double.PositiveInfinity : 10 * Math.Log10(peak * peak / mse);
    }
}
