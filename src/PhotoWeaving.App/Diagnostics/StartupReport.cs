using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;

namespace PhotoWeaving.App.Diagnostics;

/// <summary>
/// Startup report written by <c>--startup-report &lt;path&gt;</c>: one <c>key=value</c> pair per line, UTF-8 without BOM,
/// keys in insertion order, <c>result</c> first. Values are single-line (CR/LF replaced by spaces).
/// </summary>
public sealed class StartupReport
{
    public const string ResultOk = "ok";
    public const string ResultError = "error";
    public const string Unknown = "unknown";

    private readonly List<KeyValuePair<string, string>> _entries = [];

    public IReadOnlyList<KeyValuePair<string, string>> Entries => _entries;

    public string? this[string key] => _entries.FirstOrDefault(e => e.Key == key).Value;

    /// <summary>Adds or replaces a value; the original position of an existing key is kept.</summary>
    public StartupReport Set(string key, string? value)
    {
        string clean = Sanitize(value);
        int i = _entries.FindIndex(e => e.Key == key);
        if (i >= 0) _entries[i] = new(key, clean);
        else _entries.Add(new(key, clean));
        return this;
    }

    public StartupReport Set(string key, long value) => Set(key, value.ToString(CultureInfo.InvariantCulture));

    public StartupReport Set(string key, bool? value) => Set(key, value switch { true => "yes", false => "no", null => Unknown });

    /// <summary>A report with <c>result</c> first and the process/environment fields every run has.</summary>
    public static StartupReport Create(string result, bool softwareRequested)
    {
        var report = new StartupReport().Set("result", result);
        var assembly = typeof(StartupReport).Assembly;
        report.Set("version", assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
                              ?? assembly.GetName().Version?.ToString());
        report.Set("os", RuntimeInformation.OSDescription);
        report.Set("os_arch", RuntimeInformation.OSArchitecture.ToString());
        report.Set("runtime", RuntimeInformation.FrameworkDescription);
        report.Set("single_file", IsSingleFile(assembly));
        report.Set("render_requested", softwareRequested ? "software" : "gpu");
        return report;
    }

    /// <summary>Error report: exception type and message (inner exceptions appended to the message).</summary>
    public static StartupReport FromException(Exception exception, bool softwareRequested)
    {
        var message = new StringBuilder(exception.Message);
        for (var inner = exception.InnerException; inner is not null; inner = inner.InnerException)
            message.Append(" --> ").Append(inner.GetType().FullName).Append(": ").Append(inner.Message);
        return Create(ResultError, softwareRequested)
            .Set("error_type", exception.GetType().FullName)
            .Set("error_message", message.ToString());
    }

    public static StartupReport FromError(string type, string message, bool softwareRequested) =>
        Create(ResultError, softwareRequested).Set("error_type", type).Set("error_message", message);

    /// <summary>Culture fields: UI culture of the thread, language chosen by the localizer, formatting culture.</summary>
    public StartupReport SetCultures(CultureInfo uiCulture, CultureInfo appLanguage, CultureInfo formatCulture) =>
        Set("ui_culture", CultureName(uiCulture))
            .Set("ui_language", CultureName(appLanguage))
            .Set("format_culture", CultureName(formatCulture));

    public override string ToString()
    {
        var text = new StringBuilder();
        foreach (var (key, value) in _entries) text.Append(key).Append('=').Append(value).Append('\n');
        return text.ToString();
    }

    /// <summary>Writes through a temporary file and a rename, so a reader never sees half a report.</summary>
    public void WriteTo(string path)
    {
        string full = Path.GetFullPath(path);
        if (Path.GetDirectoryName(full) is { Length: > 0 } dir) Directory.CreateDirectory(dir);
        string temp = full + ".tmp";
        File.WriteAllText(temp, ToString(), new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        File.Move(temp, full, overwrite: true);
    }

    /// <summary>Parses the file format back (tests, tools). Lines without '=' are ignored.</summary>
    public static IReadOnlyDictionary<string, string> Parse(string text)
    {
        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (string line in text.Split('\n'))
        {
            int eq = line.IndexOf('=');
            if (eq > 0) values[line[..eq]] = line[(eq + 1)..].TrimEnd('\r');
        }
        return values;
    }

    // an assembly inside a single-file bundle reports an empty Location; that is exactly what is detected here
    [UnconditionalSuppressMessage("SingleFile", "IL3000", Justification = "Empty Location is the single-file signal.")]
    private static bool IsSingleFile(Assembly assembly) => string.IsNullOrEmpty(assembly.Location);

    private static string CultureName(CultureInfo culture) => culture.Name.Length == 0 ? "invariant" : culture.Name;

    private static string Sanitize(string? value) =>
        string.IsNullOrEmpty(value) ? Unknown : value.Replace("\r\n", " ").Replace('\r', ' ').Replace('\n', ' ').Trim();
}
