using System.Buffers.Binary;
using NetVips;
using PhotoWeaving.Imaging.Import;

namespace PhotoWeaving.Imaging.Tests.Import;

/// <summary>Damaged and unsupported inputs end in a typed <see cref="ImportException"/> (short stability set).</summary>
public class ImportErrorTests
{
    private static void AssertCode(ImportErrorCode code, string path, bool inspectToo = true)
    {
        var e = Assert.Throws<ImportException>(() => SourceImporter.Import(path));
        Assert.Equal(code, e.Code);
        Assert.Equal(Path.GetFullPath(path), e.Path);
        Assert.False(string.IsNullOrWhiteSpace(e.Message));
        if (inspectToo) Assert.Equal(code, Assert.Throws<ImportException>(() => SourceImporter.Inspect(path)).Code);
    }

    [Fact]
    public void Empty_file_is_corrupt()
    {
        using var dir = new TempDir();
        var path = dir.File("empty.jpg");
        File.WriteAllBytes(path, []);
        AssertCode(ImportErrorCode.Corrupt, path);
    }

    [Fact]
    public void Garbage_is_unsupported()
    {
        using var dir = new TempDir();
        var bytes = new byte[4096];
        new Random(3).NextBytes(bytes);
        bytes[0] = 0x00;
        var path = dir.File("garbage.png");
        File.WriteAllBytes(path, bytes);
        AssertCode(ImportErrorCode.UnsupportedFormat, path);
    }

    [Theory]
    [InlineData("text.jpg", "hello, this is not an image")]
    [InlineData("anim.webp", "GIF89a\u0001\u0000\u0001\u0000\u0000\u0000\u0000;")]
    [InlineData("bitmap.tif", "BM\u0000\u0000\u0000\u0000\u0000\u0000\u0000\u0000\u0000\u0000\u0000\u0000")]
    public void Wrong_content_for_the_extension_is_unsupported(string name, string content)
    {
        using var dir = new TempDir();
        var path = dir.File(name);
        File.WriteAllText(path, content);
        AssertCode(ImportErrorCode.UnsupportedFormat, path);
    }

    [Theory]
    [InlineData(SourceFormat.Jpeg)]
    [InlineData(SourceFormat.Png)]
    [InlineData(SourceFormat.WebP)]
    [InlineData(SourceFormat.Tiff)]
    public void File_truncated_in_half_is_corrupt(SourceFormat format)
    {
        using var dir = new TempDir();
        var full = TestImages.WriteNoise(dir, "whole", 1200, 900, format);
        var bytes = File.ReadAllBytes(full);
        var path = dir.File("half" + TestImages.Extension(format));
        File.WriteAllBytes(path, bytes[..(bytes.Length / 2)]);
        AssertCode(ImportErrorCode.Corrupt, path, inspectToo: false);
    }

    [Theory]
    [InlineData(SourceFormat.Jpeg)]
    [InlineData(SourceFormat.Png)]
    public void Truncation_near_the_end_is_detected_not_decoded_grey(SourceFormat format)
    {
        using var dir = new TempDir();
        var full = TestImages.WriteNoise(dir, "whole", 1200, 900, format);
        var bytes = File.ReadAllBytes(full);
        var path = dir.File("cut" + TestImages.Extension(format));
        File.WriteAllBytes(path, bytes[..(bytes.Length * 9 / 10)]);
        Assert.NotNull(SourceImporter.Inspect(path));
        AssertCode(ImportErrorCode.Corrupt, path, inspectToo: false);
    }

    [Theory]
    [InlineData(new byte[] { 0xFF, 0xD8, 0xFF })]
    [InlineData(new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A })]
    [InlineData(new byte[] { (byte)'R', (byte)'I', (byte)'F', (byte)'F', 0, 0, 0, 0, (byte)'W', (byte)'E', (byte)'B', (byte)'P' })]
    [InlineData(new byte[] { (byte)'I', (byte)'I', 42, 0 })]
    public void Valid_signature_followed_by_garbage_is_corrupt(byte[] signature)
    {
        using var dir = new TempDir();
        var tail = new byte[2048];
        new Random(5).NextBytes(tail);
        var path = dir.File("sig.bin");
        File.WriteAllBytes(path, [.. signature, .. tail]);
        AssertCode(ImportErrorCode.Corrupt, path);
    }

    [Fact]
    public void Jpeg_header_above_150_mpx_is_too_large()
    {
        using var dir = new TempDir();
        var bytes = File.ReadAllBytes(TestImages.WriteNoise(dir, "small", 64, 48, SourceFormat.Jpeg));
        // SOF0/SOF2 segment: FF C0|C2, length (2), precision (1), height (2), width (2).
        var sof = Enumerable.Range(2, bytes.Length - 10).First(i => bytes[i] == 0xFF && bytes[i + 1] is 0xC0 or 0xC2);
        BinaryPrimitives.WriteUInt16BigEndian(bytes.AsSpan(sof + 5), 12_000);
        BinaryPrimitives.WriteUInt16BigEndian(bytes.AsSpan(sof + 7), 13_000);
        var path = dir.File("huge.jpg");
        File.WriteAllBytes(path, bytes);
        AssertCode(ImportErrorCode.TooLarge, path);
    }

    [Fact]
    public void Png_header_above_150_mpx_is_too_large()
    {
        using var dir = new TempDir();
        var bytes = File.ReadAllBytes(TestImages.WriteNoise(dir, "small", 64, 48, SourceFormat.Png));
        // IHDR data starts at 16: width (4), height (4); its CRC covers type + data at 12..29, stored at 29.
        BinaryPrimitives.WriteUInt32BigEndian(bytes.AsSpan(16), 15_000);
        BinaryPrimitives.WriteUInt32BigEndian(bytes.AsSpan(20), 10_001);
        BinaryPrimitives.WriteUInt32BigEndian(bytes.AsSpan(29), Crc32(bytes.AsSpan(12, 17)));
        var path = dir.File("huge.png");
        File.WriteAllBytes(path, bytes);
        AssertCode(ImportErrorCode.TooLarge, path);
    }

    [Theory]
    [InlineData(SourceFormat.Jpeg)]
    [InlineData(SourceFormat.Tiff)]
    public void Cmyk_is_rejected(SourceFormat format)
    {
        using var dir = new TempDir();
        var path = dir.File("cmyk" + TestImages.Extension(format));
        using (var image = (Image.Black(64, 48, bands: 4) + new double[] { 10, 80, 160, 30 }).Cast(Enums.BandFormat.Uchar))
        using (var cmyk = image.Copy(interpretation: Enums.Interpretation.Cmyk))
            cmyk.WriteToFile(path);
        AssertCode(ImportErrorCode.Cmyk, path);
    }

    [Fact]
    public void Float_tiff_is_unsupported()
    {
        using var dir = new TempDir();
        var path = dir.File("float.tif");
        using (var image = (Image.Black(32, 32, bands: 3) + 0.5).Cast(Enums.BandFormat.Float))
        using (var tagged = image.Copy(interpretation: Enums.Interpretation.Scrgb))
            tagged.Tiffsave(path);
        AssertCode(ImportErrorCode.UnsupportedFormat, path);
    }

    [Fact]
    public void Missing_file_and_directory_are_inaccessible()
    {
        using var dir = new TempDir();
        AssertCode(ImportErrorCode.Inaccessible, dir.File("missing.jpg"));
        AssertCode(ImportErrorCode.Inaccessible, Path.Combine(dir.Path, "no-such-dir", "a.png"));
        AssertCode(ImportErrorCode.Inaccessible, dir.Path);
    }

    private static uint Crc32(ReadOnlySpan<byte> data)
    {
        var crc = 0xFFFFFFFFu;
        foreach (var b in data)
        {
            crc ^= b;
            for (var k = 0; k < 8; k++) crc = (crc & 1) != 0 ? (crc >> 1) ^ 0xEDB88320u : crc >> 1;
        }
        return ~crc;
    }
}
