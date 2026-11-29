using System.Diagnostics;
using Avalonia.Threading;
using NetVips;
using PhotoWeaving.App.Localization;
using PhotoWeaving.App.ViewModels;
using PhotoWeaving.Cli.Commands;
using PhotoWeaving.Core.Geometry;
using PhotoWeaving.Core.Model;
using PhotoWeaving.Export;
using PhotoWeaving.Imaging.Cache;
using PhotoWeaving.Imaging.Export;

namespace PhotoWeaving.App.Tests;

public class ExportViewModelTests
{
    // ---- texts ----

    [Fact]
    public void Cache_limit_past_the_largest_size_is_capped_without_an_error() => ProjectWorld.Run(async w =>
    {
        var settings = w.Vm.CreateCacheSettings();
        settings.Unit = CacheLimitUnit.Gigabytes;
        foreach (decimal limit in new[] { 1e23m, decimal.MaxValue })
        {
            settings.Limit = limit;
            Assert.Equal(long.MaxValue / 2, settings.LimitBytes);
            Assert.True(settings.CanApply);
        }
        settings.Limit = 2;
        Assert.Equal(2L << 30, settings.LimitBytes);
        await Task.CompletedTask;
    });

    /// <summary>Every reason that blocks a target, and every reason full resolution is unavailable, reads in both
    /// languages, with its numbers filled in and no missing resource.</summary>
    [Fact]
    public void Every_block_has_polish_and_english_text() => UiAsync.Run(() =>
    {
        var source = new SourceId(1);
        try
        {
            foreach (var reason in Enum.GetValues<ExportBlockReason>())
            {
                var block = new ExportBlock(0, reason, Width: 70000, Height: 500, RequiredBytes: 3L << 30, AvailableBytes: 1L << 30);
                var readiness = new ExportReadiness([source], [source], 4096, ExportBlockReasons.CacheLimit, 2L << 30, 0);
                AssertBothLanguages($"block {reason}", () => ExportTexts.Block(block, readiness, _ => 2, 9000));
            }

            foreach (var flag in Enum.GetValues<ExportBlockReasons>().Where(f => f != ExportBlockReasons.None))
            {
                var readiness = new ExportReadiness([], [source], 4096, flag, 2L << 30, 5L << 30);
                AssertBothLanguages($"reason {flag}", () => ExportTexts.Reasons(readiness));
                var en = WithCulture(Localizer.English, () => ExportTexts.Reasons(readiness));
                var all = new ExportReadiness([], [source], 4096, ExportBlockReasons.CacheLimit | ExportBlockReasons.DiskSpace
                    | ExportBlockReasons.CacheUnavailable | ExportBlockReasons.PyramidsPending, 2L << 30, 5L << 30);
                Assert.Contains(en, WithCulture(Localizer.English, () => ExportTexts.Reasons(all)));
            }

            AssertBothLanguages("no folder", () => Localizer.Instance["Export_Block_NoFolder"]);
            AssertBothLanguages("invalid name", () => Localizer.Instance["Export_Block_InvalidName"]);
        }
        finally
        {
            Localizer.Instance.SetCulture(Localizer.English);
        }
        return Task.CompletedTask;
    });

    // ---- pixels ----

    /// <summary>The view model writes the same pixels as the command line on the same project: PNG with alpha,
    /// 16-bit TIFF and a downscaled JPEG with a background, all from one render.</summary>
    // Long end-to-end check: kept out of the quick run, CI runs every category.
    [Fact]
    [Trait("Category", "Slow")]
    public void Export_gives_the_same_pixels_as_the_command_line() => ProjectWorld.Run(async w =>
    {
        var scene = Cli("scene", w.PathIn("scene"), "--size", "600x400", "--sources", "2", "--source-format", "png", "--source-alpha");
        var project = scene.Trim();
        var cli = Directory.CreateDirectory(w.PathIn("cli")).FullName;
        await Task.Run(() => Cli("export", project,
            "--target", Path.Combine(cli, "full.png"),
            "--target", Path.Combine(cli, "full.tif"), "--format", "tiff16",
            "--target", Path.Combine(cli, "small.jpg"), "--long-side", "300", "--quality", "90", "--background", "white",
            "--cache", w.PathIn("cli-cache")));

        w.Dialogs.OpenPath = project;
        Assert.True(await w.Vm.OpenAsync());
        await w.UntilReady(2);
        var export = w.Vm.Export;
        export.Folder = Directory.CreateDirectory(w.PathIn("app")).FullName;
        export.BaseName = "weave";
        Assert.Equal(ExportFormat.Png, export.Targets[0].Format);
        Assert.True(export.Targets[0].KeepsAlpha);
        var tiff = export.AddVersion();
        tiff.Format = ExportFormat.Tiff16;
        tiff.IsFullResolution = true;
        tiff.UseBackground = false;
        Assert.True(tiff.KeepsAlpha);
        var jpeg = export.AddVersion();
        jpeg.LongSidePx = 300;
        Assert.Equal((ExportFormat.Jpeg, ExportTargetViewModel.DefaultQuality, new ColorRgb8(255, 255, 255)), (jpeg.Format, jpeg.Quality, jpeg.BackgroundColor));
        Assert.Empty(export.Blocks);

        Assert.True(await export.ExportAsync(), export.ErrorText);
        Assert.Equal(["weave.png", "weave.tif", "weave-300px.jpg"], export.Results.Select(r => r.FileName));
        AssertSamePixels(Path.Combine(cli, "full.png"), export.Results[0].Path, 600, 400, 4, Enums.BandFormat.Uchar);
        AssertSamePixels(Path.Combine(cli, "full.tif"), export.Results[1].Path, 600, 400, 4, Enums.BandFormat.Ushort);
        AssertSamePixels(Path.Combine(cli, "small.jpg"), export.Results[2].Path, 300, 200, 3, Enums.BandFormat.Uchar);
    });

    private static string Cli(params string[] args)
    {
        var stdout = new StringWriter();
        var stderr = new StringWriter();
        var code = CliApp.Run(args, new CliContext(TextWriter.Synchronized(stdout), TextWriter.Synchronized(stderr), CancellationToken.None));
        Assert.True(code == 0, $"{string.Join(' ', args)} exited with {code}: {stderr}");
        return stdout.ToString();
    }

    private static void AssertSamePixels(string expectedPath, string actualPath, int width, int height, int bands, Enums.BandFormat format)
    {
        using var expected = Image.NewFromFile(expectedPath, access: Enums.Access.Sequential);
        using var actual = Image.NewFromFile(actualPath, access: Enums.Access.Sequential);
        var name = Path.GetFileName(actualPath);
        Assert.Equal((width, height, bands, format), (expected.Width, expected.Height, expected.Bands, expected.Format));
        Assert.Equal((width, height, bands, format), (actual.Width, actual.Height, actual.Bands, actual.Format));
        var same = format == Enums.BandFormat.Ushort ? Same<ushort>(expected, actual) : Same<byte>(expected, actual);
        Assert.True(same, $"{name}: pixels differ from the command line");
    }

    private static bool Same<T>(Image expected, Image actual) where T : unmanaged, IEquatable<T> =>
        expected.WriteToMemory<T>().AsSpan().SequenceEqual(actual.WriteToMemory<T>());

    // ---- cancellation ----

    /// <summary>Cancelling while bands are being written leaves neither the target files nor their temporary files.</summary>
    [Fact]
    public void Cancel_during_export_leaves_no_file() => ProjectWorld.Run(async w =>
    {
        var export = await ExportScene(w, 320, 1600);
        export.Targets[0].Format = ExportFormat.Tiff8;
        export.AddVersion();
        var gate = new GatedRenderer(stopAtRow: 1280);
        export.Renderer = gate.Create;
        export.Options = ExportOptions.Default with { BandHeight = 16, TileParallelism = 1 };
        Assert.Empty(export.Blocks);

        var run = export.ExportAsync();
        await UiAsync.Until(() => gate.Reached, "the export to reach the gated band");
        Assert.True(export.IsRunning);
        Assert.InRange(export.Progress, 0, 0.99);
        await UiAsync.Until(() => Directory.GetFiles(export.Folder, "*.part").Length > 0, "a temporary file of the export", 5000);

        export.CancelCommand.Execute(null);
        Assert.False(await run);
        Assert.False(export.IsRunning);
        Assert.Empty(Directory.GetFileSystemEntries(export.Folder, "*", SearchOption.AllDirectories));
        Assert.Empty(export.Results);
        Assert.Null(export.ErrorText);
        Assert.Equal(Localizer.Instance["Export_Status_Cancelled"], export.StatusText);
    });

    // ---- file names ----

    /// <summary>Versions that would get the same file name are numbered -2, -3; a file already in the folder is asked
    /// about once, a refusal writes nothing and keeps the file, a consent replaces it.</summary>
    [Fact]
    public void Same_names_are_numbered_and_existing_files_are_asked_about() => ProjectWorld.Run(async w =>
    {
        var export = await ExportScene(w);
        export.Targets[0].Format = ExportFormat.Png;
        for (var i = 0; i < 3; i++)
        {
            var version = export.AddVersion();
            version.Format = ExportFormat.Png;
            version.LongSidePx = 100;
        }
        export.Refresh();
        Assert.Empty(export.Blocks);
        Assert.Equal(["weave.png", "weave-100px.png", "weave-100px-2.png", "weave-100px-3.png"], export.Targets.Select(t => t.FileName));

        var existing = Path.Combine(export.Folder, "weave-100px-2.png");
        File.WriteAllText(existing, "kept");
        export.Refresh();
        Assert.Equal(["weave-100px-2.png"], export.ExistingFiles);

        w.Dialogs.ReplaceFiles = false;
        Assert.False(await export.ExportAsync());
        Assert.Equal(["weave-100px-2.png"], Assert.Single(w.Dialogs.OverwriteQuestions));
        Assert.Equal(["weave-100px-2.png"], Directory.GetFiles(export.Folder).Select(Path.GetFileName));
        Assert.Equal("kept", File.ReadAllText(existing));

        w.Dialogs.ReplaceFiles = true;
        Assert.True(await export.ExportAsync());
        Assert.Equal(2, w.Dialogs.OverwriteQuestions.Count);
        Assert.Equal(export.Targets.Select(t => t.FileName).Order(), Directory.GetFiles(export.Folder).Select(Path.GetFileName).Order()!);
        using (var image = Image.NewFromFile(existing))
            Assert.Equal(100, Math.Max(image.Width, image.Height));
    });

    // ---- UI thread ----

    /// <summary>A slow export runs off the UI thread: the dispatcher keeps answering, progress arrives on the UI thread
    /// and a second start while it runs is refused.</summary>
    [Fact]
    public void Export_keeps_the_ui_thread_responsive() => ProjectWorld.Run(async w =>
    {
        var export = await ExportScene(w);
        export.Renderer = (project, sources, frame) => new SlowRenderer(ProjectRender.ReferenceRenderer(project, sources, frame), 40);
        export.Options = ExportOptions.Default with { BandHeight = 16, TileParallelism = 1 };
        var progress = new List<(double Value, bool OnUiThread)>();
        export.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(ExportViewModel.Progress)) progress.Add((export.Progress, Dispatcher.UIThread.CheckAccess()));
        };

        var run = export.ExportAsync();
        Assert.True(export.IsRunning);
        Assert.False(await export.ExportAsync());
        Assert.False(export.ExportCommand.CanExecute(null));

        var worst = TimeSpan.Zero;
        var samples = 0;
        var watch = new Stopwatch();
        while (export.IsRunning)
        {
            watch.Restart();
            await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Input);
            worst = TimeSpan.FromTicks(Math.Max(worst.Ticks, watch.Elapsed.Ticks));
            samples++;
            await Task.Delay(5);
        }

        Assert.True(await run);
        Assert.True(samples >= 10, $"only {samples} dispatcher samples during the export");
        Assert.True(worst < TimeSpan.FromMilliseconds(200), $"the dispatcher answered after {worst.TotalMilliseconds:0} ms");
        Assert.All(progress, p => Assert.True(p.OnUiThread));
        Assert.Contains(progress, p => p.Value is > 0 and < 1);
        Assert.Equal(progress.Select(p => p.Value).Order(), progress.Select(p => p.Value));
        Assert.Equal(1, export.Progress);
        Assert.Single(export.Results);
    });

    // ---- background ----

    /// <summary>The background JPEG needs is not the user's choice: leaving JPEG for a format with alpha drops it again,
    /// while a background the user switched on stays.</summary>
    [Fact]
    public void Leaving_jpeg_drops_only_the_background_jpeg_required() => ProjectWorld.Run(w =>
    {
        var export = w.Vm.Export;
        var version = export.AddVersion();
        Assert.Equal(ExportFormat.Jpeg, version.Format);
        Assert.True(version.UseBackground);

        version.Format = ExportFormat.Png;
        Assert.False(version.UseBackground);
        Assert.True(version.KeepsAlpha);
        Assert.Null(version.ToTarget().Background);

        version.Format = ExportFormat.Jpeg;
        Assert.True(version.UseBackground);
        version.Format = ExportFormat.WebPLossless;
        Assert.False(version.UseBackground);

        version.UseBackground = true;
        version.Format = ExportFormat.Jpeg;
        version.Format = ExportFormat.Tiff16;
        Assert.True(version.UseBackground);
        Assert.NotNull(version.ToTarget().Background);

        var full = export.Targets[0];
        Assert.False(full.UseBackground);
        full.Format = ExportFormat.Jpeg;
        full.Format = ExportFormat.Png;
        Assert.True(full.KeepsAlpha);
        return Task.CompletedTask;
    });

    // ---- cache folder ----

    /// <summary>An unusable cache folder keeps a source larger than its proxy on the proxy only, which blocks the full
    /// resolution; picking a usable folder through the command recomputes the blocks until none is left.</summary>
    [Fact]
    public void Changing_the_cache_folder_recomputes_the_blocks() => ProjectWorld.Run(async w =>
    {
        var notADirectory = w.PathIn("cache-file");
        await File.WriteAllTextAsync(notADirectory, "x");
        w.Vm.ApplyCacheSettings(notADirectory, w.Settings.CacheLimitBytes);
        await w.ImportAsync(w.WriteImage("img/wide.png", 2600, 200, 120, 160, 40));
        await UiAsync.Until(() => w.Sources.Items.Count == 1 && w.Sources.Items[0].State == SourceItemState.ProxyOnly,
            $"the source on the proxy only (now: {string.Join(", ", w.Sources.Items.Select(i => i.State))})");
        var export = w.Vm.Export;
        export.Folder = Directory.CreateDirectory(w.PathIn("out")).FullName;

        var block = Assert.Single(export.Blocks);
        Assert.Equal((0, ExportBlockReason.FullResolutionUnavailable), (block.TargetIndex, block.Reason));
        Assert.Contains(Localizer.Instance["Export_Reason_CacheUnavailable"], block.Text);
        Assert.False(export.CanExport);

        var cache = Directory.CreateDirectory(w.PathIn("cache")).FullName;
        w.Dialogs.CacheDirectory = cache;
        var changes = 0;
        export.PropertyChanged += (_, e) => changes += e.PropertyName == nameof(ExportViewModel.Blocks) ? 1 : 0;
        await export.ChangeCacheDirectoryCommand.ExecuteAsync();
        Assert.Equal(cache, export.CacheDirectory);
        Assert.Equal(cache, w.Vm.Settings.CacheDirectory);
        Assert.True(changes > 0);
        Assert.DoesNotContain(export.Blocks, b => b.Text.Contains(Localizer.Instance["Export_Reason_CacheUnavailable"]));

        await UiAsync.Until(() => export.Blocks.Count == 0,
            $"no block (now: {string.Join(" | ", export.Blocks.Select(b => b.Text))}; source {w.Sources.Items[0].State})");
        Assert.True(export.CanExport);
    });

    // ---- scenes ----

    /// <summary>Two imported sources and a strip set, the export folder an empty directory of the world.</summary>
    private static async Task<ExportViewModel> ExportScene(ProjectWorld w, int width = 320, int height = 200)
    {
        var a = w.WriteImage("img/a.png", width, height, 200, 60, 40);
        var b = w.WriteImage("img/b.png", width, height, 30, 90, 210);
        await w.ImportAsync(a, b);
        w.Vm.ApplyEdit(p => ProjectEdits.AddStripSet(p, out _));
        await w.UntilReady(2);
        var export = w.Vm.Export;
        export.Folder = Directory.CreateDirectory(w.PathIn("out")).FullName;
        export.BaseName = "weave";
        return export;
    }

    /// <summary>CPU renderer of opaque noise that, from <c>stopAtRow</c> on, waits until the export is cancelled.</summary>
    private sealed class GatedRenderer(int stopAtRow)
    {
        private volatile bool _reached;

        public bool Reached => _reached;

        public ITileRenderer Create(Project project, IReadOnlyDictionary<SourceId, PhotoWeaving.Render.Sources.ISourceImage> sources, PixelFrame frame) =>
            new Gated(this, ProjectRender.ReferenceRenderer(project, sources, frame));

        private sealed class Gated(GatedRenderer owner, ITileRenderer inner) : ITileRenderer
        {
            public PixelFrame Frame => inner.Frame;

            public WorkingColorSpace ColorSpace => inner.ColorSpace;

            public void Render(TileRect rect, TilePixelFormat format, Span<byte> destination, int strideBytes, CancellationToken cancellationToken)
            {
                if (rect.Y >= owner._stopAtRow)
                {
                    owner._reached = true;
                    cancellationToken.WaitHandle.WaitOne(TimeSpan.FromSeconds(30));
                    cancellationToken.ThrowIfCancellationRequested();
                }
                inner.Render(rect, format, destination, strideBytes, cancellationToken);
                if (format != TilePixelFormat.Rgba8Premultiplied) return;
                // Opaque noise: the encoders cannot compress it, so bytes reach the temporary files before the end.
                var random = new Random(rect.X * 7919 + rect.Y);
                for (var y = 0; y < rect.Height; y++)
                {
                    var row = destination.Slice(y * strideBytes, rect.Width * 4);
                    random.NextBytes(row);
                    for (var x = 3; x < row.Length; x += 4) row[x] = 255;
                }
            }
        }

        private readonly int _stopAtRow = stopAtRow;
    }

    /// <summary>CPU renderer that sleeps before every tile.</summary>
    private sealed class SlowRenderer(ITileRenderer inner, int sleepMs) : ITileRenderer
    {
        public PixelFrame Frame => inner.Frame;

        public WorkingColorSpace ColorSpace => inner.ColorSpace;

        public void Render(TileRect rect, TilePixelFormat format, Span<byte> destination, int strideBytes, CancellationToken cancellationToken)
        {
            Thread.Sleep(sleepMs);
            inner.Render(rect, format, destination, strideBytes, cancellationToken);
        }
    }

    private static void AssertBothLanguages(string what, Func<string> text)
    {
        var en = WithCulture(Localizer.English, text);
        var pl = WithCulture(Localizer.Polish, text);
        foreach (var (lang, value) in new[] { ("en", en), ("pl", pl) })
        {
            Assert.False(string.IsNullOrWhiteSpace(value), $"{what} ({lang}) is empty");
            Assert.DoesNotContain("[Export_", value);
            Assert.DoesNotContain("{", value);
        }
        Assert.True(en != pl, $"{what} has the same text in Polish and English: {en}");
    }

    private static string WithCulture(System.Globalization.CultureInfo culture, Func<string> text)
    {
        Localizer.Instance.SetCulture(culture);
        return text();
    }
}
