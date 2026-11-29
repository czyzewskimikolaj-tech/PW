using Avalonia.Controls;
using Avalonia.Interactivity;
using PhotoWeaving.App.Localization;
using PhotoWeaving.App.ViewModels;

namespace PhotoWeaving.App.Views.Export;

/// <summary>Modal window for the cache folder and limit; Apply hands both to the project at once, Cancel changes nothing.</summary>
public partial class CacheSettingsWindow : Window
{
    public CacheSettingsWindow()
    {
        InitializeComponent();
        Opened += (_, _) => ExportWindow.FitToScreen(this);
        Opened += (_, _) => Localizer.Instance.CultureChanged += OnCultureChanged;
        Closed += (_, _) => Localizer.Instance.CultureChanged -= OnCultureChanged;
    }

    private void OnCultureChanged(object? sender, EventArgs e) => (DataContext as CacheSettingsViewModel)?.RefreshTexts();

    /// <summary>The settings were applied before the window closed.</summary>
    public bool Applied { get; private set; }

    private void OnApplyClick(object? sender, RoutedEventArgs e)
    {
        if (DataContext is CacheSettingsViewModel settings && settings.Apply())
        {
            Applied = true;
            Close();
        }
    }

    private void OnCancelClick(object? sender, RoutedEventArgs e) => Close();
}
