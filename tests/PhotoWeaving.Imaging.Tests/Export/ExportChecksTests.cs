using PhotoWeaving.Imaging.Export;

namespace PhotoWeaving.Imaging.Tests.Export;

/// <summary>Blocks are reported as codes before anything is written.</summary>
public class ExportChecksTests
{
    private static ExportBlockReason[] Reasons(ExportJob job) => ExportChecks.Check(job).Select(b => b.Reason).ToArray();

    private static ExportJob Job(int w, int h, TempDir dir, params ExportTarget[] targets) =>
        new(new SyntheticTileSource(w, h, TilePixelFormat.Rgba8Premultiplied), targets)
        {
            Options = ExportOptions.Default with { FreeSpace = _ => long.MaxValue },
        };

    [Fact]
    public void Jpeg_side_above_65500_is_blocked()
    {
        using var dir = new TempDir();
        var bg = ExportBackground.White;
        Assert.Equal([ExportBlockReason.JpegSideLimit], Reasons(Job(65_501, 10, dir, new ExportTarget(dir.File("a.jpg"), ExportFormat.Jpeg, Background: bg))));
        Assert.Empty(Reasons(Job(65_500, 10, dir, new ExportTarget(dir.File("a.jpg"), ExportFormat.Jpeg, Background: bg))));
        Assert.Empty(Reasons(Job(65_501, 10, dir, new ExportTarget(dir.File("a.jpg"), ExportFormat.Jpeg, LongSide: 65_500, Background: bg))));
        Assert.Equal([ExportBlockReason.JpegNeedsBackground], Reasons(Job(100, 10, dir, new ExportTarget(dir.File("a.jpg"), ExportFormat.Jpeg))));
    }

    [Theory]
    [InlineData(ExportFormat.WebPLossy)]
    [InlineData(ExportFormat.WebPLossless)]
    public void WebP_side_and_pixel_limits_are_blocked(ExportFormat format)
    {
        using var dir = new TempDir();
        string p = dir.File("a.webp");
        Assert.Equal([ExportBlockReason.WebPSideLimit], Reasons(Job(16_384, 100, dir, new ExportTarget(p, format))));
        Assert.Empty(Reasons(Job(16_383, 100, dir, new ExportTarget(p, format))));
        Assert.Equal([ExportBlockReason.WebPPixelLimit], Reasons(Job(5000, 4001, dir, new ExportTarget(p, format))));
        Assert.Empty(Reasons(Job(5000, 4000, dir, new ExportTarget(p, format))));
        Assert.Equal([ExportBlockReason.WebPSideLimit, ExportBlockReason.WebPPixelLimit], Reasons(Job(20_000, 9_000, dir, new ExportTarget(p, format))));
        // A downscaled WebP of a canvas WebP cannot hold is allowed.
        Assert.Empty(Reasons(Job(14_142, 10_607, dir, new ExportTarget(p, format, LongSide: 4000))));
    }

    [Fact]
    public void Target_equal_to_project_source_or_project_file_is_blocked()
    {
        using var dir = new TempDir();
        string source = dir.File("photo.tif"), project = dir.File("p.pweave");
        File.WriteAllText(source, "source");
        var job = Job(100, 100, dir,
            new ExportTarget(Path.Combine(dir.Path, ".", "photo.tif"), ExportFormat.Tiff8),
            new ExportTarget(project, ExportFormat.Png),
            new ExportTarget(dir.File("ok.png"), ExportFormat.Png)) with
        {
            SourcePaths = [source],
            ProjectFilePath = project,
        };
        var blocks = ExportChecks.Check(job);
        Assert.Equal([(0, ExportBlockReason.TargetIsProjectSource), (1, ExportBlockReason.TargetIsProjectFile)],
            blocks.Select(b => (b.TargetIndex, b.Reason)));
        var e = Assert.Throws<ExportBlockedException>(() => Exporter.Run(job));
        Assert.Equal(2, e.Blocks.Count);
        Assert.Equal("source", File.ReadAllText(source));
        Assert.Equal(["photo.tif"], dir.Entries());
    }

    [Fact]
    public void Duplicate_target_missing_directory_and_bad_parameters_are_blocked()
    {
        using var dir = new TempDir();
        var job = Job(200, 100, dir,
            new ExportTarget(dir.File("a.png"), ExportFormat.Png),
            new ExportTarget(dir.File("a.png"), ExportFormat.Png),
            new ExportTarget(Path.Combine(dir.Path, "missing", "b.png"), ExportFormat.Png),
            new ExportTarget(dir.File("c.png"), ExportFormat.Png, LongSide: 201),
            new ExportTarget(dir.File("d.jpg"), ExportFormat.Jpeg, Quality: 0, Background: ExportBackground.White));
        Assert.Equal(
            [ExportBlockReason.DuplicateTarget, ExportBlockReason.TargetDirectoryMissing, ExportBlockReason.InvalidLongSide, ExportBlockReason.InvalidQuality],
            Reasons(job));
    }

    [Fact]
    public void Insufficient_disk_space_is_blocked_with_the_estimate()
    {
        using var dir = new TempDir();
        var targets = new[]
        {
            new ExportTarget(dir.File("a.tif"), ExportFormat.Tiff16),
            new ExportTarget(dir.File("b.png"), ExportFormat.Png, LongSide: 500),
        };
        long need = ExportChecks.EstimatedBytes(4000, 3000, targets[0]) + ExportChecks.EstimatedBytes(500, 375, targets[1]) + ExportLimits.FreeSpaceMarginBytes;
        Assert.Equal(4000L * 3000 * 8 + (1 << 20), ExportChecks.EstimatedBytes(4000, 3000, targets[0]));

        var job = Job(4000, 3000, dir, targets) with { Options = ExportOptions.Default with { FreeSpace = _ => need - 1 } };
        var blocks = ExportChecks.Check(job);
        Assert.Equal(2, blocks.Count);
        Assert.All(blocks, b => Assert.Equal((ExportBlockReason.InsufficientDiskSpace, need, need - 1), (b.Reason, b.RequiredBytes, b.AvailableBytes)));
        Assert.Throws<ExportBlockedException>(() => Exporter.Run(job));
        Assert.Empty(dir.Entries());

        Assert.Empty(ExportChecks.Check(job with { Options = ExportOptions.Default with { FreeSpace = _ => need } }));
        Assert.Empty(ExportChecks.Check(job with { Options = ExportOptions.Default with { FreeSpace = _ => null } }));
        Assert.NotNull(ExportChecks.DefaultFreeSpace(dir.Path));
    }

    [Fact]
    public void A_target_that_cannot_be_written_fails_with_its_path_and_leaves_no_temporary_file()
    {
        using var dir = new TempDir();
        var target = dir.File("out.png");
        Directory.CreateDirectory(target);
        File.WriteAllText(Path.Combine(target, "keep.txt"), "x");
        var job = Job(64, 48, dir, new ExportTarget(target, ExportFormat.Png));

        var e = Assert.Throws<ExportWriteException>(() => Exporter.Run(job));
        Assert.Equal(Path.GetFullPath(target), e.Path);
        Assert.IsAssignableFrom<IOException>(e);
        Assert.NotNull(e.InnerException);
        Assert.Equal(["out.png"], dir.Entries());
    }
}
