using PhotoWeaving.App.ViewModels;
using PhotoWeaving.Core.Model;

namespace PhotoWeaving.App.CanvasView;

/// <summary>
/// A curve the Curve tool edits: its path in the project, which paths the model takes (<see cref="Allows"/>), how an
/// edited path goes back into the project (<see cref="Write"/>) and the resource key of the text shown when
/// <see cref="Allows"/> limits a drag. <see cref="Key"/> identifies the owner (a set or a single strip);
/// <see cref="CanExtend"/>: a click past a selected end node adds a node there.
/// </summary>
public sealed record CurveTarget(object Key, BezierPath Path, Func<BezierPath, bool> Allows,
    Func<Project, BezierPath, Project> Write, string BlockedTextKey, bool CanExtend = false);

/// <summary>Where the Curve tool takes its curve from (the selection).</summary>
public interface ICurveTargetSource : IDisposable
{
    /// <summary>Curve of the current selection in the current project; null = nothing to edit.</summary>
    CurveTarget? Current { get; }

    /// <summary>The selection changed (the project changes come through <see cref="ProjectViewModel.ProjectChanged"/>).</summary>
    event EventHandler? Changed;
}

/// <summary>
/// The guide of the selected Bézier guide set. A path is allowed when the guide with it is valid, i.e.
/// does not turn back along the set direction (<see cref="BezierGuideGeometry.IsValid"/>).
/// </summary>
public sealed class GuideCurveTargets : ICurveTargetSource
{
    public const string TurnsBackKey = "Curve_Blocked_TurnsBack";

    private readonly ProjectViewModel _project;
    private readonly PanelsViewModel _panels;

    public GuideCurveTargets(ProjectViewModel project, PanelsViewModel panels)
    {
        _project = project ?? throw new ArgumentNullException(nameof(project));
        _panels = panels ?? throw new ArgumentNullException(nameof(panels));
        _panels.PropertyChanged += OnPanelsPropertyChanged;
    }

    public event EventHandler? Changed;

    public CurveTarget? Current => For(_project.Project, _panels.SelectedSetId);

    /// <summary>The guide of set <paramref name="id"/>, or null when it is not a guide set of <paramref name="project"/>.</summary>
    public static CurveTarget? For(Project project, StripSetId? id)
    {
        if (id is not { } setId) return null;
        if (project.StripSets.FirstOrDefault(s => s.Id == setId)?.Geometry is not BezierGuideGeometry guide) return null;
        return new CurveTarget(setId, guide.Path,
            path => new BezierGuideGeometry(guide.AngleDeg, path).IsValid,
            (p, path) => ProjectEdits.SetStripSetGeometry(p, setId,
                (p.StripSets.First(s => s.Id == setId).Geometry as BezierGuideGeometry ?? guide) with { Path = path }),
            TurnsBackKey);
    }

    private void OnPanelsPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(PanelsViewModel.SelectedSetId)) Changed?.Invoke(this, EventArgs.Empty);
    }

    public void Dispose() => _panels.PropertyChanged -= OnPanelsPropertyChanged;
}

/// <summary>Single Bézier strips for the Curve tool: drawing new ones and picking one by its curve.</summary>
public interface IStripCurveSource
{
    /// <summary>The strip list is shown (Bézier strips selected): the tool draws strips and picks them by their curve.</summary>
    bool IsStripMode { get; }

    /// <summary>Curves of all strips, the top of the stack first.</summary>
    IEnumerable<(BezierStripId Id, BezierPath Path)> Strips { get; }

    /// <summary>Width of a new strip (as Add in the strip list).</summary>
    RelLength NewWidth { get; }

    /// <summary>Text of the refusal when no strip can be added (limit), else null.</summary>
    string? AddRefusal { get; }

    /// <summary>Selects strip <paramref name="id"/> in the strip list.</summary>
    void Select(BezierStripId id);

    /// <summary>Adds a strip with <paramref name="path"/> as Add in the strip list (one undo step) and selects it.</summary>
    bool Add(BezierPath path);
}

/// <summary>
/// The curve of the selection: the guide of a selected guide set (<see cref="GuideCurveTargets"/>) or the strip selected
/// in the single Bézier strip list. A strip path may turn back and cross itself, so any well-formed path
/// is allowed and the strip can be extended past its ends.
/// </summary>
public sealed class SelectionCurveTargets : ICurveTargetSource, IStripCurveSource
{
    private readonly ProjectViewModel _project;
    private readonly PanelsViewModel _panels;

    public SelectionCurveTargets(ProjectViewModel project, PanelsViewModel panels)
    {
        _project = project ?? throw new ArgumentNullException(nameof(project));
        _panels = panels ?? throw new ArgumentNullException(nameof(panels));
        _panels.PropertyChanged += OnPanelsPropertyChanged;
    }

    public event EventHandler? Changed;

    public CurveTarget? Current => GuideCurveTargets.For(_project.Project, _panels.SelectedSetId)
        ?? (IsStripMode ? ForStrip(_project.Project, _panels.SelectedBezierStripId) : null);

    public bool IsStripMode => _panels.SelectedSetId is { IsBezierStrips: true };

    public IEnumerable<(BezierStripId Id, BezierPath Path)> Strips => _project.Project.BezierStrips.Reverse().Select(b => (b.Id, b.Path));

    public RelLength NewWidth => BezierStripsInspectorViewModel.NewStripWidth;

    public string? AddRefusal => _panels.BezierStrips.CanAdd ? null : _panels.BezierStrips.LimitText;

    public void Select(BezierStripId id) => _panels.SelectBezierStrip(id);

    public bool Add(BezierPath path) => _panels.BezierStrips.AddStrip(path);

    /// <summary>The curve of strip <paramref name="id"/>, or null when <paramref name="project"/> has no such strip.</summary>
    public static CurveTarget? ForStrip(Project project, BezierStripId? id)
    {
        if (id is not { } stripId || project.BezierStrips.FirstOrDefault(b => b.Id == stripId) is not { } strip) return null;
        return new CurveTarget(stripId, strip.Path, path => path.IsWellFormed,
            (p, path) => ProjectEdits.SetBezierStripPath(p, stripId, path), "Curve_Error_MinNodes", CanExtend: true);
    }

    private void OnPanelsPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(PanelsViewModel.SelectedSetId) or nameof(PanelsViewModel.SelectedBezierStripId))
            Changed?.Invoke(this, EventArgs.Empty);
    }

    public void Dispose() => _panels.PropertyChanged -= OnPanelsPropertyChanged;
}
