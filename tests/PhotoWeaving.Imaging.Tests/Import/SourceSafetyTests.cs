using PhotoWeaving.Core.Files;
using PhotoWeaving.Imaging.Import;

namespace PhotoWeaving.Imaging.Tests.Import;

/// <summary>Sources are only read; cancellation and progress.</summary>
public class SourceSafetyTests
{
    [Theory]
    [InlineData(SourceFormat.Jpeg)]
    [InlineData(SourceFormat.Png)]
    [InlineData(SourceFormat.WebP)]
    [InlineData(SourceFormat.Tiff)]
    public void Source_is_unchanged_and_polish_path_works(SourceFormat format)
    {
        using var dir = new TempDir("Zdjęcia źródłowe — ąćęłńóśźż ĄĆĘŁŃÓŚŹŻ");
        var generated = TestImages.WriteNoise(dir, "tmp", 3000, 2000, format);
        var path = dir.File("zażółć gęślą jaźń" + TestImages.Extension(format));
        File.Move(generated, path);
        var before = SourceFiles.ComputeFingerprint(path);
        var written = File.GetLastWriteTimeUtc(path);

        var result = SourceImporter.Import(path);

        Assert.Equal((3000, 2000), (result.Info.WidthPx, result.Info.HeightPx));
        Assert.Equal(before, SourceFiles.ComputeFingerprint(path));
        Assert.Equal(written, File.GetLastWriteTimeUtc(path));
        Assert.Equal([Path.GetFileName(path)], Directory.GetFiles(dir.Path).Select(Path.GetFileName));
        // Not held open after import: the file can be moved away (Windows would refuse an open handle).
        File.Move(path, path + ".moved");
    }

    [Fact]
    public void Read_only_source_imports()
    {
        using var dir = new TempDir();
        var path = TestImages.WriteNoise(dir, "ro", 800, 600, SourceFormat.Jpeg);
        File.SetAttributes(path, FileAttributes.ReadOnly);
        try
        {
            if (!OperatingSystem.IsWindows())
                File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.GroupRead | UnixFileMode.OtherRead);
            var before = SourceFiles.ComputeFingerprint(path);
            Assert.Equal(800, SourceImporter.Import(path).Info.WidthPx);
            Assert.Equal(before, SourceFiles.ComputeFingerprint(path));
        }
        finally
        {
            File.SetAttributes(path, FileAttributes.Normal);
        }
    }

    [Fact]
    public void Pre_cancelled_import_throws_operation_cancelled()
    {
        using var dir = new TempDir();
        var path = TestImages.WriteNoise(dir, "c", 400, 300, SourceFormat.Png);
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        Assert.ThrowsAny<OperationCanceledException>(() => SourceImporter.Import(path, cancel: cts.Token));
        Assert.ThrowsAny<OperationCanceledException>(() => SourceImporter.Inspect(path, cts.Token));
    }

    [Fact]
    public void Cancelling_during_decode_stops_the_import()
    {
        using var dir = new TempDir();
        var path = TestImages.WriteNoise(dir, "slow", 7000, 5000, SourceFormat.Png);
        using var cts = new CancellationTokenSource();
        var reports = 0;
        var progress = new InlineProgress(_ =>
        {
            if (Interlocked.Increment(ref reports) == 1) cts.Cancel();
        });
        Assert.ThrowsAny<OperationCanceledException>(() => SourceImporter.Import(path, progress, cts.Token));
        Assert.True(reports >= 1);
        // The importer is still usable afterwards.
        Assert.Equal(7000, SourceImporter.Import(path).Info.WidthPx);
    }

    [Fact]
    public void Progress_rises_to_one()
    {
        using var dir = new TempDir();
        var path = TestImages.WriteNoise(dir, "p", 4000, 3000, SourceFormat.Png);
        var values = new List<double>();
        var progress = new InlineProgress(v => { lock (values) values.Add(v); });
        SourceImporter.Import(path, progress);
        Assert.True(values.Count >= 2, $"only {values.Count} progress reports");
        Assert.All(values, v => Assert.InRange(v, 0.0, 1.0));
        Assert.Equal(1.0, values[^1]);
    }

    private sealed class InlineProgress(Action<double> report) : IProgress<double>
    {
        public void Report(double value) => report(value);
    }
}
