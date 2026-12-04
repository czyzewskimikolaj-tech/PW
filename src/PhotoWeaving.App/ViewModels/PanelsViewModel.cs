using System.Globalization;
using System.Collections.ObjectModel;
using PhotoWeaving.App.Localization;
using PhotoWeaving.Core.Model;

namespace PhotoWeaving.App.ViewModels;

/// <summary>
/// Set list (left panel) and selection panel (right panel) of one window. Edits go through
/// <see cref="ProjectViewModel"/>; after every project change (edit, undo, redo, open) the panels re-read the project,
/// and the canvas redraws from <see cref="ProjectViewModel.ProjectChanged"/> like for any other edit.
/// Without a selection the right panel shows the canvas settings (<see cref="CanvasSettingsViewModel"/>). A source
/// selected in the source list (<see cref="SourcesViewModel.SelectedItem"/>) and a set are mutually exclusive selections.
/// </summary>
public sealed class PanelsViewModel : ObservableObject, IDisposable
{
    private readonly ProjectViewModel _project;
    private object _content;
    private StripSetInspectorViewModel? _setInspector;
    private BezierStripsInspectorViewModel? _bezierInspector;
    private SourceInspectorViewModel? _sourceInspector;
    private Project _shown;
    private bool _canvasTab;
    private bool _disposed;

    public PanelsViewModel(ProjectViewModel project)
    {
        _project = project ?? throw new ArgumentNullException(nameof(project));
        Editor = new PanelEditor(project);
        Background = new BackgroundEditorViewModel(Editor);
        Overrides = new OverridesViewModel(project);
        Sets = new StripSetsViewModel(Editor);
        Canvas = new CanvasSettingsViewModel(Editor, Background);
        LengthUnits = new ObservableCollection<ChoiceItem>(new[] { LengthUnit.Pixel, LengthUnit.Millimeter, LengthUnit.Percent }
            .Select(u => new ChoiceItem(u, () => PanelEditor.UnitSymbol(u))));
        _content = Canvas;
        _shown = project.Project;

        Sets.PropertyChanged += OnSetsPropertyChanged;
        project.Sources.PropertyChanged += OnSourcesPropertyChanged;
        Editor.LengthUnitChanged += (_, _) => RefreshTexts();
        project.ProjectChanged += OnProjectChanged;
        Localizer.Instance.CultureChanged += OnCultureChanged;
    }

    public PanelEditor Editor { get; }
    public StripSetsViewModel Sets { get; }
    public CanvasSettingsViewModel Canvas { get; }
    public BackgroundEditorViewModel Background { get; }

    /// <summary>Brush section (manual over/under overrides), shown with the Brush tool.</summary>
    public OverridesViewModel Overrides { get; }

    /// <summary>Right panel content: <see cref="CanvasSettingsViewModel"/>, <see cref="StripSetInspectorViewModel"/>, <see cref="BezierStripsInspectorViewModel"/> or <see cref="SourceInspectorViewModel"/>.</summary>
    public object Content
    {
        get => _content;
        private set
        {
            if (!SetField(ref _content, value)) return;
            OnPropertyChanged(nameof(IsCanvasShown));
            OnPropertyChanged(nameof(IsCanvasTab));
            OnPropertyChanged(nameof(IsElementTab));
        }
    }

    public bool IsCanvasShown => ReferenceEquals(_content, Canvas);

    /// <summary>A source, a set or the Bézier strips are selected; without a selection only the canvas tab is available.</summary>
    public bool HasSelection => _project.Sources.SelectedItem is not null || Sets.SelectedItem is not null;

    /// <summary>
    /// Tab "Canvas &amp; shadow" of the right panel. Choosing it keeps the selection, so the canvas tools and the
    /// "Selected item" tab still refer to it; a new selection switches back to "Selected item".
    /// </summary>
    public bool IsCanvasTab
    {
        get => IsCanvasShown;
        set
        {
            if (!value || IsCanvasShown) return;
            RaiseSelectionChanging();
            _canvasTab = true;
            UpdateContent();
        }
    }

    /// <summary>Tab "Selected item": parameters of the selection; ignored without a selection.</summary>
    public bool IsElementTab
    {
        get => !IsCanvasShown;
        set
        {
            if (!value || !IsCanvasShown) return;
            if (!HasSelection)
            {
                OnPropertyChanged();
                return;
            }
            RaiseSelectionChanging();
            _canvasTab = false;
            UpdateContent();
        }
    }

    /// <summary>Project shadow is on (a mark on the "Canvas &amp; shadow" tab).</summary>
    public bool IsShadowOn => _project.Project.Shadow.Enabled;

    /// <summary>Tooltip of the "Canvas &amp; shadow" tab: names the mark while the shadow is on.</summary>
    public string? ShadowOnTip => IsShadowOn ? Localizer.Instance["Inspector_ShadowOn"] : null;

    /// <summary>Raised after <see cref="ShowShadowSettings"/>: the view brings the shadow section into view.</summary>
    public event EventHandler? ShadowSettingsRequested;

    /// <summary>Switches to the "Canvas &amp; shadow" tab and asks the view to show the shadow section.</summary>
    public void ShowShadowSettings()
    {
        IsCanvasTab = true;
        ShadowSettingsRequested?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>Raised after <see cref="ShowBackgroundSettings"/>: the view brings the background section into view.</summary>
    public event EventHandler? BackgroundSettingsRequested;

    /// <summary>Switches to the "Canvas &amp; shadow" tab and asks the view to show the project background.</summary>
    public void ShowBackgroundSettings()
    {
        IsCanvasTab = true;
        BackgroundSettingsRequested?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>
    /// The selection of the shown document changed and the right panel is about to switch its content: the
    /// window commits a typed entry of the old content here. Not raised while the project itself is changing (an edit,
    /// undo or a replaced document clears the selection before <see cref="ProjectViewModel.ProjectChanged"/>).
    /// </summary>
    public event EventHandler? SelectionChanging;

    /// <summary>Selected regular set, or null (canvas or Bézier strips shown); for the canvas tools.</summary>
    public StripSetId? SelectedSetId => Sets.SelectedItem?.Id;

    /// <summary>Set the Weave tool edits: the selected row; without one the stroke takes the set it starts on.</summary>
    public string BrushSetText => Sets.SelectedItem is { } item
        ? string.Format(CultureInfo.CurrentCulture, Localizer.Instance["Brush_ActiveSet"], item.Title)
        : Localizer.Instance["Brush_ActiveSetNone"];

    /// <summary>A row is selected, so the Weave tool has its set before the stroke starts.</summary>
    public bool HasBrushSet => Sets.SelectedItem is not null;

    private void RaiseBrushSet()
    {
        OnPropertyChanged(nameof(BrushSetText));
        OnPropertyChanged(nameof(HasBrushSet));
    }

    /// <summary>Strip selected in the single Bézier strip list while that list is shown, or null; for the Curve tool.</summary>
    public BezierStripId? SelectedBezierStripId => ReferenceEquals(_content, _bezierInspector) ? _bezierInspector?.SelectedItem?.Id : null;

    /// <summary>Right panel model of the single Bézier strips (created on first use).</summary>
    public BezierStripsInspectorViewModel BezierStrips
    {
        get
        {
            if (_bezierInspector is null)
            {
                _bezierInspector = new BezierStripsInspectorViewModel(Editor, Canvas.Shadow, ShowShadowSettings);
                _bezierInspector.PropertyChanged += OnBezierInspectorPropertyChanged;
            }
            return _bezierInspector;
        }
    }

    /// <summary>Shows the single Bézier strip list with strip <paramref name="id"/> selected.</summary>
    public void SelectBezierStrip(BezierStripId id)
    {
        Sets.SelectedItem = Sets.BezierItem;
        BezierStrips.Select(id);
    }

    /// <summary>Source selected in the source list, or null; for the canvas gestures.</summary>
    public SourceId? SelectedSourceId => _project.Sources.SelectedItem?.Id;

    public ObservableCollection<ChoiceItem> LengthUnits { get; }

    public ChoiceItem? SelectedLengthUnit
    {
        get => LengthUnits.FirstOrDefault(u => (LengthUnit)u.Value == Editor.LengthUnit);
        set
        {
            if (value is null || Editor.IsRefreshing) return;
            Editor.LengthUnit = (LengthUnit)value.Value;
            OnPropertyChanged();
        }
    }

    private void OnSetsPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(StripSetsViewModel.SelectedItem)) return;
        RaiseSelectionChanging();
        if (Sets.SelectedItem is not null)
        {
            _canvasTab = false;
            _project.Sources.SelectedItem = null;
        }
        UpdateContent();
    }

    private void OnSourcesPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(SourcesViewModel.SelectedItem)) return;
        RaiseSelectionChanging();
        if (_project.Sources.SelectedItem is not null)
        {
            _canvasTab = false;
            Sets.SelectedItem = null;
        }
        UpdateContent();
    }

    private void RaiseSelectionChanging()
    {
        if (ReferenceEquals(_project.Project, _shown)) SelectionChanging?.Invoke(this, EventArgs.Empty);
    }

    private void UpdateContent()
    {
        Editor.ClearError();
        OnPropertyChanged(nameof(HasSelection));
        if (_canvasTab && HasSelection)
        {
            Canvas.Refresh();
            Content = Canvas;
            OnPropertyChanged(nameof(SelectedSetId));
            OnPropertyChanged(nameof(SelectedSourceId));
            OnPropertyChanged(nameof(SelectedBezierStripId));
            RaiseBrushSet();
            return;
        }
        if (_project.Sources.SelectedItem is { } source && _project.Project.Sources.Any(s => s.Id == source.Id))
        {
            if (_sourceInspector?.Id != source.Id) _sourceInspector = new SourceInspectorViewModel(Editor, source.Id);
            _sourceInspector.Refresh();
            Content = _sourceInspector;
            OnPropertyChanged(nameof(SelectedSetId));
            OnPropertyChanged(nameof(SelectedSourceId));
            OnPropertyChanged(nameof(SelectedBezierStripId));
            RaiseBrushSet();
            return;
        }
        switch (Sets.SelectedItem)
        {
            case null:
                Canvas.Refresh();
                Content = Canvas;
                break;
            case { IsBezierGroup: true }:
                BezierStrips.Refresh();
                Content = BezierStrips;
                break;
            case { } item:
                if (_setInspector?.Id != item.Id)
                    _setInspector = new StripSetInspectorViewModel(Editor, item.Id, Background, Canvas.Shadow, ShowShadowSettings,
                        ShowBackgroundSettings);
                _setInspector.Refresh();
                Content = _setInspector;
                break;
        }
        OnPropertyChanged(nameof(SelectedSetId));
        OnPropertyChanged(nameof(SelectedSourceId));
        OnPropertyChanged(nameof(SelectedBezierStripId));
        RaiseBrushSet();
    }

    private void OnBezierInspectorPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(BezierStripsInspectorViewModel.SelectedItem)) OnPropertyChanged(nameof(SelectedBezierStripId));
    }

    private void OnProjectChanged(object? sender, ProjectChangedEventArgs e)
    {
        _shown = e.Project;
        OnPropertyChanged(nameof(IsShadowOn));
        OnPropertyChanged(nameof(ShadowOnTip));
        Sets.Sync();
        if (e.Replaced) Sets.SelectedItem = null;
        RaiseBrushSet();
        if (_setInspector is { Exists: false }) _setInspector = null;
        if (_sourceInspector is { Exists: false }) _sourceInspector = null;
        switch (Content)
        {
            case SourceInspectorViewModel s when s.Exists:
                s.Refresh();
                break;
            case StripSetInspectorViewModel s when s.Exists:
                s.Refresh();
                break;
            case BezierStripsInspectorViewModel b:
                b.Refresh();
                break;
            default:
                if (!IsCanvasShown) UpdateContent();
                else Canvas.Refresh();
                break;
        }
    }

    private void RefreshTexts()
    {
        Editor.Refreshing(() =>
        {
            foreach (var u in LengthUnits) u.Refresh();
            OnPropertyChanged(nameof(SelectedLengthUnit));
        });
        OnPropertyChanged(nameof(ShadowOnTip));
        Sets.RefreshTexts();
        RaiseBrushSet();
        _setInspector?.RefreshTexts();
        _bezierInspector?.RefreshTexts();
        _sourceInspector?.RefreshTexts();
        Canvas.RefreshTexts();
    }

    private void OnCultureChanged(object? sender, EventArgs e)
    {
        Editor.ClearError();
        RefreshTexts();
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _project.ProjectChanged -= OnProjectChanged;
        _project.Sources.PropertyChanged -= OnSourcesPropertyChanged;
        Sets.PropertyChanged -= OnSetsPropertyChanged;
        Localizer.Instance.CultureChanged -= OnCultureChanged;
        Overrides.Dispose();
    }
}
