using PhotoWeaving.Core.Collections;
using PhotoWeaving.Core.Geometry;

namespace PhotoWeaving.Core.Model;

/// <summary>
/// Pure model edits: each returns a new <see cref="Project"/> and leaves the input untouched.
/// Unknown ids, invalid values and exceeded count limits throw (the UI prevents them; see the Can* queries).
/// Canvas size rejection with explanation is handled by <see cref="Canvas.TryCreate(long, long, double)"/> before <see cref="SetCanvas"/>.
/// </summary>
public static partial class ProjectEdits
{
    /// <summary>False when a strip set would exceed <see cref="StripLimits.MaxStripsPerSet"/> or the guide table error
    /// (<see cref="SetsOverTableError"/>) on <paramref name="canvas"/>.</summary>
    public static bool CanSetCanvas(Project p, Canvas canvas) =>
        SetsOverStripLimit(p, canvas).Count == 0 && SetsOverTableError(p, canvas).Count == 0;

    /// <summary>Strip sets that would exceed <see cref="StripLimits.MaxStripsPerSet"/> on <paramref name="canvas"/>, in list order;
    /// the UI names them when it explains the rejection.</summary>
    public static IReadOnlyList<StripSetId> SetsOverStripLimit(Project p, Canvas canvas)
    {
        ArgumentNullException.ThrowIfNull(canvas);
        return p.StripSets.Where(s => !StripLimits.Fits(s, canvas)).Select(s => s.Id).ToList();
    }

    /// <summary>Sine sets whose guide table would exceed <see cref="GuideTable.MaxAllowedErrorPx"/> on <paramref name="canvas"/>
    /// (<see cref="StripLimits.TableFits"/>), in list order; the UI names them when it explains the rejection.</summary>
    public static IReadOnlyList<StripSetId> SetsOverTableError(Project p, Canvas canvas)
    {
        ArgumentNullException.ThrowIfNull(canvas);
        return p.StripSets.Where(s => !StripLimits.TableFits(s, canvas)).Select(s => s.Id).ToList();
    }

    // A canvas change that would push a set over 512 strips is rejected, naming the set(s).
    // The same for a sine set whose table error would exceed 0.1 px.
    public static Project SetCanvas(Project p, Canvas canvas)
    {
        var over = SetsOverStripLimit(p, canvas);
        if (over.Count > 0)
            throw new ProjectEditException(ProjectEditError.StripLimit, over,
                $"Strip set(s) {string.Join(", ", over.Select(id => id.Value))} would exceed {StripLimits.MaxStripsPerSet} strips.");
        var table = SetsOverTableError(p, canvas);
        if (table.Count > 0)
            throw new ProjectEditException(ProjectEditError.TableError, table,
                $"Strip set(s) {string.Join(", ", table.Select(id => id.Value))} would exceed the guide table error of {GuideTable.MaxAllowedErrorPx} px.");
        return p with { Canvas = canvas };
    }

    public static Project SetColorSpace(Project p, WorkingColorSpace space) =>
        Enum.IsDefined(space) ? p with { ColorSpace = space } : throw new ArgumentOutOfRangeException(nameof(space));

    // ---- Sources ----

    public static bool CanAddSource(Project p) => p.Sources.Count < ProjectLimits.MaxSources;

    /// <summary>Adds a source placed with "Wypełnij kadr".</summary>
    // Initial placement of a new source: Fill or Fit.
    public static Project AddSource(Project p, int widthPx, int heightPx, SourceFileRef file, out SourceId id)
    {
        if (!CanAddSource(p)) throw new InvalidOperationException($"At most {ProjectLimits.MaxSources} sources.");
        if (widthPx < 1 || heightPx < 1) throw new ArgumentOutOfRangeException(nameof(widthPx), "Source size must be positive.");
        ArgumentNullException.ThrowIfNull(file);
        id = new SourceId(p.Ids.NextSource);
        var source = new Source(id, widthPx, heightPx, file, SourceTransform.Default);
        source = source with { Transform = Framing.Fill(p.Canvas, source) };
        return p with
        {
            Sources = p.Sources.Add(source),
            Ids = p.Ids with { NextSource = id.Value + 1 },
        };
    }

    /// <summary>Removes a source and every reference to it (set source lists, Bézier strips).</summary>
    // What happens to sets and Bézier strips that used the removed source (here: reference dropped, strips transparent).
    public static Project RemoveSource(Project p, SourceId id)
    {
        var index = IndexOfSource(p, id);
        return p with
        {
            Sources = p.Sources.RemoveAt(index),
            StripSets = Map(p.StripSets, s => s.SourceIds.Contains(id)
                ? s with { SourceIds = s.SourceIds.RemoveAll(x => x == id) }
                : s),
            BezierStrips = Map(p.BezierStrips, b => b.SourceId == id ? b with { SourceId = null } : b),
        };
    }

    public static Project SetSourceFile(Project p, SourceId id, SourceFileRef file)
    {
        ArgumentNullException.ThrowIfNull(file);
        return UpdateSource(p, id, s => s with { File = file });
    }

    public static Project SetSourceTransform(Project p, SourceId id, SourceTransform transform)
    {
        if (!transform.IsValid) throw new ArgumentException("Scale must be positive and all values finite.", nameof(transform));
        return UpdateSource(p, id, s => s with { Transform = transform });
    }

    public static Project MoveSourceBy(Project p, SourceId id, RelPoint delta) =>
        UpdateSource(p, id, s => s with { Transform = Checked(s.Transform with { Offset = new(s.Transform.Offset.X + delta.X, s.Transform.Offset.Y + delta.Y) }) });

    public static Project FillFrame(Project p, SourceId id) => UpdateSource(p, id, s => s with { Transform = Framing.Fill(p.Canvas, s) });

    public static Project FitFrame(Project p, SourceId id) => UpdateSource(p, id, s => s with { Transform = Framing.Fit(p.Canvas, s) });

    // ---- Strip sets ----

    public static bool CanAddStripSet(Project p) => p.StripSets.Count < ProjectLimits.MaxStripSets;

    /// <summary>Adds a set with one project source, if any: the n-th set (counting from 0) gets source n modulo the
    /// source count, so consecutive new sets weave different photos.</summary>
    public static Project AddStripSet(Project p, out StripSetId id)
    {
        if (!CanAddStripSet(p)) throw new InvalidOperationException($"At most {ProjectLimits.MaxStripSets} strip sets.");
        id = new StripSetId(p.Ids.NextStripSet);
        var sources = p.Sources.Count > 0
            ? ValueList.Of(p.Sources[p.StripSets.Count % p.Sources.Count].Id)
            : ValueList<SourceId>.Empty;
        var set = new StripSet(id, StripSet.DefaultWidth, GapSettings.Default, sources)
        {
            Number = FreeSetNumber(p.StripSets.Select(s => s.Number)),
            Geometry = new StraightGeometry(DefaultSetAngle(p.StripSets.Count), RelLength.Zero),
        };
        return p with
        {
            StripSets = p.StripSets.Add(set),
            Ids = p.Ids with { NextStripSet = id.Value + 1 },
        };
    }

    /// <summary>
    /// Makes imported sources visible at once. A project with at least two sources and neither strip sets nor Bézier strips
    /// gets two straight sets (0° with the first source, 90° with the second, default pattern). Otherwise sets
    /// without sources get the <paramref name="imported"/> sources in turn. Returns <paramref name="p"/> when nothing applies.
    /// </summary>
    public static Project WeaveImported(Project p, IReadOnlyList<SourceId> imported)
    {
        ArgumentNullException.ThrowIfNull(imported);
        if (imported.Count == 0) return p;
        foreach (var sid in imported) IndexOfSource(p, sid);
        if (p.StripSets.Count == 0 && p.BezierStrips.Count == 0)
        {
            if (p.Sources.Count < 2) return p;
            var seeded = AddStripSet(p, out _);
            return AddStripSet(seeded, out _);
        }
        var next = p;
        var turn = 0;
        foreach (var set in p.StripSets)
        {
            if (set.SourceIds.Count > 0) continue;
            next = UpdateSet(next, set.Id, s => s with { SourceIds = ValueList.Of(imported[turn % imported.Count]) });
            turn++;
        }
        return next;
    }

    /// <summary>Smallest positive number not in <paramref name="used"/>.</summary>
    public static int FreeSetNumber(IEnumerable<int> used)
    {
        var taken = used.ToHashSet();
        var n = 1;
        while (taken.Contains(n)) n++;
        return n;
    }

    /// <summary>Gives a set a user name; null restores the default name.</summary>
    public static Project RenameStripSet(Project p, StripSetId id, string? name)
    {
        if (!StripSet.IsValidName(name)) throw new ArgumentException("Name must be trimmed, non-empty and not too long.", nameof(name));
        return UpdateSet(p, id, s => s with { Name = name });
    }

    // Default angles of the 1st..4th new set.
    private static readonly double[] DefaultSetAngles = [0, 90, 45, 135];

    /// <summary>Angle a new set gets when <paramref name="index"/> sets (counting from 0) precede it; repeats every four.</summary>
    public static double DefaultSetAngle(int index) =>
        DefaultSetAngles[((index % DefaultSetAngles.Length) + DefaultSetAngles.Length) % DefaultSetAngles.Length];

    /// <summary>False when <paramref name="candidate"/> would exceed <see cref="StripLimits.MaxStripsPerSet"/> on the project canvas.</summary>
    public static bool FitsStripLimit(Project p, StripSet candidate) => StripLimits.Fits(candidate, p.Canvas);

    /// <summary>False when <paramref name="candidate"/> (changed geometry or width) is a sine set whose guide table would
    /// exceed <see cref="GuideTable.MaxAllowedErrorPx"/> on the project canvas; the edits reject it.</summary>
    public static bool FitsTableError(Project p, StripSet candidate) => StripLimits.TableFits(candidate, p.Canvas);

    /// <summary>Removes a set with its pair patterns and overrides.</summary>
    public static Project RemoveStripSet(Project p, StripSetId id)
    {
        var index = IndexOfSet(p, id);
        return p with
        {
            StripSets = p.StripSets.RemoveAt(index),
            PairPatterns = p.PairPatterns.RemoveWhere((pair, _) => pair.Contains(id)),
            Overrides = p.Overrides with { Entries = p.Overrides.Entries.RemoveWhere((pair, _) => pair.Involves(id)) },
        };
    }

    public static Project SetStripSetWidth(Project p, StripSetId id, RelLength width)
    {
        if (!width.IsFinite || width.Value <= 0) throw new ArgumentOutOfRangeException(nameof(width));
        return UpdateSet(p, id, s => WithinLimit(p, s with { Width = width }));
    }

    public static Project SetStripSetGap(Project p, StripSetId id, GapSettings gap)
    {
        ArgumentNullException.ThrowIfNull(gap);
        if (!gap.Width.IsFinite || gap.Width.Value < 0) throw new ArgumentOutOfRangeException(nameof(gap));
        return UpdateSet(p, id, s => WithinLimit(p, s with { Gap = gap }));
    }

    /// <summary>Sets straight, sine or guide geometry. A guide that turns back or any non-finite value is rejected.</summary>
    public static Project SetStripSetGeometry(Project p, StripSetId id, SetGeometry geometry)
    {
        ArgumentNullException.ThrowIfNull(geometry);
        if (!geometry.IsValid) throw new ArgumentException("Invalid geometry (non-finite value, or the guide turns back).", nameof(geometry));
        return UpdateSet(p, id, s => WithinLimit(p, s with { Geometry = geometry }));
    }

    public static Project SetStripSetSources(Project p, StripSetId id, IEnumerable<SourceId> sources)
    {
        var list = ValueList<SourceId>.From(sources);
        foreach (var sid in list) IndexOfSource(p, sid);
        return UpdateSet(p, id, s => s with { SourceIds = list });
    }

    public static Project SetStripSetCastsShadow(Project p, StripSetId id, bool casts) =>
        UpdateSet(p, id, s => s with { CastsShadow = casts });

    // ---- Single Bézier strips ----

    public static bool CanAddBezierStrip(Project p) => p.BezierStrips.Count < ProjectLimits.MaxBezierStrips;

    /// <summary>Adds a strip on top of the existing ones (end of the list); without a path it gets <see cref="BezierPath.DefaultStrip"/>.</summary>
    public static Project AddBezierStrip(Project p, RelLength width, SourceId? source, out BezierStripId id, BezierPath? path = null)
    {
        path ??= BezierPath.DefaultStrip;
        if (!path.IsWellFormed) throw new ArgumentException("Path needs 3n + 1 finite points, n >= 1.", nameof(path));
        if (!CanAddBezierStrip(p)) throw new InvalidOperationException($"At most {ProjectLimits.MaxBezierStrips} Bézier strips.");
        if (!width.IsFinite || width.Value <= 0) throw new ArgumentOutOfRangeException(nameof(width));
        if (source is { } sid) IndexOfSource(p, sid);
        id = new BezierStripId(p.Ids.NextBezierStrip);
        return p with
        {
            BezierStrips = p.BezierStrips.Add(new BezierStrip(id, width, source) { Path = path }),
            Ids = p.Ids with { NextBezierStrip = id.Value + 1 },
        };
    }

    public static Project RemoveBezierStrip(Project p, BezierStripId id)
    {
        var index = IndexOfBezier(p, id);
        var strip = StripRef.OfBezier(id);
        return p with
        {
            BezierStrips = p.BezierStrips.RemoveAt(index),
            Overrides = p.Overrides with { Entries = p.Overrides.Entries.RemoveWhere((pair, _) => pair.Involves(strip)) },
        };
    }

    /// <summary>Moves a strip to <paramref name="newIndex"/> in the stacking list (0 = bottom).</summary>
    public static Project MoveBezierStrip(Project p, BezierStripId id, int newIndex)
    {
        var index = IndexOfBezier(p, id);
        if (newIndex < 0 || newIndex >= p.BezierStrips.Count) throw new ArgumentOutOfRangeException(nameof(newIndex));
        var strip = p.BezierStrips[index];
        return p with { BezierStrips = p.BezierStrips.RemoveAt(index).Insert(newIndex, strip) };
    }

    public static Project SetBezierStripWidth(Project p, BezierStripId id, RelLength width)
    {
        if (!width.IsFinite || width.Value <= 0) throw new ArgumentOutOfRangeException(nameof(width));
        return UpdateBezier(p, id, b => b with { Width = width });
    }

    public static Project SetBezierStripSource(Project p, BezierStripId id, SourceId? source)
    {
        if (source is { } sid) IndexOfSource(p, sid);
        return UpdateBezier(p, id, b => b with { SourceId = source });
    }

    public static Project SetBezierStripCastsShadow(Project p, BezierStripId id, bool casts) =>
        UpdateBezier(p, id, b => b with { CastsShadow = casts });

    /// <summary>Sets the curve of a single strip; it may turn back and cross itself.</summary>
    public static Project SetBezierStripPath(Project p, BezierStripId id, BezierPath path)
    {
        ArgumentNullException.ThrowIfNull(path);
        if (!path.IsWellFormed) throw new ArgumentException("Path needs 3n + 1 finite points, n >= 1.", nameof(path));
        return UpdateBezier(p, id, b => b with { Path = path });
    }

    // ---- Appearance and weave data ----

    public static Project SetBackground(Project p, Background background) =>
        p with { Background = background ?? throw new ArgumentNullException(nameof(background)) };

    public static Project SetShadow(Project p, ShadowSettings shadow)
    {
        ArgumentNullException.ThrowIfNull(shadow);
        if (!shadow.IsValid) throw new ArgumentException("Invalid shadow settings.", nameof(shadow));
        return p with { Shadow = shadow };
    }

    /// <summary>Sets the pattern of a pair of sets; <see cref="StripSetId.BezierStrips"/> stands for the single Bézier strips.</summary>
    public static Project SetPairPattern(Project p, SetPair pair, WeavePattern pattern)
    {
        if (!Enum.IsDefined(pattern)) throw new ArgumentOutOfRangeException(nameof(pattern));
        foreach (var id in new[] { pair.First, pair.Second })
            if (!id.IsBezierStrips) IndexOfSet(p, id);
        return p with { PairPatterns = p.PairPatterns.SetItem(pair, pattern) };
    }

    // ---- Helpers ----

    private static SourceTransform Checked(SourceTransform t) =>
        t.IsValid ? t : throw new ArgumentException("Resulting transform is invalid.");

    private static ValueList<T> Map<T>(ValueList<T> list, Func<T, T> f) where T : class
    {
        var result = list;
        for (var i = 0; i < list.Count; i++)
        {
            var next = f(list[i]);
            if (!ReferenceEquals(next, list[i]))
                result = result.SetItem(i, next);
        }
        return result;
    }

    private static StripSet WithinLimit(Project p, StripSet candidate)
    {
        if (!StripLimits.Fits(candidate, p.Canvas))
            throw new ProjectEditException(ProjectEditError.StripLimit, [candidate.Id],
                $"{candidate.Id} would exceed {StripLimits.MaxStripsPerSet} strips.");
        if (!StripLimits.TableFits(candidate, p.Canvas))
            throw new ProjectEditException(ProjectEditError.TableError, [candidate.Id],
                $"{candidate.Id} would exceed the guide table error of {GuideTable.MaxAllowedErrorPx} px.");
        return candidate;
    }

    private static int IndexOfSource(Project p, SourceId id) =>
        Found(p.Sources.FindIndex(s => s.Id == id), id);

    private static int IndexOfSet(Project p, StripSetId id) =>
        Found(p.StripSets.FindIndex(s => s.Id == id), id);

    private static int IndexOfBezier(Project p, BezierStripId id) =>
        Found(p.BezierStrips.FindIndex(s => s.Id == id), id);

    private static int Found(int index, object id) =>
        index >= 0 ? index : throw new KeyNotFoundException($"Unknown id {id}.");

    private static Project UpdateSource(Project p, SourceId id, Func<Source, Source> f)
    {
        var i = IndexOfSource(p, id);
        return p with { Sources = p.Sources.SetItem(i, f(p.Sources[i])) };
    }

    private static Project UpdateSet(Project p, StripSetId id, Func<StripSet, StripSet> f)
    {
        var i = IndexOfSet(p, id);
        return p with { StripSets = p.StripSets.SetItem(i, f(p.StripSets[i])) };
    }

    private static Project UpdateBezier(Project p, BezierStripId id, Func<BezierStrip, BezierStrip> f)
    {
        var i = IndexOfBezier(p, id);
        return p with { BezierStrips = p.BezierStrips.SetItem(i, f(p.BezierStrips[i])) };
    }
}
