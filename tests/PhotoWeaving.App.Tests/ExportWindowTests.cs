using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Avalonia.VisualTree;
using PhotoWeaving.App.Localization;
using PhotoWeaving.App.ViewModels;
using PhotoWeaving.App.Views;
using PhotoWeaving.App.Views.Export;
using PhotoWeaving.Imaging.Export;
using Xunit.Abstractions;

namespace PhotoWeaving.App.Tests;

/// <summary>Export window and cache settings opened from the main window: wiring to the model, block reasons and layout.</summary>
public sealed class ExportWindowTests(ITestOutputHelper output)
{
    [Fact]
    public void Export_button_opens_the_window_once_the_project_has_sources() => WithWindow("1366x768", "en", async (window, w) =>
    {
        Assert.False(window.ExportButton.IsEffectivelyEnabled);
        Assert.Same(window.ExportButton.Command, window.FileExportItem.Command);
        Assert.Equal(Localizer.Instance["Export_NoSources"], ToolTip.GetTip(window.ExportButton));

        await w.ImportAsync(w.WriteImage("a.png", 320, 200, 200, 60, 40));
        await UiAsync.Until(() => window.ExportButton.IsEffectivelyEnabled, "export button enabled");
        Assert.Equal(Localizer.Instance["Export_Tip"], ToolTip.GetTip(window.ExportButton));

        window.ExportButton.Command!.Execute(null);
        Settle(window);
        var dialog = Assert.IsType<ExportWindow>(window.ExportDialog);
        Assert.True(dialog.IsVisible);
        Assert.Same(w.Vm.Export, dialog.DataContext);
        await CloseAsync(dialog, () => window.ExportDialog is null);
    });

    [Fact]
    public void Added_version_and_format_change_reach_the_model() => WithExport("1366x768", "en", async (window, dialog, w) =>
    {
        var export = w.Vm.Export;
        dialog.AddVersionButton.Command!.Execute(null);
        Settle(dialog);
        Assert.Equal(2, export.Targets.Count);
        Assert.Equal(2, dialog.ExportTargetsList.ItemCount);

        var row = dialog.ExportTargetsList.ContainerFromIndex(1)!;
        var format = row.GetVisualDescendants().OfType<ComboBox>().First();
        Assert.Equal(ExportFormat.Jpeg, format.SelectedItem);
        format.SelectedItem = ExportFormat.Png;
        Settle(dialog);
        Assert.Equal(ExportFormat.Png, export.Targets[1].Format);
        Assert.True(export.Targets[1].KeepsAlpha);
        Assert.Contains(row.GetVisualDescendants().OfType<TextBlock>(), t => t.Text == export.Targets[1].FileName);
        Assert.EndsWith(".png", export.Targets[1].FileName);
        await Task.CompletedTask;
    });

    [Fact]
    public void Block_shows_its_reason_and_the_cache_button_unlocks_full_resolution() => ProjectWorld.Run(async w =>
    {
        var notADirectory = w.PathIn("cache-file");
        await File.WriteAllTextAsync(notADirectory, "x");
        w.Vm.ApplyCacheSettings(notADirectory, w.Settings.CacheLimitBytes);
        await w.ImportAsync(w.WriteImage("img/wide.png", 2600, 200, 120, 160, 40));
        await UiAsync.Until(() => w.Sources.Items.Count == 1 && w.Sources.Items[0].State == SourceItemState.ProxyOnly,
            "the source on the proxy only");
        w.Vm.Export.Folder = Directory.CreateDirectory(w.PathIn("out")).FullName;

        await InWindow(w, "1366x768", "en", async (window, dialog) =>
        {
            var block = Assert.Single(w.Vm.Export.Blocks);
            Assert.True(dialog.ExportBlocksArea.IsEffectivelyVisible);
            Assert.Contains(dialog.ExportBlocksList.GetVisualDescendants().OfType<TextBlock>(), t => t.Text == block.Text);
            Assert.Contains(Localizer.Instance["Export_Reason_CacheUnavailable"], block.Text);
            Assert.False(dialog.StartExportButton.IsEffectivelyEnabled);
            Assert.True(dialog.ChangeCacheButton.IsEffectivelyVisible);

            w.Dialogs.CacheDirectory = Directory.CreateDirectory(w.PathIn("cache")).FullName;
            dialog.ChangeCacheButton.Command!.Execute(null);
            await UiAsync.Until(() => w.Vm.Export.Blocks.Count == 0, "no block after the cache folder changed");
            Settle(dialog);
            Assert.False(dialog.ExportBlocksArea.IsEffectivelyVisible);
            Assert.True(dialog.StartExportButton.IsEffectivelyEnabled);
        });
    });

    [Fact]
    public void Status_bar_cache_value_opens_the_cache_settings_which_apply_folder_and_limit() =>
        WithWindow("1366x768", "en", async (window, w) =>
        {
            var center = window.CacheValue.TranslatePoint(
                new Avalonia.Point(window.CacheValue.Bounds.Width / 2, window.CacheValue.Bounds.Height / 2), window)!.Value;
            window.MouseDown(center, MouseButton.Left);
            window.MouseUp(center, MouseButton.Left);
            Settle(window);
            var dialog = Assert.IsType<CacheSettingsWindow>(window.CacheSettingsDialog);
            var settings = Assert.IsType<CacheSettingsViewModel>(dialog.DataContext);

            var folder = Directory.CreateDirectory(w.PathIn("other-cache")).FullName;
            dialog.CacheFolderBox.Text = folder;
            settings.Unit = CacheLimitUnit.Megabytes;
            dialog.CacheLimitBox.Value = 0;
            Settle(dialog);
            Assert.False(dialog.ApplyCacheButton.IsEffectivelyEnabled);
            Assert.True(dialog.CacheSettingsError.IsEffectivelyVisible);
            dialog.CacheLimitBox.Value = 1536;
            Settle(dialog);
            Assert.True(dialog.ApplyCacheButton.IsEffectivelyEnabled);
            dialog.ApplyCacheButton.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            await UiAsync.Until(() => window.CacheSettingsDialog is null, "cache settings closed");

            Assert.True(dialog.Applied);
            Assert.Equal(folder, w.Vm.Settings.CacheDirectory);
            Assert.Equal(1536L << 20, w.Vm.Settings.CacheLimitBytes);
            Assert.Equal(folder, w.Vm.Export.CacheDirectory);

            window.FileCacheSettingsItem.Command!.Execute(null);
            Settle(window);
            Assert.NotNull(window.CacheSettingsDialog);
            await CloseAsync(window.CacheSettingsDialog!, () => window.CacheSettingsDialog is null);
        });

    public static TheoryData<string, string> Screens()
    {
        var data = new TheoryData<string, string>();
        foreach (var variant in new[] { "1366x768", "1920x1080" })
            foreach (var language in new[] { "pl", "en" })
                data.Add(variant, language);
        return data;
    }

    /// <summary>Three files, one of them blocked with its reason; both windows fit the screen and cut nothing.</summary>
    [Theory]
    [MemberData(nameof(Screens))]
    public void Export_and_cache_windows_fit_the_screen_without_cuts(string variant, string language) =>
        WithExport(variant, language, export =>
        {
            export.BaseName = "splot";
            export.AddVersion();
            export.Targets[0].Format = ExportFormat.Tiff16;
            var webp = export.AddVersion();
            webp.Format = ExportFormat.WebPLossless;
            webp.LongSidePx = 20000;
        }, async (window, dialog, w) =>
        {
            Assert.NotEmpty(w.Vm.Export.Blocks);
            Assert.False(dialog.ExportResultsArea.IsEffectivelyVisible);
            AssertFits(dialog, variant, language, minTexts: 20);
            if (variant == "1366x768" && language == "pl")
            {
                using var frame = dialog.CaptureRenderedFrame();
                Assert.NotNull(frame);
                frame.Save(Path.Combine(Ui.SnapshotDir(), "EXP2-okno.png"), PngBitmapEncoderOptions.Default);
            }

            _ = window.ShowCacheSettingsAsync();
            Settle(window);
            var cache = window.CacheSettingsDialog!;
            Settle(cache);
            AssertFits(cache, variant, language, minTexts: 5);
            await CloseAsync(cache, () => window.CacheSettingsDialog is null);
        });

    private void AssertFits(Window dialog, string variant, string language, int minTexts)
    {
        var screen = LayoutTests.Screens[variant].Client;
        output.WriteLine($"{dialog.GetType().Name} {variant} {language}: {dialog.ClientSize.Width:0.#}×{dialog.ClientSize.Height:0.#} DIP");
        Assert.True(dialog.ClientSize.Width <= screen.Width && dialog.ClientSize.Height <= screen.Height,
            $"{dialog.GetType().Name} {dialog.ClientSize} larger than the screen {screen}");
        // The non-rendering Popup placeholder of a combo box (its popup opens in its own window), as in PanelsTests.
        var problems = LayoutInspector.FindProblems(dialog, out int texts)
            .Where(p => !p.StartsWith("Popup#PART_Popup ", StringComparison.Ordinal)).ToList();
        problems.AddRange(PanelsTests.UnresolvedKeys(dialog).Select(t => $"unresolved key {t}"));
        Assert.True(texts >= minTexts, $"Only {texts} texts inspected in {dialog.GetType().Name}");
        Assert.True(problems.Count == 0, $"{dialog.GetType().Name} {variant} {language}:\n" + string.Join("\n", problems));
    }

    // ---- helpers ----

    private static void WithExport(string variant, string language, Func<MainWindow, ExportWindow, ProjectWorld, Task> body) =>
        WithExport(variant, language, _ => { }, body);

    /// <summary>Two imported sources; <paramref name="prepare"/> sets the export up before its window opens.</summary>
    private static void WithExport(string variant, string language, Action<ExportViewModel> prepare,
        Func<MainWindow, ExportWindow, ProjectWorld, Task> body) =>
        ProjectWorld.Run(async w =>
        {
            await w.ImportAsync(w.WriteImage("img/a.png", 320, 200, 200, 60, 40), w.WriteImage("img/b.png", 320, 200, 30, 90, 210));
            await w.UntilReady(2);
            w.Vm.Export.Folder = Directory.CreateDirectory(w.PathIn("out")).FullName;
            prepare(w.Vm.Export);
            await InWindow(w, variant, language, (window, dialog) => body(window, dialog, w));
        });

    /// <summary>Main window with the world's project on <paramref name="variant"/>, the export window open over it.</summary>
    private static async Task InWindow(ProjectWorld w, string variant, string language, Func<MainWindow, ExportWindow, Task> body)
    {
        Localizer.Instance.SetCulture(CultureInfo.GetCultureInfo(language));
        var window = new MainWindow();
        var closed = false;
        window.Closed += (_, _) => closed = true;
        window.AttachProject(w.Vm);
        LayoutTests.ShowOn(window, variant);
        Settle(window);
        try
        {
            var shown = window.ShowExportAsync();
            Settle(window);
            var dialog = Assert.IsType<ExportWindow>(window.ExportDialog);
            Settle(dialog);
            await body(window, dialog);
            await CloseAsync(dialog, () => shown.IsCompleted);
        }
        finally
        {
            w.Dialogs.SaveChanges = SaveChangesAnswer.Discard;
            window.Close();
            await UiAsync.Until(() => closed, "window closed");
            Localizer.Instance.SetCulture(Localizer.English);
        }
    }

    private static void WithWindow(string variant, string language, Func<MainWindow, ProjectWorld, Task> body) => ProjectWorld.Run(async w =>
    {
        Localizer.Instance.SetCulture(CultureInfo.GetCultureInfo(language));
        var window = new MainWindow();
        var closed = false;
        window.Closed += (_, _) => closed = true;
        window.AttachProject(w.Vm);
        LayoutTests.ShowOn(window, variant);
        Settle(window);
        try
        {
            await body(window, w);
        }
        finally
        {
            w.Dialogs.SaveChanges = SaveChangesAnswer.Discard;
            window.Close();
            await UiAsync.Until(() => closed, "window closed");
            Localizer.Instance.SetCulture(Localizer.English);
        }
    });

    private static async Task CloseAsync(Window dialog, Func<bool> closed)
    {
        if (dialog.IsVisible) dialog.Close();
        await UiAsync.Until(closed, $"{dialog.GetType().Name} closed");
    }

    private static void Settle(Window window)
    {
        Dispatcher.UIThread.RunJobs();
        window.CaptureRenderedFrame()?.Dispose();
        Dispatcher.UIThread.RunJobs();
    }
}
