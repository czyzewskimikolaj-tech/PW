using System.Windows.Input;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;

namespace PhotoWeaving.App.Views.Inspector;

/// <summary>
/// Double click with the left button on a slider runs <see cref="CommandProperty"/> (reset to the default value) instead of
/// moving the thumb. The check is a class handler, so it runs before the slider's own tunnel handlers and before handlers
/// added on the instance; the pressed event is marked handled.
/// </summary>
public static class SliderReset
{
    public static readonly AttachedProperty<ICommand?> CommandProperty =
        AvaloniaProperty.RegisterAttached<Slider, ICommand?>("Command", typeof(SliderReset));

    static SliderReset() =>
        InputElement.PointerPressedEvent.AddClassHandler<Slider>(OnPressed, RoutingStrategies.Tunnel);

    public static ICommand? GetCommand(Slider slider) => slider.GetValue(CommandProperty);

    public static void SetCommand(Slider slider, ICommand? value) => slider.SetValue(CommandProperty, value);

    private static void OnPressed(Slider slider, PointerPressedEventArgs e)
    {
        if (e.Handled || e.ClickCount < 2 || !e.GetCurrentPoint(slider).Properties.IsLeftButtonPressed) return;
        if (GetCommand(slider) is not { } command || !command.CanExecute(null)) return;
        e.Handled = true;
        command.Execute(null);
    }
}
