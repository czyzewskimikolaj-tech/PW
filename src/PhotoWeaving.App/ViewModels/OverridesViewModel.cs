using System.Globalization;
using PhotoWeaving.App.Localization;
using PhotoWeaving.Core.Model;

namespace PhotoWeaving.App.ViewModels;

/// <summary>
/// Brush section of the right panel: brush mode „góra”/„dół”, radius, number of manual overrides and
/// „Wyczyść poprawki”. Shown while the Brush tool is active (<see cref="IsShown"/>).
/// </summary>
// The section is shown only with the Brush tool; clearing is one undo step, no confirmation.
public sealed class OverridesViewModel : ObservableObject, IDisposable
{
    public const double MinRadiusDip = 4;
    public const double MaxRadiusDip = 80;
    public const double DefaultRadiusDip = 16;

    private readonly ProjectViewModel _project;
    private BrushMode _mode = BrushMode.Up;
    private double _radiusDip = DefaultRadiusDip;
    private RelayCommand? _resetRadius;
    private bool _isShown;
    private int _count;
    private bool _disposed;

    public OverridesViewModel(ProjectViewModel project)
    {
        _project = project ?? throw new ArgumentNullException(nameof(project));
        ClearCommand = new RelayCommand(Clear, () => _count > 0);
        _project.ProjectChanged += OnProjectChanged;
        Localizer.Instance.CultureChanged += OnCultureChanged;
        _count = _project.Project.Overrides.Entries.Count;
    }

    /// <summary>Brush result for the active set: its strip on top (<see cref="BrushMode.Up"/>) or below.</summary>
    public BrushMode Mode
    {
        get => _mode;
        set
        {
            if (!Enum.IsDefined(value)) throw new ArgumentOutOfRangeException(nameof(value));
            if (!SetField(ref _mode, value)) return;
            OnPropertyChanged(nameof(IsUp));
            OnPropertyChanged(nameof(IsDown));
        }
    }

    public bool IsUp
    {
        get => _mode == BrushMode.Up;
        set { if (value) Mode = BrushMode.Up; else OnPropertyChanged(); }
    }

    public bool IsDown
    {
        get => _mode == BrushMode.Down;
        set { if (value) Mode = BrushMode.Down; else OnPropertyChanged(); }
    }

    /// <summary>X: swaps „góra” and „dół”.</summary>
    public void ToggleMode() => Mode = _mode == BrushMode.Up ? BrushMode.Down : BrushMode.Up;

    /// <summary>Brush radius on screen, DIP.</summary>
    public double RadiusDip
    {
        get => _radiusDip;
        set
        {
            if (!double.IsFinite(value)) return;
            if (SetField(ref _radiusDip, Math.Clamp(Math.Round(value), MinRadiusDip, MaxRadiusDip))) OnPropertyChanged(nameof(RadiusText));
        }
    }

    /// <summary>Double click on the radius slider: back to <see cref="DefaultRadiusDip"/>.</summary>
    public RelayCommand ResetRadiusCommand => _resetRadius ??= new RelayCommand(() => RadiusDip = DefaultRadiusDip);

    public string RadiusText => _radiusDip.ToString("0", CultureInfo.CurrentCulture);

    /// <summary>The Brush tool is active.</summary>
    public bool IsShown
    {
        get => _isShown;
        set => SetField(ref _isShown, value);
    }

    /// <summary>Stored manual overrides, also of pairs outside the canvas.</summary>
    public int Count => _count;

    public string CountText => string.Format(CultureInfo.CurrentCulture, Localizer.Instance["Overrides_Count"], _count);

    public RelayCommand ClearCommand { get; }

    /// <summary>„Wyczyść poprawki”: one undo step.</summary>
    public void Clear()
    {
        if (_count > 0) _project.ApplyEdit(ProjectEdits.ClearOverrides);
    }

    private void OnProjectChanged(object? sender, ProjectChangedEventArgs e)
    {
        var count = _project.Project.Overrides.Entries.Count;
        if (count == _count) return;
        _count = count;
        OnPropertyChanged(nameof(Count));
        OnPropertyChanged(nameof(CountText));
        ClearCommand.Refresh();
    }

    private void OnCultureChanged(object? sender, EventArgs e)
    {
        OnPropertyChanged(nameof(CountText));
        OnPropertyChanged(nameof(RadiusText));
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _project.ProjectChanged -= OnProjectChanged;
        Localizer.Instance.CultureChanged -= OnCultureChanged;
    }
}
