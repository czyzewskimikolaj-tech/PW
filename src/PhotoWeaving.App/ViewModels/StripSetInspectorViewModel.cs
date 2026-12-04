using System.Collections.ObjectModel;
using System.Globalization;
using PhotoWeaving.App.Localization;
using PhotoWeaving.Core.Geometry;
using PhotoWeaving.Core.Model;

namespace PhotoWeaving.App.ViewModels;

/// <summary>Type of a set's geometry.</summary>
public enum SetKind
{
    Straight,
    Sine,
    Guide,
}

/// <summary>
/// Right panel for a regular set: type, angle, width, phase shift or amplitude/frequency/phase, gap
/// (switch keeps the width; background colour or transparency is the project's), sources applied cyclically and the
/// pattern of every pair with this set. The guide type is selectable; its curve is drawn on the canvas.
/// Every value change is checked against the strip and table limits before it reaches <see cref="ProjectEdits"/>.
/// </summary>
public sealed class StripSetInspectorViewModel : ObservableObject
{
    // Defaults when a set switches to a type it has not used in this session.
    public static readonly RelLength DefaultAmplitude = new(0.02);
    public const double DefaultFrequency = 3;
    /// <summary>Longest half length of the default guide, relative to the longer canvas side.</summary>
    public const double GuideHalfLength = 0.5;

    private readonly PanelEditor _editor;
    private readonly NumberFieldViewModel[] _fields;
    private SetSourceEntry? _selectedSource;
    private ChoiceItem? _sourceToAdd;
    private bool _isMultiExpanded;

    public StripSetInspectorViewModel(PanelEditor editor, StripSetId id, BackgroundEditorViewModel background,
        ShadowEditorViewModel shadow, Action showShadowSettings, Action showBackgroundSettings)
    {
        _editor = editor;
        Id = id;
        Background = background;
        Shadow = shadow;
        ShowShadowSettingsCommand = new RelayCommand(showShadowSettings);
        ShowBackgroundSettingsCommand = new RelayCommand(showBackgroundSettings);
        Kinds = new ObservableCollection<ChoiceItem>(Enum.GetValues<SetKind>().Select(k => new ChoiceItem(k, () => KindLabel(k))));

        Angle = new NumberFieldViewModel(editor, "Set_Angle", NumberKind.Angle, () => Set.Geometry.AngleDeg,
            v => EditSet(s => s with { Geometry = WithAngle(s.Geometry, v) }), -180, 180, plainDecimals: 1,
            defaultValue: () => ProjectEdits.DefaultSetAngle(Math.Max(0, Set.Number - 1)));
        Width = new NumberFieldViewModel(editor, "Set_Width", NumberKind.Length, () => Set.Width.Value,
            v => EditSet(s => s with { Width = new RelLength(v) }), 0.002, 0.25, defaultValue: () => StripSet.DefaultWidth.Value);
        Offset = new NumberFieldViewModel(editor, "Set_Offset", NumberKind.Length,
            () => (Set.Geometry as StraightGeometry)?.Offset.Value ?? 0,
            v => EditSet(s => s.Geometry is StraightGeometry g ? s with { Geometry = g with { Offset = new RelLength(v) } } : s), -0.25, 0.25,
            defaultValue: () => 0);
        Amplitude = new NumberFieldViewModel(editor, "Set_Amplitude", NumberKind.Length,
            () => (Set.Geometry as SineGeometry)?.Amplitude.Value ?? 0,
            v => EditSet(s => s.Geometry is SineGeometry g ? s with { Geometry = g with { Amplitude = new RelLength(v) } } : s), 0, 0.1,
            defaultValue: () => DefaultAmplitude.Value);
        Frequency = new NumberFieldViewModel(editor, "Set_Frequency", NumberKind.Plain,
            () => (Set.Geometry as SineGeometry)?.Frequency ?? 0,
            v => EditSet(s => s.Geometry is SineGeometry g ? s with { Geometry = g with { Frequency = v } } : s), 0, 20, plainDecimals: 2,
            defaultValue: () => DefaultFrequency);
        Phase = new NumberFieldViewModel(editor, "Set_Phase", NumberKind.Angle,
            () => (Set.Geometry as SineGeometry)?.PhaseDeg ?? 0,
            v => EditSet(s => s.Geometry is SineGeometry g ? s with { Geometry = g with { PhaseDeg = v } } : s), -180, 180, plainDecimals: 1,
            defaultValue: () => 0);
        GapWidth = new NumberFieldViewModel(editor, "Set_GapWidth", NumberKind.Length, () => Set.Gap.Width.Value,
            v => EditSet(s => s with { Gap = s.Gap with { Width = new RelLength(v) } }), 0, 0.05,
            defaultValue: () => GapSettings.Default.Width.Value);
        _fields = [Angle, Width, Offset, Amplitude, Frequency, Phase, GapWidth];

        AddSourceCommand = new RelayCommand(AddSource, () => _sourceToAdd is not null);
        RemoveSourceCommand = new RelayCommand(RemoveSource, () => _selectedSource is not null);
        MoveSourceUpCommand = new RelayCommand(() => MoveSource(-1), () => CanMoveSource(-1));
        MoveSourceDownCommand = new RelayCommand(() => MoveSource(+1), () => CanMoveSource(+1));
        Refresh();
    }

    public StripSetId Id { get; }
    public bool Exists => _editor.Project.StripSets.Any(s => s.Id == Id);
    private StripSet Set => _editor.Project.GetStripSet(Id);

    public string Title => _editor.SetTitle(Id);
    public BackgroundEditorViewModel Background { get; }

    /// <summary>Project shadow, the same one as on the canvas tab: the main switch and the shared parameters.</summary>
    public ShadowEditorViewModel Shadow { get; }

    /// <summary>The set's strips cast the project shadow (takes the place of the project switch while the project shadow is on).</summary>
    public bool CastsShadow
    {
        get => Set.CastsShadow;
        set
        {
            if (_editor.IsRefreshing || value == Set.CastsShadow) return;
            if (!_editor.Apply(p => ProjectEdits.SetStripSetCastsShadow(p, Id, value))) OnPropertyChanged();
        }
    }

    /// <summary>Opens the "Canvas &amp; shadow" tab at the shadow section (shadow parameters and project background).</summary>
    public RelayCommand ShowShadowSettingsCommand { get; }

    /// <summary>Opens the "Canvas &amp; shadow" tab at the project background (the colour of the gaps).</summary>
    public RelayCommand ShowBackgroundSettingsCommand { get; }

    public ObservableCollection<ChoiceItem> Kinds { get; }

    public SetKind Kind => Set.Geometry switch
    {
        SineGeometry => SetKind.Sine,
        BezierGuideGeometry => SetKind.Guide,
        _ => SetKind.Straight,
    };

    public ChoiceItem? SelectedKind
    {
        get => Kinds.First(k => (SetKind)k.Value == Kind);
        set
        {
            if (_editor.IsRefreshing || value is null || (SetKind)value.Value == Kind) return;
            if (!SwitchKind((SetKind)value.Value)) OnPropertyChanged();
        }
    }

    public bool IsStraight => Kind == SetKind.Straight;
    public bool IsSine => Kind == SetKind.Sine;
    public bool IsGuide => Kind == SetKind.Guide;

    public NumberFieldViewModel Angle { get; }
    public NumberFieldViewModel Width { get; }
    public NumberFieldViewModel Offset { get; }
    public NumberFieldViewModel Amplitude { get; }
    public NumberFieldViewModel Frequency { get; }
    public NumberFieldViewModel Phase { get; }
    public NumberFieldViewModel GapWidth { get; }

    /// <summary>Gap switch; turning it off keeps <see cref="GapWidth"/>.</summary>
    public bool GapEnabled
    {
        get => Set.Gap.Enabled;
        set
        {
            if (_editor.IsRefreshing || value == Set.Gap.Enabled) return;
            if (!EditSet(s => s with { Gap = s.Gap with { Enabled = value } })) OnPropertyChanged();
        }
    }

    /// <summary>Sources of the set in cycle order (strip 0 gets the first).</summary>
    public ObservableCollection<SetSourceEntry> Sources { get; } = [];
    public bool HasNoSources => Sources.Count == 0;

    /// <summary>
    /// The one photo on all strips of the set: the only source of the cycle, or null when the cycle is empty or alternates
    /// several photos. Choosing a photo replaces the whole cycle with it (one undo step).
    /// </summary>
    public ChoiceItem? SinglePhoto
    {
        get => Sources.Count == 1 ? AvailableSources.FirstOrDefault(c => (SourceId)c.Value == Sources[0].SourceId) : null;
        set
        {
            if (_editor.IsRefreshing || value is null) return;
            var sid = (SourceId)value.Value;
            if (Set.SourceIds is [var only] && only == sid) return;
            if (!EditSources(_ => [sid])) OnPropertyChanged();
        }
    }

    /// <summary>Text of the photo box when it shows no single photo: no photo, or several alternating.</summary>
    public string SinglePhotoPlaceholder => Sources.Count == 0
        ? Localizer.Instance["Set_PhotoNone"]
        : string.Format(CultureInfo.CurrentCulture, Localizer.Instance["Set_PhotoSeveral"], Sources.Count);

    /// <summary>The cycle editor (several photos alternating) is open; opens by itself while the set has more than one photo.</summary>
    public bool IsMultiExpanded
    {
        get => _isMultiExpanded;
        set => SetField(ref _isMultiExpanded, value);
    }

    public SetSourceEntry? SelectedSource
    {
        get => _selectedSource;
        set
        {
            if (!SetField(ref _selectedSource, value)) return;
            RefreshSourceCommands();
        }
    }

    /// <summary>Project sources that can be appended to the cycle (a source may repeat).</summary>
    public ObservableCollection<ChoiceItem> AvailableSources { get; } = [];

    public ChoiceItem? SourceToAdd
    {
        get => _sourceToAdd;
        set
        {
            if (SetField(ref _sourceToAdd, value)) AddSourceCommand.Refresh();
        }
    }

    public RelayCommand AddSourceCommand { get; }
    public RelayCommand RemoveSourceCommand { get; }
    public RelayCommand MoveSourceUpCommand { get; }
    public RelayCommand MoveSourceDownCommand { get; }

    public ObservableCollection<PairPatternViewModel> Pairs { get; } = [];
    public bool HasPairs => Pairs.Count > 0;

    /// <summary>Re-reads the project (after an edit, undo or redo).</summary>
    public void Refresh()
    {
        if (!Exists) return;
        _editor.Refreshing(() =>
        {
            OnPropertyChanged(nameof(Title));
            OnPropertyChanged(nameof(Kind));
            OnPropertyChanged(nameof(SelectedKind));
            OnPropertyChanged(nameof(IsStraight));
            OnPropertyChanged(nameof(IsSine));
            OnPropertyChanged(nameof(IsGuide));
            OnPropertyChanged(nameof(GapEnabled));
            OnPropertyChanged(nameof(CastsShadow));
            foreach (var f in _fields) f.Refresh();
            SyncSources();
            PairPatternViewModel.SyncPairs(_editor, Id, Pairs);
            OnPropertyChanged(nameof(HasPairs));
            Background.Refresh();
            Shadow.Refresh();
        });
    }

    /// <summary>After a unit or language change.</summary>
    public void RefreshTexts()
    {
        foreach (var k in Kinds) k.Refresh();
        foreach (var f in _fields) f.RefreshAll();
        foreach (var p in Pairs) p.RefreshTexts();
        Refresh();
    }

    public static string KindLabel(SetKind kind) => Localizer.Instance[kind switch
    {
        SetKind.Sine => "SetKind_Sine",
        SetKind.Guide => "SetKind_Guide",
        _ => "SetKind_Straight",
    }];

    public static string KindLabel(SetGeometry geometry) => KindLabel(geometry switch
    {
        SineGeometry => SetKind.Sine,
        BezierGuideGeometry => SetKind.Guide,
        _ => SetKind.Straight,
    });

    // ---- edits ----

    /// <summary>Validates the changed set (set limits) and applies only the changed parts. False when rejected.</summary>
    private bool EditSet(Func<StripSet, StripSet> change)
    {
        if (!Exists) return false;
        var p = _editor.Project;
        var set = p.GetStripSet(Id);
        var next = change(set);
        if (next == set) return true;
        if (Rejection(p, next) is { } message)
        {
            _editor.Reject(message);
            return false;
        }
        return _editor.Apply(q =>
        {
            if (next.Width != set.Width) q = ProjectEdits.SetStripSetWidth(q, Id, next.Width);
            if (next.Gap != set.Gap) q = ProjectEdits.SetStripSetGap(q, Id, next.Gap);
            if (next.Geometry != set.Geometry) q = ProjectEdits.SetStripSetGeometry(q, Id, next.Geometry);
            return q;
        });
    }

    private string? Rejection(Project p, StripSet next)
    {
        var l = Localizer.Instance;
        if (!next.Width.IsFinite || next.Width.Value <= 0) return l["Set_Error_Width"];
        if (!next.Gap.Width.IsFinite || next.Gap.Width.Value < 0) return l["Set_Error_Gap"];
        if (!next.Geometry.IsValid)
            return next.Geometry switch
            {
                BezierGuideGeometry => l["Set_Error_GuideTurnsBack"],
                SineGeometry => l["Set_Error_Sine"],
                _ => l["Set_Error_Geometry"],
            };
        if (!ProjectEdits.FitsStripLimit(p, next))
            return _editor.LimitText(ProjectEditError.StripLimit, [next.Id]);
        if (!ProjectEdits.FitsTableError(p, next))
            return _editor.LimitText(ProjectEditError.TableError, [next.Id]);
        return null;
    }

    private static SetGeometry WithAngle(SetGeometry g, double angle) => g switch
    {
        StraightGeometry s => s with { AngleDeg = angle },
        SineGeometry s => s with { AngleDeg = angle },
        BezierGuideGeometry b => b with { AngleDeg = angle },
        _ => g,
    };

    private bool SwitchKind(SetKind kind)
    {
        var current = Set.Geometry;
        _editor.RememberGeometry(Id, current);
        var angle = current.AngleDeg;
        SetGeometry next = kind switch
        {
            SetKind.Sine => _editor.RememberedGeometry(Id, typeof(SineGeometry)) is SineGeometry s
                ? s with { AngleDeg = angle }
                : new SineGeometry(angle, DefaultAmplitude, DefaultFrequency, 0),
            SetKind.Guide => _editor.RememberedGeometry(Id, typeof(BezierGuideGeometry)) is BezierGuideGeometry b
                             && (b with { AngleDeg = angle }).IsValid
                ? b with { AngleDeg = angle }
                : new BezierGuideGeometry(angle, DefaultGuide(angle, _editor.Project.Canvas.WidthPx, _editor.Project.Canvas.HeightPx)),
            _ => _editor.RememberedGeometry(Id, typeof(StraightGeometry)) is StraightGeometry t
                ? t with { AngleDeg = angle }
                : new StraightGeometry(angle, RelLength.Zero),
        };
        return EditSet(s => s with { Geometry = next });
    }

    /// <summary>
    /// Straight guide through the canvas centre along the set direction, at most <see cref="GuideHalfLength"/> to each
    /// side and ending on the canvas edge at the latest, so both end nodes lie on the canvas.
    /// </summary>
    public static BezierPath DefaultGuide(double angleDeg, int canvasWidthPx, int canvasHeightPx)
    {
        var rad = angleDeg * Math.PI / 180;
        var (cos, sin) = (Math.Cos(rad), Math.Sin(rad));
        double longer = Math.Max(1, Math.Max(canvasWidthPx, canvasHeightPx));
        double halfWidth = canvasWidthPx / (2 * longer), halfHeight = canvasHeightPx / (2 * longer);
        double half = GuideHalfLength;
        if (Math.Abs(cos) > 1e-12) half = Math.Min(half, halfWidth / Math.Abs(cos));
        if (Math.Abs(sin) > 1e-12) half = Math.Min(half, halfHeight / Math.Abs(sin));
        var (dx, dy) = (cos * half, sin * half);
        return BezierPath.Line(new RelPoint(-dx, -dy), new RelPoint(dx, dy));
    }

    // ---- sources ----

    private void SyncSources()
    {
        var p = _editor.Project;
        var ids = Set.SourceIds;
        var selectedIndex = _selectedSource?.Index;
        if (Sources.Count != ids.Count || Sources.Select(e => e.SourceId).Where((s, i) => s != ids[i]).Any())
        {
            Sources.Clear();
            for (var i = 0; i < ids.Count; i++) Sources.Add(new SetSourceEntry(i, ids[i]));
            SelectedSource = selectedIndex is { } si && si < Sources.Count ? Sources[si] : null;
        }
        foreach (var e in Sources) e.Name = string.Format(CultureInfo.CurrentCulture, Localizer.Instance["Set_SourceEntry"],
            e.Index + 1, _editor.SourceName(e.SourceId));
        OnPropertyChanged(nameof(HasNoSources));
        if (Sources.Count > 1) IsMultiExpanded = true;

        var available = p.Sources.Select(s => s.Id).ToList();
        if (!AvailableSources.Select(c => (SourceId)c.Value).SequenceEqual(available))
        {
            var keep = _sourceToAdd is null ? (SourceId?)null : (SourceId)_sourceToAdd.Value;
            AvailableSources.Clear();
            foreach (var sid in available) AvailableSources.Add(new ChoiceItem(sid, () => _editor.SourceName(sid)));
            SourceToAdd = AvailableSources.FirstOrDefault(c => (SourceId)c.Value == keep) ?? AvailableSources.FirstOrDefault();
        }
        else
        {
            foreach (var c in AvailableSources) c.Refresh();
        }
        OnPropertyChanged(nameof(SinglePhoto));
        OnPropertyChanged(nameof(SinglePhotoPlaceholder));
        RefreshSourceCommands();
    }

    private void AddSource()
    {
        if (_sourceToAdd is null) return;
        var sid = (SourceId)_sourceToAdd.Value;
        EditSources(list => list.Append(sid).ToList());
    }

    private void RemoveSource()
    {
        if (_selectedSource is not { } entry) return;
        EditSources(list =>
        {
            list.RemoveAt(entry.Index);
            return list;
        });
    }

    private bool CanMoveSource(int delta) =>
        _selectedSource is { } e && e.Index + delta >= 0 && e.Index + delta < Sources.Count;

    private void MoveSource(int delta)
    {
        if (!CanMoveSource(delta)) return;
        var from = _selectedSource!.Index;
        if (EditSources(list =>
            {
                (list[from], list[from + delta]) = (list[from + delta], list[from]);
                return list;
            }))
            SelectedSource = Sources[from + delta];
    }

    private bool EditSources(Func<List<SourceId>, List<SourceId>> change)
    {
        if (!Exists) return false;
        var list = change(Set.SourceIds.ToList());
        return _editor.Apply(p => ProjectEdits.SetStripSetSources(p, Id, list));
    }

    private void RefreshSourceCommands()
    {
        RemoveSourceCommand.Refresh();
        MoveSourceUpCommand.Refresh();
        MoveSourceDownCommand.Refresh();
        AddSourceCommand.Refresh();
    }
}

/// <summary>One position of a set's source cycle.</summary>
public sealed class SetSourceEntry(int index, SourceId sourceId) : ObservableObject
{
    private string _name = "";
    public int Index { get; } = index;
    public SourceId SourceId { get; } = sourceId;

    public string Name
    {
        get => _name;
        set => SetField(ref _name, value);
    }
}
