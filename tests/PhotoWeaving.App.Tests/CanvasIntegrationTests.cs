using System.Diagnostics;
using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Automation;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Avalonia.VisualTree;
using NetVips;
using PhotoWeaving.App.Localization;
using PhotoWeaving.App.ViewModels;
using PhotoWeaving.App.Views;
using PhotoWeaving.Core.Files;
using PhotoWeaving.Core.Model;

namespace PhotoWeaving.App.Tests;

/// <summary>
/// The main window canvas fed by the open project and the source proxies, with the status bar.
/// Scenes stay small (canvas 300×200 or 160×100 px shown at 100 %): the raster preview redraws on every captured frame.
/// </summary>
public partial class CanvasIntegrationTests
{
    private const int ImageWidth = 300;
    private const int ImageHeight = 200;

    [Fact]
    public void Imported_sources_reach_the_canvas_and_undoing_the_import_empties_it() => World.Run(async world =>
    {
        var red = world.WriteImage("red.png", 220, 30, 30);
        var blue = world.WriteImage("blue.png", 30, 30, 220);
        var window = world.Open();

        await world.ImportAsync(red, blue);
        await world.UntilProxies(2);
        Assert.All(world.Scene.Sources.Values, i => Assert.True(((ProxySourceImage)i).MatchesWorkingSpace));
        var p = world.Vm.Project;
        var next = ProjectEdits.AddStripSet(p, out var a);
        next = ProjectEdits.AddStripSet(next, out var b);
        next = ProjectEdits.SetStripSetSources(next, a, [p.Sources[0].Id]);
        next = ProjectEdits.SetStripSetSources(next, b, [p.Sources[1].Id]);
        Assert.True(world.Vm.ApplyEdit(next));
        world.ActualSize();

        var centre = world.CentrePixel();
        Assert.True(IsSourceColour(centre), $"centre {centre:X8} is not a source colour");
        Assert.Null(window.PreviewCanvas.ViewModel.LastError);

        var before = world.FrameBytes();
        Assert.True(world.Vm.ApplyEdit(ProjectEdits.SetStripSetWidth(world.Vm.Project, a, new RelLength(0.2))));
        world.Settle();
        Assert.NotEqual(before, world.FrameBytes());

        Assert.True(world.Vm.Undo());
        Assert.True(world.Vm.Undo());
        Assert.True(world.Vm.Undo());
        Assert.Empty(world.Vm.Project.Sources);
        Assert.Empty(world.Scene.Sources);
        Assert.Equal((ProjectViewModel.DefaultCanvasWidthPx, ProjectViewModel.DefaultCanvasHeightPx),
            (window.PreviewCanvas.ViewModel.CanvasWidthPx, window.PreviewCanvas.ViewModel.CanvasHeightPx));
        centre = world.CentrePixel();
        Assert.False(IsSourceColour(centre), $"centre {centre:X8} still shows a source after undo");

        Assert.True(world.Vm.Redo());
        Assert.True(world.Vm.Redo());
        await world.UntilProxies(2);
        world.ActualSize();
        Assert.True(IsSourceColour(world.CentrePixel()), "redo did not bring the sources back");
    });

    [Fact]
    public void Status_bar_shows_zoom_and_canvas_size_in_both_languages_and_view_shortcuts_work() => World.Run(async world =>
    {
        var window = world.Open();
        Assert.True(world.Vm.ApplyEdit(ProjectEdits.SetCanvas(world.Vm.Project, Core.Model.Canvas.TryCreate(300, 200).Canvas!)));
        await world.ImportAsync(world.WriteImage("red.png", 220, 30, 30));
        await world.UntilProxies(1);
        world.Settle();

        world.Press(MainWindow.ActualSizeGesture);
        Assert.Equal(1.0, window.PreviewCanvas.ViewModel.Zoom, 6);
        Assert.Equal("100%", window.ZoomValue.Text);
        Assert.Equal("300 × 200 px", window.CanvasSizeValue.Text);

        world.Press(MainWindow.FitViewGesture);
        var zoom = window.PreviewCanvas.ViewModel.Zoom;
        Assert.True(zoom > 1.5, $"fit zoom {zoom}");
        Assert.Equal(string.Format(CultureInfo.GetCultureInfo("en"), "{0:0.#}%", zoom * 100), window.ZoomValue.Text);
        Assert.Equal("Zoom", StatusLabel(window, 0));
        Assert.Equal("Size", StatusLabel(window, 1));

        Localizer.Instance.SetCulture(Localizer.Polish);
        world.Settle();
        Assert.Equal(string.Format(CultureInfo.GetCultureInfo("pl"), "{0:0.#}%", zoom * 100), window.ZoomValue.Text);
        Assert.Equal("300 × 200 px", window.CanvasSizeValue.Text);
        Assert.Equal("Wymiary", StatusLabel(window, 1));
        Assert.Equal("Dopasuj widok", window.ViewFitItem.Header);

        Assert.False(window.PendingValue.IsVisible);
        window.PreviewCanvas.ViewModel.PendingCells = 3;
        Assert.True(window.PendingValue.IsVisible);
        Assert.Equal("Wyostrzanie podglądu… (3)", window.PendingValue.Text);
        window.PreviewCanvas.ViewModel.PendingCells = 0;
        Assert.False(window.PendingValue.IsVisible);

        world.Press(new KeyGesture(Key.NumPad1, KeyModifiers.Control));
        Assert.Equal("100%", window.ZoomValue.Text);
    });

    /// <summary>
    /// Ctrl+- and Ctrl++ (also on the numeric keypad) walk the zoom steps 50, 100 and 200 % from the keyboard and stop
    /// at the ends; Ctrl+0 and Ctrl+1 keep fitting the view and showing 100 %.
    /// </summary>
    [Fact]
    public void Ctrl_plus_and_minus_reach_50_and_200_percent() => World.Run(async world =>
    {
        var window = world.Open();
        Assert.True(world.Vm.ApplyEdit(ProjectEdits.SetCanvas(world.Vm.Project, Core.Model.Canvas.TryCreate(3600, 2400).Canvas!)));
        await world.ImportAsync(world.WriteImage("red.png", 220, 30, 30));
        await world.UntilProxies(1);
        world.Settle();
        var canvas = window.PreviewCanvas.ViewModel;

        world.Press(MainWindow.ActualSizeGesture);
        world.Press(MainWindow.ZoomOutGesture);
        Assert.Equal(0.5, canvas.Zoom, 6);
        Assert.Equal("50%", window.ZoomValue.Text);
        world.Press(MainWindow.ZoomOutGesture);
        Assert.Equal(0.5, canvas.Zoom, 6);

        world.Press(MainWindow.ZoomInGesture);
        Assert.Equal(1.0, canvas.Zoom, 6);
        world.Press(new KeyGesture(Key.Add, KeyModifiers.Control));
        Assert.Equal(2.0, canvas.Zoom, 6);
        Assert.Equal("200%", window.ZoomValue.Text);
        world.Press(MainWindow.ZoomInGesture);
        Assert.Equal(2.0, canvas.Zoom, 6);
        world.Press(new KeyGesture(Key.Subtract, KeyModifiers.Control));
        Assert.Equal(1.0, canvas.Zoom, 6);

        world.Press(MainWindow.FitViewGesture);
        double fit = canvas.Zoom;
        Assert.True(fit < 0.5, $"fit zoom {fit}");
        world.Press(MainWindow.ZoomOutGesture);
        Assert.Equal(fit, canvas.Zoom, 6);
        world.Press(MainWindow.ZoomInGesture);
        Assert.Equal(0.5, canvas.Zoom, 6);
        world.Press(MainWindow.ActualSizeGesture);
        Assert.Equal(1.0, canvas.Zoom, 6);
    });

    /// <summary>Client area of a maximised window: screen / scaling minus taskbar (40 DIP) and caption (23 DIP), as in <see cref="LayoutTests"/>.</summary>
    private static readonly (string Name, int Width, int Height, double Scaling)[] Screens =
    [
        ("1366x768", 1366, 768, 1.0),
        ("1920x1080", 1920, 1080, 1.0),
        ("1920x1080-125", 1920, 1080, 1.25),
        ("1920x1080-150", 1920, 1080, 1.5),
    ];

    [Theory]
    [InlineData("pl")]
    [InlineData("en")]
    public void Window_with_a_full_project_fits_every_target_screen_without_cuts(string language) => World.Run(async world =>
    {
        var window = world.Open(language);
        await world.ImportAsync(Enumerable.Range(1, 4).Select(i => world.WriteImage($"zdjecie-{i}.png", (byte)(60 * i), 90, 200, 160, 100)).ToArray());
        await world.UntilProxies(4);
        var p = world.Vm.Project;
        foreach (var started in p.StripSets.ToList()) p = ProjectEdits.RemoveStripSet(p, started.Id);
        var sets = new List<StripSetId>();
        for (var i = 0; i < ProjectLimits.MaxStripSets; i++)
        {
            p = ProjectEdits.AddStripSet(p, out var id);
            p = ProjectEdits.SetStripSetSources(p, id, [p.Sources[i].Id]);
            sets.Add(id);
        }
        Assert.True(world.Vm.ApplyEdit(p));
        window.Panels!.Sets.Select(sets[0]);
        Assert.IsType<StripSetInspectorViewModel>(window.Panels.Content);
        world.ActualSize();
        await World.Until(() => window.Project!.Sources.Items.All(i => i.Thumbnail is not null), "thumbnails of 4 sources");

        var problems = new List<string>();
        foreach (var (name, width, height, scaling) in Screens)
        {
            var client = new Size(width / scaling, height / scaling - 40 - 23);
            window.SetRenderScaling(scaling);
            window.Width = client.Width;
            window.Height = client.Height;
            world.Settle();
            // headless resize rounds the client to whole device pixels (≤ 0.8 DIP at 125 %)
            Assert.Equal(client.Width, window.ClientSize.Width, 1.0);
            Assert.Equal(client.Height, window.ClientSize.Height, 1.0);
            using (var frame = world.Frame())
                frame.Save(Path.Combine(Ui.SnapshotDir(), $"INT-{name}-{language}.png"), PngBitmapEncoderOptions.Default);

            // Right panel content scrolls: checked in its own box, the rest of the window with it hidden (as PanelsTests).
            var scroll = window.RightPanelSlot.GetVisualDescendants().OfType<ScrollViewer>().Single(v => v.Name == "InspectorScroll");
            var content = (Control)scroll.Content!;
            problems.AddRange(PanelsTests.Real(LayoutInspector.FindProblems(content, out int inner)).Select(x => $"{name} (panel): {x}"));
            content.IsVisible = false;
            world.Settle();
            problems.AddRange(PanelsTests.Real(LayoutInspector.FindProblems(window, out int outer)).Select(x => $"{name}: {x}"));
            content.IsVisible = true;
            Assert.True(inner >= 8 && outer >= 20, $"{name}: only {inner} + {outer} texts inspected");
            Assert.Equal(4, window.Project!.Sources.Items.Count);
            var (list, listScroll) = SourceList(window);
            Assert.True(listScroll.Extent.Height <= listScroll.Viewport.Height + 0.5,
                $"{name}: the list of 4 sources scrolls ({listScroll.Extent.Height:0.#} > {listScroll.Viewport.Height:0.#})");
            Assert.All(list.GetVisualDescendants().OfType<Border>().Where(b => b.Name == "ThumbnailFrame"),
                b => Assert.Equal(new Size(32, 32), b.Bounds.Size));
            Assert.Null(window.PreviewCanvas.ViewModel.LastError);
        }
        Assert.True(problems.Count == 0, $"{language}:\n" + string.Join("\n", problems));
    });

    [Theory]
    [InlineData("1366x768")]
    [InlineData("min")]
    public void Taller_source_rows_scroll_inside_the_list_and_removing_stays_reachable(string variant) => World.Run(async world =>
    {
        var window = world.Open("pl");
        LayoutTests.ShowOn(window, variant);
        await world.ImportAsync(Enumerable.Range(1, 4).Select(i => world.WriteImage($"zdjecie-{i}.png", (byte)(60 * i), 90, 200)).ToArray());
        await world.UntilProxies(4);
        world.Settle();
        var (list, scroll) = SourceList(window);
        double fourRows = list.Bounds.Height;
        // Both lists are as tall as their rows and the free space lies below the sets section.
        var setList = window.LeftPanelSlot.GetVisualDescendants().OfType<ListBox>().Single(l => l.Name == "SetList");
        var setScroll = setList.GetVisualDescendants().OfType<ScrollViewer>().First();
        Assert.True(Math.Abs(scroll.Extent.Height - scroll.Viewport.Height) <= 0.5, "The source list is not as tall as its rows");
        Assert.True(Math.Abs(setScroll.Extent.Height - setScroll.Viewport.Height) <= 0.5, "The set list is not as tall as its rows");
        var panel = window.LeftPanelSlot.GetVisualDescendants().OfType<Control>().Single(c => c.Name == "LeftPanelRoot");
        var setsSlot = window.LeftPanelSlot.GetVisualDescendants().OfType<Control>().Single(c => c.Name == "SetsSlot");
        double free = panel.Bounds.Height - setsSlot.TranslatePoint(new Point(0, setsSlot.Bounds.Height), panel)!.Value.Y;
        Assert.True(free > (variant == "min" ? 0 : 100), $"Only {free:0.#} DIP free below the sets section");

        foreach (var item in world.Vm.Sources.Items) item.Warning = SourceWarning.ChangedSinceSave;
        world.Settle();
        Assert.True(scroll.Extent.Height > scroll.Viewport.Height + 1, "Rows with warnings do not scroll inside the list");
        Assert.True(list.Bounds.Height > fourRows + 1, $"The list did not grow with its rows ({fourRows:0.#} -> {list.Bounds.Height:0.#})");
        Assert.Empty(PanelsTests.ListProblems(window, "SourceList"));
        Assert.True(Math.Abs(setScroll.Extent.Height - setScroll.Viewport.Height) <= 0.5, "The set list lost rows to the source list");

        var remove = window.LeftPanelSlot.GetVisualDescendants().OfType<Button>().Single(b => b.Name == "RemoveSourceButton");
        Assert.Equal(Localizer.Instance["Sources_RemoveName"], AutomationProperties.GetName(remove));
        // Both remove buttons stand right under their own list, at the same distance.
        var buttons = window.LeftPanelSlot.GetVisualDescendants().OfType<Button>().ToList();
        var removeSet = buttons.Single(b => b.Name == "RemoveSetButton");
        Assert.Equal(Localizer.Instance["Sets_RemoveName"], AutomationProperties.GetName(removeSet));
        double Gap(Control under, Control above) =>
            under.TranslatePoint(default, window)!.Value.Y - above.TranslatePoint(new Point(0, above.Bounds.Height), window)!.Value.Y;
        Assert.True(Math.Abs(Gap(remove, list) - Gap(removeSet, setList)) <= 0.5,
            $"Remove buttons sit {Gap(remove, list):0.#} and {Gap(removeSet, setList):0.#} DIP under their lists");
        Assert.True(Gap(remove, list) is >= 0 and <= 8, $"Remove photo sits {Gap(remove, list):0.#} DIP under the list");
        Assert.Same(world.Vm.Sources.RemoveSelectedCommand, remove.Command);
        var bottom = remove.TranslatePoint(new Point(0, remove.Bounds.Height), window)!.Value.Y;
        Assert.True(bottom <= window.ClientSize.Height, $"Remove button ends at {bottom:0.#} below the window");
        var setBottom = removeSet.TranslatePoint(new Point(0, removeSet.Bounds.Height), window)!.Value.Y;
        Assert.True(setBottom <= window.ClientSize.Height, $"Remove set button ends at {setBottom:0.#} below the window");
        Assert.True(remove.IsEffectivelyVisible && removeSet.IsEffectivelyVisible);
        Assert.False(remove.IsEffectivelyEnabled);
        world.Vm.Sources.SelectedItem = world.Vm.Sources.Items[0];
        world.Settle();
        Assert.True(remove.IsEffectivelyEnabled);
    });

    /// <summary>
    /// In the smallest window with four photos carrying warnings, the full set list (four sets and Ribbons) scrolls inside
    /// itself with a visible scroll bar, and both remove buttons stay in the window.
    /// </summary>
    [Fact]
    public void A_scrolling_set_list_shows_its_scroll_bar_and_both_remove_buttons() => World.Run(async world =>
    {
        var window = world.Open("pl");
        LayoutTests.ShowOn(window, "min");
        await world.ImportAsync(Enumerable.Range(1, 4).Select(i => world.WriteImage($"zdjecie-{i}.png", (byte)(60 * i), 90, 200)).ToArray());
        await world.UntilProxies(4);
        var p = world.Vm.Project;
        while (ProjectEdits.CanAddStripSet(p)) p = ProjectEdits.AddStripSet(p, out _);
        p = ProjectEdits.AddBezierStrip(p, StripSet.DefaultWidth, p.Sources[0].Id, out _);
        Assert.True(world.Vm.ApplyEdit(p));
        foreach (var item in world.Vm.Sources.Items) item.Warning = SourceWarning.ChangedSinceSave;
        world.Settle();

        var setList = window.LeftPanelSlot.GetVisualDescendants().OfType<ListBox>().Single(l => l.Name == "SetList");
        var setScroll = setList.GetVisualDescendants().OfType<ScrollViewer>().First();
        Assert.Equal(ProjectLimits.MaxStripSets + 1, window.Panels!.Sets.Items.Count);
        Assert.True(setScroll.Extent.Height > setScroll.Viewport.Height + 1,
            $"The set list does not scroll ({setScroll.Extent.Height:0.#} of {setScroll.Viewport.Height:0.#} DIP)");
        Assert.Empty(PanelsTests.ListProblems(window, "SetList"));
        Assert.Empty(PanelsTests.ListProblems(window, "SourceList"));
        foreach (var name in new[] { "RemoveSourceButton", "RemoveSetButton" })
        {
            var remove = window.LeftPanelSlot.GetVisualDescendants().OfType<Button>().Single(b => b.Name == name);
            var bottom = remove.TranslatePoint(new Point(0, remove.Bounds.Height), window)!.Value.Y;
            Assert.True(remove.IsEffectivelyVisible && remove.Bounds.Height >= 1, $"{name} is hidden");
            Assert.True(bottom <= window.ClientSize.Height + 0.5, $"{name} ends at {bottom:0.#}, below the window");
        }
    });

    /// <summary>Rows of both lists are announced by their text, not by the name of their view model class.</summary>
    [Fact]
    public void List_rows_are_named_by_their_text() => World.Run(async world =>
    {
        var window = world.Open("en");
        await world.ImportAsync(world.WriteImage("alpha.png", 200, 90, 30), world.WriteImage("beta.png", 30, 90, 200));
        await world.UntilProxies(2);
        world.Settle();
        var sep = Localizer.Instance["List_Separator"];

        var (list, _) = SourceList(window);
        foreach (var item in world.Vm.Sources.Items)
        {
            var name = AutomationProperties.GetName((Control)list.ContainerFromItem(item)!);
            Assert.Equal(item.AccessibleName, name);
            Assert.StartsWith(item.FileName + sep + item.StateText, name);
        }
        var first = world.Vm.Sources.Items[0];
        first.Warning = SourceWarning.ChangedSinceSave;
        world.Settle();
        Assert.EndsWith(sep + first.WarningText, AutomationProperties.GetName((Control)list.ContainerFromItem(first)!));

        var setList = window.LeftPanelSlot.GetVisualDescendants().OfType<ListBox>().Single(l => l.Name == "SetList");
        var sets = window.Panels!.Sets.Items;
        Assert.NotEmpty(sets);
        foreach (var item in sets)
            Assert.Equal(item.Title + sep + item.Detail, AutomationProperties.GetName((Control)setList.ContainerFromItem(item)!));
    });

    /// <summary>
    /// The second line of a set row names type, angle and photos across the whole row; a long photo name is shortened
    /// with an ellipsis and the row tooltip shows the whole text. The rename button stays on the title line.
    /// </summary>
    [Theory]
    [InlineData("pl")]
    [InlineData("en")]
    public void Set_detail_line_names_the_photos_and_shortens_on_purpose(string language) => World.Run(async world =>
    {
        var window = world.Open(language);
        LayoutTests.ShowOn(window, "1366x768");
        await world.ImportAsync(world.WriteImage("alfa.png", 200, 90, 30),
            world.WriteImage("a-rather-long-name-of-a-photo-file.png", 30, 90, 200));
        await world.UntilProxies(2);
        var p = world.Vm.Project;
        foreach (var started in p.StripSets.ToList()) p = ProjectEdits.RemoveStripSet(p, started.Id);
        p = ProjectEdits.AddStripSet(p, out var shortId);
        p = ProjectEdits.SetStripSetSources(p, shortId, [p.Sources[0].Id]);
        p = ProjectEdits.AddStripSet(p, out var longId);
        p = ProjectEdits.SetStripSetSources(p, longId, [p.Sources[1].Id]);
        p = ProjectEdits.AddStripSet(p, out var noneId);
        p = ProjectEdits.SetStripSetSources(p, noneId, []);
        Assert.True(world.Vm.ApplyEdit(p));
        window.Panels!.Sets.Select(longId);
        world.Settle();

        var sets = window.Panels.Sets.Items;
        var setList = window.LeftPanelSlot.GetVisualDescendants().OfType<ListBox>().Single(l => l.Name == "SetList");
        Control Row(StripSetId id) => (Control)setList.ContainerFromItem(sets.Single(i => i.Id == id))!;
        TextBlock DetailText(StripSetId id) =>
            Row(id).GetVisualDescendants().OfType<TextBlock>().Single(t => t.Name == LayoutInspector.SetDetailName);
        Assert.EndsWith(" · alfa.png", DetailText(shortId).Text);
        Assert.EndsWith(" · " + Localizer.Instance["Set_PhotoNone"], DetailText(noneId).Text);

        var shortened = DetailText(longId);
        Assert.EndsWith(" · a-rather-long-name-of-a-photo-file.png", shortened.Text);
        Assert.Equal(TextTrimming.CharacterEllipsis, shortened.TextTrimming);
        Assert.True(shortened.TextLayout.TextLines[0].HasCollapsed, "the long photo name must be shortened");
        Assert.Equal(sets.Single(i => i.Id == longId).AccessibleName, ToolTip.GetTip(Row(longId)));
        Assert.True(LayoutInspector.TrimmedOnPurpose(shortened));
        // The detail line spans the row: it is as wide as the title line with the rename button.
        var pencil = Row(longId).GetVisualDescendants().OfType<Button>().Single(b => b.Name == "RenameSetButton");
        Assert.Equal(1, pencil.Opacity);
        // The button overhangs the title line; its icon stays above the detail line.
        var icon = pencil.GetVisualDescendants().OfType<PathIcon>().Single();
        var iconBottom = icon.TranslatePoint(new Point(0, icon.Bounds.Height), window)!.Value.Y;
        Assert.True(iconBottom <= shortened.TranslatePoint(default, window)!.Value.Y + 0.5, "the rename icon reaches the detail line");
        var pencilRight = pencil.TranslatePoint(new Point(pencil.Bounds.Width, 0), window)!.Value.X;
        var detailRight = shortened.TranslatePoint(new Point(shortened.Bounds.Width, 0), window)!.Value.X;
        Assert.True(Math.Abs(pencilRight - detailRight) <= 0.5, $"the detail line ends at {detailRight:0.#}, the row at {pencilRight:0.#}");

        var problems = PanelsTests.Real(LayoutInspector.FindProblems(setList)).ToList();
        Assert.True(problems.Count == 0, string.Join("\n", problems));
    });

    // ---- helpers ----

    private static (ListBox List, ScrollViewer Scroll) SourceList(MainWindow window)
    {
        var list = window.LeftPanelSlot.GetVisualDescendants().OfType<ListBox>().Single(l => l.Name == "SourceList");
        return (list, list.GetVisualDescendants().OfType<ScrollViewer>().First());
    }

    /// <summary>Red or blue test source (BGRA or RGBA order): one strong channel among R/B, weak green.</summary>
    private static bool IsSourceColour(uint pixel)
    {
        int c0 = (int)(pixel & 0xFF), c1 = (int)((pixel >> 8) & 0xFF), c2 = (int)((pixel >> 16) & 0xFF);
        return Math.Max(c0, c2) > 150 && c1 < 80;
    }

    /// <summary>Label text before the value at <paramref name="index"/> in the status bar (zoom, canvas size, cache).</summary>
    private static string? StatusLabel(MainWindow window, int index)
    {
        var panel = (Panel)window.StatusBarArea.Child!;
        return panel.Children.OfType<TextBlock>().Where(t => !t.Classes.Contains("value")).ElementAt(index).Text;
    }

    private sealed class World : IAsyncDisposable
    {
        private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("pw-int-");
        private MainWindow? _window;

        private World()
        {
            Vm = new ProjectViewModel(AppSettings.Defaults(Path.Combine(_root.FullName, "app")), Dialogs);
        }

        public ProjectViewModel Vm { get; }

        public PickDialogs Dialogs { get; } = new();

        public MainWindow Window => _window ?? throw new InvalidOperationException("Open the window first.");

        public ProjectCanvasScene Scene => Window.CanvasScene!;

        /// <summary>Flat RGB PNG of <see cref="ImageWidth"/> × <see cref="ImageHeight"/>, untagged (assumed sRGB).</summary>
        public string WriteImage(string name, byte r, byte g, byte b, int width = ImageWidth, int height = ImageHeight)
        {
            var path = Path.Combine(_root.FullName, name);
            using var image = (NetVips.Image.Black(width, height, bands: 3) + new double[] { r, g, b })
                .Cast(Enums.BandFormat.Uchar);
            image.Pngsave(path, compression: 1);
            return path;
        }

        /// <summary>Main window with the project attached, smallest allowed client size at 100 %.</summary>
        public MainWindow Open(string language = "en")
        {
            Localizer.Instance.SetCulture(CultureInfo.GetCultureInfo(language));
            _window = new MainWindow { Width = MainWindow.MinimumClientSize.Width, Height = MainWindow.MinimumClientSize.Height };
            _window.AttachProject(Vm);
            _window.Show();
            Settle();
            return _window;
        }

        public async Task ImportAsync(params string[] files)
        {
            Dialogs.SourceFiles = files;
            await Vm.Sources.ImportAsync();
        }

        public Task UntilProxies(int count) => Until(
            () => Scene.Sources.Count == count && Vm.Project.Sources.Count == count,
            $"{count} proxies in the canvas scene (now {Scene.Sources.Count})");

        /// <summary>100 %: the 300×200 px canvas covers 300×200 device px.</summary>
        public void ActualSize()
        {
            Window.PreviewCanvas.ActualSize();
            Settle();
        }

        public uint CentrePixel()
        {
            var canvas = Window.PreviewCanvas;
            var size = Vm.Project.Canvas;
            var point = canvas.CanvasToScreen(new Point(size.WidthPx / 2.0, size.HeightPx / 2.0));
            var inWindow = canvas.TranslatePoint(point, Window) ?? throw new InvalidOperationException("Canvas not in window.");
            using var frame = Frame();
            var scaling = Window.RenderScaling;
            return Pixel(frame, (int)(inWindow.X * scaling), (int)(inWindow.Y * scaling));
        }

        public void Press(KeyGesture gesture)
        {
            var modifiers = gesture.KeyModifiers.HasFlag(KeyModifiers.Control) ? RawInputModifiers.Control : RawInputModifiers.None;
            Window.KeyPress(gesture.Key, modifiers, PhysicalKey.None, null);
            Window.KeyRelease(gesture.Key, modifiers, PhysicalKey.None, null);
            Settle();
        }

        public byte[] FrameBytes()
        {
            using var frame = Frame();
            using var fb = frame.Lock();
            var bytes = new byte[fb.RowBytes * fb.Size.Height];
            System.Runtime.InteropServices.Marshal.Copy(fb.Address, bytes, 0, bytes.Length);
            return bytes;
        }

        public WriteableBitmap Frame()
        {
            var frame = Window.CaptureRenderedFrame() ?? throw new InvalidOperationException("No frame.");
            Dispatcher.UIThread.RunJobs();
            return frame;
        }

        public void Settle()
        {
            Dispatcher.UIThread.RunJobs();
            Window.CaptureRenderedFrame()?.Dispose();
            Dispatcher.UIThread.RunJobs();
        }

        private static uint Pixel(WriteableBitmap frame, int x, int y)
        {
            using var fb = frame.Lock();
            return (uint)System.Runtime.InteropServices.Marshal.ReadInt32(fb.Address + y * fb.RowBytes + x * 4);
        }

        public static async Task Until(Func<bool> condition, string what, int timeoutMs = 20000)
        {
            var watch = Stopwatch.StartNew();
            while (!condition())
            {
                if (watch.ElapsedMilliseconds > timeoutMs) Assert.Fail($"Timed out after {timeoutMs} ms waiting for: {what}");
                await Task.Delay(10);
            }
        }

        public async ValueTask DisposeAsync()
        {
            _window?.Close();
            await Vm.DisposeAsync();
            Localizer.Instance.SetCulture(Localizer.English);
            for (var attempt = 0; ; attempt++)
            {
                try
                {
                    _root.Delete(recursive: true);
                    return;
                }
                catch (IOException) when (attempt < 20)
                {
                    await Task.Delay(50);
                }
            }
        }

        public static void Run(Func<World, Task> body)
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            HeadlessUnitTestSession.GetOrStartForAssembly(typeof(World).Assembly)
                .Dispatch(async () =>
                {
                    var world = new World();
                    try
                    {
                        await body(world);
                    }
                    finally
                    {
                        await world.DisposeAsync();
                    }
                    return true;
                }, cts.Token)
                .GetAwaiter().GetResult();
        }
    }

    private sealed class PickDialogs : IProjectDialogs
    {
        public IReadOnlyList<string> SourceFiles { get; set; } = [];

        public Task<string?> PickProjectToOpenAsync() => Task.FromResult<string?>(null);
        public Task<string?> PickProjectToSaveAsync(string suggestedFileName) => Task.FromResult<string?>(null);
        public Task<IReadOnlyList<string>> PickSourceFilesAsync() => Task.FromResult(SourceFiles);
        public Task<string?> PickRelinkTargetAsync(string missingPath) => Task.FromResult<string?>(null);
        public Task<SaveChangesAnswer> AskSaveChangesAsync(string projectName) => Task.FromResult(SaveChangesAnswer.Discard);
        public Task<RecoveryAnswer> AskRecoverAsync(RecoveryCandidate candidate) => Task.FromResult(RecoveryAnswer.Later);
        public Task ShowMessageAsync(string title, string message) => Task.CompletedTask;
        public Task<string?> PickExportFolderAsync(string currentFolder) => Task.FromResult<string?>(null);
        public Task<string?> PickCacheDirectoryAsync(string currentDirectory) => Task.FromResult<string?>(null);
        public Task<bool> ConfirmOverwriteAsync(IReadOnlyList<string> fileNames) => Task.FromResult(false);
        public Task<bool> ConfirmClearUnusedCacheAsync() => Task.FromResult(false);
    }
}
