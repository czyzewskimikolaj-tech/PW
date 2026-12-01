using System.Globalization;
using Avalonia;
using Avalonia.Automation;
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

    /// <summary>Maximised screens of <see cref="LayoutTests"/> the dialogs are checked on, one scene per language.</summary>
    private static readonly string[] DialogScreens = ["1366x768", "1920x1080", "1920x1080-125", "1920x1080-150"];

    /// <summary>
    /// Three files, one of them blocked with its reason; both windows fit every screen and cut nothing. Each window
    /// stays open while it takes the scaling of each screen.
    /// </summary>
    [Theory]
    [InlineData("pl")]
    [InlineData("en")]
    public void Export_and_cache_windows_fit_the_screen_without_cuts(string language) =>
        WithExport("1366x768", language, export =>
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
            foreach (var variant in DialogScreens)
            {
                OnScreen(dialog, variant);
                AssertFits(dialog, variant, language, minTexts: 20);
                if (variant == "1366x768" && language == "pl")
                {
                    using var frame = dialog.CaptureRenderedFrame();
                    Assert.NotNull(frame);
                    frame.Save(Path.Combine(Ui.SnapshotDir(), "export-window.png"), PngBitmapEncoderOptions.Default);
                }
            }

            _ = window.ShowCacheSettingsAsync();
            Settle(window);
            var cache = window.CacheSettingsDialog!;
            // A deep default folder (a user profile on Windows) must not widen the folder field past the window.
            var settings = Assert.IsType<CacheSettingsViewModel>(cache.DataContext);
            settings.Directory = Path.Combine(Path.GetTempPath(), string.Concat(Enumerable.Repeat("bardzo-dluga-sciezka-", 10)), "cache");
            Assert.True(settings.Directory.Length >= 200);
            foreach (var variant in DialogScreens)
            {
                OnScreen(cache, variant);
                AssertFits(cache, variant, language, minTexts: 5);
                Assert.True(LayoutInspector.RectIn(cache.CacheFolderBox, cache)!.Value.Right <= cache.ClientSize.Width - 16 + 0.75,
                    "the folder field keeps the window's width");
            }
            await CloseAsync(cache, () => window.CacheSettingsDialog is null);
        });

    /// <summary><paramref name="dialog"/> at the scaling of screen <paramref name="variant"/>; its size in DIP does not depend on the main window.</summary>
    private static void OnScreen(Window dialog, string variant)
    {
        var screen = LayoutTests.Screens[variant];
        dialog.SetRenderScaling(screen.Scaling);
        Settle(dialog);
        Assert.Equal(screen.Scaling, dialog.RenderScaling);
    }

    private void AssertFits(Window dialog, string variant, string language, int minTexts)
    {
        var screen = LayoutTests.Screens[variant].Client;
        output.WriteLine($"{dialog.GetType().Name} {variant} {language}: {dialog.ClientSize.Width:0.#}×{dialog.ClientSize.Height:0.#} DIP");
        Assert.True(dialog.ClientSize.Width <= screen.Width && dialog.ClientSize.Height <= screen.Height,
            $"{dialog.GetType().Name} {dialog.ClientSize} larger than the screen {screen}");
        var problems = LayoutInspector.FindProblems(dialog, out int texts);
        problems.AddRange(PanelsTests.UnresolvedKeys(dialog).Select(t => $"unresolved key {t}"));
        Assert.True(texts >= minTexts, $"Only {texts} texts inspected in {dialog.GetType().Name}");
        Assert.True(problems.Count == 0, $"{dialog.GetType().Name} {variant} {language}:\n" + string.Join("\n", problems));
    }

    // ---- helpers ----

    [Fact]
    public void Enter_in_the_colour_field_exports_with_the_typed_colour() => WithExport("1366x768", "en",
        e => e.Targets[0].Format = ExportFormat.Jpeg, async (window, dialog, w) =>
    {
        var export = w.Vm.Export;
        Assert.True(export.Targets[0].BackgroundRequired);
        var row = dialog.ExportTargetsList.ContainerFromIndex(0)!;
        var colour = row.GetVisualDescendants().OfType<TextBox>()
            .Single(t => AutomationProperties.GetName(t) == Localizer.Instance["Export_BackgroundColor"]);
        colour.Focus();
        colour.Text = "#000000";
        Settle(dialog);
        Assert.NotEqual("#000000", export.Targets[0].BackgroundHex);
        dialog.KeyPress(Key.Enter, RawInputModifiers.None, PhysicalKey.Enter, null);
        Assert.Equal("#000000", export.Targets[0].BackgroundHex);
        await UiAsync.Until(() => !export.IsRunning && Directory.EnumerateFiles(export.Folder).Any(), "export finished");
    });

    [Fact]
    public void Free_colour_of_a_version_is_written_to_its_background_when_the_grid_closes() => WithExport("1366x768", "en",
        e => e.Targets[0].Format = ExportFormat.Jpeg, (window, dialog, w) =>
    {
        var target = w.Vm.Export.Targets[0];
        var row = dialog.ExportTargetsList.ContainerFromIndex(0)!;
        var picker = row.GetVisualDescendants().OfType<Views.Inspector.ColorSwatchPicker>().Single();
        var swatch = picker.GetVisualDescendants().OfType<Button>().Single(b => b.Name == "SwatchButton");
        var flyout = Assert.IsType<Flyout>(swatch.Flyout);
        var view = ((Panel)flyout.Content!).Children.OfType<ColorView>().Single();
        flyout.ShowAt(swatch);
        Settle(dialog);
        view.Color = Avalonia.Media.Color.FromRgb(0x12, 0x34, 0x56);
        Settle(dialog);
        Assert.NotEqual("#123456", target.BackgroundHex);
        flyout.Hide();
        Settle(dialog);
        Assert.Equal("#123456", target.BackgroundHex);
        return Task.CompletedTask;
    });

    /// <summary>
    /// The grid of a version's background colour stays inside the export window on 1366×768 at 100, 125 and 150 %,
    /// with the window limited to the work area as on opening, and leaves the swatch visible.
    /// </summary>
    [Theory]
    [InlineData(1.0, "pl")]
    [InlineData(1.25, "pl")]
    [InlineData(1.5, "pl")]
    [InlineData(1.0, "en")]
    public void Colour_grid_of_a_version_fits_the_smallest_screen(double scaling, string language) => WithExport("1366x768", language,
        e => e.Targets[0].Format = ExportFormat.Jpeg, (window, dialog, w) =>
    {
        w.Vm.Export.Targets[0].BackgroundHex = "#7F95AB";
        dialog.SetRenderScaling(scaling);
        // The same limit as on opening: the work area of 1366×768 without the system frame.
        var available = new Size(1366 / scaling - 16, 768 / scaling - 40 - 40);
        dialog.Width = Math.Max(dialog.MinWidth, Math.Min(dialog.Width, available.Width));
        dialog.Height = Math.Max(dialog.MinHeight, Math.Min(dialog.Height, available.Height));
        Settle(dialog);
        var row = dialog.ExportTargetsList.ContainerFromIndex(0)!;
        var picker = row.GetVisualDescendants().OfType<Views.Inspector.ColorSwatchPicker>().Single();
        PanelsTests.AssertColourGridFits(dialog, picker, scaling, $"export 1366x768-{scaling * 100:0} {language}", output);
        return Task.CompletedTask;
    });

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
