using PhotoWeaving.Core.Files;
using PhotoWeaving.Core.Model;
using PhotoWeaving.Core.Tests.Model;

namespace PhotoWeaving.Core.Tests.Files;

public class SourceLinkTests
{
    private static Project WithSource(string path, out SourceId id)
    {
        var p = ProjectEdits.AddSource(ModelGen.InitialProject(), 4000, 3000,
            new SourceFileRef(path) { Fingerprint = SourceFiles.ComputeFingerprint(path) }, out id);
        p = ProjectEdits.SetSourceTransform(p, id, new SourceTransform(new RelPoint(0.1, -0.2), 1.3, 17));
        p = ProjectEdits.AddStripSet(p, out var a);
        p = ProjectEdits.AddStripSet(p, out var b);
        p = ProjectEdits.SetStripSetSources(p, a, [id]);
        return ProjectEdits.SetOverride(p, new StripPair(new StripRef(a, 2), new StripRef(b, -1)), new StripRef(b, -1));
    }

    [Fact]
    public void Project_moved_with_its_sources_resolves_the_relative_path()
    {
        using var dir = new TempDir();
        var src = dir.CreateFile("job/photos/a.jpg", 10_000);
        var p = WithSource(src, out var id);
        ProjectFile.Save(p, dir.PathOf("job", "p.pweave"));
        Directory.Move(dir.PathOf("job"), dir.PathOf("moved"));

        var loaded = ProjectFile.Load(dir.PathOf("moved", "p.pweave"));
        Assert.Equal(SourceLinkResolution.Relative, loaded.Sources[0].Resolution);
        Assert.Equal(dir.PathOf("moved", "photos", "a.jpg"), loaded.Project.GetSource(id).File.Path);
        Assert.Equal(SourceFileState.Unchanged, SourceFiles.Check(loaded.Project.GetSource(id)).State);
    }

    [Fact]
    public void Missing_source_is_detected_and_relinked_keeping_transform_and_overrides()
    {
        using var dir = new TempDir();
        var src = dir.CreateFile("photos/a.jpg", 10_000);
        var before = TempDir.Snapshot(src);
        var p = WithSource(src, out var id);
        Directory.CreateDirectory(dir.PathOf("project"));
        ProjectFile.Save(p, dir.PathOf("project", "p.pweave"));
        var moved = dir.PathOf("elsewhere", "a.jpg");
        Directory.CreateDirectory(dir.PathOf("elsewhere"));
        File.Move(src, moved);

        var loaded = ProjectFile.Load(dir.PathOf("project", "p.pweave"));
        Assert.Equal([id], loaded.MissingSources);
        Assert.Equal(SourceFileState.Missing, SourceFiles.Check(loaded.Project.GetSource(id)).State);

        var relinked = SourceFiles.Relink(loaded.Project, id, moved);
        Assert.Equal(SourceFileState.Unchanged, relinked.Check.State);
        Assert.False(relinked.Check.NeedsProxyRebuild);
        var q = relinked.Project;
        Assert.Equal(moved, q.GetSource(id).File.Path);
        Assert.Equal(p.GetSource(id).Transform, q.GetSource(id).Transform);
        Assert.Equal(p.Overrides, q.Overrides);
        Assert.Equal(p.StripSets, q.StripSets);
        Assert.Equal(p with { Sources = q.Sources }, q);
        Assert.Equal(before, TempDir.Snapshot(moved));
    }

    [Fact]
    public void Changed_source_is_detected_and_needs_a_proxy_rebuild()
    {
        using var dir = new TempDir();
        var src = dir.CreateFile("a.jpg", 10_000, seed: 1);
        var p = WithSource(src, out var id);

        dir.CreateFile("a.jpg", 10_000, seed: 2);
        var sameSize = SourceFiles.Check(p.GetSource(id));
        Assert.Equal(SourceFileState.Changed, sameSize.State);
        Assert.True(sameSize.NeedsProxyRebuild);

        dir.CreateFile("a.jpg", 9_999, seed: 1);
        Assert.Equal(SourceFileState.Changed, SourceFiles.Check(p.GetSource(id)).State);

        var accepted = SourceFiles.AcceptCurrent(p, SourceFiles.Check(p.GetSource(id)));
        Assert.Equal(SourceFileState.Unchanged, SourceFiles.Check(accepted.GetSource(id)).State);

        var unverified = ProjectEdits.SetSourceFile(p, id, new SourceFileRef(src));
        Assert.True(SourceFiles.Check(unverified.GetSource(id)).NeedsProxyRebuild);
    }
}
