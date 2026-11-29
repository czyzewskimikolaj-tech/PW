using System.Globalization;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;

namespace PhotoWeaving.App.Diagnostics;

/// <summary>
/// Text log of unexpected errors in <c>Logs/errors.log</c> under the settings directory. Each entry: UTC time, kind,
/// application version, system and runtime, then the exception with its stack trace. No user or machine names; paths of
/// the user's files appear only inside exception messages. Above <see cref="MaxBytes"/> the file is moved to
/// <c>errors.log.1</c> (one previous file kept). Best effort: a failed write is reported by the return value, never thrown.
/// </summary>
public sealed class ErrorLog
{
    public const long MaxBytes = 1024 * 1024;

    private static readonly string Version =
        typeof(ErrorLog).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
        ?? typeof(ErrorLog).Assembly.GetName().Version?.ToString()
        ?? "?";

    private readonly object _gate = new();

    public ErrorLog(string settingsDirectory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(settingsDirectory);
        FilePath = Path.Combine(Path.GetFullPath(settingsDirectory), "Logs", "errors.log");
    }

    public string FilePath { get; }

    public bool TryWrite(string kind, Exception error) => TryWrite(kind, error.ToString());

    /// <summary>An entry whose details are already text (an error caught and formatted elsewhere).</summary>
    public bool TryWrite(string kind, string details)
    {
        try
        {
            var text = string.Create(CultureInfo.InvariantCulture,
                $"{DateTime.UtcNow:O} {kind} | PhotoWeaving {Version} | {RuntimeInformation.OSDescription} | {RuntimeInformation.FrameworkDescription}{Environment.NewLine}{details}{Environment.NewLine}{Environment.NewLine}");
            lock (_gate)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
                var file = new FileInfo(FilePath);
                if (file.Exists && file.Length > MaxBytes) File.Move(FilePath, FilePath + ".1", overwrite: true);
                File.AppendAllText(FilePath, text, Encoding.UTF8);
            }
            return true;
        }
        catch (Exception)
        {
            // The log runs while the application is failing; a log that cannot be written must not add an error.
            return false;
        }
    }
}
