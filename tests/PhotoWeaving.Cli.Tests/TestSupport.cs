using System.Diagnostics;
using System.Security.Cryptography;
using NetVips;
using PhotoWeaving.Core.Files;
using PhotoWeaving.Core.Model;
using PhotoWeaving.Imaging.Cache;
using PhotoWeaving.Imaging.Sources;

namespace PhotoWeaving.Cli.Tests;

/// <summary>Per-test temporary directory, deleted on dispose.</summary>
internal sealed class TempDir : IDisposable
{
    public TempDir()
    {
        Path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "pw-cli-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path);
    }

    public string Path { get; }

    public string File(string name) => System.IO.Path.Combine(Path, name);

    public void Dispose()
    {
        try
        {
            Directory.Delete(Path, recursive: true);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }
}

internal static class TestImages
{
    /// <summary>
    /// TIFF with smooth gradients plus a sine pattern of <paramref name="period"/> px (detail without aliasing at the
    /// test scales), optionally with an alpha ramp (opaque left half, falling to 0.25 on the right), 16 bit and an
    /// embedded profile (libvips name, for example "p3"; null = no profile). <paramref name="alphaCutFrom"/>: alpha 0 at
    /// x ≥ X and y ≥ Y (a hard alpha edge).
    /// </summary>
    public static string Write(string path, int width, int height, bool alpha = false, bool sixteenBit = false,
        string? profile = null, int seed = 0, double period = 180, (int X, int Y)? alphaCutFrom = null)
    {
        var max = sixteenBit ? 65535.0 : 255.0;
        using var xyz = Image.Xyz(width, height);
        using var x = xyz[0];
        using var y = xyz[1];
        using var wave = ((x + seed * 31) * (360.0 / period)).Math(Enums.OperationMath.Sin) * (y * (360.0 / (period * 1.3))).Math(Enums.OperationMath.Cos);
        using var r = x * (0.8 * max / width) + wave * (0.1 * max) + 0.1 * max;
        using var g = y * (0.7 * max / height) + wave * (-0.1 * max) + 0.15 * max;
        using var b = (x + y + seed * 97) * (0.6 * max / (width + height)) + 0.2 * max;
        using var ramp = x * (-1.5 * max / width) + 1.75 * max;
        using var a = alphaCutFrom is { } cut ? ((x >= cut.X) & (y >= cut.Y)).Ifthenelse(0, ramp) : ramp.Copy();
        using var rgb = alpha ? r.Bandjoin(g, b, a) : r.Bandjoin(g, b);
        using var clipped = rgb.Cast(sixteenBit ? Enums.BandFormat.Ushort : Enums.BandFormat.Uchar);
        using var tagged = clipped.Copy(interpretation: sixteenBit ? Enums.Interpretation.Rgb16 : Enums.Interpretation.Srgb);
        if (profile is null)
        {
            tagged.Tiffsave(path);
        }
        else
        {
            using var converted = tagged.IccTransform(profile, inputProfile: "srgb", intent: Enums.Intent.Relative, depth: sixteenBit ? 16 : 8);
            converted.Tiffsave(path);
        }

        return path;
    }

    public static string Sha256(string path) => Convert.ToHexString(SHA256.HashData(System.IO.File.ReadAllBytes(path)));
}

/// <summary>Decoded file pixels as int samples (8 or 16 bit), interleaved.</summary>
internal sealed record Decoded(int Width, int Height, int Bands, int Bits, int[] Samples, byte[]? Icc)
{
    public static Decoded Load(string path)
    {
        using var image = Image.NewFromFile(path, access: Enums.Access.Random);
        int bits = image.Format == Enums.BandFormat.Ushort ? 16 : 8;
        int[] samples = bits == 16
            ? Array.ConvertAll(image.WriteToMemory<ushort>(), v => (int)v)
            : Array.ConvertAll(image.WriteToMemory<byte>(), v => (int)v);
        byte[]? icc = image.Contains("icc-profile-data") ? (byte[])image.Get("icc-profile-data") : null;
        return new Decoded(image.Width, image.Height, image.Bands, bits, samples, icc);
    }

    public int At(int x, int y, int c) => Samples[(y * Width + x) * Bands + c];
}

/// <summary>A project whose sources are real files, served by <see cref="ProjectSources"/> over a temporary cache.</summary>
internal sealed class ProjectFixture : IDisposable
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(180);

    public ProjectFixture(TempDir dir, int canvasWidth, int canvasHeight, long cacheLimitBytes = 4 * CacheSettings.GiB)
    {
        Dir = dir;
        Project = Project.Create(Canvas.TryCreate(canvasWidth, canvasHeight).Canvas ?? throw new ArgumentException("bad canvas"));
        Store = CacheStore.Open(new CacheSettings(dir.File("cache"), cacheLimitBytes, minFreeDiskBytes: 0));
        Sources = new ProjectSources(Store, Project.Canvas.LongSidePx);
    }

    public TempDir Dir { get; }

    public Project Project { get; set; }

    public CacheStore Store { get; }

    public ProjectSources Sources { get; }

    public List<string> Paths { get; } = [];

    /// <summary>Adds a source file (model size = its size) filling the canvas, or with <paramref name="transform"/>.</summary>
    public SourceId AddSource(string path, int width, int height, SourceTransform? transform = null)
    {
        Project = ProjectEdits.AddSource(Project, width, height, new SourceFileRef(path), out var id);
        if (transform is not null) Project = ProjectEdits.SetSourceTransform(Project, id, transform);
        Paths.Add(path);
        Sources.Add(id, path, System.IO.File.Exists(path) ? SourceFiles.ComputeFingerprint(path) : new SourceFingerprint(1, new string('0', 64)));
        return id;
    }

    public StripSetId AddSet(double angle, double width, double? gap, params SourceId[] sources)
    {
        Project = ProjectEdits.AddStripSet(Project, out var id);
        Project = ProjectEdits.SetStripSetWidth(Project, id, new RelLength(width));
        Project = ProjectEdits.SetStripSetGap(Project, id, gap is { } g ? new GapSettings(true, new RelLength(g)) : new GapSettings(false, new RelLength(0.01)));
        Project = ProjectEdits.SetStripSetGeometry(Project, id, new StraightGeometry(angle, RelLength.Zero));
        Project = ProjectEdits.SetStripSetSources(Project, id, sources);
        return id;
    }

    /// <summary>Two sets at 30° and 120° with gaps, twill 2x1, shadow, opaque background.</summary>
    public void WovenScene(SourceId a, SourceId b, bool transparentBackground = false)
    {
        var s1 = AddSet(30, 0.09, 0.015, a, b);
        var s2 = AddSet(120, 0.08, 0.02, b, a);
        Project = ProjectEdits.SetPairPattern(Project, new SetPair(s1, s2), WeavePattern.Twill2x1);
        Project = ProjectEdits.SetShadow(Project, new ShadowSettings(true, new RelLength(0.004), 0.6, new RelLength(0.004), new RelLength(0.003)));
        Project = ProjectEdits.SetBackground(Project, new Background(transparentBackground, new ColorRgb8(40, 40, 48)));
        var errors = Project.Validate();
        if (errors.Count > 0) throw new InvalidOperationException(string.Join("; ", errors));
    }

    public SourcesSnapshot WaitFor(Func<SourcesSnapshot, bool> condition, string what)
    {
        var watch = Stopwatch.StartNew();
        while (true)
        {
            var s = Sources.Current;
            if (condition(s)) return s;
            if (watch.Elapsed > Timeout)
                Assert.Fail($"Timed out waiting for {what}: " + string.Join("; ", s.Sources.Select(x => $"{x.Id}:{x.Stage} {x.ProxyOnlyReason} {x.Error}")));
            Thread.Sleep(10);
        }
    }

    public SourcesSnapshot WaitAll(SourceStage stage) =>
        WaitFor(s => Project.Sources.All(p => s[p.Id]?.Stage == stage), $"all sources {stage}");

    public void Dispose()
    {
        Sources.Dispose();
        Store.Dispose();
    }
}
