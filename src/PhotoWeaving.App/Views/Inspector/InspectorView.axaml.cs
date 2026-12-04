using System;
using System.Linq;
using Avalonia.Controls;
using Avalonia.Threading;
using Avalonia.VisualTree;
using PhotoWeaving.App.ViewModels;

namespace PhotoWeaving.App.Views.Inspector;

public partial class InspectorView : UserControl
{
    private PanelsViewModel? _panels;

    public InspectorView()
    {
        InitializeComponent();
        DataContextChanged += OnDataContextChanged;
    }

    private void OnDataContextChanged(object? sender, EventArgs e)
    {
        if (_panels is not null)
        {
            _panels.ShadowSettingsRequested -= OnShadowSettingsRequested;
            _panels.BackgroundSettingsRequested -= OnBackgroundSettingsRequested;
        }
        _panels = DataContext as PanelsViewModel;
        if (_panels is not null)
        {
            _panels.ShadowSettingsRequested += OnShadowSettingsRequested;
            _panels.BackgroundSettingsRequested += OnBackgroundSettingsRequested;
        }
    }

    private void OnShadowSettingsRequested(object? sender, EventArgs e) => BringIntoView("ShadowRoot");

    private void OnBackgroundSettingsRequested(object? sender, EventArgs e) => BringIntoView("BackgroundRoot");

    /// <summary>Brings a named section of the canvas tab into view once the tab is laid out.</summary>
    private void BringIntoView(string name) =>
        Dispatcher.UIThread.Post(() =>
            this.GetVisualDescendants().OfType<Control>().FirstOrDefault(c => c.Name == name)?.BringIntoView(),
            DispatcherPriority.Loaded);
}
