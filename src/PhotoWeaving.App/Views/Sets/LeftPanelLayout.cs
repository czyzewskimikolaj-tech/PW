using Avalonia;
using Avalonia.Controls;

namespace PhotoWeaving.App.Views.Sets;

/// <summary>
/// Stacks the sources section, the divider and the sets section from the top, each at the height of its content, so the
/// free space collects in one block at the bottom. When both sections do not fit, the sources section keeps
/// <see cref="MinTopHeight"/> and at least half of the height (less when the sets need less), and the sets section takes
/// the rest; each list then scrolls inside its section with the buttons right under it.
/// </summary>
public sealed class LeftPanelLayout : Panel
{
    /// <summary>Room for four source rows, the header, the buttons and a three-line limit note.</summary>
    public const double MinTopHeight = 280;

    private double _naturalTop;
    private double _naturalBottom;

    protected override Size MeasureOverride(Size availableSize)
    {
        if (Children.Count != 3) return base.MeasureOverride(availableSize);
        var width = availableSize.Width;
        var natural = new Size(width, double.PositiveInfinity);
        foreach (var child in Children) child.Measure(natural);
        _naturalTop = Children[0].DesiredSize.Height;
        _naturalBottom = Children[2].DesiredSize.Height;
        var desired = new Size(Children.Max(c => c.DesiredSize.Width), Children.Sum(c => c.DesiredSize.Height));
        if (double.IsInfinity(availableSize.Height) || desired.Height <= availableSize.Height) return desired;

        var (top, bottom) = Split(availableSize.Height);
        Children[0].Measure(new Size(width, top));
        Children[2].Measure(new Size(width, bottom));
        return new Size(desired.Width, availableSize.Height);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        if (Children.Count != 3) return base.ArrangeOverride(finalSize);
        var divider = Children[1].DesiredSize.Height;
        double top = _naturalTop, bottom = _naturalBottom;
        if (top + divider + bottom > finalSize.Height) (top, bottom) = Split(finalSize.Height);
        Children[0].Arrange(new Rect(0, 0, finalSize.Width, top));
        Children[1].Arrange(new Rect(0, top, finalSize.Width, divider));
        Children[2].Arrange(new Rect(0, top + divider, finalSize.Width, bottom));
        return finalSize;
    }

    /// <summary>Heights of the two sections when their content is taller than <paramref name="height"/> together.</summary>
    private (double Top, double Bottom) Split(double height)
    {
        var room = Math.Max(0, height - Children[1].DesiredSize.Height);
        var top = Math.Min(Math.Min(_naturalTop, Math.Max(Math.Max(room - _naturalBottom, room / 2), MinTopHeight)), room);
        return (top, room - top);
    }
}
