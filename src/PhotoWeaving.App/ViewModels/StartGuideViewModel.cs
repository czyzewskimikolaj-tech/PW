using System.Globalization;
using PhotoWeaving.App.Localization;
using PhotoWeaving.Core.Files;

namespace PhotoWeaving.App.ViewModels;

/// <summary>Files dropped on the window, sorted by what the application does with them.</summary>
/// <param name="Images">Photos to add as sources, in drop order.</param>
/// <param name="Project">Project file to open; a drop opens at most one, the rest is ignored.</param>
/// <param name="Ignored">Everything else: other file types, folders, further project files and, next to a project
/// file, the photos (the project replaces the document they would be added to).</param>
public sealed record DroppedFiles(IReadOnlyList<string> Images, string? Project, IReadOnlyList<string> Ignored)
{
    /// <summary>Photo types the source picker offers.</summary>
    public static readonly IReadOnlyList<string> ImageExtensions = [".jpg", ".jpeg", ".png", ".webp", ".tif", ".tiff"];

    public static DroppedFiles Sort(IEnumerable<string> paths)
    {
        ArgumentNullException.ThrowIfNull(paths);
        var images = new List<string>();
        var ignored = new List<string>();
        string? project = null;
        foreach (var path in paths)
        {
            var extension = Path.GetExtension(path);
            if (Directory.Exists(path)) ignored.Add(path);
            else if (extension.Equals(ProjectFile.Extension, StringComparison.OrdinalIgnoreCase) && project is null) project = path;
            else if (ImageExtensions.Contains(extension, StringComparer.OrdinalIgnoreCase)) images.Add(path);
            else ignored.Add(path);
        }
        if (project is not null)
        {
            ignored.InsertRange(0, images);
            images.Clear();
        }
        return new DroppedFiles(images, project, ignored);
    }
}

/// <summary>
/// Start of work on the canvas: the start card while the project has no photos (with the canvas size in pixels), the
/// hint to add a second photo while it has one and nothing to weave, and files dropped on the window.
/// </summary>
public sealed class StartGuideViewModel : ObservableObject, IDisposable
{
    private readonly ProjectViewModel _project;
    private readonly CanvasSettingsViewModel _canvas;
    private readonly CanvasToolsViewModel? _tools;
    private string _canvasError = "";

    /// <param name="canvas">Canvas settings whose checks and messages the size fields use; null creates its own.</param>
    /// <param name="tools">Canvas tools; while Curve is active the card is hidden so clicks reach the canvas.</param>
    public StartGuideViewModel(ProjectViewModel project, CanvasSettingsViewModel? canvas = null, CanvasToolsViewModel? tools = null)
    {
        _project = project ?? throw new ArgumentNullException(nameof(project));
        _canvas = canvas ?? CreateCanvasSettings(project);
        SwapOrientationCommand = new RelayCommand(() => SetCanvasSize(_project.Project.Canvas.HeightPx, _project.Project.Canvas.WidthPx));
        _project.ProjectChanged += OnProjectChanged;
        _tools = tools;
        if (_tools is not null) _tools.PropertyChanged += OnToolsPropertyChanged;
    }

    /// <summary>Canvas width in pixels; a new value is applied as one undo step or rejected with <see cref="CanvasError"/>.</summary>
    public decimal? CanvasWidthPx
    {
        get => _project.Project.Canvas.WidthPx;
        set => SetCanvasSize(value, _project.Project.Canvas.HeightPx);
    }

    /// <summary>Canvas height in pixels, like <see cref="CanvasWidthPx"/>.</summary>
    public decimal? CanvasHeightPx
    {
        get => _project.Project.Canvas.HeightPx;
        set => SetCanvasSize(_project.Project.Canvas.WidthPx, value);
    }

    /// <summary>Swaps width and height (landscape and portrait).</summary>
    public RelayCommand SwapOrientationCommand { get; }

    /// <summary>Why the last size was rejected (the messages of the canvas settings); empty after an accepted size.</summary>
    public string CanvasError
    {
        get => _canvasError;
        private set
        {
            if (SetField(ref _canvasError, value)) OnPropertyChanged(nameof(HasCanvasError));
        }
    }

    public bool HasCanvasError => _canvasError.Length > 0;

    /// <summary>
    /// The project has neither photos nor Bézier strips (strip sets alone do not hide the card) and Curve is not the
    /// active canvas tool, so drawing the first Bézier strip is not blocked by the card.
    /// </summary>
    public bool ShowsStartCard
    {
        get
        {
            var p = _project.Project;
            return p.Sources.Count == 0 && p.BezierStrips.Count == 0 && _tools?.Active != CanvasToolKind.Curve;
        }
    }

    /// <summary>One photo and neither strip sets nor Bézier strips: nothing to weave it with yet.</summary>
    public bool ShowsSecondPhotoHint
    {
        get
        {
            var p = _project.Project;
            return p.Sources.Count == 1 && p.StripSets.Count == 0 && p.BezierStrips.Count == 0;
        }
    }

    /// <summary>
    /// Photos are added like with Add photos (same limit and messages), a project file is opened like with Open (with
    /// the question about unsaved changes); other files are named in a message.
    /// </summary>
    public async Task DropAsync(IReadOnlyList<string> paths)
    {
        var dropped = DroppedFiles.Sort(paths);
        if (dropped.Project is { } file) await _project.OpenAsync(file);
        else if (dropped.Images.Count > 0) await _project.Sources.ImportDroppedAsync(dropped.Images);
        if (dropped.Ignored.Count > 0)
        {
            var names = string.Join(", ", dropped.Ignored.Select(p => Path.GetFileName(Path.TrimEndingDirectorySeparator(p))));
            await _project.Dialogs.ShowMessageAsync(Localizer.Instance["Drop_Ignored_Title"],
                string.Format(CultureInfo.CurrentCulture, Localizer.Instance["Drop_Ignored"], names));
        }
    }

    public void Dispose()
    {
        _project.ProjectChanged -= OnProjectChanged;
        if (_tools is not null) _tools.PropertyChanged -= OnToolsPropertyChanged;
    }

    private void SetCanvasSize(decimal? width, decimal? height)
    {
        if (width is { } w && height is { } h)
        {
            // Values beyond any limit still reach the check (and its explanation), without overflowing long.
            var error = _canvas.TrySetPixelSize(ToPixels(w), ToPixels(h));
            CanvasError = error ?? "";
        }
        RaiseCanvasSize();
    }

    private static long ToPixels(decimal value) =>
        (long)Math.Round(Math.Clamp(value, -1_000_000_000_000m, 1_000_000_000_000m), MidpointRounding.AwayFromZero);

    private static CanvasSettingsViewModel CreateCanvasSettings(ProjectViewModel project)
    {
        var editor = new PanelEditor(project);
        return new CanvasSettingsViewModel(editor, new BackgroundEditorViewModel(editor));
    }

    private void RaiseCanvasSize()
    {
        OnPropertyChanged(nameof(CanvasWidthPx));
        OnPropertyChanged(nameof(CanvasHeightPx));
    }

    private void OnToolsPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(CanvasToolsViewModel.Active)) OnPropertyChanged(nameof(ShowsStartCard));
    }

    private void OnProjectChanged(object? sender, ProjectChangedEventArgs e)
    {
        OnPropertyChanged(nameof(ShowsStartCard));
        OnPropertyChanged(nameof(ShowsSecondPhotoHint));
        RaiseCanvasSize();
    }
}
