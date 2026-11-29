using System.Diagnostics;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Threading;
using NetVips;
using PhotoWeaving.App.CanvasView;
using PhotoWeaving.App.ViewModels;
using PhotoWeaving.Core.Files;
using PhotoWeaving.Core.Model;
using PhotoWeaving.Imaging.Tests.Sources;
using PhotoWeaving.Render.Sources;
using Xunit.Abstractions;

namespace PhotoWeaving.App.Tests;

/// <summary>
/// Short stability tests: repeated project lifecycles through the view model and repeated scene
/// changes of the canvas, each in a child process. After a warm-up the managed heap and the process memory
/// (<see cref="LeakMeter"/>: RSS on Linux, private commit on Windows) may grow only within the limits below.
/// </summary>
public sealed class RepeatStabilityTests(ITestOutputHelper output)
{
    /// <summary>Managed heap after a full compacting GC: what the view models, history and services still hold.</summary>
    private const long ManagedLimitBytes = 4L << 20;

    /// <summary>Process memory: same margin as the Imaging and Cli stability tests (GC regions, native allocator noise).</summary>
    private const long ProcessLimitBytes = 64L << 20;

    /// <summary>Descriptors or handles opened lazily once (thread pool, runtime); a leak per step exceeds it after the run.</summary>
    private const int HandleMargin = 8;

    private const int ProjectWarmUp = 4;
    private const int ProjectCycles = 12;
    private const int SceneWarmUp = 5;
    private const int SceneChanges = 20;
    private const int SceneWidth = 300;
    private const int SceneHeight = 200;

    /// <summary>
    /// The scene sources are the <see cref="DemoScene"/> images enlarged this many times (pixel scale 1/5), about 48 MB
    /// per document: one leaked copy of the four replaced documents (managed or native) exceeds twice
    /// <see cref="ProcessLimitBytes"/>. The canvas and the preview window stay 300×200.
    /// </summary>
    private const int SourceUpscale = 5;

    // Long end-to-end check: kept out of the quick run, CI runs every category.
    [Fact]
    [Trait("Category", "Slow")]
    public void Project_lifecycles_do_not_leak_memory_or_files() =>
        IsolatedProcess.Run(output, typeof(RepeatStabilityTests), nameof(ProjectCyclesScenario), TimeSpan.FromMinutes(3));

    /// <summary>About 19 s here, mostly the raster redraw (about 0.65 s per frame); on a slower runner over 20 s.</summary>
    [Fact]
    [Trait("Category", "Slow")]
    public void Canvas_scene_changes_do_not_leak_memory() =>
        IsolatedProcess.Run(output, typeof(RepeatStabilityTests), nameof(SceneChangesScenario), TimeSpan.FromMinutes(3));

    [IsolatedScenario]
    internal static void ProjectCyclesScenario() => UiAsync.Run(async () =>
    {
        var root = Directory.CreateTempSubdirectory("pw-stb-");
        string[] images =
        [
            WriteImage(root, "a.png", 1800, 1200, 200, 60, 60),
            WriteImage(root, "b.jpg", 1600, 1200, 60, 200, 60),
            WriteImage(root, "c.png", 1200, 1600, 60, 60, 200),
            WriteImage(root, "d.jpg", 2000, 1000, 200, 200, 60),
        ];
        var sums = images.Select(ProjectWorld.Sha256).ToArray();
        long proxyBytes = 0;

        async Task Cycle(int i)
        {
            var app = Path.Combine(root.FullName, "app");
            var settings = AppSettings.Defaults(app);
            var dialogs = new ScriptedDialogs { SourceFiles = images, SavePath = Path.Combine(root.FullName, $"doc{i % 2}") };
            var clock = new ManualClock();
            var vm = new ProjectViewModel(settings, dialogs, clock);
            try
            {
                Assert.True(await vm.NewAsync());
                await vm.Sources.ImportAsync();
                await UiAsync.Until(() => vm.Sources.Items.Count == 4 && vm.Sources.Items.All(s => s.State == SourceItemState.Ready),
                    "4 sources ready", 60000);
                proxyBytes = vm.Sources.Items.Sum(s => (long)vm.Sources.GetProxy(s.Id)!.Pixels.Length);
                Edit(vm, i);
                for (var k = 0; k < 3; k++) Assert.True(vm.Undo());
                for (var k = 0; k < 3; k++) Assert.True(vm.Redo());
                clock.Advance(TimeSpan.FromSeconds(61));
                Assert.Equal(AutosaveOutcome.Written, vm.AutosaveTick());
                Assert.True(await vm.SaveAsAsync());
                Assert.False(vm.IsDirty);
                Assert.Empty(Directory.GetFiles(settings.RecoveryDirectory));
                Assert.True(await vm.ConfirmCloseAsync());
                Assert.Empty(dialogs.Messages);
            }
            finally
            {
                await vm.DisposeAsync();
            }
            Assert.Empty(Directory.GetFiles(app, "*.tmp", SearchOption.AllDirectories));
            // Cache and recovery files are closed after DisposeAsync; Windows may hold them briefly (scanners).
            for (var attempt = 0; ; attempt++)
            {
                try
                {
                    Directory.Delete(app, recursive: true);
                    break;
                }
                catch (IOException) when (attempt < 20)
                {
                    await Task.Delay(50);
                }
            }
        }

        try
        {
            await Measure("project lifecycle (new, import 4, edits, undo/redo, autosave, save, close)",
                ProjectWarmUp, ProjectCycles, Cycle);
            // The managed limit is below what one leaked cycle would keep (its proxies alone).
            IsolatedProcess.Notice($"proxies of one cycle: {proxyBytes >> 10} KB");
            Assert.True(proxyBytes > ManagedLimitBytes, $"proxies of one cycle {proxyBytes >> 10} KB are not above the managed limit");
            Assert.Equal(sums, images.Select(ProjectWorld.Sha256).ToArray());
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }, timeoutSeconds: 170);

    [IsolatedScenario]
    internal static void SceneChangesScenario() => UiAsync.Run(async () =>
    {
        var (project, sources) = Scene(SceneWidth);
        var scene = new CanvasScene(project, sources);
        var canvas = new PreviewCanvas { Scene = scene };
        var window = new Window { Width = SceneWidth + 40, Height = SceneHeight + 40, Content = canvas };
        window.Show();
        Dispatcher.UIThread.RunJobs();
        var sets = project.StripSets.Select(s => s.Id).ToArray();
        var sourceBytes = sources.Values.Sum(s => (long)s.Width * s.Height * 4);

        Task Change(int i)
        {
            if (i % 5 == 0)
            {
                // A different document: new source images, the old ones must be released with their textures.
                (project, sources) = Scene(SceneWidth - 20 * (i / 5 % 3));
                sets = project.StripSets.Select(s => s.Id).ToArray();
                scene = new CanvasScene(project, sources);
                canvas.Scene = scene;
            }
            else
            {
                var next = ProjectEdits.SetStripSetWidth(project, sets[0], new RelLength(0.04 + 0.004 * (i % 7)));
                next = ProjectEdits.SetStripSetGeometry(next, sets[1], new StraightGeometry(10 + 9 * (i % 9), RelLength.Zero));
                scene.Set(next, sources);
            }
            Dispatcher.UIThread.RunJobs();
            using (var frame = window.CaptureRenderedFrame()) Assert.NotNull(frame);
            Dispatcher.UIThread.RunJobs();
            Assert.Null(canvas.ViewModel.LastError);
            return Task.CompletedTask;
        }

        try
        {
            await Measure($"canvas scene change (raster, {SceneWidth}x{SceneHeight}, 2 strip sets)", SceneWarmUp, SceneChanges, Change);
            // Every fifth change replaces the source images: one leaked copy of them, managed or native, exceeds both limits.
            IsolatedProcess.Notice($"source images of one scene: {sourceBytes >> 20} MB");
            Assert.True(SceneChanges / 5 * sourceBytes > 2 * ProcessLimitBytes,
                $"replaced source images {(SceneChanges / 5 * sourceBytes) >> 20} MB are not above twice the process limit");
        }
        finally
        {
            window.Close();
            Dispatcher.UIThread.RunJobs();
        }
    }, timeoutSeconds: 170);

    /// <summary><see cref="DemoScene"/> on a canvas <paramref name="width"/>×<see cref="SceneHeight"/> with its sources enlarged <see cref="SourceUpscale"/>×.</summary>
    private static (Project Project, IReadOnlyDictionary<SourceId, ISourceImage> Sources) Scene(int width)
    {
        var (project, small) = DemoScene.Create(width, SceneHeight, 2);
        return (project, small.ToDictionary(kv => kv.Key, kv => Enlarge(kv.Value, SourceUpscale)));
    }

    private static ISourceImage Enlarge(ISourceImage image, int factor)
    {
        int width = image.Width, height = image.Height, bpp = SourceImages.BytesPerPixel(image.SampleType);
        var small = new byte[width * height * bpp];
        image.ReadRegion(0, 0, width, height, small, width * bpp);
        int largeWidth = width * factor, largeHeight = height * factor;
        var large = new byte[largeWidth * largeHeight * bpp];
        for (var y = 0; y < largeHeight; y++)
        {
            var row = large.AsSpan(y * largeWidth * bpp, largeWidth * bpp);
            var from = small.AsSpan(y / factor * width * bpp, width * bpp);
            for (var x = 0; x < largeWidth; x++) from.Slice(x / factor * bpp, bpp).CopyTo(row.Slice(x * bpp, bpp));
        }
        return new MemorySourceImage(largeWidth, largeHeight, large, image.SampleType, image.AlphaMode, 1.0 / factor, 1.0 / factor);
    }

    private static void Edit(ProjectViewModel vm, int i)
    {
        var p = vm.Project;
        var ids = p.Sources.Select(s => s.Id).ToArray();
        var next = ProjectEdits.AddStripSet(p, out var a);
        next = ProjectEdits.AddStripSet(next, out var b);
        Assert.True(vm.ApplyEdit(next));
        Assert.True(vm.ApplyEdit(q => ProjectEdits.SetStripSetSources(q, a, [ids[0], ids[1]])));
        Assert.True(vm.ApplyEdit(q => ProjectEdits.SetStripSetSources(q, b, [ids[2], ids[3]])));
        Assert.True(vm.ApplyEdit(q => ProjectEdits.SetStripSetWidth(q, a, new RelLength(0.07 + 0.01 * (i % 4)))));
        Assert.True(vm.ApplyEdit(q => ProjectEdits.SetPairPattern(q, new SetPair(a, b), WeavePattern.Twill2x1)));
        Assert.True(vm.ApplyEdit(q => ProjectEdits.MoveSourceBy(q, ids[2], new RelPoint(0.01, -0.02))));
        Assert.True(vm.ApplyEdit(q => ProjectEdits.SetShadow(q,
            new ShadowSettings(true, new RelLength(0.004), 0.6, new RelLength(0.004), new RelLength(0.003)))));
    }

    /// <summary>Warm-up to the plateau, then <paramref name="count"/> measured steps with readings every quarter.</summary>
    private static async Task Measure(string what, int warmUp, int count, Func<int, Task> step)
    {
        for (var i = 0; i < warmUp; i++) await step(i);
        var (before, managedBefore) = await ReadAsync();
        var handlesBefore = OpenHandles();
        var descriptorsBefore = Descriptors();
        var trace = new List<string> { $"0: {before} managed {managedBefore >> 10} KB" };
        var watch = Stopwatch.StartNew();
        for (var i = 0; i < count; i++)
        {
            await step(warmUp + i);
            if ((i + 1) % Math.Max(1, count / 4) == 0 && i + 1 < count)
            {
                var (r, m) = await ReadAsync();
                trace.Add($"{i + 1}: {r} managed {m >> 10} KB");
            }
        }
        var elapsed = watch.Elapsed;
        var (after, managedAfter) = await ReadAsync();
        var handlesAfter = OpenHandles();
        var opened = string.Join(", ", Descriptors().Except(descriptorsBefore));
        trace.Add($"{count}: {after} managed {managedAfter >> 10} KB");

        IsolatedProcess.Notice(
            $"{count}x {what}: managed {managedBefore >> 10} -> {managedAfter >> 10} KB, {LeakMeter.MetricName} " +
            $"{before.Bytes >> 20} -> {after.Bytes >> 20} MB, handles {handlesBefore} -> {handlesAfter} (new: {opened}), " +
            $"{(int)(elapsed.TotalMilliseconds / count)} ms per step; " + string.Join(" | ", trace));
        Assert.True(managedAfter - managedBefore <= ManagedLimitBytes,
            $"managed heap grew by {(managedAfter - managedBefore) >> 10} KB; {string.Join(" | ", trace)}");
        Assert.True(handlesAfter - handlesBefore <= HandleMargin, $"handles grew from {handlesBefore} to {handlesAfter}; new: {opened}");
        Assert.True(after.Bytes - before.Bytes <= ProcessLimitBytes,
            $"{LeakMeter.MetricName} grew by {(after.Bytes - before.Bytes) >> 20} MB; {string.Join(" | ", trace)}");
    }

    /// <summary>Lets posted UI jobs and background disposals finish, then reads process and managed memory.</summary>
    private static async Task<(LeakMeter.Reading Process, long Managed)> ReadAsync()
    {
        for (var i = 0; i < 5; i++)
        {
            Dispatcher.UIThread.RunJobs();
            await Task.Delay(20);
        }
        var reading = LeakMeter.Read();
        return (reading, GC.GetTotalMemory(forceFullCollection: true));
    }

    private static int OpenHandles()
    {
        if (Directory.Exists("/proc/self/fd")) return Directory.GetFileSystemEntries("/proc/self/fd").Length;
        using var p = Process.GetCurrentProcess();
        return p.HandleCount;
    }

    /// <summary>Linux: open descriptors as "fd -> target"; empty elsewhere.</summary>
    private static IReadOnlyList<string> Descriptors()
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

    private static string WriteImage(DirectoryInfo root, string name, int width, int height, byte r, byte g, byte b)
    {
        var path = Path.Combine(root.FullName, name);
        using var image = (NetVips.Image.Black(width, height, bands: 3) + new double[] { r, g, b }).Cast(Enums.BandFormat.Uchar);
        if (name.EndsWith(".png", StringComparison.Ordinal)) image.Pngsave(path, compression: 1);
        else image.Jpegsave(path, q: 90);
        return path;
    }
}
