using System.ComponentModel;
using System.Globalization;
using System.Resources;

namespace PhotoWeaving.App.Localization;

/// <summary>
/// Single access point to user-visible texts. XAML uses <c>{l:Tr Key}</c> (a weak binding to the indexer),
/// code uses <see cref="Observe"/> for live text or the indexer for a one-off read. Switching the language
/// updates every live text in open windows without a restart.
/// </summary>
public sealed class Localizer : INotifyPropertyChanged
{
    public static readonly CultureInfo English = CultureInfo.GetCultureInfo("en");
    public static readonly CultureInfo Polish = CultureInfo.GetCultureInfo("pl");
    public static IReadOnlyList<CultureInfo> SupportedCultures { get; } = [English, Polish];

    internal static readonly ResourceManager Resources =
        new("PhotoWeaving.App.Resources.Strings", typeof(Localizer).Assembly);

    public static Localizer Instance { get; } = new();

    private Localizer() { }

    public CultureInfo Culture { get; private set; } = English;

    public event PropertyChangedEventHandler? PropertyChanged;

    /// <summary>Raised after <see cref="Culture"/> changed and all texts must be re-read.</summary>
    public event EventHandler? CultureChanged;

    /// <summary>Text for <paramref name="key"/> in the current language; a visible marker when the key is missing.</summary>
    public string this[string key] => Resources.GetString(key, Culture) ?? $"[{key}]";

    /// <summary>Polish when the system UI language is Polish, otherwise English.</summary>
    public static CultureInfo FromSystem(CultureInfo systemUi) =>
        systemUi.TwoLetterISOLanguageName == Polish.TwoLetterISOLanguageName ? Polish : English;

    /// <summary>
    /// Language stored in the settings (<c>en</c> or <c>pl</c>); a missing or unknown value falls back to
    /// <see cref="FromSystem"/>.
    /// </summary>
    public static CultureInfo FromSetting(string? stored, CultureInfo systemUi) =>
        SupportedCultures.FirstOrDefault(c => string.Equals(c.Name, stored?.Trim(), StringComparison.OrdinalIgnoreCase))
        ?? FromSystem(systemUi);

    /// <summary>Switches the language; call on the UI thread.</summary>
    public void SetCulture(CultureInfo culture)
    {
        var target = FromSystem(culture);
        CultureInfo.CurrentUICulture = target;
        CultureInfo.DefaultThreadCurrentUICulture = target;
        if (Equals(target, Culture)) return;
        Culture = target;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Culture)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs("Item[]"));
        CultureChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>Strong handlers attached to <see cref="PropertyChanged"/> and <see cref="CultureChanged"/> (leak checks in tests).</summary>
    internal int SubscriberCount =>
        (PropertyChanged?.GetInvocationList().Length ?? 0) + (CultureChanged?.GetInvocationList().Length ?? 0);

    /// <summary>
    /// Current text for <paramref name="key"/>, then a new value after every language switch. The subscription is strong:
    /// dispose it with the owner. XAML uses <see cref="TrExtension"/>, which needs no disposal.
    /// </summary>
    public IObservable<string> Observe(string key) => new KeyObservable(this, key);

    private sealed class KeyObservable(Localizer owner, string key) : IObservable<string>
    {
        public IDisposable Subscribe(IObserver<string> observer)
        {
            void OnChanged(object? sender, EventArgs e) => observer.OnNext(owner[key]);
            owner.CultureChanged += OnChanged;
            observer.OnNext(owner[key]);
            return new Unsubscriber(() => owner.CultureChanged -= OnChanged);
        }
    }

    private sealed class Unsubscriber(Action action) : IDisposable
    {
        private Action? _action = action;
        public void Dispose() => Interlocked.Exchange(ref _action, null)?.Invoke();
    }
}
