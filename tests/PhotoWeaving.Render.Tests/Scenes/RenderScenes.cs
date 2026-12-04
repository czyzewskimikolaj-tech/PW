using PhotoWeaving.Core.Collections;
using PhotoWeaving.Core.Model;
using PhotoWeaving.Render.Reference;
using PhotoWeaving.Render.Sources;

namespace PhotoWeaving.Render.Tests.Scenes;

/// <summary>A project with its source pixels; small enough for exact tests (≤ 512²), reusable by the shader tests.</summary>
public sealed record RenderScene(string Name, Project Project, IReadOnlyDictionary<SourceId, ISourceImage> Sources)
{
    public ReferenceRenderer Renderer() => ReferenceRenderer.Create(Project, Sources);

    public RenderScene With(Func<Project, Project> edit, string? suffix = null) =>
        this with { Project = edit(Project), Name = suffix is null ? Name : $"{Name}+{suffix}" };

    public override string ToString() => Name;
}

/// <summary>Builds a project in code: sources, sets, single Bézier strips, patterns, shadow.</summary>
public sealed class SceneBuilder
{
    private readonly Dictionary<SourceId, ISourceImage> _sources = new();

    public Project Project { get; private set; }

    public SceneBuilder(int widthPx, int heightPx) =>
        Project = Project.Create(Canvas.TryCreate(widthPx, heightPx).Canvas ?? throw new ArgumentException("Bad canvas."));

    /// <summary>Adds a source whose model size is the image size; placed with "Wypełnij kadr" unless a transform is given.</summary>
    public SourceId Source(ISourceImage image, SourceTransform? transform = null)
    {
        var width = (int)Math.Round(image.Width * image.ScaleX);
        var height = (int)Math.Round(image.Height * image.ScaleY);
        Project = ProjectEdits.AddSource(Project, width, height, new SourceFileRef($"/synthetic/{_sources.Count}.png"), out var id);
        if (transform is not null) Project = ProjectEdits.SetSourceTransform(Project, id, transform);
        _sources[id] = image;
        return id;
    }

    public StripSetId Set(SetGeometry geometry, double width, double? gap, params SourceId[] sources)
    {
        Project = ProjectEdits.AddStripSet(Project, out var id);
        Project = ProjectEdits.SetStripSetWidth(Project, id, new RelLength(width));
        Project = ProjectEdits.SetStripSetGap(Project, id, gap is { } g ? new GapSettings(true, new RelLength(g)) : new GapSettings(false, new RelLength(0.01)));
        Project = ProjectEdits.SetStripSetGeometry(Project, id, geometry);
        Project = ProjectEdits.SetStripSetSources(Project, id, sources);
        return id;
    }

    /// <summary>Single Bézier strip through cubic points P0, C1, C2, P1, … (relative to the canvas centre).</summary>
    public BezierStripId Bezier(double width, SourceId? source, params (double X, double Y)[] points)
    {
        var path = new BezierPath(ValueList<RelPoint>.From(points.Select(p => new RelPoint(p.X, p.Y))));
        Project = ProjectEdits.AddBezierStrip(Project, new RelLength(width), source, out var id, path);
        return id;
    }

    public SceneBuilder Pattern(StripSetId a, StripSetId b, WeavePattern pattern)
    {
        Project = ProjectEdits.SetPairPattern(Project, new SetPair(a, b), pattern);
        return this;
    }

    public SceneBuilder Shadow(double blur, double opacity, double offsetX, double offsetY, bool enabled = true)
    {
        Project = ProjectEdits.SetShadow(Project, new ShadowSettings(enabled, new RelLength(blur), opacity, new RelLength(offsetX), new RelLength(offsetY)));
        return this;
    }

    public SceneBuilder Background(byte r, byte g, byte b)
    {
        Project = ProjectEdits.SetBackground(Project, new Background(false, new ColorRgb8(r, g, b)));
        return this;
    }

    public SceneBuilder TransparentBackground()
    {
        Project = ProjectEdits.SetBackground(Project, new Background(true, new ColorRgb8(0, 0, 0)));
        return this;
    }

    public SceneBuilder Edit(Func<Project, Project> edit)
    {
        Project = edit(Project);
        return this;
    }

    public RenderScene Build(string name)
    {
        var errors = Project.Validate();
        if (errors.Count > 0) throw new InvalidOperationException($"{name}: " + string.Join("; ", errors));
        return new RenderScene(name, Project, new Dictionary<SourceId, ISourceImage>(_sources));
    }
}

/// <summary>Scenes used by the reference tests and the shader tests.</summary>
public static class RenderScenes
{
    public const int Width = 384;
    public const int Height = 288;

    private static readonly ShadowParams DefaultShadow = new(0.004, 0.6, 0.004, 0.003);

    private sealed record ShadowParams(double Blur, double Opacity, double X, double Y);

    // Generated once: images are immutable, so scenes share them.
    private static readonly Lazy<MemorySourceImage> SourceA = new(() => SyntheticSources.Create(400, 300, SyntheticSources.Gradient(400, 300, 0)));
    private static readonly Lazy<MemorySourceImage> SourceB = new(() => SyntheticSources.Create(900, 600, SyntheticSources.Gradient(900, 600, 1), SourceSampleType.UInt16));
    private static readonly Lazy<MemorySourceImage> SourceC = new(() => SyntheticSources.Create(160, 120, SyntheticSources.Gradient(160, 120, 2), SourceSampleType.Float32, SourceAlphaMode.Premultiplied));
    private static readonly Lazy<MemorySourceImage> SourceD = new(() => SyntheticSources.Create(200, 150, SyntheticSources.WithAlpha(SyntheticSources.Gradient(200, 150, 3), 200, 150), SourceSampleType.UInt8, SourceAlphaMode.Premultiplied));
    private static readonly Lazy<IReadOnlyList<RenderScene>> AllScenes = new(() =>
    [
        StraightAngled(), Sine(), Guide(), ThreeBeziersWithSet(), ThreeBeziersAlphaEdge(), SelfCrossing(), ManualOverride(),
        GapZeroSameSource(), FourSets(), FourSetsOverrides(), OverrideCycle(), FourSetsPartialShadow(), ThreeBeziersPartialShadow(),
    ]);

    private static SceneBuilder NewBuilder(out SourceId a, out SourceId b, out SourceId c)
    {
        var builder = new SceneBuilder(Width, Height);
        a = builder.Source(SourceA.Value);
        b = builder.Source(SourceB.Value);
        c = builder.Source(SourceC.Value);
        builder.Background(40, 40, 48);
        builder.Shadow(DefaultShadow.Blur, DefaultShadow.Opacity, DefaultShadow.X, DefaultShadow.Y);
        return builder;
    }

    /// <summary>Source with alpha (transparent third, soft ramp, hole), rotated and scaled down so its edges lie in the frame.</summary>
    private static SourceId AlphaSourceWithEdge(SceneBuilder builder) =>
        builder.Source(SourceD.Value, new SourceTransform(new RelPoint(0.08, 0.04), 0.75, 15));

    /// <summary>Two straight sets at 30° and 120°, gaps, two sources cycled, twill 2x1, shadow.</summary>
    public static RenderScene StraightAngled()
    {
        var builder = NewBuilder(out var a, out var b, out _);
        var s1 = builder.Set(new StraightGeometry(30, new RelLength(0.01)), 0.07, 0.015, a, b);
        var s2 = builder.Set(new StraightGeometry(120, RelLength.Zero), 0.06, 0.02, b);
        builder.Pattern(s1, s2, WeavePattern.Twill2x1);
        return builder.Build(nameof(StraightAngled));
    }

    /// <summary>Sine set over a straight set.</summary>
    public static RenderScene Sine()
    {
        var builder = NewBuilder(out var a, out var b, out _);
        builder.Set(new SineGeometry(10, new RelLength(0.03), 3, 30), 0.07, 0.01, a);
        builder.Set(new StraightGeometry(100, RelLength.Zero), 0.05, 0.015, b, a);
        return builder.Build(nameof(Sine));
    }

    /// <summary>Bézier guide set with a straight set.</summary>
    public static RenderScene Guide()
    {
        var builder = NewBuilder(out var a, out var b, out var c);
        var path = new BezierPath(ValueList<RelPoint>.From(new (double X, double Y)[]
        {
            (-0.6, 0), (-0.3, -0.08), (-0.1, 0.08), (0.1, 0), (0.25, -0.06), (0.4, 0.05), (0.6, 0),
        }.Select(p => new RelPoint(p.X, p.Y))));
        builder.Set(new BezierGuideGeometry(0, path), 0.06, 0.012, a, c);
        builder.Set(new StraightGeometry(80, RelLength.Zero), 0.05, 0.02, b);
        return builder.Build(nameof(Guide));
    }

    private static void ThreeStrips(SceneBuilder builder, SourceId s1, SourceId s2, SourceId s3)
    {
        builder.Bezier(0.09, s1, (-0.45, -0.2), (-0.15, -0.25), (0.15, 0.2), (0.45, 0.15));
        builder.Bezier(0.08, s2, (-0.3, 0.3), (-0.1, 0.0), (0.1, 0.05), (0.35, -0.3));
        builder.Bezier(0.07, s3, (-0.45, 0.05), (-0.15, 0.2), (0.15, -0.2), (0.45, -0.05));
    }

    /// <summary>Three overlapping single Bézier strips and a regular set between them in the order.</summary>
    public static RenderScene ThreeBeziersWithSet()
    {
        var builder = NewBuilder(out var a, out var b, out var c);
        builder.Set(new StraightGeometry(45, RelLength.Zero), 0.06, 0.02, a);
        ThreeStrips(builder, b, c, b);
        return builder.Build(nameof(ThreeBeziersWithSet));
    }

    /// <summary>The same with a source that has alpha and its edge inside the frame.</summary>
    public static RenderScene ThreeBeziersAlphaEdge()
    {
        var builder = NewBuilder(out _, out var b, out _);
        var d = AlphaSourceWithEdge(builder);
        builder.Set(new StraightGeometry(45, RelLength.Zero), 0.06, 0.02, d);
        ThreeStrips(builder, b, d, d);
        return builder.Build(nameof(ThreeBeziersAlphaEdge));
    }

    /// <summary>A single Bézier strip that crosses itself (loop), over a straight set.</summary>
    public static RenderScene SelfCrossing()
    {
        var builder = NewBuilder(out var a, out _, out var c);
        builder.Set(new StraightGeometry(0, RelLength.Zero), 0.08, 0.03, a);
        builder.Bezier(0.07, c, (-0.35, 0.2), (0.6, -0.35), (-0.6, -0.35), (0.35, 0.2));
        return builder.Build(nameof(SelfCrossing));
    }

    /// <summary><see cref="StraightAngled"/> with one manual override at the centre crossing.</summary>
    public static RenderScene ManualOverride()
    {
        var scene = StraightAngled();
        var p = scene.Project;
        var pair = new StripPair(new StripRef(p.StripSets[0].Id, 0), new StripRef(p.StripSets[1].Id, 0));
        return scene.With(q => ProjectEdits.FlipCrossing(q, pair), "override") with { Name = nameof(ManualOverride) };
    }

    /// <summary>Gap 0, one source: strip edges must not show; black background would show through a seam.</summary>
    public static RenderScene GapZeroSameSource()
    {
        var builder = NewBuilder(out var a, out _, out _);
        builder.Background(0, 0, 0);
        builder.Set(new StraightGeometry(25, RelLength.Zero), 0.05, null, a);
        builder.Set(new SineGeometry(-60, new RelLength(0.02), 2.5, 0), 0.045, null, a);
        return builder.Build(nameof(GapZeroSameSource));
    }

    /// <summary>Four sets with different patterns, gaps, cycled sources and shadow.</summary>
    public static RenderScene FourSets()
    {
        var builder = NewBuilder(out var a, out var b, out var c);
        var s1 = builder.Set(new StraightGeometry(0, RelLength.Zero), 0.07, 0.015, a, b);
        var s2 = builder.Set(new StraightGeometry(90, RelLength.Zero), 0.06, 0.02, b, c);
        var s3 = builder.Set(new SineGeometry(45, new RelLength(0.02), 2, 0), 0.05, 0.02, c);
        var s4 = builder.Set(new StraightGeometry(135, new RelLength(0.02)), 0.05, 0.03, a);
        builder.Pattern(s1, s2, WeavePattern.Satin5).Pattern(s1, s3, WeavePattern.Basket2x2).Pattern(s2, s4, WeavePattern.Twill2x2);
        return builder.Build(nameof(FourSets));
    }

    /// <summary><see cref="FourSets"/> with overrides at crossings of every set pair that crosses, no override cycle.</summary>
    public static RenderScene FourSetsOverrides()
    {
        var scene = FourSets();
        var p = scene.Project;
        StripRef S(int set, int number) => new(p.StripSets[set].Id, number);
        var pairs = new[]
        {
            new StripPair(S(0, 0), S(1, 0)), new StripPair(S(0, 1), S(2, 0)), new StripPair(S(1, -1), S(3, 0)),
            new StripPair(S(2, 1), S(3, 1)), new StripPair(S(0, -1), S(3, -1)), new StripPair(S(1, 1), S(2, -1)),
        };
        return scene.With(q => pairs.Aggregate(q, ProjectEdits.FlipCrossing), "overrides") with { Name = nameof(FourSetsOverrides) };
    }

    /// <summary>
    /// Three sets whose strips 0 cross at the centre, overrides on the three pairs forming a cycle (0 under 1 under 2 under
    /// 0), the newest closing it: the override resolution has to drop the oldest one there.
    /// </summary>
    public static RenderScene OverrideCycle()
    {
        var builder = NewBuilder(out var a, out var b, out var c);
        var s1 = builder.Set(new StraightGeometry(0, RelLength.Zero), 0.091, 0.015, a);
        var s2 = builder.Set(new StraightGeometry(60, RelLength.Zero), 0.08, 0.02, b);
        var s3 = builder.Set(new SineGeometry(120, new RelLength(0.01), 2, 0), 0.07, 0.02, c);
        builder.Pattern(s1, s2, WeavePattern.Twill2x1).Pattern(s2, s3, WeavePattern.Plain1x1).Pattern(s1, s3, WeavePattern.Basket2x2);
        builder.Edit(p =>
        {
            StripRef S(int set) => new(p.StripSets[set].Id, 0);
            p = ProjectEdits.SetOverride(p, new StripPair(S(0), S(1)), S(1));
            p = ProjectEdits.SetOverride(p, new StripPair(S(1), S(2)), S(2));
            return ProjectEdits.SetOverride(p, new StripPair(S(2), S(0)), S(0));
        });
        return builder.Build(nameof(OverrideCycle));
    }

    /// <summary><see cref="FourSets"/> with the shadow switched off for the second and the fourth set.</summary>
    public static RenderScene FourSetsPartialShadow() => FourSets().With(p =>
    {
        p = ProjectEdits.SetStripSetCastsShadow(p, p.StripSets[1].Id, false);
        return ProjectEdits.SetStripSetCastsShadow(p, p.StripSets[3].Id, false);
    }) with { Name = nameof(FourSetsPartialShadow) };

    /// <summary><see cref="ThreeBeziersWithSet"/> with the shadow switched off for the set and the middle Bézier strip.</summary>
    public static RenderScene ThreeBeziersPartialShadow() => ThreeBeziersWithSet().With(p =>
    {
        p = ProjectEdits.SetStripSetCastsShadow(p, p.StripSets[0].Id, false);
        return ProjectEdits.SetBezierStripCastsShadow(p, p.BezierStrips[1].Id, false);
    }) with { Name = nameof(ThreeBeziersPartialShadow) };

    /// <summary>Two wide single Bézier strips crossing at the centre, nothing else: the upper one is the only possible caster.</summary>
    public static RenderScene TwoBeziersCrossing()
    {
        var builder = NewBuilder(out var a, out var b, out _);
        builder.Bezier(0.12, a, (-0.45, -0.2), (-0.15, -0.1), (0.15, 0.1), (0.45, 0.2));
        builder.Bezier(0.12, b, (-0.3, 0.3), (-0.1, 0.1), (0.1, -0.1), (0.3, -0.3));
        return builder.Build(nameof(TwoBeziersCrossing));
    }

    /// <summary>All scenes, built once (records and source images are immutable).</summary>
    public static IReadOnlyList<RenderScene> All() => AllScenes.Value;
}
