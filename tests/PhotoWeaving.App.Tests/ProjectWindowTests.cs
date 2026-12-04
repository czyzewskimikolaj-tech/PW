using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Avalonia.VisualTree;
using PhotoWeaving.App.Localization;
using PhotoWeaving.App.ViewModels;
using PhotoWeaving.App.Views;
using PhotoWeaving.App.Views.Sets;
using PhotoWeaving.App.Views.Sources;
using PhotoWeaving.Core.Model;
using Xunit.Abstractions;

namespace PhotoWeaving.App.Tests;

/// <summary><see cref="MainWindow.AttachProject"/> wires the sources panel, File/Edit menus and cache usage.</summary>
public sealed class ProjectWindowTests(ITestOutputHelper output)
{
    [Fact]
    public void AttachProject_fills_the_left_panel_slot_the_menus_and_the_cache_value() => WithWindow("en", async (window, w) =>
    {
        var left = Assert.IsType<LeftPanelView>(window.LeftPanelSlot.Content);
        var sources = Assert.Single(left.GetVisualDescendants().OfType<SourcesView>());
        Assert.Same(w.Sources, sources.DataContext);
        Assert.True(sources.IsEffectivelyVisible);

        Assert.Same(w.Vm.NewCommand, Assert.IsType<MainWindow.EntryCommittingCommand>(window.FileNewItem.Command).Inner);
        Assert.Same(w.Vm.OpenCommand, Assert.IsType<MainWindow.EntryCommittingCommand>(window.FileOpenItem.Command).Inner);
        Assert.Same(w.Vm.SaveCommand, Assert.IsType<MainWindow.EntryCommittingCommand>(window.FileSaveItem.Command).Inner);
        Assert.Same(w.Vm.SaveAsCommand, Assert.IsType<MainWindow.EntryCommittingCommand>(window.FileSaveAsItem.Command).Inner);
        Assert.Same(w.Vm.UndoCommand, Assert.IsType<MainWindow.EntryCommittingCommand>(window.EditUndoItem.Command).Inner);
        Assert.Same(w.Vm.RedoCommand, Assert.IsType<MainWindow.EntryCommittingCommand>(window.EditRedoItem.Command).Inner);
        Assert.Equal(w.Vm.Title, window.Title);

        Assert.False(string.IsNullOrWhiteSpace(window.CacheValue.Text));
        Assert.Equal(w.Sources.CacheUsageText, window.CacheValue.Text);
        Assert.DoesNotContain('[', window.CacheValue.Text!);

        await w.ImportAsync(w.WriteImage("a.png", 640, 400, 30, 160, 90));
        await w.UntilReady(1);
        await UiAsync.Until(() => w.Sources.CacheStatus.UsedBytes > 0, "cache entries written");
        await UiAsync.Until(() => window.CacheValue.Text == w.Sources.CacheUsageText, "cache value follows the store");
        Assert.True(window.EditUndoItem.Command!.CanExecute(null));
        Assert.Equal(w.Vm.Title, window.Title);
        Assert.Contains("*", window.Title);
    });

    /// <summary>No cut content on every screen of <see cref="LayoutTests"/>.</summary>
    [Theory]
    [MemberData(nameof(LayoutTests.Variants), MemberType = typeof(LayoutTests))]
    public void Four_sources_fit_the_target_screens_without_cuts(string variant, string language) => WithWindow(variant, language, async (window, w) =>
    {
        await w.ImportAsync(w.WriteImage("zrodlo-1.png", 320, 200, 200, 40, 40), w.WriteImage("zrodlo-2.jpg", 200, 320, 40, 40, 200));
        w.Vm.ApplyEdit(p =>
        {
            for (var i = 3; i <= 4; i++)
                p = ProjectEdits.AddSource(p, 6000, 4000, new SourceFileRef(w.PathIn("gone", $"zrodlo-{i}.jpg")), out _);
            return p;
        });
        await UiAsync.Until(() => w.Sources.Items.Count(i => i.State == SourceItemState.Ready) == 2
                                  && w.Sources.Items.Count(i => i.State == SourceItemState.Missing) == 2, "2 ready and 2 missing sources");
        Settle(window);

        using (var frame = window.CaptureRenderedFrame())
            frame?.Save(Path.Combine(Ui.SnapshotDir(), $"project-sources-{variant}-{language}.png"), PngBitmapEncoderOptions.Default);
        Assert.False(w.Sources.CanImport);
        // The right panel content scrolls (taller with the shadow section) and is checked on its own by PanelsTests.Panels_fit_the_target_screens_without_cuts.
        var inspector = (Control)window.RightPanelSlot.GetVisualDescendants().OfType<ScrollViewer>().Single(s => s.Name == "InspectorScroll").Content!;
        inspector.IsVisible = false;
        Settle(window);
        var problems = LayoutInspector.FindProblems(window, out int texts);
        inspector.IsVisible = true;
        var sourceList = window.LeftPanelSlot.GetVisualDescendants().OfType<ListBox>().Single(l => l.Name == "SourceList");
        problems.AddRange(PanelsTests.UnresolvedKeys(window).Select(t => $"unresolved key {t}"));
        output.WriteLine($"{variant} {language}: {texts} texts, source list {sourceList.Bounds.Width:0}×{sourceList.Bounds.Height:0} DIP");
        Assert.True(texts >= 20, $"Only {texts} texts inspected");
        Assert.True(problems.Count == 0, $"{variant} {language}:\n" + string.Join("\n", problems));
        if (variant == "1366x768")
            Assert.True(window.CanvasArea.Bounds.Width * window.CanvasArea.Bounds.Height
                        >= 0.55 * window.ClientSize.Width * window.ClientSize.Height);
    });

    /// <summary>The start card on an empty project and the second photo hint fit every screen of <see cref="LayoutTests"/>.</summary>
    [Theory]
    [MemberData(nameof(LayoutTests.Variants), MemberType = typeof(LayoutTests))]
    public void Start_card_and_hint_fit_the_target_screens_without_cuts(string variant, string language) => WithWindow(variant, language, async (window, w) =>
    {
        Assert.True(window.StartCard.IsEffectivelyVisible);
        Assert.False(window.SecondPhotoHint.IsVisible);
        Assert.Same(w.Sources.ImportCommand, window.StartAddPhotosButton.Command);
        Assert.Same(w.Vm.OpenCommand, Assert.IsType<MainWindow.EntryCommittingCommand>(window.StartOpenProjectButton.Command).Inner);
        Settle(window);
        Assert.Equal((3000m, 2000m), (window.StartCanvasWidthBox.Value, window.StartCanvasHeightBox.Value));
        Assert.True(window.StartSwapOrientationButton.IsEffectivelyVisible);
        using (var frame = window.CaptureRenderedFrame())
            frame?.Save(Path.Combine(Ui.SnapshotDir(), $"start-guide-{variant}-{language}.png"), PngBitmapEncoderOptions.Default);
        // The right panel content is checked on its own by PanelsTests.Panels_fit_the_target_screens_without_cuts.
        var inspector = (Control)window.RightPanelSlot.GetVisualDescendants().OfType<ScrollViewer>().Single(s => s.Name == "InspectorScroll").Content!;
        inspector.IsVisible = false;
        Settle(window);
        var problems = LayoutInspector.FindProblems(window, out int texts);
        problems.AddRange(PanelsTests.UnresolvedKeys(window).Select(t => $"unresolved key {t}"));
        output.WriteLine($"{variant} {language}: start card {window.StartCard.Bounds.Width:0}×{window.StartCard.Bounds.Height:0} DIP, {texts} texts");
        Assert.True(problems.Count == 0, $"{variant} {language}:\n" + string.Join("\n", problems));

        await w.ImportAsync(w.WriteImage("zrodlo-1.png", 320, 200, 200, 40, 40));
        await w.UntilReady(1);
        inspector = (Control)window.RightPanelSlot.GetVisualDescendants().OfType<ScrollViewer>().Single(s => s.Name == "InspectorScroll").Content!;
        inspector.IsVisible = false;
        Settle(window);
        Assert.False(window.StartCard.IsVisible);
        Assert.True(window.SecondPhotoHint.IsEffectivelyVisible);
        problems = LayoutInspector.FindProblems(window, out _);
        Assert.True(problems.Count == 0, $"{variant} {language} hint:\n" + string.Join("\n", problems));
    });

    /// <summary>
    /// A click on the zoom value opens Fit view, 50 %, 100 % and 200 %; Fit view and 100 % show the shortcuts the window
    /// binds, and each step sets the zoom.
    /// </summary>
    [Fact]
    public void Zoom_value_opens_a_menu_of_zoom_steps() => WithWindow("en", async (window, w) =>
    {
        await w.ImportAsync(w.WriteImage("a.png", 320, 200, 200, 60, 40));
        await w.UntilReady(1);
        Settle(window);
        var zoom = window.ZoomValue;
        var centre = zoom.TranslatePoint(new Avalonia.Point(zoom.Bounds.Width / 2, zoom.Bounds.Height / 2), window)!.Value;
        window.MouseDown(centre, Avalonia.Input.MouseButton.Left);
        window.MouseUp(centre, Avalonia.Input.MouseButton.Left);
        Settle(window);
        Assert.True(window.ZoomMenu.IsOpen, "the zoom menu did not open on a click");
        var items = window.ZoomMenu.Items.OfType<MenuItem>().ToList();
        Assert.Equal(new[] { "Fit view", "50%", "100%", "200%" }, items.Select(i => i.Header as string));
        Assert.Equal(MainWindow.FitViewGesture, items[0].InputGesture);
        Assert.Equal(MainWindow.ActualSizeGesture, items[2].InputGesture);
        Assert.Null(items[1].InputGesture);
        Assert.Null(items[3].InputGesture);
        foreach (var item in items.Where(i => i.InputGesture is not null))
            Assert.Single(window.KeyBindings, b => Equals(b.Gesture, item.InputGesture));
        window.ZoomMenu.Hide();

        var canvas = window.PreviewCanvas.ViewModel;
        foreach (var (index, expected) in new[] { (1, 0.5), (3, 2.0), (2, 1.0) })
        {
            items[index].RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(MenuItem.ClickEvent));
            Settle(window);
            Assert.Equal(expected, canvas.Zoom, 3);
        }
        window.PreviewCanvas.FitView();
        Settle(window);
        double fit = canvas.Zoom;
        window.PreviewCanvas.ZoomTo(2);
        Settle(window);
        items[0].RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(MenuItem.ClickEvent));
        Settle(window);
        Assert.Equal(fit, canvas.Zoom, 3);
    });

    /// <summary>
    /// The zoom value is a button: it takes keyboard focus, Enter and Space open the zoom menu, and UI Automation sees a
    /// named button it can invoke.
    /// </summary>
    [Fact]
    public void Zoom_menu_opens_from_the_keyboard_and_ui_automation() => WithWindow("en", async (window, w) =>
    {
        await w.ImportAsync(w.WriteImage("a.png", 320, 200, 200, 60, 40));
        await w.UntilReady(1);
        Settle(window);
        Assert.True(window.ZoomButton.IsEnabled);

        foreach (var key in new[] { Avalonia.Input.Key.Enter, Avalonia.Input.Key.Space })
        {
            Assert.True(window.ZoomButton.Focus(Avalonia.Input.NavigationMethod.Tab));
            Settle(window);
            Assert.True(window.ZoomButton.IsKeyboardFocusWithin);
            var physical = key == Avalonia.Input.Key.Enter ? Avalonia.Input.PhysicalKey.Enter : Avalonia.Input.PhysicalKey.Space;
            window.KeyPress(key, Avalonia.Input.RawInputModifiers.None, physical, null);
            window.KeyRelease(key, Avalonia.Input.RawInputModifiers.None, physical, null);
            Settle(window);
            Assert.True(window.ZoomMenu.IsOpen, $"{key} did not open the zoom menu");
            window.ZoomMenu.Hide();
            Settle(window);
        }

        var peer = Avalonia.Automation.Peers.ControlAutomationPeer.CreatePeerForElement(window.ZoomButton);
        Assert.Equal(Avalonia.Automation.Peers.AutomationControlType.Button, peer.GetAutomationControlType());
        var canvas = window.PreviewCanvas.ViewModel;
        Assert.Equal($"{Localizer.Instance["Status_Zoom"]} {canvas.ZoomText}", peer.GetName());
        window.PreviewCanvas.ZoomTo(2);
        Settle(window);
        Assert.Equal($"{Localizer.Instance["Status_Zoom"]} {canvas.ZoomText}", peer.GetName());
        Assert.Contains("200", peer.GetName());
        Localizer.Instance.SetCulture(Localizer.Polish);
        Settle(window);
        Assert.Equal($"{Localizer.Instance["Status_Zoom"]} {canvas.ZoomText}", peer.GetName());
        Localizer.Instance.SetCulture(Localizer.English);
        Settle(window);
        var invoke = Assert.IsAssignableFrom<Avalonia.Automation.Provider.IInvokeProvider>(peer);
        invoke.Invoke();
        Settle(window);
        Assert.True(window.ZoomMenu.IsOpen, "UI Automation did not open the zoom menu");
        window.ZoomMenu.Hide();
        Settle(window);
    });

    /// <summary>
    /// The zoom button is reachable with real key presses: Shift+Tab from the window with a canvas walks the focus to it,
    /// Enter opens the menu, Down and Enter pick a zoom step. Tab without a modifier still toggles the panels.
    /// Before a canvas is shown the disabled button has no background of its own.
    /// </summary>
    [Fact]
    public void Zoom_steps_are_reachable_with_shift_tab_and_arrow_keys() => WithWindow("en", async (window, w) =>
    {
        bool enabled = window.ZoomButton.IsEnabled;
        window.ZoomButton.IsEnabled = false;
        Settle(window);
        var presenter = window.ZoomButton.GetVisualDescendants().OfType<Avalonia.Controls.Presenters.ContentPresenter>()
            .First(p => p.Name == "PART_ContentPresenter");
        Assert.True(presenter.Background is null or Avalonia.Media.ISolidColorBrush { Color.A: 0 },
            "the disabled zoom button draws its own background in the status bar");
        window.ZoomButton.IsEnabled = enabled;

        await w.ImportAsync(w.WriteImage("a.png", 320, 200, 200, 60, 40));
        await w.UntilReady(1);
        Settle(window);
        var canvas = window.PreviewCanvas.ViewModel;

        bool panelsBefore = window.LeftPanelArea.IsVisible;
        Press(window, Avalonia.Input.Key.Tab, Avalonia.Input.RawInputModifiers.None, Avalonia.Input.PhysicalKey.Tab);
        Assert.NotEqual(panelsBefore, window.LeftPanelArea.IsVisible);
        Press(window, Avalonia.Input.Key.Tab, Avalonia.Input.RawInputModifiers.None, Avalonia.Input.PhysicalKey.Tab);
        Assert.Equal(panelsBefore, window.LeftPanelArea.IsVisible);

        int presses = 0;
        while (!window.ZoomButton.IsKeyboardFocusWithin && presses < 200)
        {
            Press(window, Avalonia.Input.Key.Tab, Avalonia.Input.RawInputModifiers.Shift, Avalonia.Input.PhysicalKey.Tab);
            presses++;
        }
        output.WriteLine($"Shift+Tab presses to the zoom button: {presses}");
        Assert.True(window.ZoomButton.IsKeyboardFocusWithin, "Shift+Tab does not reach the zoom button");
        Assert.Equal(panelsBefore, window.LeftPanelArea.IsVisible);

        window.PreviewCanvas.FitView();
        Settle(window);
        double fit = canvas.Zoom;
        Press(window, Avalonia.Input.Key.Enter, Avalonia.Input.RawInputModifiers.None, Avalonia.Input.PhysicalKey.Enter);
        Assert.True(window.ZoomMenu.IsOpen, "Enter did not open the zoom menu");
        var items = window.ZoomMenu.Items.OfType<MenuItem>().ToList();
        int steps = 0;
        while (!items[1].IsKeyboardFocusWithin && steps < items.Count + 1)
        {
            Press(window, Avalonia.Input.Key.Down, Avalonia.Input.RawInputModifiers.None, Avalonia.Input.PhysicalKey.ArrowDown);
            steps++;
        }
        output.WriteLine($"Down presses to the 50 % item: {steps}");
        Assert.True(items[1].IsKeyboardFocusWithin, "Down does not reach the 50 % item");
        Press(window, Avalonia.Input.Key.Enter, Avalonia.Input.RawInputModifiers.None, Avalonia.Input.PhysicalKey.Enter);
        Assert.False(window.ZoomMenu.IsOpen);
        Assert.Equal(0.5, canvas.Zoom, 3);
        Assert.NotEqual(fit, canvas.Zoom, 3);
    });

    private static void Press(Window window, Avalonia.Input.Key key, Avalonia.Input.RawInputModifiers modifiers, Avalonia.Input.PhysicalKey physical)
    {
        window.KeyPress(key, modifiers, physical, null);
        window.KeyRelease(key, modifiers, physical, null);
        Settle(window);
    }

    /// <summary>
    /// The status bar names how to use the active tool and follows the language; every hint fits the bar on 1366×768
    /// in Polish and English without being shortened.
    /// </summary>
    [Theory]
    [InlineData("pl")]
    [InlineData("en")]
    public void Status_bar_hint_of_the_active_tool_fits_without_cuts(string language) => WithWindow(language, async (window, w) =>
    {
        await w.ImportAsync(w.WriteImage("a.png", 320, 200, 200, 60, 40));
        await w.UntilReady(1);
        Settle(window);
        Assert.True(window.ToolHintText.IsEffectivelyVisible);
        Assert.Equal(Localizer.Instance["Status_Hint_Select"], window.ToolHintText.Text);
        foreach (var key in new[] { "Status_Hint_Select", "Status_Hint_Curve", "Status_Hint_CurveStrips", "Status_Hint_Brush" })
        {
            window.ToolHintText.Text = Localizer.Instance[key];
            Settle(window);
            var problems = LayoutInspector.FindProblems(window.StatusBarArea);
            Assert.True(problems.Count == 0, $"{key}:\n" + string.Join("\n", problems));
            Assert.False(window.ToolHintText.TextLayout.TextLines.Any(l => l.HasCollapsed), $"{key} is shortened");
            Assert.True(LayoutInspector.RectIn(window.ToolHintText, window)!.Value.Right <= window.ClientSize.Width + 0.75);
            output.WriteLine($"{language} {key}: {window.ToolHintText.Bounds.Width:0} DIP, bar {window.StatusBarArea.Bounds.Width:0} DIP");
        }
        window.Tools!.Active = CanvasToolKind.Select;
        Localizer.Instance.SetCulture(Equals(Localizer.Instance.Culture, Localizer.Polish) ? Localizer.English : Localizer.Polish);
        Settle(window);
        Assert.Equal(Localizer.Instance["Status_Hint_Select"], window.ToolHintText.Text);
        Localizer.Instance.SetCulture(Localizer.English);
    });

    /// <summary>
    /// On 1920×1080 at 125 % and 150 % (the bar is 1536 and 1280 DIP wide) every tool hint fits next to the count of
    /// pieces still being computed, in Polish and English, without being shortened.
    /// </summary>
    [Theory]
    [InlineData("1920x1080-150", "pl")]
    [InlineData("1920x1080-150", "en")]
    [InlineData("1920x1080-125", "pl")]
    [InlineData("1920x1080-125", "en")]
    public void Status_bar_hint_fits_next_to_the_pending_count_on_scaled_screens(string variant, string language) =>
        WithWindow(variant, language, async (window, w) =>
    {
        await w.ImportAsync(w.WriteImage("a.png", 320, 200, 200, 60, 40));
        await w.UntilReady(1);
        Settle(window);
        foreach (var key in new[] { "Status_Hint_Select", "Status_Hint_Curve", "Status_Hint_CurveStrips", "Status_Hint_Brush" })
        {
            // No dispatcher jobs while the count is set: the next canvas frame would report its own count.
            window.ToolHintText.Text = Localizer.Instance[key];
            window.PreviewCanvas.ViewModel.PendingCells = 9999;
            window.UpdateLayout();
            Assert.True(window.PendingValue.IsEffectivelyVisible, "no pending count in the status bar");
            Assert.True(window.ToolHintText.IsEffectivelyVisible, $"{key} is hidden");
            var problems = LayoutInspector.FindProblems(window.StatusBarArea);
            Assert.True(problems.Count == 0, $"{key}:\n" + string.Join("\n", problems));
            Assert.False(window.ToolHintText.TextLayout.TextLines.Any(l => l.HasCollapsed), $"{key} is shortened");
            Assert.True(LayoutInspector.RectIn(window.ToolHintText, window)!.Value.Right <= window.ClientSize.Width + 0.75);
            double gap = window.ToolHintText.Bounds.Left - window.PendingValue.Bounds.Right;
            output.WriteLine($"{variant} {language} {key}: hint {window.ToolHintText.Bounds.Width:0} DIP, "
                + $"pending \"{window.PendingValue.Text}\" {window.PendingValue.Bounds.Width:0} DIP, gap {gap:0} DIP, bar {window.StatusBarArea.Bounds.Width:0} DIP");
            Assert.True(gap >= 0, $"{key} overlaps the pending count");
        }
        window.PreviewCanvas.ViewModel.PendingCells = 0;
        Settle(window);
    });

    /// <summary>
    /// A preview problem takes the free part of the status bar on 1366×768 in Polish: the tool hint, even the longest
    /// one, is hidden while the problem is shown and comes back after it.
    /// </summary>
    [Fact]
    public void Preview_problem_takes_the_place_of_the_tool_hint() => WithWindow("pl", async (window, w) =>
    {
        await w.ImportAsync(w.WriteImage("a.png", 320, 200, 200, 60, 40));
        await w.UntilReady(1);
        Settle(window);
        string longest = new[] { "Status_Hint_Select", "Status_Hint_Curve", "Status_Hint_CurveStrips", "Status_Hint_Brush" }
            .Select(k => Localizer.Instance[k]).MaxBy(t => t.Length)!;
        window.ToolHintText.Text = longest;
        Settle(window);
        Assert.True(window.ToolHintText.IsEffectivelyVisible);

        // No dispatcher jobs while the problem is set: the next canvas frame would report its own (empty) error.
        window.PreviewCanvas.ViewModel.LastError = "draw failed";
        window.UpdateLayout();
        Assert.True(window.PreviewErrorText.IsEffectivelyVisible);
        Assert.False(window.ToolHintText.IsVisible, "the tool hint stays next to the preview problem");
        Assert.False(window.PreviewErrorText.TextLayout.TextLines.Any(l => l.HasCollapsed), "the preview problem is shortened");
        Assert.True(LayoutInspector.RectIn(window.PreviewErrorText, window)!.Value.Right <= window.ClientSize.Width + 0.75);
        var problems = LayoutInspector.FindProblems(window.StatusBarArea);
        Assert.True(problems.Count == 0, string.Join("\n", problems));

        window.PreviewCanvas.ViewModel.LastError = null;
        window.UpdateLayout();
        Assert.False(window.PreviewErrorText.IsVisible);
        Assert.True(window.ToolHintText.IsEffectivelyVisible);
    });

    /// <summary>Maximised window on 1366×768 at 100 % (client minus taskbar and caption, as in <see cref="LayoutTests"/>).</summary>
    private static void WithWindow(string language, Func<MainWindow, ProjectWorld, Task> body) => WithWindow("1366x768", language, body);

    /// <summary>Window on screen <paramref name="variant"/> of <see cref="LayoutTests"/>.</summary>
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
        }
    });

    private static void Settle(Window window)
    {
        Dispatcher.UIThread.RunJobs();
        window.CaptureRenderedFrame()?.Dispose();
        Dispatcher.UIThread.RunJobs();
    }
}
