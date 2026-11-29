using System.Text.RegularExpressions;
using PhotoWeaving.App.Diagnostics;
using PhotoWeaving.App.Localization;
using PhotoWeaving.App.ViewModels;
using PhotoWeaving.Core.Files;
using PhotoWeaving.Core.Model;
using PhotoWeaving.Export;
using PhotoWeaving.Imaging.Cache;
using PhotoWeaving.Imaging.Export;
using PhotoWeaving.Imaging.Import;
using PhotoWeaving.Imaging.Pyramid;

namespace PhotoWeaving.App.Tests;

/// <summary>Exceptions of Core and Imaging reach the user as resource texts in both languages, never as exception messages.</summary>
public sealed class ErrorTextsTests
{
    private const string Target = "/out/folder/photo-2048px.jpg";
    private const string SourcePath = "/in/holiday.tif";

    public static TheoryData<string, Exception, string?> ExportCases()
    {
        var diskFull = new IOException("no space", OperatingSystem.IsWindows() ? unchecked((int)0x80070070) : 28);
        var fingerprint = new SourceFingerprint(1, new string('0', 64));
        return new()
        {
            { "blocked", new ExportBlockedException([new ExportBlock(0, ExportBlockReason.TargetDirectoryMissing)]), null },
            { "not ready", new SourcesNotReadyException([new SourceId(1)], fullResolution: true), null },
            { "write", new ExportWriteException(Target, new IOException("sharing violation")), "photo-2048px.jpg" },
            { "encoder", new ExportWriteException(Target, new InvalidOperationException("vips save failed")), "photo-2048px.jpg" },
            { "denied", new ExportWriteException(Target, new UnauthorizedAccessException("denied")), "photo-2048px.jpg" },
            { "disk full", new ExportWriteException(Target, diskFull), "photo-2048px.jpg" },
            { "source", new ImportException(ImportErrorCode.Corrupt, SourcePath, "truncated"), "holiday.tif" },
            { "pyramid", new PyramidCorruptException("damaged"), null },
            { "cache entry", new CacheEntryCorruptException(new CacheKey(fingerprint, "pyramid")), null },
            { "cache write", new CacheWriteException(new CacheRefusal(CacheRefusalReason.StoreChanged)), null },
            { "data", new InvalidDataException("bad"), null },
            { "io", new IOException("device error"), null },
            { "unknown", new NotImplementedException("internal detail"), null },
        };
    }

    [Theory]
    [MemberData(nameof(ExportCases))]
    public void Export_failure_is_a_resource_text_in_both_languages(string name, Exception error, string? fileName) =>
        AssertLocalized(name, () => ErrorTexts.Export(error), fileName, error.Message);

    [Fact]
    public void Disk_full_denied_and_other_write_failures_have_different_texts() => Ui.Run(() =>
    {
        var texts = ExportCases().Select(c => (string)c[0]).Zip(ExportCases().Select(c => ErrorTexts.Export((Exception)c[1])))
            .Where(p => p.First is "write" or "denied" or "disk full").Select(p => p.Second).ToList();
        Assert.Equal(3, texts.Distinct().Count());
    });

    /// <summary>The encoder reports a full disk only as a general save error; the free space found then decides.</summary>
    [Fact]
    public void Encoder_failure_on_a_full_volume_has_the_disk_full_text() => Ui.Run(() =>
    {
        var diskFull = ExportCases().Single(c => (string)c[0] == "disk full")[1];
        var encoder = new ExportWriteException(Target, new InvalidOperationException("unable to call pngsave"), diskFull: true);
        Assert.Equal(ErrorTexts.Export((Exception)diskFull), ErrorTexts.Export(encoder));
    });

    [Fact]
    public void Unknown_export_failure_writes_its_type_to_the_error_log() => Ui.Run(() =>
    {
        var root = Directory.CreateTempSubdirectory("pw-errortexts-");
        var previous = ErrorTexts.Log;
        try
        {
            var log = new ErrorLog(root.FullName);
            ErrorTexts.Log = log;
            var text = ErrorTexts.Export(new NotImplementedException("internal detail"));
            Assert.Equal(Localizer.Instance["Export_Error_Failed"], text);
            Assert.Contains(typeof(NotImplementedException).FullName!, File.ReadAllText(log.FilePath));
        }
        finally
        {
            ErrorTexts.Log = previous;
            root.Delete(recursive: true);
        }
    });

    [Fact]
    public void Project_file_and_import_failures_are_resource_texts_in_both_languages()
    {
        foreach (var error in Enum.GetValues<ProjectFileError>())
        {
            var e = new ProjectFileException(error, "/p/name.pweave");
            AssertLocalized(error.ToString(), () => ProjectViewModel.ProjectFileText(e), null, e.Message);
        }
        foreach (var code in Enum.GetValues<ImportErrorCode>())
            AssertLocalized(code.ToString(), () => SourceTexts.ImportError(code), null, null);
    }

    private static void AssertLocalized(string name, Func<string> text, string? fileName, string? exceptionMessage) => Ui.Run(() =>
    {
        try
        {
            Localizer.Instance.SetCulture(Localizer.English);
            var english = text();
            Localizer.Instance.SetCulture(Localizer.Polish);
            var polish = text();
            foreach (var t in new[] { english, polish })
            {
                Assert.False(string.IsNullOrWhiteSpace(t), name);
                Assert.DoesNotMatch(new Regex(@"\[\w+\]"), t);
                if (fileName is not null) Assert.Contains(fileName, t);
                if (exceptionMessage is not null) Assert.DoesNotContain(exceptionMessage, t);
            }
            Assert.NotEqual(english, polish);
        }
        finally
        {
            Localizer.Instance.SetCulture(Localizer.English);
        }
    });
}
