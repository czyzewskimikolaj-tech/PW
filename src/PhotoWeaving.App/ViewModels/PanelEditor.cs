using System.Globalization;
using PhotoWeaving.App.Localization;
using PhotoWeaving.Core.History;
using PhotoWeaving.Core.Model;

namespace PhotoWeaving.App.ViewModels;

/// <summary>
/// Shared editing state of the set and canvas panels: every change goes through <see cref="ProjectViewModel.ApplyEdit(Func{Project, Project})"/>,
/// a slider drag is one <see cref="ProjectViewModel.BeginEdit"/> group, rejected values leave the project unchanged and
/// show <see cref="Error"/> (text from resources). Also holds the display unit of lengths (px, mm or %).
/// </summary>
public sealed class PanelEditor : ObservableObject
{
    private readonly Dictionary<(StripSetId, Type), SetGeometry> _geometryMemory = [];
    private EditGroup? _drag;
    private LengthUnit _lengthUnit = LengthUnit.Pixel;
    private string _error = "";
    private int _refreshing;

    public PanelEditor(ProjectViewModel owner) => Owner = owner ?? throw new ArgumentNullException(nameof(owner));

    public ProjectViewModel Owner { get; }
    public Project Project => Owner.Project;

    /// <summary>Unit in which lengths of sets and strips are shown and entered; the model stays relative.</summary>
    public LengthUnit LengthUnit
    {
        get => _lengthUnit;
        set
        {
            if (value is not (LengthUnit.Pixel or LengthUnit.Millimeter or LengthUnit.Percent)) return;
            if (SetField(ref _lengthUnit, value)) LengthUnitChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    public event EventHandler? LengthUnitChanged;

    /// <summary>Explanation of the last rejected value; empty after an accepted edit.</summary>
    public string Error
    {
        get => _error;
        private set
        {
            if (SetField(ref _error, value)) OnPropertyChanged(nameof(HasError));
        }
    }

    public bool HasError => _error.Length > 0;

    /// <summary>True while panels re-read the project; value pushes from controls are ignored then.</summary>
    public bool IsRefreshing => _refreshing > 0;

    public bool IsDragging => _drag is not null;

    /// <summary>Applies an edit as one undo step (or inside the open drag group). Exceptions of Core edits become a rejection.</summary>
    public bool Apply(Func<Project, Project> edit)
    {
        try
        {
            Owner.ApplyEdit(edit);
        }
        catch (ProjectEditException e)
        {
            Reject(LimitText(e.Error, e.Sets));
            return false;
        }
        catch (Exception e) when (e is ArgumentException or InvalidOperationException or KeyNotFoundException)
        {
            Reject(Localizer.Instance["Panel_Error_Rejected"]);
            return false;
        }
        ClearError();
        return true;
    }

    public void Reject(string message) => Error = message;

    /// <summary>Rejection of a set edit by the strip limit or the table error, naming the sets.</summary>
    public string LimitText(ProjectEditError error, IEnumerable<StripSetId> sets)
    {
        var list = sets.ToList();
        var names = string.Join(Localizer.Instance["List_Separator"], list.Select(SetTitle));
        if (error == ProjectEditError.StripLimit)
            return string.Format(CultureInfo.CurrentCulture, Localizer.Instance["Set_Error_StripLimit"], names, Core.Geometry.StripLimits.MaxStripsPerSet);
        // The sine advice (amplitude, frequency) does not fit a guide, whose table fails on too many corners.
        var guide = Project.StripSets.Any(s => list.Contains(s.Id) && s.Geometry is BezierGuideGeometry);
        var key = guide ? "Set_Error_TableErrorGuide" : "Set_Error_TableError";
        return string.Format(CultureInfo.CurrentCulture, Localizer.Instance[key], names, Core.Geometry.GuideTable.MaxAllowedErrorPx);
    }

    public void ClearError() => Error = "";

    public void BeginDrag() => _drag ??= Owner.BeginEdit();

    public void EndDrag()
    {
        var group = _drag;
        _drag = null;
        if (group is not null) Owner.EndEdit(group);
    }

    /// <summary>Runs <paramref name="refresh"/> with control pushes suppressed (sliders coerce, combo boxes reselect).</summary>
    public void Refreshing(Action refresh)
    {
        _refreshing++;
        try
        {
            refresh();
        }
        finally
        {
            _refreshing--;
        }
    }

    public double ToDisplay(RelLength length) => Units.FromRelative(length, _lengthUnit, Project.Canvas);

    public RelLength FromDisplay(double value) => Units.ToRelative(value, _lengthUnit, Project.Canvas);

    public string LengthUnitSymbol => UnitSymbol(_lengthUnit);

    public static string UnitSymbol(LengthUnit unit) => unit switch
    {
        LengthUnit.Pixel => Localizer.Instance["Unit_Px"],
        LengthUnit.Millimeter => Localizer.Instance["Unit_Mm"],
        LengthUnit.Centimeter => Localizer.Instance["Unit_Cm"],
        _ => Localizer.Instance["Unit_Percent"],
    };

    /// <summary>Decimals shown for a length in <paramref name="unit"/>.</summary>
    public static int Decimals(LengthUnit unit) => unit switch
    {
        LengthUnit.Pixel => 1,
        LengthUnit.Centimeter => 3,
        _ => 2,
    };

    /// <summary>Last geometry of a kind used by a set in this session, so switching the type back restores its values.</summary>
    public SetGeometry? RememberedGeometry(StripSetId set, Type kind) =>
        _geometryMemory.TryGetValue((set, kind), out var g) ? g : null;

    public void RememberGeometry(StripSetId set, SetGeometry geometry) => _geometryMemory[(set, geometry.GetType())] = geometry;

    /// <summary>Name the user gave the set, else "Set N" with the number the set got at creation.</summary>
    public string SetTitle(StripSetId id)
    {
        if (id.IsBezierStrips) return Localizer.Instance["Sets_BezierTitle"];
        var set = Project.StripSets.FirstOrDefault(s => s.Id == id);
        if (set?.Name is { } name) return name;
        return DefaultSetTitle(set?.Number ?? 0);
    }

    public static string DefaultSetTitle(int number) =>
        string.Format(CultureInfo.CurrentCulture, Localizer.Instance["Sets_ItemTitle"], number);

    public string SourceName(SourceId id)
    {
        var source = Project.Sources.FirstOrDefault(s => s.Id == id);
        return source is null ? id.ToString() : Path.GetFileName(source.File.Path);
    }
}
