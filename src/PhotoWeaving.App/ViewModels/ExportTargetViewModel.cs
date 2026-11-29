using System.Globalization;
using PhotoWeaving.App.Localization;
using PhotoWeaving.Core.Model;
using PhotoWeaving.Imaging.Export;

namespace PhotoWeaving.App.ViewModels;

/// <summary>
/// One output file of the export dialog: full resolution or a downscaled version (longer side), format, quality, profile and
/// background. JPEG always uses the background (it has no alpha); the other formats keep alpha unless a background is chosen.
/// The file name is assigned by <see cref="ExportViewModel"/>, so names of one export never collide.
/// </summary>
public sealed class ExportTargetViewModel : ObservableObject
{
    public const int DefaultQuality = 90;

    private readonly Action _changed;
    private ExportFormat _format;
    private bool _isFullResolution;
    private int _longSidePx;
    private int _quality = DefaultQuality;
    private WorkingColorSpace _profile;
    private bool _useBackground;
    private bool _backgroundAutomatic;
    private ColorRgb8 _background = new(255, 255, 255);
    private string _fileName = "";
    private string _path = "";
    private bool _fileExists;
    private int _outputWidth;
    private int _outputHeight;

    internal ExportTargetViewModel(Action changed, ExportFormat format, int? longSidePx, WorkingColorSpace profile)
    {
        _changed = changed;
        _format = format;
        _isFullResolution = longSidePx is null;
        _longSidePx = longSidePx ?? 0;
        _profile = profile;
        _useBackground = format == ExportFormat.Jpeg;
        _backgroundAutomatic = _useBackground;
    }

    public static IReadOnlyList<ExportFormat> Formats { get; } = Enum.GetValues<ExportFormat>();

    public static IReadOnlyList<WorkingColorSpace> Profiles { get; } = [WorkingColorSpace.Srgb, WorkingColorSpace.AdobeRgb];

    public ExportFormat Format
    {
        get => _format;
        set
        {
            var useBackground = _useBackground;
            if (!SetField(ref _format, value)) return;
            if (value == ExportFormat.Jpeg && !_useBackground)
            {
                _useBackground = true;
                _backgroundAutomatic = true;
            }
            else if (value != ExportFormat.Jpeg && _backgroundAutomatic)
            {
                _useBackground = false;
                _backgroundAutomatic = false;
            }

            if (_useBackground != useBackground) OnPropertyChanged(nameof(UseBackground));
            OnPropertyChanged(nameof(UsesQuality));
            OnPropertyChanged(nameof(BackgroundRequired));
            OnPropertyChanged(nameof(HasBackground));
            OnPropertyChanged(nameof(KeepsAlpha));
            OnPropertyChanged(nameof(FormatText));
            _changed();
        }
    }

    public bool IsFullResolution
    {
        get => _isFullResolution;
        set
        {
            if (SetField(ref _isFullResolution, value)) _changed();
        }
    }

    /// <summary>Longer side of a downscaled version; ignored at full resolution.</summary>
    public int LongSidePx
    {
        get => _longSidePx;
        set
        {
            if (SetField(ref _longSidePx, value)) _changed();
        }
    }

    /// <summary>1–100, used by JPEG and lossy WebP.</summary>
    public int Quality
    {
        get => _quality;
        set
        {
            if (SetField(ref _quality, value)) _changed();
        }
    }

    public bool UsesQuality => _format is ExportFormat.Jpeg or ExportFormat.WebPLossy;

    public WorkingColorSpace Profile
    {
        get => _profile;
        set
        {
            if (SetField(ref _profile, value)) _changed();
        }
    }

    /// <summary>JPEG has no alpha, so its background cannot be switched off.</summary>
    public bool BackgroundRequired => _format == ExportFormat.Jpeg;

    /// <summary>
    /// Background chosen for a format with alpha; JPEG uses the background regardless. A background switched on only
    /// because the format was JPEG is switched off again when the format changes to one with alpha; a background the user
    /// chose stays.
    /// </summary>
    public bool UseBackground
    {
        get => _useBackground;
        set
        {
            _backgroundAutomatic = false;
            if (!SetField(ref _useBackground, value)) return;
            OnPropertyChanged(nameof(HasBackground));
            OnPropertyChanged(nameof(KeepsAlpha));
            _changed();
        }
    }

    public bool HasBackground => BackgroundRequired || _useBackground;

    public bool KeepsAlpha => !HasBackground;

    /// <summary>Background colour, encoded in the export's working space.</summary>
    public ColorRgb8 BackgroundColor
    {
        get => _background;
        set
        {
            if (!SetField(ref _background, value)) return;
            OnPropertyChanged(nameof(BackgroundHex));
            _changed();
        }
    }

    /// <summary><c>#RRGGBB</c>; text that does not parse is ignored.</summary>
    public string BackgroundHex
    {
        get => BackgroundEditorViewModel.Format(_background);
        set
        {
            if (BackgroundEditorViewModel.TryParse(value, out var color)) BackgroundColor = color;
            else OnPropertyChanged();
        }
    }

    public string FormatText => ExportTexts.Format(_format);

    /// <summary>Name of the file in the export folder.</summary>
    public string FileName
    {
        get => _fileName;
        private set => SetField(ref _fileName, value);
    }

    public string Path
    {
        get => _path;
        private set => SetField(ref _path, value);
    }

    /// <summary>A file with <see cref="Path"/> exists and would be replaced.</summary>
    public bool FileExists
    {
        get => _fileExists;
        private set => SetField(ref _fileExists, value);
    }

    public int OutputWidth
    {
        get => _outputWidth;
        private set => SetField(ref _outputWidth, value);
    }

    public int OutputHeight
    {
        get => _outputHeight;
        private set => SetField(ref _outputHeight, value);
    }

    /// <summary>Format and output size, e.g. "PNG, 6000 × 4000 px"; identifies the target in block reasons.</summary>
    public string Label => string.Format(CultureInfo.CurrentCulture, Localizer.Instance["Export_Target_Label"],
        FormatText, _outputWidth, _outputHeight);

    public ExportTarget ToTarget() => new(_path, _format, _profile,
        _isFullResolution ? null : _longSidePx, _quality,
        HasBackground ? new ExportBackground(_background.R / 255.0, _background.G / 255.0, _background.B / 255.0) : null);

    /// <summary>File extension of a format, with the dot.</summary>
    public static string Extension(ExportFormat format) => format switch
    {
        ExportFormat.Jpeg => ".jpg",
        ExportFormat.Png => ".png",
        ExportFormat.WebPLossy or ExportFormat.WebPLossless => ".webp",
        _ => ".tif",
    };

    internal void Assign(string fileName, string path, bool exists, (int Width, int Height) size)
    {
        FileName = fileName;
        Path = path;
        FileExists = exists;
        OutputWidth = size.Width;
        OutputHeight = size.Height;
        OnPropertyChanged(nameof(Label));
    }

    internal void RefreshTexts()
    {
        OnPropertyChanged(nameof(FormatText));
        OnPropertyChanged(nameof(Label));
    }
}
