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
using PhotoWeaving.App.Views.Inspector;
using PhotoWeaving.Core.Files;
using PhotoWeaving.Core.Geometry;
using PhotoWeaving.Core.Model;
using PhotoWeaving.Core.Weave;
using Xunit.Abstractions;

namespace PhotoWeaving.App.Tests;

/// <summary>Set and canvas panels change <see cref="Project"/> through the history and fit 1366×768.</summary>
public sealed class PanelsTests(ITestOutputHelper output)
{
    [Fact]
    public void Angle_change_updates_project_and_is_one_undo_step() => WithPanels((vm, panels) =>
    {
        var set = AddSet(panels);
        int before = vm.UndoCount;

        set.Angle.FieldValue = 30m;

        Assert.Equal(30, vm.Project.StripSets[0].Geometry.AngleDeg);
        Assert.Equal(before + 1, vm.UndoCount);
        Assert.True(vm.Undo());
        Assert.Equal(0, vm.Project.StripSets[0].Geometry.AngleDeg);
        Assert.Equal(0m, set.Angle.FieldValue);
    });

    [Fact]
    public void Width_is_entered_in_the_display_unit_and_stored_relative() => WithPanels((vm, panels) =>
    {
        var set = AddSet(panels);
        var longSide = vm.Project.Canvas.LongSidePx;

        set.Width.FieldValue = 300m;
        Assert.Equal(300.0 / longSide, vm.Project.StripSets[0].Width.Value, 12);

        panels.Editor.LengthUnit = LengthUnit.Percent;
        Assert.Equal(10m, set.Width.FieldValue);
        set.Width.FieldValue = 4m;
        Assert.Equal(0.04, vm.Project.StripSets[0].Width.Value, 12);

        panels.Editor.LengthUnit = LengthUnit.Millimeter;
        Assert.Equal(Math.Round((decimal)Units.FromRelative(new RelLength(0.04), LengthUnit.Millimeter, vm.Project.Canvas), 2), set.Width.FieldValue);
    });

    [Fact]
    public void Slider_drag_is_one_undo_step() => WithPanels((vm, panels) =>
    {
        var set = AddSet(panels);
        int before = vm.UndoCount;

        set.Width.BeginDrag();
        foreach (var w in new[] { 0.06, 0.07, 0.08 }) set.Width.SliderValue = w;
        Assert.False(vm.CanUndo);
        set.Width.EndDrag();

        Assert.Equal(0.08, vm.Project.StripSets[0].Width.Value, 12);
        Assert.Equal(before + 1, vm.UndoCount);
        Assert.True(vm.CanUndo);
        Assert.True(vm.Undo());
        Assert.Equal(StripSet.DefaultWidth, vm.Project.StripSets[0].Width);
    });

    [Fact]
    public void Gap_switch_keeps_its_width_and_each_change_is_one_step() => WithPanels((vm, panels) =>
    {
        var set = AddSet(panels);
        set.GapWidth.FieldValue = 15m;
        int before = vm.UndoCount;

        set.GapEnabled = true;
        Assert.True(vm.Project.StripSets[0].Gap.Enabled);
        set.GapEnabled = false;
        Assert.False(vm.Project.StripSets[0].Gap.Enabled);
        Assert.Equal(15.0 / vm.Project.Canvas.LongSidePx, vm.Project.StripSets[0].Gap.Width.Value, 12);
        Assert.Equal(15m, set.GapWidth.FieldValue);
        Assert.Equal(before + 2, vm.UndoCount);

        set.Background.IsTransparent = true;
        Assert.True(vm.Project.Background.IsTransparent);
        set.Background.IsColor = true;
        set.Background.ColorHex = "#102030";
        Assert.Equal(new Background(false, new ColorRgb8(0x10, 0x20, 0x30)), vm.Project.Background);
        Assert.Equal(before + 5, vm.UndoCount);
    });

    [Fact]
    public void Pattern_of_a_pair_changes_project_and_is_one_undo_step() => WithPanels((vm, panels) =>
    {
        AddSet(panels);
        var second = AddSet(panels);
        var pair = Assert.Single(second.Pairs);
        int before = vm.UndoCount;

        pair.SelectedOption = pair.Options.Single(o => (WeavePattern)o.Value == WeavePattern.Satin5);

        Assert.Equal(WeavePattern.Satin5, WeavePatterns.PatternOf(vm.Project, pair.Pair));
        Assert.Equal(before + 1, vm.UndoCount);
        vm.Undo();
        Assert.Equal(WeavePattern.Plain1x1, WeavePatterns.PatternOf(vm.Project, pair.Pair));
        Assert.Equal(WeavePattern.Plain1x1, (WeavePattern)pair.SelectedOption!.Value);
    });

    [Fact]
    public void Type_switch_and_sine_parameters_are_undoable_edits() => WithPanels((vm, panels) =>
    {
        var set = AddSet(panels);
        set.Angle.FieldValue = 20m;
        int before = vm.UndoCount;

        set.SelectedKind = set.Kinds.Single(k => (SetKind)k.Value == SetKind.Sine);
        var sine = Assert.IsType<SineGeometry>(vm.Project.StripSets[0].Geometry);
        Assert.Equal(20, sine.AngleDeg);
        set.Frequency.FieldValue = 5m;
        Assert.Equal(5, ((SineGeometry)vm.Project.StripSets[0].Geometry).Frequency);

        set.SelectedKind = set.Kinds.Single(k => (SetKind)k.Value == SetKind.Guide);
        Assert.True(vm.Project.StripSets[0].Geometry is BezierGuideGeometry { IsValid: true });
        set.SelectedKind = set.Kinds.Single(k => (SetKind)k.Value == SetKind.Sine);
        Assert.Equal(5, ((SineGeometry)vm.Project.StripSets[0].Geometry).Frequency);
        Assert.Equal(before + 4, vm.UndoCount);
    });

    [Fact]
    public void Width_over_the_strip_limit_is_rejected_with_a_message_from_resources() => WithPanels((vm, panels) =>
    {
        var set = AddSet(panels);
        var project = vm.Project;
        int before = vm.UndoCount;

        set.Width.FieldValue = 1m;

        Assert.Same(project, vm.Project);
        Assert.Equal(before, vm.UndoCount);
        Assert.Equal(string.Format(CultureInfo.CurrentCulture, Localizer.Instance["Set_Error_StripLimit"], panels.Editor.SetTitle(set.Id),
            StripLimits.MaxStripsPerSet), panels.Editor.Error);
        Assert.Equal(Math.Round((decimal)Units.ToPixels(StripSet.DefaultWidth, project.Canvas), 1), set.Width.FieldValue);
    });

    /// <summary>Rejections thrown by Core are recognised by their code and worded from the resources (PL and EN).</summary>
    [Theory]
    [InlineData("en")]
    [InlineData("pl")]
    public void Core_rejections_are_shown_from_resources_naming_the_set(string language) => WithPanels((vm, panels) =>
    {
        Localizer.Instance.SetCulture(CultureInfo.GetCultureInfo(language));
        var id = AddSet(panels).Id;
        var title = panels.Editor.SetTitle(id);
        var project = vm.Project;
        string Res(string key) => Localizer.Resources.GetString(key, Localizer.Instance.Culture)!;

        Assert.False(panels.Editor.Apply(p => ProjectEdits.SetStripSetWidth(p, id, new RelLength(1e-4))));
        Assert.Same(project, vm.Project);
        Assert.Equal(string.Format(CultureInfo.CurrentCulture, Res("Set_Error_StripLimit"), title, StripLimits.MaxStripsPerSet), panels.Editor.Error);

        Assert.False(panels.Editor.Apply(_ => throw new ProjectEditException(ProjectEditError.TableError, [id], "x")));
        Assert.Equal(string.Format(CultureInfo.CurrentCulture, Res("Set_Error_TableError"), title, GuideTable.MaxAllowedErrorPx), panels.Editor.Error);
        Assert.Contains(title, panels.Editor.Error);
        vm.ApplyEdit(p => ProjectEdits.SetStripSetGeometry(p, id, new BezierGuideGeometry(0, BezierPath.Line(new(-0.3, 0), new(0.3, 0)))));
        Assert.False(panels.Editor.Apply(_ => throw new ProjectEditException(ProjectEditError.TableError, [id], "x")));
        Assert.Equal(string.Format(CultureInfo.CurrentCulture, Res("Set_Error_TableErrorGuide"), title, GuideTable.MaxAllowedErrorPx), panels.Editor.Error);

        var file = Path.Combine(Path.GetTempPath(), "a.jpg");
        Assert.Equal($"a.jpg: {Res("ProjectFile_Error_TargetIsSource")}",
            ProjectViewModel.ProjectFileText(new ProjectFileException(ProjectFileError.TargetIsSource, file)));
    });

    [Theory]
    [InlineData("en")]
    [InlineData("pl")]
    public void Canvas_over_the_limits_is_rejected_with_a_message_from_resources(string language) => WithPanels((vm, panels) =>
    {
        Localizer.Instance.SetCulture(CultureInfo.GetCultureInfo(language));
        var canvas = panels.Canvas;
        var project = vm.Project;
        int before = vm.UndoCount;

        canvas.WidthValue = 30_001m;
        var side = Core.Model.Canvas.TryCreate(30_001, project.Canvas.HeightPx, project.Canvas.Dpi);
        Assert.Equal(CanvasErrors.SideTooLong, side.Errors);
        Assert.Equal(CanvasSettingsViewModel.Explain(side), panels.Editor.Error);
        Assert.Contains(string.Format(CultureInfo.CurrentCulture, Localizer.Resources.GetString("Canvas_Error_SideTooLong", Localizer.Instance.Culture)!,
            CanvasLimits.MaxSidePx), panels.Editor.Error);
        Assert.Equal(project.Canvas.WidthPx, (int)canvas.WidthValue!.Value);

        canvas.WidthValue = 20_000m;
        Assert.Equal(20_000, vm.Project.Canvas.WidthPx);
        Assert.Equal("", panels.Editor.Error);
        canvas.HeightValue = 10_000m;
        var pixels = Core.Model.Canvas.TryCreate(20_000, 10_000, project.Canvas.Dpi);
        Assert.Equal(CanvasErrors.TooManyPixels, pixels.Errors);
        Assert.Equal(CanvasSettingsViewModel.Explain(pixels), panels.Editor.Error);
        Assert.StartsWith(Localizer.Resources.GetString("Canvas_Error_Rejected", Localizer.Instance.Culture)![..6], panels.Editor.Error);
        Assert.Equal(project.Canvas.HeightPx, vm.Project.Canvas.HeightPx);
        Assert.Equal(before + 1, vm.UndoCount);
    });

    [Fact]
    public void Shadow_switch_and_fields_change_the_project_keep_values_and_undo() => WithPanels((vm, panels) =>
    {
        var shadow = panels.Canvas.Shadow;
        double side = vm.Project.Canvas.LongSidePx;
        int before = vm.UndoCount;

        shadow.Blur.FieldValue = 9m;
        shadow.Opacity.FieldValue = 40m;
        shadow.OffsetX.FieldValue = 4m;
        shadow.OffsetY.FieldValue = -2m;
        shadow.IsEnabled = true;
        var on = new ShadowSettings(true, new RelLength(9 / side), 0.4, new RelLength(4 / side), new RelLength(-2 / side));
        AssertShadow(on, vm.Project.Shadow);
        shadow.IsEnabled = false;
        AssertShadow(on with { Enabled = false }, vm.Project.Shadow);
        Assert.Equal(9m, shadow.Blur.FieldValue);
        Assert.Equal(before + 6, vm.UndoCount);

        panels.Editor.LengthUnit = LengthUnit.Percent;
        Assert.Equal(Localizer.Instance["Unit_Percent"], shadow.Blur.Unit);
        Assert.Equal(Math.Round((decimal)panels.Editor.ToDisplay(vm.Project.Shadow.Blur), 2), shadow.Blur.FieldValue);
        panels.Editor.LengthUnit = LengthUnit.Pixel;

        Assert.True(vm.Undo());
        Assert.True(shadow.IsEnabled);
        Assert.True(vm.Undo());
        Assert.False(shadow.IsEnabled);
        Assert.Equal(-2m, shadow.OffsetY.FieldValue);
        Assert.True(vm.Undo());
        Assert.Equal(Math.Round((decimal)(ShadowSettings.Default.OffsetY.Value * side), 1), shadow.OffsetY.FieldValue);

        var project = vm.Project;
        shadow.Opacity.FieldValue = 150m;
        Assert.Same(project, vm.Project);
        Assert.Equal(Localizer.Instance["Shadow_Error_Opacity"], panels.Editor.Error);
        Assert.Equal(40m, shadow.Opacity.FieldValue);
        shadow.Blur.FieldValue = -1m;
        Assert.Same(project, vm.Project);
        Assert.Equal(Localizer.Instance["Shadow_Error_Blur"], panels.Editor.Error);
    });

    [Theory]
    [InlineData("en")]
    [InlineData("pl")]
    public void Shadow_limited_by_half_the_pitch_shows_a_warning_icon_with_the_working_share(string language) => WithPanels((vm, panels) =>
    {
        Localizer.Instance.SetCulture(CultureInfo.GetCultureInfo(language));
        var set = AddSet(panels);
        set.Width.FieldValue = 31m;
        panels.Sets.SelectedItem = null;
        var shadow = panels.Canvas.Shadow;
        var window = new Window { Width = 300, Height = 700, Content = new CanvasSettingsView { DataContext = panels.Canvas } };
        window.Show();
        window.CaptureRenderedFrame()?.Dispose();
        try
        {
            Border[] icons = [.. new[] { "ShadowBlurClamp", "ShadowOffsetXClamp", "ShadowOffsetYClamp" }
                .Select(n => window.GetVisualDescendants().OfType<Border>().Single(b => b.Name == n))];
            void AssertIcons(bool shown, string state)
            {
                Dispatcher.UIThread.RunJobs();
                Assert.True(icons.All(i => i.IsEffectivelyVisible == shown), $"{state}: icons shown should be {shown}");
            }
            shadow.Blur.FieldValue = 10m;
            shadow.OffsetX.FieldValue = 6m;
            shadow.OffsetY.FieldValue = 8m;
            AssertIcons(false, "shadow off");
            Assert.Equal("", shadow.ClampTip);

            shadow.IsEnabled = true;

            // Reach 10 + 10 px over the limit of 15.5 px (half the pitch): 77.5 % applies.
            AssertIcons(true, "limited");
            string R(string key) => Localizer.Resources.GetString(key, Localizer.Instance.Culture)!;
            string title = panels.Editor.SetTitle(vm.Project.StripSets[0].Id);
            string expected = string.Join(Environment.NewLine,
                R("Shadow_ClampHeader"), string.Format(CultureInfo.CurrentCulture, R("Shadow_ClampItem"), title, 77), "", R("Shadow_ClampHint"));
            Assert.Equal(expected, shadow.ClampTip);
            Assert.Contains(title, expected);
            Assert.All(icons, i =>
            {
                Assert.Equal(expected, ToolTip.GetTip(i));
                Assert.Equal(R("Shadow_ClampWarning"), Avalonia.Automation.AutomationProperties.GetName(i));
            });
            Assert.Equal(10m, shadow.Blur.FieldValue);

            shadow.Blur.FieldValue = 5m;
            AssertIcons(false, "within the limit");
            Assert.Equal("", shadow.ClampTip);
            shadow.Blur.FieldValue = 10m;
            AssertIcons(true, "limited again");
            shadow.IsEnabled = false;
            AssertIcons(false, "switched off");
        }
        finally
        {
            window.Close();
        }
    });

    private static void AssertShadow(ShadowSettings expected, ShadowSettings actual)
    {
        Assert.Equal(expected.Enabled, actual.Enabled);
        Assert.Equal(expected.Blur.Value, actual.Blur.Value, 12);
        Assert.Equal(expected.Opacity, actual.Opacity, 12);
        Assert.Equal(expected.OffsetX.Value, actual.OffsetX.Value, 12);
        Assert.Equal(expected.OffsetY.Value, actual.OffsetY.Value, 12);
    }

    [Fact]
    public void Canvas_in_millimetres_with_dpi_and_upscale_warning() => WithPanels((vm, panels) =>
    {
        var canvas = panels.Canvas;
        canvas.Unit = CanvasUnit.Millimeter;
        canvas.DpiValue = 254m;
        Assert.Equal(3000, vm.Project.Canvas.WidthPx);
        Assert.Equal(300m, canvas.WidthValue);
        canvas.WidthValue = 200m;
        Assert.Equal(2000, vm.Project.Canvas.WidthPx);

        vm.ApplyEdit(p => ProjectEdits.AddSource(p, 1000, 800, new SourceFileRef(Path.Combine(Path.GetTempPath(), "pw-vm2-missing.jpg")), out _));
        Assert.True(canvas.HasUpscaleWarning);
        Assert.Contains("pw-vm2-missing.jpg", canvas.UpscaleWarning);
        canvas.UseSourceSizeCommand.Execute(null);
        Assert.Equal((1000, 800), (vm.Project.Canvas.WidthPx, vm.Project.Canvas.HeightPx));
    });

    [Fact]
    public void Removing_the_selected_set_shows_the_canvas_and_undo_restores_the_set() => WithPanels((vm, panels) =>
    {
        AddSet(panels);
        AddSet(panels);
        panels.Sets.MoveUpCommand.Execute(null);
        Assert.Equal(2, vm.Project.StripSets[0].Id.Value);
        panels.Sets.RemoveCommand.Execute(null);
        Assert.Single(vm.Project.StripSets);
        Assert.True(panels.IsCanvasShown);
        vm.Undo();
        Assert.Equal(2, vm.Project.StripSets.Count);
        Assert.Equal(3, panels.Sets.Items.Count);
        Assert.True(panels.Sets.Items[^1].IsBezierGroup);
    });

    /// <summary>The list shows the stack from the top; up/down, remove, width and source are one undo
    /// step each; at <see cref="ProjectLimits.MaxBezierStrips"/> adding is off with a text from resources.</summary>
    [Fact]
    public void Bezier_strips_list_follows_the_stack_and_each_action_is_one_undo_step() => WithPanels((vm, panels) =>
    {
        SourceId source = default;
        vm.ApplyEdit(p => ProjectEdits.AddSource(p, 600, 400, new SourceFileRef(Path.Combine(Path.GetTempPath(), "bz0.jpg")), out source));
        panels.Sets.SelectedItem = panels.Sets.BezierItem;
        var b = Assert.IsType<BezierStripsInspectorViewModel>(panels.Content);
        Assert.True(b.IsEmpty);
        int[] Model() => vm.Project.BezierStrips.Select(s => s.Id.Value).ToArray();
        int[] List() => b.Items.Select(i => i.Id.Value).ToArray();
        void Select(int id) => b.SelectedItem = b.Items.Single(i => i.Id.Value == id);
        BezierStrip Strip(int id) => vm.Project.BezierStrips.Single(s => s.Id.Value == id);

        for (var i = 0; i < 3; i++) b.AddCommand.Execute(null);
        Assert.Equal([1, 2, 3], Model());
        Assert.Equal([3, 2, 1], List());
        Assert.Equal(3, b.SelectedItem?.Id.Value);
        Assert.Equal(source, Strip(3).SourceId);
        Assert.False(b.MoveUpCommand.CanExecute(null));
        Assert.True(b.MoveDownCommand.CanExecute(null));

        int undo = vm.UndoCount;
        b.MoveDownCommand.Execute(null);
        Assert.Equal([1, 3, 2], Model());
        Assert.Equal([2, 3, 1], List());
        Assert.Equal(3, b.SelectedItem?.Id.Value);
        Assert.Equal(undo + 1, vm.UndoCount);

        Select(1);
        Assert.False(b.MoveDownCommand.CanExecute(null));
        b.MoveUpCommand.Execute(null);
        Assert.Equal([3, 1, 2], Model());
        Assert.Equal([2, 1, 3], List());
        Assert.Equal(1, b.SelectedItem?.Id.Value);
        Assert.Equal(undo + 2, vm.UndoCount);
        Assert.True(vm.Undo());
        Assert.Equal([1, 3, 2], Model());
        Assert.Equal([2, 3, 1], List());

        Select(3);
        b.Width.FieldValue = 200m;
        Assert.Equal(200.0 / vm.Project.Canvas.LongSidePx, Strip(3).Width.Value, 12);
        Assert.Equal(undo + 2, vm.UndoCount);
        b.SelectedSourceOption = b.SourceOptions.Single(o => (int)o.Value == 0);
        Assert.Null(Strip(3).SourceId);
        Assert.Equal(Localizer.Instance["Bezier_NoSource"], b.Items.Single(i => i.Id.Value == 3).Detail);
        Assert.Equal(undo + 3, vm.UndoCount);
        Assert.True(vm.Undo());
        Assert.Equal(source, Strip(3).SourceId);
        Assert.True(vm.Undo());
        Assert.Equal(StripSet.DefaultWidth, Strip(3).Width);

        Select(3);
        b.RemoveCommand.Execute(null);
        Assert.Equal([1, 2], Model());
        Assert.Equal([2, 1], List());
        Assert.True(vm.Undo());
        Assert.Equal([1, 3, 2], Model());
        Assert.Equal([2, 3, 1], List());

        Assert.True(b.CanAdd);
        Assert.Equal("", b.LimitText);
        vm.ApplyEdit(p =>
        {
            while (ProjectEdits.CanAddBezierStrip(p)) p = ProjectEdits.AddBezierStrip(p, StripSet.DefaultWidth, null, out _);
            return p;
        });
        Assert.Equal(ProjectLimits.MaxBezierStrips, vm.Project.BezierStrips.Count);
        Assert.Equal(ProjectLimits.MaxBezierStrips, b.Items.Count);
        Assert.False(b.CanAdd);
        Assert.False(b.AddCommand.CanExecute(null));
        Assert.Equal(string.Format(CultureInfo.CurrentCulture, Localizer.Instance["Bezier_LimitReached"], ProjectLimits.MaxBezierStrips),
            b.LimitText);
        Assert.Contains(ProjectLimits.MaxBezierStrips.ToString(CultureInfo.CurrentCulture), b.LimitText);
        b.AddCommand.Execute(null);
        Assert.Equal(ProjectLimits.MaxBezierStrips, vm.Project.BezierStrips.Count);
    });

    [Fact]
    public void Dragging_the_width_slider_with_the_mouse_is_one_undo_step() => WithWindow("en", (window, vm, panels) =>
    {
        AddSet(panels);
        Settle(window);
        var slider = window.RightPanelSlot.GetVisualDescendants().OfType<Slider>()
            .Single(s => s.IsEffectivelyVisible && s.DataContext is NumberFieldViewModel { Label: var l } && l == Localizer.Instance["Set_Width"]);
        var rect = LayoutInspector.RectIn(slider, window)!.Value;
        int before = vm.UndoCount;
        var y = rect.Center.Y;

        window.MouseDown(new Point(rect.X + rect.Width * 0.2, y), MouseButton.Left);
        for (var f = 0.3; f <= 0.8; f += 0.1)
        {
            window.MouseMove(new Point(rect.X + rect.Width * f, y));
            Dispatcher.UIThread.RunJobs();
        }
        window.MouseUp(new Point(rect.X + rect.Width * 0.8, y), MouseButton.Left);
        Settle(window);

        Assert.NotEqual(StripSet.DefaultWidth, vm.Project.StripSets[0].Width);
        Assert.Equal(before + 1, vm.UndoCount);
        Assert.True(vm.CanUndo);
    });

    /// <summary>No cut content on every screen of <see cref="LayoutTests"/>; no text shows an unresolved key.</summary>
    [Theory]
    [MemberData(nameof(PanelVariants))]
    public void Panels_fit_the_target_screens_without_cuts(string variant, string language) => WithWindow(variant, language, (window, vm, panels) =>
    {
        vm.ApplyEdit(p =>
        {
            for (var i = 0; i < 2; i++)
                p = ProjectEdits.AddSource(p, 6000, 4000, new SourceFileRef(Path.Combine(Path.GetTempPath(), $"zr{i}.jpg")), out _);
            for (var i = 0; i < ProjectLimits.MaxStripSets; i++) p = ProjectEdits.AddStripSet(p, out _);
            return ProjectEdits.AddBezierStrip(p, StripSet.DefaultWidth, p.Sources[0].Id, out _);
        });
        var states = new List<(string Name, Action Select)>
        {
            ("canvas", () =>
            {
                panels.Sets.SelectedItem = null;
                // Shadow on and limited for every caster: the longest state of the shadow section.
                panels.Canvas.Shadow.IsEnabled = true;
                panels.Canvas.Shadow.Blur.Value = 0.05;
                Assert.Equal(ProjectLimits.MaxStripSets + 1, panels.Canvas.Shadow.Clamps.Count);
            }),
            ("straight", () => panels.Sets.Select(vm.Project.StripSets[0].Id)),
            ("sine", () =>
            {
                panels.Sets.Select(vm.Project.StripSets[1].Id);
                var set = (StripSetInspectorViewModel)panels.Content;
                set.SelectedKind = set.Kinds.Single(k => (SetKind)k.Value == SetKind.Sine);
                set.GapEnabled = true;
            }),
            ("guide", () =>
            {
                panels.Sets.Select(vm.Project.StripSets[2].Id);
                var set = (StripSetInspectorViewModel)panels.Content;
                set.SelectedKind = set.Kinds.Single(k => (SetKind)k.Value == SetKind.Guide);
            }),
            ("bezier", () =>
            {
                panels.Sets.SelectedItem = panels.Sets.BezierItem;
                var b = (BezierStripsInspectorViewModel)panels.Content;
                b.SelectedItem = b.Items[0];
            }),
            ("brush", () =>
            {
                panels.Sets.Select(vm.Project.StripSets[0].Id);
                window.Tools!.Active = CanvasToolKind.Brush;
                Assert.True(panels.Overrides.IsShown);
            }),
            ("rejection", () =>
            {
                // Longest rejection text (three sets named) over the brush section and the set fields.
                StripSetId[] named = [.. vm.Project.StripSets.Take(3).Select(s => s.Id)];
                Assert.False(panels.Editor.Apply(_ => throw new ProjectEditException(ProjectEditError.TableError, named, "x")));
                Assert.True(panels.Overrides.IsShown);
                Assert.True(window.RightPanelSlot.GetVisualDescendants().OfType<TextBlock>().Single(t => t.Name == "ErrorText").IsVisible);
            }),
        };
        var problems = new List<string>();
        foreach (var (name, select) in states)
        {
            select();
            Settle(window);
            if (Ui.SnapshotsRequested)
                using (var frame = window.CaptureRenderedFrame())
                    frame?.Save(Path.Combine(Ui.SnapshotDir(), $"VM2-{name}-{variant}-{language}.png"), PngBitmapEncoderOptions.Default);
            // The right panel content scrolls vertically: it is checked against its own box (full extent, width of the
            // viewport), the rest of the window with that content hidden, so rows below the viewport do not count as cut.
            var scroll = window.RightPanelSlot.GetVisualDescendants().OfType<ScrollViewer>().Single(s => s.Name == "InspectorScroll");
            var content = (Control)scroll.Content!;
            Assert.True(content.Bounds.Width <= scroll.Viewport.Width + 0.5, $"{name}: content wider than the panel");
            problems.AddRange(Real(LayoutInspector.FindProblems(content, out int inner)).Select(p => $"{name} (panel): {p}"));
            output.WriteLine($"{variant} {language} {name}: right panel content {scroll.Extent.Height:0} of {scroll.Viewport.Height:0} DIP");
            content.IsVisible = false;
            Settle(window);
            problems.AddRange(Real(LayoutInspector.FindProblems(window, out int outer)).Select(p => $"{name}: {p}"));
            content.IsVisible = true; // laid out again by the next state's Settle
            Assert.True(inner >= 8 && outer >= 20, $"{name}: only {inner} + {outer} texts inspected");
            problems.AddRange(UnresolvedKeys(window).Select(t => $"{name}: unresolved key {t}"));
            if (name == "canvas" && Ui.SnapshotsRequested)
            {
                // Shadow section scrolled into view, clamp tooltip open in the window's overlay layer (snapshot).
                scroll.Offset = new Vector(0, scroll.Extent.Height);
                var overlay = new Avalonia.Styling.Style(x => Avalonia.Styling.Selectors.OfType<Avalonia.Controls.Primitives.Popup>(x))
                {
                    Setters = { new Avalonia.Styling.Setter(Avalonia.Controls.Primitives.Popup.ShouldUseOverlayLayerProperty, true) },
                };
                window.Styles.Add(overlay);
                var icon = window.GetVisualDescendants().OfType<Border>().Single(b => b.Name == "ShadowBlurClamp");
                Settle(window);
                // Headless has no pointer: the tooltip is placed under the icon instead of at the pointer.
                ToolTip.SetPlacement(icon, Avalonia.Controls.PlacementMode.Bottom);
                ToolTip.SetIsOpen(icon, true);
                Settle(window);
                using (var frame = window.CaptureRenderedFrame())
                    frame?.Save(Path.Combine(Ui.SnapshotDir(), $"SHD2-{variant}-{language}.png"), PngBitmapEncoderOptions.Default);
                ToolTip.SetIsOpen(icon, false);
                icon.ClearValue(ToolTip.PlacementProperty);
                window.Styles.Remove(overlay);
                scroll.Offset = default;
            }
        }
        Assert.True(problems.Count == 0, $"{variant} {language}:\n" + string.Join("\n", problems));
        if (variant == "1366x768")
            Assert.True(window.CanvasArea.Bounds.Width * window.CanvasArea.Bounds.Height
                        >= 0.55 * window.ClientSize.Width * window.ClientSize.Height);
    });

    /// <summary>All screens of <see cref="LayoutTests"/>, PL and EN.</summary>
    public static TheoryData<string, string> PanelVariants()
    {
        var data = new TheoryData<string, string>();
        foreach (var row in LayoutTests.Variants())
            if (row is [string v, string l]) data.Add(v, l);
        return data;
    }

    // ---- helpers ----

    /// <summary>Shown texts of the form <c>[Key]</c>: what <see cref="Localizer"/> returns for a key missing in the resources.</summary>
    internal static IEnumerable<string> UnresolvedKeys(Visual root) =>
        root.GetVisualDescendants().OfType<TextBlock>()
            .Where(t => t.IsEffectivelyVisible && t.Text is { } s && s.StartsWith('[') && s.EndsWith(']'))
            .Select(t => t.Text!);

    /// <summary>
    /// Drops reports about parts of Fluent templates that draw nothing outside their control: the transparent
    /// <c>FocusTarget</c> hit area of slider track buttons (taller than the track by design), the non-rendering
    /// <c>Popup</c> placeholder of a combo box (its popup opens in its own window) and the slider track's increase
    /// button arranged up to 1 DIP past the slider by the track's rounding (its 3 DIP track line ends 1 DIP early).
    /// </summary>
    internal static IEnumerable<string> Real(IEnumerable<string> problems) =>
        problems.Where(p => !p.StartsWith("Border#FocusTarget ", StringComparison.Ordinal)
                            && !p.StartsWith("Popup#PART_Popup ", StringComparison.Ordinal)
                            && !(p.Contains("PART_IncreaseButton", StringComparison.Ordinal) && OverflowDip(p) <= 1.0));

    /// <summary>How far the first rectangle of a report reaches past the second one (the window or the clipping ancestor).</summary>
    private static double OverflowDip(string problem)
    {
        var rects = System.Text.RegularExpressions.Regex.Matches(problem, @"\[(-?[\d.]+),(-?[\d.]+) ([\d.]+)×([\d.]+)\]")
            .Select(m => new Rect(double.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture), double.Parse(m.Groups[2].Value, CultureInfo.InvariantCulture),
                double.Parse(m.Groups[3].Value, CultureInfo.InvariantCulture), double.Parse(m.Groups[4].Value, CultureInfo.InvariantCulture)))
            .ToList();
        if (rects.Count != 2) return double.PositiveInfinity;
        var (inner, outer) = (rects[0], rects[1]);
        return new[] { outer.X - inner.X, outer.Y - inner.Y, inner.Right - outer.Right, inner.Bottom - outer.Bottom }.Max();
    }

    private static StripSetInspectorViewModel AddSet(PanelsViewModel panels)
    {
        panels.Sets.AddCommand.Execute(null);
        return Assert.IsType<StripSetInspectorViewModel>(panels.Content);
    }

    private static void WithPanels(Action<ProjectViewModel, PanelsViewModel> body) => Ui.Run(() =>
    {
        var root = Directory.CreateTempSubdirectory("pw-vm2-");
        var vm = new ProjectViewModel(AppSettings.Defaults(root.FullName), new NoDialogs());
        var panels = new PanelsViewModel(vm);
        try
        {
            body(vm, panels);
        }
        finally
        {
            panels.Dispose();
            Dispose(vm);
            Localizer.Instance.SetCulture(Localizer.English);
            root.Delete(recursive: true);
        }
    });

    /// <summary>Maximised window on 1366×768 at 100 % (client minus taskbar and caption, as in <see cref="LayoutTests"/>).</summary>
    private static void WithWindow(string language, Action<MainWindow, ProjectViewModel, PanelsViewModel> body) =>
        WithWindow("1366x768", language, body);

    /// <summary>Window on screen <paramref name="variant"/> of <see cref="LayoutTests"/>.</summary>
    private static void WithWindow(string variant, string language, Action<MainWindow, ProjectViewModel, PanelsViewModel> body) => Ui.Run(() =>
    {
        Localizer.Instance.SetCulture(CultureInfo.GetCultureInfo(language));
        var root = Directory.CreateTempSubdirectory("pw-vm2-");
        // Discard: tests that leave the project dirty still close the window, so its panels and scene are released.
        var vm = new ProjectViewModel(AppSettings.Defaults(root.FullName), new NoDialogs { SaveChanges = SaveChangesAnswer.Discard });
        var window = new MainWindow();
        var closed = false;
        window.Closed += (_, _) => closed = true;
        window.AttachProject(vm);
        // Panels only: the raster preview of the 3000×2000 px project would cost seconds per frame here; the canvas fed
        // by the project is covered by CanvasIntegrationTests with small scenes.
        window.PreviewCanvas.Scene = null;
        LayoutTests.ShowOn(window, variant);
        Settle(window);
        try
        {
            body(window, vm, window.Panels!);
        }
        finally
        {
            window.Close();
            var until = DateTime.UtcNow.AddSeconds(10);
            while (!closed && DateTime.UtcNow < until)
            {
                Dispatcher.UIThread.RunJobs();
                Thread.Sleep(5);
            }
            Dispose(vm);
            Localizer.Instance.SetCulture(Localizer.English);
            root.Delete(recursive: true);
        }
        Assert.True(closed, "the window did not close");
    });

    internal static void Settle(Window window)
    {
        Dispatcher.UIThread.RunJobs();
        window.CaptureRenderedFrame()?.Dispose();
        Dispatcher.UIThread.RunJobs();
    }

    internal static void Dispose(ProjectViewModel vm)
    {
        var task = vm.DisposeAsync().AsTask();
        var until = DateTime.UtcNow.AddSeconds(10);
        while (!task.IsCompleted && DateTime.UtcNow < until)
        {
            Dispatcher.UIThread.RunJobs();
            Thread.Sleep(5);
        }
        task.GetAwaiter().GetResult();
    }

    internal sealed class NoDialogs : IProjectDialogs
    {
        /// <summary>Answer to "Save changes?"; Cancel keeps a dirty project open.</summary>
        public SaveChangesAnswer SaveChanges { get; init; } = SaveChangesAnswer.Cancel;

        public Task<string?> PickProjectToOpenAsync() => Task.FromResult<string?>(null);
        public Task<string?> PickProjectToSaveAsync(string suggestedFileName) => Task.FromResult<string?>(null);
        public Task<IReadOnlyList<string>> PickSourceFilesAsync() => Task.FromResult<IReadOnlyList<string>>([]);
        public Task<string?> PickRelinkTargetAsync(string missingPath) => Task.FromResult<string?>(null);
        public Task<SaveChangesAnswer> AskSaveChangesAsync(string projectName) => Task.FromResult(SaveChanges);
        public Task<RecoveryAnswer> AskRecoverAsync(RecoveryCandidate candidate) => Task.FromResult(RecoveryAnswer.Later);
        public Task ShowMessageAsync(string title, string message) => Task.CompletedTask;
        public Task<string?> PickExportFolderAsync(string currentFolder) => Task.FromResult<string?>(null);
        public Task<string?> PickCacheDirectoryAsync(string currentDirectory) => Task.FromResult<string?>(null);
        public Task<bool> ConfirmOverwriteAsync(IReadOnlyList<string> fileNames) => Task.FromResult(false);
    }
}
