using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Threading;
using PhotoWeaving.App.CanvasView;
using PhotoWeaving.App.Localization;
using PhotoWeaving.App.ViewModels;
using PhotoWeaving.Core.Model;

namespace PhotoWeaving.App.Tests;

/// <summary>
/// Select tool gestures on the canvas for the selected source. Small headless window without
/// captured frames (the preview is never rasterised), canvas 300×200, source 400×300.
/// </summary>
public sealed class SourceTransformToolTests
{
    private const double Eps = 1e-9;

    [Fact]
    public void Drag_moves_by_the_canvas_vector_at_any_view_zoom() => WithTool((t, window, canvas) =>
    {
        foreach (var viewZoom in new[] { 1.0, 2.5, 0.5 })
        {
            if (viewZoom != 1.0) canvas.ZoomAt(viewZoom, new Point(320, 200));
            var zoom = canvas.View!.Value.Zoom; // device px per canvas px; headless scaling is 1
            var before = t.Transform;
            var undo = t.Vm.UndoCount;
            var start = canvas.CanvasToScreen(new Point(150, 100));
            Assert.Equal(SourceHandle.Move, t.Tool.HitTest(start, KeyModifiers.None));
            Drag(window, start, [start + new Vector(10, 5), start + new Vector(40, -25)]);

            var after = t.Transform;
            double l = t.Vm.Project.Canvas.LongSidePx;
            Assert.Equal(before.Offset.X + 40 / zoom / l, after.Offset.X, Eps);
            Assert.Equal(before.Offset.Y - 25 / zoom / l, after.Offset.Y, Eps);
            Assert.Equal(before.Scale, after.Scale);
            Assert.Equal(before.RotationDeg, after.RotationDeg);
            Assert.Equal(undo + 1, t.Vm.UndoCount);
            Assert.False(canvas.IsInteracting);
        }
    });

    [Fact]
    public void Rotation_keeps_the_centre_and_Shift_snaps_to_15_degrees() => WithTool((t, window, canvas) =>
    {
        var start = t.Transform;
        var centre = t.Tool.Overlay()!.Centre;
        // "Fit in canvas" fills the view height: the handle above the top edge would be outside, so it sits inside
        Assert.True(new Rect(canvas.Bounds.Size).Contains(t.Tool.Overlay()!.RotateHandle));
        // Ctrl + drag a quarter turn clockwise on screen (y down)
        Drag(window, centre + new Vector(100, 0), [centre + new Vector(70, 70), centre + new Vector(0, 100)], RawInputModifiers.Control);
        var turned = t.Transform;
        Assert.Equal(90, turned.RotationDeg, 1e-6);
        Assert.Equal(start.Offset.X, turned.Offset.X, 1e-12);
        Assert.Equal(start.Offset.Y, turned.Offset.Y, 1e-12);
        Assert.Equal(start.Scale, turned.Scale);

        // rotation handle with Shift: +37° snaps the total 127° to 120°
        var overlay = t.Tool.Overlay()!;
        Assert.Equal(SourceHandle.Rotate, t.Tool.HitTest(overlay.RotateHandle, KeyModifiers.None));
        Drag(window, overlay.RotateHandle, [Rotate(overlay.RotateHandle, overlay.Centre, 20), Rotate(overlay.RotateHandle, overlay.Centre, 37)],
            RawInputModifiers.Shift);
        Assert.Equal(120, t.Transform.RotationDeg, 1e-9);
        Assert.Equal(start.Offset.X, t.Transform.Offset.X, 1e-12);
        Assert.Equal(start.Offset.Y, t.Transform.Offset.Y, 1e-12);
        Assert.Equal(centre.X, t.Tool.Overlay()!.Centre.X, 1e-6);
        Assert.Equal(centre.Y, t.Tool.Overlay()!.Centre.Y, 1e-6);
    });

    [Fact]
    public void Each_gesture_is_one_undo_step_and_Esc_cancels() => WithTool((t, window, canvas) =>
    {
        var start = t.Transform;
        var undo = t.Vm.UndoCount;
        var corner = t.Tool.Overlay()!.Corners[2];
        var centre = t.Tool.Overlay()!.Centre;
        Assert.Equal(SourceHandle.ScaleBottomRight, t.Tool.HitTest(corner, KeyModifiers.None));
        Drag(window, corner, [centre + (corner - centre) * 0.8, centre + (corner - centre) * 0.6]);
        Assert.Equal(start.Scale * 0.6, t.Transform.Scale, 1e-6);
        Assert.Equal(start.Offset, t.Transform.Offset);

        var cursor = centre + new Vector(-30, 20);
        var pivot = canvas.ScreenToCanvas(cursor);
        var sourcePoint = SourcePixel(t, pivot);
        for (var i = 0; i < 3; i++) window.MouseWheel(cursor, new Vector(0, 1), RawInputModifiers.Control);
        Assert.True(t.Tool.IsWheelGesture);
        Assert.True(canvas.IsInteracting);
        t.Clock.Advance(SourceTransformTool.WheelSettle - TimeSpan.FromMilliseconds(1));
        Dispatcher.UIThread.RunJobs();
        Assert.True(t.Tool.IsWheelGesture);
        t.SettleWheel();
        Assert.False(t.Tool.IsWheelGesture);
        Assert.False(canvas.IsInteracting);
        Assert.Equal(start.Scale * 0.6 * Math.Pow(SourceTransformTool.WheelScaleStep, 3), t.Transform.Scale, 1e-6);
        var stays = SourcePixel(t, pivot);
        Assert.Equal(sourcePoint.X, stays.X, 1e-6);
        Assert.Equal(sourcePoint.Y, stays.Y, 1e-6);
        Assert.Equal(undo + 2, t.Vm.UndoCount);

        var settled = t.Transform;
        window.MouseDown(centre, MouseButton.Left, RawInputModifiers.None);
        window.MouseMove(centre + new Vector(60, 0), RawInputModifiers.LeftMouseButton);
        Assert.NotEqual(settled, t.Transform);
        window.KeyPress(Key.Escape, RawInputModifiers.None, PhysicalKey.Escape, null);
        window.MouseUp(centre + new Vector(60, 0), MouseButton.Left, RawInputModifiers.None);
        Assert.Equal(settled, t.Transform);
        Assert.Equal(undo + 2, t.Vm.UndoCount);
        Assert.False(canvas.IsInteracting);

        Assert.True(t.Vm.Undo());
        Assert.Equal(start.Scale * 0.6, t.Transform.Scale, 1e-6);
        Assert.True(t.Vm.Undo());
        Assert.Equal(start, t.Transform);
    });

    /// <summary>A panel drag started within <see cref="SourceTransformTool.WheelSettle"/> of a Ctrl + wheel gesture
    /// closes the wheel group first; the late timer tick does not throw and each gesture stays one undo step.</summary>
    [Fact]
    public void Panel_drag_during_the_wheel_settle_closes_the_wheel_gesture_first() => WithTool((t, window, canvas) =>
    {
        var start = t.Transform;
        var undo = t.Vm.UndoCount;
        var centre = t.Tool.Overlay()!.Centre;
        for (var i = 0; i < 2; i++) window.MouseWheel(centre, new Vector(0, 1), RawInputModifiers.Control);
        Assert.True(t.Tool.IsWheelGesture);
        var wheeled = t.Transform;

        t.Panels.Editor.BeginDrag();
        Assert.False(t.Tool.IsWheelGesture);
        Assert.False(canvas.IsInteracting);
        t.Panels.Editor.Apply(p => ProjectEdits.SetSourceTransform(p, t.Id, wheeled with { RotationDeg = wheeled.RotationDeg + 5 }));
        t.SettleWheel(); // the settle timer tick
        t.Panels.Editor.EndDrag();

        Assert.Equal(undo + 2, t.Vm.UndoCount);
        Assert.True(t.Vm.Undo());
        Assert.Equal(wheeled, t.Transform);
        Assert.True(t.Vm.Undo());
        Assert.Equal(start, t.Transform);
    });

    /// <summary>Reverse order: a wheel gesture opened inside a running panel drag is closed before that drag ends.</summary>
    [Fact]
    public void Wheel_gesture_inside_a_panel_drag_is_closed_before_the_drag_ends() => WithTool((t, window, canvas) =>
    {
        var start = t.Transform;
        var undo = t.Vm.UndoCount;
        var centre = t.Tool.Overlay()!.Centre;
        t.Panels.Editor.BeginDrag();
        t.Panels.Editor.Apply(p => ProjectEdits.SetSourceTransform(p, t.Id, start with { RotationDeg = start.RotationDeg + 5 }));
        window.MouseWheel(centre, new Vector(0, 1), RawInputModifiers.Control);
        Assert.True(t.Tool.IsWheelGesture);
        t.Panels.Editor.EndDrag();
        Assert.False(t.Tool.IsWheelGesture);
        Assert.False(canvas.IsInteracting);
        t.SettleWheel();

        Assert.Equal(undo + 1, t.Vm.UndoCount);
        Assert.True(t.Vm.Undo());
        Assert.Equal(start, t.Transform);
    });

    [Fact]
    public void Without_a_selected_source_wheel_and_drag_belong_to_the_view() => WithTool((t, window, canvas) =>
    {
        t.Vm.Sources.SelectedItem = null;
        var start = t.Transform;
        Assert.Null(t.Tool.Overlay());
        var zoom = canvas.View!.Value.Zoom;
        window.MouseWheel(new Point(320, 200), new Vector(0, 1), RawInputModifiers.Control);
        Assert.Equal(zoom * PreviewCanvas.WheelZoomStep, canvas.View!.Value.Zoom, 9);
        Drag(window, new Point(320, 200), [new Point(360, 220)]);
        Assert.Equal(start, t.Transform);
        Assert.False(t.Tool.IsWheelGesture);
    });

    /// <summary>A field edit within <see cref="SourceTransformTool.WheelSettle"/> of Ctrl + wheel is its own undo step.</summary>
    [Fact]
    public void Field_edit_during_the_wheel_settle_is_a_separate_undo_step() => WithTool((t, window, canvas) =>
    {
        var start = t.Transform;
        var undo = t.Vm.UndoCount;
        var inspector = Assert.IsType<SourceInspectorViewModel>(t.Panels.Content);
        var centre = t.Tool.Overlay()!.Centre;
        for (var i = 0; i < 2; i++) window.MouseWheel(centre, new Vector(0, 1), RawInputModifiers.Control);
        Assert.True(t.Tool.IsWheelGesture);
        var wheeled = t.Transform;

        inspector.Rotation.FieldValue = 30m;
        Assert.False(t.Tool.IsWheelGesture);
        Assert.False(canvas.IsInteracting);
        Assert.Equal(30, t.Transform.RotationDeg, 1e-9);
        t.SettleWheel(); // the late settle timer tick

        Assert.Equal(undo + 2, t.Vm.UndoCount);
        Assert.True(t.Vm.Undo());
        Assert.Equal(wheeled, t.Transform);
        Assert.True(t.Vm.Undo());
        Assert.Equal(start, t.Transform);
    });

    /// <summary>Ctrl+Z (the undo command) within <see cref="SourceTransformTool.WheelSettle"/> undoes the wheel gesture.</summary>
    [Fact]
    public void Undo_during_the_wheel_settle_undoes_the_wheel_gesture() => WithTool((t, window, canvas) =>
    {
        var start = t.Transform;
        var undo = t.Vm.UndoCount;
        var centre = t.Tool.Overlay()!.Centre;
        for (var i = 0; i < 2; i++) window.MouseWheel(centre, new Vector(0, 1), RawInputModifiers.Control);
        Assert.True(t.Tool.IsWheelGesture);
        var wheeled = t.Transform;
        Assert.NotEqual(start, wheeled);

        Assert.True(t.Vm.UndoCommand.CanExecute(null));
        t.Vm.UndoCommand.Execute(null);
        Assert.False(t.Tool.IsWheelGesture);
        Assert.False(canvas.IsInteracting);
        Assert.Equal(start, t.Transform);
        Assert.Equal(undo, t.Vm.UndoCount);
        t.SettleWheel(); // the late settle timer tick

        Assert.True(t.Vm.RedoCommand.CanExecute(null));
        t.Vm.RedoCommand.Execute(null);
        Assert.Equal(wheeled, t.Transform);
    });

    [Fact]
    public void Panel_fields_and_canvas_stay_in_sync() => WithTool((t, window, canvas) =>
    {
        var inspector = Assert.IsType<SourceInspectorViewModel>(t.Panels.Content);
        var notified = new List<string?>();
        inspector.X.PropertyChanged += (_, e) => notified.Add(e.PropertyName);
        var start = canvas.CanvasToScreen(new Point(150, 100));
        Drag(window, start, [start + new Vector(30, 0)]);
        Assert.Contains(nameof(NumberFieldViewModel.FieldValue), notified);
        var px = t.Transform.Offset.X * t.Vm.Project.Canvas.LongSidePx;
        Assert.Equal((double)inspector.X.FieldValue!.Value, px, 0.05);

        // panel → canvas: the overlay follows field edits
        inspector.X.FieldValue = 20m;
        Assert.Equal(canvas.CanvasToScreen(new Point(150 + 20, 0)).X, t.Tool.Overlay()!.Centre.X, 1e-6);
        inspector.Rotation.FieldValue = 30m;
        var corners = t.Tool.Overlay()!.Corners;
        var edge = corners[1] - corners[0];
        Assert.Equal(30, Math.Atan2(edge.Y, edge.X) * 180 / Math.PI, 1e-6);
    });

    private static Point Rotate(Point p, Point about, double deg)
    {
        var rad = deg * Math.PI / 180;
        double dx = p.X - about.X, dy = p.Y - about.Y;
        return new Point(about.X + Math.Cos(rad) * dx - Math.Sin(rad) * dy, about.Y + Math.Sin(rad) * dx + Math.Cos(rad) * dy);
    }

    private static (double X, double Y) SourcePixel(Fixture t, Point canvasPx)
    {
        var source = t.Vm.Project.Sources[0];
        return Framing.SourceToCanvas(t.Vm.Project.Canvas, source).Inverse().Apply(canvasPx.X, canvasPx.Y);
    }

    private static void Drag(Window window, Point from, Point[] path, RawInputModifiers modifiers = RawInputModifiers.None)
    {
        window.MouseMove(from, modifiers);
        window.MouseDown(from, MouseButton.Left, modifiers);
        foreach (var p in path) window.MouseMove(p, modifiers | RawInputModifiers.LeftMouseButton);
        window.MouseUp(path[^1], MouseButton.Left, modifiers);
        Dispatcher.UIThread.RunJobs();
    }

    private sealed record Fixture(ProjectViewModel Vm, PanelsViewModel Panels, SourceTransformTool Tool, SourceId Id, ManualClock Clock)
    {
        public SourceTransform Transform => Vm.Project.Sources.First(s => s.Id == Id).Transform;

        /// <summary>The settle pause after the last wheel notch passes on the project clock; its tick runs on the UI thread.</summary>
        public void SettleWheel()
        {
            Clock.Advance(SourceTransformTool.WheelSettle);
            Dispatcher.UIThread.RunJobs();
        }
    }

    /// <summary>Window 640×400 with the canvas and the tool; the source is selected and placed with "Fit in canvas" (all handles visible).</summary>
    private static void WithTool(Action<Fixture, Window, PreviewCanvas> body) => Ui.Run(() =>
    {
        var root = Directory.CreateTempSubdirectory("pw-transform-");
        // The wheel settle pause runs on this clock: a slow machine cannot split one wheel gesture in two.
        var clock = new ManualClock();
        var vm = new ProjectViewModel(AppSettings.Defaults(root.FullName), new PanelsTests.NoDialogs(), clock);
        var panels = new PanelsViewModel(vm);
        SourceId id = default;
        vm.ApplyEdit(p => ProjectEdits.AddSource(ProjectEdits.SetCanvas(p, Core.Model.Canvas.TryCreate(300, 200).Canvas!),
            400, 300, new SourceFileRef(Path.Combine(Path.GetTempPath(), "transform-source.jpg")), out id));
        vm.ApplyEdit(p => ProjectEdits.SetSourceTransform(p, id, SourceTransformMath.Fit(p.Canvas, p.Sources[0])));
        vm.Sources.SelectedItem = vm.Sources.Find(id);
        var canvas = new PreviewCanvas { Scene = new CanvasScene(vm.Project) };
        var tool = new SourceTransformTool(vm, panels, canvas);
        canvas.SourceTool = tool;
        var window = new Window { Width = 640, Height = 400, Content = canvas };
        window.Show();
        Dispatcher.UIThread.RunJobs();
        try
        {
            body(new Fixture(vm, panels, tool, id, clock), window, canvas);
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
