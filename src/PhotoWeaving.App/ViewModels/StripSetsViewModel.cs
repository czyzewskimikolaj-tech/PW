using System.Collections.ObjectModel;
using System.Globalization;
using PhotoWeaving.App.Localization;
using PhotoWeaving.Core.Model;

namespace PhotoWeaving.App.ViewModels;

/// <summary>
/// Sets section of the left panel: regular sets in list order (add, remove, reorder, limit of
/// <see cref="ProjectLimits.MaxStripSets"/> with an explanation) and, as the last row, the single Bézier strips as a
/// separate set outside the limit. The selected row decides what the right panel shows (<see cref="InspectorViewModel"/>).
/// </summary>
public sealed class StripSetsViewModel : ObservableObject
{
    private readonly PanelEditor _editor;
    private StripSetItemViewModel? _selected;

    public StripSetsViewModel(PanelEditor editor)
    {
        _editor = editor;
        BezierItem = new StripSetItemViewModel(StripSetId.BezierStrips);
        AddCommand = new RelayCommand(Add, () => CanAdd);
        RemoveCommand = new RelayCommand(RemoveSelected, () => _selected is { IsBezierGroup: false });
        MoveUpCommand = new RelayCommand(() => MoveSelected(-1), () => CanMove(-1));
        MoveDownCommand = new RelayCommand(() => MoveSelected(+1), () => CanMove(+1));
        RenameCommand = new RelayCommand(() => BeginRename(_selected!), () => _selected is { CanRename: true });
        Sync();
    }

    public const int MaxSets = ProjectLimits.MaxStripSets;

    public ObservableCollection<StripSetItemViewModel> Items { get; } = [];

    /// <summary>Row of the single Bézier strips; always present, after the regular sets.</summary>
    public StripSetItemViewModel BezierItem { get; }

    public StripSetItemViewModel? SelectedItem
    {
        get => _selected;
        set
        {
            if (value is not null && !Items.Contains(value)) value = null;
            if (!SetField(ref _selected, value)) return;
            RefreshCommands();
        }
    }

    public RelayCommand AddCommand { get; }
    public RelayCommand RemoveCommand { get; }
    public RelayCommand MoveUpCommand { get; }
    public RelayCommand MoveDownCommand { get; }
    /// <summary>Starts editing the name of the selected regular set (F2).</summary>
    public RelayCommand RenameCommand { get; }

    public int Count => _editor.Project.StripSets.Count;
    public bool CanAdd => ProjectEdits.CanAddStripSet(_editor.Project);
    public string CountText => string.Format(CultureInfo.CurrentCulture, Localizer.Instance["Sets_Count"], Count, MaxSets);
    /// <summary>Explains the limit once it is reached; empty below it.</summary>
    public string LimitText => CanAdd ? "" : string.Format(CultureInfo.CurrentCulture, Localizer.Instance["Sets_LimitReached"], MaxSets);

    public void Select(StripSetId id) => SelectedItem = Items.FirstOrDefault(i => i.Id == id);

    /// <summary>Mirrors the project: rows by id in list order, Bézier row last; keeps the selection by id.</summary>
    public void Sync()
    {
        var p = _editor.Project;
        var selectedId = _selected?.Id;
        var wanted = p.StripSets.Select(s => s.Id).Append(StripSetId.BezierStrips).ToList();
        var byId = Items.ToDictionary(i => i.Id);
        for (var i = 0; i < wanted.Count; i++)
        {
            var item = byId.TryGetValue(wanted[i], out var existing)
                ? existing
                : wanted[i].IsBezierStrips ? BezierItem : new StripSetItemViewModel(wanted[i]);
            var at = Items.IndexOf(item);
            if (at < 0) Items.Insert(i, item);
            else if (at != i) Items.Move(at, i);
        }
        while (Items.Count > wanted.Count) Items.RemoveAt(Items.Count - 1);
        foreach (var item in Items) item.Refresh(_editor);
        if (selectedId is { } id && Items.All(i => i.Id != id)) SelectedItem = null;
        OnPropertyChanged(nameof(Count));
        OnPropertyChanged(nameof(CanAdd));
        OnPropertyChanged(nameof(CountText));
        OnPropertyChanged(nameof(LimitText));
        RefreshCommands();
    }

    public void RefreshTexts()
    {
        foreach (var item in Items) item.Refresh(_editor);
        OnPropertyChanged(nameof(CountText));
        OnPropertyChanged(nameof(LimitText));
    }

    /// <summary>Starts editing the name of a regular set row with its current name.</summary>
    public void BeginRename(StripSetItemViewModel item)
    {
        if (!item.CanRename || !Items.Contains(item)) return;
        foreach (var other in Items) other.IsEditing = false;
        item.EditText = _editor.SetTitle(item.Id);
        item.IsEditing = true;
    }

    /// <summary>
    /// Applies the edited name as one undo step. An empty name or the default "Set N" (in the current language)
    /// returns the set to its default name, which follows the language; an unchanged name does nothing.
    /// </summary>
    public void CommitRename(StripSetItemViewModel item)
    {
        if (!item.IsEditing) return;
        item.IsEditing = false;
        if (_editor.Project.StripSets.FirstOrDefault(s => s.Id == item.Id) is not { } set) return;
        var text = Truncate(item.EditText.Trim(), StripSet.MaxNameLength).TrimEnd();
        string? name = text.Length == 0 || text == PanelEditor.DefaultSetTitle(set.Number) ? null : text;
        if (name == set.Name || !StripSet.IsValidName(name)) return;
        _editor.Apply(p => ProjectEdits.RenameStripSet(p, item.Id, name));
    }

    // Cuts at a UTF-16 boundary: a surrogate pair split in half would not encode. The text box limits input by
    // UTF-16 units too, so the text may already end with the high half of a pair.
    private static string Truncate(string text, int length)
    {
        if (text.Length > length) text = text[..length];
        return text.Length > 0 && char.IsHighSurrogate(text[^1]) ? text[..^1] : text;
    }

    public void CancelRename(StripSetItemViewModel item) => item.IsEditing = false;

    private void Add()
    {
        if (!CanAdd) return;
        StripSetId id = default;
        if (_editor.Apply(p => ProjectEdits.AddStripSet(p, out id))) Select(id);
    }

    private void RemoveSelected()
    {
        if (_selected is not { IsBezierGroup: false } item) return;
        _editor.Apply(p => ProjectEdits.RemoveStripSet(p, item.Id));
    }

    private bool CanMove(int delta)
    {
        if (_selected is not { IsBezierGroup: false } item) return false;
        var index = _editor.Project.StripSets.FindIndex(s => s.Id == item.Id);
        return index >= 0 && index + delta >= 0 && index + delta < _editor.Project.StripSets.Count;
    }

    private void MoveSelected(int delta)
    {
        if (!CanMove(delta)) return;
        var id = _selected!.Id;
        _editor.Apply(p => StripSetOrder.Move(p, id, p.StripSets.FindIndex(s => s.Id == id) + delta));
    }

    private void RefreshCommands()
    {
        AddCommand.Refresh();
        RemoveCommand.Refresh();
        MoveUpCommand.Refresh();
        MoveDownCommand.Refresh();
        RenameCommand.Refresh();
    }
}

/// <summary>Row of the set list: a regular set or the group of single Bézier strips.</summary>
public sealed class StripSetItemViewModel(StripSetId id) : ObservableObject
{
    private string _title = "";
    private string _detail = "";
    private bool _isEditing;
    private string _editText = "";

    public StripSetId Id { get; } = id;
    public bool IsBezierGroup => Id.IsBezierStrips;

    public string Title
    {
        get => _title;
        private set
        {
            if (!SetField(ref _title, value)) return;
            OnPropertyChanged(nameof(AccessibleName));
            OnPropertyChanged(nameof(RenameName));
        }
    }

    /// <summary>True while the row shows the name editor.</summary>
    public bool IsEditing
    {
        get => _isEditing;
        set
        {
            if (SetField(ref _isEditing, value)) OnPropertyChanged(nameof(CanRename));
        }
    }

    /// <summary>A regular set row that is not being edited: the row offers its rename button.</summary>
    public bool CanRename => !IsBezierGroup && !IsEditing;

    /// <summary>Name read by screen readers: the row text.</summary>
    public string AccessibleName => Detail.Length == 0 ? Title : Title + Localizer.Instance["List_Separator"] + Detail;

    /// <summary>Name read by screen readers for the row's rename button: it names the set.</summary>
    public string RenameName => string.Format(CultureInfo.CurrentCulture, Localizer.Instance["Sets_RenameItem"], Title);

    /// <summary>Name typed in the row editor.</summary>
    public string EditText
    {
        get => _editText;
        set => SetField(ref _editText, value ?? "");
    }

    public int MaxNameLength => StripSet.MaxNameLength;

    /// <summary>Type, angle and photos of a set, or the number of single Bézier strips.</summary>
    public string Detail
    {
        get => _detail;
        private set
        {
            if (SetField(ref _detail, value)) OnPropertyChanged(nameof(AccessibleName));
        }
    }

    internal void Refresh(PanelEditor editor)
    {
        var p = editor.Project;
        Title = editor.SetTitle(Id);
        OnPropertyChanged(nameof(RenameName));
        if (IsBezierGroup)
        {
            Detail = string.Format(CultureInfo.CurrentCulture, Localizer.Instance["Sets_BezierDetail"], p.BezierStrips.Count);
            return;
        }
        var set = p.StripSets.FirstOrDefault(s => s.Id == Id);
        if (set is null) return;
        var photos = set.SourceIds.Count == 0
            ? Localizer.Instance["Set_PhotoNone"]
            : string.Join(Localizer.Instance["List_Separator"], set.SourceIds.Distinct().Select(editor.SourceName));
        Detail = string.Format(CultureInfo.CurrentCulture, Localizer.Instance["Sets_ItemDetail"],
            StripSetInspectorViewModel.KindLabel(set.Geometry), set.Geometry.AngleDeg, photos);
    }
}

/// <summary>Order of regular sets. Core has no edit for it; a reorder keeps every invariant of <see cref="Project"/>.</summary>
internal static class StripSetOrder
{
    /// <summary>Moves set <paramref name="id"/> to <paramref name="newIndex"/> (position decides ties).</summary>
    public static Project Move(Project p, StripSetId id, int newIndex)
    {
        var index = p.StripSets.FindIndex(s => s.Id == id);
        if (index < 0) throw new KeyNotFoundException($"Unknown id {id}.");
        if (newIndex < 0 || newIndex >= p.StripSets.Count) throw new ArgumentOutOfRangeException(nameof(newIndex));
        if (newIndex == index) return p;
        var set = p.StripSets[index];
        return p with { StripSets = p.StripSets.RemoveAt(index).Insert(newIndex, set) };
    }
}
