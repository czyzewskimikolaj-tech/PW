using System.Globalization;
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
