using System.Diagnostics;
using PhotoWeaving.Imaging.Export;
using Xunit.Abstractions;

namespace PhotoWeaving.Imaging.Tests.Export;

[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class ExportRamCollection
{
    public const string Name = "Export RAM (serial)";
}

/// <summary>Process RSS: current value and the peak over a measured action (Linux: VmHWM after reset, plus sampling).</summary>
internal static class RamProbe
{
    public static long CurrentRssBytes()
    {
        if (OperatingSystem.IsLinux()) return StatusKb("VmRSS:") * 1024;
        using var p = Process.GetCurrentProcess();
        return p.WorkingSet64;
    }

    /// <summary>Full blocking GC that also returns free managed memory to the OS, so earlier tests do not inflate RSS.</summary>
    public static void ReleaseManagedMemory()
    {
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive, blocking: true, compacting: true);
    }

    public static long PeakDuring(Action action)
    {
        bool hwm = false;
        if (OperatingSystem.IsLinux())
        {
            try
            {
                File.WriteAllText("/proc/self/clear_refs", "5");
                hwm = true;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
            }
        }

        long sampled = 0;
        using var stop = new ManualResetEventSlim();
        var sampler = new Thread(() =>
        {
            do sampled = Math.Max(sampled, CurrentRssBytes());
            while (!stop.Wait(20));
        }) { IsBackground = true };
        sampler.Start();
        try
        {
            action();
        }
        finally
        {
            stop.Set();
            sampler.Join();
        }

        return hwm ? Math.Max(sampled, StatusKb("VmHWM:") * 1024) : sampled;
    }

    private static long StatusKb(string key)
    {
        foreach (string line in File.ReadLines("/proc/self/status"))
            if (line.StartsWith(key, StringComparison.Ordinal))
                return long.Parse(line[key.Length..].Trim().Split(' ')[0]);
        return 0;
    }
}

/// <summary>
/// Peak RSS ≤ 1536 MB while writing 150 Mpx TIFF 16 with alpha and 108 Mpx JPEG (thresholds bind on the
/// target laptop; here measured in CI and asserted). Synthetic integer-only source, so the time is the write path only.
/// </summary>
[Collection(ExportRamCollection.Name)]
[Trait("Category", "Slow")]
public class ExportRamTests(ITestOutputHelper output)
{
    private const long LimitBytes = 1536L << 20;

    [Fact]
    public void Tiff16_with_alpha_150_mpx_stays_under_ram_limit() => IsolatedProcess.Run(output, typeof(ExportRamTests), nameof(Tiff16Alpha150MpxScenario));

    [IsolatedScenario]
    internal static void Tiff16Alpha150MpxScenario() =>
        Measure("TIFF16 RGBA 14142x10607", new SyntheticTileSource(14_142, 10_607, TilePixelFormat.RgbaF32Premultiplied) { Cheap = true },
            dir => new ExportTarget(dir.File("150.tif"), ExportFormat.Tiff16));

    [Fact]
    public void Jpeg_108_mpx_stays_under_ram_limit() => IsolatedProcess.Run(output, typeof(ExportRamTests), nameof(Jpeg108MpxScenario));

    [IsolatedScenario]
    internal static void Jpeg108MpxScenario() =>
        Measure("JPEG 12000x9000", new SyntheticTileSource(12_000, 9_000, TilePixelFormat.Rgba8Premultiplied, alpha: false) { Cheap = true },
            dir => new ExportTarget(dir.File("108.jpg"), ExportFormat.Jpeg, Quality: 90, Background: ExportBackground.White));

    [Fact]
    public void Tiff16_150_mpx_with_two_downscaled_versions_stays_under_ram_limit() => IsolatedProcess.Run(output, typeof(ExportRamTests), nameof(Tiff16WithDownscaledScenario));

    [IsolatedScenario]
    internal static void Tiff16WithDownscaledScenario() =>
        Measure("TIFF16 RGBA 14142x10607 + PNG 4000 + JPEG 2560", new SyntheticTileSource(14_142, 10_607, TilePixelFormat.RgbaF32Premultiplied) { Cheap = true },
            dir => new ExportTarget(dir.File("150.tif"), ExportFormat.Tiff16),
            dir => new ExportTarget(dir.File("4000.png"), ExportFormat.Png, LongSide: 4000),
            dir => new ExportTarget(dir.File("2560.jpg"), ExportFormat.Jpeg, LongSide: 2560, Background: ExportBackground.White));

    /// <summary>WebP at the starting pixel limit (20 Mpx); the final limit follows the export measurement.</summary>
    [Fact]
    public void WebP_at_pixel_limit_stays_under_ram_limit() => IsolatedProcess.Run(output, typeof(ExportRamTests), nameof(WebPAtPixelLimitScenario));

    [IsolatedScenario]
    internal static void WebPAtPixelLimitScenario() =>
        Measure("WebP lossy RGBA 5477x3651", new SyntheticTileSource(5477, 3651, TilePixelFormat.Rgba8Premultiplied) { Cheap = true },
            dir => new ExportTarget(dir.File("20.webp"), ExportFormat.WebPLossy, Quality: 90));

    private static void Measure(string label, SyntheticTileSource src, params Func<TempDir, ExportTarget>[] targets)
    {
        using var dir = new TempDir();
        RamProbe.ReleaseManagedMemory();
        long before = RamProbe.CurrentRssBytes();
        ExportResult? result = null;
        var sw = Stopwatch.StartNew();
        long peak = RamProbe.PeakDuring(() => result = Exporter.Run(new ExportJob(src, targets.Select(t => t(dir)).ToList())));
        sw.Stop();
        var file = result!.Files[0];
        IsolatedProcess.Notice($"{label}: peak RSS {peak >> 20} MB (before {before >> 20} MB), {sw.Elapsed.TotalSeconds:F1} s, " +
            $"band {result.BandHeight} rows, {result.TileCalls} tiles, file {file.Bytes >> 20} MB, vips threads {NetVips.NetVips.Concurrency}", summary: false);
        Assert.Equal((src.Width, src.Height), (file.Width, file.Height));
        Assert.Equal((long)src.Width * src.Height, src.Pixels);
        Assert.True(peak <= LimitBytes, $"{label}: peak RSS {peak >> 20} MB > 1536 MB");
    }
}
