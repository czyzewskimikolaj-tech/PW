using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using PhotoWeaving.App.CanvasView;
using PhotoWeaving.App.Localization;
using PhotoWeaving.App.ViewModels;
using PhotoWeaving.App.Views;
using Collections = PhotoWeaving.Core.Collections;
using PhotoWeaving.Core.Files;
using PhotoWeaving.Core.Model;

namespace PhotoWeaving.App.Tests;

/// <summary>
/// Curve tool on the single Bézier strips: drawing, picking by the curve, editing and
/// extending the selected strip. Small headless window (canvas 300×200) with the strip list selected.
/// </summary>
public sealed class BezierStripCurveToolTests
{
    private const double Eps = 1e-9;

    [Fact]
    public void Drawing_three_nodes_adds_one_strip_that_one_undo_removes() => WithTool((t, window, canvas) =>
    {
        var undo = t.Vm.UndoCount;
        Point a = ToScreen(t, canvas, new(-0.3, -0.2)), b = ToScreen(t, canvas, new(0, 0.2)), c = ToScreen(t, canvas, new(0.3, -0.2));
        Click(window, a);
        Assert.True(t.Tool.IsDrawing);
        Assert.Empty(t.Vm.Project.BezierStrips);
        Drag(window, b, [b + new Vector(10, 0), b + new Vector(20, 0)]); // the node at b gets pulled handles
        Click(window, c);
        Assert.Empty(t.Vm.Project.BezierStrips); // nothing in the project until the end
        Assert.Equal(undo, t.Vm.UndoCount);
        window.KeyPress(Key.Enter, RawInputModifiers.None, PhysicalKey.Enter, null);
        Dispatcher.UIThread.RunJobs();

        Assert.False(t.Tool.IsDrawing);
        var strip = Assert.Single(t.Vm.Project.BezierStrips);
        Assert.Equal(3, BezierPathEdits.NodeCount(strip.Path));
        Assert.Equal(-0.3, strip.Path.Points[0].X, 1e-6);
        Assert.Equal(0.2, strip.Path.Points[3].Y, 1e-6);
        double l = t.Vm.Project.Canvas.LongSidePx, zoom = canvas.View!.Value.Zoom;
        Assert.Equal(20 / zoom / l, strip.Path.Points[4].X - strip.Path.Points[3].X, 1e-6); // pulled handle after b
        Assert.Equal(-20 / zoom / l, strip.Path.Points[2].X - strip.Path.Points[3].X, 1e-6); // mirrored before b
        Assert.Equal(BezierStripsInspectorViewModel.NewStripWidth, strip.Width);
        Assert.Null(strip.SourceId); // as Add in the list: the first source, here none
        Assert.Equal(strip.Id, t.Panels.SelectedBezierStripId);
        Assert.Equal(strip.Id, t.Tool.Target?.Key);
        Assert.Equal(undo + 1, t.Vm.UndoCount);

        Assert.True(t.Vm.Undo());
        Assert.Empty(t.Vm.Project.BezierStrips);
        Assert.Null(t.Tool.Target);

        // a double click places the last node and ends the strip
        Click(window, a);
        Click(window, b);
        Click(window, c);
        Click(window, c);
        Dispatcher.UIThread.RunJobs();
        Assert.False(t.Tool.IsDrawing);
        Assert.Equal(3, BezierPathEdits.NodeCount(Assert.Single(t.Vm.Project.BezierStrips).Path));
    });

    [Fact]
    public void Esc_while_drawing_leaves_no_strip_and_no_undo_step() => WithTool((t, window, canvas) =>
    {
        var undo = t.Vm.UndoCount;
        Point a = ToScreen(t, canvas, new(-0.3, -0.2)), b = ToScreen(t, canvas, new(0, 0.2));
        Click(window, a);
        Click(window, b);
        Assert.Equal(2, t.Tool.Drawn?.Nodes.Count);
        window.KeyPress(Key.Escape, RawInputModifiers.None, PhysicalKey.Escape, null);
        Assert.False(t.Tool.IsDrawing);
        Assert.Empty(t.Vm.Project.BezierStrips);
        Assert.Equal(undo, t.Vm.UndoCount);

        // Esc while the button still pulls a handle drops the drawing as well
        Click(window, a);
        window.MouseDown(b, MouseButton.Left, RawInputModifiers.None);
        window.MouseMove(b + new Vector(15, 5), RawInputModifiers.LeftMouseButton);
        Assert.True(t.Tool.IsDragging);
        window.KeyPress(Key.Escape, RawInputModifiers.None, PhysicalKey.Escape, null);
        window.MouseUp(b + new Vector(15, 5), MouseButton.Left, RawInputModifiers.None);
        Assert.False(t.Tool.IsDrawing);
        Assert.Empty(t.Vm.Project.BezierStrips);
        Assert.Equal(undo, t.Vm.UndoCount);
    });

    [Fact]
    public void A_node_of_the_selected_strip_drags_with_undo_and_the_curve_may_turn_back() => WithTool((t, window, canvas) =>
    {
        var id = AddStrip(t, BezierPath.DefaultStrip);
        t.Panels.SelectBezierStrip(id);
        Assert.Equal(id, t.Tool.Target?.Key);
        var undo = t.Vm.UndoCount;
        double l = t.Vm.Project.Canvas.LongSidePx, zoom = canvas.View!.Value.Zoom;

        // the end node goes back past the start: a strip may turn back (a guide may not)
        var end = ToScreen(t, canvas, BezierPath.DefaultStrip.Points[3]);
        var back = new Vector(-0.6 * l * zoom, 0.1 * l * zoom);
        Drag(window, end, [end + back / 2, end + back]);
        var moved = t.Strip(id).Path;
        Assert.Equal(0.25 - 0.6, moved.Points[3].X, 1e-6);
        Assert.Equal(0.1, moved.Points[3].Y, 1e-6);
        Assert.False(new BezierGuideGeometry(0, moved).IsValid);
        Assert.NotEqual(Localizer.Instance[GuideCurveTargets.TurnsBackKey], t.Panels.Editor.Error);
        Assert.Equal(1, t.Tool.SelectedNode);
        Assert.Equal(undo + 1, t.Vm.UndoCount);

        // a double click on the curve adds a node, Delete removes it; the model minimum stays
        var mid = ToScreen(t, canvas, BezierPathEdits.PointAt(moved, 0, 0.5));
        Click(window, mid);
        Click(window, mid);
        Assert.Equal(3, BezierPathEdits.NodeCount(t.Strip(id).Path));
        window.KeyPress(Key.Delete, RawInputModifiers.None, PhysicalKey.Delete, null);
        Assert.Equal(2, BezierPathEdits.NodeCount(t.Strip(id).Path));
        Assert.Equal(undo + 3, t.Vm.UndoCount);

        Assert.True(t.Vm.Undo());
        Assert.True(t.Vm.Undo());
        Assert.Equal(moved, t.Strip(id).Path);
        Assert.True(t.Vm.Undo());
        Assert.Equal(BezierPath.DefaultStrip, t.Strip(id).Path);
    });

    [Fact]
    public void A_click_past_a_selected_end_node_extends_the_strip_in_one_undo_step() => WithTool((t, window, canvas) =>
    {
        var id = AddStrip(t, BezierPath.DefaultStrip);
        t.Panels.SelectBezierStrip(id);
        var undo = t.Vm.UndoCount;
        Click(window, ToScreen(t, canvas, BezierPath.DefaultStrip.Points[3]));
        Assert.Equal(1, t.Tool.SelectedNode);
        Assert.Equal(undo, t.Vm.UndoCount);

        var past = ToScreen(t, canvas, new(0.4, 0.2));
        window.MouseMove(past, RawInputModifiers.None);
        window.MouseDown(past, MouseButton.Left, RawInputModifiers.None);
        window.MouseMove(past + new Vector(0, 10), RawInputModifiers.LeftMouseButton);
        Assert.True(canvas.IsInteracting); // motion scale while the new node is pulled
        window.MouseMove(past + new Vector(0, 20), RawInputModifiers.LeftMouseButton);
        window.MouseUp(past + new Vector(0, 20), MouseButton.Left, RawInputModifiers.None);
        Dispatcher.UIThread.RunJobs();
        Assert.False(canvas.IsInteracting);
        var path = t.Strip(id).Path;
        Assert.Equal(3, BezierPathEdits.NodeCount(path));
        Assert.Equal(0.4, path.Points[6].X, 1e-6);
        Assert.Equal(0.2, path.Points[6].Y, 1e-6);
        Assert.True(path.Points[5].Y < path.Points[6].Y); // the pull mirrors the handle before the new end node
        Assert.Equal(2, t.Tool.SelectedNode);
        Assert.Equal(undo + 1, t.Vm.UndoCount);
        Assert.False(t.Tool.IsDrawing);

        // the first node extends before the start
        Click(window, ToScreen(t, canvas, path.Points[0]));
        Click(window, ToScreen(t, canvas, new(-0.4, -0.2)));
        Assert.Equal(4, BezierPathEdits.NodeCount(t.Strip(id).Path));
        Assert.Equal(-0.4, t.Strip(id).Path.Points[0].X, 1e-6);
        Assert.Equal(undo + 2, t.Vm.UndoCount);

        Assert.True(t.Vm.Undo());
        Assert.Equal(path, t.Strip(id).Path);
        Assert.True(t.Vm.Undo());
        Assert.Equal(BezierPath.DefaultStrip, t.Strip(id).Path);
    });

    [Fact]
    public void A_click_on_a_strip_curve_selects_that_strip() => WithTool((t, window, canvas) =>
    {
        var low = AddStrip(t, BezierPath.Line(new(-0.3, 0.15), new(0.3, 0.15)));
        var high = AddStrip(t, BezierPath.Line(new(-0.3, -0.15), new(0.3, -0.15)));
        t.Panels.SelectBezierStrip(high);
        var undo = t.Vm.UndoCount;
        var onLow = ToScreen(t, canvas, new(0.1, 0.15));
        Assert.Equal(low, t.Tool.StripAt(onLow, high));
        Assert.Equal(StandardCursorType.Hand, t.Tool.CursorAt(onLow, KeyModifiers.None));
        Click(window, onLow);
        Assert.Equal(low, t.Panels.SelectedBezierStripId);
        Assert.Equal(low, t.Panels.BezierStrips.SelectedItem?.Id);
        Assert.Equal(low, t.Tool.Target?.Key);
        Assert.False(t.Tool.IsDrawing);
        Assert.Equal(undo, t.Vm.UndoCount);
        Assert.Equal(StandardCursorType.Cross, t.Tool.CursorAt(ToScreen(t, canvas, new(0, 0.3)), KeyModifiers.None));
    });

    [Fact]
    public void With_an_end_node_selected_a_click_on_another_strip_selects_it_instead_of_extending() => WithTool((t, window, canvas) =>
    {
        var lowPath = BezierPath.Line(new(-0.3, 0.15), new(0.3, 0.15));
        var highPath = BezierPath.Line(new(-0.3, -0.15), new(0.3, -0.15));
        var low = AddStrip(t, lowPath);
        var high = AddStrip(t, highPath);
        t.Panels.SelectBezierStrip(high);
        Click(window, ToScreen(t, canvas, new(0.3, -0.15)));
        Assert.Equal(1, t.Tool.SelectedNode);
        var undo = t.Vm.UndoCount;

        Click(window, ToScreen(t, canvas, new(0.1, 0.15)));
        Assert.Equal(low, t.Panels.SelectedBezierStripId);
        Assert.Equal(low, t.Tool.Target?.Key);
        Assert.Null(t.Tool.SelectedNode);
        Assert.Equal(highPath, t.Strip(high).Path);
        Assert.Equal(lowPath, t.Strip(low).Path);
        Assert.Equal(undo, t.Vm.UndoCount);
    });

    [Fact]
    public void Drawing_is_refused_at_64_strips_in_both_languages() => WithTool((t, window, canvas) =>
    {
        t.Vm.ApplyEdit(p =>
        {
            while (ProjectEdits.CanAddBezierStrip(p)) p = ProjectEdits.AddBezierStrip(p, StripSet.DefaultWidth, null, out _);
            return p;
        });
        Assert.Equal(64, ProjectLimits.MaxBezierStrips);
        var undo = t.Vm.UndoCount;
        var empty = ToScreen(t, canvas, new(0, 0.25));
        var texts = new List<string>();
        foreach (var culture in new[] { Localizer.English, Localizer.Polish })
        {
            Localizer.Instance.SetCulture(culture);
            Click(window, empty);
            Assert.False(t.Tool.IsDrawing);
            var expected = string.Format(CultureInfo.CurrentCulture, Localizer.Instance["Bezier_LimitReached"], 64);
            Assert.Equal(expected, t.Panels.Editor.Error);
            texts.Add(expected);
        }
        Assert.NotEqual(texts[0], texts[1]);
        Assert.Contains("64", texts[1]);
        Assert.Equal(64, t.Vm.Project.BezierStrips.Count);
        Assert.Equal(undo, t.Vm.UndoCount);
    });

    [Fact]
    public void Curve_tool_is_on_for_the_strip_list_with_its_own_tooltip_in_both_languages() => WithTool((t, window, canvas) =>
    {
        using var tools = new CanvasToolsViewModel(t.Vm, t.Panels);
        Assert.True(tools.CanUseCurve);
        tools.Active = CanvasToolKind.Curve;
        Assert.True(tools.IsCurveActive);
        foreach (var culture in new[] { Localizer.English, Localizer.Polish })
        {
            Localizer.Instance.SetCulture(culture);
            Assert.Equal(Localizer.Instance["Tool_Curve_StripsTip"], tools.CurveTip);
        }
        foreach (var key in new[] { "Tool_Curve_StripsTip", "Tool_Curve_Unavailable", "Bezier_Hint" })
            Assert.NotEqual(Text(key, CultureInfo.InvariantCulture), Text(key, Localizer.Polish));
        Localizer.Instance.SetCulture(Localizer.English);

        t.Panels.Sets.SelectedItem = null;
        Assert.False(tools.CanUseCurve);
        Assert.Equal(CanvasToolKind.Select, tools.Active);
        Assert.False(t.Tool.PointerPressed(ToScreen(t, canvas, new(0, 0.25)), KeyModifiers.None, 1));
        Assert.False(t.Tool.IsDrawing);
    });

    /// <summary>In the main window: P picks Curve on the strip list, three clicks and Enter draw a strip, Ctrl+Z removes
    /// it; V during drawing drops the drawing.</summary>
    [Fact]
    public void Main_window_draws_a_strip_and_Ctrl_Z_removes_it() => ProjectWorld.Run(async w =>
    {
        Localizer.Instance.SetCulture(Localizer.English);
        var window = new MainWindow();
        var closed = false;
        window.Closed += (_, _) => closed = true;
        window.AttachProject(w.Vm);
        LayoutTests.ShowOn(window, "1366x768");
        Dispatcher.UIThread.RunJobs();
        try
        {
            window.Panels!.Sets.SelectedItem = window.Panels.Sets.BezierItem;
            Dispatcher.UIThread.RunJobs();
            Assert.True(window.CurveToolButton.IsEnabled);
            Assert.Equal(Localizer.Instance["Tool_Curve_StripsTip"], ToolTip.GetTip(window.CurveToolButton) as string);
            window.PreviewCanvas.Focus();
            window.KeyPress(MainWindow.CurveToolKey, RawInputModifiers.None, PhysicalKey.P, "p");
            Assert.Same(window.CurveTool, window.PreviewCanvas.Tool);

            var canvas = window.PreviewCanvas;
            Point At(RelPoint p) => canvas.TranslatePoint(ToScreen(w.Vm.Project, canvas, p), window)!.Value;
            var undo = w.Vm.UndoCount;
            Click(window, At(new(-0.2, -0.1)));
            Click(window, At(new(0, 0.1)));
            Click(window, At(new(0.2, -0.1)));
            window.KeyPress(Key.Enter, RawInputModifiers.None, PhysicalKey.Enter, null);
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(3, BezierPathEdits.NodeCount(Assert.Single(w.Vm.Project.BezierStrips).Path));
            Assert.Equal(undo + 1, w.Vm.UndoCount);
            Assert.True(w.Vm.IsDirty);

            window.KeyPress(Key.Z, RawInputModifiers.Control, PhysicalKey.Z, null);
            window.KeyRelease(Key.Z, RawInputModifiers.Control, PhysicalKey.Z, null);
            Dispatcher.UIThread.RunJobs();
            Assert.Empty(w.Vm.Project.BezierStrips);

            Click(window, At(new(-0.2, -0.1)));
            Assert.True(window.CurveTool!.IsDrawing);
            window.KeyPress(MainWindow.SelectToolKey, RawInputModifiers.None, PhysicalKey.V, "v");
            Assert.IsType<SourceTransformTool>(window.PreviewCanvas.Tool);
            Assert.False(window.CurveTool.IsDrawing);
            Assert.Empty(w.Vm.Project.BezierStrips);
        }
        finally
        {
            w.Dialogs.SaveChanges = SaveChangesAnswer.Discard;
            window.Close();
            await UiAsync.Until(() => closed, "window closed");
            Localizer.Instance.SetCulture(Localizer.English);
        }
    });

    /// <summary>Snapshot: demo scene with two strips (one turns back and crosses itself, selected with
    /// its nodes) and a third strip being drawn.</summary>
    [Fact]
    [Trait("Category", "Slow")]
    public void Snapshot_of_the_strips() => Ui.Run(() =>
    {
        var root = Directory.CreateTempSubdirectory("pw-bez2-");
        var vm = new ProjectViewModel(AppSettings.Defaults(root.FullName), new PanelsTests.NoDialogs());
        var panels = new PanelsViewModel(vm);
        var (demo, sources) = DemoScene.Create(480, 320, stripSets: 1);
        var loop = BezierPathEdits.FromNodes(
            [new(-0.4, 0.15), new(-0.05, -0.12), new(0.1, 0.12), new(0.38, -0.1)],
            [new(0.1, -0.15), new(0.2, 0), new(0, 0), new(0.1, 0)]);
        demo = ProjectEdits.AddBezierStrip(demo, new RelLength(0.04), demo.Sources[0].Id, out var first,
            BezierPath.Line(new(-0.35, -0.2), new(0.35, 0.2)));
        demo = ProjectEdits.AddBezierStrip(demo, new RelLength(0.05), demo.Sources[^1].Id, out var looped, loop);
        vm.ApplyEdit(demo);
        panels.SelectBezierStrip(looped);
        var scene = new CanvasScene(vm.Project, sources);
        vm.ProjectChanged += (_, _) => scene.Set(vm.Project);
        var canvas = new PreviewCanvas { Scene = scene };
        var tool = new CurveTool(vm, panels, canvas, new SelectionCurveTargets(vm, panels));
        canvas.Tool = tool;
        var window = new Window { Width = 560, Height = 380, Content = canvas };
        window.Show();
        Dispatcher.UIThread.RunJobs();
        try
        {
            Assert.Equal(looped, tool.Target?.Key);
            Assert.NotEqual(first, looped);
            Click(window, ToScreen(vm.Project, canvas, loop.Points[6]));
            Assert.Equal(2, tool.SelectedNode);
            foreach (var p in new RelPoint[] { new(-0.38, 0.28), new(-0.1, 0.22) })
                Click(window, ToScreen(vm.Project, canvas, p));
            Assert.True(tool.IsDrawing);
            using var frame = window.CaptureRenderedFrame() ?? throw new InvalidOperationException("No frame.");
            Dispatcher.UIThread.RunJobs();
            Assert.Null(canvas.ViewModel.LastError);
            frame.Save(Path.Combine(Ui.SnapshotDir(), "BEZ2-paski.png"), PngBitmapEncoderOptions.Default);
        }
        finally
        {
            window.Close();
            tool.Dispose();
            panels.Dispose();
            PanelsTests.Dispose(vm);
            root.Delete(recursive: true);
        }
    });

    private static string Text(string key, CultureInfo culture) =>
        Localizer.Resources.GetResourceSet(culture, createIfNotExists: true, tryParents: false)!.GetString(key)!;

    private static BezierStripId AddStrip(Fixture t, BezierPath path)
    {
        BezierStripId id = default;
        t.Vm.ApplyEdit(p => ProjectEdits.AddBezierStrip(p, StripSet.DefaultWidth, null, out id, path));
        return id;
    }

    private static Point ToScreen(Fixture t, PreviewCanvas canvas, RelPoint p) => ToScreen(t.Vm.Project, canvas, p);

    private static Point ToScreen(Project project, PreviewCanvas canvas, RelPoint p)
    {
        var c = project.Canvas;
        return canvas.CanvasToScreen(new Point(c.WidthPx / 2.0 + p.X * c.LongSidePx, c.HeightPx / 2.0 + p.Y * c.LongSidePx));
    }

    private static void Click(Window window, Point at)
    {
        window.MouseMove(at, RawInputModifiers.None);
        window.MouseDown(at, MouseButton.Left, RawInputModifiers.None);
        window.MouseUp(at, MouseButton.Left, RawInputModifiers.None);
        Dispatcher.UIThread.RunJobs();
    }

    private static void Drag(Window window, Point from, Point[] path)
    {
        window.MouseMove(from, RawInputModifiers.None);
        window.MouseDown(from, MouseButton.Left, RawInputModifiers.None);
        foreach (var p in path) window.MouseMove(p, RawInputModifiers.LeftMouseButton);
        window.MouseUp(path[^1], MouseButton.Left, RawInputModifiers.None);
        Dispatcher.UIThread.RunJobs();
    }

    private sealed record Fixture(ProjectViewModel Vm, PanelsViewModel Panels, CurveTool Tool)
    {
        public BezierStrip Strip(BezierStripId id) => Vm.Project.BezierStrips.First(b => b.Id == id);
    }

    /// <summary>
    /// Window 320×200 with the canvas and the Curve tool; the single Bézier strip list is selected. Each raster frame of
    /// the preview costs time in proportion to the window area.
    /// </summary>
    private static void WithTool(Action<Fixture, Window, PreviewCanvas> body) => Ui.Run(() =>
    {
        var root = Directory.CreateTempSubdirectory("pw-bez2-");
        var vm = new ProjectViewModel(AppSettings.Defaults(root.FullName), new PanelsTests.NoDialogs());
        var panels = new PanelsViewModel(vm);
        vm.ApplyEdit(p => ProjectEdits.SetCanvas(p, Core.Model.Canvas.TryCreate(300, 200).Canvas!));
        panels.Sets.SelectedItem = panels.Sets.BezierItem;
        var canvas = new PreviewCanvas { Scene = new CanvasScene(vm.Project) };
        var tool = new CurveTool(vm, panels, canvas, new SelectionCurveTargets(vm, panels));
        canvas.Tool = tool;
        var window = new Window { Width = 320, Height = 200, Content = canvas };
        window.Show();
        Dispatcher.UIThread.RunJobs();
        try
        {
            body(new Fixture(vm, panels, tool), window, canvas);
        }
        finally
        {
            window.Close();
            tool.Dispose();
            panels.Dispose();
            PanelsTests.Dispose(vm);
            Localizer.Instance.SetCulture(Localizer.English);
            root.Delete(recursive: true);
        }
    });
}
