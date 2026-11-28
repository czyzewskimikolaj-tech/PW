using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.InteropServices;
using NetVips;
using PhotoWeaving.Core.Files;
using PhotoWeaving.Core.Model;
using PhotoWeaving.Imaging.Cache;
using PhotoWeaving.Imaging.Sources;

namespace PhotoWeaving.Imaging.Tests.Sources;

internal static class SourcesTestSupport
{
    public static readonly TimeSpan Timeout = TimeSpan.FromSeconds(180);

    public static CacheSettings Settings(string directory, long limitBytes = 4 * CacheSettings.GiB) =>
        new(directory, limitBytes, minFreeDiskBytes: 0);

    /// <summary>Smooth RGB(A) gradient TIFF (compresses well), written by libvips strip by strip.</summary>
    public static string WriteGradient(string path, int width, int height, bool alpha = false, bool sixteenBit = false,
        int seed = 0)
    {
        var max = sixteenBit ? 65535.0 : 255.0;
        using var xyz = Image.Xyz(width, height);
        using var x = xyz[0];
        using var y = xyz[1];
        using var r = x * (max / width);
        using var g = y * (max / height);
        using var b = (x + y + seed * 7) * (max / (width + height));
        using var rgb = alpha ? r.Bandjoin(g, b, (x * 0 + max)) : r.Bandjoin(g, b);
        using var cast = rgb.Cast(sixteenBit ? Enums.BandFormat.Ushort : Enums.BandFormat.Uchar);
        using var tagged = cast.Copy(interpretation: sixteenBit ? Enums.Interpretation.Rgb16 : Enums.Interpretation.Srgb);
        tagged.Tiffsave(path);
        return path;
    }

    [DllImport("libc", EntryPoint = "malloc_trim")]
    private static extern int MallocTrim(nuint pad);

    /// <summary>
    /// Returns freed native heap to the OS after a heavy test, so later whole-process RSS measurements in the same test
    /// process do not start from its high-water mark (glibc keeps freed arena memory mapped).
    /// </summary>
    public static void ReleaseNativeMemory()
    {
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive, blocking: true, compacting: true);
        if (OperatingSystem.IsLinux()) MallocTrim(0);
    }

    public static SourceFingerprint Fingerprint(string path) => SourceFiles.ComputeFingerprint(path);

    public static SourcesSnapshot WaitFor(ProjectSources sources, Func<SourcesSnapshot, bool> condition, string what)
    {
        var watch = Stopwatch.StartNew();
        while (true)
        {
            Assert.Null(sources.LastFault);
            var snapshot = sources.Current;
            if (condition(snapshot)) return snapshot;
            if (watch.Elapsed > Timeout) Assert.Fail($"Timed out waiting for {what}; state: {Describe(snapshot)}");
            Thread.Sleep(5);
        }
    }

    public static SourcesSnapshot WaitStage(ProjectSources sources, SourceId id, SourceStage stage) =>
        WaitFor(sources, s => s[id]?.Stage == stage, $"source {id.Value} {stage}");

    /// <summary>Waits until no work is left and returns the settled snapshot.</summary>
    public static SourcesSnapshot WaitIdle(ProjectSources sources) =>
        WaitFor(sources, _ => sources.IsIdle, "idle");

    public static string Describe(SourcesSnapshot s) =>
        string.Join("; ", s.Sources.Select(x => $"{x.Id.Value}:{x.Stage} {x.ProxyOnlyReason} mem={x.ProxyInMemory} err={x.Error}"));

    public static string[] TempFiles(string cacheDir) =>
        Directory.Exists(cacheDir) ? Directory.GetFiles(cacheDir, "*.pwtmp") : [];
}

/// <summary>Records every published status of the sources, in publication order.</summary>
internal sealed class StageRecorder : IDisposable
{
    private readonly ProjectSources _sources;
    private readonly ConcurrentQueue<SourcesSnapshot> _snapshots = new();

    public StageRecorder(ProjectSources sources)
    {
        _sources = sources;
        sources.Changed += OnChanged;
    }

    private void OnChanged(object? sender, SourcesChangedEventArgs e) => _snapshots.Enqueue(e.Snapshot);

    public IReadOnlyList<SourceStatus> History(SourceId id) =>
        _snapshots.OrderBy(s => s.Version).Select(s => s[id]).OfType<SourceStatus>().ToList();

    /// <summary>Stages in order with consecutive repeats collapsed.</summary>
    public IReadOnlyList<SourceStage> Stages(SourceId id)
    {
        var result = new List<SourceStage>();
        foreach (var s in History(id))
            if (result.Count == 0 || result[^1] != s.Stage) result.Add(s.Stage);
        return result;
    }

    public void Dispose() => _sources.Changed -= OnChanged;
}
