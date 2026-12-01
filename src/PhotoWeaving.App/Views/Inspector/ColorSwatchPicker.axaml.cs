using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Data;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Immutable;
using Avalonia.VisualTree;
using PhotoWeaving.App.ViewModels;

namespace PhotoWeaving.App.Views.Inspector;

/// <summary>
/// Swatch of a <c>#RRGGBB</c> colour that opens a grid of preset colours, also from the keyboard (Enter opens it,
/// the arrows move between presets, Enter picks). Picking a preset writes
/// <see cref="ColorHex"/> once, so a bound project colour gets one undo step per pick.
/// Below the presets a free RGB picker previews its colour on the swatch only and writes <see cref="ColorHex"/> once
/// when the grid closes, so dragging across the spectrum is one undo step as well. Escape closes the grid without writing it;
/// any other way of closing (a click outside, switching to another window, closing the window) keeps the previewed colour.
/// The grid opens to the left of the swatch, which keeps showing the colour while it is picked.
/// </summary>
public partial class ColorSwatchPicker : UserControl
{
    public static readonly StyledProperty<string?> ColorHexProperty =
        AvaloniaProperty.Register<ColorSwatchPicker, string?>(nameof(ColorHex), defaultBindingMode: BindingMode.TwoWay);

    /// <summary>Neutrals from white to black, then warm and cool backgrounds from light to dark.</summary>
    public static IReadOnlyList<string> Presets { get; } =
    [
        "#FFFFFF", "#E6E6E6", "#BFBFBF", "#8C8C8C",
        "#595959", "#333333", "#1A1A1A", "#000000",
        "#FAF3E6", "#EBDCC5", "#C9A97E", "#6B4A2E",
        "#EAF0F5", "#C5D3E0", "#7F95AB", "#2B3A4A",
    ];

    private const int Columns = 8;
    private const double PresetSize = 22;

    private readonly Flyout _flyout;
    private readonly ColorView _colorView;
    private string? _pending;
    private bool _syncing;

    public ColorSwatchPicker()
    {
        InitializeComponent();
        var grid = new UniformGrid { Columns = Columns, HorizontalAlignment = HorizontalAlignment.Left };
        foreach (string hex in Presets) grid.Children.Add(CreatePreset(hex));
        grid.KeyDown += OnGridKeyDown;
        _colorView = new ColorView
        {
            Name = "CustomColorView",
            IsAlphaEnabled = false,
            IsAlphaVisible = false,
            IsAccentColorsVisible = false,
            IsColorPaletteVisible = false,
            IsColorPreviewVisible = false,
            Height = double.NaN,
        };
        _colorView.ColorChanged += OnCustomColorChanged;
        var content = new StackPanel { Spacing = 8 };
        content.Children.Add(grid);
        content.Children.Add(_colorView);
        content.AddHandler(KeyDownEvent, OnContentKeyDown, RoutingStrategies.Tunnel);
        _flyout = new Flyout { Content = content, Placement = PlacementMode.LeftEdgeAlignedTop };
        _flyout.Opening += (_, _) => SyncCustomColor();
        _flyout.Closed += (_, _) => CommitCustomColor();
        SwatchButton.Flyout = _flyout;
        UpdateSwatch();
    }

    public string? ColorHex
    {
        get => GetValue(ColorHexProperty);
        set => SetValue(ColorHexProperty, value);
    }

    /// <summary>Applies a preset and closes the grid.</summary>
    public void Pick(string hex)
    {
        _pending = null;
        _flyout.Hide();
        if (!string.Equals(ColorHex, hex, StringComparison.OrdinalIgnoreCase)) ColorHex = hex;
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == ColorHexProperty) UpdateSwatch();
    }

    private void SyncCustomColor()
    {
        _pending = null;
        if (!BackgroundEditorViewModel.TryParse(ColorHex, out var c)) return;
        _syncing = true;
        try
        {
            _colorView.Color = Color.FromRgb(c.R, c.G, c.B);
        }
        finally
        {
            _syncing = false;
        }
    }

    private void OnCustomColorChanged(object? sender, ColorChangedEventArgs e)
    {
        if (_syncing || !_flyout.IsOpen) return;
        _pending = $"#{e.NewColor.R:X2}{e.NewColor.G:X2}{e.NewColor.B:X2}";
        UpdateSwatch();
    }

    private void CommitCustomColor()
    {
        var pending = _pending;
        _pending = null;
        if (pending is not null && !string.Equals(ColorHex, pending, StringComparison.OrdinalIgnoreCase)) ColorHex = pending;
        else UpdateSwatch();
    }

    private void UpdateSwatch() =>
        SwatchFill.Background = BackgroundEditorViewModel.TryParse(_pending ?? ColorHex, out var c)
            ? new ImmutableSolidColorBrush(Color.FromRgb(c.R, c.G, c.B))
            : Brushes.Transparent;

    /// <summary>Escape closes the grid without writing the free colour, so the swatch returns to the colour it had on opening.</summary>
    private void OnContentKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key != Key.Escape) return;
        e.Handled = true;
        Cancel();
    }

    /// <summary>Closes the grid and drops the previewed free colour.</summary>
    public void Cancel()
    {
        _pending = null;
        _flyout.Hide();
        UpdateSwatch();
    }

    /// <summary>Arrow keys move the focus across the grid, stopping at its edges.</summary>
    private static void OnGridKeyDown(object? sender, KeyEventArgs e)
    {
        var grid = (UniformGrid)sender!;
        int step = e.Key switch
        {
            Key.Left => -1,
            Key.Right => 1,
            Key.Up => -Columns,
            Key.Down => Columns,
            _ => 0,
        };
        if (step == 0 || e.Source is not Control source) return;
        if (source.FindAncestorOfType<Button>(includeSelf: true) is not { } preset) return;
        int index = grid.Children.IndexOf(preset);
        if (index < 0) return;
        int next = index + step;
        bool sameRow = Math.Abs(step) != 1 || next / Columns == index / Columns;
        if (next >= 0 && next < grid.Children.Count && sameRow) grid.Children[next].Focus(NavigationMethod.Directional);
        e.Handled = true;
    }

    private Button CreatePreset(string hex)
    {
        BackgroundEditorViewModel.TryParse(hex, out var c);
        var fill = new Border
        {
            Width = PresetSize,
            Height = PresetSize,
            CornerRadius = new CornerRadius(3),
            BorderThickness = new Thickness(1),
            Background = new ImmutableSolidColorBrush(Color.FromRgb(c.R, c.G, c.B)),
        };
        fill.Bind(Border.BorderBrushProperty, fill.GetResourceObservable("Pw.Brush.BorderStrong"));
        var button = new Button
        {
            Content = fill,
            Padding = new Thickness(2),
            Margin = new Thickness(1),
            MinWidth = 0,
            MinHeight = 0,
            Background = Brushes.Transparent,
            BorderThickness = new Thickness(0),
            HorizontalAlignment = HorizontalAlignment.Center,
            Tag = hex,
        };
        ToolTip.SetTip(button, hex);
        AutomationProperties.SetName(button, hex);
        button.Click += (_, _) => Pick(hex);
        return button;
    }
}
