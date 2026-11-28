using System.Globalization;
using PhotoWeaving.Core.Model;
using PhotoWeaving.Imaging.Export;

namespace PhotoWeaving.Cli.Commands;

/// <summary>
/// Export targets from the command line: <c>--target PATH</c> starts a target, the target options after it
/// (<c>--format --long-side --quality --profile --background</c>) apply to it. The format follows the extension unless given.
/// </summary>
internal static class TargetOptions
{
    public static readonly string[] Names = ["target", "format", "long-side", "quality", "profile", "background"];

    public static IReadOnlyList<ExportTarget> Parse(CliArgs args)
    {
        args.Use(Names);
        var targets = new List<(string Path, Dictionary<string, string> Options)>();
        foreach (var (name, value) in args.Options)
        {
            if (!Names.Contains(name)) continue;
            if (name == "target")
            {
                targets.Add((value ?? "", []));
                continue;
            }

            if (targets.Count == 0) throw new CliException(ExitCodes.Usage, $"--{name} must follow a --target.");
            if (!targets[^1].Options.TryAdd(name, value ?? ""))
                throw new CliException(ExitCodes.Usage, $"--{name} given twice for target {targets[^1].Path}.");
        }

        if (targets.Count == 0) throw new CliException(ExitCodes.Usage, "export needs at least one --target.");
        return targets.Select(t => Target(t.Path, t.Options)).ToList();
    }

    private static ExportTarget Target(string path, Dictionary<string, string> o)
    {
        if (string.IsNullOrWhiteSpace(path)) throw new CliException(ExitCodes.Usage, "--target needs a path.");
        var format = o.TryGetValue("format", out var f) ? Format(f) : FormatOf(path);
        var target = new ExportTarget(Path.GetFullPath(path), format);
        if (o.TryGetValue("long-side", out var ls)) target = target with { LongSide = CliArgs.ParseInt("long-side", ls, 1, CanvasLimits.MaxSidePx) };
        if (o.TryGetValue("quality", out var q)) target = target with { Quality = CliArgs.ParseInt("quality", q, 1, 100) };
        if (o.TryGetValue("profile", out var p)) target = target with { Profile = Profile(p) };
        if (o.TryGetValue("background", out var b)) target = target with { Background = Background(b) };
        return target;
    }

    public static ExportFormat FormatOf(string path) => Path.GetExtension(path).ToLowerInvariant() switch
    {
        ".jpg" or ".jpeg" => ExportFormat.Jpeg,
        ".png" => ExportFormat.Png,
        ".webp" => ExportFormat.WebPLossy,
        ".tif" or ".tiff" => ExportFormat.Tiff8,
        var e => throw new CliException(ExitCodes.Usage, $"Unknown output extension '{e}'; give --format."),
    };

    public static ExportFormat Format(string value) => value.ToLowerInvariant() switch
    {
        "jpeg" or "jpg" => ExportFormat.Jpeg,
        "png" => ExportFormat.Png,
        "webp" => ExportFormat.WebPLossy,
        "webp-lossless" => ExportFormat.WebPLossless,
        "tiff" or "tiff8" => ExportFormat.Tiff8,
        "tiff16" => ExportFormat.Tiff16,
        _ => throw new CliException(ExitCodes.Usage, $"--format: expected jpeg, png, webp, webp-lossless, tiff8 or tiff16, got '{value}'."),
    };

    public static WorkingColorSpace Profile(string value) => value.ToLowerInvariant() switch
    {
        "srgb" => WorkingColorSpace.Srgb,
        "adobergb" or "adobe-rgb" => WorkingColorSpace.AdobeRgb,
        _ => throw new CliException(ExitCodes.Usage, $"--profile: expected srgb or adobergb, got '{value}'."),
    };

    /// <summary><c>white</c>, <c>black</c> or <c>#RRGGBB</c>, encoded in the working space.</summary>
    public static ExportBackground Background(string value)
    {
        var v = value.ToLowerInvariant();
        if (v == "white") return ExportBackground.White;
        if (v == "black") return new ExportBackground(0, 0, 0);
        if (v.Length == 7 && v[0] == '#' && int.TryParse(v[1..], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var rgb))
            return new ExportBackground((rgb >> 16 & 255) / 255.0, (rgb >> 8 & 255) / 255.0, (rgb & 255) / 255.0);
        throw new CliException(ExitCodes.Usage, $"--background: expected white, black or #RRGGBB, got '{value}'.");
    }
}
