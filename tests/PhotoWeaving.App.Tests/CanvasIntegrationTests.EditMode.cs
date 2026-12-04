using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using NetVips;
using PhotoWeaving.App.Themes;
using PhotoWeaving.App.ViewModels;
using PhotoWeaving.App.Views;
using PhotoWeaving.Core.Model;
using Collections = PhotoWeaving.Core.Collections;

namespace PhotoWeaving.App.Tests;

/// <summary>Edit modes of the main window: photo (crop of the selected source) and strips, each with its own look.</summary>
public partial class CanvasIntegrationTests
{
    private static readonly BezierPath ModeGuide = new(Collections.ValueList.Of(
        new RelPoint(-0.42, 0.08), new RelPoint(-0.28, -0.2), new RelPoint(-0.1, -0.18), new RelPoint(0.0, 0.0),
        new RelPoint(0.1, 0.18), new RelPoint(0.28, 0.2), new RelPoint(0.42, -0.08)));

    [Fact]
    public void Edit_mode_follows_the_selection_and_styles_the_window() => World.Run(async world =>
    {
        // Starts from A whatever variant the run loaded (PW_EDIT_MODE_VARIANT) and gives that variant back at the end.
        var app = Application.Current!;
        var loaded = EditModeTheme.Current;
        EditModeTheme.Apply(app, EditModeVariant.A);
        var window = world.Open();
        var setId = await ModeSceneAsync(world, 300, 200);
        var panels = window.Panels!;
        panels.Sets.SelectedItem = null;
        window.Project!.Sources.SelectedItem = null;
        world.Settle();
        AssertMode(window, EditMode.None);
        Assert.Null(window.PreviewCanvas.OverlayAccent);
        Assert.Equal(new Thickness(0), window.CanvasModeFrame.BorderThickness);

        window.Project.Sources.SelectedItem = window.Project.Sources.Items[0];
        world.Settle();
        AssertMode(window, EditMode.Photo);
        Assert.Equal(CanvasToolKind.Select, window.Tools!.Active);
        var photo = ModeColour(window, "Pw.ModeA.Photo");
        Assert.Equal(photo, ((ISolidColorBrush)window.PreviewCanvas.OverlayAccent!).Color);
        Assert.Equal(photo, ((ISolidColorBrush)window.CanvasModeFrame.BorderBrush!).Color);
        Assert.Equal(photo, ((ISolidColorBrush)window.RightPanelTitle.Foreground!).Color);

        panels.Sets.Select(setId);
        world.Settle();
        AssertMode(window, EditMode.Strips);
        Assert.Equal(CanvasToolKind.Curve, window.Tools.Active);
        var strips = ModeColour(window, "Pw.ModeA.Strips");
        Assert.NotEqual(photo, strips);
        Assert.Equal(strips, ((ISolidColorBrush)window.PreviewCanvas.OverlayAccent!).Color);
        Assert.Equal(strips, ((ISolidColorBrush)window.RightPanelTitle.Foreground!).Color);

        // Select with the set still selected stays strips; picking a photo afterwards switches back.
        window.Tools.Active = CanvasToolKind.Select;
        world.Settle();
        AssertMode(window, EditMode.Strips);
        window.Project.Sources.SelectedItem = window.Project.Sources.Items[1];
        world.Settle();
        AssertMode(window, EditMode.Photo);

        Assert.Equal(photo, ((ISolidColorBrush)window.PreviewCanvas.OverlayAccent!).Color);
        Assert.Equal(new Thickness(0), window.RightPanelArea.BorderThickness);
        Assert.NotEqual(default, window.RightPanelArea.BoxShadow);
        EditModeTheme.Apply(app, loaded);
    });

    [Theory]
    [InlineData("pl")]
    [InlineData("en")]
    public void Mode_chip_sits_between_the_menu_and_the_tools_without_cuts(string language) => World.Run(async world =>
    {
        var window = world.Open(language);
        var setId = await ModeSceneAsync(world, 300, 200);
        var problems = new List<string>();
        foreach (var (width, height) in new[] { (MainWindow.MinimumClientSize.Width, MainWindow.MinimumClientSize.Height), (1366.0, 705.0) })
        {
            window.Width = width;
            window.Height = height;
            foreach (var photo in new[] { true, false })
            {
                if (photo) window.Project!.Sources.SelectedItem = window.Project.Sources.Items[0];
                else window.Panels!.Sets.Select(setId);
                world.Settle();
                AssertMode(window, photo ? EditMode.Photo : EditMode.Strips);
                var chip = Bounds(window.ModeIndicator, window);
                var menu = Bounds(window.ViewMenu, window);
                var tools = Bounds(window.ToolbarArea, window);
                string name = $"{width}×{height} {(photo ? "photo" : "strips")}";
                if (chip.Left < menu.Right + 8) problems.Add($"{name}: chip {chip} overlaps the last menu item {menu}");
                if (chip.Right > tools.Left) problems.Add($"{name}: chip {chip} overlaps the tools {tools}");
                problems.AddRange(PanelsTests.Real(LayoutInspector.FindProblems(window.TopBar)).Select(p => $"{name}: {p}"));
            }
        }
        Assert.True(problems.Count == 0, $"{language}:\n" + string.Join("\n", problems));
    });

    /// <summary>Whole window 1366×768 (maximised client 1366×705, Polish) in both modes of every variant; saved to the snapshot folder.</summary>
    [Fact]
    [Trait("Category", "Slow")]
    public void Snapshots_of_the_edit_modes() => World.Run(async world =>
    {
        var window = world.Open("pl");
        window.Width = 1366;
        window.Height = 705;
        var setId = await ModeSceneAsync(world, 1200, 800);
        await World.Until(() => window.Project!.Sources.Items.All(i => i.Thumbnail is not null), "thumbnails of 2 sources");
        var app = Application.Current!;
        var loaded = EditModeTheme.Current;
        try
        {
            foreach (var variant in Enum.GetValues<EditModeVariant>())
            {
                EditModeTheme.Apply(app, variant);
                window.Project!.Sources.SelectedItem = window.Project.Sources.Items[0];
                world.Settle();
                AssertMode(window, EditMode.Photo);
                using (var frame = world.Frame())
                    frame.Save(Path.Combine(Ui.SnapshotDir(), $"edit-mode-{variant}-photo.png"), PngBitmapEncoderOptions.Default);
                window.Panels!.Sets.Select(setId);
                world.Settle();
                AssertMode(window, EditMode.Strips);
                Assert.Equal(CanvasToolKind.Curve, window.Tools!.Active);
                using (var frame = world.Frame())
                    frame.Save(Path.Combine(Ui.SnapshotDir(), $"edit-mode-{variant}-strips.png"), PngBitmapEncoderOptions.Default);
                Assert.Null(window.PreviewCanvas.ViewModel.LastError);
            }
        }
        finally
        {
            EditModeTheme.Apply(app, loaded);
            world.Settle();
        }
    });

    /// <summary>Canvas <paramref name="width"/> × <paramref name="height"/> px, two generated photos of that size and one Bézier guide set over both.</summary>
    private static async Task<StripSetId> ModeSceneAsync(World world, int width, int height)
    {
        var vm = world.Vm;
        Assert.True(vm.ApplyEdit(ProjectEdits.SetCanvas(vm.Project, Core.Model.Canvas.TryCreate(width, height).Canvas!)));
        await world.ImportAsync(
            WriteGradient(world, "mode-1.png", width, height, (236, 150, 70), (120, 40, 90)),
            WriteGradient(world, "mode-2.png", width, height, (40, 120, 150), (190, 220, 200)));
        await world.UntilProxies(2);
        var p = vm.Project;
        foreach (var started in p.StripSets.ToList()) p = ProjectEdits.RemoveStripSet(p, started.Id);
        p = ProjectEdits.AddStripSet(p, out var id);
        p = ProjectEdits.SetStripSetSources(p, id, [p.Sources[0].Id, p.Sources[1].Id]);
        p = ProjectEdits.SetStripSetGeometry(p, id, new BezierGuideGeometry(20, ModeGuide));
        Assert.True(vm.ApplyEdit(p));
        world.Settle();
        return id;
    }

    /// <summary>Diagonal gradient from <paramref name="from"/> to <paramref name="to"/> with soft rings, so the photos read as pictures.</summary>
    private static string WriteGradient(World world, string name, int width, int height, (byte R, byte G, byte B) from, (byte R, byte G, byte B) to)
    {
        var path = world.WriteImage(name, 0, 0, 0, width, height);
        using var xyz = NetVips.Image.Xyz(width, height);
        using var t = (xyz[0] / (double)width + xyz[1] / (double)height) / 2.0;
        using var dx = xyz[0] - width * 0.35;
        using var dy = xyz[1] - height * 0.4;
        using var ring = ((dx * dx + dy * dy).Pow(0.5) * (720.0 / Math.Max(width, height))).Sin() * 18.0;
        var bands = new[] { (from.R, to.R), (from.G, to.G), (from.B, to.B) }
            .Select(c => t * (c.Item2 - c.Item1) + c.Item1 + ring)
            .ToArray();
        using var rgb = bands[0].Bandjoin(bands[1], bands[2]).Cast(Enums.BandFormat.Uchar);
        foreach (var b in bands) b.Dispose();
        rgb.Pngsave(path, compression: 6);
        return path;
    }

    private static void AssertMode(MainWindow window, EditMode mode)
    {
        Assert.Equal(mode, window.Tools!.Mode);
        Assert.Equal(mode, window.EditMode);
        Assert.Equal(mode == EditMode.Photo, window.Classes.Contains("editPhoto"));
        Assert.Equal(mode == EditMode.Strips, window.Classes.Contains("editStrips"));
        Assert.Equal(mode != EditMode.None, window.ModeIndicator.IsVisible);
        Assert.Equal(mode == EditMode.Photo, window.ModePhotoText.IsVisible);
        Assert.Equal(mode == EditMode.Strips, window.ModeStripsText.IsVisible);
    }

    private static Color ModeColour(Window window, string key) =>
        window.TryFindResource(key, out var value) && value is ISolidColorBrush brush ? brush.Color
            : throw new InvalidOperationException($"No brush {key}.");

    private static Rect Bounds(Control control, Visual root) =>
        new(control.TranslatePoint(new Point(0, 0), root) ?? throw new InvalidOperationException("Not in the window."), control.Bounds.Size);
}
