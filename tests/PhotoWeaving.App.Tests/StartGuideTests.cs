using PhotoWeaving.App.Localization;
using PhotoWeaving.App.ViewModels;
using PhotoWeaving.Core.Files;
using PhotoWeaving.Core.Model;

namespace PhotoWeaving.App.Tests;

/// <summary>Start card, second photo hint, the starting weave after import and files dropped on the window.</summary>
public sealed class StartGuideTests
{
    [Fact]
    public void Dropped_files_are_sorted_into_photos_one_project_and_the_rest()
    {
        var folder = Directory.CreateTempSubdirectory("pw-drop-").FullName;
        try
        {
            var photos = DroppedFiles.Sort(["/a/x.JPG", "/a/y.tiff", "/a/z.webp", "/a/notes.txt", folder, "/a/w.png"]);
            Assert.Equal(["/a/x.JPG", "/a/y.tiff", "/a/z.webp", "/a/w.png"], photos.Images);
            Assert.Null(photos.Project);
            Assert.Equal(["/a/notes.txt", folder], photos.Ignored);

            var project = DroppedFiles.Sort(["/a/x.jpg", "/a/p.PWEAVE", "/a/q.pweave", "/a/r.gif"]);
            Assert.Empty(project.Images);
            Assert.Equal("/a/p.PWEAVE", project.Project);
            Assert.Equal(["/a/x.jpg", "/a/q.pweave", "/a/r.gif"], project.Ignored);
        }
        finally
        {
            Directory.Delete(folder);
        }
    }

    [Fact]
    public void Two_dropped_photos_weave_at_once_in_one_undo_step() => ProjectWorld.Run(async w =>
    {
        using var guide = new StartGuideViewModel(w.Vm);
        Assert.True(guide.ShowsStartCard);
        Assert.False(guide.ShowsSecondPhotoHint);

        await guide.DropAsync([w.WriteImage("a.png", 64, 48, 200, 40, 40), w.WriteImage("b.png", 64, 48, 40, 40, 200)]);

        var p = w.Vm.Project;
        Assert.Equal(2, p.Sources.Count);
        Assert.Equal([p.Sources[0].Id, p.Sources[1].Id], p.StripSets.Select(s => Assert.Single(s.SourceIds)));
        Assert.Equal([0.0, 90.0], p.StripSets.Select(s => s.Geometry.AngleDeg));
        Assert.False(guide.ShowsStartCard);
        Assert.False(guide.ShowsSecondPhotoHint);
        Assert.Equal(1, w.Vm.UndoCount);
        Assert.Empty(w.Dialogs.Messages);

        Assert.True(w.Vm.Undo());
        Assert.Empty(w.Vm.Project.Sources);
        Assert.Empty(w.Vm.Project.StripSets);
        Assert.True(guide.ShowsStartCard);
    });

    [Fact]
    public void One_photo_shows_the_hint_and_the_second_one_starts_the_weave() => ProjectWorld.Run(async w =>
    {
        using var guide = new StartGuideViewModel(w.Vm);
        await w.ImportAsync(w.WriteImage("a.png", 64, 48, 200, 40, 40));
        Assert.Empty(w.Vm.Project.StripSets);
        Assert.False(guide.ShowsStartCard);
        Assert.True(guide.ShowsSecondPhotoHint);

        await w.ImportAsync(w.WriteImage("b.png", 64, 48, 40, 40, 200));
        Assert.Equal(2, w.Vm.Project.StripSets.Count);
        Assert.False(guide.ShowsSecondPhotoHint);
    });

    [Fact]
    public void Sets_without_photos_get_the_imported_ones() => ProjectWorld.Run(async w =>
    {
        using var guide = new StartGuideViewModel(w.Vm);
        w.Vm.ApplyEdit(p => ProjectEdits.AddStripSet(ProjectEdits.AddStripSet(p, out _), out _));
        Assert.All(w.Vm.Project.StripSets, s => Assert.Empty(s.SourceIds));
        Assert.True(guide.ShowsStartCard);
        w.Vm.ApplyEdit(p => ProjectEdits.AddBezierStrip(p, new RelLength(0.01), null, out _));
        Assert.False(guide.ShowsStartCard);
        Assert.True(w.Vm.Undo());

        await w.ImportAsync(w.WriteImage("a.png", 64, 48, 200, 40, 40), w.WriteImage("b.png", 64, 48, 40, 40, 200));

        var p = w.Vm.Project;
        Assert.Equal(2, p.StripSets.Count);
        Assert.Equal([p.Sources[0].Id, p.Sources[1].Id], p.StripSets.Select(s => Assert.Single(s.SourceIds)));
    });

    [Fact]
    public void Dropped_photos_keep_the_source_limit_and_other_files_are_named() => ProjectWorld.Run(async w =>
    {
        using var guide = new StartGuideViewModel(w.Vm);
        var files = Enumerable.Range(1, 5).Select(i => w.WriteImage($"z{i}.png", 32, 32, 90, 90, 90)).Append(w.PathIn("notes.txt"));

        await guide.DropAsync(files.ToList());

        Assert.Equal(4, w.Vm.Project.Sources.Count);
        Assert.Equal(2, w.Dialogs.Messages.Count);
        Assert.Equal(Localizer.Instance["Import_Failed_Title"], w.Dialogs.Messages[0].Title);
        Assert.Equal(Localizer.Instance["Drop_Ignored_Title"], w.Dialogs.Messages[1].Title);
        Assert.Contains("notes.txt", w.Dialogs.Messages[1].Message);

        await guide.DropAsync([w.WriteImage("z6.png", 32, 32, 90, 90, 90)]);
        Assert.Equal((Localizer.Instance["Sources_Title"], Localizer.Instance["Sources_LimitReached"]), w.Dialogs.Messages[2]);
    });

    [Fact]
    public void A_dropped_project_opens_after_the_question_about_unsaved_changes() => ProjectWorld.Run(async w =>
    {
        using var guide = new StartGuideViewModel(w.Vm);
        var file = w.PathIn("saved.pweave");
        w.Dialogs.SavePath = file;
        await w.ImportAsync(w.WriteImage("a.png", 64, 48, 200, 40, 40));
        Assert.True(await w.Vm.SaveAsAsync());
        Assert.True(await w.Vm.NewAsync());
        await w.ImportAsync(w.WriteImage("b.png", 64, 48, 40, 40, 200));

        w.Dialogs.SaveChanges = SaveChangesAnswer.Cancel;
        await guide.DropAsync([file]);
        Assert.Equal(1, w.Dialogs.SaveQuestions);
        Assert.Null(w.Vm.FilePath);

        w.Dialogs.SaveChanges = SaveChangesAnswer.Discard;
        await guide.DropAsync([file]);
        Assert.Equal(Path.GetFullPath(file), w.Vm.FilePath);
        Assert.Single(w.Vm.Project.Sources);
        Assert.True(guide.ShowsSecondPhotoHint);
    });

    [Fact]
    public void A_new_project_has_a_3000_by_2000_canvas_also_after_the_first_photo() => ProjectWorld.Run(async w =>
    {
        using var guide = new StartGuideViewModel(w.Vm);
        Assert.Equal((3000m, 2000m), (guide.CanvasWidthPx, guide.CanvasHeightPx));
        Assert.Equal((3000, 2000), (w.Vm.Project.Canvas.WidthPx, w.Vm.Project.Canvas.HeightPx));

        await w.ImportAsync(w.WriteImage("a.png", 64, 96, 200, 40, 40));
        Assert.Equal((3000, 2000), (w.Vm.Project.Canvas.WidthPx, w.Vm.Project.Canvas.HeightPx));
    });

    [Fact]
    public void Card_sizes_and_the_orientation_swap_set_the_canvas_in_one_undo_step_each() => ProjectWorld.Run(w =>
    {
        using var guide = new StartGuideViewModel(w.Vm);
        int before = w.Vm.UndoCount;

        guide.CanvasWidthPx = 4500m;
        Assert.Equal((4500, 2000), (w.Vm.Project.Canvas.WidthPx, w.Vm.Project.Canvas.HeightPx));
        Assert.Equal(before + 1, w.Vm.UndoCount);

        guide.SwapOrientationCommand.Execute(null);
        Assert.Equal((2000, 4500), (w.Vm.Project.Canvas.WidthPx, w.Vm.Project.Canvas.HeightPx));
        Assert.Equal((2000m, 4500m), (guide.CanvasWidthPx, guide.CanvasHeightPx));
        Assert.Equal(before + 2, w.Vm.UndoCount);

        Assert.True(w.Vm.Undo());
        Assert.Equal((4500m, 2000m), (guide.CanvasWidthPx, guide.CanvasHeightPx));
        Assert.False(guide.HasCanvasError);
        return Task.CompletedTask;
    });

    [Fact]
    public void A_size_over_the_limits_is_rejected_with_the_canvas_settings_message() => ProjectWorld.Run(w =>
    {
        using var guide = new StartGuideViewModel(w.Vm);
        int before = w.Vm.UndoCount;
        var canvas = w.Vm.Project.Canvas;

        guide.CanvasWidthPx = 40000m;
        Assert.Equal(canvas, w.Vm.Project.Canvas);
        Assert.Equal(before, w.Vm.UndoCount);
        Assert.True(guide.HasCanvasError);
        Assert.Equal(CanvasSettingsViewModel.Explain(Canvas.TryCreate(40000, 2000, canvas.Dpi)), guide.CanvasError);
        Assert.Equal(3000m, guide.CanvasWidthPx);

        guide.CanvasHeightPx = 60000m;
        Assert.Equal(CanvasSettingsViewModel.Explain(Canvas.TryCreate(3000, 60000, canvas.Dpi)), guide.CanvasError);
        Assert.Equal(canvas, w.Vm.Project.Canvas);

        guide.CanvasHeightPx = 3000m;
        Assert.False(guide.HasCanvasError);
        Assert.Equal((3000, 3000), (w.Vm.Project.Canvas.WidthPx, w.Vm.Project.Canvas.HeightPx));
        return Task.CompletedTask;
    });

    [Fact]
    public void Curve_tool_hides_the_card_of_an_empty_project_and_another_tool_brings_it_back() => ProjectWorld.Run(w =>
    {
        using var panels = new PanelsViewModel(w.Vm);
        using var tools = new CanvasToolsViewModel(w.Vm, panels);
        using var guide = new StartGuideViewModel(w.Vm, tools: tools);
        var raised = new List<string?>();
        guide.PropertyChanged += (_, e) => raised.Add(e.PropertyName);
        Assert.True(guide.ShowsStartCard);

        panels.Sets.SelectedItem = panels.Sets.BezierItem;
        tools.Active = CanvasToolKind.Curve;
        Assert.Equal(CanvasToolKind.Curve, tools.Active);
        Assert.False(guide.ShowsStartCard);
        Assert.Contains(nameof(StartGuideViewModel.ShowsStartCard), raised);

        raised.Clear();
        tools.Active = CanvasToolKind.Select;
        Assert.True(guide.ShowsStartCard);
        Assert.Contains(nameof(StartGuideViewModel.ShowsStartCard), raised);

        w.Vm.ApplyEdit(p => ProjectEdits.AddBezierStrip(p, new RelLength(0.01), null, out _));
        Assert.False(guide.ShowsStartCard);
        return Task.CompletedTask;
    });

    [Fact]
    public void An_existing_project_file_opens_with_its_own_canvas() => ProjectWorld.Run(async w =>
    {
        using var guide = new StartGuideViewModel(w.Vm);
        var file = w.PathIn("older.pweave");
        ProjectFile.Save(Project.Create(Canvas.TryCreate(1200, 1800, 300).Canvas!), file);

        Assert.True(await w.Vm.OpenAsync(file));
        Assert.Equal((1200, 1800, 300.0), (w.Vm.Project.Canvas.WidthPx, w.Vm.Project.Canvas.HeightPx, w.Vm.Project.Canvas.Dpi));
        Assert.Equal((1200m, 1800m), (guide.CanvasWidthPx, guide.CanvasHeightPx));
        Assert.True(guide.ShowsStartCard);
    });
}
