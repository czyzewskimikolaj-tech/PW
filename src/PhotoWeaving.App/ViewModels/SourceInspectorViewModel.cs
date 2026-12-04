using PhotoWeaving.App.Localization;
using PhotoWeaving.Core.Model;

namespace PhotoWeaving.App.ViewModels;

/// <summary>
/// Right panel for the source selected in the source list: X and Y of the source centre relative to the
/// canvas centre in the shared length unit, scale as pixel magnification in percent, rotation in degrees about the
/// source centre, and "Wypełnij kadr", "Dopasuj" and "Wyzeruj". Each field edit or button is one undo step, a slider
/// or spinner drag one group (<see cref="PanelEditor.BeginDrag"/>). Math: <see cref="SourceTransformMath"/>.
/// </summary>
public sealed class SourceInspectorViewModel : ObservableObject
{
    // Slider ranges in model units; the fields accept any value the model accepts.
    public const double OffsetSliderRange = 0.5;
    public const double ScaleSliderMinimum = 5;
    public const double ScaleSliderMaximum = 400;

    private readonly PanelEditor _editor;
    private readonly NumberFieldViewModel[] _fields;

    public SourceInspectorViewModel(PanelEditor editor, SourceId id)
    {
        _editor = editor;
        Id = id;
        X = new NumberFieldViewModel(editor, "SourceInspector_X", NumberKind.Length, () => Source.Transform.Offset.X,
            v => Edit(s => SourceTransformMath.WithOffset(s.Transform, s.Transform.Offset with { X = v })), -OffsetSliderRange, OffsetSliderRange,
            defaultValue: () => NewSourceTransform.Offset.X);
        Y = new NumberFieldViewModel(editor, "SourceInspector_Y", NumberKind.Length, () => Source.Transform.Offset.Y,
            v => Edit(s => SourceTransformMath.WithOffset(s.Transform, s.Transform.Offset with { Y = v })), -OffsetSliderRange, OffsetSliderRange,
            defaultValue: () => NewSourceTransform.Offset.Y);
        Scale = new NumberFieldViewModel(editor, "SourceInspector_Scale", NumberKind.Percent,
            () => SourceTransformMath.MagnificationPercent(_editor.Project.Canvas, Source),
            v => Edit(s => SourceTransformMath.WithMagnificationPercent(_editor.Project.Canvas, s, v)), ScaleSliderMinimum, ScaleSliderMaximum, plainDecimals: 1,
            defaultValue: () => SourceTransformMath.MagnificationPercent(_editor.Project.Canvas, Source with { Transform = NewSourceTransform }));
        Rotation = new NumberFieldViewModel(editor, "SourceInspector_Rotation", NumberKind.Angle, () => Source.Transform.RotationDeg,
            v => Edit(s => SourceTransformMath.WithRotation(s.Transform, v)), -180, 180, plainDecimals: 1,
            defaultValue: () => NewSourceTransform.RotationDeg);
        _fields = [X, Y, Scale, Rotation];

        FillCommand = new RelayCommand(() => Edit(s => SourceTransformMath.Fill(_editor.Project.Canvas, s)));
        FitCommand = new RelayCommand(() => Edit(s => SourceTransformMath.Fit(_editor.Project.Canvas, s)));
        ResetCommand = new RelayCommand(() => Edit(s => SourceTransformMath.Reset(_editor.Project.Canvas, s)));
        Refresh();
    }

    public SourceId Id { get; }
    public bool Exists => _editor.Project.Sources.Any(s => s.Id == Id);
    private Source Source => _editor.Project.Sources.First(s => s.Id == Id);

    /// <summary>Framing a newly added source gets: "Wypełnij kadr" without rotation.</summary>
    private SourceTransform NewSourceTransform =>
        Framing.Fill(_editor.Project.Canvas, Source with { Transform = SourceTransform.Default });

    public string Title => _editor.SourceName(Id);

    public NumberFieldViewModel X { get; }
    public NumberFieldViewModel Y { get; }
    public NumberFieldViewModel Scale { get; }
    public NumberFieldViewModel Rotation { get; }

    public RelayCommand FillCommand { get; }
    public RelayCommand FitCommand { get; }
    public RelayCommand ResetCommand { get; }

    public bool IsUpscaled => Exists && Framing.PixelMagnification(_editor.Project.Canvas, Source) > 1 + Framing.UpscaleTolerance;

    public void Refresh()
    {
        if (!Exists) return;
        _editor.Refreshing(() =>
        {
            OnPropertyChanged(nameof(Title));
            OnPropertyChanged(nameof(IsUpscaled));
            foreach (var f in _fields) f.Refresh();
        });
    }

    /// <summary>After a unit or language change.</summary>
    public void RefreshTexts()
    {
        foreach (var f in _fields) f.RefreshAll();
        Refresh();
    }

    private bool Edit(Func<Source, SourceTransform> change)
    {
        if (!Exists) return false;
        var next = change(Source);
        if (next == Source.Transform) return true;
        if (!next.IsValid)
        {
            _editor.Reject(Localizer.Instance["SourceInspector_Error_Invalid"]);
            return false;
        }
        return _editor.Apply(p => ProjectEdits.SetSourceTransform(p, Id, next));
    }
}
