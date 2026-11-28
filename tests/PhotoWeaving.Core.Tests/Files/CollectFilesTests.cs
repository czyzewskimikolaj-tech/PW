using PhotoWeaving.Core.Files;
using PhotoWeaving.Core.History;
using PhotoWeaving.Core.Model;
using PhotoWeaving.Core.Tests.Model;

namespace PhotoWeaving.Core.Tests.Files;

public class CollectFilesTests
{
    private sealed class SyncProgress(Action<long> report) : IProgress<long>
    {
        public void Report(long value) => report(value);
    }

    private static Project WithSources(params string[] paths)
    {
        var p = ModelGen.InitialProject();
        var ids = new List<SourceId>();
        foreach (var path in paths)
        {
            p = ProjectEdits.AddSource(p, 4000, 3000,
                new SourceFileRef(path) { Fingerprint = SourceFiles.ComputeFingerprint(path) }, out var id);
            p = ProjectEdits.SetSourceTransform(p, id, new SourceTransform(new RelPoint(0.1, -0.2), 1.3, 17));
            ids.Add(id);
        }
        p = ProjectEdits.AddStripSet(p, out var a);
        p = ProjectEdits.AddStripSet(p, out var b);
        p = ProjectEdits.SetStripSetSources(p, a, [ids[0]]);
        return ProjectEdits.SetOverride(p, new StripPair(new StripRef(a, 2), new StripRef(b, -1)), new StripRef(b, -1));
    }

    private static string[] FilesUnder(string dir) =>
        Directory.Exists(dir) ? Directory.GetFiles(dir, "*", SearchOption.AllDirectories).Order().ToArray() : [];

    [Fact]
    public void Copies_sources_relinks_undoably_and_leaves_originals_untouched()
    {
        using var dir = new TempDir();
        var a = dir.CreateFile("photos/zdjęcie ą.jpg", 50_000, seed: 1);
        var b = dir.CreateFile("other/b.tif", 70_000, seed: 2);
        var before = new[] { TempDir.Snapshot(a), TempDir.Snapshot(b) };
        var projectPath = dir.PathOf("job", "p.pweave");
        var p = WithSources(a, b);
        Directory.CreateDirectory(dir.PathOf("job"));
        ProjectFile.Save(p, projectPath);

        var result = CollectFiles.Collect(p, projectPath);

        Assert.Equal(before, new[] { TempDir.Snapshot(a), TempDir.Snapshot(b) });
        var folder = dir.PathOf("job", CollectFiles.DefaultFolderName);
        Assert.Equal(folder, CollectFiles.FolderFor(projectPath));
        Assert.All(result.Sources, s => Assert.Equal(CollectOutcome.Copied, s.Outcome));
        Assert.All(result.Sources, s => Assert.False(s.ContentChanged));
        Assert.Equal([Path.Combine(folder, "b.tif"), Path.Combine(folder, "zdjęcie ą.jpg")], FilesUnder(folder));
        foreach (var source in result.Project.Sources)
        {
            var old = p.GetSource(source.Id);
            Assert.StartsWith(folder + Path.DirectorySeparatorChar, source.File.Path);
            Assert.Equal(old.File.Fingerprint, source.File.Fingerprint);
            Assert.Equal(old.File.Fingerprint, SourceFiles.ComputeFingerprint(source.File.Path));
            Assert.Equal(old with { File = source.File }, source);
        }
        Assert.Equal(p with { Sources = result.Project.Sources }, result.Project);

        var history = new ProjectHistory(p);
        Assert.True(history.Apply(result.Project));
        Assert.True(history.Undo());
        Assert.Equal(p, history.Current);
        Assert.True(history.Redo());

        ProjectFile.Save(history.Current, projectPath);
        var loaded = ProjectFile.Load(projectPath);
        Assert.All(loaded.Sources, s => Assert.Equal(SourceLinkResolution.Relative, s.Resolution));
        Assert.Equal(result.Project, loaded.Project);

        var again = CollectFiles.Collect(loaded.Project, projectPath);
        Assert.All(again.Sources, s => Assert.Equal(CollectOutcome.AlreadyCollected, s.Outcome));
        Assert.Equal(loaded.Project, again.Project);
        Assert.Equal(before, new[] { TempDir.Snapshot(a), TempDir.Snapshot(b) });
    }

    [Fact]
    public void Same_file_name_from_different_folders_gets_a_suffix()
    {
        using var dir = new TempDir();
        var a1 = dir.CreateFile("one/a.jpg", 1000, seed: 1);
        var a2 = dir.CreateFile("two/a.jpg", 1000, seed: 2);
        var a3 = dir.CreateFile("three/a.jpg", 1200, seed: 3);
        var projectPath = dir.PathOf("p.pweave");
        var p = WithSources(a1, a2, a3);

        var result = CollectFiles.Collect(p, projectPath);

        var folder = CollectFiles.FolderFor(projectPath);
        Assert.Equal(new[] { "a.jpg", "a (2).jpg", "a (3).jpg" }.Select(n => Path.Combine(folder, n)),
            result.Sources.Select(s => s.Path));
        Assert.All(result.Sources, s => Assert.Equal(CollectOutcome.Copied, s.Outcome));
        foreach (var s in result.Sources)
            Assert.Equal(p.GetSource(s.Id).File.Fingerprint, SourceFiles.ComputeFingerprint(s.Path));
    }

    [Fact]
    public void Identical_file_already_in_the_folder_is_reused_and_not_rewritten()
    {
        using var dir = new TempDir();
        var a = dir.CreateFile("photos/a.jpg", 5000, seed: 7);
        var existing = dir.CreateFile("Sources/a.jpg", 5000, seed: 7);
        File.SetLastWriteTimeUtc(existing, new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc));
        var existingBefore = TempDir.Snapshot(existing);
        var projectPath = dir.PathOf("p.pweave");
        var p = WithSources(a, a);

        var result = CollectFiles.Collect(p, projectPath);

        Assert.All(result.Sources, s => Assert.Equal(CollectOutcome.Reused, s.Outcome));
        Assert.All(result.Project.Sources, s => Assert.Equal(existing, s.File.Path));
        Assert.Equal(existingBefore, TempDir.Snapshot(existing));
        Assert.Equal([existing], FilesUnder(dir.PathOf("Sources")));
    }

    [Fact]
    public void Different_existing_file_is_never_overwritten()
    {
        using var dir = new TempDir();
        var a = dir.CreateFile("photos/a.jpg", 5000, seed: 1);
        var other = dir.CreateFile("Sources/a.jpg", 5000, seed: 2);
        var otherBefore = TempDir.Snapshot(other);
        var projectPath = dir.PathOf("p.pweave");
        var p = WithSources(a);

        var result = CollectFiles.Collect(p, projectPath);

        Assert.Equal(otherBefore, TempDir.Snapshot(other));
        var copied = Assert.Single(result.Sources);
        Assert.Equal(CollectOutcome.Copied, copied.Outcome);
        Assert.Equal(dir.PathOf("Sources", "a (2).jpg"), copied.Path);
        Assert.Equal(TempDir.Snapshot(a).Sha256, TempDir.Snapshot(copied.Path).Sha256);
    }

    [Fact]
    public void Missing_source_keeps_its_link_and_changed_content_is_reported()
    {
        using var dir = new TempDir();
        var a = dir.CreateFile("photos/a.jpg", 3000, seed: 1);
        var gone = dir.CreateFile("photos/gone.jpg", 3000, seed: 2);
        var p = WithSources(a, gone);
        File.Delete(gone);
        dir.CreateFile("photos/a.jpg", 3000, seed: 3);
        var projectPath = dir.PathOf("p.pweave");

        var result = CollectFiles.Collect(p, projectPath);

        Assert.Equal([CollectOutcome.Copied, CollectOutcome.Missing], result.Sources.Select(s => s.Outcome));
        Assert.True(result.Sources[0].ContentChanged);
        Assert.False(result.Sources[1].ContentChanged);
        var missing = p.Sources[1];
        Assert.Equal(missing, result.Project.GetSource(missing.Id));
        Assert.Equal(SourceFiles.ComputeFingerprint(a), result.Project.Sources[0].File.Fingerprint);
    }

    [Fact]
    public void Cancelled_copy_leaves_no_files_and_no_folder()
    {
        using var dir = new TempDir();
        var small = dir.CreateFile("photos/small.jpg", 100, seed: 1);
        var big = dir.CreateFile("photos/big.tif", 3 << 20, seed: 2);
        var before = new[] { TempDir.Snapshot(small), TempDir.Snapshot(big) };
        var projectPath = dir.PathOf("job", "p.pweave");
        var p = WithSources(small, big);
        using var cts = new CancellationTokenSource();
        long copied = 0;
        var progress = new SyncProgress(n =>
        {
            copied += n;
            if (copied > 1 << 20) cts.Cancel();
        });

        Assert.ThrowsAny<OperationCanceledException>(() =>
            CollectFiles.Collect(p, projectPath, progress: progress, cancel: cts.Token));

        Assert.True(copied > 1 << 20 && copied < (3 << 20) + 100);
        Assert.False(Directory.Exists(CollectFiles.FolderFor(projectPath)));
        Assert.Equal(new[] { small, big }.Order(), FilesUnder(dir.Root));
        Assert.Equal(before, new[] { TempDir.Snapshot(small), TempDir.Snapshot(big) });
    }

    [Fact]
    public void Cancelled_copy_keeps_an_existing_folder_with_only_its_previous_files()
    {
        using var dir = new TempDir();
        var big = dir.CreateFile("photos/big.tif", 3 << 20, seed: 2);
        var kept = dir.CreateFile("Sources/kept.jpg", 10, seed: 3);
        var projectPath = dir.PathOf("p.pweave");
        var p = WithSources(big);
        using var cts = new CancellationTokenSource();
        var progress = new SyncProgress(_ => cts.Cancel());

        Assert.ThrowsAny<OperationCanceledException>(() =>
            CollectFiles.Collect(p, projectPath, progress: progress, cancel: cts.Token));

        Assert.Equal([kept], FilesUnder(dir.PathOf("Sources")));
    }
}
