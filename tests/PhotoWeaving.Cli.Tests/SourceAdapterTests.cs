using System.Runtime.InteropServices;
using NetVips;
using PhotoWeaving.Cli.Export;
using PhotoWeaving.Cli.Sources;
using PhotoWeaving.Core.Geometry;
using PhotoWeaving.Core.Model;
using PhotoWeaving.Imaging.Color;
using PhotoWeaving.Imaging.Export;
using PhotoWeaving.Imaging.Import;
using PhotoWeaving.Imaging.Sources;
using PhotoWeaving.Render.Reference;
using PhotoWeaving.Render.Sources;
using Xunit.Abstractions;

namespace PhotoWeaving.Cli.Tests;

/// <summary>Source adapter (pyramid level 0 → working space) and the tile renderer behind <see cref="ITileSource"/>.</summary>
public sealed class SourceAdapterTests(ITestOutputHelper output)
{
    private static ushort[] Samples16(int n, int seed)
    {
        var rnd = new Random(seed);
        var s = new ushort[n * 4];
        for (var i = 0; i < s.Length; i++) s[i] = (ushort)rnd.Next(65536);
        return s;
    }

    [Theory]
    [InlineData("p3", WorkingColorSpace.Srgb)]
    [InlineData("p3", WorkingColorSpace.AdobeRgb)]
    [InlineData(null, WorkingColorSpace.AdobeRgb)]
    public void Matrix_shaper_matches_lcms(string? profileName, WorkingColorSpace working)
    {
        var profile = profileName is null ? SourceColorProfile.AssumedSrgb : SourceColorProfile.Embedded(Image.ProfileLoad(profileName).ToArray());
        var exact = SourceColorTransform.Create(profile, false, working);
        var lcms = SourceColorTransform.Create(profile, false, working, forceLcms: true);
        const int w = 256, h = 64;
        var input = Samples16(w * h, 7);
        if (profileName is not null)
        {
            // Colours inside sRGB (0.1–0.9), expressed in the source profile by lcms: no clipping on either side.
            for (var i = 0; i < input.Length; i++) input[i] = i % 4 == 3 ? input[i] : (ushort)(6554 + input[i] * 0.8);
            var rgb = Enumerable.Range(0, w * h * 3).Select(i => input[i / 3 * 4 + i % 3]).ToArray();
            using var srgb = Image.NewFromMemory(rgb, w, h, 3, Enums.BandFormat.Ushort).Copy(interpretation: Enums.Interpretation.Rgb16);
            using var inProfile = srgb.IccTransform(profileName, inputProfile: "srgb", intent: Enums.Intent.Relative, depth: 16);
            var converted = inProfile.WriteToMemory<ushort>();
            for (var i = 0; i < w * h * 3; i++) input[i / 3 * 4 + i % 3] = converted[i];
        }

        var a = new ushort[input.Length];
        var b = new ushort[input.Length];
        exact.Apply(input, w, h, a);
        lcms.Apply(input, w, h, b);
        int maxAbove = 0, maxHalf = 0, compared = 0;
        for (var p = 0; p < w * h; p++)
        {
            Assert.Equal(input[4 * p + 3], a[4 * p + 3]);
            // lcms interpolates its tables across clipped colours, so compare in gamut only.
            if (Enumerable.Range(0, 3).Any(c => a[4 * p + c] is 0 or 65535)) continue;
            compared++;
            for (var c = 0; c < 3; c++)
            {
                int v = a[4 * p + c], d = Math.Abs(v - b[4 * p + c]);
                if (v > 65535 / 8) maxAbove = Math.Max(maxAbove, d);
                if (v > 65535 / 2) maxHalf = Math.Max(maxHalf, d);
            }
        }

        output.WriteLine($"{profileName ?? "assumed sRGB"} -> {working}: {compared} in-gamut pixels, max diff to lcms above 1/8 = {maxAbove}, above 1/2 = {maxHalf} (16-bit levels)");
        Assert.True(compared > 1000);
        // lcms tabulates 16-bit transforms: coarse near black and where a channel is a small difference of large terms
        // (P3 → sRGB greens: lcms 7005 against 8441 computed by hand from the primaries); mid tones must agree.
        Assert.InRange(maxHalf, 0, 24);
    }

    [Fact]
    public void P3_to_srgb_matches_the_matrix_of_the_published_primaries()
    {
        // Display P3 → sRGB, linear, rows R and G from the primaries (row B differs by 0.002: the profile stores the
        // slightly negative Z of the adapted P3 red as 0).
        double[] m = [1.2249, -0.2249, 0, -0.0421, 1.0421, 0];
        var t = SourceColorTransform.Create(SourceColorProfile.Embedded(Image.ProfileLoad("p3").ToArray()), false, WorkingColorSpace.Srgb);
        var curve = TransferCurve.Srgb;
        var input = Samples16(4096, 11);
        var o = new ushort[input.Length];
        t.Apply(input, 64, 64, o);
        double max = 0;
        var compared = 0;
        for (var p = 0; p < 4096; p++)
        {
            var lin = Enumerable.Range(0, 3).Select(c => curve.ToLinear(input[4 * p + c] / 65535.0)).ToArray();
            for (var c = 0; c < 2; c++)
            {
                var e = m[3 * c] * lin[0] + m[3 * c + 1] * lin[1] + m[3 * c + 2] * lin[2];
                if (e is < 0.001 or > 0.999) continue;
                compared++;
                max = Math.Max(max, Math.Abs(curve.ToLinear(o[4 * p + c] / 65535.0) - e));
            }
        }

        output.WriteLine($"P3 -> sRGB vs primaries: {compared} samples, max linear diff {max:E2}");
        Assert.True(compared > 1000);
        // 4-decimal matrix and s15Fixed16 colorants: about 3e-4 in linear light.
        Assert.InRange(max, 0, 6e-4);
    }

    [Fact]
    public void Assumed_srgb_in_srgb_working_space_is_unchanged()
    {
        var t = SourceColorTransform.Create(SourceColorProfile.AssumedSrgb, false, WorkingColorSpace.Srgb);
        var input = Samples16(100, 3);
        var o = new ushort[input.Length];
        t.Apply(input, 10, 10, o);
        Assert.Equal(input, o);
    }

    [Fact]
    public void Pyramid_source_keeps_16_bit_samples_and_reads_concurrently()
    {
        using var dir = new TempDir();
        var path = TestImages.Write(dir.File("s16.tif"), 700, 500, alpha: true, sixteenBit: true);
        using var f = new ProjectFixture(dir, 300, 200);
        var id = f.AddSource(path, 700, 500);
        f.WaitAll(SourceStage.Ready);
        using var lease = f.Sources.AcquirePyramid(id)!;
        var info = lease.Reader.Info;
        var image = new WorkingSpaceImage(new PyramidRawTiles(lease.Reader),
            SourceColorTransform.Create(info.Profile, info.IsGrayscale, WorkingColorSpace.Srgb), 1, 1, null);
        SourceImages.Validate(image, f.Project.Sources[0]);

        using var vips = Image.NewFromFile(path, access: Enums.Access.Random);
        var expected = vips.WriteToMemory<ushort>();
        var all = new byte[700 * 500 * 8];
        image.ReadRegion(0, 0, 700, 500, all, 700 * 8);
        var got = MemoryMarshal.Cast<byte, ushort>(all).ToArray();
        Assert.Equal(expected, got);
        Assert.True(got.Count(v => v % 257 != 0) > got.Length / 2, "16-bit samples cut to 8 bit");

        var rects = Enumerable.Range(0, 64).Select(i => (X: i * 37 % 600, Y: i * 53 % 420, W: 1 + i * 11 % 100, H: 1 + i * 7 % 80)).ToArray();
        Parallel.ForEach(rects, new ParallelOptions { MaxDegreeOfParallelism = 8 }, r =>
        {
            var buf = new byte[r.W * r.H * 8];
            image.ReadRegion(r.X, r.Y, r.W, r.H, buf, r.W * 8);
            for (var y = 0; y < r.H; y++)
                Assert.True(buf.AsSpan(y * r.W * 8, r.W * 8).SequenceEqual(all.AsSpan(((r.Y + y) * 700 + r.X) * 8, r.W * 8)));
        });
    }

    [Fact]
    public void Embedded_profile_is_converted_to_the_working_space()
    {
        using var dir = new TempDir();
        var path = TestImages.Write(dir.File("p3.tif"), 300, 260, sixteenBit: true, profile: "p3");
        using var f = new ProjectFixture(dir, 200, 200);
        f.Project = ProjectEdits.SetColorSpace(f.Project, WorkingColorSpace.AdobeRgb);
        var id = f.AddSource(path, 300, 260);
        f.WaitAll(SourceStage.Ready);
        using var lease = f.Sources.AcquirePyramid(id)!;
        var info = lease.Reader.Info;
        Assert.True(info.Profile.IsEmbedded);
        var image = new WorkingSpaceImage(new PyramidRawTiles(lease.Reader),
            SourceColorTransform.Create(info.Profile, info.IsGrayscale, WorkingColorSpace.AdobeRgb), 1, 1, null);
        var buf = new byte[300 * 260 * 8];
        image.ReadRegion(0, 0, 300, 260, buf, 300 * 8);
        var got = MemoryMarshal.Cast<byte, ushort>(buf);

        var a98 = dir.File("a98.icc");
        File.WriteAllBytes(a98, IccProfiles.AdobeRgbCompatible);
        using var vips = Image.NewFromFile(path, access: Enums.Access.Random);
        using var lcms = vips.IccTransform(a98, embedded: true, intent: Enums.Intent.Relative, depth: 16);
        var expected = lcms.WriteToMemory<ushort>();
        int max = 0, maxHalf = 0, at = 0;
        for (var i = 0; i < 300 * 260; i++)
            for (var c = 0; c < 3; c++)
            {
                int e = expected[i * 3 + c], d = Math.Abs(got[i * 4 + c] - e);
                if (e > 65535 / 8 && d > max) (max, at) = (d, e);
                if (e > 65535 / 2) maxHalf = Math.Max(maxHalf, d);
            }
        output.WriteLine($"P3 16-bit -> Adobe RGB working space: max diff to lcms above 1/8 = {max} (at {at}), above 1/2 = {maxHalf}");
        Assert.InRange(max, 0, 128);
        Assert.InRange(maxHalf, 0, 16);
    }

    [Theory]
    [InlineData(TilePixelFormat.Rgba8Premultiplied)]
    [InlineData(TilePixelFormat.RgbaF32Premultiplied)]
    public void Tile_source_equals_the_reference_render_of_the_decoded_sources(TilePixelFormat format)
    {
        using var dir = new TempDir();
        var pa = TestImages.Write(dir.File("a.tif"), 640, 420, sixteenBit: true);
        var pb = TestImages.Write(dir.File("b.tif"), 500, 520, alpha: true, seed: 2);
        using var f = new ProjectFixture(dir, 160, 112);
        var a = f.AddSource(pa, 640, 420);
        var b = f.AddSource(pb, 500, 520, new SourceTransform(new RelPoint(0.05, 0.02), 0.8, 12));
        f.WovenScene(a, b);
        f.WaitAll(SourceStage.Ready);

        using var source = ProjectRender.FromPyramids(f.Project, f.Sources, format, renderer: ProjectRender.ReferenceRenderer);
        Assert.Equal((160, 112, 1024), (source.Width, source.Height, source.TileSize));
        var bpp = format == TilePixelFormat.RgbaF32Premultiplied ? 16 : 4;
        var rect = new TileRect(0, 0, 160, 112);
        var got = new byte[160 * 112 * bpp];
        source.RenderTile(rect, got, 160 * bpp, CancellationToken.None);

        var decoded = new Dictionary<SourceId, ISourceImage> { [a] = Decode(pa, SourceSampleType.UInt16), [b] = Decode(pb, SourceSampleType.UInt8) };
        var reference = ReferenceRenderer.Create(f.Project, decoded);
        var expected = format == TilePixelFormat.RgbaF32Premultiplied
            ? MemoryMarshal.AsBytes(reference.RenderF32(rect).AsSpan()).ToArray()
            : reference.Render8(rect);
        if (format == TilePixelFormat.Rgba8Premultiplied)
        {
            Assert.Equal(expected, got);
            return;
        }

        // 8-bit source b goes through the adapter as 16 bit (v · 257): the same value, so F32 matches to rounding.
        var e = MemoryMarshal.Cast<byte, float>(expected);
        var g = MemoryMarshal.Cast<byte, float>(got);
        float max = 0;
        for (var i = 0; i < e.Length; i++) max = Math.Max(max, Math.Abs(e[i] - g[i]));
        Assert.InRange(max, 0f, 1e-6f);
    }

    [Fact]
    public void Cancellation_stops_a_tile_between_row_chunks()
    {
        using var dir = new TempDir();
        var pa = TestImages.Write(dir.File("a.tif"), 400, 300);
        using var f = new ProjectFixture(dir, 300, 200);
        var a = f.AddSource(pa, 400, 300);
        f.WovenScene(a, a);
        f.WaitAll(SourceStage.Ready);
        using var source = ProjectRender.FromPyramids(f.Project, f.Sources, TilePixelFormat.Rgba8Premultiplied);
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        Assert.Throws<OperationCanceledException>(() =>
            source.RenderTile(new TileRect(0, 0, 300, 200), new byte[300 * 200 * 4], 300 * 4, cts.Token));
    }

    private static MemorySourceImage Decode(string path, SourceSampleType type)
    {
        using var vips = Image.NewFromFile(path, access: Enums.Access.Random);
        using var rgba = vips.HasAlpha() ? vips.Copy() : vips.Bandjoin(type == SourceSampleType.UInt16 ? 65535 : 255);
        byte[] bytes = type == SourceSampleType.UInt16
            ? MemoryMarshal.AsBytes(rgba.WriteToMemory<ushort>().AsSpan()).ToArray()
            : rgba.WriteToMemory<byte>();
        return new MemorySourceImage(vips.Width, vips.Height, bytes, type, SourceAlphaMode.Straight);
    }

    [Theory]
    [InlineData("adobe", WorkingColorSpace.Srgb)]
    [InlineData("untagged", WorkingColorSpace.AdobeRgb)]
    [InlineData("p3", WorkingColorSpace.AdobeRgb)]
    public void Working_space_proxy_equals_the_samples_the_proxy_export_reads(string profile, WorkingColorSpace working)
    {
        const int w = 300, h = 130;
        var colour = profile switch
        {
            "adobe" => SourceColorProfile.Embedded(IccProfiles.AdobeRgbCompatible),
            "p3" => SourceColorProfile.Embedded(Image.ProfileLoad("p3").ToArray()),
            _ => SourceColorProfile.AssumedSrgb,
        };
        var random = new Random(11);
        var pixels = new byte[w * h * 4];
        for (var i = 0; i < w * h; i++)
        {
            var a = i % 7 == 0 ? 0 : i % 5 == 0 ? random.Next(1, 255) : 255;
            for (var c = 0; c < 3; c++) pixels[4 * i + c] = (byte)random.Next(0, a + 1);
            pixels[4 * i + 3] = (byte)a;
        }
        var proxy = new ProxyImage(w, h, pixels, colour, w, h);

        var converted = WorkingSpaceProxy.Convert(proxy, working);
        Assert.NotNull(converted);
        var export = new WorkingSpaceImage(new ProxyRawTiles(proxy),
            SourceColorTransform.Create(proxy.Profile, IccMatrixShaper.IsGrayProfile(proxy.Profile.IccBytes.Span), working), 1, 1, null);
        var all = new byte[w * h * 8];
        export.ReadRegion(0, 0, w, h, all, w * 8);
        Assert.Equal(MemoryMarshal.Cast<byte, ushort>(all).ToArray(), converted.Samples.ToArray());
        Assert.Equal((long)w * h * 8, converted.Bytes);
        Assert.Null(WorkingSpaceProxy.Convert(new ProxyImage(w, h, pixels, SourceColorProfile.AssumedSrgb, w, h), WorkingColorSpace.Srgb));
    }
}
