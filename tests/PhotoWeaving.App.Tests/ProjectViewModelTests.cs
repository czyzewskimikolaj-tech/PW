using System.Globalization;
using PhotoWeaving.App.Localization;
using PhotoWeaving.App.ViewModels;
using PhotoWeaving.Core.Files;
using PhotoWeaving.Core.Model;

namespace PhotoWeaving.App.Tests;

/// <summary><c>.pweave</c> lifecycle, title, autosave and recovery of <see cref="ProjectViewModel"/>.</summary>
public sealed class ProjectViewModelTests
{
    [Fact]
    public void Save_then_open_gives_an_equal_project() => ProjectWorld.Run(async w =>
    {
        var source = w.WriteImage("img/photo.png", 320, 200, 90, 90, 200);
        await w.ImportAsync(source);
        w.Vm.ApplyEdit(p => ProjectEdits.AddStripSet(p, out _));
        await w.UntilReady(1);

        w.Dialogs.SavePath = w.PathIn("project");
        Assert.True(await w.Vm.SaveAsAsync());
        var path = w.PathIn("project.pweave");
        Assert.Equal(path, w.Vm.FilePath);
        Assert.True(File.Exists(path));
        var saved = w.Vm.Project;

        Assert.True(await w.Vm.NewAsync());
        Assert.Equal(0, w.Dialogs.SaveQuestions);
        Assert.Empty(w.Vm.Project.Sources);
        Assert.Null(w.Vm.FilePath);

        w.Dialogs.OpenPath = path;
        Assert.True(await w.Vm.OpenAsync());
        Assert.Equal(saved, w.Vm.Project);
        Assert.Equal(path, w.Vm.FilePath);
        Assert.False(w.Vm.IsDirty);
        Assert.False(w.Vm.CanUndo);
        await w.UntilReady(1);
        Assert.NotNull(w.Sources.GetProxy(saved.Sources[0].Id));
    });

    [Fact]
    public void Title_has_an_asterisk_after_a_change_and_none_after_saving() => ProjectWorld.Run(async w =>
    {
        string Title(string name, bool dirty) => string.Format(CultureInfo.CurrentCulture, Localizer.Instance["Window_TitleFormat"],
            name, dirty ? "*" : "", Localizer.Instance["App_Title"]);
        var untitled = Localizer.Instance["Project_Untitled"];
        var titles = new List<string>();
        w.Vm.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(ProjectViewModel.Title)) titles.Add(w.Vm.Title);
        };

        Assert.Equal(Title(untitled, false), w.Vm.Title);
        w.Vm.ApplyEdit(p => ProjectEdits.AddStripSet(p, out _));
        Assert.True(w.Vm.IsDirty);
        Assert.Equal(Title(untitled, true), w.Vm.Title);
        Assert.Contains(Title(untitled, true), titles);

        w.Dialogs.SavePath = w.PathIn("doc.pweave");
        Assert.True(await w.Vm.SaveAsync());
        Assert.False(w.Vm.IsDirty);
        Assert.Equal(Title("doc", false), w.Vm.Title);
        Assert.Equal(Title("doc", false), titles[^1]);

        Assert.True(w.Vm.Undo());
        Assert.Equal(Title("doc", true), w.Vm.Title);
        Assert.True(w.Vm.Redo());
        Assert.Equal(Title("doc", false), w.Vm.Title);

        Localizer.Instance.SetCulture(Localizer.Polish);
        Assert.Equal(Title("doc", false), w.Vm.Title);
    });

    [Fact]
    public void Autosave_timer_writes_a_recovery_file_and_do_not_save_deletes_it() => ProjectWorld.Run(async w =>
    {
        w.Vm.StartAutosaveTimer(TimeSpan.FromSeconds(5));
        string recovery;
        w.Vm.ApplyEdit(p => ProjectEdits.AddStripSet(p, out _));

        w.Clock.Advance(TimeSpan.FromSeconds(30));
        await UiAsync.Until(() => w.Vm.LastAutosaveOutcome == AutosaveOutcome.NotDue, "autosave not due yet");
        Assert.Null(w.Vm.LastAutosavePath);

        w.Clock.Advance(TimeSpan.FromSeconds(31));
        await UiAsync.Until(() => w.Vm.LastAutosavePath is { } p && File.Exists(p), "autosave written");
        recovery = w.Vm.LastAutosavePath!;
        Assert.True(File.Exists(recovery));
        Assert.Equal(w.Settings.RecoveryDirectory, Path.GetDirectoryName(recovery));
        Assert.Equal(w.Vm.Project, Recovery.Load(Assert.Single(Recovery.FindUntitled(w.Settings.RecoveryDirectory))).Project);

        // "Nie zapisuj" on New.
        w.Dialogs.SaveChanges = SaveChangesAnswer.Discard;
        Assert.True(await w.Vm.NewAsync());
        Assert.Equal(1, w.Dialogs.SaveQuestions);
        Assert.False(File.Exists(recovery));

        // "Nie zapisuj" on closing the window.
        w.Vm.ApplyEdit(p => ProjectEdits.AddStripSet(p, out _));
        w.Clock.Advance(TimeSpan.FromSeconds(61));
        await UiAsync.Until(() => w.Vm.LastAutosavePath is { } p && File.Exists(p),
            "second autosave written");
        recovery = w.Vm.LastAutosavePath!;
        Assert.False(w.Vm.TryCloseWithoutQuestion());
        Assert.True(await w.Vm.ConfirmCloseAsync());
        Assert.Equal(2, w.Dialogs.SaveQuestions);
        Assert.False(File.Exists(recovery));
        Assert.Empty(Directory.GetFiles(w.Settings.RecoveryDirectory));
    });

    [Fact]
    public void Cancel_in_the_save_question_keeps_the_project_and_its_recovery_file() => ProjectWorld.Run(async w =>
    {
        w.Vm.ApplyEdit(p => ProjectEdits.AddStripSet(p, out _));
        w.Clock.Advance(TimeSpan.FromSeconds(61));
        Assert.Equal(AutosaveOutcome.Written, w.Vm.AutosaveTick());
        var edited = w.Vm.Project;

        w.Dialogs.SaveChanges = SaveChangesAnswer.Cancel;
        Assert.False(await w.Vm.NewAsync());
        Assert.False(await w.Vm.ConfirmCloseAsync());
        Assert.Equal(edited, w.Vm.Project);
        Assert.True(File.Exists(w.Vm.LastAutosavePath));
    });

    [Fact]
    public void Recovery_after_a_crash_offers_later_recover_and_discard() => ProjectWorld.Run(async w =>
    {
        w.Vm.ApplyEdit(p => ProjectEdits.AddStripSet(p, out _));
        w.Clock.Advance(TimeSpan.FromSeconds(61));
        Assert.Equal(AutosaveOutcome.Written, w.Vm.AutosaveTick());
        var crashed = w.Vm.Project;
        var recovery = w.Vm.LastAutosavePath!;
        await w.Vm.DisposeAsync(); // crash: no close, the recovery file stays

        async Task<(bool Recovered, Project Project, ScriptedDialogs Dialogs, bool IsDirty)> StartWith(RecoveryAnswer answer)
        {
            var dialogs = new ScriptedDialogs { Recover = answer };
            var vm = w.Restart(dialogs);
            try
            {
                var recovered = await vm.OfferStartupRecoveryAsync();
                return (recovered, vm.Project, dialogs, vm.IsDirty);
            }
            finally
            {
                await vm.DisposeAsync();
            }
        }

        var later = await StartWith(RecoveryAnswer.Later);
        Assert.False(later.Recovered);
        Assert.Single(later.Dialogs.RecoveryOffers);
        Assert.True(File.Exists(recovery));

        var recovered = await StartWith(RecoveryAnswer.Recover);
        Assert.True(recovered.Recovered);
        Assert.Equal(crashed, recovered.Project);
        Assert.True(recovered.IsDirty); // recovered changes are not in a project file yet
        Assert.True(File.Exists(recovery));

        var discarded = await StartWith(RecoveryAnswer.Discard);
        Assert.False(discarded.Recovered);
        Assert.False(discarded.IsDirty);
        Assert.False(File.Exists(recovery));

        var none = await StartWith(RecoveryAnswer.Recover);
        Assert.False(none.Recovered);
        Assert.Empty(none.Dialogs.RecoveryOffers);
    });
}
