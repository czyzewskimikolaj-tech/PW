using System.Globalization;
using PhotoWeaving.App.Localization;
using PhotoWeaving.App.ViewModels;
using PhotoWeaving.Core.Files;
using PhotoWeaving.Core.Model;
using Xunit.Abstractions;

namespace PhotoWeaving.App.Tests;

/// <summary>
/// A save that cannot complete. The previous <c>.pweave</c> stays byte for byte, the user
/// gets a message from the resources and the project stays marked as changed. Core writes to a temporary file and
/// renames it (<c>AtomicFile</c>) and has no fault injection point, so the cases fail at creating the temporary file
/// (read-only folder, missing folder) or at the rename after a complete write (target occupied by a folder).
/// </summary>
public sealed class InterruptedSaveTests(ITestOutputHelper output)
{
    private const UnixFileMode ReadOnlyDir = UnixFileMode.UserRead | UnixFileMode.UserExecute | UnixFileMode.GroupRead |
                                             UnixFileMode.GroupExecute | UnixFileMode.OtherRead | UnixFileMode.OtherExecute;

    private const UnixFileMode WritableDir = ReadOnlyDir | UnixFileMode.UserWrite;

    /// <summary>Saved <c>doc.pweave</c> in <paramref name="folder"/>, then one more edit: the project is dirty.</summary>
    private static async Task<(string Path, byte[] Bytes)> SavedThenEditedAsync(ProjectWorld w, string folder = "docs")
    {
        var source = w.WriteImage("img/a.png", 240, 160, 200, 60, 60);
        await w.ImportAsync(source);
        await w.UntilReady(1);
        var path = w.PathIn(folder, "doc.pweave");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        w.Dialogs.SavePath = path;
        Assert.True(await w.Vm.SaveAsAsync());
        Assert.True(w.Vm.ApplyEdit(p => ProjectEdits.AddStripSet(p, out _)));
        Assert.True(w.Vm.IsDirty);
        return (path, File.ReadAllBytes(path));
    }

    private static void AssertFailed(ProjectWorld w, string fileName, string savedPath, byte[] savedBytes, Project edited)
    {
        var (title, message) = Assert.Single(w.Dialogs.Messages);
        Assert.Equal(Localizer.Instance["Save_Failed_Title"], title);
        Assert.Equal($"{fileName}: {Localizer.Instance["ProjectFile_Error_WriteFailed"]}", message);
        Assert.Equal(savedBytes, File.ReadAllBytes(savedPath));
        Assert.Same(edited, w.Vm.Project);
        Assert.True(w.Vm.IsDirty);
        Assert.Equal(savedPath, w.Vm.FilePath);
        Assert.Equal(string.Format(CultureInfo.CurrentCulture, Localizer.Instance["Window_TitleFormat"],
            "doc", "*", Localizer.Instance["App_Title"]), w.Vm.Title);
        Assert.Empty(Directory.GetFiles(w.Root, "*.tmp", SearchOption.AllDirectories));
    }

    [Fact]
    public void Save_as_onto_a_folder_fails_after_the_write_and_keeps_everything() => ProjectWorld.Run(async w =>
    {
        Localizer.Instance.SetCulture(Localizer.Polish);
        var (saved, bytes) = await SavedThenEditedAsync(w);
        var edited = w.Vm.Project;
        var occupied = w.PathIn("docs", "taken.pweave");
        Directory.CreateDirectory(occupied);
        File.WriteAllText(Path.Combine(occupied, "keep.txt"), "x");

        w.Dialogs.SavePath = occupied;
        Assert.False(await w.Vm.SaveAsAsync());

        AssertFailed(w, "taken.pweave", saved, bytes, edited);
        Assert.Equal(["keep.txt"], Directory.GetFileSystemEntries(occupied).Select(Path.GetFileName));
        Assert.True(w.Vm.CanUndo);

        w.Dialogs.Messages.Clear();
        Directory.Delete(occupied, recursive: true);
        Assert.True(await w.Vm.SaveAsAsync());
        Assert.False(w.Vm.IsDirty);
        Assert.Equal(occupied, w.Vm.FilePath);
        Assert.Equal(bytes, File.ReadAllBytes(saved));
    });

    [Fact]
    public void Failed_save_in_the_close_question_keeps_the_window_open_and_the_recovery_file() => ProjectWorld.Run(async w =>
    {
        Assert.True(w.Vm.ApplyEdit(p => ProjectEdits.AddStripSet(p, out _)));
        w.Clock.Advance(TimeSpan.FromSeconds(61));
        Assert.Equal(AutosaveOutcome.Written, w.Vm.AutosaveTick());
        var recovery = w.Vm.LastAutosavePath!;
        var edited = w.Vm.Project;
        var occupied = w.PathIn("taken.pweave");
        Directory.CreateDirectory(occupied);
        w.Dialogs.SaveChanges = SaveChangesAnswer.Save;
        w.Dialogs.SavePath = occupied;

        Assert.False(await w.Vm.ConfirmCloseAsync());
        Assert.False(await w.Vm.NewAsync());

        Assert.Equal(2, w.Dialogs.SaveQuestions);
        Assert.Equal(2, w.Dialogs.Messages.Count);
        Assert.All(w.Dialogs.Messages, m => Assert.Equal(Localizer.Instance["Save_Failed_Title"], m.Title));
        Assert.Same(edited, w.Vm.Project);
        Assert.True(w.Vm.IsDirty);
        Assert.Null(w.Vm.FilePath);
        Assert.True(File.Exists(recovery));
        Assert.Empty(Directory.GetFileSystemEntries(occupied));
    });

    [Fact]
    public void Save_into_a_missing_folder_or_under_a_file_fails_and_keeps_the_project_dirty() => ProjectWorld.Run(async w =>
    {
        var (saved, bytes) = await SavedThenEditedAsync(w);
        var edited = w.Vm.Project;
        var blocker = w.PathIn("docs", "blocker");
        File.WriteAllText(blocker, "not a folder");

        foreach (var target in new[] { Path.Combine(blocker, "doc.pweave"), w.PathIn("gone", "doc.pweave") })
        {
            w.Dialogs.Messages.Clear();
            w.Dialogs.SavePath = target;
            Assert.False(await w.Vm.SaveAsAsync());
            AssertFailed(w, "doc.pweave", saved, bytes, edited);
            Assert.False(File.Exists(target));
        }
        Assert.Equal("not a folder", File.ReadAllText(blocker));

        w.Dialogs.Messages.Clear();
        Assert.True(await w.Vm.SaveAsync());
        Assert.False(w.Vm.IsDirty);
        Assert.Empty(w.Dialogs.Messages);
    });

    [Fact]
    public void Save_into_a_read_only_place_fails_and_the_previous_file_stays() => ProjectWorld.Run(async w =>
    {
        var (saved, bytes) = await SavedThenEditedAsync(w);
        var edited = w.Vm.Project;
        var folder = Path.GetDirectoryName(saved)!;
        // Windows: a read-only file cannot be replaced by a rename. Unix: no new file in a folder without write permission.
        if (OperatingSystem.IsWindows()) File.SetAttributes(saved, FileAttributes.ReadOnly);
        else File.SetUnixFileMode(folder, ReadOnlyDir);
        try
        {
            if (!OperatingSystem.IsWindows() && CanCreateFileIn(folder))
            {
                output.WriteLine("read-only folder is writable for this user (root): case not observable here");
                return;
            }
            Assert.False(await w.Vm.SaveAsync());
            AssertFailed(w, "doc.pweave", saved, bytes, edited);
        }
        finally
        {
            if (OperatingSystem.IsWindows()) File.SetAttributes(saved, FileAttributes.Normal);
            else File.SetUnixFileMode(folder, WritableDir);
        }

        w.Dialogs.Messages.Clear();
        Assert.True(await w.Vm.SaveAsync());
        Assert.False(w.Vm.IsDirty);
        Assert.NotEqual(bytes, File.ReadAllBytes(saved));
    });

    private static bool CanCreateFileIn(string folder)
    {
        var probe = Path.Combine(folder, ".probe");
        try
        {
            File.WriteAllBytes(probe, []);
            File.Delete(probe);
            return true;
        }
        catch (UnauthorizedAccessException)
        {
            return false;
        }
    }
}
