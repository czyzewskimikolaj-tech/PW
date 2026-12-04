using System.Collections.ObjectModel;
using System.Globalization;
using PhotoWeaving.App.Localization;
using PhotoWeaving.Core.Model;

namespace PhotoWeaving.App.ViewModels;

/// <summary>
/// Right panel for the single Bézier strips: the stacking list (add, remove, reorder, limit
/// <see cref="ProjectLimits.MaxBezierStrips"/>), width and source of the selected strip, and the pattern with every
/// regular set. Curves are drawn and edited on the canvas with the Curve tool; Add gives <see cref="BezierPath.DefaultStrip"/>.
/// </summary>
public sealed class BezierStripsInspectorViewModel : ObservableObject
{
    private readonly PanelEditor _editor;
    private BezierStripItemViewModel? _selected;

    public BezierStripsInspectorViewModel(PanelEditor editor, ShadowEditorViewModel shadow, Action showShadowSettings)
    {
        _editor = editor;
        Shadow = shadow;
        ShowShadowSettingsCommand = new RelayCommand(showShadowSettings);
        Width = new NumberFieldViewModel(editor, "Set_Width", NumberKind.Length,
            () => SelectedStrip?.Width.Value ?? 0, SetWidth, 0.002, 0.25, defaultValue: () => NewStripWidth.Value);
        AddCommand = new RelayCommand(Add, () => CanAdd);
        RemoveCommand = new RelayCommand(Remove, () => _selected is not null);
        MoveUpCommand = new RelayCommand(() => Move(+1), () => CanMove(+1));
        MoveDownCommand = new RelayCommand(() => Move(-1), () => CanMove(-1));
        Refresh();
    }

    public string Title => _editor.SetTitle(StripSetId.BezierStrips);

    /// <summary>Strips from the top of the stack (last in the model list) down.</summary>
    public ObservableCollection<BezierStripItemViewModel> Items { get; } = [];

    public BezierStripItemViewModel? SelectedItem
    {
        get => _selected;
        set
        {
            if (!SetField(ref _selected, value)) return;
            OnPropertyChanged(nameof(HasSelection));
            _editor.Refreshing(() =>
            {
                Width.Refresh();
                OnPropertyChanged(nameof(SelectedSourceOption));
                OnPropertyChanged(nameof(CastsShadow));
            });
            RefreshCommands();
        }
    }

    public bool HasSelection => _selected is not null;
    public bool IsEmpty => Items.Count == 0;
    public bool CanAdd => ProjectEdits.CanAddBezierStrip(_editor.Project);
    public string LimitText => CanAdd ? "" : string.Format(CultureInfo.CurrentCulture, Localizer.Instance["Bezier_LimitReached"], ProjectLimits.MaxBezierStrips);

    public NumberFieldViewModel Width { get; }

    /// <summary>"No source" (transparent strip) and the project sources.</summary>
    public ObservableCollection<ChoiceItem> SourceOptions { get; } = [];

    public ChoiceItem? SelectedSourceOption
    {
        get
        {
            if (SelectedStrip is not { } strip) return null;
            return SourceOptions.FirstOrDefault(o => Equals(o.Value, strip.SourceId?.Value ?? 0));
        }
        set
        {
            if (_editor.IsRefreshing || value is null || SelectedStrip is not { } strip) return;
            var raw = (int)value.Value;
            SourceId? source = raw == 0 ? null : new SourceId(raw);
            if (source == strip.SourceId) return;
            if (!_editor.Apply(p => ProjectEdits.SetBezierStripSource(p, strip.Id, source))) OnPropertyChanged();
        }
    }

    public RelayCommand AddCommand { get; }
    public RelayCommand RemoveCommand { get; }
    public RelayCommand MoveUpCommand { get; }
    public RelayCommand MoveDownCommand { get; }

    public ObservableCollection<PairPatternViewModel> Pairs { get; } = [];
    public bool HasPairs => Pairs.Count > 0;

    /// <summary>Project shadow, the same one as on the canvas tab: the main switch and the shared parameters.</summary>
    public ShadowEditorViewModel Shadow { get; }

    /// <summary>Opens the "Canvas &amp; shadow" tab at the shadow section.</summary>
    public RelayCommand ShowShadowSettingsCommand { get; }

    /// <summary>The selected strip casts the project shadow (takes the place of the project switch while the project shadow is on).</summary>
    public bool CastsShadow
    {
        get => SelectedStrip?.CastsShadow ?? false;
        set
        {
            if (_editor.IsRefreshing || SelectedStrip is not { } strip || value == strip.CastsShadow) return;
            if (!_editor.Apply(p => ProjectEdits.SetBezierStripCastsShadow(p, strip.Id, value))) OnPropertyChanged();
        }
    }

    private BezierStrip? SelectedStrip =>
        _selected is null ? null : _editor.Project.BezierStrips.FirstOrDefault(b => b.Id == _selected.Id);

    public void Refresh()
    {
        _editor.Refreshing(() =>
        {
            var p = _editor.Project;
            var wanted = p.BezierStrips.Reverse().Select(b => b.Id).ToList();
            if (!Items.Select(i => i.Id).SequenceEqual(wanted))
            {
                var keep = _selected?.Id;
                Items.Clear();
                foreach (var id in wanted) Items.Add(new BezierStripItemViewModel(id));
                SelectedItem = Items.FirstOrDefault(i => i.Id == keep);
            }
            foreach (var item in Items) item.Refresh(_editor);

            var options = new List<int> { 0 };
            options.AddRange(p.Sources.Select(s => s.Id.Value));
            if (!SourceOptions.Select(o => (int)o.Value).SequenceEqual(options))
            {
                SourceOptions.Clear();
                foreach (var raw in options)
                    SourceOptions.Add(new ChoiceItem(raw, () => raw == 0 ? Localizer.Instance["Bezier_NoSource"] : _editor.SourceName(new SourceId(raw))));
            }
            foreach (var o in SourceOptions) o.Refresh();

            PairPatternViewModel.SyncPairs(_editor, StripSetId.BezierStrips, Pairs);
            OnPropertyChanged(nameof(Title));
            OnPropertyChanged(nameof(HasPairs));
            OnPropertyChanged(nameof(IsEmpty));
            OnPropertyChanged(nameof(CanAdd));
            OnPropertyChanged(nameof(LimitText));
            OnPropertyChanged(nameof(SelectedSourceOption));
            OnPropertyChanged(nameof(CastsShadow));
            Width.Refresh();
            Shadow.Refresh();
        });
        RefreshCommands();
    }

    public void RefreshTexts()
    {
        Width.RefreshAll();
        foreach (var p in Pairs) p.RefreshTexts();
        Refresh();
    }

    private bool SetWidth(double value)
    {
        if (SelectedStrip is not { } strip) return false;
        if (!double.IsFinite(value) || value <= 0)
        {
            _editor.Reject(Localizer.Instance["Set_Error_Width"]);
            return false;
        }
        return _editor.Apply(p => ProjectEdits.SetBezierStripWidth(p, strip.Id, new RelLength(value)));
    }

    /// <summary>Width of a new strip.</summary>
    public static RelLength NewStripWidth => StripSet.DefaultWidth;

    /// <summary>Selects strip <paramref name="id"/> in the list (none when it is not there).</summary>
    public void Select(BezierStripId id) => SelectedItem = Items.FirstOrDefault(i => i.Id == id);

    /// <summary>Adds a strip on top of the stack with <see cref="NewStripWidth"/>, the first project source and
    /// <paramref name="path"/> (null: <see cref="BezierPath.DefaultStrip"/>) as one undo step, and selects it.</summary>
    public bool AddStrip(BezierPath? path)
    {
        if (!CanAdd) return false;
        BezierStripId id = default;
        var source = _editor.Project.Sources.Count > 0 ? _editor.Project.Sources[0].Id : (SourceId?)null;
        if (!_editor.Apply(p => ProjectEdits.AddBezierStrip(p, NewStripWidth, source, out id, path))) return false;
        Select(id);
        return true;
    }

    private void Add() => AddStrip(null);

    private void Remove()
    {
        if (_selected is not { } item) return;
        _editor.Apply(p => ProjectEdits.RemoveBezierStrip(p, item.Id));
    }

    /// <summary><paramref name="delta"/> in model order: +1 moves the strip up the stack.</summary>
    private bool CanMove(int delta)
    {
        if (_selected is not { } item) return false;
        var index = _editor.Project.BezierStrips.FindIndex(b => b.Id == item.Id);
        return index >= 0 && index + delta >= 0 && index + delta < _editor.Project.BezierStrips.Count;
    }

    private void Move(int delta)
    {
        if (!CanMove(delta)) return;
        var id = _selected!.Id;
        if (_editor.Apply(p => ProjectEdits.MoveBezierStrip(p, id, p.BezierStrips.FindIndex(b => b.Id == id) + delta)))
            SelectedItem = Items.FirstOrDefault(i => i.Id == id);
    }

    private void RefreshCommands()
    {
        AddCommand.Refresh();
        RemoveCommand.Refresh();
        MoveUpCommand.Refresh();
        MoveDownCommand.Refresh();
    }
}

/// <summary>Row of the Bézier strip list.</summary>
public sealed class BezierStripItemViewModel(BezierStripId id) : ObservableObject
{
    private string _title = "";
    private string _detail = "";

    public BezierStripId Id { get; } = id;

    public string Title
    {
        get => _title;
        private set => SetField(ref _title, value);
    }

    public string Detail
    {
        get => _detail;
        private set => SetField(ref _detail, value);
    }

    internal void Refresh(PanelEditor editor)
    {
        var strip = editor.Project.BezierStrips.FirstOrDefault(b => b.Id == Id);
        if (strip is null) return;
        Title = string.Format(CultureInfo.CurrentCulture, Localizer.Instance["Bezier_ItemTitle"], Id.Value);
        Detail = strip.SourceId is { } sid ? editor.SourceName(sid) : Localizer.Instance["Bezier_NoSource"];
    }
}
