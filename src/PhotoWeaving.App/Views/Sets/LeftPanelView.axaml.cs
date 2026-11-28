using Avalonia.Controls;

namespace PhotoWeaving.App.Views.Sets;

/// <summary>Container of the left panel: sources view and sets view.</summary>
public partial class LeftPanelView : UserControl
{
    public LeftPanelView() => InitializeComponent();

    public LeftPanelView(Control sources, Control sets) : this()
    {
        SourcesSlot.Content = sources;
        SetsSlot.Content = sets;
    }
}
