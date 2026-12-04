using System.Text;
using CsCheck;
using PhotoWeaving.Core.Collections;
using PhotoWeaving.Core.Files;
using PhotoWeaving.Core.Model;
using PhotoWeaving.Core.Tests.Model;

namespace PhotoWeaving.Core.Tests.Files;

public class ProjectFileTests
{
    private static readonly string[] Names = ["zdjęcie ąęłó 1.jpg", "a b/c.tif", "x.png", "żółw/ŻÓŁW.webp", "deep/er/name.with.dots.tiff"];
    private static readonly string FakeRoot = Path.Combine(Path.GetTempPath(), "pweave-nonexistent");

    private sealed record FileVariant(int Name, bool Rename, bool WithFingerprint, long Size, byte[] Hash);

    private static readonly Gen<FileVariant> Variant =
        Gen.Select(Gen.Int[0, Names.Length - 1], Gen.Bool, Gen.Bool, Gen.Long[0, long.MaxValue], Gen.Byte.Array[32],
            (n, r, f, s, h) => new FileVariant(n, r, f, s, h));

    /// <summary>Random project from real edits, with source references varied (non-ASCII paths, fingerprints).</summary>
    private static readonly Gen<Project> RandomProject =
        Gen.Select(ModelGen.AnyOp.List[0, 80], Variant.Array[ProjectLimits.MaxSources], (ops, files) =>
        {
            var p = ModelGen.ApplyAll(ModelGen.InitialProject(), ops);
            var sources = p.Sources.Select((s, i) =>
            {
                var v = files[i];
                var path = v.Rename ? Path.Combine(FakeRoot, $"{i}", Names[v.Name]) : s.File.Path;
                var fp = v.WithFingerprint ? new SourceFingerprint(v.Size, Convert.ToHexStringLower(v.Hash)) : null;
                return s with { File = new SourceFileRef(path) { Fingerprint = fp } };
            });
            return p with { Sources = ValueList<Source>.From(sources) };
        });

    [Fact]
    public void Save_then_load_gives_an_equal_model_and_identical_bytes()
    {
        using var dir = new TempDir();
        RandomProject.Sample(p =>
        {
            // Samples run in parallel: one file each.
            var file = dir.PathOf($"{Guid.NewGuid():N}.pweave");
            Assert.Empty(p.Validate());
            ProjectFile.Save(p, file);
            var loaded = ProjectFile.Load(file);
            Assert.Equal(p, loaded.Project);
            Assert.Equal(p.GetHashCode(), loaded.Project.GetHashCode());
            Assert.All(loaded.Sources, s => Assert.Equal(SourceLinkResolution.Missing, s.Resolution));
            Assert.Equal(File.ReadAllBytes(file), ProjectJson.Write(loaded.Project, dir.Root));
        }, iter: 300);
        Assert.All(Directory.GetFiles(dir.Root), f => Assert.EndsWith(ProjectFile.Extension, f));
    }

    [Fact]
    public void Round_trip_keeps_extreme_doubles_bit_exact()
    {
        using var dir = new TempDir();
        var file = dir.PathOf("p.pweave");
        double[] values = [double.Epsilon, 1e-300, 0.1 + 0.2, 1.0 / 3, 123456789.123456789, double.MaxValue, 5e-324 * 3];
        var p = ModelGen.InitialProject();
        p = ProjectEdits.AddSource(p, 100, 50, new SourceFileRef(dir.PathOf("s.jpg")), out var id);
        foreach (var v in values)
        {
            var q = ProjectEdits.SetSourceTransform(p, id, new SourceTransform(new RelPoint(v, -v), v, -v));
            ProjectFile.Save(q, file);
            var t = ProjectFile.Load(file).Project.GetSource(id).Transform;
            Assert.Equal(BitConverter.DoubleToInt64Bits(v), BitConverter.DoubleToInt64Bits(t.Scale));
            Assert.Equal(BitConverter.DoubleToInt64Bits(-v), BitConverter.DoubleToInt64Bits(t.RotationDeg));
        }
    }

    [Fact]
    public void Document_has_schema_version_and_sorted_maps()
    {
        var p = ModelGen.ApplyAll(ModelGen.InitialProject(), []);
        p = ProjectEdits.AddStripSet(p, out var a);
        p = ProjectEdits.AddStripSet(p, out var b);
        p = ProjectEdits.AddBezierStrip(p, new RelLength(0.01), null, out var bz);
        p = ProjectEdits.SetPairPattern(p, new SetPair(b, StripSetId.BezierStrips), WeavePattern.Satin5);
        p = ProjectEdits.SetPairPattern(p, new SetPair(a, b), WeavePattern.Twill2x1);
        p = ProjectEdits.SetOverride(p, new StripPair(new StripRef(b, 3), new StripRef(a, -2)), new StripRef(b, 3));
        p = ProjectEdits.SetOverride(p, new StripPair(new StripRef(a, 1), StripRef.OfBezier(bz)), StripRef.OfBezier(bz));
        var json = Encoding.UTF8.GetString(ProjectJson.Write(p, Path.GetTempPath()));
        Assert.StartsWith("{\"format\":\"pweave\",\"schemaVersion\":1,", json);
        Assert.Contains($"\"pairPatterns\":[{{\"sets\":[0,{b.Value}],\"pattern\":\"satin5\"}},{{\"sets\":[{a.Value},{b.Value}],\"pattern\":\"twill2x1\"}}]", json);
        Assert.Contains($"\"entries\":[[0,{bz.Value},{a.Value},1,0,2],[{a.Value},-2,{b.Value},3,1,1]]", json);
    }

    [Fact]
    public void Set_number_and_name_are_saved_and_loaded()
    {
        using var dir = new TempDir();
        var file = dir.PathOf("named.pweave");
        var p = ProjectEdits.AddStripSet(ModelGen.InitialProject(), out var a);
        p = ProjectEdits.AddStripSet(p, out var b);
        p = ProjectEdits.RenameStripSet(p, b, "Pasy \"ż\"");
        p = p with { StripSets = ValueList<StripSet>.From(p.StripSets.Reverse()) };
        ProjectFile.Save(p, file);
        var json = File.ReadAllText(file);
        Assert.Contains($"{{\"id\":{b.Value},\"number\":2,\"name\":\"Pasy \\\"ż\\\"\",\"width\"", json);
        Assert.Contains($"{{\"id\":{a.Value},\"number\":1,\"width\"", json);
        var loaded = ProjectFile.Load(file).Project;
        Assert.Equal(p, loaded);
        Assert.Equal([2, 1], loaded.StripSets.Select(s => s.Number));
        Assert.Equal("Pasy \"ż\"", loaded.GetStripSet(b).Name);
        Assert.Null(loaded.GetStripSet(a).Name);
    }

    [Fact]
    public void A_file_without_set_numbers_opens_with_numbers_from_list_order()
    {
        using var dir = new TempDir();
        var p = ProjectEdits.AddStripSet(ModelGen.InitialProject(), out var a);
        p = ProjectEdits.AddStripSet(p, out var b);
        p = ProjectEdits.AddStripSet(p, out var c);
        p = p with { StripSets = ValueList<StripSet>.From([p.GetStripSet(c), p.GetStripSet(a), p.GetStripSet(b)]) };
        var json = Encoding.UTF8.GetString(ProjectJson.Write(p, dir.Root));
        var legacy = System.Text.RegularExpressions.Regex.Replace(json, "\"number\":[0-9]+,", "");
        Assert.DoesNotContain("\"number\"", legacy);
        var file = dir.PathOf("old.pweave");
        File.WriteAllText(file, legacy);

        var loaded = ProjectFile.Load(file).Project;
        Assert.Equal([c, a, b], loaded.StripSets.Select(s => s.Id));
        Assert.Equal([1, 2, 3], loaded.StripSets.Select(s => s.Number));
        Assert.All(loaded.StripSets, s => Assert.Null(s.Name));
        Assert.Empty(loaded.Validate());
    }

    [Fact]
    public void Shadow_switches_are_saved_only_when_off_and_default_to_on()
    {
        using var dir = new TempDir();
        var p = ProjectEdits.AddStripSet(ModelGen.InitialProject(), out var a);
        p = ProjectEdits.AddStripSet(p, out var b);
        p = ProjectEdits.AddBezierStrip(p, new RelLength(0.04), null, out var c);
        p = ProjectEdits.AddBezierStrip(p, new RelLength(0.04), null, out var d);
        var allOn = Encoding.UTF8.GetString(ProjectJson.Write(p, dir.Root));
        Assert.DoesNotContain("castsShadow", allOn);

        p = ProjectEdits.SetStripSetCastsShadow(p, b, false);
        p = ProjectEdits.SetBezierStripCastsShadow(p, c, false);
        var file = dir.PathOf("casters.pweave");
        ProjectFile.Save(p, file);
        var json = File.ReadAllText(file);
        Assert.Equal(2, System.Text.RegularExpressions.Regex.Matches(json, "\"castsShadow\":false").Count);
        var loaded = ProjectFile.Load(file).Project;
        Assert.Equal(p, loaded);
        Assert.True(loaded.GetStripSet(a).CastsShadow);
        Assert.False(loaded.GetStripSet(b).CastsShadow);
        Assert.False(loaded.GetBezierStrip(c).CastsShadow);
        Assert.True(loaded.GetBezierStrip(d).CastsShadow);

        // A file written before the switches existed opens with every caster on, the same bytes on save.
        var old = dir.PathOf("old.pweave");
        File.WriteAllText(old, allOn);
        var legacy = ProjectFile.Load(old).Project;
        Assert.All(legacy.StripSets, s => Assert.True(s.CastsShadow));
        Assert.All(legacy.BezierStrips, s => Assert.True(s.CastsShadow));
        Assert.Equal(allOn, Encoding.UTF8.GetString(ProjectJson.Write(legacy, dir.Root)));
    }

    [Fact]
    public void Duplicate_set_numbers_in_a_file_are_an_invalid_model()
    {
        using var dir = new TempDir();
        var p = ProjectEdits.AddStripSet(ModelGen.InitialProject(), out _);
        p = ProjectEdits.AddStripSet(p, out _);
        var json = Encoding.UTF8.GetString(ProjectJson.Write(p, dir.Root)).Replace("\"number\":2,", "\"number\":1,");
        var e = LoadText(dir, json);
        Assert.Equal(ProjectFileError.InvalidModel, e.Error);
        Assert.Contains("Duplicate strip set numbers", e.Message);
    }

    [Theory]
    [InlineData("Pasy ")]
    [InlineData(null)]
    public void A_file_with_an_invalid_set_name_is_an_invalid_model(string? bad)
    {
        bad ??= new string('x', StripSet.MaxNameLength + 1);
        using var dir = new TempDir();
        var p = ProjectEdits.AddStripSet(ModelGen.InitialProject(), out var a);
        p = ProjectEdits.RenameStripSet(p, a, "Pasy");
        var json = Encoding.UTF8.GetString(ProjectJson.Write(p, dir.Root));
        Assert.Contains("\"name\":\"Pasy\"", json);
        var e = LoadText(dir, json.Replace("\"name\":\"Pasy\"", $"\"name\":\"{bad}\""));
        Assert.Equal(ProjectFileError.InvalidModel, e.Error);
        Assert.Contains("invalid name", e.Message);
    }

    [Fact]
    public void Saving_and_loading_leave_the_source_file_untouched()
    {
        using var dir = new TempDir();
        var src = dir.CreateFile("photos/źródło.jpg", 300_000, seed: 7);
        File.SetLastWriteTimeUtc(src, new DateTime(2020, 1, 2, 3, 4, 5, DateTimeKind.Utc));
        var before = TempDir.Snapshot(src);
        var p = ProjectEdits.AddSource(ModelGen.InitialProject(), 4000, 3000,
            new SourceFileRef(src) { Fingerprint = SourceFiles.ComputeFingerprint(src) }, out _);
        var file = dir.PathOf("p.pweave");
        ProjectFile.Save(p, file);
        var loaded = ProjectFile.Load(file);
        Assert.All(SourceFiles.CheckAll(loaded.Project), c => Assert.Equal(SourceFileState.Unchanged, c.State));
        Assert.Equal(before, TempDir.Snapshot(src));
        Assert.Equal(before.Sha256, p.Sources[0].File.Fingerprint!.Sha256);
    }

    [Fact]
    public void Save_replaces_the_file_atomically_and_leaves_no_temporary_files()
    {
        using var dir = new TempDir();
        var file = dir.PathOf("p.pweave");
        var p1 = ModelGen.InitialProject();
        var p2 = ProjectEdits.AddStripSet(p1, out _);
        ProjectFile.Save(p1, file);
        ProjectFile.Save(p2, file);
        Assert.Equal(p2, ProjectFile.Load(file).Project);
        Assert.Equal(new[] { file }, Directory.GetFiles(dir.Root));
    }

    [Fact]
    public void Failed_save_keeps_the_previous_file()
    {
        using var dir = new TempDir();
        var file = dir.PathOf("p.pweave");
        var good = ModelGen.InitialProject();
        ProjectFile.Save(good, file);
        var bytes = File.ReadAllBytes(file);
        var broken = good with { Ids = good.Ids with { NextSource = 0 } };
        broken = broken with { Sources = ValueList.Of(new Source(new SourceId(1), 10, 10, new SourceFileRef("/x"), SourceTransform.Default)) };
        var invalid = Assert.Throws<ProjectFileException>(() => ProjectFile.Save(broken, file));
        Assert.Equal(ProjectFileError.InvalidModel, invalid.Error);
        Assert.Equal(file, invalid.FilePath);
        Assert.NotEmpty(invalid.Details);
        Assert.Equal(bytes, File.ReadAllBytes(file));

        var e = Assert.Throws<ProjectFileException>(() => ProjectFile.Save(good, dir.PathOf("no-such-dir", "p.pweave")));
        Assert.Equal(ProjectFileError.WriteFailed, e.Error);
        Assert.Equal(new[] { file }, Directory.GetFiles(dir.Root));
    }

    [Fact]
    public void Save_refuses_to_overwrite_a_source_file()
    {
        using var dir = new TempDir();
        var src = dir.CreateFile("photos/a.jpg", 500);
        var before = TempDir.Snapshot(src);
        var p = ProjectEdits.AddSource(ModelGen.InitialProject(), 4000, 3000, new SourceFileRef(src), out _);
        var sameFile = Path.Combine(dir.Root, "photos", ".", "x", "..", "a.jpg");
        var targets = OperatingSystem.IsWindows() ? new[] { src, sameFile, src.ToUpperInvariant() } : [src, sameFile];

        foreach (var target in targets)
        {
            var e = Assert.Throws<ProjectFileException>(() => ProjectFile.Save(p, target));
            Assert.Equal(ProjectFileError.TargetIsSource, e.Error);
            Assert.Equal(before, TempDir.Snapshot(src));
        }
        Assert.Equal(new[] { src }, Directory.GetFiles(dir.Root, "*", SearchOption.AllDirectories));
        ProjectFile.Save(p, dir.PathOf("photos", "a.pweave"));
    }

    private static string ValidJson() => Encoding.UTF8.GetString(ProjectJson.Write(
        ProjectEdits.AddStripSet(ModelGen.InitialProject(), out _), Path.GetTempPath()));

    private static ProjectFileException LoadText(TempDir dir, string text)
    {
        var file = dir.PathOf("t.pweave");
        File.WriteAllText(file, text);
        return Assert.Throws<ProjectFileException>(() => ProjectFile.Load(file));
    }

    [Fact]
    public void Newer_schema_version_is_a_described_error()
    {
        using var dir = new TempDir();
        var e = LoadText(dir, ValidJson().Replace("\"schemaVersion\":1", "\"schemaVersion\":2"));
        Assert.Equal(ProjectFileError.NewerVersion, e.Error);
        Assert.Equal(2, e.FoundVersion);
        Assert.Contains("schema version 2", e.Message);
        Assert.Contains("up to 1", e.Message);
    }

    [Fact]
    public void Foreign_damaged_and_inconsistent_files_are_described_errors()
    {
        using var dir = new TempDir();
        var file = dir.PathOf("jpeg.pweave");
        File.WriteAllBytes(file, [0xFF, 0xD8, 0xFF, 0xE0, 0, 0x10]);
        Assert.Equal(ProjectFileError.NotProjectFile, Assert.Throws<ProjectFileException>(() => ProjectFile.Load(file)).Error);
        Assert.Equal(ProjectFileError.NotProjectFile, LoadText(dir, "{\"hello\":1}").Error);
        Assert.Equal(ProjectFileError.NotProjectFile, LoadText(dir, "").Error);

        var json = ValidJson();
        var truncated = LoadText(dir, json[..(json.Length / 2)]);
        Assert.Equal(ProjectFileError.Corrupt, truncated.Error);

        var mistyped = LoadText(dir, json.Replace("\"dpi\":300", "\"dpi\":\"300\""));
        Assert.Equal(ProjectFileError.Corrupt, mistyped.Error);
        Assert.Contains("$.canvas.dpi", mistyped.Message);

        var missing = LoadText(dir, json.Replace("\"colorSpace\":\"srgb\",", ""));
        Assert.Equal(ProjectFileError.Corrupt, missing.Error);
        Assert.Contains("colorSpace", missing.Message);

        var badPattern = LoadText(dir, json.Replace("\"type\":\"straight\"", "\"type\":\"zigzag\""));
        Assert.Contains("$.stripSets[0].geometry.type", badPattern.Message);

        // Well-formed but violates invariants: Validate() must run on load (with bypasses ProjectEdits).
        var invalid = LoadText(dir, json.Replace("\"entries\":[]", "\"entries\":[[7,1,8,2,0,1]]"));
        Assert.Equal(ProjectFileError.InvalidModel, invalid.Error);
        Assert.Contains("unknown set", invalid.Message);
        var hugeCanvas = LoadText(dir, json.Replace("\"widthPx\":4000,\"heightPx\":3000", "\"widthPx\":30001,\"heightPx\":3000"));
        Assert.Equal(ProjectFileError.InvalidModel, hugeCanvas.Error);

        var ids = "\"nextIds\":{\"source\":1,\"stripSet\":2,\"bezierStrip\":1}";
        Assert.Contains(ids, json);
        Assert.Contains("\"nextSequence\":1,", json);
        foreach (var counters in new[]
        {
            json.Replace("\"nextSequence\":1,", $"\"nextSequence\":{long.MaxValue},"),
            json.Replace("\"nextSequence\":1,", $"\"nextSequence\":{ProjectLimits.MaxNextSequence + 1},"),
            json.Replace("\"nextSequence\":1,", "\"nextSequence\":0,"),
            json.Replace(ids, "\"nextIds\":{\"source\":0,\"stripSet\":2,\"bezierStrip\":1}"),
            json.Replace(ids, "\"nextIds\":{\"source\":1,\"stripSet\":2,\"bezierStrip\":-5}"),
            json.Replace(ids, $"\"nextIds\":{{\"source\":1,\"stripSet\":{int.MaxValue},\"bezierStrip\":1}}"),
        })
        {
            var counter = LoadText(dir, counters);
            Assert.Equal(ProjectFileError.InvalidModel, counter.Error);
            Assert.Contains("Counter", counter.Message);
        }

        var notFound = Assert.Throws<ProjectFileException>(() => ProjectFile.Load(dir.PathOf("nope.pweave")));
        Assert.Equal(ProjectFileError.NotFound, notFound.Error);
    }
}
