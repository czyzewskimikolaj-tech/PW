using PhotoWeaving.Core.Files;
using PhotoWeaving.Core.Model;
using PhotoWeaving.Core.Tests.Model;

namespace PhotoWeaving.Core.Tests.Files;

public class AutosaveTests
{
    private sealed class FakeClock : TimeProvider
    {
        private DateTimeOffset _now = new(2026, 11, 26, 12, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => _now;
        public void Advance(TimeSpan by) => _now += by;
    }

    private static readonly TimeSpan Second = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan Minute = TimeSpan.FromSeconds(60);

    private static Project WithSource(string path, out SourceId id) =>
        ProjectEdits.AddSource(ModelGen.InitialProject(), 4000, 3000,
            new SourceFileRef(path) { Fingerprint = SourceFiles.ComputeFingerprint(path) }, out id);

    private static Project Moved(Project p, SourceId id) => ProjectEdits.MoveSourceBy(p, id, new RelPoint(0.01, 0));

    private static string[] AllFiles(TempDir dir) => Directory.GetFiles(dir.Root, "*", SearchOption.AllDirectories);

    /// <summary>Saved project with one source in <c>job/photos</c>, and an autosave tracking it.</summary>
    private static (Project Saved, SourceId Id, string ProjectPath, string RecoveryDir, Autosave Autosave) Setup(
        TempDir dir, FakeClock clock)
    {
        var src = dir.CreateFile("job/photos/a.jpg", 2000);
        var saved = WithSource(src, out var id);
        var projectPath = dir.PathOf("job", "p.pweave");
        ProjectFile.Save(saved, projectPath);
        var recoveryDir = dir.PathOf("recovery");
        var autosave = new Autosave(clock, recoveryDir);
        autosave.Reset(saved, projectPath);
        return (saved, id, projectPath, recoveryDir, autosave);
    }

    [Fact]
    public void Nothing_is_written_without_changes()
    {
        using var dir = new TempDir();
        var clock = new FakeClock();
        var (saved, _, _, recoveryDir, autosave) = Setup(dir, clock);
        var filesBefore = AllFiles(dir);

        for (var i = 0; i < 10; i++)
        {
            clock.Advance(Minute);
            Assert.Equal(AutosaveOutcome.NoChanges, autosave.Tick(saved));
        }
        Assert.False(autosave.HasUnsavedChanges(saved));
        Assert.Equal(filesBefore, AllFiles(dir));
        Assert.False(Directory.Exists(recoveryDir));
    }

    [Fact]
    public void Writes_after_60_s_and_again_only_after_another_change()
    {
        using var dir = new TempDir();
        var clock = new FakeClock();
        var (saved, id, projectPath, recoveryDir, autosave) = Setup(dir, clock);
        var recoveryPath = Recovery.PathFor(recoveryDir, projectPath);
        var p1 = Moved(saved, id);

        clock.Advance(59 * Second);
        Assert.Equal(AutosaveOutcome.NotDue, autosave.Tick(p1));
        Assert.False(File.Exists(recoveryPath));
        clock.Advance(Second);
        Assert.Equal(AutosaveOutcome.Written, autosave.Tick(p1));
        Assert.Equal(recoveryPath, autosave.LastRecoveryPath);
        Assert.Equal(p1, ProjectFile.Load(recoveryPath).Project);
        var firstBytes = File.ReadAllBytes(recoveryPath);
        var firstTime = File.GetLastWriteTimeUtc(recoveryPath);

        clock.Advance(10 * Minute);
        Assert.Equal(AutosaveOutcome.NoChanges, autosave.Tick(p1));
        Assert.Equal(firstTime, File.GetLastWriteTimeUtc(recoveryPath));

        var p2 = Moved(p1, id);
        Assert.Equal(AutosaveOutcome.Written, autosave.Tick(p2));
        var p3 = Moved(p2, id);
        clock.Advance(59 * Second);
        Assert.Equal(AutosaveOutcome.NotDue, autosave.Tick(p3));
        clock.Advance(Second);
        Assert.Equal(AutosaveOutcome.Written, autosave.Tick(p3));
        Assert.NotEqual(firstBytes, File.ReadAllBytes(recoveryPath));
        Assert.Equal(p3, ProjectFile.Load(recoveryPath).Project);

        Assert.Equal([recoveryPath], Directory.GetFiles(recoveryDir));
        Assert.False(File.Exists(projectPath + ".autosave"));
        Assert.Equal(saved, ProjectFile.Load(projectPath).Project);
    }

    [Fact]
    public void Save_deletes_only_the_recovery_file_this_instance_wrote()
    {
        using var dir = new TempDir();
        var clock = new FakeClock();
        var (saved, id, projectPath, recoveryDir, autosave) = Setup(dir, clock);
        var foreign = dir.CreateFile("recovery/untitled-0123456789abcdef0123456789abcdef.pweave.autosave", 10);
        var unrelated = dir.CreateFile("recovery/notes.txt", 10);
        var p1 = Moved(saved, id);
        clock.Advance(Minute);
        Assert.Equal(AutosaveOutcome.Written, autosave.Tick(p1));
        var recoveryPath = autosave.LastRecoveryPath!;

        autosave.Save(p1, projectPath);

        Assert.False(File.Exists(recoveryPath));
        Assert.Empty(autosave.OwnedRecoveryFiles);
        Assert.True(File.Exists(foreign) && File.Exists(unrelated));
        Assert.Equal(p1, ProjectFile.Load(projectPath).Project);
        clock.Advance(Minute);
        Assert.Equal(AutosaveOutcome.NoChanges, autosave.Tick(p1));
        Assert.Equal(new[] { foreign, unrelated }.Order(), Directory.GetFiles(recoveryDir).Order());
    }

    [Fact]
    public void Recovery_file_not_written_by_this_instance_survives_save()
    {
        using var dir = new TempDir();
        var clock = new FakeClock();
        var (saved, id, projectPath, recoveryDir, autosave) = Setup(dir, clock);
        Directory.CreateDirectory(recoveryDir);
        var stale = Recovery.PathFor(recoveryDir, projectPath);
        ProjectFile.Save(Moved(saved, id), stale);

        autosave.Save(Moved(saved, id), projectPath);

        Assert.True(File.Exists(stale));
    }

    [Fact]
    public void Failed_save_keeps_the_recovery_file()
    {
        using var dir = new TempDir();
        var clock = new FakeClock();
        var (saved, id, _, _, autosave) = Setup(dir, clock);
        var p1 = Moved(saved, id);
        clock.Advance(Minute);
        Assert.Equal(AutosaveOutcome.Written, autosave.Tick(p1));

        var ex = Assert.Throws<ProjectFileException>(() => autosave.Save(p1, dir.PathOf("no-such-dir", "p.pweave")));
        Assert.Equal(ProjectFileError.WriteFailed, ex.Error);
        Assert.True(File.Exists(autosave.LastRecoveryPath));
        Assert.True(autosave.HasUnsavedChanges(p1));
    }

    [Fact]
    public void Inconsistent_project_reports_failure_instead_of_throwing()
    {
        using var dir = new TempDir();
        var clock = new FakeClock();
        var (saved, id, projectPath, recoveryDir, autosave) = Setup(dir, clock);
        var broken = Moved(saved, id);
        broken = broken with { Shadow = broken.Shadow with { Opacity = 2 } };
        clock.Advance(Minute);

        Assert.Equal(AutosaveOutcome.Failed, autosave.Tick(broken));
        var error = Assert.IsType<ProjectFileException>(autosave.LastError);
        Assert.Equal(ProjectFileError.InvalidModel, error.Error);
        Assert.Null(autosave.LastRecoveryPath);
        Assert.False(File.Exists(Recovery.PathFor(recoveryDir, projectPath)));

        var saveError = Assert.Throws<ProjectFileException>(() => autosave.Save(broken, projectPath));
        Assert.Equal(ProjectFileError.InvalidModel, saveError.Error);
        Assert.Equal(saved, ProjectFile.Load(projectPath).Project);
    }

    [Fact]
    public void Undo_back_to_the_saved_state_removes_the_recovery_file()
    {
        using var dir = new TempDir();
        var clock = new FakeClock();
        var (saved, id, _, _, autosave) = Setup(dir, clock);
        clock.Advance(Minute);
        Assert.Equal(AutosaveOutcome.Written, autosave.Tick(Moved(saved, id)));
        var recoveryPath = autosave.LastRecoveryPath!;

        Assert.Equal(AutosaveOutcome.Removed, autosave.Tick(saved));
        Assert.False(File.Exists(recoveryPath));
        Assert.Equal(AutosaveOutcome.NoChanges, autosave.Tick(saved));
    }

    [Fact]
    public void Unwritable_recovery_directory_reports_failure_and_retries_after_the_interval()
    {
        using var dir = new TempDir();
        var clock = new FakeClock();
        var src = dir.CreateFile("a.jpg", 100);
        var saved = WithSource(src, out var id);
        var blocked = dir.CreateFile("recovery-is-a-file", 1);
        var autosave = new Autosave(clock, blocked);
        autosave.Reset(saved, dir.PathOf("p.pweave"));
        var p1 = Moved(saved, id);
        clock.Advance(Minute);

        Assert.Equal(AutosaveOutcome.Failed, autosave.Tick(p1));
        Assert.NotNull(autosave.LastError);
        Assert.Equal(AutosaveOutcome.NotDue, autosave.Tick(p1));
        clock.Advance(Minute);
        Assert.Equal(AutosaveOutcome.Failed, autosave.Tick(p1));
    }

    [Fact]
    public void Newer_recovery_file_is_found_and_opened_like_a_project()
    {
        using var dir = new TempDir();
        var clock = new FakeClock();
        var (saved, id, projectPath, recoveryDir, autosave) = Setup(dir, clock);
        var p1 = Moved(saved, id);
        clock.Advance(Minute);
        Assert.Equal(AutosaveOutcome.Written, autosave.Tick(p1));
        var recoveryPath = autosave.LastRecoveryPath!;
        var t = new DateTime(2026, 11, 26, 12, 0, 0, DateTimeKind.Utc);
        File.SetLastWriteTimeUtc(projectPath, t);
        File.SetLastWriteTimeUtc(recoveryPath, t.AddSeconds(10));

        var found = Recovery.Find(projectPath, recoveryDir);

        Assert.NotNull(found);
        Assert.Equal(recoveryPath, found.RecoveryPath);
        Assert.Equal(projectPath, found.ProjectPath);
        var loaded = Recovery.Load(found);
        Assert.Equal(p1, loaded.Project);
        Assert.Equal(SourceLinkResolution.Relative, Assert.Single(loaded.Sources).Resolution);

        var next = new Autosave(clock, recoveryDir);
        next.Reset(ProjectFile.Load(projectPath).Project, projectPath, adoptedRecoveryPath: found.RecoveryPath);
        Assert.True(next.HasUnsavedChanges(loaded.Project));
        next.Save(loaded.Project, projectPath);
        Assert.False(File.Exists(recoveryPath));
        Assert.Null(Recovery.Find(projectPath, recoveryDir));
    }

    [Fact]
    public void Older_recovery_file_is_ignored_and_missing_project_counts_as_older()
    {
        using var dir = new TempDir();
        var clock = new FakeClock();
        var (saved, id, projectPath, recoveryDir, autosave) = Setup(dir, clock);
        clock.Advance(Minute);
        Assert.Equal(AutosaveOutcome.Written, autosave.Tick(Moved(saved, id)));
        var recoveryPath = autosave.LastRecoveryPath!;
        var t = new DateTime(2026, 11, 26, 12, 0, 0, DateTimeKind.Utc);
        File.SetLastWriteTimeUtc(projectPath, t);
        File.SetLastWriteTimeUtc(recoveryPath, t.AddSeconds(-10));
        Assert.Null(Recovery.Find(projectPath, recoveryDir));
        File.SetLastWriteTimeUtc(recoveryPath, t);
        Assert.Null(Recovery.Find(projectPath, recoveryDir));

        File.Delete(projectPath);
        Assert.Equal(recoveryPath, Recovery.Find(projectPath, recoveryDir)?.RecoveryPath);
        Assert.Null(Recovery.Find(dir.PathOf("job", "other.pweave"), recoveryDir));
    }

    [Fact]
    public void Untitled_project_is_autosaved_in_the_recovery_directory_and_found_after_a_crash()
    {
        using var dir = new TempDir();
        var clock = new FakeClock();
        var src = dir.CreateFile("photos/a.jpg", 100);
        var recoveryDir = dir.PathOf("recovery");
        var session = Guid.NewGuid();
        var autosave = new Autosave(clock, recoveryDir, session);
        var empty = ModelGen.InitialProject();
        autosave.Reset(empty, projectPath: null);
        var p1 = WithSource(src, out _);

        clock.Advance(Minute);
        Assert.Equal(AutosaveOutcome.Written, autosave.Tick(p1));
        Assert.Equal(Recovery.UntitledPath(recoveryDir, session), autosave.LastRecoveryPath);

        var found = Assert.Single(Recovery.FindUntitled(recoveryDir));
        Assert.Null(found.ProjectPath);
        Assert.Equal(autosave.LastRecoveryPath, found.RecoveryPath);
        var loaded = Recovery.Load(found);
        Assert.Equal(p1, loaded.Project);
        var location = Assert.Single(loaded.Sources);
        Assert.False(location.IsMissing);
        Assert.Equal(src, location.Path);

        var projectPath = dir.PathOf("named.pweave");
        autosave.Save(p1, projectPath);
        Assert.Empty(Recovery.FindUntitled(recoveryDir));
        Assert.Equal(projectPath, autosave.ProjectPath);
    }

    [Fact]
    public void Flush_writes_unsaved_changes_before_the_interval_and_only_once()
    {
        using var dir = new TempDir();
        var clock = new FakeClock();
        var (saved, id, projectPath, recoveryDir, autosave) = Setup(dir, clock);
        // Recovery.Find needs a recovery file strictly newer than the project; a fast machine writes both within one tick
        // of the file-system clock, so the project gets an older time.
        File.SetLastWriteTimeUtc(projectPath, File.GetLastWriteTimeUtc(projectPath).AddMinutes(-1));
        Assert.Equal(AutosaveOutcome.NoChanges, autosave.Flush(saved));
        Assert.False(Directory.Exists(recoveryDir));

        var p1 = Moved(saved, id);
        clock.Advance(Second);
        Assert.Equal(AutosaveOutcome.Written, autosave.Flush(p1));
        var found = Recovery.Find(projectPath, recoveryDir);
        Assert.NotNull(found);
        Assert.Equal(autosave.LastRecoveryPath, found.RecoveryPath);
        Assert.Equal(p1, Recovery.Load(found).Project);

        Assert.Equal(AutosaveOutcome.NoChanges, autosave.Flush(p1));
        clock.Advance(Minute);
        Assert.Equal(AutosaveOutcome.NoChanges, autosave.Tick(p1));
    }

    [Fact]
    public void Flush_into_an_unwritable_directory_reports_failure()
    {
        using var dir = new TempDir();
        var clock = new FakeClock();
        var src = dir.CreateFile("a.jpg", 100);
        var blocker = dir.CreateFile("blocked", 1);
        var autosave = new Autosave(clock, Path.Combine(blocker, "recovery"));
        autosave.Reset(null, null);
        var p = WithSource(src, out _);

        Assert.Equal(AutosaveOutcome.Failed, autosave.Flush(p));
        Assert.NotNull(autosave.LastError);
        Assert.Null(autosave.LastRecoveryPath);
    }

    [Fact]
    public void Recovery_path_is_a_hash_of_the_full_project_path()
    {
        var recoveryDir = Path.Combine(Path.GetTempPath(), "rec");
        var a = Recovery.PathFor(recoveryDir, Path.Combine(Path.GetTempPath(), "x", "p.pweave"));
        var b = Recovery.PathFor(recoveryDir, Path.Combine(Path.GetTempPath(), "y", "p.pweave"));
        Assert.NotEqual(a, b);
        Assert.Equal(Path.GetFullPath(recoveryDir), Path.GetDirectoryName(a));
        Assert.Matches("^[0-9a-f]{64}\\.pweave\\.autosave$", Path.GetFileName(a));
        Assert.Equal(a, Recovery.PathFor(recoveryDir, Path.Combine(Path.GetTempPath(), "x", ".", "p.pweave")));
    }
}
