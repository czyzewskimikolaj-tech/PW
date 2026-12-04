using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using PhotoWeaving.App.ViewModels;

namespace PhotoWeaving.App.Views.Sets;

public partial class StripSetsView : UserControl
{
    public StripSetsView()
    {
        InitializeComponent();
        // Tunnel: Enter and Esc reach the name editor's handler before the text box and the list.
        AddHandler(KeyDownEvent, OnNameKeyDown, RoutingStrategies.Tunnel);
    }

    private StripSetsViewModel? Sets => DataContext as StripSetsViewModel;

    // Double-click on a regular set row edits its name in place.
    private void OnListDoubleTapped(object? sender, TappedEventArgs e)
    {
        if (e.Source is TextBox) return;
        if ((e.Source as StyledElement)?.DataContext is StripSetItemViewModel item) Sets?.BeginRename(item);
    }

    // The pencil in a row selects the row and opens the same name editor as a double-click.
    private void OnRenameClick(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: StripSetItemViewModel item } || Sets is not { } sets) return;
        sets.SelectedItem = item;
        sets.BeginRename(item);
        e.Handled = true;
    }

    private void OnNameKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Source is not TextBox { Name: "NameBox", DataContext: StripSetItemViewModel { IsEditing: true } item }) return;
        if (e.Key == Key.Enter) Sets?.CommitRename(item);
        else if (e.Key == Key.Escape) Sets?.CancelRename(item);
        else return;
        e.Handled = true;
        SetList.Focus();
    }

    private void OnNameLostFocus(object? sender, RoutedEventArgs e)
    {
        if (sender is TextBox { DataContext: StripSetItemViewModel item }) Sets?.CommitRename(item);
    }

    private void OnNamePropertyChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
    {
        if (e.Property != IsVisibleProperty || sender is not TextBox { IsVisible: true } box) return;
        box.Focus();
        box.SelectAll();
    }
}
