using PhotoWeaving.Core.Model;
using PhotoWeaving.Render.Sources;

namespace PhotoWeaving.App.CanvasView;

/// <summary>
/// Generated test scene (no image files): two straight sets at 30° and 120° with gaps, twill 2x1, shadow, two
/// gradient sources, one with alpha and rotated so its edge lies in the canvas. Shown until the project view model
/// feeds the canvas.
/// </summary>
public static class DemoScene
{
    private static readonly double[] Angles = [30, 120, 75, 165];

    private static readonly Lazy<CanvasScene> SharedScene = new(() =>
    {
        var (project, sources) = Create();
        return new CanvasScene(project, sources);
    });

    /// <summary>One shared instance (sources are immutable).</summary>
    public static CanvasScene Shared => SharedScene.Value;

    public static (Project Project, IReadOnlyDictionary<SourceId, ISourceImage> Sources) Create(int widthPx = 1200, int heightPx = 800,
        int stripSets = 2)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(stripSets, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(stripSets, ProjectLimits.MaxStripSets);
        var canvas = PhotoWeaving.Core.Model.Canvas.TryCreate(widthPx, heightPx).Canvas ?? throw new ArgumentException("Canvas outside limits.");
        var project = Project.Create(canvas);
        var sources = new Dictionary<SourceId, ISourceImage>();

        project = Add(project, sources, Gradient(640, 480, hue: 0, alpha: false), null, out var a);
        project = Add(project, sources, Gradient(480, 360, hue: 1, alpha: true), new SourceTransform(new RelPoint(0.06, 0.03), 0.8, 12), out var b);

        var ids = new List<StripSetId>();
        for (var i = 0; i < stripSets; i++)
        {
            project = ProjectEdits.AddStripSet(project, out var set);
            project = ProjectEdits.SetStripSetWidth(project, set, new RelLength(0.06 + 0.01 * i));
            project = ProjectEdits.SetStripSetGap(project, set, new GapSettings(true, new RelLength(0.012)));
            project = ProjectEdits.SetStripSetGeometry(project, set, new StraightGeometry(Angles[i], RelLength.Zero));
            project = ProjectEdits.SetStripSetSources(project, set, i % 2 == 0 ? [a, b] : [b]);
            ids.Add(set);
        }
        if (ids.Count >= 2) project = ProjectEdits.SetPairPattern(project, new SetPair(ids[0], ids[1]), WeavePattern.Twill2x1);
        project = ProjectEdits.SetBackground(project, new Background(false, new ColorRgb8(40, 40, 48)));
        project = ProjectEdits.SetShadow(project, new ShadowSettings(true, new RelLength(0.004), 0.6, new RelLength(0.004), new RelLength(0.003)));

        var errors = project.Validate();
        if (errors.Count > 0) throw new InvalidOperationException(string.Join("; ", errors));
        return (project, sources);
    }

    private static Project Add(Project project, Dictionary<SourceId, ISourceImage> sources, MemorySourceImage image,
        SourceTransform? transform, out SourceId id)
    {
        project = ProjectEdits.AddSource(project, image.Width, image.Height, new SourceFileRef($"/demo/{sources.Count}.png"), out id);
        if (transform is not null) project = ProjectEdits.SetSourceTransform(project, id, transform);
        sources[id] = image;
        return project;
    }

    /// <summary>Smooth gradient with a coarse checker; with alpha: transparent left quarter and a soft ramp to opaque.</summary>
    private static MemorySourceImage Gradient(int width, int height, int hue, bool alpha)
    {
        var bytes = new byte[width * height * 4];
        for (var y = 0; y < height; y++)
            for (var x = 0; x < width; x++)
            {
                var checker = ((x / 32 + y / 32) & 1) == 0 ? 0.08 : 0.0;
                double u = (double)x / (width - 1), v = (double)y / (height - 1);
                var (r, g, b) = hue == 0 ? (0.2 + 0.7 * u + checker, 0.15 + 0.6 * v, 0.35) : (0.85 - 0.5 * v, 0.3 + checker, 0.2 + 0.7 * u);
                var a = !alpha ? 1.0 : Math.Clamp((u - 0.25) / 0.25, 0, 1);
                var i = (y * width + x) * 4;
                bytes[i] = Q(r * a);
                bytes[i + 1] = Q(g * a);
                bytes[i + 2] = Q(b * a);
                bytes[i + 3] = Q(a);
            }
        return new MemorySourceImage(width, height, bytes, SourceSampleType.UInt8, SourceAlphaMode.Premultiplied);

        static byte Q(double value) => (byte)Math.Round(Math.Clamp(value, 0, 1) * 255);
    }
}
