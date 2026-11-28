using PhotoWeaving.Core.Model;
using PhotoWeaving.Imaging.Export;

namespace PhotoWeaving.Imaging.Tests.Export;

/// <summary>Full resolution and downscaled versions from one pass over the tiles.</summary>
public class ExportDownscaleTests
{
    private const int W = 2600, H = 1500;

    /// <summary>Downscaled file vs an area average of the full-resolution file, premultiplied, in 8-bit levels (measured max 1.33, mean 0.17).</summary>
    private const double MaxDiff = 2.0, MaxMeanDiff = 0.25;

    [Fact]
    public void One_pass_feeds_full_and_downscaled_targets()
    {
        using var dir = new TempDir();
        var src = new SyntheticTileSource(W, H, TilePixelFormat.Rgba8Premultiplied);
        ExportTarget[] targets =
        [
            new(dir.File("full.png"), ExportFormat.Png),
            new(dir.File("1000.png"), ExportFormat.Png, LongSide: 1000),
            new(dir.File("640.tif"), ExportFormat.Tiff16, LongSide: 640),
            new(dir.File("500.jpg"), ExportFormat.Jpeg, LongSide: 500, Quality: 92, Background: ExportBackground.White),
            new(dir.File("1200.webp"), ExportFormat.WebPLossless, WorkingColorSpace.Srgb, LongSide: 1200),
        ];
        var result = Exporter.Run(new ExportJob(src, targets));

        int tilesAcross = (W + 1023) / 1024, bands = (H + result.BandHeight - 1) / result.BandHeight;
        Assert.Equal(tilesAcross * bands, src.Calls);
        Assert.Equal(src.Calls, result.TileCalls);
        Assert.Equal((long)W * H, src.Pixels);

        (int, int)[] sizes = [(W, H), (1000, 577), (640, 369), (500, 288), (1200, 692)];
        for (int i = 0; i < targets.Length; i++)
        {
            var d = Decoded.Load(targets[i].Path);
            Assert.Equal(sizes[i], (d.Width, d.Height));
            Assert.Equal(sizes[i], (result.Files[i].Width, result.Files[i].Height));
            Assert.Equal(IccProfiles.Srgb, d.Icc);
            Assert.Equal(targets[i].Format == ExportFormat.Jpeg ? 3 : 4, d.Bands);
        }

        foreach (int i in new[] { 1, 2, 4 })
        {
            var (max, mean) = CompareWithDownscaledFull(targets[0].Path, Decoded.Load(targets[i].Path));
            Console.WriteLine($"::notice::downscale {Path.GetFileName(targets[i].Path)}: max {max:F2}, mean {mean:F3} (8-bit premultiplied levels)");
            Assert.True(max <= MaxDiff && mean <= MaxMeanDiff, $"{targets[i].Path}: max {max:F2}, mean {mean:F3}");
        }

        Assert.Equal(targets.Select(t => Path.GetFileName(t.Path)).Order(), dir.Entries().Order());
    }

    /// <summary>
    /// Reference: the full-resolution file, premultiplied, reduced by an independent 2D area average in double precision
    /// (each output pixel = mean over its exact rectangle of the canvas).
    /// </summary>
    private static (double Max, double Mean) CompareWithDownscaledFull(string fullPath, Decoded small)
    {
        var full = Decoded.Load(fullPath);
        double sx = (double)full.Width / small.Width, sy = (double)full.Height / small.Height;
        double scale = small.Bits == 16 ? 257.0 : 1.0, max = 0, sum = 0;
        var refPx = new double[4];
        for (int oy = 0; oy < small.Height; oy++)
            for (int ox = 0; ox < small.Width; ox++)
            {
                Array.Clear(refPx);
                double x0 = ox * sx, x1 = (ox + 1) * sx, y0 = oy * sy, y1 = (oy + 1) * sy;
                for (int y = (int)y0; y < Math.Min(full.Height, (int)Math.Ceiling(y1)); y++)
                {
                    double wy = Math.Min(y1, y + 1) - Math.Max(y0, y);
                    for (int x = (int)x0; x < Math.Min(full.Width, (int)Math.Ceiling(x1)); x++)
                    {
                        double w = wy * (Math.Min(x1, x + 1) - Math.Max(x0, x)) / (sx * sy);
                        double a = full.At(x, y, 3);
                        for (int c = 0; c < 3; c++) refPx[c] += w * full.At(x, y, c) * a / 255.0;
                        refPx[3] += w * a;
                    }
                }

                int i = oy * small.Width + ox;
                double sa = small.Samples[i * 4 + 3] / scale;
                for (int c = 0; c < 4; c++)
                {
                    double v = c == 3 ? sa : small.Samples[i * 4 + c] / scale * sa / 255.0;
                    double diff = Math.Abs(v - refPx[c]);
                    max = Math.Max(max, diff);
                    sum += diff;
                }
            }

        return (max, sum / (small.Width * small.Height * 4.0));
    }
}
