using System.Globalization;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Media.TextFormatting;
using Avalonia.Threading;
using Avalonia.VisualTree;
using PhotoWeaving.App.Localization;
using PhotoWeaving.App.ViewModels;
using PhotoWeaving.App.Views;
using PhotoWeaving.App.Views.Export;
using PhotoWeaving.Core.Model;
using PhotoWeaving.Imaging.Cache;
using PhotoWeaving.Imaging.Export;
using PhotoWeaving.Imaging.Pyramid;
using PhotoWeaving.Imaging.Sources;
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

    /// <summary>
    /// "Clear unused" in the cache settings asks first; declined, nothing is deleted; confirmed, the files of a removed
    /// photo go and the open project's files stay. The cache lives in the test's temporary folder.
    /// </summary>
    [Fact]
    public void Clear_unused_cache_keeps_the_open_project_files_and_asks_first() => WithWindow("1366x768", "pl", async (window, w) =>
    {
        await w.ImportAsync(w.WriteImage("a.png", 320, 200, 200, 60, 40), w.WriteImage("b.png", 320, 200, 30, 90, 210));
        await w.UntilReady(2);
        string cacheDir = w.Settings.CacheDirectory;
        Assert.StartsWith(Path.GetFullPath(w.Root), Path.GetFullPath(cacheDir));
        var removedFingerprint = w.Vm.Project.GetSource(w.Vm.Sources.Items[1].Id).File.Fingerprint!;
        w.Vm.Sources.SelectedItem = w.Vm.Sources.Items[1];
        w.Vm.Sources.RemoveSelectedCommand.Execute(null);
        await UiAsync.Until(() => w.Vm.Sources.Items.Count == 1, "second photo removed");
        Settle(window);
        long used = w.Vm.Sources.CacheStatus.UsedBytes;
        var kept = w.Vm.Sources.Items[0];

        _ = window.ShowCacheSettingsAsync();
        Settle(window);
        var cache = window.CacheSettingsDialog!;
        var settings = Assert.IsType<CacheSettingsViewModel>(cache.DataContext);
        Assert.Null(settings.ClearedText);
        w.Dialogs.ClearCache = false;
        cache.ClearUnusedCacheButton.Command!.Execute(null);
        Settle(cache);
        Assert.Equal(1, w.Dialogs.ClearCacheQuestions);
        Assert.Equal(used, w.Vm.Sources.CacheStatus.UsedBytes);
        Assert.Null(settings.ClearedText);

        w.Dialogs.ClearCache = true;
        cache.ClearUnusedCacheButton.Command!.Execute(null);
        await UiAsync.Until(() => settings.ClearedText is not null, "cache cleared");
        Settle(cache);
        Assert.Equal(2, w.Dialogs.ClearCacheQuestions);
        long after = w.Vm.Sources.CacheStatus.UsedBytes;
        Assert.True(after < used, $"nothing freed: {used} -> {after}");
        var keptFingerprint = w.Vm.Project.GetSource(kept.Id).File.Fingerprint!;
        Assert.True(w.Vm.Store.Contains(CacheKey.Proxy(keptFingerprint, ProjectSources.ProxyKeyParameters)), "the open project's proxy was deleted");
        Assert.True(w.Vm.Store.Contains(PyramidCache.KeyFor(keptFingerprint)), "the open project's pyramid was deleted");
        Assert.False(w.Vm.Store.Contains(CacheKey.Proxy(removedFingerprint, ProjectSources.ProxyKeyParameters)), "the removed photo's proxy stayed");
        Assert.False(w.Vm.Store.Contains(PyramidCache.KeyFor(removedFingerprint)), "the removed photo's pyramid stayed");
        Assert.True(cache.CacheClearedText.IsEffectivelyVisible);
        Assert.Contains(w.Vm.Sources.CacheUsageText, settings.UsageText);
        Assert.Same(kept, Assert.Single(w.Vm.Sources.Items));
        var problems = LayoutInspector.FindProblems(cache);
        Assert.True(problems.Count == 0, string.Join("\n", problems));
        if (Ui.SnapshotsRequested)
        {
            // The snapshot shows a neutral folder instead of the temporary one under the user's profile.
            settings.Directory = SnapshotCacheFolder;
            Settle(cache);
            using var frame = cache.CaptureRenderedFrame();
            frame?.Save(Path.Combine(Ui.SnapshotDir(), "cache-settings-cleared.png"), PngBitmapEncoderOptions.Default);
        }
        await CloseAsync(cache, () => window.CacheSettingsDialog is null);
    });

    /// <summary>
    /// Every shortcut shown in the File, Edit and View menus is a window key binding that runs the item's command
    /// (File and Edit), no two bindings share a gesture, and Ctrl+E opens the export window.
    /// </summary>
    [Fact]
    public void Menu_shortcuts_match_the_window_key_bindings() => WithWindow("1366x768", "en", async (window, w) =>
    {
        var shown = new[]
        {
            window.FileNewItem, window.FileOpenItem, window.FileSaveItem, window.FileSaveAsItem, window.FileExportItem,
            window.EditUndoItem, window.EditRedoItem, window.ViewFitItem, window.ViewActualSizeItem,
        };
        var expected = new[] { "Ctrl+N", "Ctrl+O", "Ctrl+S", "Ctrl+Shift+S", "Ctrl+E", "Ctrl+Z", "Ctrl+Y", "Ctrl+D0", "Ctrl+D1" };
        Assert.Equal(expected.Select(KeyGesture.Parse), shown.Select(i => i.InputGesture));
        var gestures = window.KeyBindings.Select(b => b.Gesture).ToList();
        Assert.Equal(gestures.Count, gestures.Distinct().Count());
        foreach (var item in shown)
        {
            var binding = Assert.Single(window.KeyBindings, b => Equals(b.Gesture, item.InputGesture));
            if (item.Command is null) continue; // View items run through Click.
            var command = binding.Command is MainWindow.EntryCommittingCommand wrapped ? wrapped.Inner : binding.Command;
            var itemCommand = item.Command is MainWindow.EntryCommittingCommand inner ? inner.Inner : item.Command;
            Assert.Same(itemCommand, command);
        }

        await w.ImportAsync(w.WriteImage("a.png", 320, 200, 200, 60, 40));
        await UiAsync.Until(() => window.FileExportItem.IsEffectivelyEnabled, "export enabled");
        window.KeyPress(Key.E, RawInputModifiers.Control, PhysicalKey.E, null);
        window.KeyRelease(Key.E, RawInputModifiers.Control, PhysicalKey.E, null);
        Settle(window);
        var dialog = Assert.IsType<ExportWindow>(window.ExportDialog);
        Assert.True(dialog.IsVisible);
        await CloseAsync(dialog, () => window.ExportDialog is null);
    });

    /// <summary>
    /// Menus show digit shortcuts as the key on the keyboard (Ctrl+0, Ctrl+1), not the key names D0 and D1, and the
    /// zoom menu shows its steps when it opens. Any platform gesture format with the common key names gives the digit.
    /// </summary>
    [Fact]
    public void Menus_show_digit_shortcuts_as_digits() => WithWindow("1366x768", "en", async (window, w) =>
    {
        var platformFormat = new Avalonia.Input.Platform.KeyGestureFormatInfo(new Dictionary<Key, string>());
        Assert.Equal("0", platformFormat.FormatKey(Key.D0));
        window.FileMenu.IsSubMenuOpen = true;
        Settle(window);
        Assert.Equal("Ctrl+Shift+S", ShortcutText(window.FileSaveAsItem));
        Assert.Equal("Ctrl+E", ShortcutText(window.FileExportItem));
        window.FileMenu.IsSubMenuOpen = false;
        window.ViewMenu.IsSubMenuOpen = true;
        Settle(window);
        Assert.Equal("Ctrl+0", ShortcutText(window.ViewFitItem));
        Assert.Equal("Ctrl+1", ShortcutText(window.ViewActualSizeItem));
        window.ViewMenu.IsSubMenuOpen = false;
        Settle(window);

        await w.ImportAsync(w.WriteImage("a.png", 320, 200, 200, 60, 40));
        await w.UntilReady(1);
        // The zoom menu in the window's overlay layer, so its items are laid out with the window.
        var overlay = new Avalonia.Styling.Style(x => Avalonia.Styling.Selectors.OfType<Avalonia.Controls.Primitives.Popup>(x))
        {
            Setters = { new Avalonia.Styling.Setter(Avalonia.Controls.Primitives.Popup.ShouldUseOverlayLayerProperty, true) },
        };
        Application.Current!.Styles.Add(overlay);
        try
        {
            Settle(window);
            window.OpenZoomMenu();
            Settle(window);
            Assert.True(window.ZoomMenu.IsOpen, "zoom menu closed");
            var items = window.ZoomMenu.Items.OfType<MenuItem>().ToList();
            Assert.Equal(new[] { "Fit view", "50%", "100%", "200%" }, items.Select(i => i.Header as string));
            Assert.Equal(new[] { "Ctrl+0", null, "Ctrl+1", null }, items.Select(ShortcutText));
            window.ZoomMenu.Hide();
        }
        finally
        {
            Application.Current.Styles.Remove(overlay);
        }
        Settle(window);
    });

    /// <summary>
    /// Polish window at 1366×768: the status bar with the tool hint, the File menu and the zoom menu fit without cuts;
    /// with PW_SNAPSHOT_DIR set, each is saved as a snapshot of the whole window.
    /// </summary>
    [Fact]
    public void File_menu_zoom_menu_and_tool_hint_fit_in_polish() => WithWindow("1366x768", "pl", async (window, w) =>
    {
        await w.ImportAsync(w.WriteImage("a.png", 320, 200, 200, 60, 40));
        await w.UntilReady(1);
        var overlay = new Avalonia.Styling.Style(x => Avalonia.Styling.Selectors.OfType<Avalonia.Controls.Primitives.Popup>(x))
        {
            Setters = { new Avalonia.Styling.Setter(Avalonia.Controls.Primitives.Popup.ShouldUseOverlayLayerProperty, true) },
        };
        Application.Current!.Styles.Add(overlay);
        try
        {
            Settle(window);
            Assert.True(window.ToolHintText.IsEffectivelyVisible, "no tool hint in the status bar");
            Assert.False(string.IsNullOrEmpty(window.ToolHintText.Text));
            var bar = LayoutInspector.FindProblems(window.StatusBarArea);
            Assert.True(bar.Count == 0, "status bar:\n" + string.Join("\n", bar));
            Snapshot(window, "status-bar-tool-hint.png");

            window.FileMenu.IsSubMenuOpen = true;
            Settle(window);
            Assert.Equal("Ctrl+E", ShortcutText(window.FileExportItem));
            AssertNoProblems(window, "File menu");
            Snapshot(window, "menu-file.png");
            window.FileMenu.IsSubMenuOpen = false;
            Settle(window);

            window.OpenZoomMenu();
            Settle(window);
            Assert.True(window.ZoomMenu.IsOpen, "zoom menu closed");
            Assert.Equal(4, window.ZoomMenu.Items.OfType<MenuItem>().Count(i => i.IsEffectivelyVisible));
            AssertNoProblems(window, "zoom menu");
            Snapshot(window, "menu-zoom.png");
            window.ZoomMenu.Hide();
            Settle(window);
        }
        finally
        {
            Application.Current.Styles.Remove(overlay);
        }
    });

    /// <summary>The open menu, in the window's overlay layer, has nothing cut or outside the window.</summary>
    private static void AssertNoProblems(Window window, string what)
    {
        var overlay = Avalonia.Controls.Primitives.OverlayLayer.GetOverlayLayer(window)!;
        var problems = LayoutInspector.FindProblems(overlay);
        Assert.True(problems.Count == 0, $"{what}:\n" + string.Join("\n", problems));
    }

    private static void Snapshot(Window window, string name)
    {
        if (!Ui.SnapshotsRequested) return;
        using var frame = window.CaptureRenderedFrame();
        frame?.Save(Path.Combine(Ui.SnapshotDir(), name), PngBitmapEncoderOptions.Default);
    }

    /// <summary>Text of the shortcut column the menu item template shows, or null when it shows none.</summary>
    private static string? ShortcutText(MenuItem item)
    {
        var texts = item.GetVisualDescendants().OfType<TextBlock>()
            .Where(t => t.IsEffectivelyVisible && !string.IsNullOrEmpty(t.Text) && !Equals(t.Text, item.Header)).ToList();
        return texts.Count == 0 ? null : Assert.Single(texts).Text;
    }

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

    /// <summary>
    /// Narrowed to its minimum width, the export window still shows every field of a version row whole and inside the
    /// list, and that minimum fits the work area of 1366×768 at 100 %.
    /// </summary>
    [Theory]
    [InlineData("pl")]
    [InlineData("en")]
    public void Version_row_fits_the_minimum_window_width(string language) =>
        WithExport("1366x768", language, export =>
        {
            export.Targets[0].Format = ExportFormat.Jpeg;
            var sized = export.AddVersion();
            sized.Format = ExportFormat.Tiff16;
            sized.LongSidePx = 20000;
        }, (window, dialog, w) =>
        {
            Assert.True(dialog.MinWidth <= LayoutTests.Screens["1366x768"].Client.Width,
                $"minimum width {dialog.MinWidth} DIP wider than the work area");
            dialog.Width = dialog.MinWidth;
            Settle(dialog);
            Assert.Equal(dialog.MinWidth, dialog.ClientSize.Width, 1);
            var viewport = LayoutInspector.RectIn(dialog.ExportTargetsScroll, dialog)!.Value;
            var problems = new List<string>();
            for (int i = 0; i < w.Vm.Export.Targets.Count; i++)
            {
                var row = dialog.ExportTargetsList.ContainerFromIndex(i)!;
                var grid = row.GetVisualDescendants().OfType<Grid>().First();
                foreach (var child in grid.Children.OfType<Control>().Where(c => c.IsEffectivelyVisible && Grid.GetRow(c) == 0))
                {
                    var rect = LayoutInspector.RectIn(child, dialog)!.Value;
                    string name = $"row {i} column {Grid.GetColumn(child)} {child.GetType().Name}";
                    if (child.Bounds.Width + 0.5 < child.DesiredSize.Width)
                        problems.Add($"{name}: {child.Bounds.Width:0.#} DIP < desired {child.DesiredSize.Width:0.#} DIP");
                    if (rect.Right > viewport.Right + 0.5)
                        problems.Add($"{name}: right edge {rect.Right:0.#} > list {viewport.Right:0.#}");
                }
            }
            double needed = RowDesiredWidth(dialog);
            output.WriteLine($"{language}: minimum {dialog.MinWidth} DIP, row needs {needed:0.#} DIP, list {viewport.Width:0.#} DIP");
            Assert.True(problems.Count == 0, string.Join("\n", problems));
            AssertFits(dialog, "1366x768", language, minTexts: 15);
            return Task.CompletedTask;
        });

    /// <summary>Width the first version row asks for with unlimited room.</summary>
    private static double RowDesiredWidth(ExportWindow dialog)
    {
        var grid = dialog.ExportTargetsList.ContainerFromIndex(0)!.GetVisualDescendants().OfType<Grid>().First();
        grid.Measure(Size.Infinity);
        double needed = grid.DesiredSize.Width;
        grid.InvalidateMeasure();
        Settle(dialog);
        return needed;
    }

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
                    // The snapshot shows a neutral folder instead of the temporary one under the user's profile.
                    var folder = w.Vm.Export.Folder;
                    w.Vm.Export.Folder = SnapshotExportFolder;
                    Settle(dialog);
                    using (var frame = dialog.CaptureRenderedFrame())
                    {
                        Assert.NotNull(frame);
                        frame.Save(Path.Combine(Ui.SnapshotDir(), "export-window.png"), PngBitmapEncoderOptions.Default);
                    }
                    w.Vm.Export.Folder = folder;
                    Settle(dialog);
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

    /// <summary>
    /// The size, quality and colour fields of a version show their longest accepted value whole: the text of that value
    /// is no wider than the field's text area on every screen. The size field accepts up to the largest canvas side.
    /// </summary>
    [Theory]
    [InlineData("pl")]
    [InlineData("en")]
    public void Version_fields_show_their_longest_value_whole(string language) =>
        WithExport("1366x768", language, export =>
        {
            export.AddVersion();
            export.Targets[0].Format = ExportFormat.Jpeg;
        }, (window, dialog, w) =>
        {
            Settle(dialog);
            var row = dialog.ExportTargetsList.ContainerFromIndex(1)!;
            var numbers = row.GetVisualDescendants().OfType<NumericUpDown>().ToList();
            var size = numbers.Single(n => AutomationProperties.GetName(n) == Localizer.Instance["Export_LongSide"]);
            var quality = numbers.Single(n => AutomationProperties.GetName(n) == Localizer.Instance["Export_Column_Quality"]);
            var colour = row.GetVisualDescendants().OfType<TextBox>()
                .Single(t => AutomationProperties.GetName(t) == Localizer.Instance["Export_BackgroundColor"]);
            Assert.Equal(CanvasLimits.MaxSidePx, (int)size.Maximum);
            Assert.True(size.IsEffectivelyVisible && quality.IsEffectivelyVisible && colour.IsEffectivelyVisible);

            char widestHex = "0123456789ABCDEF".MaxBy(c => TextWidth(colour, c.ToString()));
            var fields = new (string Name, TextBox Box, string Longest)[]
            {
                ("size", InnerBox(size), WidestNumber(size)),
                ("quality", InnerBox(quality), WidestNumber(quality)),
                ("colour", colour, "#" + new string(widestHex, 6)),
            };
            var problems = new List<string>();
            foreach (var variant in DialogScreens)
            {
                OnScreen(dialog, variant);
                foreach (var (name, box, longest) in fields)
                {
                    double text = TextWidth(box, longest);
                    var area = box.GetVisualDescendants().OfType<ScrollViewer>().First().Viewport.Width;
                    output.WriteLine($"{variant} {language} {name}: \"{longest}\" {text:0.0} DIP in {area:0.0} DIP");
                    if (text + CaretWidth > area) problems.Add($"{variant} {name}: \"{longest}\" {text:0.0} DIP > {area - CaretWidth:0.0} DIP");
                }
            }
            Assert.True(problems.Count == 0, string.Join("\n", problems));
            return Task.CompletedTask;
        });

    /// <summary>Folders shown on the snapshots; they are only displayed, nothing is written there.</summary>
    private const string SnapshotExportFolder = @"C:\PhotoWeaving\eksport";

    private const string SnapshotCacheFolder = @"C:\PhotoWeaving\cache";

    /// <summary>Room the caret takes after the last character.</summary>
    private const double CaretWidth = 1;

    private static TextBox InnerBox(NumericUpDown field) => field.GetVisualDescendants().OfType<TextBox>().First();

    /// <summary>The accepted whole value of <paramref name="field"/> whose text is the widest, in the field's format.</summary>
    private static string WidestNumber(NumericUpDown field)
    {
        var box = InnerBox(field);
        var culture = field.NumberFormat ?? CultureInfo.CurrentCulture.NumberFormat;
        return Enumerable.Range((int)field.Minimum, (int)field.Maximum - (int)field.Minimum + 1)
            .Select(v => v.ToString(field.FormatString, culture))
            .MaxBy(t => TextWidth(box, t))!;
    }

    private static double TextWidth(TextBox box, string text)
    {
        using var layout = new TextLayout(text, new Typeface(box.FontFamily, box.FontStyle, box.FontWeight), box.FontSize, null);
        return layout.WidthIncludingTrailingWhitespace;
    }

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

    /// <summary>Closing the export window while a version's grid is open keeps the previewed free colour.</summary>
    [Fact]
    public void Closing_the_window_with_the_colour_grid_open_keeps_the_free_colour() => WithExport("1366x768", "en",
        e => e.Targets[0].Format = ExportFormat.Jpeg, async (window, dialog, w) =>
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
        dialog.Close();
        await UiAsync.Until(() => !dialog.IsVisible, "export window closed");
        Dispatcher.UIThread.RunJobs();
        Assert.False(flyout.IsOpen);
        Assert.Equal("#123456", target.BackgroundHex);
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
