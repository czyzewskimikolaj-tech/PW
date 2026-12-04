using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Threading;
using PhotoWeaving.App.Diagnostics;
using PhotoWeaving.App.ViewModels;
using PhotoWeaving.Core.Model;
using PhotoWeaving.Render.Sources;
using PhotoWeaving.Render.Preview;
using ProjectCanvas = PhotoWeaving.Core.Model.Canvas;

namespace PhotoWeaving.App.CanvasView;

/// <summary>
/// The canvas: GPU preview of the scene (raster without GPU or with <c>--software</c>) on the darkest surface, a
/// checkerboard under a transparent background. Wheel = zoom about the cursor; middle button or Space + left button
/// drag = pan. Motion (pan, wheel, and tools through <see cref="BeginInteraction"/>/<see cref="EndInteraction"/>)
/// renders at the reduced scale of <see cref="MotionScalePolicy"/>; the frame after it is full scale.
/// View values are in device pixels (DIP × render scaling); 100 % = one canvas pixel per device pixel.
/// With a <see cref="Tool"/> the left button, wheel with modifiers and keys (while focused) go to it and its overlay is
/// drawn over the preview.
/// </summary>
public sealed class PreviewCanvas : Control, ICanvasViewport
{
    public static readonly StyledProperty<ICanvasSceneSource?> SceneProperty =
        AvaloniaProperty.Register<PreviewCanvas, ICanvasSceneSource?>(nameof(Scene));

    /// <summary>Colour of tool overlays (lines, handles); null = the theme accent. Set by the edit mode styles.</summary>
    public static readonly StyledProperty<IBrush?> OverlayAccentProperty =
        AvaloniaProperty.Register<PreviewCanvas, IBrush?>(nameof(OverlayAccent));

    /// <summary>Zoom of one wheel notch.</summary>
    public const double WheelZoomStep = 1.2;

    public const double MaxZoom = 32;

    /// <summary>Free space around the canvas in "Fit view" (DIP).</summary>
    public const double FitMarginDip = 16;

    /// <summary>Checkerboard square (DIP).</summary>
    public const double CheckerDip = 8;

    /// <summary>Wheel zooming counts as motion until this long after the last notch.</summary>
    public static readonly TimeSpan WheelSettle = TimeSpan.FromMilliseconds(200);

    private CanvasRenderHost _host = null!;
    private Func<bool?>? _gpuProbe;
    private readonly MotionScalePolicy _policy = new();
    private readonly DispatcherTimer _wheelTimer;
    private ICanvasSceneSource? _scene;
    private ProjectCanvas? _canvasSize;
    private int _stripSets;
    private double _zoom = 1, _panX, _panY;
    private bool _fitMode = true, _hasView;
    private int _interactions;
    private bool _wheelMotion, _spaceHeld, _panning;
    private Point _panLast;
    private IPointer? _panPointer;
    private TopLevel? _topLevel;
    private volatile bool _invalidatePosted;
    private bool _hostDetached;
    private ICanvasTool? _tool;
    private readonly Dictionary<StandardCursorType, Cursor> _cursors = [];

    /// <summary>Diagnostics: every frame's backend, scale and time on stderr when PW_CANVAS_LOG=1.</summary>
    private static readonly bool LogFrames = Environment.GetEnvironmentVariable("PW_CANVAS_LOG") == "1";

    private static readonly IReadOnlyDictionary<SourceId, ISourceImage> NoSources = new Dictionary<SourceId, ISourceImage>();

    public PreviewCanvas()
    {
        ClipToBounds = true;
        Focusable = true;
        ViewModel = new CanvasViewModel();
        ViewModel.ViewRequested += OnViewRequested;
        NewHost();
        _wheelTimer = new DispatcherTimer { Interval = WheelSettle };
        _wheelTimer.Tick += (_, _) => EndWheelMotion();
    }

    public ICanvasSceneSource? Scene
    {
        get => GetValue(SceneProperty);
        set => SetValue(SceneProperty, value);
    }

    public IBrush? OverlayAccent
    {
        get => GetValue(OverlayAccentProperty);
        set => SetValue(OverlayAccentProperty, value);
    }

    /// <summary>Active tool (Select, Curve); null = view gestures only. Switching ends a running drag of the old tool.</summary>
    public ICanvasTool? Tool
    {
        get => _tool;
        set
        {
            if (ReferenceEquals(_tool, value)) return;
            if (_tool is not null)
            {
                _tool.Changed -= OnToolChanged;
                _tool.Interrupt();
                _tool.CommitWheel();
            }
            _tool = value;
            if (_tool is not null) _tool.Changed += OnToolChanged;
            Cursor = null;
            InvalidateVisual();
        }
    }

    /// <summary>The Select tool when it is the active <see cref="Tool"/>; setting it makes it active.</summary>
    public SourceTransformTool? SourceTool
    {
        get => _tool as SourceTransformTool;
        set => Tool = value;
    }

    /// <summary>Status for the status bar (zoom, canvas size, pending cells) and view commands.</summary>
    public CanvasViewModel ViewModel { get; }

    /// <summary>Whether the canvas drew with a GRContext (GPU); null before its first frame.</summary>
    public bool? UsesGpu => _host.UsesGpu;

    /// <summary>Current view in device pixels; null before layout or without a project.</summary>
    public PreviewView? View => ViewFor(DevicePixelSize());

    /// <summary>Render scale of the next frame.</summary>
    public double RenderScale => _policy.Current;

    public bool IsInteracting => _interactions > 0 || _wheelMotion;

    /// <summary>Device pixels per DIP.</summary>
    public double Scaling => _topLevel?.RenderScaling ?? TopLevel.GetTopLevel(this)?.RenderScaling ?? 1;

    /// <summary>Canvas pixel under a point of this control (DIP).</summary>
    public Point ScreenToCanvas(Point dip)
    {
        var s = Scaling;
        return new Point((dip.X * s - _panX) / _zoom, (dip.Y * s - _panY) / _zoom);
    }

    /// <summary>Point of this control (DIP) showing a canvas pixel.</summary>
    public Point CanvasToScreen(Point canvas)
    {
        var s = Scaling;
        return new Point((_panX + canvas.X * _zoom) / s, (_panY + canvas.Y * _zoom) / s);
    }

    Size ICanvasViewport.ViewportSize => Bounds.Size;

    /// <summary>Starts a motion gesture (nesting allowed): frames render at the reduced motion scale.</summary>
    public void BeginInteraction()
    {
        _interactions++;
        UpdateMotion();
    }

    /// <summary>Ends a gesture started with <see cref="BeginInteraction"/>; the last one renders a full frame.</summary>
    public void EndInteraction()
    {
        if (_interactions == 0) return;
        _interactions--;
        UpdateMotion();
    }

    public void FitView()
    {
        _fitMode = true;
        ApplyFit();
        ViewChanged();
    }

    /// <summary>100 % about the centre of the view.</summary>
    public void ActualSize() => ZoomTo(1);

    /// <summary>Sets the zoom (1 = 100 %) about the centre of the view.</summary>
    public void ZoomTo(double zoom)
    {
        var (w, h) = DevicePixelSize();
        ZoomAboutDevice(zoom / _zoom, w / 2.0, h / 2.0);
    }

    /// <summary>Zooms by <paramref name="factor"/> keeping the canvas point under <paramref name="dip"/> in place.</summary>
    public void ZoomAt(double factor, Point dip)
    {
        var s = Scaling;
        ZoomAboutDevice(factor, dip.X * s, dip.Y * s);
    }

    /// <summary>Moves the view by <paramref name="dip"/>.</summary>
    public void PanBy(Vector dip)
    {
        if (!_hasView) return;
        var s = Scaling;
        _panX += dip.X * s;
        _panY += dip.Y * s;
        _fitMode = false;
        ViewChanged();
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == SceneProperty)
        {
            if (_scene is not null) _scene.SceneChanged -= OnSceneChanged;
            _scene = change.GetNewValue<ICanvasSceneSource?>();
            if (_scene is not null) _scene.SceneChanged += OnSceneChanged;
            OnSceneChanged(this, EventArgs.Empty);
        }
        else if (change.Property == OverlayAccentProperty)
        {
            InvalidateVisual();
        }
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        _topLevel = TopLevel.GetTopLevel(this);
        _gpuProbe ??= () => UsesGpu;
        StartupReporter.CanvasGpuProbe = _gpuProbe;
        if (_hostDetached)
        {
            NewHost();
            _hostDetached = false;
        }
        _topLevel?.AddHandler(KeyDownEvent, OnTopLevelKeyDown, RoutingStrategies.Tunnel, handledEventsToo: true);
        _topLevel?.AddHandler(KeyUpEvent, OnTopLevelKeyUp, RoutingStrategies.Tunnel, handledEventsToo: true);
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        _topLevel?.RemoveHandler(KeyDownEvent, OnTopLevelKeyDown);
        _topLevel?.RemoveHandler(KeyUpEvent, OnTopLevelKeyUp);
        _topLevel = null;
        if (ReferenceEquals(StartupReporter.CanvasGpuProbe, _gpuProbe)) StartupReporter.CanvasGpuProbe = null;
        _wheelTimer.Stop();
        _host.Dispose();
        _hostDetached = true;
        base.OnDetachedFromVisualTree(e);
    }

    protected override void OnSizeChanged(SizeChangedEventArgs e)
    {
        base.OnSizeChanged(e);
        if (_fitMode) ApplyFit();
        else if (_hasView)
        {
            // keep the canvas point at the view centre
            var s = Scaling;
            _panX += (e.NewSize.Width - e.PreviousSize.Width) * s / 2;
            _panY += (e.NewSize.Height - e.PreviousSize.Height) * s / 2;
        }
        ViewChanged();
    }

    public override void Render(DrawingContext context)
    {
        var (w, h) = DevicePixelSize();
        if (w < 1 || h < 1) return;
        var chrome = new CanvasChrome(Token("Pw.Color.Canvas", Color.FromRgb(0x18, 0x18, 0x18)),
            Token("Pw.Color.CheckerLight", Color.FromRgb(0x3A, 0x3A, 0x3A)), Token("Pw.Color.CheckerDark", Color.FromRgb(0x2E, 0x2E, 0x2E)),
            CheckerDip);
        var request = new CanvasDrawRequest(ViewFor((w, h)), _policy.Current, _policy.InMotion, chrome, Scaling, w, h);
        context.Custom(_host.Operation(new Rect(Bounds.Size), request));
        if (_hasView && _tool is not null) _tool.DrawOverlay(context, OverlayStyle());
    }

    private CanvasOverlayStyle OverlayStyle() => new(
        OverlayAccent is ISolidColorBrush accent ? accent.Color : Token("Pw.Color.Accent", Color.FromRgb(0x5B, 0x9B, 0xFF)),
        Token("Pw.Color.TextOnAccent", Colors.White), Token("Pw.Color.Canvas", Color.FromRgb(0x18, 0x18, 0x18)),
        Token("Pw.Color.TextError", Color.FromRgb(0xFF, 0x7A, 0x7A)));

    protected override void OnPointerWheelChanged(PointerWheelEventArgs e)
    {
        base.OnPointerWheelChanged(e);
        if (!_hasView || e.Delta.Y == 0) return;
        if (_tool is not null && !_panning && _tool.Wheel(e.GetPosition(this), e.Delta.Y, e.KeyModifiers))
        {
            e.Handled = true;
            return;
        }
        if (!_wheelMotion)
        {
            _wheelMotion = true;
            UpdateMotion();
        }
        _wheelTimer.Stop();
        _wheelTimer.Start();
        ZoomAt(Math.Pow(WheelZoomStep, e.Delta.Y), e.GetPosition(this));
        e.Handled = true;
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        var point = e.GetCurrentPoint(this);
        var pan = point.Properties.IsMiddleButtonPressed || (_spaceHeld && point.Properties.IsLeftButtonPressed);
        if (!pan && !_panning && _hasView && _tool is not null
            && point.Properties.PointerUpdateKind == PointerUpdateKind.LeftButtonPressed)
        {
            if (!_tool.PointerPressed(point.Position, e.KeyModifiers, e.ClickCount)) return;
            Focus();
            e.Pointer.Capture(this);
            e.Handled = true;
            return;
        }
        if (!pan || _panning || !_hasView || _tool?.IsDragging == true) return;
        _panning = true;
        _panPointer = e.Pointer;
        _panLast = point.Position;
        e.Pointer.Capture(this);
        BeginInteraction();
        e.Handled = true;
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        if (_tool is { IsDragging: true })
        {
            _tool.PointerMoved(e.GetPosition(this), e.KeyModifiers);
            e.Handled = true;
            return;
        }
        if (!_panning)
        {
            UpdateToolCursor(e.GetPosition(this), e.KeyModifiers);
            return;
        }
        if (e.Pointer != _panPointer) return;
        var position = e.GetPosition(this);
        PanBy(position - _panLast);
        _panLast = position;
        e.Handled = true;
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        base.OnPointerReleased(e);
        if (_tool is { IsDragging: true } && e.InitialPressMouseButton == MouseButton.Left)
        {
            _tool.PointerReleased();
            e.Pointer.Capture(null);
            e.Handled = true;
            return;
        }
        if (!_panning || e.Pointer != _panPointer) return;
        var released = e.InitialPressMouseButton;
        if (released is not (MouseButton.Middle or MouseButton.Left)) return;
        e.Pointer.Capture(null);
        StopPanning();
        e.Handled = true;
    }

    protected override void OnPointerCaptureLost(PointerCaptureLostEventArgs e)
    {
        base.OnPointerCaptureLost(e);
        if (_panning && e.Pointer == _panPointer) StopPanning();
        _tool?.Interrupt();
    }

    protected override void OnPointerExited(PointerEventArgs e)
    {
        base.OnPointerExited(e);
        if (_tool is { IsDragging: false }) _tool.PointerExited();
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (e.Handled || _tool is null or { IsDragging: true }) return;
        if (_tool.KeyDown(e.Key, e.KeyModifiers)) e.Handled = true;
    }

    private void OnToolChanged(object? sender, EventArgs e) => InvalidateVisual();

    private void UpdateToolCursor(Point dip, KeyModifiers modifiers)
    {
        if (_spaceHeld) return;
        if (_tool?.CursorAt(dip, modifiers) is not { } t)
        {
            Cursor = null;
            return;
        }
        if (!_cursors.TryGetValue(t, out var cursor)) _cursors[t] = cursor = new Cursor(t);
        Cursor = cursor;
    }

    private void NewHost()
    {
        var host = new CanvasRenderHost(PreviewFrameDump.Shared);
        host.FrameRendered += info => Dispatcher.UIThread.Post(() => { if (ReferenceEquals(host, _host)) OnFrameRendered(info); });
        host.ReferenceCompleted += PostInvalidate;
        host.SetScene(_scene?.Project, _scene?.Sources ?? NoSources);
        _host = host;
    }

    private void StopPanning()
    {
        if (!_panning) return;
        _panning = false;
        _panPointer = null;
        EndInteraction();
    }

    private void OnTopLevelKeyDown(object? sender, KeyEventArgs e)
    {
        if (_tool is { IsDragging: true })
        {
            if (e.Key == Key.Escape)
            {
                _tool.Cancel();
                e.Handled = true;
                return;
            }
            if (e.Key is Key.LeftShift or Key.RightShift) _tool.ModifiersChanged(e.KeyModifiers);
        }
        if (e.Key != Key.Space || _spaceHeld || !IsPointerOver || FocusIsTextInput()) return;
        _spaceHeld = true;
        Cursor = new Cursor(StandardCursorType.Hand);
        e.Handled = true;
    }

    private void OnTopLevelKeyUp(object? sender, KeyEventArgs e)
    {
        if (e.Key is Key.LeftShift or Key.RightShift && _tool is { IsDragging: true }) _tool.ModifiersChanged(e.KeyModifiers);
        if (e.Key is Key.LeftCtrl or Key.RightCtrl) _tool?.CommitWheel();
        if (e.Key != Key.Space || !_spaceHeld) return;
        _spaceHeld = false;
        Cursor = null;
        e.Handled = true;
    }

    private bool FocusIsTextInput() => _topLevel?.FocusManager?.GetFocusedElement() is TextBox;

    private void EndWheelMotion()
    {
        _wheelTimer.Stop();
        if (!_wheelMotion) return;
        _wheelMotion = false;
        UpdateMotion();
    }

    private void UpdateMotion()
    {
        var moving = IsInteracting;
        if (moving && !_policy.InMotion) _policy.Begin(_stripSets);
        else if (!moving && _policy.InMotion) _policy.End();
        ViewModel.IsInteracting = moving;
        InvalidateVisual();
    }

    private void OnViewRequested(object? sender, CanvasViewRequest request)
    {
        if (request == CanvasViewRequest.Fit) FitView();
        else ActualSize();
    }

    private void OnSceneChanged(object? sender, EventArgs e)
    {
        var project = _scene?.Project;
        _host.SetScene(project, _scene?.Sources ?? NoSources);
        _stripSets = project?.StripSets.Count ?? 0;
        var size = project?.Canvas;
        var resized = size?.WidthPx != _canvasSize?.WidthPx || size?.HeightPx != _canvasSize?.HeightPx;
        _canvasSize = size;
        if (resized)
        {
            _fitMode = true;
            ApplyFit();
        }
        ViewModel.CanvasWidthPx = size?.WidthPx ?? 0;
        ViewModel.CanvasHeightPx = size?.HeightPx ?? 0;
        _policy.SetStripSets(_stripSets);
        ViewChanged();
    }

    private void ApplyFit()
    {
        var (w, h) = DevicePixelSize();
        if (_canvasSize is null || w < 1 || h < 1)
        {
            _hasView = false;
            return;
        }
        var margin = FitMarginDip * Scaling;
        double aw = Math.Max(1, w - 2 * margin), ah = Math.Max(1, h - 2 * margin);
        _zoom = Math.Min(aw / _canvasSize.WidthPx, ah / _canvasSize.HeightPx);
        _panX = (w - _canvasSize.WidthPx * _zoom) / 2;
        _panY = (h - _canvasSize.HeightPx * _zoom) / 2;
        _hasView = true;
    }

    private void ZoomAboutDevice(double factor, double x, double y)
    {
        if (!_hasView || !double.IsFinite(factor) || factor <= 0) return;
        var target = Math.Clamp(_zoom * factor, MinZoom(), MaxZoom);
        factor = target / _zoom;
        _panX = x - (x - _panX) * factor;
        _panY = y - (y - _panY) * factor;
        _zoom = target;
        _fitMode = false;
        ViewChanged();
    }

    /// <summary>A quarter of the fit zoom, at most 100 %.</summary>
    private double MinZoom()
    {
        var (w, h) = DevicePixelSize();
        if (_canvasSize is null) return 1e-3;
        var fit = Math.Min((double)Math.Max(1, w) / _canvasSize.WidthPx, (double)Math.Max(1, h) / _canvasSize.HeightPx);
        return Math.Min(1, fit / 4);
    }

    private void ViewChanged()
    {
        if (!_hasView && _canvasSize is not null) ApplyFit();
        ViewModel.Zoom = _hasView ? _zoom : 1;
        InvalidateVisual();
    }

    private PreviewView? ViewFor((int W, int H) size) =>
        _hasView && _canvasSize is not null && size.W >= 1 && size.H >= 1 ? new PreviewView(size.W, size.H, _zoom, _panX, _panY) : null;

    private (int W, int H) DevicePixelSize()
    {
        var s = Scaling;
        return ((int)Math.Round(Bounds.Width * s), (int)Math.Round(Bounds.Height * s));
    }

    private Color Token(string key, Color fallback) =>
        this.TryFindResource(key, ActualThemeVariant, out var value) && value is Color color ? color : fallback;

    private void OnFrameRendered(CanvasFrameInfo info)
    {
        if (LogFrames)
            Console.Error.WriteLine(FormattableString.Invariant(
                $"canvas frame: {(info.Gpu ? "gpu" : "raster")} scale {info.RenderScale:0.##} motion {info.InMotion} {info.FrameMilliseconds:0.0} ms pending {info.PendingCells} deferred {info.DeferredCells} newprog {info.NewProgramCells} {info.Error}"));
        ViewModel.PendingCells = info.PendingCells;
        ViewModel.RenderScale = info.RenderScale;
        ViewModel.LastFrameMilliseconds = info.FrameMilliseconds;
        ViewModel.IsGpu = info.Gpu;
        ViewModel.LastError = info.Error;
        if (info.InMotion && _policy.OnFrame(info.FrameMilliseconds, info.RenderScale)) InvalidateVisual();
    }

    private void PostInvalidate()
    {
        if (_invalidatePosted) return;
        _invalidatePosted = true;
        Dispatcher.UIThread.Post(() =>
        {
            _invalidatePosted = false;
            InvalidateVisual();
        });
    }
}
