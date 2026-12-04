using System.Reflection;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Controls.Primitives;
using Avalonia.Media;
using Avalonia.Media.TextFormatting;
using Avalonia.VisualTree;

namespace PhotoWeaving.App.Tests;

/// <summary>
/// Finds cut or overflowing content in an arranged visual tree.
/// <list type="bullet">
/// <item>Every element that draws must lie inside its root and inside every ancestor that clips (ClipToBounds).
/// Content inside a ScrollContentPresenter is scrollable, not cut: it is exempt from the clip rule, and only its part
/// left visible by the clipping ancestors is checked against the root.</item>
/// <item>Every text must fit its own box: not trimmed (unless its tooltip shows the whole text), not wider,
/// no line lost below the box, and no word broken inside because it is longer than the box.</item>
/// <item>No text overlaps another text or an icon of the same layer (a popup or an overlay covers the window by design).</item>
/// </list>
/// Elements that are not shown are skipped: not effectively visible, fully transparent (themselves or an
/// ancestor), a Popup placeholder (it draws nothing where it is placed; an open popup is a root of its own) and
/// elements that draw nothing themselves (a container without a visible background or border).
/// </summary>
internal static class LayoutInspector
{
    /// <summary>Layout rounding at 125/150 % moves edges by up to one device pixel.</summary>
    private const double Tolerance = 0.75;

    /// <summary>Overlap up to this in either direction is anti-aliasing at touching edges, not content drawn over content.</summary>
    private const double OverlapTolerance = 1.0;

    public static List<string> FindProblems(Visual root) => FindProblems(root, out _);

    public static List<string> FindProblems(Visual root, out int textsChecked)
    {
        var problems = new List<string>();
        textsChecked = 0;
        var rootRect = new Rect(root.Bounds.Size);
        var texts = new List<Ink>();
        var icons = new List<Ink>();
        foreach (var visual in root.GetVisualDescendants())
        {
            if (!IsShown(visual, root)) continue;
            var rect = RectIn(visual, root);
            if (rect is null) continue;

            if (visual is TextBlock text && !string.IsNullOrEmpty(text.Text))
            {
                if (CheckText(text, problems) is { } ink && VisibleRect(text, ink, root) is { } shownText)
                    texts.Add(new Ink(text, shownText, Layer(text, root)));
                textsChecked++;
            }
            else if (IsIcon(visual) && !visual.GetVisualAncestors().TakeWhile(a => !ReferenceEquals(a, root)).Any(IsIcon)
                     && VisibleRect(visual, new Rect(visual.Bounds.Size), root) is { } shownIcon)
            {
                icons.Add(new Ink(visual, shownIcon, Layer(visual, root)));
            }

            if (visual.Bounds.Width <= 0 || visual.Bounds.Height <= 0 || !Draws(visual)) continue;
            // What a clipping ancestor hides does not reach the window (scrolled content of a text field or a list).
            if (VisibleRect(visual, new Rect(visual.Bounds.Size), root) is { } shown && !Contains(rootRect, shown))
                problems.Add($"{Describe(visual)} {Fmt(shown)} leaves the window {Fmt(rootRect)}");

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
        FindOverlaps(texts, icons, problems);
        return problems;
    }

    /// <summary>Name of the status bar of the main window, the one place where a trimmed text passes.</summary>
    internal const string StatusBarName = "StatusBarArea";

    private static bool InStatusBar(TextBlock text) =>
        text.GetVisualAncestors().OfType<Control>().Any(a => a.Name == StatusBarName);

    /// <summary>Name of the detail line of a set row (type, angle, photos), shortened on purpose like the status bar.</summary>
    internal const string SetDetailName = "SetDetailText";

    /// <summary>
    /// A text shortened on purpose: one line with an ellipsis whose whole text is in a tooltip, either its own in the
    /// status bar or the one of its list row for the set detail line.
    /// </summary>
    internal static bool TrimmedOnPurpose(TextBlock text)
    {
        if (text.TextTrimming == TextTrimming.None || text.TextWrapping != TextWrapping.NoWrap) return false;
        if (InStatusBar(text)) return ToolTip.GetTip(text) as string == text.Text;
        return text.Name == SetDetailName
               && text.GetVisualAncestors().OfType<ListBoxItem>().FirstOrDefault() is { } row
               && ToolTip.GetTip(row) is string tip && tip.Contains(text.Text!, StringComparison.Ordinal);
    }

    /// <summary>Checks one text; returns the rectangle its lines cover in its own coordinates, or null when it has no room.</summary>
    private static Rect? CheckText(TextBlock text, List<string> problems)
    {
        if (text.Bounds.Width < 1 || text.Bounds.Height < 1)
        {
            problems.Add($"{Describe(text)} has no room ({Num(text.Bounds.Width)}×{Num(text.Bounds.Height)})");
            return null;
        }
        var layout = text.TextLayout;
        var inner = text.Bounds.Size.Deflate(text.Padding);
        if (layout.TextLines.Any(line => line.HasCollapsed) && !TrimmedOnPurpose(text))
            problems.Add($"{Describe(text)} is trimmed to {inner.Width:0.#} DIP");
        // A wrapped line keeps the space it broke at; that space is not drawn, so it does not count.
        var width = text.TextWrapping == TextWrapping.NoWrap ? layout.WidthIncludingTrailingWhitespace : layout.Width;
        if (width > inner.Width + Tolerance)
            problems.Add($"{Describe(text)} needs {width:0.#} DIP, has {inner.Width:0.#}");

        // The arranged layout takes the box height as its limit and drops the lines below it, so a wrapped text is
        // measured again without that limit. A single line is kept even when the box is lower than the line.
        if (text.TextWrapping == TextWrapping.NoWrap)
        {
            if (layout.Height > inner.Height + Tolerance)
                problems.Add($"{Describe(text)} needs height {layout.Height:0.#} DIP, has {inner.Height:0.#}");
        }
        else
        {
            using var full = Unbounded(text, inner.Width);
            if (full.Height > inner.Height + Tolerance)
                problems.Add($"{Describe(text)} needs height {full.Height:0.#} DIP, has {inner.Height:0.#}");
            if (BrokenWord(text.Text!, full) is { } word)
                problems.Add($"{Describe(text)} breaks the word \"{word}\" longer than {inner.Width:0.#} DIP");
        }

        Rect? ink = null;
        double y = text.Padding.Top;
        foreach (var line in layout.TextLines)
        {
            var lineRect = new Rect(text.Padding.Left + line.Start, y, Math.Max(line.Width, 0), line.Height);
            ink = ink is { } r ? r.Union(lineRect) : lineRect;
            y += line.Height;
        }
        return ink;
    }

    private static TextLayout Unbounded(TextBlock text, double width) => new(
        text.Text, new Typeface(text.FontFamily, text.FontStyle, text.FontWeight, text.FontStretch), text.FontSize,
        text.Foreground, text.TextAlignment, text.TextWrapping, TextTrimming.None, text.TextDecorations, text.FlowDirection,
        width, double.PositiveInfinity,
        text.LineHeight, text.LetterSpacing, 0, text.FontFeatures, null);

    /// <summary>The word a line break falls inside (a letter or digit on both sides of the break), or null.</summary>
    private static string? BrokenWord(string text, TextLayout layout)
    {
        var lines = layout.TextLines;
        for (var i = 0; i < lines.Count - 1; i++)
        {
            int end = lines[i].FirstTextSourceIndex + lines[i].Length;
            if (end <= 0 || end >= text.Length) continue;
            if (!char.IsLetterOrDigit(text[end - 1]) || !char.IsLetterOrDigit(text[end])) continue;
            int start = end, stop = end;
            while (start > 0 && !char.IsWhiteSpace(text[start - 1])) start--;
            while (stop < text.Length && !char.IsWhiteSpace(text[stop])) stop++;
            return text[start..stop];
        }
        return null;
    }

    /// <summary>A drawn text or icon: the part left visible, in root coordinates, and the layer it is drawn in.</summary>
    private sealed record Ink(Visual Visual, Rect Rect, Visual Layer);

    /// <summary>The nearest popup, overlay or top level holding <paramref name="visual"/>; content of different layers covers each other by design.</summary>
    private static Visual Layer(Visual visual, Visual root) =>
        visual.GetVisualAncestors().TakeWhile(a => !ReferenceEquals(a, root))
            .FirstOrDefault(a => a is OverlayPopupHost or OverlayLayer or AdornerLayer or TopLevel) ?? root;

    private static void FindOverlaps(List<Ink> texts, List<Ink> icons, List<string> problems)
    {
        for (var i = 0; i < texts.Count; i++)
        {
            for (var j = i + 1; j < texts.Count; j++)
                Overlap(texts[i], texts[j], problems);
            foreach (var icon in icons)
                Overlap(texts[i], icon, problems);
        }
    }

    private static void Overlap(Ink a, Ink b, List<string> problems)
    {
        if (!ReferenceEquals(a.Layer, b.Layer)) return;
        var both = a.Rect.Intersect(b.Rect);
        if (both.Width <= OverlapTolerance || both.Height <= OverlapTolerance) return;
        if (a.Visual.IsVisualAncestorOf(b.Visual) || b.Visual.IsVisualAncestorOf(a.Visual)) return;
        problems.Add($"{Describe(a.Visual)} {Fmt(a.Rect)} overlaps {Describe(b.Visual)} {Fmt(b.Rect)}");
    }

    /// <summary>The part of <paramref name="local"/> left after every clipping ancestor, in root coordinates; null when nothing is left.</summary>
    private static Rect? VisibleRect(Visual visual, Rect local, Visual root)
    {
        if (visual.TransformToVisual(root) is not { } m) return null;
        var rect = local.TransformToAABB(m);
        foreach (var ancestor in visual.GetVisualAncestors())
        {
            if (ReferenceEquals(ancestor, root)) break;
            if (!ancestor.ClipToBounds || RectIn(ancestor, root) is not { } clip) continue;
            rect = rect.Intersect(clip);
        }
        return rect.Width > 0 && rect.Height > 0 ? rect : null;
    }

    private static bool IsShown(Visual visual, Visual root)
    {
        if (!visual.IsEffectivelyVisible || visual is Popup) return false;
        for (Visual? v = visual; v is not null && !ReferenceEquals(v, root); v = v.GetVisualParent())
            if (v.Opacity <= 0) return false;
        return true;
    }

    private static bool IsIcon(Visual v) => v is PathIcon or Image or Avalonia.Controls.Shapes.Path;

    /// <summary>Whether the element itself puts anything on screen (its children are checked on their own).</summary>
    private static bool Draws(Visual v) => v switch
    {
        TextBlock => true,
        Border b => Visible(b.Background) || (Visible(b.BorderBrush) && b.BorderThickness != default),
        ContentPresenter c => Visible(c.Background) || (Visible(c.BorderBrush) && c.BorderThickness != default),
        Panel p => Visible(p.Background),
        _ => RendersItself(v.GetType()),
    };

    private static bool Visible(IBrush? brush) =>
        brush is not null && brush.Opacity > 0 && brush is not ISolidColorBrush { Color.A: 0 };

    private static readonly Dictionary<Type, bool> RenderOverrides = [];

    /// <summary>Whether the type overrides <see cref="Visual.Render"/>; layout and templated controls without it draw nothing.</summary>
    private static bool RendersItself(Type type)
    {
        lock (RenderOverrides)
        {
            if (!RenderOverrides.TryGetValue(type, out bool renders))
            {
                var declaring = type.GetMethod(nameof(Visual.Render), BindingFlags.Public | BindingFlags.Instance, [typeof(DrawingContext)])?.DeclaringType;
                renders = declaring is not null && !declaring.IsAssignableFrom(typeof(TemplatedControl));
                RenderOverrides[type] = renders;
            }
            return renders;
        }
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
