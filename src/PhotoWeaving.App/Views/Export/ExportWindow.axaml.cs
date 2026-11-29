using Avalonia;
using Avalonia.Controls;
using Avalonia.Data;
using Avalonia.Data.Converters;
using Avalonia.Interactivity;

namespace PhotoWeaving.App.Views.Export;

/// <summary>
/// Modal export window over <see cref="ViewModels.ExportViewModel"/>. Closing it does not stop a running export; opening it again
/// shows the progress. The window never grows past the working area of its screen; the list of files scrolls instead.
/// </summary>
public partial class ExportWindow : Window
{
    public static readonly IValueConverter IsPositive = new FuncValueConverter<int, bool>(n => n > 0);

    public ExportWindow()
    {
        InitializeComponent();
        Opened += (_, _) => FitToScreen(this);
    }

    private void OnCloseClick(object? sender, RoutedEventArgs e) => Close();

    /// <summary>
    /// Raised before the export command runs. The colour field writes its text on focus loss, and Enter starts the
    /// export while the field still has the focus, so the typed text is written first.
    /// </summary>
    private void OnStartClick(object? sender, RoutedEventArgs e)
    {
        if (FocusManager?.GetFocusedElement() is TextBox box)
            BindingOperations.GetBindingExpressionBase(box, TextBox.TextProperty)?.UpdateSource();
    }

    /// <summary>Limits the size of <paramref name="window"/> to the working area of its screen (DIP).</summary>
    internal static void FitToScreen(Window window)
    {
        var screen = window.Screens.ScreenFromWindow(window) ?? window.Screens.Primary;
        if (screen is null) return;
        var area = screen.WorkingArea.Size.ToSize(screen.Scaling);
        // Caption and borders of the system frame stay outside the client size.
        var available = new Size(Math.Max(0, area.Width - 16), Math.Max(0, area.Height - 40));
        window.MaxWidth = available.Width;
        window.MaxHeight = available.Height;
        if (window.Width > available.Width) window.Width = available.Width;
        if (window.Height > available.Height) window.Height = available.Height;
    }
}
