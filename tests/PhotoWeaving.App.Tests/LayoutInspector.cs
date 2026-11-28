using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Media;
using Avalonia.VisualTree;

namespace PhotoWeaving.App.Tests;

/// <summary>
/// Finds cut or overflowing content in an arranged visual tree:
/// every visible element must lie inside its root and inside every ancestor that clips
/// (ClipToBounds), and every text must fit its own box without trimming or overflow.
/// Content inside a ScrollContentPresenter is scrollable, not cut, and is exempt from the clip rule.
/// </summary>
internal static class LayoutInspector
{
    /// <summary>Layout rounding at 125/150 % moves edges by up to one device pixel.</summary>
    private const double Tolerance = 0.75;

    public static List<string> FindProblems(Visual root) => FindProblems(root, out _);

    public static List<string> FindProblems(Visual root, out int textsChecked)
    {
        var problems = new List<string>();
        textsChecked = 0;
        var rootRect = new Rect(root.Bounds.Size);
        foreach (var visual in root.GetVisualDescendants())
        {
            if (!visual.IsEffectivelyVisible || visual.Opacity <= 0) continue;
            var rect = RectIn(visual, root);
            if (rect is null) continue;

            if (visual is TextBlock text && !string.IsNullOrEmpty(text.Text))
            {
                CheckText(text, problems);
                textsChecked++;
            }

            if (visual.Bounds.Width <= 0 || visual.Bounds.Height <= 0) continue;
            if (!Contains(rootRect, rect.Value))
                problems.Add($"{Describe(visual)} {Fmt(rect.Value)} leaves the window {Fmt(rootRect)}");

            foreach (var ancestor in visual.GetVisualAncestors())
            {
                if (ReferenceEquals(ancestor, root)) break;
                if (ancestor is ScrollContentPresenter) break;
                if (!ancestor.ClipToBounds) continue;
                var clip = RectIn(ancestor, root);
                if (clip is { } c && !Contains(c, rect.Value))
                {
                    problems.Add($"{Describe(visual)} {Fmt(rect.Value)} is clipped by {Describe(ancestor)} {Fmt(c)}");
                    break;
                }
            }
        }
        return problems;
    }

    private static void CheckText(TextBlock text, List<string> problems)
    {
        if (text.Bounds.Width < 1 || text.Bounds.Height < 1)
        {
            problems.Add($"{Describe(text)} has no room ({Num(text.Bounds.Width)}×{Num(text.Bounds.Height)})");
            return;
        }
        var layout = text.TextLayout;
        var inner = text.Bounds.Size.Deflate(text.Padding);
        if (layout.TextLines.Any(line => line.HasCollapsed))
            problems.Add($"{Describe(text)} is trimmed to {inner.Width:0.#} DIP");
        // A wrapped line keeps the space it broke at; that space is not drawn, so it does not count.
        var width = text.TextWrapping == TextWrapping.NoWrap ? layout.WidthIncludingTrailingWhitespace : layout.Width;
        if (width > inner.Width + Tolerance)
            problems.Add($"{Describe(text)} needs {width:0.#} DIP, has {inner.Width:0.#}");
        if (layout.Height > inner.Height + Tolerance)
            problems.Add($"{Describe(text)} needs height {layout.Height:0.#} DIP, has {inner.Height:0.#}");
    }

    public static Rect? RectIn(Visual visual, Visual root) =>
        visual.TransformToVisual(root) is { } m ? new Rect(visual.Bounds.Size).TransformToAABB(m) : null;

    private static bool Contains(Rect outer, Rect inner) =>
        inner.X >= outer.X - Tolerance && inner.Y >= outer.Y - Tolerance
        && inner.Right <= outer.Right + Tolerance && inner.Bottom <= outer.Bottom + Tolerance;

    private static string Describe(Visual v)
    {
        string name = v is StyledElement { Name: { Length: > 0 } n } ? "#" + n : "";
        string text = v is TextBlock t ? $" \"{t.Text}\"" : "";
        var owner = v.GetVisualAncestors().OfType<StyledElement>().FirstOrDefault(a => !string.IsNullOrEmpty(a.Name));
        string inOwner = owner is null ? "" : $" in #{owner.Name}";
        return $"{v.GetType().Name}{name}{text}{inOwner}";
    }

    // Invariant: reports are parsed back (PanelsTests.OverflowDip) and must not depend on the machine culture (pl-PL: "128,8").
    private static string Fmt(Rect r) => $"[{Num(r.X)},{Num(r.Y)} {Num(r.Width)}×{Num(r.Height)}]";

    private static string Num(double v) => v.ToString("0.#", System.Globalization.CultureInfo.InvariantCulture);
}
