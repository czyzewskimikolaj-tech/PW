using System.Text.Json;
using System.Text.Json.Serialization;
using PhotoWeaving.Imaging.Cache;

namespace PhotoWeaving.App.ViewModels;

/// <summary>
/// User settings of the application (not of a project). Defaults: cache limit 4 GB and the recovery directory,
/// both under <c>%LOCALAPPDATA%\PhotoWeaving</c>.
/// </summary>
public sealed record AppSettings
{
    public required string CacheDirectory { get; init; }
    public long CacheLimitBytes { get; init; } = CacheSettings.DefaultLimitBytes;
    public required string RecoveryDirectory { get; init; }
    /// <summary>Last saved or opened project; its recovery file is offered at start.</summary>
    public string? LastProjectPath { get; init; }
    /// <summary>Interface language chosen in the menu (<c>en</c> or <c>pl</c>); <c>null</c> follows the system language.</summary>
    public string? Language { get; init; }

    public static string DefaultRoot =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData,
            Environment.SpecialFolderOption.DoNotVerify), "PhotoWeaving");

    public static AppSettings Defaults(string root) => new()
    {
        CacheDirectory = Path.Combine(root, "Cache"),
        RecoveryDirectory = Path.Combine(root, "Recovery"),
    };

    public CacheSettings ToCacheSettings() => new(CacheDirectory, CacheLimitBytes);
}

/// <summary>Reads and writes <see cref="AppSettings"/> as JSON; a missing or unreadable file gives the defaults.</summary>
public sealed class SettingsStore(string root)
{
    private static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    public string FilePath { get; } = Path.Combine(root, "settings.json");

    public AppSettings Load()
    {
        var defaults = AppSettings.Defaults(root);
        try
        {
            if (!File.Exists(FilePath)) return defaults;
            var stored = JsonSerializer.Deserialize<StoredSettings>(File.ReadAllBytes(FilePath), Json);
            if (stored is null) return defaults;
            return defaults with
            {
                CacheDirectory = string.IsNullOrWhiteSpace(stored.CacheDirectory) ? defaults.CacheDirectory : stored.CacheDirectory,
                CacheLimitBytes = stored.CacheLimitBytes is > 0 ? stored.CacheLimitBytes.Value : defaults.CacheLimitBytes,
                LastProjectPath = stored.LastProjectPath,
                Language = stored.Language,
            };
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException)
        {
            return defaults;
        }
    }

    /// <summary>Best effort: a failed write keeps the previous file and the settings stay in memory.</summary>
    public bool Save(AppSettings settings)
    {
        var stored = new StoredSettings(settings.CacheDirectory, settings.CacheLimitBytes, settings.LastProjectPath,
            settings.Language);
        var temp = FilePath + ".tmp";
        try
        {
            Directory.CreateDirectory(root);
            File.WriteAllBytes(temp, JsonSerializer.SerializeToUtf8Bytes(stored, Json));
            File.Move(temp, FilePath, overwrite: true);
            return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private sealed record StoredSettings(string? CacheDirectory, long? CacheLimitBytes, string? LastProjectPath,
        string? Language = null);
}
