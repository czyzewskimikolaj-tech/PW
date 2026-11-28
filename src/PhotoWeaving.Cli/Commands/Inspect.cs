using NetVips;
using PhotoWeaving.Imaging.Export;

namespace PhotoWeaving.Cli.Commands;

/// <summary>Header facts of an image file, compared with expected values (CI check of an export).</summary>
internal static class Inspect
{
    public sealed record Facts(int Width, int Height, int Bands, int Bits, bool Alpha, string Profile);

    public static Facts Read(string path)
    {
        using var image = Image.NewFromFile(path, access: Enums.Access.Sequential);
        var bits = image.Format switch
        {
            Enums.BandFormat.Uchar or Enums.BandFormat.Char => 8,
            Enums.BandFormat.Ushort or Enums.BandFormat.Short => 16,
            _ => 32,
        };
        var profile = "none";
        if (image.Contains("icc-profile-data"))
        {
            var icc = (byte[])image.Get("icc-profile-data");
            profile = icc.AsSpan().SequenceEqual(IccProfiles.Srgb) ? "srgb"
                : icc.AsSpan().SequenceEqual(IccProfiles.AdobeRgbCompatible) ? "adobergb"
                : "other";
        }

        return new Facts(image.Width, image.Height, image.Bands, bits, image.HasAlpha(), profile);
    }

    public static int Run(CliArgs args, CliContext context)
    {
        var path = args.Required(0, "image file");
        var width = args.Int("width", 1, int.MaxValue);
        var height = args.Int("height", 1, int.MaxValue);
        var bits = args.Int("bits", 8, 16);
        var alpha = args.Value("alpha") switch
        {
            null => (bool?)null,
            "yes" => true,
            "no" => false,
            var v => throw new CliException(ExitCodes.Usage, $"--alpha: expected yes or no, got '{v}'."),
        };
        var profile = args.Value("profile")?.ToLowerInvariant();
        if (profile is not (null or "srgb" or "adobergb" or "none"))
            throw new CliException(ExitCodes.Usage, $"--profile: expected srgb, adobergb or none, got '{profile}'.");
        args.EnsureAllUsed(1);
        if (!File.Exists(path)) throw new CliException(ExitCodes.Failure, $"File not found: {path}");

        Facts f;
        try
        {
            f = Read(path);
        }
        catch (VipsException e)
        {
            throw new CliException(ExitCodes.Failure, $"Cannot read {path}: {e.Message.Split('\n')[0]}");
        }

        context.Out.WriteLine(CliApp.Invariant($"file={Path.GetFullPath(path)} width={f.Width} height={f.Height} bands={f.Bands} bits={f.Bits} alpha={(f.Alpha ? "yes" : "no")} profile={f.Profile}"));
        var mismatches = new List<string>();
        if (width is { } w && w != f.Width) mismatches.Add($"width {f.Width}, expected {w}");
        if (height is { } h && h != f.Height) mismatches.Add($"height {f.Height}, expected {h}");
        if (bits is { } b && b != f.Bits) mismatches.Add($"bits {f.Bits}, expected {b}");
        if (alpha is { } a && a != f.Alpha) mismatches.Add($"alpha {(f.Alpha ? "yes" : "no")}, expected {(a ? "yes" : "no")}");
        if (profile is not null && profile != f.Profile) mismatches.Add($"profile {f.Profile}, expected {profile}");
        foreach (var m in mismatches) context.Err.WriteLine("mismatch: " + m);
        return mismatches.Count == 0 ? ExitCodes.Ok : ExitCodes.Mismatch;
    }
}
