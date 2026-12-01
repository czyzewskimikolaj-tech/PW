using System.Globalization;
using PhotoWeaving.App.Localization;
using PhotoWeaving.App.ViewModels;
using PhotoWeaving.Core.Model;

namespace PhotoWeaving.App.Tests;

/// <summary>Import, limit, missing and changed sources through <see cref="SourcesViewModel"/>.</summary>
public sealed class SourcesViewModelTests
{
    [Theory]
    [InlineData("photo.png")]
    [InlineData("photo.jpg")]
    public void Import_gives_a_proxy_and_ready_state_and_never_touches_the_file(string name) => ProjectWorld.Run(async w =>
    {
        var source = w.WriteImage(name, 2400, 1600, 200, 120, 40); // 3.84 Mpx
        var hash = ProjectWorld.Sha256(source);
        var written = File.GetLastWriteTimeUtc(source);
        var proxiesChanged = 0;
        w.Sources.ProxiesChanged += (_, _) => proxiesChanged++;
        void AssertUntouched(string step)
        {
            Assert.True(hash == ProjectWorld.Sha256(source), $"Source content changed after {step}");
            Assert.True(written == File.GetLastWriteTimeUtc(source), $"Source write time changed after {step}");
        }

        await w.ImportAsync(source);
        await w.UntilReady(1);
        AssertUntouched("import");

        var model = Assert.Single(w.Vm.Project.Sources);
        Assert.Equal((2400, 1600), (model.WidthPx, model.HeightPx));
        Assert.Equal((ProjectViewModel.DefaultCanvasWidthPx, ProjectViewModel.DefaultCanvasHeightPx), (w.Vm.Project.Canvas.WidthPx, w.Vm.Project.Canvas.HeightPx));
        Assert.Equal(hash, model.File.Fingerprint!.Sha256);
        var proxy = w.Sources.GetProxy(model.Id);
        Assert.NotNull(proxy);
        Assert.Equal((2400, 1600), (proxy.SourceWidthPx, proxy.SourceHeightPx));
        Assert.True(ProxyHas(proxy, 200, 120, 40), "Proxy pixels do not match the source colour");
        Assert.True(proxiesChanged > 0, "ProxiesChanged was not raised");
        Assert.Empty(w.Dialogs.Messages);

        w.Dialogs.SavePath = w.PathIn("project.pweave");
        Assert.True(await w.Vm.SaveAsAsync());
        AssertUntouched("save");

        w.Vm.ApplyEdit(p => ProjectEdits.AddStripSet(p, out _));
        w.Clock.Advance(TimeSpan.FromSeconds(61));
        Assert.Equal(Core.Files.AutosaveOutcome.Written, w.Vm.AutosaveTick());
        AssertUntouched("autosave");

        w.Dialogs.SaveChanges = SaveChangesAnswer.Discard;
        Assert.True(await w.Vm.ConfirmCloseAsync());
        await w.Vm.DisposeAsync();
        AssertUntouched("close");
    });

    [Fact]
    public void Importing_several_files_is_one_undo_step_that_keeps_the_default_canvas() => ProjectWorld.Run(async w =>
    {
        var first = w.WriteImage("a.png", 320, 200, 255, 0, 0);
        var second = w.WriteImage("b.png", 200, 300, 0, 0, 255);
        var undoBefore = w.Vm.UndoCount;

        await w.ImportAsync(first, second);
        await w.UntilReady(2);

        Assert.Equal(undoBefore + 1, w.Vm.UndoCount);
        Assert.Equal((ProjectViewModel.DefaultCanvasWidthPx, ProjectViewModel.DefaultCanvasHeightPx), (w.Vm.Project.Canvas.WidthPx, w.Vm.Project.Canvas.HeightPx));
        Assert.Equal(new[] { first, second }, w.Vm.Project.Sources.Select(s => s.File.Path));
        Assert.Equal(new[] { 1, 2 }, w.Sources.Items.Select(i => i.Number));

        Assert.True(w.Vm.Undo());
        Assert.Empty(w.Vm.Project.Sources);
        Assert.Empty(w.Sources.Items);
        Assert.Equal((ProjectViewModel.DefaultCanvasWidthPx, ProjectViewModel.DefaultCanvasHeightPx),
            (w.Vm.Project.Canvas.WidthPx, w.Vm.Project.Canvas.HeightPx));
        Assert.False(w.Vm.CanUndo);

        Assert.True(w.Vm.Redo());
        Assert.Equal(2, w.Vm.Project.Sources.Count);
        Assert.Equal((ProjectViewModel.DefaultCanvasWidthPx, ProjectViewModel.DefaultCanvasHeightPx), (w.Vm.Project.Canvas.WidthPx, w.Vm.Project.Canvas.HeightPx));
        await w.UntilReady(2);
        Assert.All(w.Vm.Project.Sources, s => Assert.NotNull(w.Sources.GetProxy(s.Id)));
    });

    [Fact]
    public void Importing_the_first_source_keeps_a_canvas_set_by_the_user() => ProjectWorld.Run(async w =>
    {
        var canvas = Canvas.TryCreate(1200, 1500, 150).Canvas!;
        Assert.True(w.Vm.ApplyEdit(ProjectEdits.SetCanvas(w.Vm.Project, canvas)));

        await w.ImportAsync(w.WriteImage("a.png", 320, 200, 255, 0, 0));
        await w.UntilReady(1);

        Assert.Single(w.Vm.Project.Sources);
        Assert.Equal(canvas, w.Vm.Project.Canvas);
    });

    [Theory]
    [InlineData("en")]
    [InlineData("pl")]
    public void A_fifth_source_is_rejected_with_a_message_from_resources(string language) => ProjectWorld.Run(async w =>
    {
        Localizer.Instance.SetCulture(CultureInfo.GetCultureInfo(language));
        var files = Enumerable.Range(1, 5).Select(i => w.WriteImage($"s{i}.png", 64, 48, (byte)(i * 40), 80, 80)).ToArray();

        await w.ImportAsync(files[..3]);
        Assert.True(w.Sources.CanImport);
        Assert.Equal("", w.Sources.LimitText);

        await w.ImportAsync(files[3..]);
        Assert.Equal(SourcesViewModel.MaxSources, w.Vm.Project.Sources.Count);
        Assert.DoesNotContain(w.Vm.Project.Sources, s => s.File.Path == files[4]);
        var skipped = Assert.Single(w.Dialogs.Messages);
        Assert.Equal(Localizer.Instance["Import_Failed_Title"], skipped.Title);
        Assert.Equal(string.Format(CultureInfo.CurrentCulture, Localizer.Instance["Sources_LimitSkipped"], SourcesViewModel.MaxSources, 1),
            skipped.Message);
        Assert.False(w.Sources.CanImport);
        Assert.False(w.Sources.ImportCommand.CanExecute(null));
        Assert.Equal(Localizer.Instance["Sources_LimitReached"], w.Sources.LimitText);
        Assert.False(w.Sources.LimitText.StartsWith('['));

        var pickerCalls = w.Dialogs.SourcePickerCalls;
        await w.ImportAsync(files[4]);
        Assert.Equal(pickerCalls, w.Dialogs.SourcePickerCalls);
        Assert.Equal(Localizer.Instance["Sources_LimitReached"], w.Dialogs.Messages[^1].Message);
        Assert.Equal(SourcesViewModel.MaxSources, w.Vm.Project.Sources.Count);
        await w.UntilReady(SourcesViewModel.MaxSources);
    });

    [Fact]
    public void A_moved_file_is_missing_and_relinking_makes_it_ready() => ProjectWorld.Run(async w =>
    {
        var source = w.WriteImage(Path.Combine("in", "photo.png"), 320, 200, 10, 200, 10);
        await w.ImportAsync(source);
        await w.UntilReady(1);
        var project = w.PathIn("project.pweave");
        w.Dialogs.SavePath = project;
        Assert.True(await w.Vm.SaveAsAsync());
        Assert.True(await w.Vm.NewAsync());

        var moved = w.PathIn("elsewhere", "photo.png");
        Directory.CreateDirectory(Path.GetDirectoryName(moved)!);
        File.Move(source, moved);
        Assert.True(await w.Vm.OpenAsync(project));
        var item = Assert.Single(w.Sources.Items);
        await UiAsync.Until(() => item.State == SourceItemState.Missing, "missing state");
        Assert.True(item.IsMissing);
        Assert.True(item.RelinkCommand.CanExecute(null));
        Assert.Null(w.Sources.GetProxy(item.Id));
        Assert.Equal(Localizer.Instance["Source_State_Missing"], item.StateText);

        var hash = ProjectWorld.Sha256(moved);
        var mtime = File.GetLastWriteTimeUtc(moved);
        var undoBefore = w.Vm.UndoCount;
        w.Dialogs.RelinkTarget = moved;
        await w.Sources.RelinkAsync(item);
        await w.UntilReady(1);
        Assert.Equal(moved, w.Vm.Project.Sources[0].File.Path);
        Assert.Equal(hash, w.Vm.Project.Sources[0].File.Fingerprint!.Sha256);
        Assert.Equal(SourceWarning.None, item.Warning);
        Assert.NotNull(w.Sources.GetProxy(item.Id));
        Assert.True(w.Vm.IsDirty);
        Assert.Empty(w.Dialogs.Messages);
        Assert.Equal(undoBefore + 1, w.Vm.UndoCount);

        // Undo returns to the old (missing) path; the relinked file is never written.
        Assert.True(w.Vm.Undo());
        Assert.Equal(source, w.Vm.Project.Sources[0].File.Path);
        await UiAsync.Until(() => item.State == SourceItemState.Missing, "missing state after undo");
        Assert.Null(w.Sources.GetProxy(item.Id));
        Assert.Equal(hash, ProjectWorld.Sha256(moved));
        Assert.Equal(mtime, File.GetLastWriteTimeUtc(moved));
    });

    [Fact]
    public void A_changed_file_shows_a_warning_and_its_proxy_is_rebuilt() => ProjectWorld.Run(async w =>
    {
        var source = w.WriteImage("photo.png", 320, 200, 255, 0, 0);
        await w.ImportAsync(source);
        await w.UntilReady(1);
        var project = w.PathIn("project.pweave");
        w.Dialogs.SavePath = project;
        Assert.True(await w.Vm.SaveAsAsync());
        var savedFingerprint = w.Vm.Project.Sources[0].File.Fingerprint;
        Assert.True(await w.Vm.NewAsync());

        w.WriteImage("photo.png", 320, 200, 0, 0, 255);
        Assert.True(await w.Vm.OpenAsync(project));
        var item = Assert.Single(w.Sources.Items);
        await w.UntilReady(1);
        Assert.Equal(SourceWarning.ChangedSinceSave, item.Warning);
        Assert.Equal(Localizer.Instance["Source_Warning_Changed"], item.WarningText);
        Assert.True(ProxyHas(w.Sources.GetProxy(item.Id)!, 0, 0, 255), "Proxy was not rebuilt from the changed file");
        Assert.Equal(savedFingerprint, w.Vm.Project.Sources[0].File.Fingerprint);

        var undoBefore = w.Vm.UndoCount;
        Assert.True(item.AcknowledgeWarningCommand.CanExecute(null));
        item.AcknowledgeWarningCommand.Execute(null);
        Assert.Equal(SourceWarning.None, item.Warning);
        Assert.Equal(undoBefore + 1, w.Vm.UndoCount);
        Assert.Equal(ProjectWorld.Sha256(source), w.Vm.Project.Sources[0].File.Fingerprint!.Sha256);
        Assert.True(w.Vm.IsDirty);
    });

    [Fact]
    public void An_import_is_dropped_when_a_new_project_is_created_while_hashing() => ProjectWorld.Run(async w =>
    {
        var file = w.WriteImage("in/photo.png", 64, 48, 1, 2, 3);
        using var gate = new HashGate(w.Sources, _ => true);
        w.Dialogs.SourceFiles = [file];

        var import = w.Sources.ImportAsync();
        await gate.Entered;
        Assert.True(await w.Vm.NewAsync());
        gate.Release();
        await import;

        Assert.Empty(w.Vm.Project.Sources);
        Assert.Empty(w.Sources.Items);
        Assert.False(w.Vm.CanUndo);
        Assert.Empty(w.Dialogs.Messages);
    });

    [Fact]
    public void A_relink_is_dropped_when_a_new_project_with_the_same_source_id_replaces_it_while_hashing() => ProjectWorld.Run(async w =>
    {
        var source = w.WriteImage("in/photo.png", 64, 48, 10, 200, 10);
        await w.ImportAsync(source);
        await w.UntilReady(1);
        var project = w.PathIn("project.pweave");
        w.Dialogs.SavePath = project;
        Assert.True(await w.Vm.SaveAsAsync());
        var moved = w.PathIn("elsewhere", "photo.png");
        Directory.CreateDirectory(Path.GetDirectoryName(moved)!);
        File.Move(source, moved);
        Assert.True(await w.Vm.OpenAsync(project));
        var item = Assert.Single(w.Sources.Items);
        await UiAsync.Until(() => item.State == SourceItemState.Missing, "missing state");

        using var gate = new HashGate(w.Sources, path => path == moved);
        w.Dialogs.RelinkTarget = moved;
        var relink = w.Sources.RelinkAsync(item);
        await gate.Entered;
        Assert.True(await w.Vm.NewAsync());
        var other = w.WriteImage("other.png", 64, 48, 200, 10, 10);
        await w.ImportAsync(other);
        await w.UntilReady(1);
        var undoCount = w.Vm.UndoCount;
        gate.Release();
        await relink;

        var only = Assert.Single(w.Vm.Project.Sources);
        Assert.Equal(item.Id, only.Id); // same id in the new project: only the project check keeps the relink out
        Assert.Equal(other, only.File.Path);
        Assert.Equal(undoCount, w.Vm.UndoCount);
        Assert.Empty(w.Dialogs.Messages);
    });

    [Fact]
    public void Each_ready_source_gets_a_thumbnail_of_its_proxy_and_none_before() => ProjectWorld.Run(async w =>
    {
        var wide = w.WriteImage("wide.png", 320, 200, 200, 40, 40);
        var tall = w.WriteImage("tall.png", 200, 300, 40, 40, 200);
        await w.ImportAsync(wide, tall);
        Assert.All(w.Sources.Items.Where(i => w.Sources.GetProxy(i.Id) is null), i => Assert.Null(i.Thumbnail));
        await w.UntilReady(2);
        // A fresh snapshot of the same proxy keeps the thumbnail; a different proxy replaces and releases it.
        var item = w.Sources.Items[0];
        var proxy = w.Sources.GetProxy(item.Id)!;
        var first = item.Thumbnail!;
        item.ShowThumbnailOf(proxy);
        Assert.Same(first, item.Thumbnail);
        Assert.False(first.IsDisposed);
        item.ShowThumbnailOf(w.Sources.GetProxy(w.Sources.Items[1].Id));
        Assert.NotSame(first, item.Thumbnail);
        Assert.True(first.IsDisposed);
        item.ShowThumbnailOf(proxy);

        var (a, b) = (w.Sources.Items[0].Thumbnail!, w.Sources.Items[1].Thumbnail!);
        Assert.Equal((32, 20), (a.Width, a.Height));
        Assert.Equal((21, 32), (b.Width, b.Height));
        Assert.True(ThumbnailHas(a, 200, 40, 40), "Thumbnail of wide.png is not red");
        Assert.True(ThumbnailHas(b, 40, 40, 200), "Thumbnail of tall.png is not blue");

    });

    [Fact]
    public void Removing_a_source_releases_its_thumbnail_and_undo_redo_leaves_no_live_thumbnail_behind() => ProjectWorld.Run(async w =>
    {
        var seen = new List<SourceThumbnail>();
        void AssertOnlyShownAreLive(string step)
        {
            var shown = w.Sources.Items.Select(i => i.Thumbnail).OfType<SourceThumbnail>().ToList();
            seen.AddRange(shown.Except(seen));
            Assert.All(seen, t => Assert.True(shown.Contains(t) != t.IsDisposed,
                $"{step}: a thumbnail is live without its row, or shown but disposed"));
        }
        Task UntilThumbnails(int count, string step) => UiAsync.Until(
            () => w.Sources.Items.Count == count && w.Sources.Items.All(i => i.Thumbnail is not null), $"thumbnails after {step}");

        await w.ImportAsync(w.WriteImage("a.png", 320, 200, 255, 0, 0), w.WriteImage("b.png", 320, 200, 0, 0, 255));
        await w.UntilReady(2);
        AssertOnlyShownAreLive("import");
        var first = w.Sources.Items[0];
        var thumbnail = first.Thumbnail!;

        Assert.False(w.Sources.RemoveSelectedCommand.CanExecute(null));
        w.Sources.SelectedItem = first;
        Assert.True(w.Sources.RemoveSelectedCommand.CanExecute(null));
        var undoBefore = w.Vm.UndoCount;
        w.Sources.RemoveSelectedCommand.Execute(null);
        Assert.Equal(undoBefore + 1, w.Vm.UndoCount);
        Assert.DoesNotContain(first, w.Sources.Items);
        Assert.Null(w.Sources.SelectedItem);
        Assert.False(w.Sources.RemoveSelectedCommand.CanExecute(null));
        Assert.True(thumbnail.IsDisposed);
        Assert.Null(first.Thumbnail);
        AssertOnlyShownAreLive("remove");

        Assert.True(w.Vm.Undo());
        await UntilThumbnails(2, "undoing the removal");
        AssertOnlyShownAreLive("undo remove");
        Assert.True(w.Vm.Redo());
        Assert.Single(w.Sources.Items);
        AssertOnlyShownAreLive("redo remove");

        Assert.True(w.Vm.Undo());
        await UntilThumbnails(2, "undoing the removal again");
        Assert.True(w.Vm.Undo());
        Assert.Empty(w.Sources.Items);
        AssertOnlyShownAreLive("undo import");
        Assert.True(w.Vm.Redo());
        await UntilThumbnails(2, "redoing the import");
        AssertOnlyShownAreLive("redo import");
        Assert.True(seen.Count > 2, $"Only {seen.Count} thumbnails were created");

        await w.Vm.DisposeAsync();
        Assert.All(seen, t => Assert.True(t.IsDisposed, "A thumbnail is live after the project was closed"));
    });

    [Fact]
    public void Undoing_a_relink_to_a_missing_file_shows_the_placeholder_again() => ProjectWorld.Run(async w =>
    {
        var source = w.WriteImage(Path.Combine("in", "photo.png"), 320, 200, 10, 200, 10);
        await w.ImportAsync(source);
        await w.UntilReady(1);
        var item = Assert.Single(w.Sources.Items);
        var before = item.Thumbnail!;
        var copy = w.PathIn("elsewhere", "photo.png");
        Directory.CreateDirectory(Path.GetDirectoryName(copy)!);
        File.Copy(source, copy);
        File.Delete(source);
        w.Dialogs.RelinkTarget = copy;
        await w.Sources.RelinkAsync(item);
        await w.UntilReady(1);
        await UiAsync.Until(() => item.Thumbnail is not null, "thumbnail after relinking");
        Assert.True(before.IsDisposed);
        var relinked = item.Thumbnail!;

        Assert.True(w.Vm.Undo());
        await UiAsync.Until(() => item.State == SourceItemState.Missing, "missing state after undo");
        Assert.Null(item.Thumbnail);
        Assert.True(relinked.IsDisposed);
    });

    /// <summary>Centre pixel of the thumbnail bitmap (premultiplied RGBA) is the flat colour of an opaque source.</summary>
    private static bool ThumbnailHas(SourceThumbnail thumbnail, byte r, byte g, byte b)
    {
        using var frame = ((Avalonia.Media.Imaging.WriteableBitmap)thumbnail.Image!).Lock();
        var px = new byte[4];
        System.Runtime.InteropServices.Marshal.Copy(
            frame.Address + thumbnail.Height / 2 * frame.RowBytes + thumbnail.Width / 2 * 4, px, 0, 4);
        return Math.Abs(px[0] - r) <= 3 && Math.Abs(px[1] - g) <= 3 && Math.Abs(px[2] - b) <= 3 && px[3] == 255;
    }

    /// <summary>Holds inspection (and hashing) of matching files on the worker thread until released.</summary>
    private sealed class HashGate : IDisposable
    {
        private readonly ManualResetEventSlim _gate = new();
        private readonly TaskCompletionSource _entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly SourcesViewModel _sources;

        public HashGate(SourcesViewModel sources, Func<string, bool> matches)
        {
            _sources = sources;
            sources.BeforeInspect = path =>
            {
                if (!matches(path)) return;
                _entered.TrySetResult();
                _gate.Wait(TimeSpan.FromSeconds(20));
            };
        }

        public Task Entered => _entered.Task.WaitAsync(TimeSpan.FromSeconds(20));

        public void Release() => _gate.Set();

        public void Dispose()
        {
            _gate.Set();
            _sources.BeforeInspect = null;
            _gate.Dispose();
        }
    }

    /// <summary>Premultiplied RGBA of an opaque flat image equals its RGB (JPEG within a few levels).</summary>
    internal static bool ProxyHas(Imaging.Import.ProxyImage proxy, byte r, byte g, byte b)
    {
        var px = proxy.Pixels.Span;
        int mid = (proxy.Height / 2 * proxy.Width + proxy.Width / 2) * 4;
        return Math.Abs(px[mid] - r) <= 3 && Math.Abs(px[mid + 1] - g) <= 3 && Math.Abs(px[mid + 2] - b) <= 3 && px[mid + 3] == 255;
    }
}
