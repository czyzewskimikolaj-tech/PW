using Avalonia;
using Avalonia.Markup.Xaml.Styling;

namespace PhotoWeaving.App.Themes;

/// <summary>Look of the edit modes (photo vs strips): one style file per variant, styling the window classes <c>editPhoto</c> and <c>editStrips</c>.</summary>
public enum EditModeVariant
{
    A,
}

/// <summary>
/// Loads the style file of one <see cref="EditModeVariant"/> into the application styles. The variant is a diagnostic
/// setting, not a user option: <see cref="Default"/>, or PW_EDIT_MODE_VARIANT=A in the environment.
/// </summary>
public static class EditModeTheme
{
    public const EditModeVariant Default = EditModeVariant.A;

    private static StyleInclude? _included;

    /// <summary>Variant whose styles are loaded now.</summary>
    public static EditModeVariant Current { get; private set; } = Default;

    /// <summary>Variant from PW_EDIT_MODE_VARIANT, else <see cref="Default"/>.</summary>
    public static EditModeVariant FromEnvironment() =>
        Enum.TryParse<EditModeVariant>(Environment.GetEnvironmentVariable("PW_EDIT_MODE_VARIANT"), ignoreCase: true, out var v)
        && Enum.IsDefined(v) ? v : Default;

    /// <summary>Replaces the loaded variant styles of <paramref name="app"/> with those of <paramref name="variant"/>.</summary>
    public static void Apply(Application app, EditModeVariant variant)
    {
        ArgumentNullException.ThrowIfNull(app);
        var source = new Uri($"avares://PhotoWeaving.App/Themes/EditMode{variant}.axaml");
        var include = new StyleInclude(source) { Source = source };
        if (_included is not null) app.Styles.Remove(_included);
        app.Styles.Add(include);
        _included = include;
        Current = variant;
    }
}
