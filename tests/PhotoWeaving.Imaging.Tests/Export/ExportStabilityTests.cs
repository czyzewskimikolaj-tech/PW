using System.Diagnostics;
using PhotoWeaving.Imaging.Export;
using Xunit.Abstractions;

namespace PhotoWeaving.Imaging.Tests.Export;

/// <summary>
/// Short stability tests: cancellation and a source error in the middle leave no target and
/// no temporary file and keep the old target; repeated exports do not leak descriptors or memory.
/// </summary>
[Collection(ExportRamCollection.Name)]
public class ExportStabilityTests(ITestOutputHelper output)
{
    private const int W = 3000, H = 2200;
    private static readonly byte[] OldContent = "old target"u8.ToArray();

    private sealed class SyncProgress : IProgress<double>
    {
        public List<double> Values { get; } = [];

        public void Report(double value)
        {
            lock (Values) Values.Add(value);
        }
    }

    private static ExportTarget[] Targets(TempDir dir) =>
    [
        new(dir.File("out.tif"), ExportFormat.Tiff8),
        new(dir.File("small.png"), ExportFormat.Png, LongSide: 800),
        new(dir.File("out.jpg"), ExportFormat.Jpeg, Background: ExportBackground.White),
    ];

    private static ExportJob Job(SyntheticTileSource src, TempDir dir) =>
        new(src, Targets(dir)) { Options = ExportOptions.Default with { BandHeight = 256 } };

    [Fact]
    public void Cancel_in_the_middle_leaves_old_target_and_no_temporary_files()
    {
        using var dir = new TempDir();
        File.WriteAllBytes(dir.File("out.tif"), OldContent);
        using var cts = new CancellationTokenSource();
        long total = 3L * ((H + 255) / 256);
        var src = new SyntheticTileSource(W, H, TilePixelFormat.Rgba8Premultiplied) { OnCall = n => { if (n == total / 2) cts.Cancel(); } };
        Assert.ThrowsAny<OperationCanceledException>(() => Exporter.Run(Job(src, dir), null, cts.Token));
        Assert.Equal(["out.tif"], dir.Entries());
        Assert.Equal(OldContent, File.ReadAllBytes(dir.File("out.tif")));
        Assert.True(src.Calls < total, $"{src.Calls} of {total} tiles rendered after cancel");
    }

    [Fact]
    public void Source_error_in_the_middle_is_rethrown_and_cleans_up()
    {
        using var dir = new TempDir();
        File.WriteAllBytes(dir.File("out.tif"), OldContent);
        long total = 3L * ((H + 255) / 256);
        var src = new SyntheticTileSource(W, H, TilePixelFormat.Rgba8Premultiplied)
        {
            OnCall = n => { if (n == total / 2) throw new InvalidOperationException("synthetic tile failure"); },
        };
        var e = Assert.Throws<InvalidOperationException>(() => Exporter.Run(Job(src, dir)));
        Assert.Equal("synthetic tile failure", e.Message);
        Assert.Equal(["out.tif"], dir.Entries());
        Assert.Equal(OldContent, File.ReadAllBytes(dir.File("out.tif")));
    }

    [Fact]
    public void Success_replaces_old_target_and_reports_progress_to_one()
    {
        using var dir = new TempDir();
        File.WriteAllBytes(dir.File("out.tif"), OldContent);
        var progress = new SyncProgress();
        var src = new SyntheticTileSource(W, H, TilePixelFormat.Rgba8Premultiplied);
        var result = Exporter.Run(Job(src, dir), progress);
        Assert.Equal(3, result.Files.Count);
        Assert.Equal(["out.jpg", "out.tif", "small.png"], dir.Entries().Order());
        Assert.Equal((W, H), (Decoded.Load(dir.File("out.tif")).Width, Decoded.Load(dir.File("out.tif")).Height));
        Assert.Equal(1.0, progress.Values[^1]);
        Assert.True(progress.Values.Zip(progress.Values.Skip(1)).All(p => p.First <= p.Second), "progress not monotonic");
        Assert.All(progress.Values, v => Assert.InRange(v, 0.0, 1.0));
    }

    [LinuxFact]
    public void Twenty_exports_do_not_grow_descriptors_or_rss()
    {
        IsolatedProcess.Run(output, typeof(ExportStabilityTests), nameof(TwentyExportsScenario));
    }

    /// <summary>A process that only exports (Cli) also runs with the libvips operation cache off.</summary>
    [Fact]
    public void Export_alone_turns_the_libvips_operation_cache_off() =>
        IsolatedProcess.Run(output, typeof(ExportStabilityTests), nameof(ExportAloneScenario));

    [IsolatedScenario]
    internal static void ExportAloneScenario()
    {
        Assert.NotEqual(0, NetVips.Cache.Max);
        using var dir = new TempDir();
        Exporter.Run(Job(new SyntheticTileSource(2048, 1536, TilePixelFormat.Rgba8Premultiplied), dir));
        Assert.Equal(0, NetVips.Cache.Max);
        Assert.Equal(0, NetVips.Cache.MaxFiles);
    }

    [IsolatedScenario]
    internal static void TwentyExportsScenario()
    {
        using var dir = new TempDir();
        var src = new SyntheticTileSource(2048, 1536, TilePixelFormat.Rgba8Premultiplied);
        void Once()
        {
            Exporter.Run(Job(src, dir));
        }

        for (int i = 0; i < 3; i++) Once();
        Settle();
        int fd0 = Directory.GetFiles("/proc/self/fd").Length;
        long rss0 = RamProbe.CurrentRssBytes();
        var sw = Stopwatch.StartNew();
        for (int i = 0; i < 20; i++) Once();
        Settle();
        int fd1 = Directory.GetFiles("/proc/self/fd").Length;
        long rss1 = RamProbe.CurrentRssBytes();
        IsolatedProcess.Notice($"20 exports in {sw.Elapsed.TotalSeconds:F1} s: fd {fd0} -> {fd1}, RSS {rss0 >> 20} -> {rss1 >> 20} MB", summary: false);
        Assert.True(fd1 <= fd0 + 2, $"descriptors {fd0} -> {fd1}");
        Assert.True(rss1 <= rss0 + (64L << 20), $"RSS {rss0 >> 20} -> {rss1 >> 20} MB");
        Assert.Equal(["out.jpg", "out.tif", "small.png"], dir.Entries().Order());
    }

    private static void Settle() => RamProbe.ReleaseManagedMemory();
}
