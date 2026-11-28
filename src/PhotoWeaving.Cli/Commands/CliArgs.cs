using System.Globalization;

namespace PhotoWeaving.Cli.Commands;

/// <summary>Process exit codes of the Cli (README of the commands: <see cref="CliApp.Usage"/>).</summary>
public static class ExitCodes
{
    public const int Ok = 0;
    /// <summary>Unexpected failure (bug, I/O error during the render).</summary>
    public const int Failure = 1;
    public const int Usage = 2;
    /// <summary>The .pweave file is missing, unreadable, corrupt, invalid or from a newer version.</summary>
    public const int ProjectFile = 3;
    /// <summary>A source file is missing (relink with --source), unreadable, or not ready in time.</summary>
    public const int Sources = 4;
    /// <summary>The export is blocked (format limits, JPEG without background, disk space, proxy-only sources).</summary>
    public const int Blocked = 5;
    /// <summary>inspect: the file differs from the expected values.</summary>
    public const int Mismatch = 6;
    public const int Cancelled = 130;
}

/// <summary>Failure with an exit code and a one-line message for stderr.</summary>
public sealed class CliException(int exitCode, string message) : Exception(message)
{
    public int ExitCode { get; } = exitCode;
}

/// <summary>
/// Parsed command line: positional arguments and options in order. <c>--name value</c>, <c>--name=value</c> and flags
/// (<c>--name</c> without a value, declared by the command).
/// </summary>
internal sealed class CliArgs
{
    private readonly List<(string Name, string? Value)> _options = [];
    private readonly HashSet<string> _used = [];

    private CliArgs()
    {
    }

    public List<string> Positional { get; } = [];

    /// <summary>Options in command-line order (target options follow their <c>--target</c>).</summary>
    public IReadOnlyList<(string Name, string? Value)> Options => _options;

    public static CliArgs Parse(IEnumerable<string> args, IReadOnlySet<string> flags)
    {
        var result = new CliArgs();
        using var e = args.GetEnumerator();
        while (e.MoveNext())
        {
            var a = e.Current;
            if (!a.StartsWith("--", StringComparison.Ordinal) || a.Length == 2)
            {
                result.Positional.Add(a);
                continue;
            }

            var name = a[2..];
            string? value = null;
            var eq = name.IndexOf('=', StringComparison.Ordinal);
            if (eq >= 0)
            {
                value = name[(eq + 1)..];
                name = name[..eq];
            }
            else if (!flags.Contains(name))
            {
                if (!e.MoveNext()) throw new CliException(ExitCodes.Usage, $"Option --{name} needs a value.");
                value = e.Current;
            }

            result._options.Add((name, value));
        }

        return result;
    }

    public bool Flag(string name)
    {
        _used.Add(name);
        return _options.Any(o => o.Name == name);
    }

    public string? Value(string name)
    {
        _used.Add(name);
        var found = _options.Where(o => o.Name == name).ToList();
        if (found.Count > 1) throw new CliException(ExitCodes.Usage, $"Option --{name} given more than once.");
        return found.Count == 0 ? null : found[0].Value;
    }

    public IReadOnlyList<string> Values(string name)
    {
        _used.Add(name);
        return _options.Where(o => o.Name == name).Select(o => o.Value ?? "").ToList();
    }

    public int? Int(string name, int min, int max) => Value(name) is { } v ? ParseInt(name, v, min, max) : null;

    public double? Double(string name, double min, double max) => Value(name) is { } v ? ParseDouble(name, v, min, max) : null;

    /// <summary>Marks options consumed elsewhere (for example target options read from <see cref="Options"/>).</summary>
    public void Use(params string[] names) => _used.UnionWith(names);

    /// <summary>Rejects options the command did not read, and positional arguments beyond <paramref name="positional"/>.</summary>
    public void EnsureAllUsed(int positional)
    {
        if (_options.FirstOrDefault(o => !_used.Contains(o.Name)) is { Name: not null } unknown)
            throw new CliException(ExitCodes.Usage, $"Unknown option --{unknown.Name}.");
        if (Positional.Count > positional)
            throw new CliException(ExitCodes.Usage, $"Unexpected argument '{Positional[positional]}'.");
    }

    public string Required(int index, string what) =>
        index < Positional.Count ? Positional[index] : throw new CliException(ExitCodes.Usage, $"Missing {what}.");

    public static int ParseInt(string name, string value, int min, int max)
    {
        if (!int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var n) || n < min || n > max)
            throw new CliException(ExitCodes.Usage, $"--{name}: expected an integer {min}–{max}, got '{value}'.");
        return n;
    }

    public static double ParseDouble(string name, string value, double min, double max)
    {
        if (!double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var d) || !(d >= min && d <= max))
            throw new CliException(ExitCodes.Usage, $"--{name}: expected a number {min.ToString(CultureInfo.InvariantCulture)}–{max.ToString(CultureInfo.InvariantCulture)}, got '{value}'.");
        return d;
    }
}
