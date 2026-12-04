using System.Collections;
using System.Globalization;
using System.Reflection;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Interactivity;
using Avalonia.LogicalTree;
using Avalonia.VisualTree;
using PhotoWeaving.App.Localization;
using PhotoWeaving.App.ViewModels;
using PhotoWeaving.App.Views;
using PhotoWeaving.App.Views.Export;

namespace PhotoWeaving.App.Tests;

/// <summary>
/// User-visible texts come from the resources: XAML sets them only through <c>{l:Tr …}</c> or a binding, and every text
/// shown in the open windows is a resource text of the current language (or a format of one), user data or a number.
/// </summary>
public sealed partial class HardcodedTextTests
{
    /// <summary>XAML properties that hold text for the user.</summary>
    private static readonly HashSet<string> TextProperties =
    [
        "Text", "Content", "Header", "ToolTip.Tip", "Watermark", "PlaceholderText", "Title", "Description",
        "AutomationProperties.Name", "AutomationProperties.HelpText",
    ];

    /// <summary>Elements whose inner text is not shown to the user (resource values of the themes).</summary>
    private static readonly HashSet<string> NonTextElements = ["FontFamily", "Color", "StreamGeometry"];

    /// <summary>Shown texts that are neither resources nor data; empty while every shown text has a resource.</summary>
    private static readonly HashSet<string> AllowedLiterals = [];

    [Fact]
    public void Xaml_sets_user_texts_only_through_resources_or_bindings()
    {
        string appDir = typeof(HardcodedTextTests).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>()
            .Single(a => a.Key == "AppProjectDir").Value!;
        var found = new List<string>();
        var files = Directory.EnumerateFiles(appDir, "*.axaml", SearchOption.AllDirectories)
            .Where(f => !f.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}")
                        && !f.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}"))
            .ToList();
        Assert.NotEmpty(files);
        foreach (string file in files)
        {
            string name = Path.GetRelativePath(appDir, file);
            foreach (var element in XDocument.Load(file, LoadOptions.SetLineInfo).Descendants())
            {
                int line = ((System.Xml.IXmlLineInfo)element).LineNumber;
                foreach (var attribute in element.Attributes().Where(a => !a.IsNamespaceDeclaration))
                    if (TextProperties.Contains(attribute.Name.LocalName) && IsLiteralText(attribute.Value))
                        found.Add($"{name}:{line} {attribute.Name.LocalName}=\"{attribute.Value}\"");
                if (element.Name.LocalName == "Setter"
                    && TextProperties.Contains((string?)element.Attribute("Property") ?? "")
                    && IsLiteralText((string?)element.Attribute("Value") ?? ""))
                    found.Add($"{name}:{line} Setter {element.Attribute("Property")!.Value}");
                if (!NonTextElements.Contains(element.Name.LocalName))
                    foreach (var text in element.Nodes().OfType<XText>())
                        if (IsLiteralText(text.Value.Trim()))
                            found.Add($"{name}:{line} <{element.Name.LocalName}>{text.Value.Trim()}");
            }
        }
        Assert.True(found.Count == 0, "Texts set without resources: " + string.Join("; ", found));
    }

    /// <summary>Opened in Polish, then switched to English from the menu with all windows open.</summary>
    [Fact]
    public void Every_text_in_open_windows_comes_from_the_resources_of_the_current_language() =>
        ProjectWorld.Run(async w =>
        {
            string[] images =
            [
                w.WriteImage("img/alpha-417.png", 320, 200, 200, 60, 40),
                w.WriteImage("img/beta-582.png", 320, 200, 30, 90, 210),
            ];
            await w.ImportAsync(images);
            await w.UntilReady(2);
            string folder = Directory.CreateDirectory(w.PathIn("out")).FullName;
            w.Vm.Export.Folder = folder;
            string[] userData =
            [
                .. images, .. images.Select(Path.GetFileName)!, .. images.Select(Path.GetFileNameWithoutExtension)!,
                folder, w.Vm.Settings.CacheDirectory,
            ];

            Localizer.Instance.SetCulture(Localizer.Polish);
            var window = new MainWindow();
            var closed = false;
            window.Closed += (_, _) => closed = true;
            window.AttachProject(w.Vm);
            Assert.True(window.Panels!.Sets.AddCommand.CanExecute(null));
            window.Panels.Sets.AddCommand.Execute(null);
            LayoutTests.ShowOn(window, "1366x768");
            LanguageSwitchWindowsTests.Settle(window);
            try
            {
                var export = window.ShowExportAsync();
                var cache = window.ShowCacheSettingsAsync();
                Window[] windows = [window, window.ExportDialog!, window.CacheSettingsDialog!];
                Assert.All(windows, Assert.NotNull);

                foreach (var step in new[] { "pl", "en" })
                {
                    var item = step == "pl" ? window.LanguagePolishItem : window.LanguageEnglishItem;
                    item.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
                    foreach (var shown in windows) LanguageSwitchWindowsTests.Settle(shown);
                    var culture = CultureInfo.GetCultureInfo(step);
                    Assert.Equal(culture, Localizer.Instance.Culture);
                    // Unnamed sets must show the default name of the language now in use, so only that one is allowed.
                    var texts = new TextCatalog(culture, [.. userData, .. w.Vm.Export.Targets.Select(t => t.FileName),
                        .. w.Vm.Project.StripSets.Select(s => PanelEditor.DefaultSetTitle(s.Number))]);
                    var shownTexts = new List<string>();
                    // Two inspector states: the first source selected, then the first strip set.
                    w.Sources.SelectedItem = w.Sources.Items[0];
                    foreach (var shown in windows) LanguageSwitchWindowsTests.Settle(shown);
                    shownTexts.AddRange(windows.SelectMany(ShownTexts));
                    window.Panels!.Sets.SelectedItem = window.Panels.Sets.Items[0];
                    foreach (var shown in windows) LanguageSwitchWindowsTests.Settle(shown);
                    shownTexts.AddRange(windows.SelectMany(ShownTexts));
                    var lettered = shownTexts.Where(t => t.Any(char.IsLetter)).Distinct().ToList();
                    Assert.True(lettered.Count > 50, $"[{step}] only {lettered.Count} texts found");
                    // A full path of an existing file is user data even when it is spelled differently from the
                    // path the test created (Windows temp folders can be given as 8.3 short names).
                    var foreign = lettered.Where(t => !texts.IsAllowed(t) && !IsExistingFilePath(t)).ToList();
                    Assert.True(foreign.Count == 0, $"[{step}] texts not from the resources: " + string.Join(" | ", foreign));
                }

                window.CacheSettingsDialog!.Close();
                window.ExportDialog!.Close();
                await UiAsync.Until(() => export.IsCompleted && cache.IsCompleted, "dialogs closed");
            }
            finally
            {
                w.Dialogs.SaveChanges = SaveChangesAnswer.Discard;
                window.Close();
                await UiAsync.Until(() => closed, "window closed");
                Localizer.Instance.SetCulture(Localizer.English);
            }
        });

    private static bool IsExistingFilePath(string text) =>
        Path.IsPathFullyQualified(text.Trim()) && File.Exists(text.Trim());

    private static bool IsLiteralText(string value) =>
        value.Length > 0 && !value.StartsWith('{') && value.Any(char.IsLetter);

    /// <summary>Texts of a window: rendered text blocks, then tooltips, headers, contents and accessible names.</summary>
    private static IEnumerable<string> ShownTexts(Window window)
    {
        yield return window.Title ?? "";
        foreach (var block in window.GetVisualDescendants().OfType<TextBlock>().Where(t => t.IsEffectivelyVisible))
            yield return block.Inlines?.Count > 0
                ? string.Concat(block.Inlines.OfType<Avalonia.Controls.Documents.Run>().Select(r => r.Text))
                : block.Text ?? "";
        foreach (var control in window.GetLogicalDescendants().OfType<Control>())
        {
            if (ToolTip.GetTip(control) is string tip) yield return tip;
            if (AutomationProperties.GetName(control) is { } name) yield return name;
            if (control is HeaderedSelectingItemsControl { Header: string h1 }) yield return h1;
            if (control is HeaderedContentControl { Header: string h2 }) yield return h2;
            if (control is HeaderedItemsControl { Header: string h3 }) yield return h3;
            if (control is ContentControl { Content: string content }) yield return content;
            if (control is TextBox { PlaceholderText: { } placeholder }) yield return placeholder;
        }
    }

    /// <summary>
    /// Resource texts of one language. A shown text passes when it is a resource text, a format of one filled with
    /// numbers, or such a format filled with resource texts; user data and numbers carry no letters once replaced.
    /// </summary>
    private sealed class TextCatalog
    {
        private readonly HashSet<string> _exact = new(AllowedLiterals);
        private readonly List<string> _parts;
        private readonly List<Regex> _formats = [];
        private readonly string[] _userData;

        public TextCatalog(CultureInfo culture, IEnumerable<string> userData)
        {
            _userData = userData.Where(d => !string.IsNullOrEmpty(d)).Distinct().OrderByDescending(d => d.Length).ToArray();
            var set = Localizer.Resources.GetResourceSet(culture.Name == "en" ? CultureInfo.InvariantCulture : culture,
                createIfNotExists: true, tryParents: false)!;
            foreach (DictionaryEntry entry in set)
            {
                if (entry.Value is not string value) continue;
                _exact.Add(value);
                _exact.Add(value.Replace("_", ""));
                if (Placeholder().IsMatch(value))
                    _formats.Add(new Regex("^" + string.Concat(Placeholder().Split(value)
                        .Select((part, i) => i % 2 == 0 ? Regex.Escape(part) : @"[^\p{L}]*")) + "$", RegexOptions.Singleline));
            }
            _parts = _exact.Where(t => !Placeholder().IsMatch(t) && t.Any(char.IsLetter))
                .OrderByDescending(t => t.Length).ToList();
        }

        public bool IsAllowed(string text)
        {
            text = Replace(text, _userData).Trim();
            if (Plain(text)) return true;
            return Plain(Replace(text, _parts));
        }

        private bool Plain(string text) =>
            !text.Any(char.IsLetter) || _exact.Contains(text) || _formats.Any(f => f.IsMatch(text));

        private static string Replace(string text, IEnumerable<string> parts)
        {
            foreach (string part in parts) text = text.Replace(part, "0");
            return text;
        }
    }

    /// <summary>A composite format item such as <c>{0}</c> or <c>{1:N1}</c>; the index sits in the captured group.</summary>
    [GeneratedRegex(@"\{(\d+)(?:[,:][^}]*)?\}")]
    private static partial Regex Placeholder();
}
