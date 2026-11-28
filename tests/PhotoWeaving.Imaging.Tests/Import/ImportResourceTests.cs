using System.Diagnostics;
using PhotoWeaving.Imaging.Import;
using Xunit.Abstractions;

namespace PhotoWeaving.Imaging.Tests.Import;

/// <summary>
/// Tests that measure a process (RSS, descriptors) run their scenario in a child process (<see cref="IsolatedProcess"/>);
/// serial and after the parallel collections, so timings and machine memory stay steady.
/// </summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class ProcessMeasurementCollection
{
    public const string Name = "process measurements";
}

/// <summary>Process memory and handle readings for leak and peak checks.</summary>
internal static class ProcessStats
{
    public static long RssBytes()
    {
        using var p = Process.GetCurrentProcess();
        return p.WorkingSet64;
    }

    /// <summary>Open file descriptors (Linux <c>/proc/self/fd</c>) or handles (Windows).</summary>
    public static int OpenHandles()
    {
        if (Directory.Exists("/proc/self/fd")) return Directory.GetFileSystemEntries("/proc/self/fd").Length;
        using var p = Process.GetCurrentProcess();
        return p.HandleCount;
    }

    /// <summary>Linux: each open descriptor as "fd -> target" (e.g. <c>anon_inode:[eventfd]</c>, <c>pipe:[…]</c>, a path); empty elsewhere.</summary>
    public static IReadOnlyList<string> Descriptors()
    {
        if (!Directory.Exists("/proc/self/fd")) return [];
        var result = new List<string>();
        foreach (var fd in Directory.GetFileSystemEntries("/proc/self/fd"))
        {
            string? target;
            try
            {
                target = new FileInfo(fd).LinkTarget;
            }
            catch (IOException)
            {
                target = null;
            }
            result.Add($"{Path.GetFileName(fd)} -> {target ?? "?"}");
        }
        return result;
    }

    /// <summary>Descriptors in <paramref name="after"/> that were not in <paramref name="before"/>, for failure messages.</summary>
    public static string NewDescriptors(IReadOnlyList<string> before, IReadOnlyList<string> after) =>
        string.Join(", ", after.Except(before));

    public static void Settle()
    {
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
    }
}

/// <summary>Samples RSS every few milliseconds; on Linux also reads the kernel high-water mark after resetting it.</summary>
internal sealed class PeakRssMonitor : IDisposable
{
    private readonly Thread _thread;
    private volatile bool _stop;
    private long _peak;
    private readonly bool _kernelPeak;

    public PeakRssMonitor()
    {
        _kernelPeak = TryResetKernelPeak();
        _peak = ProcessStats.RssBytes();
        _thread = new Thread(() =>
        {
            while (!_stop)
            {
                var rss = ProcessStats.RssBytes();
                if (rss > Interlocked.Read(ref _peak)) Interlocked.Exchange(ref _peak, rss);
                Thread.Sleep(5);
            }
        }) { IsBackground = true, Name = "rss-sampler" };
        _thread.Start();
    }

    public long PeakBytes
    {
        get
        {
            var sampled = Interlocked.Read(ref _peak);
            return _kernelPeak && ReadKernelPeak() is { } hwm ? Math.Max(sampled, hwm) : sampled;
        }
    }

    public void Dispose()
    {
        _stop = true;
        _thread.Join();
    }

    private static bool TryResetKernelPeak()
    {
        try
        {
            if (!File.Exists("/proc/self/clear_refs")) return false;
            File.WriteAllText("/proc/self/clear_refs", "5");
            return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static long? ReadKernelPeak()
    {
        foreach (var line in File.ReadLines("/proc/self/status"))
            if (line.StartsWith("VmHWM:", StringComparison.Ordinal))
                return long.Parse(line.Split(' ', StringSplitOptions.RemoveEmptyEntries)[1]) * 1024;
        return null;
    }
}

[Collection(ProcessMeasurementCollection.Name)]
public class ImportResourceTests(ITestOutputHelper output)
{
    private const long MaxRssBytes = 1536L * 1024 * 1024;
    // RSS may move by allocator and GC heap noise between rounds; a per-import leak of a proxy (~10 MB) shows well above it.
    private const long RssGrowthMarginBytes = 64L * 1024 * 1024;

    private static void Notice(string text) => IsolatedProcess.Notice(text);

    /// <summary>Decision 41 (short stability): 50 repeated imports, good and damaged, leak neither memory nor descriptors.</summary>
    [Fact]
    public void Repeated_imports_do_not_leak_memory_or_descriptors() =>
        IsolatedProcess.Run(output, typeof(ImportResourceTests), nameof(RepeatedImportsScenario));

    [IsolatedScenario]
    internal static void RepeatedImportsScenario()
    {
        using var dir = new TempDir();
        var good = TestImages.WriteNoise(dir, "good", 2800, 1400, SourceFormat.Jpeg);
        var png = TestImages.WriteNoise(dir, "png", 1200, 800, SourceFormat.Png);
        var bytes = File.ReadAllBytes(good);
        var cut = dir.File("cut.jpg");
        File.WriteAllBytes(cut, bytes[..(bytes.Length / 2)]);

        void Round()
        {
            Assert.Equal(2560, SourceImporter.Import(good).Proxy.Width);
            Assert.Equal(1200, SourceImporter.Import(png).Proxy.Width);
            Assert.Equal(ImportErrorCode.Corrupt, Assert.Throws<ImportException>(() => SourceImporter.Import(cut)).Code);
        }

        for (var i = 0; i < 10; i++) Round();
        ProcessStats.Settle();
        var rssBefore = ProcessStats.RssBytes();
        var handlesBefore = ProcessStats.OpenHandles();

        var series = new List<long>();
        var watch = Stopwatch.StartNew();
        for (var i = 1; i <= 50; i++)
        {
            Round();
            if (i % 10 != 0) continue;
            ProcessStats.Settle();
            series.Add(ProcessStats.RssBytes() / 1048576);
        }
        watch.Stop();
        var rssAfter = ProcessStats.RssBytes();
        var handlesAfter = ProcessStats.OpenHandles();

        Notice($"50x import: RSS {rssBefore / 1048576} MB, then every 10: {string.Join(", ", series)} MB; " +
                       $"handles {handlesBefore} -> {handlesAfter}, {watch.Elapsed.TotalSeconds:0.0} s");
        // Linux counts file descriptors only: no growth allowed. Windows counts every kernel handle (threads, events of the
        // runtime and the libvips thread pool), so a few may come and go without a leak.
        var handleMargin = Directory.Exists("/proc/self/fd") ? 0 : 32;
        Assert.True(handlesAfter <= handlesBefore + handleMargin, $"open handles grew from {handlesBefore} to {handlesAfter}");
        Assert.True(rssAfter - rssBefore <= RssGrowthMarginBytes,
            $"RSS grew by {(rssAfter - rssBefore) / 1048576} MB (margin {RssGrowthMarginBytes / 1048576} MB)");
    }

    /// <summary>108 Mpx JPEG proxy time and peak RSS (thresholds measured on the target laptop).</summary>
    [Fact]
    [Trait("Category", "Slow")]
    public void Proxy_of_108_mpx_jpeg_stays_under_ram_limit() =>
        IsolatedProcess.Run(output, typeof(ImportResourceTests), nameof(Proxy108MpxScenario));

    [IsolatedScenario]
    internal static void Proxy108MpxScenario()
    {
        using var dir = new TempDir();
        var generate = Stopwatch.StartNew();
        var path = TestImages.WriteNoise(dir, "108mpx", 12_000, 9_000, SourceFormat.Jpeg);
        generate.Stop();
        var fileMb = new FileInfo(path).Length / 1048576.0;
        ProcessStats.Settle();

        ImportResult result;
        TimeSpan elapsed;
        long peak, baseline = ProcessStats.RssBytes();
        using (var monitor = new PeakRssMonitor())
        {
            var watch = Stopwatch.StartNew();
            result = SourceImporter.Import(path);
            elapsed = watch.Elapsed;
            peak = monitor.PeakBytes;
        }

        Assert.Equal((12_000, 9_000), (result.Info.WidthPx, result.Info.HeightPx));
        Assert.Equal((2560, 1920), (result.Proxy.Width, result.Proxy.Height));
        Notice($"proxy 108 Mpx JPEG ({fileMb:0} MB file): {elapsed.TotalSeconds:0.00} s, " +
                       $"peak RSS {peak / 1048576} MB (before {baseline / 1048576} MB), {Environment.ProcessorCount} CPU, " +
                       $"generated in {generate.Elapsed.TotalSeconds:0.0} s");
        Assert.True(peak <= MaxRssBytes, $"peak RSS {peak / 1048576} MB > 1536 MB");
    }
}
