using System.Globalization;
using Avalonia;
using Avalonia.Automation;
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

    /// <summary>
    /// The guide a set gets when it first switches to the guide type ends on the canvas at 0, 45, 90 and 135° on a
    /// landscape and a portrait canvas; a guide the set already had comes back unchanged.
    /// </summary>
    [Theory]
    [InlineData(3000, 2000)]
    [InlineData(2000, 3000)]
    public void Default_guide_ends_on_the_canvas_and_a_remembered_guide_is_kept(int width, int height) => WithPanels((vm, panels) =>
    {
        var canvas = Core.Model.Canvas.TryCreate(width, height, vm.Project.Canvas.Dpi).Canvas!;
        vm.ApplyEdit(p => ProjectEdits.SetCanvas(p, canvas));
        Assert.Equal((width, height), (vm.Project.Canvas.WidthPx, vm.Project.Canvas.HeightPx));
        double longer = Math.Max(width, height);
        var (halfWidth, halfHeight) = (width / (2 * longer), height / (2 * longer));
        StripSetInspectorViewModel? set = null;
        foreach (int angle in new[] { 0, 45, 90, 135 })
        {
            set = AddSet(panels);
            set.Angle.FieldValue = angle;
            set.SelectedKind = set.Kinds.Single(k => (SetKind)k.Value == SetKind.Guide);
            var guide = Assert.IsType<BezierGuideGeometry>(vm.Project.StripSets[^1].Geometry);
            Assert.True(guide.IsValid);
            var (start, end) = (guide.Path.Points[0], guide.Path.Points[^1]);
            foreach (var point in new[] { start, end })
            {
                Assert.True(Math.Abs(point.X) <= halfWidth + 1e-9 && Math.Abs(point.Y) <= halfHeight + 1e-9,
                    $"{width}x{height} at {angle}°: end ({point.X:0.####}, {point.Y:0.####}) outside ±({halfWidth:0.####}, {halfHeight:0.####})");
            }
            double length = Math.Sqrt(Math.Pow(end.X - start.X, 2) + Math.Pow(end.Y - start.Y, 2));
            Assert.True(length >= 2 * Math.Min(halfWidth, halfHeight) - 1e-9, $"{width}x{height} at {angle}°: guide {length:0.####} long");
        }

        var last = vm.Project.StripSets[^1].Id;
        var drawn = new BezierGuideGeometry(135, BezierPath.Line(new(0.4, -0.45), new(-0.4, 0.45)));
        Assert.True(drawn.IsValid);
        Assert.True(vm.ApplyEdit(p => ProjectEdits.SetStripSetGeometry(p, last, drawn)));
        set!.SelectedKind = set.Kinds.Single(k => (SetKind)k.Value == SetKind.Straight);
        Assert.IsType<StraightGeometry>(vm.Project.StripSets[^1].Geometry);
        set.SelectedKind = set.Kinds.Single(k => (SetKind)k.Value == SetKind.Guide);
        Assert.Equal(drawn.Path, Assert.IsType<BezierGuideGeometry>(vm.Project.StripSets[^1].Geometry).Path);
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

        vm.ApplyEdit(p => ProjectEdits.AddSource(p, 1000, 800, new SourceFileRef(Path.Combine(Path.GetTempPath(), "pw-panels-missing.jpg")), out _));
        Assert.True(canvas.HasUpscaleWarning);
        Assert.Contains("pw-panels-missing.jpg", canvas.UpscaleWarning);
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

    [Fact]
    public void Set_names_stay_when_sets_are_reordered_removed_or_undone() => WithPanels((vm, panels) =>
    {
        AddSet(panels);
        AddSet(panels);
        string Title(int i) => panels.Sets.Items[i].Title;
        var first = PanelEditor.DefaultSetTitle(1);
        var second = PanelEditor.DefaultSetTitle(2);
        Assert.Equal([first, second], new[] { Title(0), Title(1) });

        panels.Sets.Select(vm.Project.StripSets[0].Id);
        panels.Sets.MoveDownCommand.Execute(null);
        Assert.Equal([second, first], new[] { Title(0), Title(1) });
        Assert.Equal(first, panels.Editor.SetTitle(vm.Project.StripSets[1].Id));

        panels.Sets.Select(vm.Project.StripSets[0].Id);
        panels.Sets.RemoveCommand.Execute(null);
        Assert.Equal(first, Title(0));
        Assert.True(vm.Undo());
        Assert.True(vm.Undo());
        Assert.Equal([first, second], new[] { Title(0), Title(1) });
        Assert.True(vm.Redo());
        Assert.Equal([second, first], new[] { Title(0), Title(1) });
    });

    [Fact]
    public void Renaming_a_set_is_one_undo_step_and_cancelled_or_unchanged_names_keep_the_previous() => WithPanels((vm, panels) =>
    {
        AddSet(panels);
        var item = panels.Sets.Items[0];
        var id = item.Id;
        var undo = vm.UndoCount;

        panels.Sets.BeginRename(panels.Sets.BezierItem);
        Assert.False(panels.Sets.BezierItem.IsEditing);

        panels.Sets.BeginRename(item);
        Assert.True(item.IsEditing);
        Assert.Equal(PanelEditor.DefaultSetTitle(1), item.EditText);
        item.EditText = "  Tło  ";
        panels.Sets.CommitRename(item);
        Assert.False(item.IsEditing);
        Assert.Equal("Tło", vm.Project.GetStripSet(id).Name);
        Assert.Equal("Tło", item.Title);
        Assert.Equal(undo + 1, vm.UndoCount);

        panels.Sets.BeginRename(item);
        item.EditText = "Tło ";
        panels.Sets.CommitRename(item);
        panels.Sets.BeginRename(item);
        item.EditText = "Inna";
        panels.Sets.CancelRename(item);
        panels.Sets.CommitRename(item);
        Assert.Equal("Tło", vm.Project.GetStripSet(id).Name);
        Assert.Equal(undo + 1, vm.UndoCount);

        Assert.True(vm.Undo());
        Assert.Null(vm.Project.GetStripSet(id).Name);
        Assert.Equal(PanelEditor.DefaultSetTitle(1), item.Title);
        Assert.True(vm.Redo());
        Assert.Equal("Tło", item.Title);
    });

    [Fact]
    public void An_empty_or_default_name_returns_the_set_to_its_default_name() => WithPanels((vm, panels) =>
    {
        AddSet(panels);
        var item = panels.Sets.Items[0];
        var id = item.Id;
        foreach (var reset in new[] { "   ", " " + PanelEditor.DefaultSetTitle(1) + " " })
        {
            panels.Sets.BeginRename(item);
            item.EditText = "Tło";
            panels.Sets.CommitRename(item);
            Assert.Equal("Tło", vm.Project.GetStripSet(id).Name);
            var undo = vm.UndoCount;

            panels.Sets.BeginRename(item);
            item.EditText = reset;
            panels.Sets.CommitRename(item);
            Assert.Null(vm.Project.GetStripSet(id).Name);
            Assert.Equal(PanelEditor.DefaultSetTitle(1), item.Title);
            Assert.Equal(undo + 1, vm.UndoCount);

            panels.Sets.BeginRename(item);
            item.EditText = reset;
            panels.Sets.CommitRename(item);
            Assert.Equal(undo + 1, vm.UndoCount);
        }
    });

    [Fact]
    public void A_long_name_is_cut_without_splitting_a_surrogate_pair() => WithPanels((vm, panels) =>
    {
        AddSet(panels);
        var item = panels.Sets.Items[0];
        var max = StripSet.MaxNameLength;
        panels.Sets.BeginRename(item);
        item.EditText = new string('x', max - 1) + "\U0001F600" + "y";
        panels.Sets.CommitRename(item);
        Assert.Equal(new string('x', max - 1), vm.Project.GetStripSet(item.Id).Name);

        panels.Sets.BeginRename(item);
        item.EditText = new string('z', max - 2) + "\U0001F600" + "y";
        panels.Sets.CommitRename(item);
        Assert.Equal(new string('z', max - 2) + "\U0001F600", vm.Project.GetStripSet(item.Id).Name);
    });

    /// <summary>Selecting the single Bézier strips or an existing guide set, or turning the selected set into a guide,
    /// picks Curve; selecting a photo in the source list picks Select; picking by hand still works.</summary>
    [Fact]
    public void Tools_follow_the_strips_the_guide_type_and_a_selected_photo() => WithPanels((vm, panels) =>
    {
        vm.ApplyEdit(p => ProjectEdits.AddSource(p, 1000, 800, new SourceFileRef(Path.Combine(Path.GetTempPath(), "pw-tools-a.jpg")), out _));
        vm.ApplyEdit(p => ProjectEdits.AddSource(p, 1000, 800, new SourceFileRef(Path.Combine(Path.GetTempPath(), "pw-tools-b.jpg")), out _));
        var first = AddSet(panels);
        var second = AddSet(panels);
        using var tools = new CanvasToolsViewModel(vm, panels);
        Assert.Equal(CanvasToolKind.Select, tools.Active);

        second.SelectedKind = second.Kinds.Single(k => (SetKind)k.Value == SetKind.Guide);
        Assert.Equal(CanvasToolKind.Curve, tools.Active);
        tools.Active = CanvasToolKind.Brush;
        Assert.Equal(CanvasToolKind.Brush, tools.Active);

        panels.Sets.Select(first.Id);
        Assert.Equal(CanvasToolKind.Brush, tools.Active);
        panels.Sets.Select(second.Id);
        Assert.Equal(CanvasToolKind.Curve, tools.Active);
        tools.Active = CanvasToolKind.Brush;
        Assert.Equal(CanvasToolKind.Brush, tools.Active);

        panels.Sets.Select(StripSetId.BezierStrips);
        Assert.Equal(CanvasToolKind.Curve, tools.Active);
        tools.Active = CanvasToolKind.Select;
        Assert.Equal(CanvasToolKind.Select, tools.Active);
        tools.Active = CanvasToolKind.Curve;

        vm.Sources.SelectedItem = vm.Sources.Items[1];
        Assert.Equal(CanvasToolKind.Select, tools.Active);
        tools.Active = CanvasToolKind.Brush;
        vm.Sources.SelectedItem = vm.Sources.Items[0];
        Assert.Equal(CanvasToolKind.Select, tools.Active);
    });

    [Fact]
    public void Undo_and_redo_of_the_guide_type_switch_the_tool_with_it() => WithPanels((vm, panels) =>
    {
        AddSet(panels);
        var guide = AddSet(panels);
        using var tools = new CanvasToolsViewModel(vm, panels);
        guide.SelectedKind = guide.Kinds.Single(k => (SetKind)k.Value == SetKind.Guide);
        Assert.Equal(CanvasToolKind.Curve, tools.Active);

        Assert.True(vm.Undo());
        Assert.False(tools.CanUseCurve);
        Assert.Equal(CanvasToolKind.Select, tools.Active);

        Assert.True(vm.Redo());
        Assert.True(tools.CanUseCurve);
        Assert.Equal(CanvasToolKind.Curve, tools.Active);

        tools.Active = CanvasToolKind.Brush;
        Assert.True(vm.Undo());
        Assert.Equal(CanvasToolKind.Brush, tools.Active);
        Assert.True(vm.Redo());
        Assert.Equal(CanvasToolKind.Curve, tools.Active);
    });

    // The text box cuts pasted text by UTF-16 units, so it can leave the high half of a pair within the limit.
    [Fact]
    public void A_name_ending_with_a_lone_high_surrogate_drops_it() => WithPanels((vm, panels) =>
    {
        AddSet(panels);
        var item = panels.Sets.Items[0];
        var max = StripSet.MaxNameLength;
        panels.Sets.BeginRename(item);
        item.EditText = new string('x', max - 1) + "\uD83D";
        panels.Sets.CommitRename(item);
        Assert.Equal(new string('x', max - 1), vm.Project.GetStripSet(item.Id).Name);

        var undo = vm.UndoCount;
        panels.Sets.BeginRename(item);
        item.EditText = "a\uDE00b";
        panels.Sets.CommitRename(item);
        Assert.Equal(new string('x', max - 1), vm.Project.GetStripSet(item.Id).Name);
        Assert.Equal(undo, vm.UndoCount);
    });

    /// <summary>F2 on the list and the pencil in a row open the same name editor as a double-click: Enter or leaving
    /// the box applies, Esc cancels, undo and redo follow. The Ribbons row has no pencil and F2 ignores it.</summary>
    [Fact]
    public void F2_and_the_pencil_open_the_set_name_editor() => WithWindow("en", (window, vm, panels) =>
    {
        AddSet(panels);
        AddSet(panels);
        Settle(window);
        var list = window.LeftPanelSlot.GetVisualDescendants().OfType<ListBox>().Single(l => l.Name == "SetList");
        Control Row(StripSetItemViewModel item) => (Control)list.ContainerFromItem(item)!;
        Button Pencil(StripSetItemViewModel item) =>
            Row(item).GetVisualDescendants().OfType<Button>().Single(b => b.Name == "RenameSetButton");
        TextBox Box(StripSetItemViewModel item) =>
            Row(item).GetVisualDescendants().OfType<TextBox>().Single(b => b.Name == "NameBox");
        void Press(Key key)
        {
            window.KeyPress(key, RawInputModifiers.None, PhysicalKey.None, null);
            window.KeyRelease(key, RawInputModifiers.None, PhysicalKey.None, null);
            Settle(window);
        }
        var first = panels.Sets.Items[0];
        var second = panels.Sets.Items[1];
        var undo = vm.UndoCount;

        // F2 on the selected row, Enter applies.
        panels.Sets.SelectedItem = first;
        Settle(window);
        Row(first).Focus();
        Settle(window);
        Assert.Equal(1, Pencil(first).Opacity);
        Assert.Equal(0, Pencil(second).Opacity);
        // The hidden pencil takes no clicks: a press there lands on its row.
        Assert.True(Pencil(first).IsHitTestVisible);
        Assert.False(Pencil(second).IsHitTestVisible);
        var hidden = Pencil(second);
        var centre = hidden.TranslatePoint(new Point(hidden.Bounds.Width / 2, hidden.Bounds.Height / 2), window)!.Value;
        var hit = Assert.IsAssignableFrom<Visual>(window.InputHitTest(centre));
        Assert.DoesNotContain(hidden, hit.GetSelfAndVisualAncestors());
        Assert.Contains(Row(second), hit.GetSelfAndVisualAncestors());
        Press(Key.F2);
        Assert.True(first.IsEditing);
        Assert.True(Box(first).IsFocused);
        Assert.False(Pencil(first).IsVisible);
        first.EditText = "Sky";
        Press(Key.Enter);
        Assert.False(first.IsEditing);
        Assert.Equal("Sky", vm.Project.GetStripSet(first.Id).Name);
        Assert.Equal(undo + 1, vm.UndoCount);

        // The pencil of another row selects it and edits it; Esc cancels.
        // Each pencil is named after its set.
        Assert.Equal(string.Format(CultureInfo.CurrentCulture, Localizer.Instance["Sets_RenameItem"], "Sky"),
            AutomationProperties.GetName(Pencil(first)));
        Assert.Equal(string.Format(CultureInfo.CurrentCulture, Localizer.Instance["Sets_RenameItem"], second.Title),
            AutomationProperties.GetName(Pencil(second)));
        Pencil(second).RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        Settle(window);
        Assert.Same(second, panels.Sets.SelectedItem);
        Assert.True(second.IsEditing);
        Assert.Equal(PanelEditor.DefaultSetTitle(2), Box(second).Text);
        second.EditText = "Ground";
        Press(Key.Escape);
        Assert.False(second.IsEditing);
        Assert.Null(vm.Project.GetStripSet(second.Id).Name);
        Assert.Equal(undo + 1, vm.UndoCount);

        // Leaving the box applies.
        Pencil(second).RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        Settle(window);
        second.EditText = "Ground";
        Assert.True(Box(second).IsFocused);
        Assert.True(window.LeftPanelSlot.GetVisualDescendants().OfType<Button>().Single(b => b.Name == "AddSetButton").Focus());
        Settle(window);
        Assert.False(second.IsEditing);
        Assert.Equal("Ground", vm.Project.GetStripSet(second.Id).Name);
        Assert.Equal(undo + 2, vm.UndoCount);

        Assert.True(vm.Undo());
        Assert.Null(vm.Project.GetStripSet(second.Id).Name);
        Assert.True(vm.Redo());
        Assert.Equal("Ground", second.Title);

        // The Ribbons row has no pencil and F2 does nothing there.
        Assert.False(Pencil(panels.Sets.BezierItem).IsVisible);
        panels.Sets.SelectedItem = panels.Sets.BezierItem;
        Settle(window);
        Row(panels.Sets.BezierItem).Focus();
        Press(Key.F2);
        Assert.False(panels.Sets.BezierItem.IsEditing);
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

    [Fact]
    public void Double_click_on_the_width_slider_restores_the_default_in_one_undo_step() => WithWindow("en", (window, vm, panels) =>
    {
        var set = AddSet(panels);
        set.Width.FieldValue = 400m;
        Settle(window);
        var edited = vm.Project.StripSets[0].Width;
        Assert.NotEqual(StripSet.DefaultWidth, edited);
        var slider = window.RightPanelSlot.GetVisualDescendants().OfType<Slider>()
            .Single(s => s.IsEffectivelyVisible && s.DataContext is NumberFieldViewModel { Label: var l } && l == Localizer.Instance["Set_Width"]);
        var rect = LayoutInspector.RectIn(slider, window)!.Value;
        var at = new Point(rect.X + rect.Width * 0.9, rect.Center.Y);
        int before = vm.UndoCount;

        window.MouseDown(at, MouseButton.Left);
        window.MouseUp(at, MouseButton.Left);
        Settle(window);
        Assert.NotEqual(edited, vm.Project.StripSets[0].Width);
        window.MouseDown(at, MouseButton.Left);
        window.MouseUp(at, MouseButton.Left);
        Settle(window);

        Assert.Equal(StripSet.DefaultWidth, vm.Project.StripSets[0].Width);
        Assert.Equal(before + 1, vm.UndoCount);
        Assert.Equal((double)StripSet.DefaultWidth.Value, slider.Value, 12);
        Assert.True(vm.Undo());
        Assert.Equal(edited, vm.Project.StripSets[0].Width);
    });

    [Fact]
    public void Slider_reset_restores_the_value_of_a_new_set_strip_and_shadow() => WithPanels((vm, panels) =>
    {
        vm.ApplyEdit(p => ProjectEdits.AddStripSet(p, out _));
        var set = AddSet(panels);
        set.SelectedKind = set.Kinds.Single(k => (SetKind)k.Value == SetKind.Straight);
        set.Angle.FieldValue = 12m;
        set.Width.FieldValue = 250m;
        set.Offset.FieldValue = 30m;
        set.GapWidth.FieldValue = 20m;
        foreach (var f in new[] { set.Angle, set.Width, set.Offset, set.GapWidth })
        {
            int before = vm.UndoCount;
            f.ResetCommand.Execute(null);
            Assert.Equal(before + 1, vm.UndoCount);
        }
        var s = vm.Project.StripSets[1];
        Assert.Equal(90, s.Geometry.AngleDeg);
        Assert.Equal(StripSet.DefaultWidth, s.Width);
        Assert.Equal(RelLength.Zero, ((StraightGeometry)s.Geometry).Offset);
        Assert.Equal(GapSettings.Default.Width, s.Gap.Width);

        set.SelectedKind = set.Kinds.Single(k => (SetKind)k.Value == SetKind.Sine);
        set.Amplitude.FieldValue = 5m;
        set.Frequency.FieldValue = 7m;
        set.Phase.FieldValue = 40m;
        foreach (var f in new[] { set.Amplitude, set.Frequency, set.Phase }) f.ResetCommand.Execute(null);
        var sine = Assert.IsType<SineGeometry>(vm.Project.StripSets[1].Geometry);
        Assert.Equal((StripSetInspectorViewModel.DefaultAmplitude, StripSetInspectorViewModel.DefaultFrequency, 0.0),
            (sine.Amplitude, sine.Frequency, sine.PhaseDeg));

        var shadow = panels.Canvas.Shadow;
        shadow.Blur.FieldValue = 9m;
        shadow.Opacity.FieldValue = 80m;
        shadow.OffsetX.FieldValue = -7m;
        shadow.OffsetY.FieldValue = 6m;
        foreach (var f in new[] { shadow.Blur, shadow.Opacity, shadow.OffsetX, shadow.OffsetY }) f.ResetCommand.Execute(null);
        Assert.Equal(ShadowSettings.Default with { Enabled = vm.Project.Shadow.Enabled }, vm.Project.Shadow);

        vm.ApplyEdit(p => ProjectEdits.AddBezierStrip(p, new RelLength(0.12), null, out _));
        panels.Sets.SelectedItem = panels.Sets.BezierItem;
        var bezier = Assert.IsType<BezierStripsInspectorViewModel>(panels.Content);
        bezier.SelectedItem = bezier.Items[0];
        bezier.Width.ResetCommand.Execute(null);
        Assert.Equal(BezierStripsInspectorViewModel.NewStripWidth, vm.Project.BezierStrips[0].Width);

        panels.Overrides.RadiusDip = 50;
        panels.Overrides.ResetRadiusCommand.Execute(null);
        Assert.Equal(OverridesViewModel.DefaultRadiusDip, panels.Overrides.RadiusDip);
    });

    [Fact]
    public void Choosing_one_photo_replaces_the_set_cycle_in_one_undo_step() => WithPanels((vm, panels) =>
    {
        var (s0, s1) = AddTwoSources(vm);
        var set = AddSet(panels);
        Assert.Equal([s0], vm.Project.StripSets[0].SourceIds);
        Assert.Equal(s0, (SourceId)set.SinglePhoto!.Value);
        Assert.False(set.IsMultiExpanded);
        int before = vm.UndoCount;

        set.SinglePhoto = set.AvailableSources.Single(c => (SourceId)c.Value == s1);
        Assert.Equal([s1], vm.Project.StripSets[0].SourceIds);
        Assert.Equal(before + 1, vm.UndoCount);
        Assert.Equal(s1, (SourceId)set.SinglePhoto!.Value);
        Assert.False(set.IsMultiExpanded);

        Assert.True(vm.Undo());
        Assert.Equal([s0], vm.Project.StripSets[0].SourceIds);
        Assert.Equal(s0, (SourceId)set.SinglePhoto!.Value);
        Assert.True(vm.Redo());
        Assert.Equal(s1, (SourceId)set.SinglePhoto!.Value);
    });

    [Fact]
    public void The_cycle_editor_opens_by_itself_when_a_set_alternates_several_photos() => WithPanels((vm, panels) =>
    {
        var (s0, s1) = AddTwoSources(vm);
        var set = AddSet(panels);
        Assert.False(set.IsMultiExpanded);

        set.SourceToAdd = set.AvailableSources.Single(c => (SourceId)c.Value == s1);
        set.AddSourceCommand.Execute(null);
        Assert.Equal([s0, s1], vm.Project.StripSets[0].SourceIds);
        Assert.True(set.IsMultiExpanded);
        Assert.Null(set.SinglePhoto);
        Assert.Contains("2", set.SinglePhotoPlaceholder);

        // One click on a photo goes back to a single photo; the editor stays as the user left it.
        set.SinglePhoto = set.AvailableSources.Single(c => (SourceId)c.Value == s0);
        Assert.Equal([s0], vm.Project.StripSets[0].SourceIds);
        Assert.True(set.IsMultiExpanded);

        // A set opened with several photos shows the editor at once.
        Assert.True(vm.Undo());
        var other = AddSet(panels);
        panels.Sets.Select(vm.Project.StripSets[0].Id);
        var reopened = Assert.IsType<StripSetInspectorViewModel>(panels.Content);
        Assert.NotSame(other, reopened);
        Assert.True(reopened.IsMultiExpanded);
    });

    [Fact]
    public void Canvas_tab_keeps_the_selection_and_a_new_selection_shows_the_selected_item() => WithPanels((vm, panels) =>
    {
        Assert.True(panels.IsCanvasTab);
        Assert.False(panels.HasSelection);
        panels.IsElementTab = true;
        Assert.True(panels.IsCanvasTab);

        var first = AddSet(panels);
        Assert.True(panels.IsElementTab);
        var id = first.Id;

        panels.IsCanvasTab = true;
        Assert.Same(panels.Canvas, panels.Content);
        Assert.Equal(id, panels.SelectedSetId);
        panels.IsElementTab = true;
        Assert.Same(first, panels.Content);

        first.ShowBackgroundSettingsCommand.Execute(null);
        Assert.True(panels.IsCanvasTab);
        var second = AddSet(panels);
        Assert.True(panels.IsElementTab);
        Assert.NotEqual(id, second.Id);
    });

    [Fact]
    public void Shadow_switch_of_a_set_is_the_project_shadow_with_undo_and_redo() => WithPanels((vm, panels) =>
    {
        AddTwoSources(vm);
        var set = AddSet(panels);
        Assert.Same(panels.Canvas.Shadow, set.Shadow);
        Assert.False(panels.IsShadowOn);
        int before = vm.UndoCount;

        set.Shadow.IsEnabled = true;
        Assert.True(vm.Project.Shadow.Enabled);
        Assert.True(panels.IsShadowOn);
        Assert.Equal(before + 1, vm.UndoCount);

        Assert.True(vm.Undo());
        Assert.False(vm.Project.Shadow.Enabled);
        Assert.False(set.Shadow.IsEnabled);
        Assert.False(panels.IsShadowOn);
        Assert.True(vm.Redo());
        Assert.True(set.Shadow.IsEnabled);
        Assert.True(panels.IsShadowOn);

        var requested = 0;
        panels.ShadowSettingsRequested += (_, _) => requested++;
        set.ShowShadowSettingsCommand.Execute(null);
        Assert.True(panels.IsCanvasTab);
        Assert.Equal(set.Id, panels.SelectedSetId);
        Assert.Equal(1, requested);

        // A limited shadow is named in text under the shadow fields, not only in the tooltip.
        set.Shadow.Blur.Value = 0.05;
        Assert.True(set.Shadow.HasClamp);
        Assert.Contains(panels.Editor.SetTitle(set.Id), set.Shadow.ClampSummary);
    });

    [Fact]
    public void Shadow_switch_of_one_set_or_bezier_strip_changes_only_that_caster_with_undo() => WithPanels((vm, panels) =>
    {
        AddTwoSources(vm);
        var first = AddSet(panels);
        var second = AddSet(panels);
        Assert.True(first.CastsShadow);
        Assert.True(second.CastsShadow);
        second.Shadow.IsEnabled = true;
        int before = vm.UndoCount;

        second.CastsShadow = false;
        Assert.False(vm.Project.GetStripSet(second.Id).CastsShadow);
        Assert.True(vm.Project.GetStripSet(first.Id).CastsShadow);
        Assert.True(vm.Project.Shadow.Enabled);
        Assert.Equal(before + 1, vm.UndoCount);
        Assert.True(vm.Undo());
        Assert.True(second.CastsShadow);
        Assert.True(vm.Redo());
        Assert.False(second.CastsShadow);

        panels.Sets.SelectedItem = panels.Sets.BezierItem;
        var b = Assert.IsType<BezierStripsInspectorViewModel>(panels.Content);
        Assert.Same(panels.Canvas.Shadow, b.Shadow);
        b.AddCommand.Execute(null);
        b.AddCommand.Execute(null);
        var top = b.SelectedItem!.Id;
        Assert.True(b.CastsShadow);
        before = vm.UndoCount;
        b.CastsShadow = false;
        Assert.False(vm.Project.GetBezierStrip(top).CastsShadow);
        Assert.All(vm.Project.BezierStrips.Where(s => s.Id != top), s => Assert.True(s.CastsShadow));
        Assert.Equal(before + 1, vm.UndoCount);
        b.SelectedItem = b.Items.Single(i => i.Id != top);
        Assert.True(b.CastsShadow);
        Assert.True(vm.Undo());
        Assert.True(vm.Project.GetBezierStrip(top).CastsShadow);
        Assert.False(vm.Project.GetStripSet(second.Id).CastsShadow);

        var requested = 0;
        panels.ShadowSettingsRequested += (_, _) => requested++;
        b.ShowShadowSettingsCommand.Execute(null);
        Assert.True(panels.IsCanvasTab);
        Assert.Equal(1, requested);
    });

    [Fact]
    public void Gap_background_row_of_a_set_opens_the_project_background_on_the_canvas_tab() => WithPanels((vm, panels) =>
    {
        var set = AddSet(panels);
        set.GapEnabled = true;
        Assert.Same(panels.Background, set.Background);
        int before = vm.UndoCount;
        var background = 0;
        var shadow = 0;
        panels.BackgroundSettingsRequested += (_, _) => background++;
        panels.ShadowSettingsRequested += (_, _) => shadow++;

        set.ShowBackgroundSettingsCommand.Execute(null);
        Assert.True(panels.IsCanvasTab);
        Assert.Same(panels.Canvas, panels.Content);
        Assert.Same(panels.Background, panels.Canvas.Background);
        Assert.Equal(set.Id, panels.SelectedSetId);
        Assert.Equal((1, 0), (background, shadow));
        Assert.Equal(before, vm.UndoCount);
    });

    [Fact]
    public void Gap_background_row_of_a_set_changes_the_project_colour_with_a_preset() => WithWindow("en", (window, vm, panels) =>
    {
        var set = AddSet(panels);
        set.GapEnabled = true;
        Settle(window);
        var picker = window.GetVisualDescendants().OfType<Views.Inspector.ColorSwatchPicker>()
            .Single(p => p.Name == "GapBackgroundSwatch");
        Assert.True(picker.IsEffectivelyVisible);
        int before = vm.UndoCount;

        picker.Pick("#EAF0F5");
        Settle(window);
        Assert.Equal(new ColorRgb8(0xEA, 0xF0, 0xF5), vm.Project.Background.Color);
        Assert.Equal(before + 1, vm.UndoCount);
        Assert.Same(set, panels.Content);

        panels.Background.IsTransparent = true;
        Settle(window);
        Assert.False(picker.IsEffectivelyVisible);
    });

    /// <summary>
    /// The colour grid opens from the swatch with the mouse and with the keyboard; a click on a preset and Enter on a
    /// preset reached with the arrows each change the project colour in one undo step and close the grid.
    /// </summary>
    [Fact]
    public void Colour_grid_opens_and_picks_a_preset_with_the_mouse_and_the_keyboard() => WithWindow("en", (window, vm, panels) =>
    {
        var set = AddSet(panels);
        set.GapEnabled = true;
        // Popups in the window's overlay layer, so the grid takes pointer and key input through the window.
        var overlay = new Avalonia.Styling.Style(x => Avalonia.Styling.Selectors.OfType<Avalonia.Controls.Primitives.Popup>(x))
        {
            Setters = { new Avalonia.Styling.Setter(Avalonia.Controls.Primitives.Popup.ShouldUseOverlayLayerProperty, true) },
        };
        window.Styles.Add(overlay);
        Settle(window);
        var picker = window.GetVisualDescendants().OfType<Views.Inspector.ColorSwatchPicker>().Single(p => p.Name == "GapBackgroundSwatch");
        var swatch = picker.GetVisualDescendants().OfType<Button>().Single(b => b.Name == "SwatchButton");
        var flyout = Assert.IsType<Flyout>(swatch.Flyout);
        var presets = ((Panel)flyout.Content!).Children.OfType<Panel>().SelectMany(p => p.Children).OfType<Button>().ToList();
        Assert.Equal(ColorSwatchPicker.Presets.Count, presets.Count);
        Point Centre(Control c) => c.TranslatePoint(new Point(c.Bounds.Width / 2, c.Bounds.Height / 2), window)!.Value;
        int before = vm.UndoCount;

        window.MouseDown(Centre(swatch), MouseButton.Left, RawInputModifiers.None);
        window.MouseUp(Centre(swatch), MouseButton.Left, RawInputModifiers.None);
        Settle(window);
        Assert.True(flyout.IsOpen, "the grid did not open on a click");
        var target = presets.Single(b => (string)b.Tag! == "#7F95AB");
        window.MouseDown(Centre(target), MouseButton.Left, RawInputModifiers.None);
        window.MouseUp(Centre(target), MouseButton.Left, RawInputModifiers.None);
        Settle(window);
        Assert.False(flyout.IsOpen, "the grid stayed open after a pick");
        Assert.Equal(new ColorRgb8(0x7F, 0x95, 0xAB), vm.Project.Background.Color);
        Assert.Equal(before + 1, vm.UndoCount);

        swatch.Focus(NavigationMethod.Tab);
        window.KeyPress(Key.Enter, RawInputModifiers.None, PhysicalKey.Enter, null);
        Settle(window);
        Assert.True(flyout.IsOpen, "the grid did not open on Enter");
        string? Focused() => (window.FocusManager!.GetFocusedElement() as Control)?.Tag as string;
        Assert.Equal(ColorSwatchPicker.Presets[0], Focused());
        (Key Key, PhysicalKey Physical, int Expected)[] moves =
        [
            (Key.Left, PhysicalKey.ArrowLeft, 0), // edge of the row: stays
            (Key.Right, PhysicalKey.ArrowRight, 1),
            (Key.Down, PhysicalKey.ArrowDown, 9),
            (Key.Up, PhysicalKey.ArrowUp, 1),
            (Key.Down, PhysicalKey.ArrowDown, 9),
            (Key.Down, PhysicalKey.ArrowDown, 9), // last row: stays
            (Key.Tab, PhysicalKey.Tab, 10),
        ];
        foreach (var (key, physical, expected) in moves)
        {
            window.KeyPress(key, RawInputModifiers.None, physical, null);
            Settle(window);
            Assert.Equal(ColorSwatchPicker.Presets[expected], Focused());
        }
        window.KeyPress(Key.Enter, RawInputModifiers.None, PhysicalKey.Enter, null);
        Settle(window);
        Assert.False(flyout.IsOpen, "the grid stayed open after Enter on a preset");
        Assert.Equal(ColorSwatchPicker.Presets[10], BackgroundEditorViewModel.Format(vm.Project.Background.Color));
        Assert.Equal(before + 2, vm.UndoCount);
        window.Styles.Remove(overlay);
    });

    /// <summary>
    /// The free RGB picker under the presets, on the set panel and on the canvas tab: any number of colour changes while
    /// the grid is open is one undo step written when it closes; undo and redo restore both colours.
    /// </summary>
    [Theory]
    [InlineData("GapBackgroundSwatch")]
    [InlineData("BackgroundSwatch")]
    public void Free_colour_changes_are_one_undo_step_when_the_grid_closes(string pickerName) => WithWindow("en", (window, vm, panels) =>
    {
        var set = AddSet(panels);
        set.GapEnabled = true;
        if (pickerName == "BackgroundSwatch") set.ShowBackgroundSettingsCommand.Execute(null);
        Settle(window);
        var picker = window.GetVisualDescendants().OfType<ColorSwatchPicker>().Single(p => p.Name == pickerName);
        var swatch = picker.GetVisualDescendants().OfType<Button>().Single(b => b.Name == "SwatchButton");
        var flyout = Assert.IsType<Flyout>(swatch.Flyout);
        var view = ((Panel)flyout.Content!).Children.OfType<Avalonia.Controls.ColorView>().Single();
        Assert.False(view.IsAlphaEnabled);
        var start = vm.Project.Background.Color;
        int before = vm.UndoCount;

        flyout.ShowAt(swatch);
        Settle(window);
        Assert.Equal(Avalonia.Media.Color.FromRgb(start.R, start.G, start.B), view.Color);
        // A drag across the spectrum: many changes, no edit until the grid closes.
        for (byte i = 1; i <= 5; i++) view.Color = Avalonia.Media.Color.FromRgb((byte)(40 * i), 90, 120);
        Settle(window);
        Assert.Equal(start, vm.Project.Background.Color);
        Assert.Equal(before, vm.UndoCount);
        flyout.Hide();
        Settle(window);
        var picked = new ColorRgb8(200, 90, 120);
        Assert.Equal(picked, vm.Project.Background.Color);
        Assert.Equal(before + 1, vm.UndoCount);
        Assert.Equal("#C85A78", picker.ColorHex);

        vm.UndoCommand.Execute(null);
        Settle(window);
        Assert.Equal(start, vm.Project.Background.Color);
        vm.RedoCommand.Execute(null);
        Settle(window);
        Assert.Equal(picked, vm.Project.Background.Color);

        // Opening and closing without a change adds nothing.
        flyout.ShowAt(swatch);
        Settle(window);
        flyout.Hide();
        Settle(window);
        Assert.Equal(before + 1, vm.UndoCount);
    });

    /// <summary>
    /// Escape while the free colour is previewed closes the grid and restores the colour it had on opening, with no undo step;
    /// a click outside the grid keeps the previewed colour as one undo step.
    /// </summary>
    [Fact]
    public void Escape_cancels_the_free_colour_and_a_click_outside_keeps_it() => WithWindow("en", (window, vm, panels) =>
    {
        var set = AddSet(panels);
        set.GapEnabled = true;
        // Popups in the window's overlay layer, so the grid takes pointer and key input through the window.
        var overlay = new Avalonia.Styling.Style(x => Avalonia.Styling.Selectors.OfType<Avalonia.Controls.Primitives.Popup>(x))
        {
            Setters = { new Avalonia.Styling.Setter(Avalonia.Controls.Primitives.Popup.ShouldUseOverlayLayerProperty, true) },
        };
        window.Styles.Add(overlay);
        Settle(window);
        var picker = window.GetVisualDescendants().OfType<ColorSwatchPicker>().Single(p => p.Name == "GapBackgroundSwatch");
        var swatch = picker.GetVisualDescendants().OfType<Button>().Single(b => b.Name == "SwatchButton");
        var flyout = Assert.IsType<Flyout>(swatch.Flyout);
        var content = (Panel)flyout.Content!;
        var view = content.Children.OfType<Avalonia.Controls.ColorView>().Single();
        var firstPreset = content.Children.OfType<Panel>().SelectMany(p => p.Children).OfType<Button>().First();
        var start = vm.Project.Background.Color;
        string startHex = BackgroundEditorViewModel.Format(start);
        int before = vm.UndoCount;
        string SwatchColour() => ((Avalonia.Media.ISolidColorBrush)picker.GetVisualDescendants().OfType<Border>()
            .Single(b => b.Name == "SwatchFill").Background!).Color.ToString();

        flyout.ShowAt(swatch);
        Settle(window);
        view.Color = Avalonia.Media.Color.FromRgb(0x12, 0x34, 0x56);
        Settle(window);
        Assert.Equal("#ff123456", SwatchColour());
        firstPreset.Focus(NavigationMethod.Tab);
        window.KeyPress(Key.Escape, RawInputModifiers.None, PhysicalKey.Escape, null);
        Settle(window);
        Assert.False(flyout.IsOpen, "the grid stayed open after Escape");
        Assert.Equal(start, vm.Project.Background.Color);
        Assert.Equal(startHex, picker.ColorHex);
        Assert.Equal(before, vm.UndoCount);
        Assert.Equal(Avalonia.Media.Color.FromRgb(start.R, start.G, start.B).ToString(), SwatchColour());

        flyout.ShowAt(swatch);
        Settle(window);
        view.Color = Avalonia.Media.Color.FromRgb(0x12, 0x34, 0x56);
        Settle(window);
        var outside = new Point(4, window.Bounds.Height - 4);
        window.MouseDown(outside, MouseButton.Left, RawInputModifiers.None);
        window.MouseUp(outside, MouseButton.Left, RawInputModifiers.None);
        Settle(window);
        Assert.False(flyout.IsOpen, "the grid stayed open after a click outside");
        Assert.Equal(new ColorRgb8(0x12, 0x34, 0x56), vm.Project.Background.Color);
        Assert.Equal(before + 1, vm.UndoCount);
        window.Styles.Remove(overlay);
    });

    /// <summary>
    /// The open grid with the free picker, on the set panel and on the canvas tab, stays inside a maximised window on
    /// 1366×768 at 100, 125 and 150 % and leaves the swatch visible.
    /// </summary>
    [Theory]
    [InlineData(1.0, "pl", "GapBackgroundSwatch")]
    [InlineData(1.25, "pl", "GapBackgroundSwatch")]
    [InlineData(1.5, "pl", "GapBackgroundSwatch")]
    [InlineData(1.0, "en", "GapBackgroundSwatch")]
    [InlineData(1.0, "pl", "BackgroundSwatch")]
    [InlineData(1.25, "pl", "BackgroundSwatch")]
    [InlineData(1.5, "pl", "BackgroundSwatch")]
    [InlineData(1.0, "en", "BackgroundSwatch")]
    public void Colour_grid_fits_the_smallest_screen(double scaling, string language, string pickerName)
    {
        string key = $"1366x768-{scaling * 100:0} {pickerName}";
        WithWindow("1366x768", language, (window, vm, panels) =>
        {
            // The same screen at a larger scaling; the window keeps its minimum size where the screen is smaller.
            var screen = new LayoutTests.Screen(1366, 768, scaling);
            window.Width = screen.Client.Width;
            window.Height = screen.Client.Height;
            window.SetRenderScaling(scaling);
            var set = AddSet(panels);
            set.GapEnabled = true;
            // A colour inside the spectrum: at its corners (white, black) the marker sits on the edge by design.
            panels.Background.ColorHex = "#7F95AB";
            if (pickerName == "BackgroundSwatch") set.ShowBackgroundSettingsCommand.Execute(null);
            Settle(window);
            var picker = window.GetVisualDescendants().OfType<ColorSwatchPicker>().Single(p => p.Name == pickerName);
            bool snapshot = Ui.SnapshotsRequested && scaling == 1.0 && language == "pl" && pickerName == "GapBackgroundSwatch";
            AssertColourGridFits(window, picker, scaling, $"{key} {language}", output, snapshot ? "colour-grid-open-pl.png" : null);
        });
    }

    /// <summary>
    /// Opens the grid of <paramref name="picker"/> in the overlay layer of <paramref name="window"/> and checks that it
    /// stays inside the window, is not larger than the work area of 1366×768 at <paramref name="scaling"/>, does not
    /// cover the swatch and cuts nothing.
    /// </summary>
    internal static void AssertColourGridFits(Window window, ColorSwatchPicker picker, double scaling, string key,
        ITestOutputHelper output, string? snapshotName = null)
    {
        var overlay = new Avalonia.Styling.Style(x => Avalonia.Styling.Selectors.OfType<Avalonia.Controls.Primitives.Popup>(x))
        {
            Setters = { new Avalonia.Styling.Setter(Avalonia.Controls.Primitives.Popup.ShouldUseOverlayLayerProperty, true) },
        };
        window.Styles.Add(overlay);
        Settle(window);
        var swatch = picker.GetVisualDescendants().OfType<Button>().Single(b => b.Name == "SwatchButton");
        var flyout = Assert.IsType<Flyout>(swatch.Flyout);
        flyout.ShowAt(swatch);
        Settle(window);
        try
        {
            var content = (Control)flyout.Content!;
            var presenter = content.GetVisualAncestors().OfType<FlyoutPresenter>().First();
            var rect = new Rect(presenter.TranslatePoint(default, window)!.Value, presenter.Bounds.Size);
            var swatchRect = new Rect(swatch.TranslatePoint(default, window)!.Value, swatch.Bounds.Size);
            output.WriteLine($"{key}: grid {rect.Width:0}×{rect.Height:0} DIP at {rect.X:0},{rect.Y:0}; swatch at {swatchRect.X:0},{swatchRect.Y:0}; window {window.ClientSize.Width:0}×{window.ClientSize.Height:0} DIP");
            if (snapshotName is not null)
            {
                // The spectrum draws its bitmaps on a background thread after the first layout.
                // Waits until the spectrum shape is filled with its bitmap (at most 5 s; only the snapshot depends on it).
                bool SpectrumDrawn() => content.GetVisualDescendants().OfType<Avalonia.Controls.Primitives.ColorSpectrum>()
                    .SelectMany(s => s.GetVisualDescendants().OfType<Avalonia.Controls.Shapes.Shape>())
                    .Any(s => s.IsVisible && s.Name is "PART_SpectrumRectangle" or "PART_SpectrumEllipse" && s.Fill is Avalonia.Media.ImageBrush);
                for (int i = 0; i < 200 && !SpectrumDrawn(); i++)
                {
                    Thread.Sleep(25);
                    Settle(window);
                }
                output.WriteLine($"{key}: spectrum drawn {SpectrumDrawn()}");
                Settle(window);
                using (var frame = window.CaptureRenderedFrame())
                    frame?.Save(Path.Combine(Ui.SnapshotDir(), snapshotName), PngBitmapEncoderOptions.Default);
            }
            Assert.True(new Rect(window.ClientSize).Contains(rect), $"{key}: the grid {rect} leaves the window {window.ClientSize}");
            // At 125 and 150 % the smallest window is larger than this screen; the system places the popup inside the
            // screen's work area (above the taskbar), so the grid must not be larger than that area.
            var workArea = new Size(1366 / scaling, 768 / scaling - 40);
            Assert.True(rect.Width <= workArea.Width && rect.Height <= workArea.Height, $"{key}: the grid {rect.Size} exceeds the work area {workArea}");
            // The swatch is the only preview of the colour being picked.
            Assert.False(rect.Intersects(swatchRect), $"{key}: the grid {rect} covers the swatch {swatchRect}");
            var problems = Real(LayoutInspector.FindProblems(presenter)).ToList();
            Assert.True(problems.Count == 0, string.Join("\n", problems));
        }
        finally
        {
            flyout.Hide();
            window.Styles.Remove(overlay);
            Settle(window);
        }
    }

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
        var scrolledStates = 0;
        foreach (var (name, select) in states)
        {
            select();
            Settle(window);
            if (Ui.SnapshotsRequested)
                using (var frame = window.CaptureRenderedFrame())
                    frame?.Save(Path.Combine(Ui.SnapshotDir(), $"panels-{name}-{variant}-{language}.png"), PngBitmapEncoderOptions.Default);
            // The right panel content scrolls vertically: it is checked against its own box (full extent, width of the
            // viewport), the rest of the window with that content hidden, so rows below the viewport do not count as cut.
            var scroll = window.RightPanelSlot.GetVisualDescendants().OfType<ScrollViewer>().Single(s => s.Name == "InspectorScroll");
            var content = (Control)scroll.Content!;
            Assert.True(content.Bounds.Width <= scroll.Viewport.Width + 0.5, $"{name}: content wider than the panel");
            problems.AddRange(Real(LayoutInspector.FindProblems(content, out int inner)).Select(p => $"{name} (panel): {p}"));
            output.WriteLine($"{variant} {language} {name}: right panel content {scroll.Extent.Height:0} of {scroll.Viewport.Height:0} DIP");
            if (scroll.Extent.Height > scroll.Viewport.Height + 0.5)
            {
                // Content below the edge: the scroll bar is shown without hovering and lies beside the fields, not over them.
                var bar = scroll.GetVisualDescendants().OfType<Avalonia.Controls.Primitives.ScrollBar>()
                    .Single(b => b.TemplatedParent == scroll && b.Orientation == Avalonia.Layout.Orientation.Vertical);
                Assert.True(bar.IsEffectivelyVisible && bar.IsExpanded, $"{name}: the right panel scrolls without a visible scroll bar");
                double barLeft = bar.TranslatePoint(default, window)!.Value.X;
                double contentRight = content.TranslatePoint(new Point(content.Bounds.Width, 0), window)!.Value.X;
                Assert.True(barLeft >= contentRight - 0.5, $"{name}: the scroll bar covers the fields ({barLeft:0.#} < {contentRight:0.#})");
                // The bar lies over the panel padding: the fields keep the whole width of the panel.
                Assert.True(Math.Abs(bar.Bounds.Width - 8) <= 0.5, $"{name}: the scroll bar is {bar.Bounds.Width:0.#} DIP wide");
                Assert.True(Math.Abs(content.Bounds.Width - (scroll.Bounds.Width - 8)) <= 0.5,
                    $"{name}: the scroll bar narrows the fields ({content.Bounds.Width:0.#} of {scroll.Bounds.Width:0.#} DIP)");
                scrolledStates++;
            }
            problems.AddRange(ListProblems(window, "SourceList").Concat(ListProblems(window, "SetList")).Select(p => $"{name}: {p}"));
            foreach (var removeName in new[] { "RemoveSourceButton", "RemoveSetButton" })
            {
                var remove = window.LeftPanelSlot.GetVisualDescendants().OfType<Button>().Single(b => b.Name == removeName);
                var removeBottom = remove.TranslatePoint(new Point(0, remove.Bounds.Height), window.LeftPanelSlot)!.Value.Y;
                if (!remove.IsEffectivelyVisible || remove.Bounds.Height < 1 || removeBottom > window.LeftPanelSlot.Bounds.Height + 0.5)
                    problems.Add($"{name}: {removeName} is not fully shown");
            }
            if (variant == "1366x768")
            {
                var setList = window.LeftPanelSlot.GetVisualDescendants().OfType<ListBox>().Single(l => l.Name == "SetList");
                var setScroll = setList.GetVisualDescendants().OfType<ScrollViewer>().First();
                Assert.Equal(ProjectLimits.MaxStripSets + 1, setList.ItemCount);
                if (setScroll.Extent.Height > setScroll.Viewport.Height + 0.5)
                    problems.Add($"{name}: the set list hides rows ({setScroll.Extent.Height:0} of {setScroll.Viewport.Height:0} DIP)");
            }
            if (variant == "1366x768" && name is "straight" or "guide" or "brush" && content.DesiredSize.Height > scroll.Viewport.Height + 0.5)
                problems.Add($"{name}: set inspector scrolls ({content.DesiredSize.Height:0} of {scroll.Viewport.Height:0} DIP)");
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
        // The scroll bar checks above ran: some state scrolls the right panel on the smallest screen.
        if (variant == "1366x768") Assert.True(scrolledStates > 0, "no state scrolled the right panel");
        if (variant == "1366x768")
            Assert.True(window.CanvasArea.Bounds.Width * window.CanvasArea.Bounds.Height
                        >= 0.55 * window.ClientSize.Width * window.ClientSize.Height);
    });

    /// <summary>
    /// Weave section on the smallest screen: a set named with the longest name the editor accepts (no spaces, so it
    /// cannot wrap between words) and the state without a set, where the hint is shown. Nothing is cut; the set
    /// fields below may scroll.
    /// </summary>
    [Theory]
    [InlineData("en")]
    [InlineData("pl")]
    public void Weave_section_fits_the_smallest_screen_with_the_longest_name_and_without_a_set(string language) =>
        WithWindow(language, (window, vm, panels) =>
        {
            vm.ApplyEdit(p =>
            {
                for (var i = 0; i < 2; i++)
                    p = ProjectEdits.AddSource(p, 6000, 4000, new SourceFileRef(Path.Combine(Path.GetTempPath(), $"zr{i}.jpg")), out _);
                // Two sets: the Weave tool needs strips that cross.
                p = ProjectEdits.AddStripSet(p, out _);
                return ProjectEdits.AddStripSet(p, out _);
            });
            var item = panels.Sets.Items.First(i => !i.IsBezierGroup);
            panels.Sets.BeginRename(item);
            // Wide letters in words of ten, as long as the editor allows.
            item.EditText = string.Join(' ', Enumerable.Repeat(new string('W', 10), 6))[..StripSet.MaxNameLength];
            panels.Sets.CommitRename(item);
            Assert.Equal(StripSet.MaxNameLength, vm.Project.GetStripSet(item.Id).Name!.Length);

            var states = new List<(string Name, Action Select)>
            {
                ("named", () => panels.Sets.Select(item.Id)),
                ("no set", () => panels.Sets.SelectedItem = null),
            };
            var problems = new List<string>();
            foreach (var (name, select) in states)
            {
                select();
                window.Tools!.Active = CanvasToolKind.Brush;
                Settle(window);
                Assert.True(panels.Overrides.IsShown);
                Assert.Equal(name == "named", panels.HasBrushSet);
                var section = window.RightPanelSlot.GetVisualDescendants().OfType<StackPanel>().Single(s => s.Name == "BrushSection");
                var hint = section.GetVisualDescendants().OfType<TextBlock>().Single(t => t.Name == "BrushSetHint");
                Assert.Equal(name == "no set", hint.IsEffectivelyVisible);
                var setText = section.GetVisualDescendants().OfType<TextBlock>().Single(t => t.Name == "BrushSetText");
                if (name == "named") Assert.Contains(item.Title, setText.Text);
                output.WriteLine($"{language} {name}: weave section {section.Bounds.Height:0} DIP, set text {setText.Bounds.Width:0}×{setText.Bounds.Height:0} DIP");
                problems.AddRange(Real(LayoutInspector.FindProblems(section, out int inSection)).Select(p => $"{name} (weave): {p}"));
                Assert.True(inSection >= 5, $"{name}: only {inSection} texts inspected in the weave section");
                // The section stays whole inside the right panel; the set fields below it scroll in what is left.
                var scroll = window.RightPanelSlot.GetVisualDescendants().OfType<ScrollViewer>().Single(s => s.Name == "InspectorScroll");
                double sectionBottom = section.TranslatePoint(new Point(0, section.Bounds.Height), window.RightPanelSlot)!.Value.Y;
                if (sectionBottom > window.RightPanelSlot.Bounds.Height + 0.5)
                    problems.Add($"{name}: weave section ends at {sectionBottom:0} of {window.RightPanelSlot.Bounds.Height:0} DIP");
                if (scroll.Viewport.Height < 100)
                    problems.Add($"{name}: only {scroll.Viewport.Height:0} DIP left for the set fields");
                output.WriteLine($"{language} {name}: set fields {scroll.Extent.Height:0} of {scroll.Viewport.Height:0} DIP");
                problems.AddRange(Real(LayoutInspector.FindProblems(window))
                    .Where(p => p.Contains("#BrushSection", StringComparison.Ordinal)).Select(p => $"{name}: {p}"));
            }
            Assert.True(problems.Count == 0, $"{language}:\n" + string.Join("\n", problems));
        });

    /// <summary>
    /// A name as long as the editor allows, without spaces, is shortened in the set list and in the set inspector's
    /// header; pointing at it shows the whole name, in the list together with the set's details as in the row tooltip.
    /// </summary>
    [Theory]
    [InlineData("en")]
    [InlineData("pl")]
    public void Shortened_set_name_shows_the_whole_name_in_a_tooltip(string language) => WithWindow(language, (window, vm, panels) =>
    {
        var set = AddSet(panels);
        var item = panels.Sets.Items.Single(i => i.Id == set.Id);
        string name = new('W', StripSet.MaxNameLength);
        Assert.Equal(60, name.Length);
        panels.Sets.BeginRename(item);
        item.EditText = name;
        panels.Sets.CommitRename(item);
        panels.Sets.Select(item.Id);
        Settle(window);
        Assert.Equal(name, vm.Project.GetStripSet(item.Id).Name);

        var row = window.GetVisualDescendants().OfType<ListBoxItem>().Single(r => r.DataContext == item);
        var listName = row.GetVisualDescendants().OfType<TextBlock>().Single(t => t.Name == "SetNameText");
        var header = window.GetVisualDescendants().OfType<TextBlock>().Single(t => t.Name == "SetInspectorTitle");
        foreach (var text in new[] { listName, header })
        {
            Assert.True(text.TextLayout.TextLines.Any(l => l.HasCollapsed), $"{text.Name}: the name is not shortened");
            if (text == listName)
            {
                Assert.NotEqual("", item.Detail);
                Assert.Equal(item.AccessibleName, ToolTip.GetTip(text));
                Assert.Equal(ToolTip.GetTip(row), ToolTip.GetTip(text));
                Assert.StartsWith(name, item.AccessibleName);
                Assert.EndsWith(item.Detail, item.AccessibleName);
            }
            else Assert.Equal(name, ToolTip.GetTip(text));
            // Pointing at the shortened name reaches its own tooltip, not the row's.
            var centre = text.TranslatePoint(new Point(text.Bounds.Width / 2, text.Bounds.Height / 2), window)!.Value;
            var hit = window.InputHitTest(centre) as Visual;
            var host = hit?.GetSelfAndVisualAncestors().FirstOrDefault(v => v is Control c && ToolTip.GetTip(c) is not null);
            Assert.Same(text, host);
        }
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

    /// <summary>A list of the left panel that scrolls shows its scroll bar without hovering, beside the rows.</summary>
    internal static IEnumerable<string> ListProblems(MainWindow window, string listName)
    {
        var list = window.LeftPanelSlot.GetVisualDescendants().OfType<ListBox>().Single(l => l.Name == listName);
        var scroll = list.GetVisualDescendants().OfType<ScrollViewer>().First();
        if (scroll.Extent.Height <= scroll.Viewport.Height + 0.5) yield break;
        var bar = scroll.GetVisualDescendants().OfType<Avalonia.Controls.Primitives.ScrollBar>()
            .Single(b => b.TemplatedParent == scroll && b.Orientation == Avalonia.Layout.Orientation.Vertical);
        if (!(bar.IsEffectivelyVisible && bar.IsExpanded && bar.Bounds.Width >= 8))
            yield return $"{listName} scrolls without a visible scroll bar";
        var presenter = scroll.GetVisualDescendants().OfType<Avalonia.Controls.Presenters.ScrollContentPresenter>().First();
        double barLeft = bar.TranslatePoint(default, window)!.Value.X;
        double rowsRight = presenter.TranslatePoint(new Point(presenter.Bounds.Width, 0), window)!.Value.X;
        if (barLeft < rowsRight - 0.5) yield return $"{listName}: the scroll bar covers the rows ({barLeft:0.#} < {rowsRight:0.#})";
    }

    /// <summary>Shown texts of the form <c>[Key]</c>: what <see cref="Localizer"/> returns for a key missing in the resources.</summary>
    internal static IEnumerable<string> UnresolvedKeys(Visual root) =>
        root.GetVisualDescendants().OfType<TextBlock>()
            .Where(t => t.IsEffectivelyVisible && t.Text is { } s && s.StartsWith('[') && s.EndsWith(']'))
            .Select(t => t.Text!);

    /// <summary>
    /// Drops reports about the slider track's increase button, arranged up to 1 DIP past the slider by the track's
    /// rounding (its 3 DIP track line ends 1 DIP early).
    /// </summary>
    internal static IEnumerable<string> Real(IEnumerable<string> problems) =>
        problems.Where(p => !(p.Contains("PART_IncreaseButton", StringComparison.Ordinal) && OverflowDip(p) <= 1.0));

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

    private static (SourceId, SourceId) AddTwoSources(ProjectViewModel vm)
    {
        SourceId a = default, b = default;
        vm.ApplyEdit(p =>
        {
            p = ProjectEdits.AddSource(p, 1200, 800, new SourceFileRef(Path.Combine(Path.GetTempPath(), "panel-a.jpg")), out a);
            return ProjectEdits.AddSource(p, 1200, 800, new SourceFileRef(Path.Combine(Path.GetTempPath(), "panel-b.jpg")), out b);
        });
        return (a, b);
    }

    private static StripSetInspectorViewModel AddSet(PanelsViewModel panels)
    {
        panels.Sets.AddCommand.Execute(null);
        return Assert.IsType<StripSetInspectorViewModel>(panels.Content);
    }

    private static void WithPanels(Action<ProjectViewModel, PanelsViewModel> body) => Ui.Run(() =>
    {
        var root = Directory.CreateTempSubdirectory("pw-panels-");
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
        var root = Directory.CreateTempSubdirectory("pw-panels-");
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
        public Task<bool> ConfirmClearUnusedCacheAsync() => Task.FromResult(false);
    }
}
