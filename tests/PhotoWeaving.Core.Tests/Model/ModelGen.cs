using CsCheck;
using PhotoWeaving.Core.Collections;
using PhotoWeaving.Core.Model;

namespace PhotoWeaving.Core.Tests.Model;

/// <summary>Named model edit for property tests; ToString makes shrunk counterexamples readable.</summary>
internal sealed record Op(string Name, Func<Project, Project> Apply)
{
    public override string ToString() => Name;
}

/// <summary>Generators of random model edits covering every edit in <see cref="ProjectEdits"/>, including overrides.</summary>
internal static class ModelGen
{
    public static Project InitialProject() => Project.Create(Canvas.TryCreate(4000, 3000).Canvas!);

    public static readonly Gen<Canvas> ValidCanvas =
        from w in Gen.Int[1, CanvasLimits.MaxSidePx]
        from h in Gen.Int[1, (int)Math.Min(CanvasLimits.MaxSidePx, CanvasLimits.MaxPixels / w)]
        from dpi in Gen.Double[1, 2400]
        select Canvas.TryCreate(w, h, dpi).Canvas!;

    private static readonly Gen<int> Index = Gen.Int[0, 1000];
    private static readonly Gen<RelLength> PositiveLength = Gen.Double[1e-4, 0.5].Select(v => new RelLength(v));
    private static readonly Gen<RelLength> NonNegativeLength = Gen.Double[0, 0.1].Select(v => new RelLength(v));

    private static T Pick<T>(IReadOnlyList<T> list, int i) => list[i % list.Count];

    public static readonly Gen<RelPoint> NearPoint = Gen.Select(Gen.Double[-0.8, 0.8], Gen.Double[-0.8, 0.8], (x, y) => new RelPoint(x, y));

    /// <summary>Any path (may turn back and cross itself), 1–4 segments.</summary>
    public static readonly Gen<BezierPath> AnyPath =
        Gen.Int[1, 4].SelectMany(n => NearPoint.Array[3 * n + 1]).Select(pts => new BezierPath(ValueList<RelPoint>.From(pts)));

    /// <summary>
    /// Guide path monotone along the set direction: along values strictly increase within each segment's control points,
    /// so along'(t) &gt; 0; across steps are bounded so the slope stays below <see cref="SetGeometry.MaxSlope"/>.
    /// </summary>
    public static Gen<BezierPath> MonotoneGuide(double angleDeg) =>
        Gen.Int[1, 4].SelectMany(n => Gen.Select(
            Gen.Double[-0.7, -0.2], Gen.Double[0.01, 0.2].Array[3 * n], Gen.Double[-0.15, 0.15].Array[3 * n + 1],
            (start, steps, across) =>
            {
                var r = angleDeg * Math.PI / 180;
                double ax = Math.Cos(r), ay = Math.Sin(r), nx = -ay, ny = ax;
                var pts = new RelPoint[3 * n + 1];
                var along = start;
                for (var k = 0; k < pts.Length; k++)
                {
                    if (k > 0) along += steps[k - 1];
                    pts[k] = new RelPoint(along * ax + across[k] * nx, along * ay + across[k] * ny);
                }
                return new BezierPath(ValueList<RelPoint>.From(pts));
            }));

    public static readonly Gen<SetGeometry> Geometry = Gen.OneOf<SetGeometry>(
        Gen.Select(Gen.Double[-360, 360], Gen.Double[-0.3, 0.3], (a, o) => (SetGeometry)new StraightGeometry(a, new RelLength(o))),
        Gen.Select(Gen.Double[-360, 360], Gen.Double[0, 0.1], Gen.Double[0, 8], Gen.Double[-360, 360],
            (a, amp, f, ph) => (SetGeometry)new SineGeometry(a, new RelLength(amp), f, ph)),
        Gen.Double[-360, 360].SelectMany(a => MonotoneGuide(a).Select(path => (SetGeometry)new BezierGuideGeometry(a, path))));

    private static Op When(string name, Func<Project, bool> enabled, Func<Project, Project> apply) =>
        new(name, p => enabled(p) ? apply(p) : p);

    private static readonly Gen<Op>[] Ops =
    [
        ValidCanvas.Select(c => When($"SetCanvas({c})", p => ProjectEdits.CanSetCanvas(p, c), p => ProjectEdits.SetCanvas(p, c))),
        Gen.OneOf(WorkingColorSpace.Srgb, WorkingColorSpace.AdobeRgb)
            .Select(cs => new Op($"SetColorSpace({cs})", p => ProjectEdits.SetColorSpace(p, cs))),

        Gen.Select(Gen.Int[1, 20000], Gen.Int[1, 20000], (w, h) =>
            When($"AddSource({w}x{h})", ProjectEdits.CanAddSource,
                p => ProjectEdits.AddSource(p, w, h, new SourceFileRef($"/src/{w}x{h}.jpg"), out _))),
        Index.Select(i => When($"RemoveSource({i})", p => p.Sources.Count > 0,
            p => ProjectEdits.RemoveSource(p, Pick(p.Sources, i).Id))),
        Gen.Select(Index, Gen.Double[-1, 1], Gen.Double[-1, 1], Gen.Double[0.01, 5], Gen.Double[-720, 720], (i, x, y, s, r) =>
            When($"SetTransform({i}, {x:F3}, {y:F3}, {s:F3}, {r:F1})", p => p.Sources.Count > 0,
                p => ProjectEdits.SetSourceTransform(p, Pick(p.Sources, i).Id, new SourceTransform(new RelPoint(x, y), s, r)))),
        Gen.Select(Index, Gen.Double[-0.1, 0.1], Gen.Double[-0.1, 0.1], (i, x, y) =>
            When($"MoveSourceBy({i}, {x:F3}, {y:F3})", p => p.Sources.Count > 0,
                p => ProjectEdits.MoveSourceBy(p, Pick(p.Sources, i).Id, new RelPoint(x, y)))),
        Index.Select(i => When($"Fill({i})", p => p.Sources.Count > 0, p => ProjectEdits.FillFrame(p, Pick(p.Sources, i).Id))),
        Index.Select(i => When($"Fit({i})", p => p.Sources.Count > 0, p => ProjectEdits.FitFrame(p, Pick(p.Sources, i).Id))),
        Index.Select(i => When($"SetSourceFile({i})", p => p.Sources.Count > 0,
            p => ProjectEdits.SetSourceFile(p, Pick(p.Sources, i).Id, new SourceFileRef($"/moved/{i}.png")))),

        Gen.Const(When("AddStripSet", ProjectEdits.CanAddStripSet, p => ProjectEdits.AddStripSet(p, out _))),
        Index.Select(i => When($"RemoveStripSet({i})", p => p.StripSets.Count > 0,
            p => ProjectEdits.RemoveStripSet(p, Pick(p.StripSets, i).Id))),
        Gen.Select(Index, Gen.OneOf<string?>(null, "Tło", "set \"A\" / ż", new string('x', StripSet.MaxNameLength)), (i, name) =>
            When($"RenameStripSet({i}, {name})", p => p.StripSets.Count > 0,
                p => ProjectEdits.RenameStripSet(p, Pick(p.StripSets, i).Id, name))),
        Gen.Select(Index, PositiveLength, (i, w) => When($"SetStripSetWidth({i}, {w})",
            p => p.StripSets.Count > 0 && ProjectEdits.FitsStripLimit(p, Pick(p.StripSets, i) with { Width = w }) && ProjectEdits.FitsTableError(p, Pick(p.StripSets, i) with { Width = w }),
            p => ProjectEdits.SetStripSetWidth(p, Pick(p.StripSets, i).Id, w))),
        Gen.Select(Index, Gen.Bool, NonNegativeLength, (i, on, w) => When($"SetGap({i}, {on}, {w})",
            p => p.StripSets.Count > 0 && ProjectEdits.FitsStripLimit(p, Pick(p.StripSets, i) with { Gap = new GapSettings(on, w) }) && ProjectEdits.FitsTableError(p, Pick(p.StripSets, i) with { Gap = new GapSettings(on, w) }),
            p => ProjectEdits.SetStripSetGap(p, Pick(p.StripSets, i).Id, new GapSettings(on, w)))),
        Gen.Select(Index, Geometry, (i, g) => When($"SetGeometry({i}, {g})",
            p => p.StripSets.Count > 0 && ProjectEdits.FitsStripLimit(p, Pick(p.StripSets, i) with { Geometry = g }) && ProjectEdits.FitsTableError(p, Pick(p.StripSets, i) with { Geometry = g }),
            p => ProjectEdits.SetStripSetGeometry(p, Pick(p.StripSets, i).Id, g))),
        Gen.Select(Index, Gen.Int[0, 15], (i, mask) => When($"SetStripSetSources({i}, {mask})", p => p.StripSets.Count > 0,
            p => ProjectEdits.SetStripSetSources(p, Pick(p.StripSets, i).Id,
                p.Sources.Where((_, k) => (mask & (1 << k)) != 0).Select(s => s.Id)))),

        Gen.Select(PositiveLength, Index, Gen.Bool, (w, i, none) => When($"AddBezier({w}, {i}, {none})", ProjectEdits.CanAddBezierStrip,
            p => ProjectEdits.AddBezierStrip(p, w, none || p.Sources.Count == 0 ? null : Pick(p.Sources, i).Id, out _))),
        Index.Select(i => When($"RemoveBezier({i})", p => p.BezierStrips.Count > 0,
            p => ProjectEdits.RemoveBezierStrip(p, Pick(p.BezierStrips, i).Id))),
        Gen.Select(Index, Index, (i, j) => When($"MoveBezier({i}, {j})", p => p.BezierStrips.Count > 0,
            p => ProjectEdits.MoveBezierStrip(p, Pick(p.BezierStrips, i).Id, j % p.BezierStrips.Count))),
        Gen.Select(Index, PositiveLength, (i, w) => When($"SetBezierWidth({i}, {w})", p => p.BezierStrips.Count > 0,
            p => ProjectEdits.SetBezierStripWidth(p, Pick(p.BezierStrips, i).Id, w))),
        Gen.Select(Index, AnyPath, (i, path) => When($"SetBezierPath({i}, {path.Points})", p => p.BezierStrips.Count > 0,
            p => ProjectEdits.SetBezierStripPath(p, Pick(p.BezierStrips, i).Id, path))),
        Gen.Select(Index, Index, (i, j) => When($"SetBezierSource({i}, {j})", p => p.BezierStrips.Count > 0 && p.Sources.Count > 0,
            p => ProjectEdits.SetBezierStripSource(p, Pick(p.BezierStrips, i).Id, Pick(p.Sources, j).Id))),

        Gen.Select(Gen.Bool, Gen.Byte, Gen.Byte, Gen.Byte, (t, r, g, b) =>
            new Op($"SetBackground({t}, {r},{g},{b})", p => ProjectEdits.SetBackground(p, new Background(t, new ColorRgb8(r, g, b))))),
        Gen.Select(Gen.Bool, NonNegativeLength, Gen.Double[0, 1], Gen.Double[-0.01, 0.01], Gen.Double[-0.01, 0.01], (on, blur, op, x, y) =>
            new Op($"SetShadow({on}, {blur}, {op:F2}, {x:F4}, {y:F4})",
                p => ProjectEdits.SetShadow(p, new ShadowSettings(on, blur, op, new RelLength(x), new RelLength(y))))),
        Gen.Select(Index, Index, Gen.Enum<WeavePattern>(), (i, j, pat) => When($"SetPairPattern({i}, {j}, {pat})", p => p.StripSets.Count > 0,
            p =>
            {
                var a = Pick(p.StripSets, i).Id;
                var others = p.StripSets.Select(s => s.Id).Where(id => id != a).Append(StripSetId.BezierStrips).ToList();
                return ProjectEdits.SetPairPattern(p, new SetPair(a, Pick(others, j)), pat);
            })),
        Gen.Select(Gen.Int[0, 3], Index, Index, Gen.Int[-50, 50], Gen.Int[-50, 50], Gen.Bool, (kind, i, j, n, m, firstOnTop) =>
            When($"Override{kind}({i}, {j}, {n}, {m}, {firstOnTop})", p => p.StripSets.Count > 0 && p.StripSets.Count + p.BezierStrips.Count > 1,
                p =>
                {
                    var a = Pick(p.StripSets, i).Id;
                    var others = p.StripSets.Where(s => s.Id != a).Select(s => new StripRef(s.Id, m))
                        .Concat(p.BezierStrips.Select(bz => StripRef.OfBezier(bz.Id))).ToList();
                    var pair = new StripPair(new StripRef(a, n), Pick(others, j));
                    return kind switch
                    {
                        0 => ProjectEdits.SetOverride(p, pair, firstOnTop ? pair.First : pair.Second),
                        1 => ProjectEdits.FlipCrossing(p, pair),
                        2 => ProjectEdits.BrushOverrides(p, [pair], a, firstOnTop ? BrushMode.Up : BrushMode.Down),
                        _ => ProjectEdits.ClearOverrides(p),
                    };
                })),
        Gen.Select(Index, Gen.Bool, (i, on) => When($"SetStripSetCastsShadow({i}, {on})", p => p.StripSets.Count > 0,
            p => ProjectEdits.SetStripSetCastsShadow(p, Pick(p.StripSets, i).Id, on))),
        Gen.Select(Index, Gen.Bool, (i, on) => When($"SetBezierCastsShadow({i}, {on})", p => p.BezierStrips.Count > 0,
            p => ProjectEdits.SetBezierStripCastsShadow(p, Pick(p.BezierStrips, i).Id, on))),
    ];

    /// <summary>Additions are weighted up so sequences reach non-trivial projects.</summary>
    public static readonly Gen<Op> AnyOp = Gen.Frequency(
        Ops.Select((g, k) => (k is 2 or 9 or 15 ? 4 : 1, (IGen<Op>)g)).ToArray());

    public static Project ApplyAll(Project start, IEnumerable<Op> ops) => ops.Aggregate(start, (p, op) => op.Apply(p));
}
