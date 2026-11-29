using System.Globalization;
using PhotoWeaving.App.Localization;
using PhotoWeaving.App.ViewModels;

namespace PhotoWeaving.App.Tests;

public sealed class LanguageSettingTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("pw-lang-");

    public void Dispose() => _root.Delete(recursive: true);

    [Theory]
    [InlineData("pl")]
    [InlineData("en")]
    public void Stored_language_survives_save_and_load(string language)
    {
        var store = new SettingsStore(_root.FullName);
        Assert.True(store.Save(AppSettings.Defaults(_root.FullName) with { Language = language }));
        Assert.Equal(language, new SettingsStore(_root.FullName).Load().Language);
    }

    [Fact]
    public void Settings_file_without_language_follows_the_system()
    {
        var store = new SettingsStore(_root.FullName);
        File.WriteAllText(store.FilePath, """{ "CacheLimitBytes": 1000000 }""");
        var loaded = store.Load();
        Assert.Null(loaded.Language);
        Assert.Equal(1000000, loaded.CacheLimitBytes);
        Assert.Equal(Localizer.Polish, Localizer.FromSetting(loaded.Language, CultureInfo.GetCultureInfo("pl-PL")));
        Assert.Equal(Localizer.English, Localizer.FromSetting(loaded.Language, CultureInfo.GetCultureInfo("de-DE")));
        Assert.DoesNotContain("Language", File.ReadAllText(SaveAndRead(loaded, store)));
    }

    [Theory]
    [InlineData("pl", "en-US", "pl")]
    [InlineData("EN", "pl-PL", "en")]
    [InlineData("de", "pl-PL", "pl")]
    [InlineData("de", "en-US", "en")]
    [InlineData("", "pl-PL", "pl")]
    [InlineData("pl-PL", "en-US", "en")]
    public void Unknown_stored_language_falls_back_to_the_system(string stored, string system, string expected) =>
        Assert.Equal(expected, Localizer.FromSetting(stored, CultureInfo.GetCultureInfo(system)).Name);

    [Fact]
    public void Switching_language_stores_the_choice() => UiAsync.Run(async () =>
    {
        var store = new SettingsStore(Path.Combine(_root.FullName, "app"));
        var vm = new ProjectViewModel(store.Load(), new ScriptedDialogs(), settingsStore: store);
        try
        {
            vm.SetLanguage(Localizer.Polish);
            Assert.Equal(Localizer.Polish, Localizer.Instance.Culture);
            Assert.Equal("pl", vm.Settings.Language);
            Assert.Equal("pl", store.Load().Language);
            vm.SetLanguage(Localizer.English);
            Assert.Equal("en", store.Load().Language);
        }
        finally
        {
            await vm.DisposeAsync();
            Localizer.Instance.SetCulture(Localizer.English);
        }
    });

    private static string SaveAndRead(AppSettings settings, SettingsStore store)
    {
        Assert.True(store.Save(settings));
        return store.FilePath;
    }
}
