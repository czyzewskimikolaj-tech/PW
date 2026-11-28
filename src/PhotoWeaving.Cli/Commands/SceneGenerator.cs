using NetVips;
using PhotoWeaving.Core.Files;
using PhotoWeaving.Core.Model;

namespace PhotoWeaving.Cli.Commands;

/// <summary>Kinds of generated scenes.</summary>
public enum SceneKind
{
    /// <summary>Two straight sets (30° and 120°) with gaps, twill 2x1, shadow, opaque background.</summary>
    Woven,
    /// <summary>As <see cref="Woven"/>, the second set sinusoidal.</summary>
    Sine,
    /// <summary>As <see cref="Woven"/> plus one single Bézier strip.</summary>
    Bezier,
}

public enum SceneSourceFormat
{
    Jpeg,
    Png,
    Tiff8,
    Tiff16,
}

/// <summary>Parameters of <see cref="SceneGenerator.Write"/>.</summary>
public sealed record SceneSpec(int Width, int Height, int Sources = 2, SceneKind Kind = SceneKind.Woven,
    SceneSourceFormat SourceFormat = SceneSourceFormat.Jpeg, bool Alpha = false)
{
    /// <summary>Sources are generated at this multiple of the canvas size (1 = one source pixel per canvas pixel).</summary>
    public double SourceScale { get; init; } = 1;

    /// <summary>About 3:2 canvas of at least <paramref name="megapixels"/> Mpx (at most <see cref="CanvasLimits.MaxPixels"/>).</summary>
    public static (int Width, int Height) CanvasFor(double megapixels)
    {
        var pixels = Math.Min(megapixels * 1e6, CanvasLimits.MaxPixels);
        var h = Math.Max(1, (int)Math.Round(Math.Sqrt(pixels / 1.5)));
        var w = Math.Max(1, (int)Math.Ceiling(pixels / h));
        if ((long)w * h > CanvasLimits.MaxPixels) w = (int)(CanvasLimits.MaxPixels / h);
        return (Math.Max(1, w), Math.Max(1, h));
    }
}

/// <summary>
/// Writes a test project: generated source images (smooth gradients plus a sine detail pattern, optionally with an alpha
/// ramp) and a <c>.pweave</c> referencing them by relative path, so the folder can be moved as a whole.
/// </summary>
public static class SceneGenerator
{
    public const string ProjectFileName = "scene" + ProjectFile.Extension;

    /// <returns>Path of the written project file.</returns>
    public static string Write(string directory, SceneSpec spec, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(spec);
        if (spec.Sources is < 1 or > ProjectLimits.MaxSources) throw new ArgumentOutOfRangeException(nameof(spec), "Sources: 1–" + ProjectLimits.MaxSources);
        var created = Canvas.TryCreate(spec.Width, spec.Height);
        var canvas = created.Canvas ?? throw new ArgumentException($"Invalid canvas {spec.Width}x{spec.Height}: {created.Errors}", nameof(spec));
        Directory.CreateDirectory(directory);

        var project = Project.Create(canvas);
        var ids = new List<SourceId>();
        var sw = Math.Max(1, (int)Math.Round(spec.Width * spec.SourceScale));
        var sh = Math.Max(1, (int)Math.Round(spec.Height * spec.SourceScale));
        for (var i = 0; i < spec.Sources; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var path = Path.Combine(directory, $"source{i + 1}{Extension(spec.SourceFormat)}");
            WriteSource(path, sw, sh, spec.SourceFormat, spec.Alpha, seed: i);
            project = ProjectEdits.AddSource(project, sw, sh, new SourceFileRef(Path.GetFullPath(path)) { Fingerprint = SourceFiles.ComputeFingerprint(path, cancellationToken) }, out var id);
            if (i > 0)
            {
                var s = project.GetSource(id);
                project = ProjectEdits.SetSourceTransform(project, id, s.Transform with { Scale = s.Transform.Scale * 1.06, RotationDeg = 2.5 * i });
            }
            ids.Add(id);
        }

        project = Weave(project, ids, spec.Kind);
        var errors = project.Validate();
        if (errors.Count > 0) throw new InvalidOperationException("Generated scene is invalid: " + string.Join("; ", errors));
        var file = Path.Combine(directory, ProjectFileName);
        ProjectFile.Save(project, file);
        return Path.GetFullPath(file);
    }

    private static Project Weave(Project p, List<SourceId> ids, SceneKind kind)
    {
        SourceId At(int i) => ids[i % ids.Count];
        var first = ids.Count >= 4 ? new[] { At(0), At(2) } : [At(0), At(1)];
        var second = ids.Count switch { >= 4 => new[] { At(1), At(3) }, 3 => [At(2), At(0)], _ => [At(1), At(0)] };

        p = ProjectEdits.AddStripSet(p, out var s1);
        p = ProjectEdits.SetStripSetWidth(p, s1, new RelLength(0.05));
        p = ProjectEdits.SetStripSetGap(p, s1, new GapSettings(true, new RelLength(0.006)));
        p = ProjectEdits.SetStripSetGeometry(p, s1, new StraightGeometry(30, RelLength.Zero));
        p = ProjectEdits.SetStripSetSources(p, s1, first);

        p = ProjectEdits.AddStripSet(p, out var s2);
        p = ProjectEdits.SetStripSetWidth(p, s2, new RelLength(0.045));
        p = ProjectEdits.SetStripSetGap(p, s2, new GapSettings(true, new RelLength(0.008)));
        p = ProjectEdits.SetStripSetGeometry(p, s2, kind == SceneKind.Sine
            ? new SineGeometry(120, new RelLength(0.02), 3, 0)
            : new StraightGeometry(120, RelLength.Zero));
        p = ProjectEdits.SetStripSetSources(p, s2, second);

        p = ProjectEdits.SetPairPattern(p, new SetPair(s1, s2), WeavePattern.Twill2x1);
        p = ProjectEdits.SetShadow(p, new ShadowSettings(true, new RelLength(0.003), 0.55, new RelLength(0.002), new RelLength(0.002)));
        p = ProjectEdits.SetBackground(p, new Background(false, new ColorRgb8(40, 40, 48)));
        if (kind == SceneKind.Bezier)
        {
            var path = new BezierPath(Core.Collections.ValueList.Of(
                new RelPoint(-0.45, 0.2), new RelPoint(-0.15, -0.35), new RelPoint(0.15, 0.35), new RelPoint(0.45, -0.2)));
            p = ProjectEdits.AddBezierStrip(p, new RelLength(0.04), At(0), out _, path);
        }

        return p;
    }

    private static string Extension(SceneSourceFormat f) => f switch
    {
        SceneSourceFormat.Jpeg => ".jpg",
        SceneSourceFormat.Png => ".png",
        _ => ".tif",
    };

    /// <summary>Generated pattern, streamed by libvips (no full image in memory).</summary>
    internal static void WriteSource(string path, int width, int height, SceneSourceFormat format, bool alpha, int seed)
    {
        var sixteen = format == SceneSourceFormat.Tiff16;
        if (format == SceneSourceFormat.Jpeg) alpha = false;
        var max = sixteen ? 65535.0 : 255.0;
        var period = Math.Max(24.0, Math.Max(width, height) / 160.0);
        using var xyz = Image.Xyz(width, height);
        using var x = xyz[0];
        using var y = xyz[1];
        using var wave = ((x + seed * 31) * (360.0 / period)).Math(Enums.OperationMath.Sin) * (y * (360.0 / (period * 1.3))).Math(Enums.OperationMath.Cos);
        using var r = x * (0.7 * max / width) + wave * (0.1 * max) + (0.1 + 0.05 * seed) * max;
        using var g = y * (0.6 * max / height) + wave * (-0.1 * max) + 0.15 * max;
        using var b = (x + y) * (0.5 * max / (width + height)) + (0.35 - 0.05 * seed) * max;
        using var a = x * (-1.0 * max / width) + 1.5 * max;
        using var rgb = alpha ? r.Bandjoin(g, b, a) : r.Bandjoin(g, b);
        using var cast = rgb.Cast(sixteen ? Enums.BandFormat.Ushort : Enums.BandFormat.Uchar);
        using var tagged = cast.Copy(interpretation: sixteen ? Enums.Interpretation.Rgb16 : Enums.Interpretation.Srgb);
        switch (format)
        {
            case SceneSourceFormat.Jpeg:
                tagged.Jpegsave(path, q: 92);
                break;
            case SceneSourceFormat.Png:
                tagged.Pngsave(path, compression: 1);
                break;
            default:
                tagged.Tiffsave(path, compression: Enums.ForeignTiffCompression.Lzw, tile: true, tileWidth: 256, tileHeight: 256);
                break;
        }
    }
}
