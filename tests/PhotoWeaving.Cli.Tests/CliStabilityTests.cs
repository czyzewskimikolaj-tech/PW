using System.Diagnostics;
using System.Globalization;
using PhotoWeaving.Cli.Commands;
using PhotoWeaving.Core.Files;
using Xunit.Abstractions;

namespace PhotoWeaving.Cli.Tests;

/// <summary>
/// Stability tests of the Cli: damaged project and source files, moved sources,
/// an interrupted export and repeated exports in a child process. Source files are never modified.
/// </summary>
public sealed class CliStabilityTests(ITestOutputHelper output)
{
    private CliResult Run(params string[] args) => CliRunner.Run(output, args);

    private string Scene(TempDir dir, params string[] options)
    {
        var r = Run(["scene", dir.File("scene"), .. options]);
        Assert.True(r.Code == ExitCodes.Ok, r.ToString());
        return r.Out.Trim();
    }

    private static string[] SourcesOf(string sceneDir) => Directory.GetFiles(sceneDir, "source*").Order(StringComparer.Ordinal).ToArray();

    private static string[] Sums(IEnumerable<string> files) => files.Select(TestImages.Sha256).ToArray();

    [Theory]
    [InlineData("empty")]
    [InlineData("truncated")]
    [InlineData("garbage")]
    [InlineData("not-json")]
    public void Damaged_project_file_exits_3_with_a_message_and_leaves_sources_untouched(string damage)
    {
        using var dir = new TempDir();
        var project = Scene(dir, "--size", "160x120");
        var sources = SourcesOf(dir.File("scene"));
        var sums = Sums(sources);
        var bytes = File.ReadAllBytes(project);
        switch (damage)
        {
            case "empty":
                File.WriteAllBytes(project, []);
                break;
            case "truncated":
                File.WriteAllBytes(project, bytes[..(bytes.Length / 2)]);
                break;
            case "garbage":
                for (var i = bytes.Length / 3; i < bytes.Length / 3 + 40; i++) bytes[i] = (byte)'#';
                File.WriteAllBytes(project, bytes);
                break;
            default:
                File.WriteAllBytes(project, [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0, 1, 2, 3]);
                break;
        }

        var target = dir.File("out.png");
        var r = Run("export", project, "--cache", dir.File("cache"), "--target", target);
        Assert.True(r.Code == ExitCodes.ProjectFile, r.ToString());
        Assert.Contains("Cannot open project", r.Err);
        Assert.Contains(Path.GetFileName(project), r.Err);
        Assert.False(File.Exists(target));
        Assert.Equal(sums, Sums(sources));
    }

    [Fact]
    public void Missing_project_file_exits_3()
    {
        using var dir = new TempDir();
        var r = Run("export", dir.File("none.pweave"), "--cache", dir.File("cache"), "--target", dir.File("out.png"));
        Assert.True(r.Code == ExitCodes.ProjectFile, r.ToString());
        Assert.Contains("NotFound", r.Err);
    }

    [Fact]
    public void Moved_source_exits_4_with_a_relink_hint_and_exports_with_source_option()
    {
        using var dir = new TempDir();
        var project = Scene(dir, "--size", "200x140", "--sources", "2");
        var id = ProjectFile.Load(project).Project.Sources[1].Id.Value;
        var original = dir.File("scene/source2.jpg");
        Directory.CreateDirectory(dir.File("elsewhere"));
        var moved = dir.File("elsewhere/renamed.jpg");
        File.Move(original, moved);
        var sums = Sums([dir.File("scene/source1.jpg"), moved]);
        var cache = dir.File("cache");

        var missing = Run("export", project, "--cache", cache, "--target", dir.File("a.png"));
        Assert.True(missing.Code == ExitCodes.Sources, missing.ToString());
        Assert.Contains("--source ID=PATH", missing.Err);
        Assert.Contains("source2.jpg", missing.Err);
        Assert.False(File.Exists(dir.File("a.png")));

        var relinked = Run("export", project, "--cache", cache, "--source", $"{id}={moved}", "--target", dir.File("b.png"));
        Assert.True(relinked.Code == ExitCodes.Ok, relinked.ToString());
        Assert.DoesNotContain("warning", relinked.Err);
        Assert.Equal((200, 140), (Inspect.Read(dir.File("b.png")).Width, Inspect.Read(dir.File("b.png")).Height));

        var wrongFile = Run("export", project, "--cache", cache, "--source", $"{id}={dir.File("elsewhere/none.jpg")}", "--target", dir.File("c.png"));
        Assert.Equal(ExitCodes.Sources, wrongFile.Code);
        var wrongId = Run("export", project, "--cache", cache, "--source", $"99={moved}", "--target", dir.File("c.png"));
        Assert.Equal(ExitCodes.Usage, wrongId.Code);
        Assert.Equal(sums, Sums([dir.File("scene/source1.jpg"), moved]));
    }

    [Fact]
    public void Project_folder_moved_as_a_whole_exports_through_relative_paths()
    {
        using var dir = new TempDir();
        var project = Scene(dir, "--size", "200x140", "--sources", "3", "--source-format", "png");
        var reference = dir.File("before.png");
        Assert.Equal(ExitCodes.Ok, Run("export", project, "--cache", dir.File("cache"), "--target", reference).Code);

        var movedDir = dir.File("moved-folder");
        Directory.Move(dir.File("scene"), movedDir);
        var sums = Sums(SourcesOf(movedDir));
        var after = dir.File("after.png");
        var r = Run("export", Path.Combine(movedDir, SceneGenerator.ProjectFileName), "--cache", dir.File("cache2"), "--target", after);
        Assert.True(r.Code == ExitCodes.Ok, r.ToString());
        Assert.DoesNotContain("warning", r.Err);
        Assert.Equal(Decoded.Load(reference).Samples, Decoded.Load(after).Samples);
        Assert.Equal(sums, Sums(SourcesOf(movedDir)));
    }

    [Theory]
    [InlineData("jpeg", ".jpg")]
    [InlineData("png", ".png")]
    [InlineData("tiff16", ".tif")]
    public void Truncated_source_file_exits_4_with_a_readable_message(string format, string extension)
    {
        using var dir = new TempDir();
        var project = Scene(dir, "--size", "240x160", "--sources", "2", "--source-format", format);
        var damaged = dir.File("scene/source2" + extension);
        var bytes = File.ReadAllBytes(damaged);
        File.WriteAllBytes(damaged, bytes[..(bytes.Length / 3)]);
        var sums = Sums(SourcesOf(dir.File("scene")));

        var target = dir.File("out.png");
        var r = Run("export", project, "--cache", dir.File("cache"), "--wait-timeout", "120", "--target", target);
        Assert.True(r.Code == ExitCodes.Sources, r.ToString());
        Assert.Contains("cannot be read", r.Err);
        Assert.Contains("source2" + extension, r.Err);
        Assert.DoesNotContain("Exception", r.Err);
        Assert.False(File.Exists(target));
        Assert.Equal(sums, Sums(SourcesOf(dir.File("scene"))));
    }

    [Fact]
    public void Cancelled_export_exits_130_keeps_the_old_target_and_leaves_no_part_files()
    {
        using var dir = new TempDir();
        var project = Scene(dir, "--size", "320x640", "--sources", "2");
        var sums = Sums(SourcesOf(dir.File("scene")));
        var target = dir.File("out.tif");
        var old = new byte[] { 1, 2, 3, 4, 5 };
        File.WriteAllBytes(target, old);

        using var cts = new CancellationTokenSource();
        var reports = 0;
        var progress = new Progress(v =>
        {
            Interlocked.Increment(ref reports);
            if (v >= 0.3) cts.Cancel();
        });
        var r = CliRunner.Run(output, cts.Token, progress, "export", project, "--cache", dir.File("cache"), "--band-height", "32",
            "--threads", "2", "--target", target, "--format", "tiff16", "--target", dir.File("small.png"), "--long-side", "200");
        Assert.True(r.Code == ExitCodes.Cancelled, r.ToString());
        Assert.True(cts.IsCancellationRequested);
        Assert.True(reports >= 2, $"progress reports: {reports}");
        Assert.Equal(old, File.ReadAllBytes(target));
        Assert.False(File.Exists(dir.File("small.png")));
        Assert.Empty(Directory.GetFiles(dir.Path, "*.part"));
        Assert.Equal(sums, Sums(SourcesOf(dir.File("scene"))));

        var again = Run("export", project, "--cache", dir.File("cache"), "--band-height", "32", "--target", target, "--format", "tiff16");
        Assert.True(again.Code == ExitCodes.Ok, again.ToString());
        Assert.Equal(new Inspect.Facts(320, 640, 4, 16, true, "srgb"), Inspect.Read(target));
    }

    [Fact]
    public void Repeated_exports_in_a_child_process_do_not_grow_the_rss_after_gc()
    {
        const long LimitMb = 64;
        using var dir = new TempDir();
        var project = Scene(dir, "--size", "600x400", "--sources", "3", "--source-format", "tiff16", "--source-alpha");
        var sums = Sums(SourcesOf(dir.File("scene")));
        var watch = Stopwatch.StartNew();
        var r = CliRunner.RunProcess(output, TimeSpan.FromMinutes(4), "export", project, "--cache", dir.File("cache"),
            "--repeat", "8", "--stats", "--band-height", "64",
            "--target", dir.File("full.tif"), "--format", "tiff16",
            "--target", dir.File("small.jpg"), "--long-side", "300", "--background", "white", "--profile", "adobergb",
            "--target", dir.File("full.webp"), "--format", "webp");
        output.WriteLine($"child process: {watch.Elapsed.TotalSeconds:F1} s");
        Assert.True(r.Code == ExitCodes.Ok, r.ToString());
        var stats = r.Lines("stats");
        Assert.Equal(8, stats.Count);
        // Same metric as LeakMeter (Imaging tests): RSS on Linux, private commit on Windows, where the
        // working set follows trimming by the OS rather than what the process holds.
        var metric = OperatingSystem.IsWindows() ? "private_after_mb" : "rss_after_mb";
        var rss = stats.Select(s => long.Parse(s[metric], CultureInfo.InvariantCulture)).ToArray();
        output.WriteLine($"{metric}: " + string.Join(", ", rss));
        Assert.True(rss[7] <= rss[2] + LimitMb, $"{metric} after GC grew from {rss[2]} MB (run 3) to {rss[7]} MB (run 8), limit +{LimitMb} MB");
        Assert.Equal(24, r.Out.Split('\n').Count(l => l.StartsWith("wrote ", StringComparison.Ordinal)));
        Assert.Empty(Directory.GetFiles(dir.Path, "*.part"));
        Assert.Equal(sums, Sums(SourcesOf(dir.File("scene"))));
    }

    private sealed class Progress(Action<double> report) : IProgress<double>
    {
        public void Report(double value) => report(value);
    }
}
