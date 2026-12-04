using System.Globalization;
using PhotoWeaving.App.Localization;

namespace PhotoWeaving.App.ViewModels;

public enum CacheLimitUnit
{
    Megabytes,
    Gigabytes,
}

/// <summary>
/// Cache folder and size limit being edited; <see cref="Apply"/> hands both to <see cref="ProjectViewModel.ApplyCacheSettings"/>
/// at once. Nothing changes until then.
/// </summary>
public sealed class CacheSettingsViewModel : ObservableObject
{
    private const long MiB = 1L << 20;
    private const long GiB = 1L << 30;

    private readonly ProjectViewModel _owner;
    private readonly IProjectDialogs _dialogs;
    private string _directory;
    private decimal? _limit;
    private CacheLimitUnit _unit;

    internal CacheSettingsViewModel(ProjectViewModel owner, IProjectDialogs dialogs)
    {
        _owner = owner;
        _dialogs = dialogs;
        _directory = owner.Settings.CacheDirectory;
        var bytes = owner.Settings.CacheLimitBytes;
        _unit = bytes % GiB == 0 ? CacheLimitUnit.Gigabytes : CacheLimitUnit.Megabytes;
        _limit = _unit == CacheLimitUnit.Gigabytes ? bytes / GiB : Math.Round((decimal)bytes / MiB, 1);
        PickDirectoryCommand = new AsyncRelayCommand(PickDirectoryAsync);
        ClearUnusedCommand = new AsyncRelayCommand(ClearUnusedAsync);
    }

    public static IReadOnlyList<CacheLimitUnit> Units { get; } = [CacheLimitUnit.Megabytes, CacheLimitUnit.Gigabytes];

    public string Directory
    {
        get => _directory;
        set
        {
            if (SetField(ref _directory, value)) OnValidityChanged();
        }
    }

    /// <summary>Limit in <see cref="Unit"/>.</summary>
    public decimal? Limit
    {
        get => _limit;
        set
        {
            if (SetField(ref _limit, value)) OnValidityChanged();
        }
    }

    public CacheLimitUnit Unit
    {
        get => _unit;
        set
        {
            if (SetField(ref _unit, value)) OnValidityChanged();
        }
    }

    /// <summary>Limit in bytes; null when the limit is missing or not positive. A limit past the largest size is capped.</summary>
    public long? LimitBytes => _limit is > 0 and var l ? Bytes(l, _unit == CacheLimitUnit.Gigabytes ? GiB : MiB) : null;

    private const long MaxLimitBytes = long.MaxValue / 2;

    // Compared before multiplying: the product of a very large entry would not fit in a decimal.
    private static long Bytes(decimal amount, long unit) =>
        amount >= (decimal)MaxLimitBytes / unit ? MaxLimitBytes : (long)Math.Round(amount * unit);

    /// <summary>Why the settings cannot be applied; null when they can.</summary>
    public string? ErrorText => _directory.Trim().Length == 0 || !Path.IsPathFullyQualified(_directory.Trim())
        ? Localizer.Instance["CacheSettings_Error_Folder"]
        : LimitBytes is null ? Localizer.Instance["CacheSettings_Error_Limit"] : null;

    public bool CanApply => ErrorText is null;

    /// <summary>Re-reads the texts after a language switch.</summary>
    public void RefreshTexts()
    {
        OnPropertyChanged(nameof(ErrorText));
        OnPropertyChanged(nameof(UsageText));
        OnPropertyChanged(nameof(ClearedText));
    }

    /// <summary>Usage of the cache now, as in the status bar.</summary>
    public string UsageText => string.Format(CultureInfo.CurrentCulture, Localizer.Instance["CacheSettings_Usage"],
        _owner.Sources.CacheUsageText);

    public AsyncRelayCommand PickDirectoryCommand { get; }

    /// <summary>
    /// After confirmation deletes the cache files the open project does not use, in the current cache folder (not the
    /// folder being edited); the files of the open project stay.
    /// </summary>
    public AsyncRelayCommand ClearUnusedCommand { get; }

    private long? _clearedBytes;

    /// <summary>What the last clearing freed; null before the first one.</summary>
    public string? ClearedText => _clearedBytes is { } bytes
        ? string.Format(CultureInfo.CurrentCulture, Localizer.Instance["CacheSettings_Cleared"], SourceTexts.Size(bytes))
        : null;

    private async Task ClearUnusedAsync()
    {
        if (!await _dialogs.ConfirmClearUnusedCacheAsync()) return;
        _clearedBytes = _owner.ClearUnusedCache();
        OnPropertyChanged(nameof(UsageText));
        OnPropertyChanged(nameof(ClearedText));
    }

    /// <summary>Applies the folder and the limit; false when <see cref="ErrorText"/> is set.</summary>
    public bool Apply()
    {
        if (LimitBytes is not { } bytes || !CanApply) return false;
        _owner.ApplyCacheSettings(Path.GetFullPath(_directory.Trim()), bytes);
        return true;
    }

    public static string UnitText(CacheLimitUnit unit) =>
        Localizer.Instance[unit == CacheLimitUnit.Gigabytes ? "CacheSettings_Unit_GB" : "CacheSettings_Unit_MB"];

    private async Task PickDirectoryAsync()
    {
        var picked = await _dialogs.PickCacheDirectoryAsync(_directory);
        if (picked is not null) Directory = Path.GetFullPath(picked);
    }

    private void OnValidityChanged()
    {
        OnPropertyChanged(nameof(LimitBytes));
        OnPropertyChanged(nameof(ErrorText));
        OnPropertyChanged(nameof(CanApply));
    }
}
