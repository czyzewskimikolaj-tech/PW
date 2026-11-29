using System.ComponentModel;
using System.Globalization;
using PhotoWeaving.App.Diagnostics;
using PhotoWeaving.App.Localization;
using PhotoWeaving.Core.Model;

namespace PhotoWeaving.App.ViewModels;

/// <summary>
/// Problems of the preview for the status bar, as text from the resources: the last frame failed to draw (or some of its
/// pieces, <see cref="CanvasViewModel.LastError"/>), and sources whose proxy is shown without colour conversion
/// (<see cref="ProjectCanvasScene.FailedConversions"/>, named by file). Empty when there is nothing to report; follows
/// the frames, the scene and the language. The text never carries exception messages: the error type and message go to
/// the optional <see cref="ErrorLog"/>, once per new frame error and once per failed source. Create and use on the UI
/// thread.
/// </summary>
public sealed class PreviewStatusViewModel : ObservableObject, IDisposable
{
    private readonly CanvasViewModel _canvas;
    private readonly ProjectCanvasScene _scene;
    private readonly ProjectViewModel _project;
    private readonly ErrorLog? _log;
    private readonly HashSet<SourceId> _loggedFailed = new();
    private string? _loggedFrameError;
    private string _text = "";
    private bool _disposed;

    public PreviewStatusViewModel(CanvasViewModel canvas, ProjectCanvasScene scene, ProjectViewModel project, ErrorLog? log = null)
    {
        _log = log;
        _canvas = canvas ?? throw new ArgumentNullException(nameof(canvas));
        _scene = scene ?? throw new ArgumentNullException(nameof(scene));
        _project = project ?? throw new ArgumentNullException(nameof(project));
        _canvas.PropertyChanged += OnCanvasChanged;
        _scene.SceneChanged += OnSceneChanged;
        Localizer.Instance.CultureChanged += OnCultureChanged;
        Update();
    }

    public string Text
    {
        get => _text;
        private set
        {
            if (SetField(ref _text, value)) OnPropertyChanged(nameof(HasProblem));
        }
    }

    public bool HasProblem => _text.Length > 0;

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _canvas.PropertyChanged -= OnCanvasChanged;
        _scene.SceneChanged -= OnSceneChanged;
        Localizer.Instance.CultureChanged -= OnCultureChanged;
    }

    private void OnCanvasChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(CanvasViewModel.LastError)) Update();
    }

    private void OnSceneChanged(object? sender, EventArgs e) => Update();

    private void OnCultureChanged(object? sender, EventArgs e) => Update();

    private void Update()
    {
        if (_disposed) return;
        Log();
        var l = Localizer.Instance;
        var parts = new List<string>();
        if (_canvas.LastError is not null) parts.Add(l["Preview_Error_Render"]);
        var failed = _scene.FailedConversions;
        if (failed.Count > 0)
        {
            var names = _project.Project.Sources.Where(s => failed.Contains(s.Id)).Select(s => Path.GetFileName(s.File.Path));
            parts.Add(string.Format(CultureInfo.CurrentCulture, l["Preview_Error_Conversion"], string.Join(l["List_Separator"], names)));
        }
        Text = string.Join(" ", parts);
    }

    private void Log()
    {
        if (_canvas.LastError != _loggedFrameError)
        {
            if (_canvas.LastError is { } frame) _log?.TryWrite("preview frame", frame);
            _loggedFrameError = _canvas.LastError; // after a good frame the same error is logged again
        }
        var failed = _scene.FailedConversions;
        _loggedFailed.IntersectWith(failed);
        var fresh = failed.Where(id => !_loggedFailed.Contains(id)).ToList();
        if (fresh.Count == 0) return;
        _loggedFailed.UnionWith(fresh);
        if (_log is null || _scene.ConversionError is not { } error) return;
        var names = _project.Project.Sources.Where(s => fresh.Contains(s.Id)).Select(s => Path.GetFileName(s.File.Path));
        _log.TryWrite("preview colour conversion: " + string.Join(", ", names), error);
    }
}
