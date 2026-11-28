using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Layout;
using Avalonia.Media;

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
        var clipped = new Border { Name = "Clipped", Width = 100, Height = 10, HorizontalAlignment = HorizontalAlignment.Left };
        var clipHost = new Border { Width = 50, Height = 10, ClipToBounds = true, HorizontalAlignment = HorizontalAlignment.Left, Child = clipped };
        var outside = new Border { Name = "Outside", Width = 20, Height = 20 };
        Canvas.SetLeft(outside, 1000);
        var window = new Window
        {
            Width = 400,
            Height = 300,
            Content = new StackPanel
            {
                Children = { overflow, trimmed, fits, clipHost, new Canvas { Height = 20, Children = { outside } } },
            },
        };
        window.Show();
        try
        {
            window.CaptureRenderedFrame()?.Dispose();
            var problems = LayoutInspector.FindProblems(window);
            string all = string.Join("\n", problems);
            Assert.Contains(problems, p => p.Contains("#Overflow") && p.Contains("needs"));
            Assert.Contains(problems, p => p.Contains("#Trimmed") && p.Contains("trimmed"));
            Assert.Contains(problems, p => p.Contains("#Clipped") && p.Contains("clipped by"));
            Assert.Contains(problems, p => p.Contains("#Outside") && p.Contains("leaves the window"));
            Assert.DoesNotContain(problems, p => p.Contains("#Fits"));
            Assert.True(problems.Count == 4, all);
        }
        finally
        {
            window.Close();
        }
    });

    /// <summary>
    /// Width rule for text: a NoWrap text wider than its box is reported; a word longer than a
    /// wrapped box is broken inside the word by Avalonia 12 (Wrap and WrapWithOverflow alike), so it does not overflow and is
    /// not reported; the space a wrapped line broke at is not drawn and does not count.
    /// </summary>
    [Fact]
    public void Reports_too_wide_text_but_not_the_trailing_space_of_a_wrapped_line() => Ui.Run(() =>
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
            Assert.DoesNotContain(problems, p => p.Contains("#LongWord"));
            Assert.DoesNotContain(problems, p => p.Contains("#Wrapped"));
            Assert.True(problems.Count == 1, all);
        }
        finally
        {
            window.Close();
        }
    });
}
