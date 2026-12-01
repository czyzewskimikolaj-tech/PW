using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.LogicalTree;
using Avalonia.Threading;
using PhotoWeaving.App.CanvasView;
using PhotoWeaving.App.Localization;
using PhotoWeaving.App.ViewModels;
using PhotoWeaving.App.Views;
using PhotoWeaving.Core.Files;
using PhotoWeaving.Core.Model;
using PhotoWeaving.Core.Weave;
using PhotoWeaving.Render.Sources;

namespace PhotoWeaving.App.Tests;

/// <summary>
/// Manual over/under overrides on the canvas with the Brush tool: click flips, drag paints, clear.
/// Small headless window (320×200 DIP, canvas 300×200 px fitted at 1:1; the raster preview costs per screen pixel);
/// sources are in-memory images (opaque or fully transparent).
/// </summary>
public sealed class BrushToolTests
{
    private const double Cx = 150, Cy = 100;

    [Fact]
    public void Click_flips_the_crossing_and_undo_restores_it() => WithTool(2, [false, false], (t, window, canvas) =>
    {
        var pair = new StripPair(S(t, 0, 0), S(t, 1, 0));
        Assert.Equal(S(t, 0, 0), TopAt(t, Cx, Cy));
        var undo = t.Vm.UndoCount;
        Click(window, canvas.CanvasToScreen(new Point(Cx, Cy)));

        Assert.Equal(S(t, 1, 0), TopAt(t, Cx, Cy));
        Assert.Equal(S(t, 1, 0), t.Vm.Project.Overrides.Entries[pair].Top);
        Assert.Equal(undo + 1, t.Vm.UndoCount);
        Assert.Equal(1, t.Panels.Overrides.Count);
        Assert.False(t.Tool.IsDragging);

        Assert.True(t.Vm.Undo());
        Assert.Equal(S(t, 0, 0), TopAt(t, Cx, Cy));
        Assert.Equal(0, t.Panels.Overrides.Count);

        Click(window, canvas.CanvasToScreen(new Point(-5, Cy))); // outside the canvas
        Assert.Equal(Localizer.Instance["Brush_NoCrossing"], t.Panels.Editor.Error);
        Assert.Equal(undo, t.Vm.UndoCount);
    });

    /// <summary>A click the user did not finish (tool switched, capture lost) flips nothing.</summary>
    [Fact]
    public void A_pending_click_is_dropped_when_the_tool_switches_or_the_capture_is_lost() => WithTool(2, [false, false], (t, window, canvas) =>
    {
        var undo = t.Vm.UndoCount;
        var at = canvas.CanvasToScreen(new Point(Cx, Cy));
        window.MouseMove(at, RawInputModifiers.None);
        window.MouseDown(at, MouseButton.Left, RawInputModifiers.None);
        Assert.True(t.Tool.IsDragging);
        canvas.Tool = null;
        window.MouseUp(at, MouseButton.Left, RawInputModifiers.None);
        canvas.Tool = t.Tool;
        Assert.False(t.Tool.IsDragging);
        Assert.Empty(t.Vm.Project.Overrides.Entries);

        IPointer? pointer = null;
        canvas.AddHandler(InputElement.PointerPressedEvent, (_, e) => pointer = e.Pointer, RoutingStrategies.Tunnel, handledEventsToo: true);
        window.MouseDown(at, MouseButton.Left, RawInputModifiers.None);
        Assert.True(t.Tool.IsDragging);
        Assert.NotNull(pointer);
        pointer.Capture(null); // as on Alt+Tab with the button held
        Assert.False(t.Tool.IsDragging);
        window.MouseUp(at, MouseButton.Left, RawInputModifiers.None);
        Dispatcher.UIThread.RunJobs();
        Assert.Empty(t.Vm.Project.Overrides.Entries);
        Assert.Equal(undo, t.Vm.UndoCount);
    });

    [Fact]
    public void Click_in_a_transparent_place_flips_the_two_highest_visible_strips() => WithTool(3, null, (t, window, canvas) =>
    {
        var stack = WeaveScene.Create(t.Vm.Project).StackAt(Cx + 0.5, Cy + 0.5).Select(l => l.Strip).ToList();
        Assert.Equal(3, stack.Count);
        var hidden = stack[^1];
        t.Vm.ApplyEdit(p => ProjectEdits.SetStripSetSources(p, hidden.Set, [t.Transparent]));
        var undo = t.Vm.UndoCount;

        Click(window, canvas.CanvasToScreen(new Point(Cx, Cy)));

        var pair = new StripPair(stack[^2], stack[^3]);
        Assert.Equal(stack[^3], t.Vm.Project.Overrides.Entries[pair].Top);
        Assert.Single(t.Vm.Project.Overrides.Entries);
        var after = WeaveScene.Create(t.Vm.Project).StackAt(Cx + 0.5, Cy + 0.5).Select(l => l.Strip).ToList();
        Assert.True(after.IndexOf(stack[^3]) > after.IndexOf(stack[^2]));
        Assert.Equal(undo + 1, t.Vm.UndoCount);
    });

    [Fact]
    public void A_brush_stroke_sets_many_overrides_in_one_undo_step_and_Esc_drops_it() => WithTool(2, [false, false], (t, window, canvas) =>
    {
        var a = t.Vm.Project.StripSets[0].Id;
        var b = t.Vm.Project.StripSets[1].Id;
        t.Panels.Sets.Select(a);
        t.Panels.Overrides.Mode = BrushMode.Down;
        var undo = t.Vm.UndoCount;
        var from = canvas.CanvasToScreen(new Point(40, Cy));
        var to = canvas.CanvasToScreen(new Point(260, Cy));
        Drag(window, from, [from + new Vector(5, 0), (from + to) / 2, to]);
        Dispatcher.UIThread.RunJobs();

        var entries = t.Vm.Project.Overrides.Entries;
        Assert.True(entries.Count >= 8, $"{entries.Count} overrides");
        Assert.All(entries, e => Assert.Equal(b, e.Value.Top.Set));
        Assert.All(entries.Keys, k => Assert.Equal(b, WeaveOrder.Relation(t.Vm.Project, k).Top.Set));
        Assert.Equal(undo + 1, t.Vm.UndoCount);
        Assert.False(canvas.IsInteracting);
        Assert.True(t.Vm.Undo());
        Assert.Empty(t.Vm.Project.Overrides.Entries);

        window.MouseDown(from, MouseButton.Left, RawInputModifiers.None);
        window.MouseMove(to, RawInputModifiers.LeftMouseButton);
        Assert.True(t.Tool.IsPainting);
        Assert.True(canvas.IsInteracting); // motion scale during the stroke
        Assert.NotEmpty(t.Vm.Project.Overrides.Entries);
        window.KeyPress(Key.Escape, RawInputModifiers.None, PhysicalKey.Escape, null);
        window.MouseUp(to, MouseButton.Left, RawInputModifiers.None);
        Dispatcher.UIThread.RunJobs();
        Assert.Empty(t.Vm.Project.Overrides.Entries);
        Assert.Equal(undo, t.Vm.UndoCount);
    });

    /// <summary>The radius is in screen DIP, so at 2:1 a brush of 2r covers what r covers at 1:1.</summary>
    [Fact]
    public void The_brush_radius_is_in_screen_DIP_at_zoom_2() => WithTool(2, [false, false], (t, window, canvas) =>
    {
        t.Panels.Sets.Select(t.Vm.Project.StripSets[0].Id);
        t.Panels.Overrides.Mode = BrushMode.Down;
        window.Width = 160; // a short stroke on a small window keeps the redraws fast
        window.Height = 100;
        Dispatcher.UIThread.RunJobs();
        var r = t.Panels.Overrides.RadiusDip;
        ZoomTo(canvas, 1);
        var atOne = StrokePairs(t, window, canvas);
        t.Panels.Overrides.RadiusDip = 2 * r;
        var wideAtOne = StrokePairs(t, window, canvas);
        Assert.NotEmpty(atOne);
        Assert.True(wideAtOne.IsProperSupersetOf(atOne), $"{atOne.Count} vs {wideAtOne.Count} pairs");

        ZoomTo(canvas, 2);
        Assert.Equal(atOne, StrokePairs(t, window, canvas));
    });

    private static void ZoomTo(PreviewCanvas canvas, double zoom)
    {
        canvas.ZoomAt(zoom / canvas.ViewModel.Zoom, canvas.CanvasToScreen(new Point(Cx, Cy)));
        Dispatcher.UIThread.RunJobs();
        Assert.Equal(zoom, canvas.ViewModel.Zoom, 1e-9);
    }

    /// <summary>Pairs one diagonal stroke over the canvas centre sets; the stroke is undone.</summary>
    private static HashSet<StripPair> StrokePairs(Fixture t, Window window, PreviewCanvas canvas)
    {
        var undo = t.Vm.UndoCount;
        Point At(double dx, double dy) => canvas.CanvasToScreen(new Point(Cx + dx, Cy + dy));
        Drag(window, At(-20, -12), [At(-15, -9), At(20, 12)]);
        var pairs = t.Vm.Project.Overrides.Entries.Keys.ToHashSet();
        Assert.Equal(undo + 1, t.Vm.UndoCount);
        Assert.True(t.Vm.Undo());
        return pairs;
    }

    [Fact]
    public void Without_a_selection_the_stroke_uses_the_set_under_its_start() => WithTool(2, [false, false], (t, window, canvas) =>
    {
        t.Panels.Overrides.Mode = BrushMode.Up;
        var top = TopAt(t, Cx, Cy).Set;
        var from = canvas.CanvasToScreen(new Point(Cx, Cy));
        Drag(window, from, [from + new Vector(0, 15)]);
        Assert.NotEmpty(t.Vm.Project.Overrides.Entries);
        Assert.All(t.Vm.Project.Overrides.Entries, e => Assert.Equal(top, e.Value.Top.Set));
    });

    [Fact]
    public void An_override_survives_width_and_pattern_changes_in_the_inspector_and_clear_all_is_one_undo_step() =>
        WithTool(2, [false, false], (t, window, canvas) =>
        {
            var pair = new StripPair(S(t, 0, 0), S(t, 1, 0));
            Click(window, canvas.CanvasToScreen(new Point(Cx, Cy)));
            Assert.Equal(S(t, 1, 0), WeaveOrder.Relation(t.Vm.Project, pair).Top);

            t.Panels.Sets.Select(t.Vm.Project.StripSets[0].Id);
            var set = (StripSetInspectorViewModel)t.Panels.Content;
            set.Width.Value *= 1.6;
            var pattern = set.Pairs.Single();
            pattern.SelectedOption = pattern.Options.Single(o => (WeavePattern)o.Value == WeavePattern.Twill2x2);
            Dispatcher.UIThread.RunJobs();
            Assert.NotEqual(StripSet.DefaultWidth, t.Vm.Project.StripSets[0].Width);
            Assert.Equal(WeavePattern.Twill2x2, t.Vm.Project.PairPatterns[pattern.Pair]);
            Assert.Equal(S(t, 1, 0), t.Vm.Project.Overrides.Entries[pair].Top);
            Assert.Equal(S(t, 1, 0), WeaveOrder.Relation(t.Vm.Project, pair).Top);
            Assert.Equal(S(t, 1, 0), TopAt(t, Cx, Cy));

            var o = t.Panels.Overrides;
            Assert.True(o.ClearCommand.CanExecute(null));
            var undo = t.Vm.UndoCount;
            o.ClearCommand.Execute(null);
            Assert.Equal(0, o.Count);
            Assert.False(o.ClearCommand.CanExecute(null));
            Assert.Equal(undo + 1, t.Vm.UndoCount);
            Assert.True(t.Vm.Undo());
            Assert.Equal(1, o.Count);
        });

    [Fact]
    public void Single_Bezier_strips_take_overrides_against_sets_only() => WithTool(1, [true], (t, window, canvas) =>
    {
        t.Vm.ApplyEdit(p =>
        {
            for (var i = 0; i < 2; i++) p = ProjectEdits.AddBezierStrip(p, StripSet.DefaultWidth, t.Opaque, out _);
            return p;
        });
        foreach (var culture in new[] { Localizer.English, Localizer.Polish })
        {
            Localizer.Instance.SetCulture(culture);
            Click(window, canvas.CanvasToScreen(new Point(Cx, Cy)));
            Assert.Equal(Localizer.Instance["Brush_BezierOrder"], t.Panels.Editor.Error);
            Assert.Empty(t.Vm.Project.Overrides.Entries);
        }

        t.Panels.Sets.SelectedItem = t.Panels.Sets.BezierItem;
        var from = canvas.CanvasToScreen(new Point(Cx - 20, Cy));
        Drag(window, from, [from + new Vector(20, 0)]);
        var entries = t.Vm.Project.Overrides.Entries;
        Assert.Equal(2, entries.Count);
        Assert.All(entries, e => Assert.True(e.Value.Top.Set.IsBezierStrips));
        Assert.All(entries.Keys, k => Assert.True(k.Involves(t.Vm.Project.StripSets[0].Id)));
    });

    /// <summary>In the main window: the Brush button follows the project, B picks it, X swaps the mode, the inspector
    /// shows the brush section in PL and EN, a click flips a crossing and Ctrl+Z undoes it; with the Select tool active
    /// a click on the same crossing flips nothing, before and after the brush was used.</summary>
    [Fact]
    public void Main_window_picks_the_brush_and_Ctrl_Z_undoes_a_click() => ProjectWorld.Run(async w =>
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
            Assert.False(window.BrushToolButton.IsEnabled);
            Assert.Equal(Localizer.Instance["Tool_Brush_Unavailable"], ToolTip.GetTip(window.BrushToolButton) as string);
            await w.ImportAsync(w.WriteImage("a.png", 300, 200, 200, 60, 60), w.WriteImage("b.png", 300, 200, 60, 60, 200));
            await w.UntilReady(2);
            await UiAsync.Until(() => window.CanvasScene!.Sources.Count == 2 && window.CanvasScene.PendingConversions == 0, "proxies");
            var p0 = w.Vm.Project;
            w.Vm.ApplyEdit(p =>
            {
                p = ProjectEdits.AddStripSet(p, out var a);
                p = ProjectEdits.AddStripSet(p, out var b);
                p = ProjectEdits.SetStripSetSources(p, a, [p0.Sources[0].Id]);
                p = ProjectEdits.SetStripSetSources(p, b, [p0.Sources[1].Id]);
                return ProjectEdits.SetCanvas(p, Core.Model.Canvas.TryCreate(300, 200).Canvas!);
            });
            Dispatcher.UIThread.RunJobs();
            // 1:1 view of a small canvas: the raster preview redraws 300×200 screen pixels per edit, not the whole canvas area.
            window.PreviewCanvas.ActualSize();
            Dispatcher.UIThread.RunJobs();
            Assert.True(window.BrushToolButton.IsEnabled);
            Assert.Equal(Localizer.Instance["Tool_Brush_Tip"], ToolTip.GetTip(window.BrushToolButton) as string);
            var section = window.RightPanelSlot.GetLogicalDescendants().OfType<StackPanel>().Single(s => s.Name == "BrushSection");
            Assert.False(section.IsEffectivelyVisible);

            var canvas = window.PreviewCanvas;
            var c = w.Vm.Project.Canvas;
            var pair = new StripPair(new StripRef(w.Vm.Project.StripSets[0].Id, 0), new StripRef(w.Vm.Project.StripSets[1].Id, 0));
            var before = WeaveOrder.Relation(w.Vm.Project, pair).Top;
            var centre = canvas.TranslatePoint(canvas.CanvasToScreen(new Point(c.WidthPx / 2.0 + 0.3, c.HeightPx / 2.0 + 0.3)), window)!.Value;
            Assert.IsType<SourceTransformTool>(window.PreviewCanvas.Tool);
            Click(window, centre);
            Assert.Equal(before, WeaveOrder.Relation(w.Vm.Project, pair).Top);
            Assert.Equal(0, window.Panels!.Overrides.Count);

            window.PreviewCanvas.Focus();
            window.KeyPress(MainWindow.BrushToolKey, RawInputModifiers.None, PhysicalKey.B, "b");
            Dispatcher.UIThread.RunJobs();
            Assert.Same(window.BrushTool, window.PreviewCanvas.Tool);
            Assert.True(window.BrushToolButton.IsChecked);
            Assert.True(section.IsEffectivelyVisible);
            Assert.Equal(BrushMode.Up, window.Panels!.Overrides.Mode);
            // The section names the set the tool edits; without a selected row it says how the stroke picks one.
            var setText = section.GetLogicalDescendants().OfType<TextBlock>().Single(t => t.Name == "BrushSetText");
            var setHint = section.GetLogicalDescendants().OfType<TextBlock>().Single(t => t.Name == "BrushSetHint");
            var prior = window.Panels.Sets.SelectedItem;
            window.Panels.Sets.SelectedItem = null;
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(Localizer.Instance["Brush_ActiveSetNone"], setText.Text);
            Assert.True(setHint.IsEffectivelyVisible);
            var firstSet = window.Panels.Sets.Items[0];
            window.Panels.Sets.SelectedItem = firstSet;
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(string.Format(CultureInfo.CurrentCulture, Localizer.Instance["Brush_ActiveSet"], firstSet.Title), setText.Text);
            Assert.False(setHint.IsEffectivelyVisible);
            window.Panels.Sets.SelectedItem = prior;
            Dispatcher.UIThread.RunJobs();
            window.KeyPress(MainWindow.BrushModeKey, RawInputModifiers.None, PhysicalKey.X, "x");
            Assert.Equal(BrushMode.Down, window.Panels.Overrides.Mode);
            Localizer.Instance.SetCulture(Localizer.Polish);
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(Text("Tool_Brush_Tip", Localizer.Polish), ToolTip.GetTip(window.BrushToolButton) as string);
            Assert.Equal(string.Format(Localizer.Polish, Text("Overrides_Count", Localizer.Polish), 0), window.Panels.Overrides.CountText);
            Assert.Empty(PanelsTests.UnresolvedKeys(window));
            Assert.Equal(window.Panels.BrushSetText, setText.Text);
            Assert.StartsWith(Text("Brush_ActiveSetNone", Localizer.Polish).Split(':')[0], setText.Text);

            Click(window, centre);
            Assert.NotEqual(before, WeaveOrder.Relation(w.Vm.Project, pair).Top);
            Assert.Equal(1, window.Panels.Overrides.Count);

            window.KeyPress(Key.Z, RawInputModifiers.Control, PhysicalKey.Z, null);
            window.KeyRelease(Key.Z, RawInputModifiers.Control, PhysicalKey.Z, null);
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(before, WeaveOrder.Relation(w.Vm.Project, pair).Top);
            Assert.Equal(0, window.Panels.Overrides.Count);

            window.KeyPress(MainWindow.SelectToolKey, RawInputModifiers.None, PhysicalKey.V, "v");
            Assert.IsType<SourceTransformTool>(window.PreviewCanvas.Tool);
            Assert.False(section.IsEffectivelyVisible);
            Click(window, centre);
            Assert.Equal(before, WeaveOrder.Relation(w.Vm.Project, pair).Top);
            Assert.Equal(0, window.Panels.Overrides.Count);
        }
        finally
        {
            w.Dialogs.SaveChanges = SaveChangesAnswer.Discard;
            window.Close();
            await UiAsync.Until(() => closed, "window closed");
            Localizer.Instance.SetCulture(Localizer.English);
        }
    });

    /// <summary>Stability: 30 strokes in both modes, all undone and redone, leave the model consistent.</summary>
    [Fact]
    public void Thirty_strokes_undo_and_redo_without_errors_to_the_same_overrides() => WithTool(2, [false, false], (t, window, canvas) =>
    {
        Shrink(window); // each edit redraws the raster preview; 64×40 DIP keeps 90 edits fast
        t.Panels.Sets.Select(t.Vm.Project.StripSets[0].Id);
        var start = t.Vm.Project;
        var undo = t.Vm.UndoCount;
        for (var i = 0; i < 30; i++)
        {
            t.Panels.Overrides.Mode = i % 2 == 0 ? BrushMode.Down : BrushMode.Up;
            var from = canvas.CanvasToScreen(new Point(20 + i * 37 % 230, 20 + i * 23 % 150));
            window.MouseMove(from, RawInputModifiers.None);
            window.MouseDown(from, MouseButton.Left, RawInputModifiers.None);
            window.MouseMove(from + new Vector(12, 6), RawInputModifiers.LeftMouseButton);
            window.MouseMove(from + new Vector(24, 0), RawInputModifiers.LeftMouseButton);
            window.MouseUp(from + new Vector(24, 0), MouseButton.Left, RawInputModifiers.None);
            Assert.False(t.Tool.IsPainting);
        }
        Dispatcher.UIThread.RunJobs();
        var steps = t.Vm.UndoCount - undo;
        Assert.InRange(steps, 24, 30); // at most one undo step per stroke
        var after = t.Vm.Project.Overrides.Entries;
        Assert.NotEmpty(after);
        Assert.Equal(after.Count, t.Panels.Overrides.Count);

        for (var i = 0; i < steps; i++) Assert.True(t.Vm.Undo());
        Assert.Equal(start.Overrides.Entries, t.Vm.Project.Overrides.Entries);
        Assert.Equal(0, t.Panels.Overrides.Count);
        for (var i = 0; i < steps; i++) Assert.True(t.Vm.Redo());
        Dispatcher.UIThread.RunJobs();
        Assert.Equal(after, t.Vm.Project.Overrides.Entries);
        Assert.Equal(after.Count, t.Panels.Overrides.Count);
        Assert.Equal(0, t.Vm.RedoCount);
        Assert.Null(canvas.ViewModel.LastError);
    });

    /// <summary>Snapshot: demo scene after a brush stroke, with the brush outline over the canvas.</summary>
    [Fact]
    [Trait("Category", "Slow")]
    public void Snapshot_of_the_brush() => Ui.Run(() =>
    {
        var root = Directory.CreateTempSubdirectory("pw-bru-");
        var vm = new ProjectViewModel(AppSettings.Defaults(root.FullName), new PanelsTests.NoDialogs());
        var panels = new PanelsViewModel(vm);
        var (demo, sources) = DemoScene.Create(480, 320);
        vm.ApplyEdit(demo);
        var scene = new CanvasScene(vm.Project, sources);
        vm.ProjectChanged += (_, _) => scene.Set(vm.Project);
        var canvas = new PreviewCanvas { Scene = scene };
        var tool = new BrushTool(vm, panels, canvas, scene);
        canvas.Tool = tool;
        var window = new Window { Width = 560, Height = 380, Content = canvas };
        window.Show();
        Dispatcher.UIThread.RunJobs();
        try
        {
            panels.Sets.Select(demo.StripSets[0].Id);
            panels.Overrides.Mode = BrushMode.Down;
            var from = canvas.CanvasToScreen(new Point(150, 120));
            var to = canvas.CanvasToScreen(new Point(330, 200));
            Drag(window, from, [from + new Vector(10, 4), (from + to) / 2, to]);
            Assert.NotEmpty(vm.Project.Overrides.Entries);
            window.MouseMove(to + new Vector(20, 10), RawInputModifiers.None);
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(to + new Vector(20, 10), tool.Hover);
            using var frame = window.CaptureRenderedFrame() ?? throw new InvalidOperationException("No frame.");
            Dispatcher.UIThread.RunJobs();
            Assert.Null(canvas.ViewModel.LastError);
            frame.Save(Path.Combine(Ui.SnapshotDir(), "BRU-pedzel.png"), Avalonia.Media.Imaging.PngBitmapEncoderOptions.Default);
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

    // ---- helpers ----

    private static void Shrink(Window window)
    {
        window.Width = 64;
        window.Height = 40;
        Dispatcher.UIThread.RunJobs();
        window.CaptureRenderedFrame()?.Dispose();
    }

    private static StripRef S(Fixture t, int set, int number) => new(t.Vm.Project.StripSets[set].Id, number);

    private static StripRef TopAt(Fixture t, double x, double y) => WeaveScene.Create(t.Vm.Project).StackAt(x + 0.5, y + 0.5)[^1].Strip;

    private static string Text(string key, CultureInfo culture) =>
        Localizer.Resources.GetResourceSet(culture, createIfNotExists: true, tryParents: false)!.GetString(key)!;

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

    private sealed record Fixture(ProjectViewModel Vm, PanelsViewModel Panels, BrushTool Tool, SourceId Opaque, SourceId Transparent);

    /// <summary>
    /// Canvas 300×200 with <paramref name="sets"/> straight sets (0°, 90°, 45°); set k gets the transparent source when
    /// <paramref name="transparent"/>[k], else the opaque one (null: all opaque).
    /// </summary>
    private static void WithTool(int sets, bool[]? transparent, Action<Fixture, Window, PreviewCanvas> body) => Ui.Run(() =>
    {
        var root = Directory.CreateTempSubdirectory("pw-bru-");
        var vm = new ProjectViewModel(AppSettings.Defaults(root.FullName), new PanelsTests.NoDialogs());
        var panels = new PanelsViewModel(vm);
        var sources = new Dictionary<SourceId, ISourceImage>();
        SourceId opaque = default, clear = default;
        vm.ApplyEdit(p =>
        {
            p = ProjectEdits.SetCanvas(p, Core.Model.Canvas.TryCreate(300, 200).Canvas!);
            p = ProjectEdits.AddSource(p, 150, 100, new SourceFileRef("/bru/opaque.png"), out opaque);
            p = ProjectEdits.AddSource(p, 150, 100, new SourceFileRef("/bru/clear.png"), out clear);
            for (var k = 0; k < sets; k++)
            {
                p = ProjectEdits.AddStripSet(p, out var id);
                p = ProjectEdits.SetStripSetSources(p, id, [transparent is { } tr && tr[k] ? clear : opaque]);
            }
            return p;
        });
        sources[opaque] = Image(255);
        sources[clear] = Image(0);
        var scene = new CanvasScene(vm.Project, sources);
        vm.ProjectChanged += (_, _) => scene.Set(vm.Project);
        var canvas = new PreviewCanvas { Scene = scene };
        var tool = new BrushTool(vm, panels, canvas, scene);
        canvas.Tool = tool;
        var window = new Window { Width = 320, Height = 200, Content = canvas };
        panels.Overrides.RadiusDip = OverridesViewModel.DefaultRadiusDip / 2; // at 1:1: the default brush as seen at 2:1
        window.Show();
        Dispatcher.UIThread.RunJobs();
        try
        {
            body(new Fixture(vm, panels, tool, opaque, clear), window, canvas);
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

    /// <summary>150×100 grey image with alpha <paramref name="alpha"/> (premultiplied).</summary>
    private static MemorySourceImage Image(byte alpha)
    {
        var bytes = new byte[150 * 100 * 4];
        for (var i = 0; i < bytes.Length; i += 4)
        {
            bytes[i] = bytes[i + 1] = bytes[i + 2] = (byte)(alpha / 2);
            bytes[i + 3] = alpha;
        }
        return new MemorySourceImage(150, 100, bytes, SourceSampleType.UInt8, SourceAlphaMode.Premultiplied);
    }
}
