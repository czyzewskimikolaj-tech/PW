using System.Collections;
using System.Globalization;
using System.Reflection;
using System.Resources;
using System.Text.RegularExpressions;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.VisualTree;
using PhotoWeaving.App.Localization;
using PhotoWeaving.App.Views;
using PhotoWeaving.App.Views.Inspector;

namespace PhotoWeaving.App.Tests;

public partial class LocalizationTests
{
    private static Dictionary<string, string> Strings(CultureInfo culture)
    {
        var set = Localizer.Resources.GetResourceSet(culture, createIfNotExists: true, tryParents: false);
        Assert.NotNull(set);
        return set.Cast<DictionaryEntry>().ToDictionary(e => (string)e.Key, e => e.Value as string ?? "");
    }

    [Fact]
    public void Every_key_has_english_and_polish_text()
    {
        var en = Strings(CultureInfo.InvariantCulture);
        var pl = Strings(Localizer.Polish);
        Assert.NotEmpty(en);
        Assert.Empty(en.Keys.Except(pl.Keys));
        Assert.Empty(pl.Keys.Except(en.Keys));
        Assert.Empty(en.Where(kv => string.IsNullOrWhiteSpace(kv.Value)).Select(kv => "en:" + kv.Key)
            .Concat(pl.Where(kv => string.IsNullOrWhiteSpace(kv.Value)).Select(kv => "pl:" + kv.Key)));
    }

    [Fact]
    public void English_and_polish_texts_use_the_same_format_items()
    {
        var en = Strings(CultureInfo.InvariantCulture);
        var pl = Strings(Localizer.Polish);
        static string Items(string text) => string.Join(",", FormatItem().Matches(text).Select(m => m.Groups[1].Value)
            .Distinct().Order(StringComparer.Ordinal));
        var mismatched = en.Keys.Intersect(pl.Keys).Where(k => Items(en[k]) != Items(pl[k]))
            .Select(k => $"{k} (en: {Items(en[k])}; pl: {Items(pl[k])})").ToList();
        Assert.True(mismatched.Count == 0, "Format items differ: " + string.Join("; ", mismatched));
        var unbalanced = new List<string>();
        foreach (var (language, texts) in new[] { ("en", en), ("pl", pl) })
            foreach (var (key, value) in texts)
                if (value.Count(c => c == '{') != value.Count(c => c == '}')) unbalanced.Add($"{language}:{key}");
        Assert.True(unbalanced.Count == 0, "Unbalanced braces: " + string.Join(", ", unbalanced));
    }

    [Fact]
    public void Every_key_used_in_xaml_and_code_exists()
    {
        string appDir = typeof(LocalizationTests).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>()
            .Single(a => a.Key == "AppProjectDir").Value!;
        var keys = Strings(CultureInfo.InvariantCulture).Keys.ToHashSet();
        var used = new SortedSet<string>();
        foreach (string file in Directory.EnumerateFiles(appDir, "*.*", SearchOption.AllDirectories)
                     .Where(f => (f.EndsWith(".axaml") || f.EndsWith(".cs"))
                                 && !f.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}")
                                 && !f.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}")))
        {
            string text = File.ReadAllText(file);
            var pattern = file.EndsWith(".axaml") ? XamlKey() : CodeKey();
            foreach (Match m in pattern.Matches(text))
                if (!NotKeys.Contains(m.Groups[1].Value)) used.Add(m.Groups[1].Value);
        }
        Assert.NotEmpty(used);
        var missing = used.Where(k => !keys.Contains(k)).ToList();
        Assert.True(missing.Count == 0, "Keys missing in Strings.resx: " + string.Join(", ", missing));
    }

    [Theory]
    [InlineData("pl-PL", "pl")]
    [InlineData("pl", "pl")]
    [InlineData("en-US", "en")]
    [InlineData("de-DE", "en")]
    [InlineData("", "en")]
    public void Default_language_follows_system_with_english_fallback(string system, string expected) =>
        Assert.Equal(expected, Localizer.FromSystem(CultureInfo.GetCultureInfo(system)).Name);

    [Fact]
    public void Switching_language_updates_texts_in_open_window() => Ui.Run(() =>
    {
        Localizer.Instance.SetCulture(Localizer.English);
        var window = new MainWindow { Width = 1366, Height = 768 };
        var codeBound = new TextBlock();
        codeBound.Bind(TextBlock.TextProperty, Localizer.Instance.Observe("Menu_Language"));
        window.FindControl<ContentControl>("CanvasSlot")!.Content = codeBound;
        window.Show();
        try
        {
            string en = Localizer.Resources.GetString("Menu_Language", Localizer.English)!;
            string pl = Localizer.Resources.GetString("Menu_Language", Localizer.Polish)!;
            string viewEn = Localizer.Resources.GetString("Menu_View", Localizer.English)!;
            string viewPl = Localizer.Resources.GetString("Menu_View", Localizer.Polish)!;
            Assert.NotEqual(en, pl);
            Assert.NotEqual(viewEn, viewPl);
            var menu = window.FindControl<MenuItem>("LanguageMenu")!;
            var viewMenu = window.FindControl<MenuItem>("ViewMenu")!;

            window.CaptureRenderedFrame()?.Dispose();
            Assert.Equal(en, menu.Header);
            Assert.Equal(en, codeBound.Text);
            Assert.Contains(viewEn, VisibleTexts(viewMenu));
            Assert.True(window.FindControl<MenuItem>("LanguageEnglishItem")!.IsChecked);

            Localizer.Instance.SetCulture(Localizer.Polish);
            window.CaptureRenderedFrame()?.Dispose();
            Assert.Equal(pl, menu.Header);
            Assert.Equal(pl, codeBound.Text);
            Assert.Contains(viewPl, VisibleTexts(viewMenu));
            Assert.True(window.FindControl<MenuItem>("LanguagePolishItem")!.IsChecked);
            Assert.False(window.FindControl<MenuItem>("LanguageEnglishItem")!.IsChecked);
        }
        finally
        {
            window.Close();
            Localizer.Instance.SetCulture(Localizer.English);
        }
    });

    /// <summary>The right panel builds a new view for every content type; <c>{l:Tr}</c> texts of released views
    /// must not stay subscribed to the singleton, and texts of the current view still follow the language.</summary>
    [Fact]
    public void Recreated_panel_views_leave_no_language_subscriptions() => Ui.Run(() =>
    {
        Localizer.Instance.SetCulture(Localizer.English);
        var slot = new ContentControl();
        var window = new Window { Width = 400, Height = 700, Content = slot };
        window.Show();
        try
        {
            void Cycles(int n)
            {
                for (var i = 0; i < n; i++)
                {
                    slot.Content = new StripSetInspectorView();
                    window.CaptureRenderedFrame()?.Dispose();
                    slot.Content = new BezierStripsInspectorView();
                    window.CaptureRenderedFrame()?.Dispose();
                    slot.Content = null;
                }
            }

            Cycles(2);
            CollectGarbage();
            int before = Localizer.Instance.SubscriberCount;
            Cycles(20);
            CollectGarbage();
            Assert.Equal(before, Localizer.Instance.SubscriberCount);

            var view = new BezierStripsInspectorView();
            slot.Content = view;
            window.CaptureRenderedFrame()?.Dispose();
            string en = Localizer.Resources.GetString("Bezier_Add", Localizer.English)!;
            string pl = Localizer.Resources.GetString("Bezier_Add", Localizer.Polish)!;
            Assert.NotEqual(en, pl);
            var add = view.FindControl<Button>("AddBezierButton")!;
            Assert.Equal(en, add.Content);
            Localizer.Instance.SetCulture(Localizer.Polish);
            window.CaptureRenderedFrame()?.Dispose();
            Assert.Equal(pl, add.Content);
        }
        finally
        {
            window.Close();
            Localizer.Instance.SetCulture(Localizer.English);
        }
    });

    private static void CollectGarbage()
    {
        for (var i = 0; i < 2; i++)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
        }
        GC.Collect();
    }

    private static IEnumerable<string> VisibleTexts(Control root) =>
        root.GetVisualDescendants().OfType<TextBlock>().Select(t => t.Inlines?.Count > 0
            ? string.Concat(t.Inlines.OfType<Avalonia.Controls.Documents.Run>().Select(r => r.Text))
            : t.Text ?? "");

    [GeneratedRegex(@"\{l:Tr\s+(\w+)\}")]
    private static partial Regex XamlKey();

    /// <summary>A composite format item such as <c>{0}</c> or <c>{1:N1}</c>, with its format.</summary>
    [GeneratedRegex(@"\{(\d+(?:[,:][^}]*)?)\}")]
    private static partial Regex FormatItem();

    /// <summary>
    /// Every literal shaped like a key (<c>Prefix_Name</c>), so keys passed on as <c>labelKey</c> or picked in a
    /// <c>switch</c> expression count too; literals of that shape that are not keys are listed in <see cref="NotKeys"/>.
    /// </summary>
    [GeneratedRegex(@"""([A-Z][A-Za-z0-9]*_[A-Za-z0-9_]+)""")]
    private static partial Regex CodeKey();

    private static readonly HashSet<string> NotKeys = ["PW_CANVAS_LOG", "PW_GPU_DUMP", "PW_EDIT_MODE_VARIANT"];
}
