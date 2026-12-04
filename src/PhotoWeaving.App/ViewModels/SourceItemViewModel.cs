using System.Globalization;
using PhotoWeaving.App.Localization;
using PhotoWeaving.Core.Model;
using PhotoWeaving.Imaging.Import;
using PhotoWeaving.Imaging.Sources;

namespace PhotoWeaving.App.ViewModels;

/// <summary>What the sources panel shows for one source.</summary>
public enum SourceItemState
{
    /// <summary>The file is being compared with the fingerprint stored in the project.</summary>
    Checking,
    /// <summary>The proxy is being read from the cache or imported.</summary>
    Loading,
    /// <summary>Proxy available, pyramid queued.</summary>
    Proxy,
    /// <summary>Proxy available, pyramid being built (<see cref="SourceItemViewModel.BuildProgress"/>).</summary>
    Building,
    /// <summary>Pyramid ready: full resolution available.</summary>
    Ready,
    /// <summary>Works on the proxy only (<see cref="SourceItemViewModel.ProxyOnlyReason"/>).</summary>
    ProxyOnly,
    /// <summary>The file exists but cannot be read (<see cref="SourceItemViewModel.Error"/>).</summary>
    Failed,
    /// <summary>No file at the stored locations: relink it.</summary>
    Missing,
}

/// <summary>Warning shown on a source until the user acknowledges it.</summary>
public enum SourceWarning
{
    None,
    /// <summary>The file differs from the fingerprint saved in the project; the proxy was rebuilt.</summary>
    ChangedSinceSave,
    /// <summary>The file chosen for relinking has different content than the one saved in the project.</summary>
    RelinkedDifferentContent,
}

/// <summary>One row of the sources panel. Updated by <see cref="SourcesViewModel"/> on the UI thread.</summary>
public sealed class SourceItemViewModel : ObservableObject
{
    private string _path;
    private int _number;
    private SourceItemState _state = SourceItemState.Checking;
    private double _buildProgress;
    private ProxyOnlyReason _proxyOnlyReason;
    private long _missingBytes;
    private bool _proxyInMemory;
    private ImportErrorCode? _error;
    private SourceWarning _warning;
    private SourceThumbnail? _thumbnail;
    private WeakReference<ProxyImage>? _thumbnailProxy;
    private WorkingColorSpace _thumbnailSpace;

    internal SourceItemViewModel(SourceId id, string path, SourcesViewModel owner)
    {
        Id = id;
        _path = path;
        RelinkCommand = new AsyncRelayCommand(() => owner.RelinkAsync(this), () => CanRelink);
        AcknowledgeWarningCommand = new RelayCommand(() => owner.AcknowledgeWarning(this), () => HasWarning);
    }

    public SourceId Id { get; }

    public string Path
    {
        get => _path;
        internal set
        {
            if (!SetField(ref _path, value)) return;
            OnPropertyChanged(nameof(FileName));
            OnPropertyChanged(nameof(AccessibleName));
        }
    }

    public string FileName => System.IO.Path.GetFileName(_path);

    /// <summary>1-based position in the project's source list.</summary>
    public int Number
    {
        get => _number;
        internal set => SetField(ref _number, value);
    }

    public SourceItemState State
    {
        get => _state;
        internal set
        {
            if (!SetField(ref _state, value)) return;
            OnPropertyChanged(nameof(IsMissing));
            OnPropertyChanged(nameof(IsError));
            OnPropertyChanged(nameof(CanRelink));
            RelinkCommand.Refresh();
            RefreshTexts();
        }
    }

    public double BuildProgress
    {
        get => _buildProgress;
        internal set
        {
            if (SetField(ref _buildProgress, value)) RefreshTexts();
        }
    }

    public ProxyOnlyReason ProxyOnlyReason
    {
        get => _proxyOnlyReason;
        internal set
        {
            if (SetField(ref _proxyOnlyReason, value)) RefreshTexts();
        }
    }

    public long MissingBytes
    {
        get => _missingBytes;
        internal set
        {
            if (SetField(ref _missingBytes, value)) RefreshTexts();
        }
    }

    /// <summary>The proxy is held in RAM only, the cache cannot store it.</summary>
    public bool ProxyInMemory
    {
        get => _proxyInMemory;
        internal set
        {
            if (SetField(ref _proxyInMemory, value)) RefreshTexts();
        }
    }

    public ImportErrorCode? Error
    {
        get => _error;
        internal set
        {
            if (SetField(ref _error, value)) RefreshTexts();
        }
    }

    public SourceWarning Warning
    {
        get => _warning;
        internal set
        {
            if (!SetField(ref _warning, value)) return;
            OnPropertyChanged(nameof(HasWarning));
            AcknowledgeWarningCommand.Refresh();
            RefreshTexts();
        }
    }

    public bool IsMissing => _state == SourceItemState.Missing;
    public bool IsError => _state is SourceItemState.Missing or SourceItemState.Failed;
    public bool CanRelink => _state is SourceItemState.Missing or SourceItemState.Failed;
    public bool HasWarning => _warning != SourceWarning.None;

    public string StateText => _state switch
    {
        SourceItemState.Checking => Localizer.Instance["Source_State_Checking"],
        SourceItemState.Loading => Localizer.Instance["Source_State_Loading"],
        SourceItemState.Proxy => Localizer.Instance["Source_State_Proxy"],
        SourceItemState.Building => string.Format(CultureInfo.CurrentCulture,
            Localizer.Instance["Source_State_Building"], _buildProgress),
        SourceItemState.Ready => Localizer.Instance["Source_State_Ready"],
        SourceItemState.ProxyOnly => Localizer.Instance["Source_State_ProxyOnly"],
        SourceItemState.Failed => Localizer.Instance["Source_State_Failed"],
        _ => Localizer.Instance["Source_State_Missing"],
    };

    /// <summary>Why the state is what it is (tooltip and second line); empty when there is nothing to explain.</summary>
    public string DetailText => _state switch
    {
        SourceItemState.ProxyOnly => ProxyOnlyText(),
        SourceItemState.Failed => SourceTexts.ImportError(_error ?? ImportErrorCode.Inaccessible),
        SourceItemState.Missing => Localizer.Instance["Source_Detail_Missing"],
        _ when _proxyInMemory => Localizer.Instance["Source_Detail_ProxyInMemory"],
        _ => "",
    };

    /// <summary>Name read by screen readers: the row text (file name, state, explanation, warning).</summary>
    public string AccessibleName => string.Join(Localizer.Instance["List_Separator"],
        new[] { FileName, StateText, DetailText, WarningText }.Where(t => t.Length > 0));

    public string WarningText => _warning switch
    {
        SourceWarning.ChangedSinceSave => Localizer.Instance["Source_Warning_Changed"],
        SourceWarning.RelinkedDifferentContent => Localizer.Instance["Source_Warning_RelinkedDifferent"],
        _ => "",
    };

    /// <summary>Small picture of the source made from its proxy; null until the proxy is loaded.</summary>
    public SourceThumbnail? Thumbnail => _thumbnail;

    public AsyncRelayCommand RelinkCommand { get; }
    public RelayCommand AcknowledgeWarningCommand { get; }

    internal void Apply(SourceStatus status)
    {
        BuildProgress = status.BuildProgress;
        ProxyOnlyReason = status.ProxyOnlyReason;
        MissingBytes = status.MissingBytes;
        ProxyInMemory = status.ProxyInMemory;
        Error = status.Error;
        State = status.Stage switch
        {
            SourceStage.Loading => SourceItemState.Loading,
            SourceStage.Proxy => SourceItemState.Proxy,
            SourceStage.Building => SourceItemState.Building,
            SourceStage.Ready => SourceItemState.Ready,
            SourceStage.ProxyOnly => SourceItemState.ProxyOnly,
            _ => SourceItemState.Failed,
        };
    }

    /// <summary>
    /// Shows <paramref name="proxy"/> as the thumbnail (null: the placeholder). The proxy is only weakly referenced, to
    /// skip rebuilding the thumbnail while the same proxy stays loaded.
    /// </summary>
    internal void ShowThumbnailOf(ProxyImage? proxy, WorkingColorSpace space = WorkingColorSpace.Srgb)
    {
        if (proxy is not null && _thumbnail is not null && _thumbnailProxy is not null && _thumbnailSpace == space
            && _thumbnailProxy.TryGetTarget(out var shown) && ReferenceEquals(shown, proxy))
            return;
        var old = _thumbnail;
        _thumbnail = proxy is null ? null : SourceThumbnail.FromProxy(proxy, space);
        _thumbnailSpace = space;
        _thumbnailProxy = proxy is null ? null : new WeakReference<ProxyImage>(proxy);
        if (ReferenceEquals(old, _thumbnail)) return;
        OnPropertyChanged(nameof(Thumbnail));
        old?.Dispose();
    }

    internal void RefreshTexts()
    {
        OnPropertyChanged(nameof(StateText));
        OnPropertyChanged(nameof(DetailText));
        OnPropertyChanged(nameof(WarningText));
        OnPropertyChanged(nameof(AccessibleName));
    }

    private string ProxyOnlyText()
    {
        var reasons = new List<string>();
        var r = _proxyOnlyReason;
        if (r.HasFlag(ProxyOnlyReason.CacheLimit))
            reasons.Add(string.Format(CultureInfo.CurrentCulture, Localizer.Instance["Source_ProxyOnly_CacheLimit"],
                SourceTexts.Size(_missingBytes)));
        if (r.HasFlag(ProxyOnlyReason.DiskSpace))
            reasons.Add(string.Format(CultureInfo.CurrentCulture, Localizer.Instance["Source_ProxyOnly_DiskSpace"],
                SourceTexts.Size(_missingBytes)));
        if (r.HasFlag(ProxyOnlyReason.CacheUnavailable)) reasons.Add(Localizer.Instance["Source_ProxyOnly_CacheUnavailable"]);
        if (r.HasFlag(ProxyOnlyReason.SourceUnreadable)) reasons.Add(Localizer.Instance["Source_ProxyOnly_SourceUnreadable"]);
        if (r.HasFlag(ProxyOnlyReason.DamagedRepeatedly)) reasons.Add(Localizer.Instance["Source_ProxyOnly_Damaged"]);
        if (_proxyInMemory) reasons.Add(Localizer.Instance["Source_Detail_ProxyInMemory"]);
        return string.Join(" ", reasons);
    }
}

/// <summary>Localised texts shared by the source view models.</summary>
internal static class SourceTexts
{
    public static string ImportError(ImportErrorCode code) => code switch
    {
        ImportErrorCode.UnsupportedFormat => Localizer.Instance["Import_Error_UnsupportedFormat"],
        ImportErrorCode.Corrupt => Localizer.Instance["Import_Error_Corrupt"],
        ImportErrorCode.TooLarge => Localizer.Instance["Import_Error_TooLarge"],
        ImportErrorCode.Cmyk => Localizer.Instance["Import_Error_Cmyk"],
        _ => Localizer.Instance["Import_Error_Inaccessible"],
    };

    /// <summary>Binary sizes as Windows Explorer shows them (CacheSettings: "4 GB" is 4 GiB).</summary>
    public static string Size(long bytes)
    {
        const double MiB = 1 << 20, GiB = 1 << 30;
        return bytes >= GiB / 10
            ? string.Format(CultureInfo.CurrentCulture, Localizer.Instance["Size_GB"], bytes / GiB)
            : string.Format(CultureInfo.CurrentCulture, Localizer.Instance["Size_MB"], Math.Max(0, bytes) / MiB);
    }
}
