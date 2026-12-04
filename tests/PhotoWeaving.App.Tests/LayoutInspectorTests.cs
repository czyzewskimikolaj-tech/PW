using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.VisualTree;

namespace PhotoWeaving.App.Tests;

/// <summary>The cut detector itself: each known defect is reported, fitting content is not.</summary>
public class LayoutInspectorTests
{
    [Fact]
    public void Reports_overflowing_trimmed_clipped_and_outside_content() => Ui.Run(() =>
    {
        var overflow = new TextBlock { Name = "Overflow", Width = 40, Text = "A text much longer than forty DIP" };
        var trimmed = new TextBlock { Name = "Trimmed", Width = 40, Text = "Another long text", TextTrimming = TextTrimming.CharacterEllipsis };
        var fits = new TextBlock { Name = "Fits", Text = "OK", HorizontalAlignment = HorizontalAlignment.Left };
        var clipped = new Border { Name = "Clipped", Width = 100, Height = 10, Background = Brushes.Gray, HorizontalAlignment = HorizontalAlignment.Left };
        var clipHost = new Border { Width = 50, Height = 10, ClipToBounds = true, HorizontalAlignment = HorizontalAlignment.Left, Child = clipped };
        var outside = new Border { Name = "Outside", Width = 20, Height = 20, Background = Brushes.Gray };
        Canvas.SetLeft(outside, 1000);
        // Not shown or drawing nothing, each placed outside the window: none is reported.
        var hidden = new Border { Name = "Hidden", Width = 20, Height = 20, Background = Brushes.Gray, IsVisible = false };
        Canvas.SetLeft(hidden, 1000);
        var faded = new Border { Name = "FadedChild", Width = 20, Height = 20, Background = Brushes.Gray };
        var fadedHost = new Border { Opacity = 0, Child = faded };
        Canvas.SetLeft(fadedHost, 1000);
        var transparent = new Border { Name = "Transparent", Width = 20, Height = 20, Background = Brushes.Transparent };
        Canvas.SetLeft(transparent, 1000);
        var layoutOnly = new StackPanel { Name = "LayoutOnly", Width = 20, Height = 20 };
        Canvas.SetLeft(layoutOnly, 1000);
        var closedPopup = new Popup { Name = "ClosedPopup", Width = 200, Height = 20, Child = new TextBlock { Text = "Popup content" } };
        Canvas.SetLeft(closedPopup, 1000);
        // A text field narrower than its text: the text scrolls inside the field and is clipped by it.
        var field = new TextBox { Name = "LongField", Width = 120, HorizontalAlignment = HorizontalAlignment.Left, Text = new string('x', 300) };
        var shortened = new TextBlock
        {
            Name = "ShortenedWithTip", Width = 40, Text = "A long text shown whole in its tooltip", TextTrimming = TextTrimming.CharacterEllipsis,
        };
        ToolTip.SetTip(shortened, shortened.Text);
        var statusBar = new Border { Name = LayoutInspector.StatusBarName, Child = shortened };
        // Outside the status bar a tooltip does not excuse trimming.
        var tipElsewhere = new TextBlock
        {
            Name = "TrimmedWithTip", Width = 40, Text = "A long text shown whole in its tooltip", TextTrimming = TextTrimming.CharacterEllipsis,
        };
        ToolTip.SetTip(tipElsewhere, tipElsewhere.Text);
        var window = new Window
        {
            Width = 400,
            Height = 300,
            Content = new StackPanel
            {
                Children =
                {
                    overflow, trimmed, fits, clipHost, statusBar, tipElsewhere, field,
                    new Canvas { Height = 20, Children = { outside, hidden, fadedHost, transparent, layoutOnly, closedPopup } },
                },
            },
        };
        window.Show();
        try
        {
            window.CaptureRenderedFrame()?.Dispose();
            var problems = LayoutInspector.FindProblems(window);
            string all = string.Join("\n", problems);
            Assert.Contains(problems, p => p.Contains("#Overflow") && p.Contains("needs"));
            Assert.Contains(problems, p => p.Contains("#Trimmed ") && p.Contains("trimmed"));
            Assert.Contains(problems, p => p.Contains("#TrimmedWithTip") && p.Contains("trimmed"));
            Assert.Contains(problems, p => p.Contains("#Clipped") && p.Contains("clipped by"));
            Assert.Contains(problems, p => p.Contains("#Outside") && p.Contains("leaves the window"));
            Assert.DoesNotContain(problems, p => p.Contains("#Fits"));
            Assert.True(shortened.TextLayout.TextLines[0].HasCollapsed, "the tooltip case must be trimmed");
            Assert.True(field.GetVisualDescendants().OfType<Avalonia.Controls.Presenters.TextPresenter>().Single().Bounds.Width > 400,
                "the field's text must reach past the window");
            Assert.True(problems.Count == 5, all);
        }
        finally
        {
            window.Close();
        }
    });

    /// <summary>
    /// The detail line of a set row may be shortened only with an ellipsis and with its whole text in the row tooltip;
    /// the same line without the row tooltip, or cut without an ellipsis, is reported.
    /// </summary>
    [Fact]
    public void Set_detail_line_passes_only_when_shortened_on_purpose() => Ui.Run(() =>
    {
        const string detail = "Straight, 135° · a-very-long-photo-name.png";
        TextBlock Detail(TextTrimming trimming) => new()
        {
            Name = LayoutInspector.SetDetailName, Width = 60, Text = detail, TextTrimming = trimming,
            HorizontalAlignment = HorizontalAlignment.Left,
        };
        var onPurpose = Detail(TextTrimming.CharacterEllipsis);
        var withTip = new ListBoxItem { Content = onPurpose };
        ToolTip.SetTip(withTip, "Set 1, " + detail);
        var noTip = new ListBoxItem { Content = Detail(TextTrimming.CharacterEllipsis) };
        var notTrimmed = new ListBoxItem { Content = Detail(TextTrimming.None) };
        ToolTip.SetTip(notTrimmed, "Set 1, " + detail);
        var window = new Window
        {
            Width = 400,
            Height = 300,
            Content = new StackPanel { Children = { withTip, noTip, notTrimmed } },
        };
        window.Show();
        try
        {
            window.CaptureRenderedFrame()?.Dispose();
            var problems = LayoutInspector.FindProblems(window);
            string all = string.Join("\n", problems);
            Assert.True(onPurpose.TextLayout.TextLines[0].HasCollapsed, "the tooltip case must be trimmed");
            Assert.True(LayoutInspector.TrimmedOnPurpose(onPurpose));
            Assert.Single(problems, p => p.Contains("trimmed"));
            Assert.Single(problems, p => p.Contains("needs"));
            Assert.True(problems.Count == 2, all);
        }
        finally
        {
            window.Close();
        }
    });

    /// <summary>
    /// Width rules for text: a NoWrap text wider than its box is reported; a word longer than a wrapped box is
    /// broken inside the word by Avalonia 12 (Wrap and WrapWithOverflow alike) and is reported as broken; a text
    /// wrapped between words is not, and the space a wrapped line broke at is not drawn and does not count.
    /// </summary>
    [Fact]
    public void Reports_too_wide_text_and_broken_words_but_not_the_trailing_space_of_a_wrapped_line() => Ui.Run(() =>
    {
        const double fontSize = 40;
        var word = new TextBlock { Text = "aaaa", FontSize = fontSize, HorizontalAlignment = HorizontalAlignment.Left };
        var wordSpace = new TextBlock { Text = "aaaa ", FontSize = fontSize, HorizontalAlignment = HorizontalAlignment.Left };
        var noWrap = new TextBlock { Name = "NoWrap", Text = "aaaa aaaa", FontSize = fontSize, HorizontalAlignment = HorizontalAlignment.Left };
        var longWord = new TextBlock
        {
            Name = "LongWord", Text = "aaaaaaaaaaaa", FontSize = fontSize, TextWrapping = TextWrapping.Wrap,
            HorizontalAlignment = HorizontalAlignment.Left,
        };
        var wrapped = new TextBlock
        {
            Name = "Wrapped", Text = "aaaa aaaa", FontSize = fontSize, TextWrapping = TextWrapping.Wrap,
            HorizontalAlignment = HorizontalAlignment.Left,
        };
        var window = new Window
        {
            Width = 800,
            Height = 400,
            Content = new StackPanel { Children = { word, wordSpace, noWrap, longWord, wrapped } },
        };
        window.Show();
        try
        {
            window.CaptureRenderedFrame()?.Dispose();
            double wordWidth = word.TextLayout.Width;
            double space = wordSpace.TextLayout.WidthIncludingTrailingWhitespace - wordWidth;
            Assert.True(space > 4, $"space {space}");
            // Room for "aaaa" and half a space: "aaaa aaaa" breaks after the space, which then sticks out.
            double box = wordWidth + space / 2;
            noWrap.Width = box;
            longWord.Width = box;
            wrapped.Width = box;
            word.IsVisible = wordSpace.IsVisible = false;
            window.CaptureRenderedFrame()?.Dispose();
            Assert.Equal(2, wrapped.TextLayout.TextLines.Count);
            Assert.True(wrapped.TextLayout.WidthIncludingTrailingWhitespace > box + 1, "the case must cover the trailing space");

            var problems = LayoutInspector.FindProblems(window);
            string all = string.Join("\n", problems);
            Assert.True(longWord.TextLayout.TextLines.Count > 1 && longWord.TextLayout.Width <= box, "the long word is broken");
            Assert.Contains(problems, p => p.Contains("#NoWrap") && p.Contains("needs") && !p.Contains("height"));
            Assert.Contains(problems, p => p.Contains("#LongWord") && p.Contains("breaks the word \"aaaaaaaaaaaa\""));
            Assert.DoesNotContain(problems, p => p.Contains("#Wrapped"));
            Assert.True(problems.Count == 2, all);
        }
        finally
        {
            window.Close();
        }
    });

    /// <summary>
    /// Height rule: a wrapped text in a box lower than its lines loses the lines below the box (the arranged
    /// layout drops them) and is reported; the same text in a box tall enough is not.
    /// </summary>
    [Fact]
    public void Reports_text_cut_at_the_bottom_but_not_text_that_fits() => Ui.Run(() =>
    {
        const string text = "one two three four five six";
        var cut = new TextBlock { Name = "Cut", Width = 60, Height = 20, Text = text, TextWrapping = TextWrapping.Wrap, HorizontalAlignment = HorizontalAlignment.Left };
        var tall = new TextBlock { Name = "Tall", Width = 60, Text = text, TextWrapping = TextWrapping.Wrap, HorizontalAlignment = HorizontalAlignment.Left };
        var window = new Window { Width = 400, Height = 300, Content = new StackPanel { Children = { cut, tall } } };
        window.Show();
        try
        {
            window.CaptureRenderedFrame()?.Dispose();
            Assert.True(tall.TextLayout.TextLines.Count > 2, "the text must need more lines than the low box holds");
            var problems = LayoutInspector.FindProblems(window);
            string all = string.Join("\n", problems);
            Assert.Contains(problems, p => p.Contains("#Cut") && p.Contains("needs height"));
            Assert.True(problems.Count == 1, all);
        }
        finally
        {
            window.Close();
        }
    });

    /// <summary>
    /// Overlap rule: an icon drawn over a label and two texts drawn over each other are reported; a label next
    /// to an icon, a text scrolled out of view under another one and a text of the overlay layer over the window
    /// content are not.
    /// </summary>
    [Fact]
    public void Reports_icon_or_text_over_a_label_but_not_content_side_by_side() => Ui.Run(() =>
    {
        static PathIcon Icon(string name) => new()
        {
            Name = name, Width = 12, Height = 12, Data = Geometry.Parse("M0,0 L12,0 12,12 Z"),
            HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Top,
        };
        static TextBlock Label(string name, string text) =>
            new() { Name = name, Text = text, HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Top };
        var overIcon = Icon("OverIcon");
        overIcon.Margin = new Thickness(10, 0, 0, 0);
        var covered = new Grid { Height = 20, Children = { Label("CoveredLabel", "Label under an icon"), overIcon } };
        var second = Label("SecondText", "Second");
        second.Margin = new Thickness(20, 0, 0, 0);
        var stacked = new Grid { Height = 20, Children = { Label("FirstText", "First text"), second } };
        var sideBySide = new StackPanel
        {
            Orientation = Avalonia.Layout.Orientation.Horizontal, Spacing = 4, Height = 20,
            Children = { Icon("SideIcon"), Label("SideLabel", "Label next to an icon") },
        };
        // Scrolled by one row: the first row is out of view, over the row above the list.
        var rows = new StackPanel { Children = { Label("ScrolledAway", "Row out of view"), new Border { Height = 40 } } };
        var scroll = new ScrollViewer { Name = "List", Height = 20, Content = rows };
        var window = new Window
        {
            Width = 400,
            Height = 300,
            Content = new StackPanel { Children = { covered, stacked, sideBySide, scroll, Label("BelowList", "Below the list") } },
        };
        window.Show();
        try
        {
            window.CaptureRenderedFrame()?.Dispose();
            scroll.Offset = new Vector(0, 20);
            var overlay = Avalonia.Controls.Primitives.OverlayLayer.GetOverlayLayer(window);
            Assert.NotNull(overlay);
            overlay.Children.Add(Label("InOverlay", "Overlay text"));
            window.CaptureRenderedFrame()?.Dispose();
            var problems = LayoutInspector.FindProblems(window);
            string all = string.Join("\n", problems);
            Assert.Contains(problems, p => p.Contains("#CoveredLabel") && p.Contains("overlaps") && p.Contains("#OverIcon"));
            Assert.Contains(problems, p => p.Contains("#FirstText") && p.Contains("overlaps") && p.Contains("#SecondText"));
            Assert.True(problems.Count == 2, all);
        }
        finally
        {
            window.Close();
        }
    });
}
