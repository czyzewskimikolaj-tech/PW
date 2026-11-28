using System.ComponentModel;
using System.Globalization;
using System.Runtime.CompilerServices;
using PhotoWeaving.App.Localization;

namespace PhotoWeaving.App.ViewModels;

/// <summary>View commands the canvas carries out (<see cref="CanvasViewModel.ViewRequested"/>).</summary>
public enum CanvasViewRequest
{
    /// <summary>Whole canvas centred in the view.</summary>
    Fit,

    /// <summary>100 %: one canvas pixel per screen pixel, about the view centre.</summary>
    ActualSize,
}

/// <summary>
/// Canvas state for the status bar and menus: zoom, canvas size, render scale, cells still computed in the background.
/// Written by <see cref="CanvasView.PreviewCanvas"/> on the UI thread; <see cref="FitView"/> and <see cref="ActualSize"/>
/// ask the canvas to change its view.
/// </summary>
public sealed class CanvasViewModel : INotifyPropertyChanged, IDisposable
{
    private double _zoom = 1;
    private int _canvasWidthPx, _canvasHeightPx, _pendingCells;
    private double _renderScale = 1, _lastFrameMs;
    private bool _isInteracting, _isGpu, _disposed;
    private string? _lastError;

    public CanvasViewModel() => Localizer.Instance.CultureChanged += OnCultureChanged;

    public event PropertyChangedEventHandler? PropertyChanged;

    public event EventHandler<CanvasViewRequest>? ViewRequested;

    /// <summary>Screen pixels per canvas pixel (1 = 100 %).</summary>
    public double Zoom { get => _zoom; internal set { if (Set(ref _zoom, value)) Raise(nameof(ZoomText)); } }

    public int CanvasWidthPx { get => _canvasWidthPx; internal set { if (Set(ref _canvasWidthPx, value)) Raise(nameof(CanvasSizeText)); } }

    public int CanvasHeightPx { get => _canvasHeightPx; internal set { if (Set(ref _canvasHeightPx, value)) Raise(nameof(CanvasSizeText)); } }

    /// <summary>Pieces over the SkSL limit still computed in the background in the last frame.</summary>
    public int PendingCells
    {
        get => _pendingCells;
        internal set
        {
            if (!Set(ref _pendingCells, value)) return;
            Raise(nameof(PendingText));
            Raise(nameof(IsComputing));
        }
    }

    public bool IsComputing => _pendingCells > 0;

    /// <summary>Render scale of the last frame (1.0 at rest, lower in motion).</summary>
    public double RenderScale { get => _renderScale; internal set => Set(ref _renderScale, value); }

    public bool IsInteracting { get => _isInteracting; internal set => Set(ref _isInteracting, value); }

    /// <summary>CPU time of the last frame (GPU frames in motion include a synchronous flush).</summary>
    public double LastFrameMilliseconds { get => _lastFrameMs; internal set => Set(ref _lastFrameMs, value); }

    /// <summary>The last frame was drawn on the GPU (false: raster, e.g. <c>--software</c>).</summary>
    public bool IsGpu { get => _isGpu; internal set => Set(ref _isGpu, value); }

    /// <summary>Last preview failure (diagnostics; the canvas keeps the background).</summary>
    public string? LastError { get => _lastError; internal set => Set(ref _lastError, value); }

    public string ZoomText => string.Format(CultureInfo.CurrentCulture, Localizer.Instance["Canvas_ZoomFormat"], _zoom * 100);

    public string CanvasSizeText => _canvasWidthPx <= 0
        ? ""
        : string.Format(CultureInfo.CurrentCulture, Localizer.Instance["Canvas_SizeFormat"], _canvasWidthPx, _canvasHeightPx);

    /// <summary>Status bar indicator; empty when nothing is computed in the background.</summary>
    public string PendingText => _pendingCells <= 0
        ? ""
        : string.Format(CultureInfo.CurrentCulture, Localizer.Instance["Canvas_PendingFormat"], _pendingCells);

    public void FitView() => ViewRequested?.Invoke(this, CanvasViewRequest.Fit);

    public void ActualSize() => ViewRequested?.Invoke(this, CanvasViewRequest.ActualSize);

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Localizer.Instance.CultureChanged -= OnCultureChanged;
    }

    private void OnCultureChanged(object? sender, EventArgs e)
    {
        Raise(nameof(ZoomText));
        Raise(nameof(CanvasSizeText));
        Raise(nameof(PendingText));
    }

    private bool Set<T>(ref T field, T value, [CallerMemberName] string? name = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return false;
        field = value;
        Raise(name!);
        return true;
    }

    private void Raise(string name) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}
