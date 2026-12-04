using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using PhotoWeaving.App.Localization;
using PhotoWeaving.App.ViewModels;
using PhotoWeaving.App.Views;
using PhotoWeaving.Core.Files;
using PhotoWeaving.Core.Model;
using ModelCanvas = PhotoWeaving.Core.Model.Canvas;

namespace PhotoWeaving.App.Tests;

/// <summary>
/// Text typed into a number or colour field is one edit, applied on Enter or focus loss, without
/// an error message while typing; Esc restores the value. Keys go through the headless keyboard, one character at a time.
/// </summary>
public sealed class EntryCommitTests
{
    [Fact]
    public void Typing_45_into_rotation_is_one_undo_step_and_ctrl_z_restores_the_previous_value() => WithWindow((window, vm, panels, id) =>
    {
        Select(panels, vm, id);
        var box = FieldText(window, "SourceInspector_Rotation");
        int before = vm.UndoCount;
        int changes = 0;
        vm.ProjectChanged += (_, _) => changes++;

        Type(window, box, "45");
        Assert.Equal(0, vm.Project.Sources[0].Transform.RotationDeg);
        Assert.False(panels.Editor.HasError);
        Press(window, Key.Enter);

        Assert.Equal(45, vm.Project.Sources[0].Transform.RotationDeg);
        Assert.Equal(before + 1, vm.UndoCount);
        Assert.Equal(1, changes);

        Press(window, Key.Z, RawInputModifiers.Control);
        Assert.Equal(0, vm.Project.Sources[0].Transform.RotationDeg);
        Assert.Equal(before, vm.UndoCount);
    });

    [Fact]
    public void Typing_6000_into_canvas_width_is_one_canvas_change_committed_on_focus_loss() => WithWindow((window, vm, panels, _) =>
    {
        var box = FieldText(window, null, "CanvasWidthBox");
        int before = vm.UndoCount;
        var canvases = new List<ModelCanvas>();
        vm.ProjectChanged += (_, e) =>
        {
            if (canvases.Count == 0 || canvases[^1] != e.Project.Canvas) canvases.Add(e.Project.Canvas);
        };

        Type(window, box, "6000");
        Assert.Empty(canvases);
        Assert.False(panels.Editor.HasError);
        Press(window, Key.Tab);

        Assert.Equal(6000, vm.Project.Canvas.WidthPx);
        Assert.Single(canvases);
        Assert.Equal(before + 1, vm.UndoCount);
        Assert.True(vm.Undo());
        Assert.Equal(400, vm.Project.Canvas.WidthPx);
    });

    [Fact]
    public void Escape_restores_the_field_and_leaves_the_project_unchanged() => WithWindow((window, vm, panels, id) =>
    {
        var source = Select(panels, vm, id);
        source.Rotation.FieldValue = 12m;
        var box = FieldText(window, "SourceInspector_Rotation");
        int before = vm.UndoCount;

        Type(window, box, "77");
        Press(window, Key.Escape);
        PanelsTests.Settle(window);
        Assert.Equal("12", box.Text);
        Press(window, Key.Tab);

        Assert.Equal(12, vm.Project.Sources[0].Transform.RotationDeg);
        Assert.Equal(before, vm.UndoCount);
        Assert.False(panels.Editor.HasError);
    });

    [Fact]
    public void Scale_shows_no_error_while_typing_and_rejects_zero_only_on_commit() => WithWindow((window, vm, panels, id) =>
    {
        Select(panels, vm, id);
        var box = FieldText(window, "SourceInspector_Scale");
        int before = vm.UndoCount;

        // The field accepts comma and dot and shows numbers with the separator of the interface language.
        var half = 0.5.ToString(Localizer.Instance.Culture);
        Type(window, box, half);
        Assert.False(panels.Editor.HasError);
        Press(window, Key.Enter);
        Assert.False(panels.Editor.HasError);
        Assert.Equal(0.5, SourceTransformMath.MagnificationPercent(vm.Project.Canvas, vm.Project.Sources[0]), 6);
        Assert.Equal(before + 1, vm.UndoCount);

        Type(window, box, "0");
        Assert.False(panels.Editor.HasError);
        Press(window, Key.Enter);
        Assert.True(panels.Editor.HasError);
        Assert.Equal(before + 1, vm.UndoCount);
        PanelsTests.Settle(window);
        Assert.Equal(half, box.Text);
    });

    [Fact]
    public void Colour_typed_as_hex_is_one_step_without_an_error_while_typing() => WithWindow((window, vm, panels, _) =>
    {
        var box = window.RightPanelSlot.GetVisualDescendants().OfType<TextBox>().Single(t => t.Name == "BackgroundHexBox");
        int before = vm.UndoCount;

        Type(window, box, "#102030");
        Assert.False(panels.Editor.HasError);
        Assert.NotEqual(new ColorRgb8(0x10, 0x20, 0x30), vm.Project.Background.Color);
        Press(window, Key.Enter);

        Assert.Equal(new ColorRgb8(0x10, 0x20, 0x30), vm.Project.Background.Color);
        Assert.Equal(before + 1, vm.UndoCount);

        Type(window, box, "#12");
        Assert.False(panels.Editor.HasError);
        Press(window, Key.Enter);
        Assert.True(panels.Editor.HasError);
        PanelsTests.Settle(window);
        Assert.Equal("#102030", box.Text);
        Assert.Equal(before + 1, vm.UndoCount);
    });

    [Fact]
    public void Preset_colour_is_one_undoable_step_and_updates_the_hex_field() => WithWindow((window, vm, panels, _) =>
    {
        var picker = window.RightPanelSlot.GetVisualDescendants().OfType<Views.Inspector.ColorSwatchPicker>()
            .Single(p => p.Name == "BackgroundSwatch");
        var box = window.RightPanelSlot.GetVisualDescendants().OfType<TextBox>().Single(t => t.Name == "BackgroundHexBox");
        var original = vm.Project.Background.Color;
        int before = vm.UndoCount;
        Assert.Contains("#1A1A1A", Views.Inspector.ColorSwatchPicker.Presets);

        picker.Pick("#1A1A1A");
        PanelsTests.Settle(window);
        Assert.Equal(new ColorRgb8(0x1A, 0x1A, 0x1A), vm.Project.Background.Color);
        Assert.Equal(before + 1, vm.UndoCount);
        Assert.Equal("#1A1A1A", box.Text);
        Assert.False(panels.Editor.HasError);

        picker.Pick("#1A1A1A");
        Assert.Equal(before + 1, vm.UndoCount);

        Assert.True(vm.Undo());
        PanelsTests.Settle(window);
        Assert.Equal(original, vm.Project.Background.Color);
        Assert.Equal(BackgroundEditorViewModel.Format(original), picker.ColorHex);
        Assert.True(vm.Redo());
        PanelsTests.Settle(window);
        Assert.Equal("#1A1A1A", picker.ColorHex);
    });

    // ---- A typed entry reaches the current project before window commands ----

    [Fact]
    public void Ctrl_s_saves_the_typed_entry_and_closing_the_clean_window_asks_nothing() => WithProjectWindow(async (window, w) =>
    {
        var path = w.Vm.FilePath!;
        var box = FieldText(window, "SourceInspector_Rotation");

        Type(window, box, "45");
        Press(window, Key.S, RawInputModifiers.Control);
        await UiAsync.Until(() => !w.Vm.SaveCommand.IsRunning, "project saved");
        Assert.False(w.Vm.IsDirty);

        Assert.Equal(45, w.Vm.Project.Sources[0].Transform.RotationDeg);
        Assert.Equal(45, ProjectFile.Load(path).Project.Sources[0].Transform.RotationDeg);
        Assert.Equal("45", box.Text);

        await w.CloseAsync();
        Assert.Equal(0, w.Dialogs.SaveQuestions);
        Assert.False(w.Vm.IsDirty);
        Assert.Equal(45, ProjectFile.Load(path).Project.Sources[0].Transform.RotationDeg);
    });

    [Fact]
    public void Closing_a_clean_window_with_a_typed_entry_asks_about_saving() => WithProjectWindow(async (window, w) =>
    {
        var box = FieldText(window, "SourceInspector_Rotation");
        Type(window, box, "45");
        w.Dialogs.SaveChanges = SaveChangesAnswer.Cancel;

        window.Close();
        await UiAsync.Until(() => w.Dialogs.SaveQuestions == 1, "question about unsaved changes");
        Dispatcher.UIThread.RunJobs();

        Assert.False(w.Closed);
        Assert.True(w.Vm.IsDirty);
        Assert.Equal(45, w.Vm.Project.Sources[0].Transform.RotationDeg);
    });

    [Fact]
    public void Ctrl_o_commits_the_entry_to_the_old_project_and_opens_the_other_one_unchanged() => WithProjectWindow(async (window, w) =>
    {
        // The other file holds the same source Id with 0°.
        var other = Path.Combine(w.Root, "fix4-other.pweave");
        w.Dialogs.SavePath = other;
        Assert.True(await w.Vm.SaveAsAsync());
        int undoBefore = w.Vm.UndoCount;
        var box = FieldText(window, "SourceInspector_Rotation");

        Type(window, box, "45");
        w.Dialogs.OpenPath = other;
        w.Dialogs.SaveChanges = SaveChangesAnswer.Discard;
        Press(window, Key.O, RawInputModifiers.Control);
        await UiAsync.Until(() => !w.Vm.OpenCommand.IsRunning, "project opened");
        PanelsTests.Settle(window);
        Press(window, Key.Tab);
        PanelsTests.Settle(window);

        Assert.Equal(1, w.Dialogs.SaveQuestions);
        Assert.True(undoBefore > 0);
        Assert.Equal(0, w.Vm.UndoCount);
        Assert.False(w.Vm.CanUndo);
        Assert.False(w.Vm.IsDirty);
        Assert.Equal(0, w.Vm.Project.Sources[0].Transform.RotationDeg);
        Assert.Equal(ProjectFile.Load(other).Project, w.Vm.Project);
    });

    [Fact]
    public void Opening_a_project_outside_window_commands_never_writes_the_entry_into_it() => WithProjectWindow(async (window, w) =>
    {
        var other = Path.Combine(w.Root, "fix4-other.pweave");
        w.Dialogs.SavePath = other;
        Assert.True(await w.Vm.SaveAsAsync());
        var box = FieldText(window, "SourceInspector_Rotation");

        Type(window, box, "45");
        Assert.True(await w.Vm.OpenAsync(other));
        PanelsTests.Settle(window);
        Press(window, Key.Tab);
        PanelsTests.Settle(window);

        Assert.False(w.Vm.CanUndo);
        Assert.False(w.Vm.IsDirty);
        Assert.Equal(ProjectFile.Load(other).Project, w.Vm.Project);
    });

    [Fact]
    public void Detaching_a_field_with_a_typed_entry_writes_nothing() => WithProjectWindow((window, w) =>
    {
        var box = FieldText(window, "SourceInspector_Rotation");
        int before = w.Vm.UndoCount;

        Type(window, box, "45");
        window.RightPanelSlot.Content = null;
        PanelsTests.Settle(window);
        Press(window, Key.Tab);

        Assert.Equal(0, w.Vm.Project.Sources[0].Transform.RotationDeg);
        Assert.Equal(before, w.Vm.UndoCount);
        Assert.False(w.Vm.IsDirty);
        return Task.CompletedTask;
    });

    [Fact]
    public void Changing_the_selected_source_commits_the_entry_to_the_previous_source() => WithProjectWindow((window, w) =>
    {
        w.Vm.ApplyEdit(p => ProjectEdits.AddSource(p, 400, 300, new SourceFileRef(Path.Combine(w.Root, "fix4-b.jpg")), out _));
        PanelsTests.Settle(window);
        var (a, b) = (w.Vm.Project.Sources[0].Id, w.Vm.Project.Sources[1].Id);
        Select(window.Panels!, w.Vm, a);
        var box = FieldText(window, "SourceInspector_Rotation");
        int before = w.Vm.UndoCount;

        Type(window, box, "45");
        Select(window.Panels!, w.Vm, b);
        PanelsTests.Settle(window);
        Press(window, Key.Tab);
        PanelsTests.Settle(window);

        Assert.Equal(45, w.Vm.Project.Sources.Single(s => s.Id == a).Transform.RotationDeg);
        Assert.Equal(0, w.Vm.Project.Sources.Single(s => s.Id == b).Transform.RotationDeg);
        Assert.Equal(before + 1, w.Vm.UndoCount);
        Assert.Equal("0", FieldText(window, "SourceInspector_Rotation").Text);
        return Task.CompletedTask;
    });

    [Fact]
    public void Ctrl_z_after_typing_commits_the_entry_then_undoes_it() => WithProjectWindow((window, w) =>
    {
        var box = FieldText(window, "SourceInspector_Rotation");
        int before = w.Vm.UndoCount;

        Type(window, box, "45");
        Press(window, Key.Z, RawInputModifiers.Control);
        PanelsTests.Settle(window);

        Assert.Equal(0, w.Vm.Project.Sources[0].Transform.RotationDeg);
        Assert.Equal(before, w.Vm.UndoCount);
        Assert.True(w.Vm.CanRedo);
        Assert.Equal("0", box.Text);

        Press(window, Key.Y, RawInputModifiers.Control);
        Assert.Equal(45, w.Vm.Project.Sources[0].Transform.RotationDeg);
        return Task.CompletedTask;
    });

    /// <summary>A value pushed by undo does not hide a retyped entry equal to the text the field showed before.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Retyping_the_undone_value_commits_it_again(bool enterFirst) => WithProjectWindow((window, w) =>
    {
        var box = FieldText(window, "SourceInspector_Rotation");
        int before = w.Vm.UndoCount;

        Type(window, box, "45");
        if (enterFirst) Press(window, Key.Enter);
        Press(window, Key.Z, RawInputModifiers.Control);
        PanelsTests.Settle(window);
        Assert.Equal(0, w.Vm.Project.Sources[0].Transform.RotationDeg);
        Assert.Equal("0", box.Text);

        Type(window, box, "45");
        Press(window, Key.Enter);
        PanelsTests.Settle(window);

        Assert.Equal(45, w.Vm.Project.Sources[0].Transform.RotationDeg);
        Assert.Equal(before + 1, w.Vm.UndoCount);
        Assert.Equal("45", box.Text);
        return Task.CompletedTask;
    });

    /// <summary>Focus moving through a field without typing writes nothing, also after undo changed the shown value.</summary>
    [Fact]
    public void Focus_loss_without_typing_after_undo_writes_nothing() => WithProjectWindow((window, w) =>
    {
        var box = FieldText(window, "SourceInspector_Rotation");
        Type(window, box, "45");
        Press(window, Key.Enter);
        Press(window, Key.Z, RawInputModifiers.Control);
        PanelsTests.Settle(window);
        int afterUndo = w.Vm.UndoCount;

        window.PreviewCanvas.Focus();
        PanelsTests.Settle(window);

        Assert.Equal(0, w.Vm.Project.Sources[0].Transform.RotationDeg);
        Assert.Equal(afterUndo, w.Vm.UndoCount);
        Assert.True(w.Vm.CanRedo);
        return Task.CompletedTask;
    });

    /// <summary>Scripted dialogs and window state for the window-command cases.</summary>
    private sealed class CommandWorld(MainWindow window, ProjectViewModel vm, ScriptedDialogs dialogs, string root)
    {
        public ProjectViewModel Vm { get; } = vm;
        public ScriptedDialogs Dialogs { get; } = dialogs;
        public string Root { get; } = root;
        public bool Closed { get; set; }

        public async Task CloseAsync()
        {
            window.Close();
            await UiAsync.Until(() => Closed, "window closed");
        }
    }

    /// <summary>1366×768 window with scripted dialogs and a saved (clean) project: canvas 400×300 px, one selected 400×300 source (file absent).</summary>
    private static void WithProjectWindow(Func<MainWindow, CommandWorld, Task> body) => UiAsync.Run(async () =>
    {
        var root = Directory.CreateTempSubdirectory("pw-fix4-");
        var dialogs = new ScriptedDialogs();
        var vm = new ProjectViewModel(AppSettings.Defaults(root.FullName), dialogs);
        var window = new MainWindow { Width = 1366, Height = 768 - 40 - 23 };
        var w = new CommandWorld(window, vm, dialogs, root.FullName);
        window.Closed += (_, _) => w.Closed = true;
        window.AttachProject(vm);
        window.PreviewCanvas.Scene = null;
        window.Show();
        vm.ApplyEdit(p => ProjectEdits.AddSource(ProjectEdits.SetCanvas(p, ModelCanvas.TryCreate(400, 300).Canvas!),
            400, 300, new SourceFileRef(Path.Combine(root.FullName, "fix4-source.jpg")), out _));
        dialogs.SavePath = Path.Combine(root.FullName, "fix4-base.pweave");
        Assert.True(await vm.SaveAsAsync());
        Assert.False(vm.IsDirty);
        PanelsTests.Settle(window);
        Select(window.Panels!, vm, vm.Project.Sources[0].Id);
        try
        {
            await body(window, w);
        }
        finally
        {
            if (!w.Closed)
            {
                dialogs.SaveChanges = SaveChangesAnswer.Discard;
                window.Close();
                await UiAsync.Until(() => w.Closed, "window closed");
            }
            PanelsTests.Dispose(vm);
            Localizer.Instance.SetCulture(Localizer.English);
            root.Delete(recursive: true);
        }
    });

    // ---- helpers ----

    /// <summary>Inner text box of a number field: by the label key of a panel field or by the control name.</summary>
    private static TextBox FieldText(MainWindow window, string? labelKey, string? name = null)
    {
        PanelsTests.Settle(window);
        var field = window.RightPanelSlot.GetVisualDescendants().OfType<NumericUpDown>()
            .Single(n => name is not null
                ? n.Name == name
                : n.DataContext is NumberFieldViewModel { Label: var l } && l == Localizer.Instance[labelKey!]);
        return field.GetVisualDescendants().OfType<TextBox>().Single();
    }

    /// <summary>Focuses <paramref name="box"/>, selects its text with Ctrl+A and types <paramref name="text"/> key by key.</summary>
    private static void Type(MainWindow window, TextBox box, string text)
    {
        box.Focus();
        Dispatcher.UIThread.RunJobs();
        Press(window, Key.A, RawInputModifiers.Control);
        foreach (var c in text)
        {
            window.KeyTextInput(c.ToString());
            Dispatcher.UIThread.RunJobs();
        }
    }

    private static void Press(MainWindow window, Key key, RawInputModifiers modifiers = RawInputModifiers.None)
    {
        window.KeyPress(key, modifiers, PhysicalKey.None, null);
        window.KeyRelease(key, modifiers, PhysicalKey.None, null);
        Dispatcher.UIThread.RunJobs();
    }

    private static SourceInspectorViewModel Select(PanelsViewModel panels, ProjectViewModel vm, SourceId id)
    {
        vm.Sources.SelectedItem = vm.Sources.Find(id);
        Dispatcher.UIThread.RunJobs();
        return Assert.IsType<SourceInspectorViewModel>(panels.Content);
    }

    /// <summary>1366×768 window, canvas 400×300 px with one 400×300 source (file absent: no preview raster).</summary>
    private static void WithWindow(Action<MainWindow, ProjectViewModel, PanelsViewModel, SourceId> body) => Ui.Run(() =>
    {
        var root = Directory.CreateTempSubdirectory("pw-fix2-");
        var vm = new ProjectViewModel(AppSettings.Defaults(root.FullName), new PanelsTests.NoDialogs());
        var window = new MainWindow { Width = 1366, Height = 768 - 40 - 23 };
        window.AttachProject(vm);
        window.PreviewCanvas.Scene = null;
        window.Show();
        SourceId id = default;
        vm.ApplyEdit(p => ProjectEdits.AddSource(ProjectEdits.SetCanvas(p, ModelCanvas.TryCreate(400, 300).Canvas!),
            400, 300, new SourceFileRef(Path.Combine(root.FullName, "fix2-source.jpg")), out id));
        PanelsTests.Settle(window);
        try
        {
            body(window, vm, window.Panels!, id);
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
