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
/// Curve tool for the Bézier guide of the selected set. Small headless window without captured
/// frames except the snapshot; canvas 300×200, guide set at 0° with an S curve.
/// </summary>
public sealed class CurveToolTests
{
    private const double Eps = 1e-9;

    // each raster frame of the preview costs time in proportion to the window area; a 300×200 canvas still fits with
    // its nodes well apart
    private const double WindowWidth = 320, WindowHeight = 200;

    /// <summary>A pointer move given as a fraction of the window size.</summary>
    private static Vector WindowPart(double x, double y) => new(x * WindowWidth, y * WindowHeight);

    private static readonly BezierPath SCurve = new(Collections.ValueList.Of(
        new RelPoint(-0.3, 0), new RelPoint(-0.1, -0.15), new RelPoint(0.1, 0.15), new RelPoint(0.3, 0)));

    [Fact]
    public void Dragging_a_node_and_a_handle_changes_the_guide_and_each_drag_undoes_in_one_step() => WithTool((t, window, canvas) =>
    {
        var undo = t.Vm.UndoCount;
        double l = t.Vm.Project.Canvas.LongSidePx, zoom = canvas.View!.Value.Zoom;
        var node = Screen(t, canvas, 0);
        Assert.Equal(CurvePart.Node, t.Tool.HitTest(node).Part);
        Assert.Equal(StandardCursorType.SizeAll, t.Tool.CursorAt(node, KeyModifiers.None));
        window.MouseMove(node, RawInputModifiers.None);
        window.MouseDown(node, MouseButton.Left, RawInputModifiers.None);
        window.MouseMove(node + new Vector(5, 10), RawInputModifiers.LeftMouseButton);
        Assert.True(canvas.IsInteracting);
        Assert.True(canvas.RenderScale < 1);
        window.MouseMove(node + new Vector(10, 30), RawInputModifiers.LeftMouseButton);
        window.MouseUp(node + new Vector(10, 30), MouseButton.Left, RawInputModifiers.None);
        Dispatcher.UIThread.RunJobs();
        Assert.False(canvas.IsInteracting);
        Assert.Equal(1.0, canvas.RenderScale);

        var afterNode = t.Path;
        Assert.Equal(-0.3 + 10 / zoom / l, afterNode.Points[0].X, Eps);
        Assert.Equal(30 / zoom / l, afterNode.Points[0].Y, Eps);
        Assert.Equal(-0.1 + 10 / zoom / l, afterNode.Points[1].X, Eps); // the handle moves with its node
        Assert.Equal(SCurve.Points[2], afterNode.Points[2]);
        Assert.Equal(0, t.Tool.SelectedNode);
        Assert.Equal(undo + 1, t.Vm.UndoCount);

        var handle = Screen(t, canvas, 2);
        Assert.Equal(new CurveHit(CurvePart.Handle, 2), t.Tool.HitTest(handle));
        Drag(window, handle, [handle + new Vector(-6, 4), handle + new Vector(-12, 8)]);
        var afterHandle = t.Path;
        Assert.Equal(0.1 - 12 / zoom / l, afterHandle.Points[2].X, Eps);
        Assert.Equal(0.15 + 8 / zoom / l, afterHandle.Points[2].Y, Eps);
        Assert.Equal(afterNode.Points[3], afterHandle.Points[3]);
        Assert.Equal(undo + 2, t.Vm.UndoCount);

        Assert.True(t.Vm.Undo());
        Assert.Equal(afterNode, t.Path);
        Assert.True(t.Vm.Undo());
        Assert.Equal(SCurve, t.Path);
    });

    [Fact]
    public void Esc_during_a_drag_restores_the_start_without_an_undo_step() => WithTool((t, window, canvas) =>
    {
        var undo = t.Vm.UndoCount;
        var node = Screen(t, canvas, 3);
        window.MouseDown(node, MouseButton.Left, RawInputModifiers.None);
        window.MouseMove(node + new Vector(-20, 20), RawInputModifiers.LeftMouseButton);
        Assert.NotEqual(SCurve, t.Path);
        window.KeyPress(Key.Escape, RawInputModifiers.None, PhysicalKey.Escape, null);
        window.MouseUp(node + new Vector(-20, 20), MouseButton.Left, RawInputModifiers.None);
        Assert.Equal(SCurve, t.Path);
        Assert.Equal(undo, t.Vm.UndoCount);
        Assert.False(canvas.IsInteracting);
    });

    [Fact]
    public void Double_click_on_the_curve_adds_a_node_and_Delete_removes_it_down_to_two() => WithTool((t, window, canvas) =>
    {
        var undo = t.Vm.UndoCount;
        var onCurve = ToScreen(t, canvas, BezierPathEdits.PointAt(SCurve, 0, 0.5));
        Assert.Equal(CurvePart.Curve, t.Tool.HitTest(onCurve).Part);
        Assert.Equal(CurvePart.None, t.Tool.HitTest(onCurve + new Vector(0, 3 * CurveTool.CurveHitDip)).Part);
        DoubleClick(canvas, onCurve);
        Dispatcher.UIThread.RunJobs();

        var split = t.Path;
        Assert.Equal(3, BezierPathEdits.NodeCount(split));
        Assert.Equal(0.5, Math.Round(SplitAt(split), 3)); // the new node sits where the double click hit the curve
        foreach (var u in new[] { 0.1, 0.3, 0.7, 0.9 })
        {
            var before = BezierPathEdits.PointAt(SCurve, 0, u);
            var after = u < 0.5 ? BezierPathEdits.PointAt(split, 0, u / 0.5) : BezierPathEdits.PointAt(split, 1, (u - 0.5) / 0.5);
            Assert.Equal(before.X, after.X, 1e-4);
            Assert.Equal(before.Y, after.Y, 1e-4);
        }
        Assert.Equal(1, t.Tool.SelectedNode);
        Assert.Equal(undo + 1, t.Vm.UndoCount);

        window.KeyPress(Key.Delete, RawInputModifiers.None, PhysicalKey.Delete, null);
        Assert.Equal(2, BezierPathEdits.NodeCount(t.Path));
        Assert.Null(t.Tool.SelectedNode);
        Assert.Equal(undo + 2, t.Vm.UndoCount);

        // at the minimum: the node stays and the panel says why
        var end = Screen(t, canvas, 3);
        window.MouseDown(end, MouseButton.Left, RawInputModifiers.None);
        window.MouseUp(end, MouseButton.Left, RawInputModifiers.None);
        Assert.Equal(1, t.Tool.SelectedNode);
        var path = t.Path;
        window.KeyPress(Key.Back, RawInputModifiers.None, PhysicalKey.Backspace, null);
        Assert.Equal(path, t.Path);
        Assert.Equal(Localizer.Instance["Curve_Error_MinNodes"], t.Panels.Editor.Error);
        Assert.Equal(undo + 2, t.Vm.UndoCount);

        Assert.True(t.Vm.Undo());
        Assert.Equal(split, t.Path);
        Assert.True(t.Vm.Undo());
        Assert.Equal(SCurve, t.Path);
    });

    [Fact]
    public void A_drag_that_would_turn_the_guide_back_is_limited_and_shown() => WithTool((t, window, canvas) =>
    {
        // node 0 dragged far past node 1 along the set direction
        var node = Screen(t, canvas, 0);
        window.MouseDown(node, MouseButton.Left, RawInputModifiers.None);
        window.MouseMove(node + WindowPart(0.234, 0), RawInputModifiers.LeftMouseButton);
        window.MouseMove(node + WindowPart(0.78, 0.1), RawInputModifiers.LeftMouseButton);
        Assert.True(t.Tool.IsBlocked);
        Assert.Equal(0, t.Tool.Overlay()!.BlockedPoint);
        Assert.Equal(Localizer.Instance[GuideCurveTargets.TurnsBackKey], t.Panels.Editor.Error);
        var limited = t.Path;
        Assert.True(new BezierGuideGeometry(0, limited).IsValid);
        Assert.True(limited.Points[0].X > SCurve.Points[0].X + 0.1, "the node follows the pointer up to the limit");
        Assert.True(limited.Points[0].X < limited.Points[3].X);
        window.MouseMove(node + WindowPart(0.031, 0.025), RawInputModifiers.LeftMouseButton);
        Assert.False(t.Tool.IsBlocked);
        Assert.False(t.Panels.Editor.HasError);
        window.MouseMove(node + WindowPart(0.78, 0.1), RawInputModifiers.LeftMouseButton);
        window.MouseUp(node + WindowPart(0.78, 0.1), MouseButton.Left, RawInputModifiers.None);
        Assert.False(t.Tool.IsBlocked);
        Assert.True(new BezierGuideGeometry(0, t.Path).IsValid);

        // a handle pulled back behind its node stops before the tangent turns
        var handle = Screen(t, canvas, 1);
        Drag(window, handle, [handle + WindowPart(-0.31, 0), handle + WindowPart(-0.625, -0.025)]);
        Assert.True(new BezierGuideGeometry(0, t.Path).IsValid);
        Assert.True(t.Path.Points[1].X > t.Path.Points[0].X);
    });

    /// <summary>A step Core refuses keeps the last accepted one with Core's reason; the reason goes with the ring.</summary>
    [Fact]
    public void A_drag_refused_by_Core_shows_its_reason_until_the_ring_goes() => WithTool((t, window, canvas) =>
    {
        var targets = new RefusingTargets(new GuideCurveTargets(t.Vm, t.Panels), t.SetId);
        using var tool = new CurveTool(t.Vm, t.Panels, canvas, targets);
        canvas.Tool = tool;
        var undo = t.Vm.UndoCount;
        var node = Screen(t, canvas, 0);
        window.MouseMove(node, RawInputModifiers.None);
        window.MouseDown(node, MouseButton.Left, RawInputModifiers.None);
        window.MouseMove(node + new Vector(20, 0), RawInputModifiers.LeftMouseButton);
        var accepted = t.Path;
        Assert.NotEqual(SCurve, accepted);
        targets.RefuseBeyondX = accepted.Points[0].X;

        window.MouseMove(node + new Vector(40, 0), RawInputModifiers.LeftMouseButton);
        Assert.True(tool.IsBlocked);
        Assert.Equal(accepted, t.Path);
        Assert.Equal(t.Panels.Editor.LimitText(ProjectEditError.StripLimit, [t.SetId]), t.Panels.Editor.Error);

        window.MouseMove(node + new Vector(20, 0), RawInputModifiers.LeftMouseButton); // back onto the accepted path: no write
        Assert.False(tool.IsBlocked);
        Assert.False(t.Panels.Editor.HasError);
        window.MouseUp(node + new Vector(20, 0), MouseButton.Left, RawInputModifiers.None);
        Assert.Equal(undo + 1, t.Vm.UndoCount);
        canvas.Tool = t.Tool;
    });

    /// <summary>Wraps the guide target; writes moving node 0 past <see cref="RefuseBeyondX"/> fail as a Core strip-limit refusal.</summary>
    private sealed class RefusingTargets(ICurveTargetSource inner, StripSetId id) : ICurveTargetSource
    {
        public double RefuseBeyondX { get; set; } = double.PositiveInfinity;

        public CurveTarget? Current => inner.Current is { } c
            ? c with { Write = (p, path) => path.Points[0].X > RefuseBeyondX + 1e-9 ? throw new ProjectEditException(ProjectEditError.StripLimit, [id], "x") : c.Write(p, path) }
            : null;

        public event EventHandler? Changed
        {
            add => inner.Changed += value;
            remove => inner.Changed -= value;
        }

        public void Dispose() => inner.Dispose();
    }

    [Fact]
    public void Curve_tool_is_off_with_a_tooltip_without_a_selected_guide_in_both_languages() => WithTool((t, window, canvas) =>
    {
        using var tools = new CanvasToolsViewModel(t.Vm, t.Panels);
        Assert.True(tools.CanUseCurve);
        tools.Active = CanvasToolKind.Curve;
        Assert.True(tools.IsCurveActive);
        Assert.Equal(Localizer.Instance["Tool_Curve_Tip"], tools.CurveTip);

        t.Panels.Sets.SelectedItem = null;
        Assert.False(tools.CanUseCurve);
        Assert.Equal(CanvasToolKind.Select, tools.Active);
        Assert.Null(t.Tool.Overlay());
        Assert.False(t.Tool.PointerPressed(Screen(t, canvas, 0), KeyModifiers.None, 1));
        tools.Active = CanvasToolKind.Curve;
        Assert.Equal(CanvasToolKind.Select, tools.Active);
        foreach (var culture in new[] { Localizer.English, Localizer.Polish })
        {
            Localizer.Instance.SetCulture(culture);
            Assert.Equal(Localizer.Instance["Tool_Curve_Unavailable"], tools.CurveTip);
            Assert.False(string.IsNullOrWhiteSpace(tools.CurveTip));
        }
        foreach (var key in new[] { "Tool_Curve_Unavailable", "Tool_Curve_Tip", GuideCurveTargets.TurnsBackKey, "Curve_Error_MinNodes" })
            Assert.NotEqual(Text(key, CultureInfo.InvariantCulture), Text(key, Localizer.Polish));
        Localizer.Instance.SetCulture(Localizer.English);

        // a straight set: still off; turned into a guide: on
        t.Vm.ApplyEdit(p => ProjectEdits.SetStripSetGeometry(p, t.SetId, new StraightGeometry(0, RelLength.Zero)));
        t.Panels.Sets.Select(t.SetId);
        Assert.False(tools.CanUseCurve);
        Assert.Null(t.Tool.Overlay());
        t.Vm.ApplyEdit(p => ProjectEdits.SetStripSetGeometry(p, t.SetId, new BezierGuideGeometry(0, SCurve)));
        Assert.True(tools.CanUseCurve);
        Assert.NotNull(t.Tool.Overlay());
    });

    /// <summary>Stability: 30 node drags, each undone and redone in order, give back every guide.</summary>
    [Fact]
    public void Thirty_node_drags_undo_and_redo_through_every_intermediate_guide() => WithTool((t, window, canvas) =>
    {
        Shrink(window); // each edit redraws the raster preview; 160×100 DIP keeps 90 edits fast
        var undo = t.Vm.UndoCount;
        var paths = new List<BezierPath> { t.Path };
        for (var i = 0; i < 30; i++)
        {
            var node = Screen(t, canvas, i % 2 == 0 ? 0 : 3);
            var k = i / 2; // each node walks a small square and comes back
            var step = new Vector(k % 2 == 0 ? 4 : -4, k % 4 < 2 ? 3 : -3);
            window.MouseMove(node, RawInputModifiers.None);
            window.MouseDown(node, MouseButton.Left, RawInputModifiers.None);
            window.MouseMove(node + step / 2, RawInputModifiers.LeftMouseButton);
            window.MouseMove(node + step, RawInputModifiers.LeftMouseButton);
            window.MouseUp(node + step, MouseButton.Left, RawInputModifiers.None);
            Assert.NotEqual(paths[^1], t.Path);
            paths.Add(t.Path);
        }
        Dispatcher.UIThread.RunJobs();
        Assert.Equal(undo + 30, t.Vm.UndoCount);

        for (var i = 29; i >= 0; i--)
        {
            Assert.True(t.Vm.Undo());
            Assert.Equal(paths[i], t.Path);
        }
        for (var i = 1; i <= 30; i++)
        {
            Assert.True(t.Vm.Redo());
            Assert.Equal(paths[i], t.Path);
        }
        Dispatcher.UIThread.RunJobs();
        Assert.Equal(0, t.Vm.RedoCount);
        Assert.Null(canvas.ViewModel.LastError);
    });

    /// <summary>In the main window: tooltips follow the selection and the language, P picks Curve, a node drag goes
    /// through the canvas, Ctrl+Z undoes it, autosave writes it; V goes back.</summary>
    [Fact]
    public void Main_window_switches_to_the_curve_tool_and_Ctrl_Z_undoes_a_drag() => ProjectWorld.Run(async w =>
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
            Assert.False(window.CurveToolButton.IsEnabled);
            Assert.Equal(Localizer.Instance["Tool_Curve_Unavailable"], ToolTip.GetTip(window.CurveToolButton) as string);
            w.Vm.ApplyEdit(p =>
            {
                p = ProjectEdits.SetCanvas(p, Core.Model.Canvas.TryCreate(300, 200).Canvas!);
                // A photo hides the start card, which would cover the guide on the canvas.
                p = ProjectEdits.AddSource(p, 300, 200, new SourceFileRef(w.PathIn("gone", "photo.png")), out _);
                p = ProjectEdits.AddStripSet(p, out var id);
                return ProjectEdits.SetStripSetGeometry(p, id, new BezierGuideGeometry(0, SCurve));
            });
            Dispatcher.UIThread.RunJobs();
            // 1:1 view of a small canvas: the raster preview redraws 300×200 screen pixels per edit, not the whole canvas area.
            window.PreviewCanvas.ActualSize();
            var setId = w.Vm.Project.StripSets[0].Id;
            window.Panels!.Sets.Select(setId);
            Dispatcher.UIThread.RunJobs();
            Assert.True(window.CurveToolButton.IsEnabled);
            Assert.Equal(Localizer.Instance["Tool_Curve_Tip"], ToolTip.GetTip(window.CurveToolButton) as string);
            Localizer.Instance.SetCulture(Localizer.Polish);
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(Text("Tool_Curve_Tip", Localizer.Polish), ToolTip.GetTip(window.CurveToolButton) as string);
            Assert.StartsWith(Text("Tool_Curve", Localizer.Polish), Text("Tool_Curve_Tip", Localizer.Polish));

            window.PreviewCanvas.Focus();
            window.KeyPress(MainWindow.CurveToolKey, RawInputModifiers.None, PhysicalKey.P, "p");
            Assert.Same(window.CurveTool, window.PreviewCanvas.Tool);
            Assert.True(window.CurveToolButton.IsChecked);
            Assert.False(window.SelectToolButton.IsChecked);

            var canvas = window.PreviewCanvas;
            var path = () => ((BezierGuideGeometry)w.Vm.Project.StripSets[0].Geometry).Path;
            var node = canvas.TranslatePoint(NodeOnScreen(w.Vm.Project, canvas, 3), window)!.Value;
            Drag(window, node, [node + new Vector(-10, 10), node + new Vector(-20, 25)]);
            Assert.NotEqual(SCurve, path());
            Assert.True(w.Vm.IsDirty);
            w.Clock.Advance(TimeSpan.FromSeconds(61));
            Assert.Equal(AutosaveOutcome.Written, w.Vm.AutosaveTick());

            window.KeyPress(Key.Z, RawInputModifiers.Control, PhysicalKey.Z, null);
            window.KeyRelease(Key.Z, RawInputModifiers.Control, PhysicalKey.Z, null);
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(SCurve, path());

            window.KeyPress(MainWindow.SelectToolKey, RawInputModifiers.None, PhysicalKey.V, "v");
            Assert.IsType<SourceTransformTool>(window.PreviewCanvas.Tool);
            window.KeyPress(MainWindow.CurveToolKey, RawInputModifiers.None, PhysicalKey.P, "p");
            Assert.Same(window.CurveTool, window.PreviewCanvas.Tool);
            window.Panels.Sets.SelectedItem = null;
            Dispatcher.UIThread.RunJobs();
            Assert.False(window.CurveToolButton.IsEnabled);
            Assert.Equal(Text("Tool_Curve_Unavailable", Localizer.Polish), ToolTip.GetTip(window.CurveToolButton) as string);
            Assert.True(window.SelectToolButton.IsChecked);
            Assert.IsType<SourceTransformTool>(window.PreviewCanvas.Tool);
        }
        finally
        {
            w.Dialogs.SaveChanges = SaveChangesAnswer.Discard;
            window.Close();
            await UiAsync.Until(() => closed, "window closed");
            Localizer.Instance.SetCulture(Localizer.English);
        }
    });

    /// <summary>Snapshot: demo scene with a guide set, its curve, nodes and handles (node 1 selected).</summary>
    [Fact]
    [Trait("Category", "Slow")]
    public void Snapshot_of_the_edited_guide() => Ui.Run(() =>
    {
        var root = Directory.CreateTempSubdirectory("pw-bez1-");
        var vm = new ProjectViewModel(AppSettings.Defaults(root.FullName), new PanelsTests.NoDialogs());
        var panels = new PanelsViewModel(vm);
        var (demo, sources) = DemoScene.Create(480, 320);
        var guide = new BezierPath(Collections.ValueList.Of(
            new RelPoint(-0.42, 0.05), new RelPoint(-0.3, -0.12), new RelPoint(-0.16, -0.1), new RelPoint(-0.04, 0.0),
            new RelPoint(0.08, 0.1), new RelPoint(0.24, 0.14), new RelPoint(0.42, -0.04)));
        var setId = demo.StripSets[0].Id;
        demo = ProjectEdits.SetStripSetGeometry(demo, setId, new BezierGuideGeometry(30, Rotate(guide, 30)));
        vm.ApplyEdit(demo);
        panels.Sets.Select(setId);
        var scene = new CanvasScene(vm.Project, sources);
        vm.ProjectChanged += (_, _) => scene.Set(vm.Project);
        var canvas = new PreviewCanvas { Scene = scene };
        var tool = new CurveTool(vm, panels, canvas, new GuideCurveTargets(vm, panels));
        canvas.Tool = tool;
        var window = new Window { Width = 560, Height = 380, Content = canvas };
        window.Show();
        Dispatcher.UIThread.RunJobs();
        try
        {
            var node = NodeOnScreen(vm.Project, canvas, 3);
            window.MouseDown(node, MouseButton.Left, RawInputModifiers.None);
            window.MouseUp(node, MouseButton.Left, RawInputModifiers.None);
            Assert.Equal(1, tool.SelectedNode);
            using var frame = window.CaptureRenderedFrame() ?? throw new InvalidOperationException("No frame.");
            Dispatcher.UIThread.RunJobs();
            Assert.Null(canvas.ViewModel.LastError);
            var path = Path.Combine(Ui.SnapshotDir(), "BEZ1-prowadnica.png");
            frame.Save(path, PngBitmapEncoderOptions.Default);
            var px = Pixel(frame, (int)Math.Round(node.X), (int)Math.Round(node.Y));
            Assert.True(IsAccent(px), $"selected node pixel {px:X8}");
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

    /// <summary>Pw.Color.Accent #5B9BFF in BGRA or RGBA byte order.</summary>
    private static void Shrink(Window window)
    {
        window.Width = 160;
        window.Height = 100;
        Dispatcher.UIThread.RunJobs();
        window.CaptureRenderedFrame()?.Dispose();
    }

    private static bool IsAccent(uint px)
    {
        int c0 = (int)(px & 0xFF), c1 = (int)(px >> 8 & 0xFF), c2 = (int)(px >> 16 & 0xFF);
        static bool Near(int a, int b) => Math.Abs(a - b) <= 8;
        return Near(c1, 0x9B) && ((Near(c2, 0x5B) && Near(c0, 0xFF)) || (Near(c0, 0x5B) && Near(c2, 0xFF)));
    }

    private static uint Pixel(WriteableBitmap frame, int x, int y)
    {
        using var fb = frame.Lock();
        return (uint)System.Runtime.InteropServices.Marshal.ReadInt32(fb.Address + y * fb.RowBytes + x * 4);
    }

    private static BezierPath Rotate(BezierPath path, double deg)
    {
        var r = deg * Math.PI / 180;
        return new BezierPath(Collections.ValueList<RelPoint>.From(path.Points.Select(p =>
            new RelPoint(Math.Cos(r) * p.X - Math.Sin(r) * p.Y, Math.Sin(r) * p.X + Math.Cos(r) * p.Y))));
    }

    private static string Text(string key, CultureInfo culture) =>
        Localizer.Resources.GetResourceSet(culture, createIfNotExists: true, tryParents: false)!.GetString(key)!;

    /// <summary>Parameter of the joint of a split S curve: the new node projected back onto the original segment.</summary>
    private static double SplitAt(BezierPath split)
    {
        var node = split.Points[3];
        var (bestT, best) = (0.0, double.PositiveInfinity);
        for (var i = 0; i <= 10000; i++)
        {
            var p = BezierPathEdits.PointAt(SCurve, 0, i / 10000.0);
            var d = (p.X - node.X) * (p.X - node.X) + (p.Y - node.Y) * (p.Y - node.Y);
            if (d < best) (bestT, best) = (i / 10000.0, d);
        }
        return bestT;
    }

    private static Point Screen(Fixture t, PreviewCanvas canvas, int point) => ToScreen(t, canvas, t.Path.Points[point]);

    private static Point ToScreen(Fixture t, PreviewCanvas canvas, RelPoint p) => ToScreen(t.Vm.Project, canvas, p);

    private static Point ToScreen(Project project, PreviewCanvas canvas, RelPoint p)
    {
        var c = project.Canvas;
        return canvas.CanvasToScreen(new Point(c.WidthPx / 2.0 + p.X * c.LongSidePx, c.HeightPx / 2.0 + p.Y * c.LongSidePx));
    }

    private static Point NodeOnScreen(Project project, PreviewCanvas canvas, int point) =>
        ToScreen(project, canvas, ((BezierGuideGeometry)project.StripSets[0].Geometry).Path.Points[point]);

    private static void Drag(Window window, Point from, Point[] path, RawInputModifiers modifiers = RawInputModifiers.None)
    {
        window.MouseMove(from, modifiers);
        window.MouseDown(from, MouseButton.Left, modifiers);
        foreach (var p in path) window.MouseMove(p, modifiers | RawInputModifiers.LeftMouseButton);
        window.MouseUp(path[^1], MouseButton.Left, modifiers);
        Dispatcher.UIThread.RunJobs();
    }

    /// <summary>
    /// Two left clicks at <paramref name="at"/> (canvas DIP) raised on the canvas, the second with click count 2. The headless
    /// window stamps its input with the wall clock, so two presses sent through it count as a double click only when the
    /// machine gets from one to the other within the double-click time; here the click count is part of the events.
    /// </summary>
    private static void DoubleClick(PreviewCanvas canvas, Point at)
    {
        var root = TopLevel.GetTopLevel(canvas)!;
        var position = canvas.TranslatePoint(at, root)!.Value;
        using var pointer = new Pointer(Pointer.GetNextFreeId(), PointerType.Mouse, isPrimary: true);
        var pressed = new PointerPointProperties(RawInputModifiers.LeftMouseButton, PointerUpdateKind.LeftButtonPressed);
        var released = new PointerPointProperties(RawInputModifiers.None, PointerUpdateKind.LeftButtonReleased);
        ulong timestamp = 0;
        for (var clickCount = 1; clickCount <= 2; clickCount++)
        {
            canvas.RaiseEvent(new PointerPressedEventArgs(canvas, pointer, root, position, timestamp += 50, pressed, KeyModifiers.None, clickCount));
            canvas.RaiseEvent(new PointerReleasedEventArgs(canvas, pointer, root, position, timestamp += 50, released, KeyModifiers.None, MouseButton.Left));
            pointer.Capture(null); // the mouse device releases its implicit capture on button up
        }
    }

    private sealed record Fixture(ProjectViewModel Vm, PanelsViewModel Panels, CurveTool Tool, StripSetId SetId)
    {
        public BezierPath Path => ((BezierGuideGeometry)Vm.Project.StripSets.First(s => s.Id == SetId).Geometry).Path;
    }

    /// <summary>Window <see cref="WindowWidth"/>×<see cref="WindowHeight"/> DIP with the canvas and the Curve tool; the guide set is selected.</summary>
    private static void WithTool(Action<Fixture, Window, PreviewCanvas> body) => Ui.Run(() =>
    {
        var root = Directory.CreateTempSubdirectory("pw-bez1-");
        var vm = new ProjectViewModel(AppSettings.Defaults(root.FullName), new PanelsTests.NoDialogs());
        var panels = new PanelsViewModel(vm);
        StripSetId id = default;
        vm.ApplyEdit(p =>
        {
            p = ProjectEdits.SetCanvas(p, Core.Model.Canvas.TryCreate(300, 200).Canvas!);
            p = ProjectEdits.AddStripSet(p, out id);
            return ProjectEdits.SetStripSetGeometry(p, id, new BezierGuideGeometry(0, SCurve));
        });
        panels.Sets.Select(id);
        var canvas = new PreviewCanvas { Scene = new CanvasScene(vm.Project) };
        var tool = new CurveTool(vm, panels, canvas, new GuideCurveTargets(vm, panels));
        canvas.Tool = tool;
        var window = new Window { Width = WindowWidth, Height = WindowHeight, Content = canvas };
        window.Show();
        Dispatcher.UIThread.RunJobs();
        try
        {
            body(new Fixture(vm, panels, tool, id), window, canvas);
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
