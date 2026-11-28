using PhotoWeaving.Imaging.Import;

namespace PhotoWeaving.Imaging.Tests.Import;

/// <summary>EXIF orientation is applied at import; sizes after orientation go to the model.</summary>
public class OrientationTests
{
    // Stored quadrant colours: top-left, top-right, bottom-left, bottom-right.
    private static readonly (int R, int G, int B)[] Quadrants = [(250, 20, 20), (20, 250, 20), (20, 20, 250), (240, 240, 30)];

    private const int W = 80;
    private const int H = 48;

    private static int Quadrant(int x, int y) => (y < H / 2 ? 0 : 2) + (x < W / 2 ? 0 : 1);

    /// <summary>EXIF definition: stored pixel shown at display position (u, v) in a display of size dw × dh.</summary>
    private static (int X, int Y) StoredFor(int orientation, int u, int v, int dw, int dh) => orientation switch
    {
        1 => (u, v),
        2 => (W - 1 - u, v),
        3 => (W - 1 - u, H - 1 - v),
        4 => (u, H - 1 - v),
        5 => (v, u),
        6 => (v, H - 1 - u),
        7 => (W - 1 - v, H - 1 - u),
        8 => (W - 1 - v, u),
        _ => throw new ArgumentOutOfRangeException(nameof(orientation)),
    };

    [Theory]
    [InlineData(SourceFormat.Jpeg, 1)]
    [InlineData(SourceFormat.Jpeg, 2)]
    [InlineData(SourceFormat.Jpeg, 3)]
    [InlineData(SourceFormat.Jpeg, 4)]
    [InlineData(SourceFormat.Jpeg, 5)]
    [InlineData(SourceFormat.Jpeg, 6)]
    [InlineData(SourceFormat.Jpeg, 7)]
    [InlineData(SourceFormat.Jpeg, 8)]
    [InlineData(SourceFormat.Png, 6)]
    [InlineData(SourceFormat.WebP, 5)]
    [InlineData(SourceFormat.Tiff, 8)]
    public void Orientation_sets_size_and_corner_pixels(SourceFormat format, int orientation)
    {
        using var dir = new TempDir();
        var pixels = TestPixels.Create(W, H, 3, 8, (x, y, c) => c switch
        {
            0 => Quadrants[Quadrant(x, y)].R,
            1 => Quadrants[Quadrant(x, y)].G,
            _ => Quadrants[Quadrant(x, y)].B,
        });
        var path = TestImages.Write(dir, $"o{orientation}", pixels, format, orientation: orientation);

        var info = SourceImporter.Inspect(path);
        var swapped = orientation >= 5;
        var (dw, dh) = swapped ? (H, W) : (W, H);
        Assert.Equal((ExifOrientation)orientation, info.Orientation);
        Assert.Equal((dw, dh), (info.WidthPx, info.HeightPx));
        Assert.Equal((W, H), (info.StoredWidthPx, info.StoredHeightPx));

        var proxy = SourceImporter.Import(path).Proxy;
        Assert.Equal((dw, dh), (proxy.Width, proxy.Height));
        Assert.Equal((dw, dh), (proxy.SourceWidthPx, proxy.SourceHeightPx));
        // Sample 3 px inside each corner, away from JPEG block edges at quadrant borders.
        foreach (var (u, v) in new[] { (3, 3), (dw - 4, 3), (3, dh - 4), (dw - 4, dh - 4) })
        {
            var (sx, sy) = StoredFor(orientation, u, v, dw, dh);
            var expected = Quadrants[Quadrant(sx, sy)];
            var (r, g, b, a) = TestImages.ProxyPixel(proxy, u, v);
            Assert.Equal(255, a);
            Assert.True(Math.Abs(r - expected.R) <= 12 && Math.Abs(g - expected.G) <= 12 && Math.Abs(b - expected.B) <= 12,
                $"orientation {orientation}, display ({u},{v}): expected {expected}, got ({r},{g},{b})");
        }
    }

    [Fact]
    public void Rotated_large_source_gets_rotated_proxy()
    {
        using var dir = new TempDir();
        var path = TestImages.WriteNoise(dir, "big", 4000, 3000, SourceFormat.Jpeg);
        var rotated = dir.File("rot6.jpg");
        using (var image = NetVips.Image.NewFromFile(path))
            TestImages.Save(image, rotated, SourceFormat.Jpeg, orientation: 6);
        var result = SourceImporter.Import(rotated);
        Assert.Equal((3000, 4000), (result.Info.WidthPx, result.Info.HeightPx));
        Assert.Equal((1920, 2560), (result.Proxy.Width, result.Proxy.Height));
    }
}
