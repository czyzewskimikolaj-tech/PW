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
using PhotoWeaving.Core.Geometry;
using PhotoWeaving.Core.Model;
using PhotoWeaving.Render.Reference;
using PhotoWeaving.Render.Sources;
using Xunit.Abstractions;

namespace PhotoWeaving.App.Tests;

/// <summary>Placement of the selected source from the right panel, small scenes.</summary>
public sealed class SourceInspectorTests(ITestOutputHelper output)
{
    private const double Eps = 1e-6;

    [Fact]
    public void Selecting_a_source_shows_its_panel_and_excludes_a_set_selection() => WithPanels(300, 200, 400, 300, (vm, panels, id) =>
    {
        vm.ApplyEdit(p => ProjectEdits.AddStripSet(p, out _));
        var source = Select(vm, panels, id);
        Assert.Equal(id, panels.SelectedSourceId);

        panels.Sets.Select(vm.Project.StripSets[0].Id);
        Assert.IsType<StripSetInspectorViewModel>(panels.Content);
        Assert.Null(vm.Sources.SelectedItem);

        Assert.Same(source, Select(vm, panels, id));
        Assert.Null(panels.Sets.SelectedItem);

        vm.ApplyEdit(p => ProjectEdits.RemoveSource(p, id));
        Assert.True(panels.IsCanvasShown);
        Assert.Null(panels.SelectedSourceId);
    });

    [Fact]
    public void Fill_covers_the_whole_canvas_after_rotation() => WithPanels(300, 200, 400, 300, (vm, panels, id) =>
    {
        var source = Select(vm, panels, id);
        source.Rotation.FieldValue = 30m;
        source.X.FieldValue = 40m;
        source.FillCommand.Execute(null);

        var s = vm.Project.Sources[0];
        Assert.Equal(30, s.Transform.RotationDeg);
        Assert.Equal(RelPoint.Zero, s.Transform.Offset);
        var toSource = Framing.SourceToCanvas(vm.Project.Canvas, s).Inverse();
        double w = vm.Project.Canvas.WidthPx, h = vm.Project.Canvas.HeightPx;
        double slack = double.MaxValue;
        foreach (var (x, y) in new[] { (0.0, 0.0), (w, 0.0), (0.0, h), (w, h) })
        {
            var (u, v) = toSource.Apply(x, y);
            Assert.InRange(u, -Eps, s.WidthPx + Eps);
            Assert.InRange(v, -Eps, s.HeightPx + Eps);
            slack = Math.Min(slack, Math.Min(Math.Min(u, s.WidthPx - u), Math.Min(v, s.HeightPx - v)));
        }
        Assert.True(slack < 1e-6, $"Fill is not the smallest covering scale (slack {slack} px)");
    });

    [Fact]
    public void Fit_keeps_the_whole_source_inside_the_canvas_after_rotation() => WithPanels(300, 200, 400, 300, (vm, panels, id) =>
    {
        var source = Select(vm, panels, id);
        source.Rotation.FieldValue = -35m;
        source.FitCommand.Execute(null);

        var s = vm.Project.Sources[0];
        Assert.Equal(-35, s.Transform.RotationDeg);
        var toCanvas = Framing.SourceToCanvas(vm.Project.Canvas, s);
        double w = vm.Project.Canvas.WidthPx, h = vm.Project.Canvas.HeightPx;
        double slack = double.MaxValue;
        foreach (var (x, y) in new[] { (0.0, 0.0), (s.WidthPx, 0.0), (0.0, s.HeightPx), ((double)s.WidthPx, (double)s.HeightPx) })
        {
            var (cx, cy) = toCanvas.Apply(x, y);
            Assert.InRange(cx, -Eps, w + Eps);
            Assert.InRange(cy, -Eps, h + Eps);
            slack = Math.Min(slack, Math.Min(Math.Min(cx, w - cx), Math.Min(cy, h - cy)));
        }
        Assert.True(slack < 1e-6, $"Fit is not the largest fitting scale (slack {slack} px)");

        source.ResetCommand.Execute(null);
        var reset = vm.Project.Sources[0].Transform;
        Assert.Equal(0, reset.RotationDeg);
        Assert.Equal(Framing.Fill(vm.Project.Canvas, s with { Transform = SourceTransform.Default }), reset);
    });

    [Fact]
    public void Rotation_about_the_centre_keeps_the_centre_and_the_offset() => WithPanels(300, 200, 400, 300, (vm, panels, id) =>
    {
        var source = Select(vm, panels, id);
        source.X.FieldValue = 30m;
        source.Y.FieldValue = -12m;
        var before = vm.Project.Sources[0];
        var centre = Framing.SourceToCanvas(vm.Project.Canvas, before).Apply(before.WidthPx / 2.0, before.HeightPx / 2.0);
        Assert.Equal(150 + 30, centre.X, 9);
        Assert.Equal(100 - 12, centre.Y, 9);

        source.Rotation.FieldValue = 47.5m;

        var after = vm.Project.Sources[0];
        Assert.Equal(before.Transform.Offset, after.Transform.Offset);
        var moved = Framing.SourceToCanvas(vm.Project.Canvas, after).Apply(after.WidthPx / 2.0, after.HeightPx / 2.0);
        Assert.Equal(centre.X, moved.X, 9);
        Assert.Equal(centre.Y, moved.Y, 9);
        Assert.Equal(30m, source.X.FieldValue);

        // Gesture helpers: rotating and zooming about a pivot keep the pivot on the same source point.
        var pivot = SourceTransformMath.ToRelative(vm.Project.Canvas, 40, 170);
        foreach (var t in new[] { SourceTransformMath.RotateAbout(after.Transform, pivot, 25), SourceTransformMath.ZoomAbout(after.Transform, pivot, 1.7) })
        {
            var a = Framing.SourceToCanvas(vm.Project.Canvas, after).Inverse().Apply(40, 170);
            var b = Framing.SourceToCanvas(vm.Project.Canvas, after with { Transform = t }).Inverse().Apply(40, 170);
            Assert.Equal(a.X, b.X, 9);
            Assert.Equal(a.Y, b.Y, 9);
        }
    });

    [Fact]
    public void Slider_reset_restores_the_framing_of_a_new_source() => WithPanels(300, 200, 400, 300, (vm, panels, id) =>
    {
        var source = Select(vm, panels, id);
        var initial = vm.Project.Sources[0].Transform;
        source.X.FieldValue = 50m;
        source.Y.FieldValue = -20m;
        source.Scale.FieldValue = 150m;
        source.Rotation.FieldValue = 10m;
        int before = vm.UndoCount;

        foreach (var f in new[] { source.Rotation, source.X, source.Y, source.Scale }) f.ResetCommand.Execute(null);

        Assert.Equal(before + 4, vm.UndoCount);
        var t = vm.Project.Sources[0].Transform;
        Assert.Equal(initial.Offset, t.Offset);
        Assert.Equal(initial.RotationDeg, t.RotationDeg);
        Assert.Equal(initial.Scale, t.Scale, 9);
        Assert.True(vm.Undo());
        Assert.Equal(150, SourceTransformMath.MagnificationPercent(vm.Project.Canvas, vm.Project.Sources[0]), 9);
    });

    [Fact]
    public void Each_field_edit_is_one_undo_step_and_a_drag_one_group() => WithPanels(300, 200, 400, 300, (vm, panels, id) =>
    {
        var source = Select(vm, panels, id);
        var initial = vm.Project.Sources[0].Transform;
        var initialScale = source.Scale.FieldValue;
        Assert.Equal(75m, initialScale);
        int before = vm.UndoCount;

        source.X.FieldValue = 50m;
        source.Scale.FieldValue = 150m;
        source.Rotation.FieldValue = 10m;
        Assert.Equal(50.0 / 300, vm.Project.Sources[0].Transform.Offset.X, 12);
        Assert.Equal(150, SourceTransformMath.MagnificationPercent(vm.Project.Canvas, vm.Project.Sources[0]), 9);
        Assert.True(source.IsUpscaled);
        Assert.Equal(before + 3, vm.UndoCount);

        source.Rotation.BeginDrag();
        foreach (var r in new[] { 20.0, 30.0, 40.0 }) source.Rotation.SliderValue = r;
        source.Rotation.EndDrag();
        Assert.Equal(before + 4, vm.UndoCount);
        Assert.Equal(40, vm.Project.Sources[0].Transform.RotationDeg);

        Assert.True(vm.Undo());
        Assert.Equal(10m, source.Rotation.FieldValue);
        Assert.True(vm.Undo());
        Assert.True(vm.Undo());
        Assert.Equal(initialScale, source.Scale.FieldValue);
        Assert.True(vm.Undo());
        Assert.Equal(initial, vm.Project.Sources[0].Transform);

        source.Scale.FieldValue = 0m;
        Assert.True(panels.Editor.HasError);
        Assert.Equal(initial, vm.Project.Sources[0].Transform);
        Assert.Equal(before, vm.UndoCount);
    });

    [Fact]
    public void Render_after_rotation_shows_the_background_outside_the_source() => WithPanels(40, 30, 40, 30, (vm, panels, id) =>
    {
        vm.ApplyEdit(p => ProjectEdits.SetBackground(ProjectEdits.AddStripSet(p, out _), new Background(false, new ColorRgb8(255, 0, 0))));
        var source = Select(vm, panels, id);
        source.Rotation.FieldValue = 30m;
        var s = vm.Project.Sources[0];
        var (u, v) = Framing.SourceToCanvas(vm.Project.Canvas, s).Inverse().Apply(0.5, 0.5);
        Assert.True(u < -1.5 || v < -1.5 || u > s.WidthPx + 1.5 || v > s.HeightPx + 1.5, $"corner pixel maps to ({u}, {v}), inside the source");

        var pixels = new byte[40 * 30 * 4];
        for (var i = 0; i < pixels.Length; i += 4) (pixels[i + 2], pixels[i + 3]) = ((byte)255, (byte)255);
        var image = new MemorySourceImage(40, 30, pixels, SourceSampleType.UInt8, SourceAlphaMode.Straight);
        var render = ReferenceRenderer.Create(vm.Project, new Dictionary<SourceId, ISourceImage> { [id] = image });

        AssertPixel(render.Render8(new TileRect(0, 0, 1, 1)), 255, 0, 0);
        AssertPixel(render.Render8(new TileRect(20, 15, 1, 1)), 0, 0, 255);
    });

    [Fact]
    public void Held_spinner_arrow_is_one_undo_step() => WithWindow("en", (window, vm, panels, id) =>
    {
        Select(vm, panels, id);
        PanelsTests.Settle(window);
        var field = window.RightPanelSlot.GetVisualDescendants().OfType<NumericUpDown>()
            .Single(n => n.DataContext is NumberFieldViewModel { Label: var l } && l == Localizer.Instance["SourceInspector_Rotation"]);
        var up = field.GetVisualDescendants().OfType<RepeatButton>().First(b => b.Name == "PART_IncreaseButton");
        var rect = LayoutInspector.RectIn(up, window)!.Value;
        int before = vm.UndoCount;
        // The held arrow repeats on a wall-clock timer, so the number of steps depends on how long the press lasts.
        var spins = 0;
        field.Spinned += (_, e) => { if (e.Direction == SpinDirection.Increase) spins++; };

        window.MouseDown(rect.Center, MouseButton.Left);
        Dispatcher.UIThread.RunJobs();
        var model = (NumberFieldViewModel)field.DataContext!;
        model.FieldValue += 1m;
        model.FieldValue += 1m;
        window.MouseUp(rect.Center, MouseButton.Left);
        PanelsTests.Settle(window);

        Assert.True(spins >= 1, "the press on the arrow did not spin the field");
        Assert.Equal((double)(spins * field.Increment + 2m), vm.Project.Sources[0].Transform.RotationDeg);
        Assert.Equal(before + 1, vm.UndoCount);
    });

    [Theory]
    [InlineData("pl")]
    [InlineData("en")]
    public void Source_panel_fits_1366x768_without_cuts(string language) => WithWindow(language, (window, vm, panels, id) =>
    {
        var source = Select(vm, panels, id);
        source.Scale.FieldValue = 250m;
        source.Rotation.FieldValue = -123.4m;
        PanelsTests.Settle(window);
        using (var frame = window.CaptureRenderedFrame())
            frame?.Save(Path.Combine(Ui.SnapshotDir(), $"source-inspector-{language}.png"), PngBitmapEncoderOptions.Default);

        var scroll = window.RightPanelSlot.GetVisualDescendants().OfType<ScrollViewer>().Single(s => s.Name == "InspectorScroll");
        var content = (Control)scroll.Content!;
        Assert.True(content.Bounds.Width <= scroll.Viewport.Width + 0.5, "content wider than the panel");
        var problems = PanelsTests.Real(LayoutInspector.FindProblems(content, out int inner)).ToList();
        content.IsVisible = false;
        PanelsTests.Settle(window);
        problems.AddRange(PanelsTests.Real(LayoutInspector.FindProblems(window, out int outer)));
        content.IsVisible = true;
        Assert.True(inner >= 8 && outer >= 20, $"only {inner} + {outer} texts inspected");
        Assert.True(problems.Count == 0, $"{language}:\n" + string.Join("\n", problems));
        output.WriteLine($"{language}: source panel {scroll.Extent.Height:0} of {scroll.Viewport.Height:0} DIP");
    });

    // ---- helpers ----

    private static SourceInspectorViewModel Select(ProjectViewModel vm, PanelsViewModel panels, SourceId id)
    {
        vm.Sources.SelectedItem = vm.Sources.Find(id);
        return Assert.IsType<SourceInspectorViewModel>(panels.Content);
    }

    private static void AssertPixel(byte[] rgba, int r, int g, int b)
    {
        Assert.InRange(rgba[0], r - 2, r + 2);
        Assert.InRange(rgba[1], g - 2, g + 2);
        Assert.InRange(rgba[2], b - 2, b + 2);
        Assert.Equal(255, rgba[3]);
    }

    private static SourceId AddSource(ProjectViewModel vm, int canvasW, int canvasH, int sourceW, int sourceH)
    {
        SourceId id = default;
        vm.ApplyEdit(p => ProjectEdits.AddSource(ProjectEdits.SetCanvas(p, Core.Model.Canvas.TryCreate(canvasW, canvasH).Canvas!),
            sourceW, sourceH, new SourceFileRef(Path.Combine(Path.GetTempPath(), "inspected.jpg")), out id));
        return id;
    }

    private static void WithPanels(int canvasW, int canvasH, int sourceW, int sourceH,
        Action<ProjectViewModel, PanelsViewModel, SourceId> body) => Ui.Run(() =>
    {
        var root = Directory.CreateTempSubdirectory("pw-inspector-");
        var vm = new ProjectViewModel(AppSettings.Defaults(root.FullName), new PanelsTests.NoDialogs());
        var panels = new PanelsViewModel(vm);
        try
        {
            body(vm, panels, AddSource(vm, canvasW, canvasH, sourceW, sourceH));
        }
        finally
        {
            panels.Dispose();
            PanelsTests.Dispose(vm);
            Localizer.Instance.SetCulture(Localizer.English);
            root.Delete(recursive: true);
        }
    });

    /// <summary>Maximised window on 1366×768 at 100 % (as in <see cref="PanelsTests"/>), one 6000×4000 source.</summary>
    private static void WithWindow(string language, Action<MainWindow, ProjectViewModel, PanelsViewModel, SourceId> body) => Ui.Run(() =>
    {
        Localizer.Instance.SetCulture(CultureInfo.GetCultureInfo(language));
        var root = Directory.CreateTempSubdirectory("pw-inspector-");
        var vm = new ProjectViewModel(AppSettings.Defaults(root.FullName), new PanelsTests.NoDialogs());
        var window = new MainWindow { Width = 1366, Height = 768 - 40 - 23 };
        window.AttachProject(vm);
        window.Show();
        PanelsTests.Settle(window);
        try
        {
            body(window, vm, window.Panels!, AddSource(vm, 6000, 4000, 6000, 4000));
        }
        finally
        {
            window.Close();
            PanelsTests.Dispose(vm);
            Localizer.Instance.SetCulture(Localizer.English);
            root.Delete(recursive: true);
        }
    });
}
