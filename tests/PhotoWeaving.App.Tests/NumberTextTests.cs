using System.Globalization;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using PhotoWeaving.App.Localization;
using PhotoWeaving.App.ViewModels;
using PhotoWeaving.App.Views;
using PhotoWeaving.Core.Files;
using PhotoWeaving.Core.Model;
using ModelCanvas = PhotoWeaving.Core.Model.Canvas;

namespace PhotoWeaving.App.Tests;

/// <summary>Numeric entry accepts comma and dot as the decimal separator in both interface languages.</summary>
public sealed class NumberTextTests
{
    [Theory]
    [InlineData("1,5", 1.5)]
    [InlineData("1.5", 1.5)]
    [InlineData(" 12 ", 12)]
    [InlineData("-0,25", -0.25)]
    [InlineData("−0.25", -0.25)]
    [InlineData("1 000,5", 1000.5)]
    [InlineData("1 000,5", 1000.5)]
    [InlineData("1 000.5", 1000.5)]
    [InlineData(",5", 0.5)]
    [InlineData("7.", 7)]
    public void Accepts_comma_or_dot_and_ignores_spaces(string text, double expected)
    {
        foreach (var culture in new[] { "en-US", "pl-PL" })
            WithCulture(culture, () =>
            {
                Assert.True(NumberText.TryParse(text, out var value), $"{text} in {culture}");
                Assert.Equal((decimal)expected, value);
            });
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData(null)]
    [InlineData("1.000,5")]
    [InlineData("1,000.5")]
    [InlineData("1,000,000")]
    [InlineData("1.2.3")]
    [InlineData("abc")]
    [InlineData("1e3")]
    [InlineData(",")]
    public void Rejects_empty_ambiguous_and_malformed_text(string? text)
    {
        foreach (var culture in new[] { "en-US", "pl-PL" })
            WithCulture(culture, () => Assert.False(NumberText.TryParse(text, out _), $"{text} in {culture}"));
    }

    [Fact]
    public void Formats_with_the_separator_of_the_interface_language()
    {
        Assert.Equal("1,5", NumberText.Format(1.5m, "0.##", Localizer.Polish));
        Assert.Equal("1.5", NumberText.Format(1.5m, "0.##", Localizer.English));
        Assert.Equal("1500", NumberText.Format(1500m, "0", Localizer.Polish));
    }

    [Fact]
    public void Polish_rotation_field_takes_comma_and_dot_and_shows_a_comma() => Ui.Run(() =>
    {
        var previous = CultureInfo.CurrentCulture;
        CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("pl-PL");
        Localizer.Instance.SetCulture(Localizer.Polish);
        var root = Directory.CreateTempSubdirectory("pw-numtext-");
        var vm = new ProjectViewModel(AppSettings.Defaults(root.FullName), new PanelsTests.NoDialogs());
        var window = new MainWindow { Width = 1366, Height = 768 - 40 - 23 };
        try
        {
            window.AttachProject(vm);
            window.PreviewCanvas.Scene = null;
            window.Show();
            vm.ApplyEdit(p => ProjectEdits.AddSource(ProjectEdits.SetCanvas(p, ModelCanvas.TryCreate(400, 300).Canvas!),
                400, 300, new SourceFileRef(Path.Combine(root.FullName, "numtext-source.jpg")), out var id));
            PanelsTests.Settle(window);
            vm.Sources.SelectedItem = vm.Sources.Items[0];
            PanelsTests.Settle(window);
            var field = window.RightPanelSlot.GetVisualDescendants().OfType<NumericUpDown>()
                .Single(n => n.DataContext is NumberFieldViewModel { Label: var l } && l == Localizer.Instance["SourceInspector_Rotation"]);
            var box = field.GetVisualDescendants().OfType<TextBox>().Single();

            Type(window, box, "12,5");
            Press(window, Key.Enter);
            Assert.Equal(12.5, vm.Project.Sources[0].Transform.RotationDeg);
            Assert.Equal("12,5", box.Text);

            Type(window, box, "7.5");
            Press(window, Key.Enter);
            Assert.Equal(7.5, vm.Project.Sources[0].Transform.RotationDeg);
            Assert.Equal("7,5", box.Text);

            Type(window, box, "1.000,5");
            Press(window, Key.Enter);
            Assert.Equal(7.5, vm.Project.Sources[0].Transform.RotationDeg);
            Assert.Equal("7,5", box.Text);

            Press(window, Key.Tab);
            Assert.False(field.IsKeyboardFocusWithin);
            Localizer.Instance.SetCulture(Localizer.English);
            PanelsTests.Settle(window);
            Assert.Equal("7.5", box.Text);
        }
        finally
        {
            window.Close();
            // the project holds the cache lock file until it is disposed; Windows refuses to delete an open file
            PanelsTests.Dispose(vm);
            Localizer.Instance.SetCulture(Localizer.English);
            CultureInfo.CurrentCulture = previous;
            root.Delete(recursive: true);
        }
    });

    private static void Type(MainWindow window, TextBox box, string text)
    {
        box.Focus();
        Dispatcher.UIThread.RunJobs();
        Press(window, Key.A, RawInputModifiers.Control);
        foreach (var c in text)
        {
            window.KeyTextInput(c.ToString());
            Dispatcher.UIThread.RunJobs();
        }
    }

    private static void Press(MainWindow window, Key key, RawInputModifiers modifiers = RawInputModifiers.None)
    {
        window.KeyPress(key, modifiers, PhysicalKey.None, null);
        window.KeyRelease(key, modifiers, PhysicalKey.None, null);
        Dispatcher.UIThread.RunJobs();
    }

    private static void WithCulture(string name, Action body)
    {
        var previous = CultureInfo.CurrentCulture;
        CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo(name);
        try { body(); }
        finally { CultureInfo.CurrentCulture = previous; }
    }
}
