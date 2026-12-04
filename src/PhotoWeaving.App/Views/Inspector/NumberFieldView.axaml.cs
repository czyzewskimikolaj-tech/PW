using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using PhotoWeaving.App.ViewModels;

namespace PhotoWeaving.App.Views.Inspector;

/// <summary>
/// Number field with a slider. Pointer press on the slider or on a spinner button of the field opens an edit group,
/// release or capture loss closes it, so a drag or a held (repeating) spinner arrow is one undo step.
/// </summary>
public partial class NumberFieldView : UserControl
{
    public NumberFieldView()
    {
        InitializeComponent();
        Slider.AddHandler(PointerPressedEvent, OnSliderPressed, RoutingStrategies.Tunnel, handledEventsToo: true);
        Slider.AddHandler(PointerReleasedEvent, OnSliderReleased, RoutingStrategies.Tunnel | RoutingStrategies.Bubble, handledEventsToo: true);
        Slider.AddHandler(PointerCaptureLostEvent, OnSliderCaptureLost, RoutingStrategies.Direct | RoutingStrategies.Bubble, handledEventsToo: true);
        Field.AddHandler(PointerPressedEvent, OnFieldPressed, RoutingStrategies.Tunnel, handledEventsToo: true);
        // Bubble only: the spinner button clicks on release, which must still fall inside the group.
        Field.AddHandler(PointerReleasedEvent, OnSliderReleased, RoutingStrategies.Bubble, handledEventsToo: true);
        Field.AddHandler(PointerCaptureLostEvent, OnSliderCaptureLost, RoutingStrategies.Direct | RoutingStrategies.Bubble, handledEventsToo: true);
    }

    private NumberFieldViewModel? Model => DataContext as NumberFieldViewModel;

    private void OnSliderPressed(object? sender, PointerPressedEventArgs e)
    {
        // Handled by SliderReset: the double click reset the value and must not open a drag group.
        if (!e.Handled) Model?.BeginDrag();
    }

    private void OnFieldPressed(object? sender, PointerPressedEventArgs e)
    {
        if (e.Source is Visual v && (v is RepeatButton || v.FindAncestorOfType<RepeatButton>() is not null)) Model?.BeginDrag();
    }

    private void OnSliderReleased(object? sender, PointerReleasedEventArgs e) => Model?.EndDrag();

    private void OnSliderCaptureLost(object? sender, PointerCaptureLostEventArgs e) => Model?.EndDrag();
}
