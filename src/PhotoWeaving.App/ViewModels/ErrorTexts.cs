using System.Diagnostics;
using System.Globalization;
using PhotoWeaving.App.Diagnostics;
using PhotoWeaving.App.Localization;
using PhotoWeaving.Export;
using PhotoWeaving.Imaging.Cache;
using PhotoWeaving.Imaging.Export;
using PhotoWeaving.Imaging.Import;
using PhotoWeaving.Imaging.Pyramid;

namespace PhotoWeaving.App.ViewModels;

/// <summary>
/// User texts for exceptions of Core and Imaging, in the current language. Exception messages are never shown: they are
/// English and may name internals. A failure without a known type gets a general text, and its type and stack trace go
/// to <see cref="Log"/>.
/// </summary>
internal static class ErrorTexts
{
    private const int WindowsDiskFull = 0x70;
    private const int WindowsHandleDiskFull = 0x27;
    private const int UnixNoSpace = 28;

    /// <summary>Log of unexpected failures; set by the application at start, null in tests that do not need it.</summary>
    public static ErrorLog? Log { get; set; }

    /// <summary>Why an export run failed.</summary>
    public static string Export(Exception e) => e switch
    {
        ExportBlockedException => Localizer.Instance["Export_Error_Blocked"],
        SourcesNotReadyException => Localizer.Instance["Export_Error_SourcesNotReady"],
        ExportWriteException w => Format(w.DiskFull ? "Export_Error_DiskFull" : WriteKey(w.InnerException), FileName(w.Path)),
        ImportException i => Format("Export_Error_SourceRead", FileName(i.Path), SourceTexts.ImportError(i.Code)),
        PyramidCorruptException or CacheEntryCorruptException or CacheWriteException or InvalidDataException =>
            Localizer.Instance["Export_Error_SourceData"],
        IOException or UnauthorizedAccessException => Localizer.Instance["Export_Error_Write"],
        _ => Unexpected("export", e, "Export_Error_Failed"),
    };

    /// <summary>General text for <paramref name="key"/>; the failure is written to the log with <paramref name="kind"/>.</summary>
    public static string Unexpected(string kind, Exception e, string key)
    {
        Trace.TraceError($"Unexpected {kind} failure: {e.GetType().FullName}");
        Log?.TryWrite(kind, e);
        return Localizer.Instance[key];
    }

    private static string WriteKey(Exception? inner) => inner switch
    {
        UnauthorizedAccessException => "Export_Error_WriteDenied",
        IOException io when IsDiskFull(io) => "Export_Error_DiskFull",
        _ => "Export_Error_WriteFile",
    };

    private static bool IsDiskFull(IOException e) => OperatingSystem.IsWindows()
        ? (e.HResult & 0xFFFF) is WindowsDiskFull or WindowsHandleDiskFull
        : e.HResult == UnixNoSpace;

    private static string FileName(string path) => Path.GetFileName(path) is { Length: > 0 } name ? name : path;

    private static string Format(string key, params object[] args) =>
        string.Format(CultureInfo.CurrentCulture, Localizer.Instance[key], args);
}
