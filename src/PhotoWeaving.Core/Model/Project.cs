using PhotoWeaving.Core.Collections;
using PhotoWeaving.Core.Geometry;

namespace PhotoWeaving.Core.Model;

/// <summary>Count limits of the project model.</summary>
public static class ProjectLimits
{
    public const int MaxSources = 4;
    public const int MaxStripSets = 4;
    public const int MaxBezierStrips = 64;
    public const int MaxStripsPerSet = StripLimits.MaxStripsPerSet;

    /// <summary>Largest stored next id (<see cref="IdAllocator"/>); far below <see cref="int.MaxValue"/>, so increments never overflow.</summary>
    public const int MaxNextId = 1 << 30;

    /// <summary>Largest stored <see cref="OverrideMap.NextSequence"/>; exact as a JSON double and far below <see cref="long.MaxValue"/>.</summary>
    public const long MaxNextSequence = 1L << 52;
}

/// <summary>
/// Immutable project state with value equality. Every change produces a new instance (see <see cref="ProjectEdits"/>),
/// which is what <see cref="History.ProjectHistory"/> stores for undo/redo.
/// Saved and loaded by <see cref="Files.ProjectFile"/>; loading always runs <see cref="Validate"/>, because <c>with</c> bypasses the edits.
/// </summary>
public sealed record Project
{
    public required Canvas Canvas { get; init; }
    public WorkingColorSpace ColorSpace { get; init; } = WorkingColorSpace.Srgb; // Default working space.
    public ValueList<Source> Sources { get; init; } = ValueList<Source>.Empty;
    public ValueList<StripSet> StripSets { get; init; } = ValueList<StripSet>.Empty;
    /// <summary>Single Bézier strips; list order is their mutual stacking order, last on top.</summary>
    public ValueList<BezierStrip> BezierStrips { get; init; } = ValueList<BezierStrip>.Empty;
    public Background Background { get; init; } = Background.Default;
    public ShadowSettings Shadow { get; init; } = ShadowSettings.Default;
    /// <summary>Pattern per pair of sets (including <see cref="StripSetId.BezierStrips"/>); a missing pair means <see cref="WeavePattern.Plain1x1"/>.</summary>
    public ValueMap<SetPair, WeavePattern> PairPatterns { get; init; } = ValueMap<SetPair, WeavePattern>.Empty;
    public OverrideMap Overrides { get; init; } = OverrideMap.Empty;
    public IdAllocator Ids { get; init; } = IdAllocator.Initial;

    public static Project Create(Canvas canvas) => new() { Canvas = canvas };

    /// <summary>New project whose canvas has the pixel size of the base source. Fails if the source exceeds canvas limits.</summary>
    public static (Project? Project, CanvasRequestResult Canvas) TryCreateFromBaseSource(
        int widthPx, int heightPx, SourceFileRef file, double dpi = Canvas.DefaultDpi)
    {
        var request = Canvas.TryCreate(widthPx, heightPx, dpi);
        if (request.Canvas is null)
            return (null, request);
        var project = ProjectEdits.AddSource(Create(request.Canvas), widthPx, heightPx, file, out _);
        return (project, request);
    }

    public Source GetSource(SourceId id) =>
        Sources.FirstOrDefault(s => s.Id == id) ?? throw new KeyNotFoundException($"No source {id}.");

    public StripSet GetStripSet(StripSetId id) =>
        StripSets.FirstOrDefault(s => s.Id == id) ?? throw new KeyNotFoundException($"No strip set {id}.");

    public BezierStrip GetBezierStrip(BezierStripId id) =>
        BezierStrips.FirstOrDefault(s => s.Id == id) ?? throw new KeyNotFoundException($"No Bézier strip {id}.");

    /// <summary>Invariant violations (empty = consistent). Used by tests and, later, by project loading.</summary>
    public IReadOnlyList<string> Validate()
    {
        var errors = new List<string>();
        if (Sources.Count > ProjectLimits.MaxSources) errors.Add($"Too many sources: {Sources.Count}.");
        if (StripSets.Count > ProjectLimits.MaxStripSets) errors.Add($"Too many strip sets: {StripSets.Count}.");
        if (BezierStrips.Count > ProjectLimits.MaxBezierStrips) errors.Add($"Too many Bézier strips: {BezierStrips.Count}.");

        CheckCounter(Ids.NextSource, ProjectLimits.MaxNextId, "nextIds.source");
        CheckCounter(Ids.NextStripSet, ProjectLimits.MaxNextId, "nextIds.stripSet");
        CheckCounter(Ids.NextBezierStrip, ProjectLimits.MaxNextId, "nextIds.bezierStrip");
        CheckCounter(Overrides.NextSequence, ProjectLimits.MaxNextSequence, "overrides.nextSequence");

        var sourceIds = Sources.Select(s => s.Id).ToHashSet();
        if (sourceIds.Count != Sources.Count) errors.Add("Duplicate source ids.");
        foreach (var s in Sources)
        {
            if (s.WidthPx < 1 || s.HeightPx < 1) errors.Add($"{s.Id}: non-positive size.");
            if (!s.Transform.IsValid) errors.Add($"{s.Id}: invalid transform.");
            if (string.IsNullOrEmpty(s.File?.Path)) errors.Add($"{s.Id}: empty file path.");
            else if (s.File.Fingerprint is { IsValid: false }) errors.Add($"{s.Id}: invalid file fingerprint.");
            if (s.Id.Value < 1 || s.Id.Value >= Ids.NextSource) errors.Add($"{s.Id}: id outside allocator range.");
        }

        var setIds = StripSets.Select(s => s.Id).ToHashSet();
        if (setIds.Count != StripSets.Count) errors.Add("Duplicate strip set ids.");
        if (StripSets.Select(s => s.Number).Distinct().Count() != StripSets.Count) errors.Add("Duplicate strip set numbers.");
        foreach (var set in StripSets)
        {
            if (set.Id.IsBezierStrips || set.Id.Value >= Ids.NextStripSet) errors.Add($"{set.Id}: id outside allocator range.");
            if (!set.Width.IsFinite || set.Width.Value <= 0) errors.Add($"{set.Id}: invalid width.");
            if (!set.Gap.Width.IsFinite || set.Gap.Width.Value < 0) errors.Add($"{set.Id}: invalid gap.");
            if (set.SourceIds.Any(id => !sourceIds.Contains(id))) errors.Add($"{set.Id}: unknown source.");
            if (set.Number < 1) errors.Add($"{set.Id}: number below 1.");
            if (!StripSet.IsValidName(set.Name)) errors.Add($"{set.Id}: invalid name.");
            if (set.Geometry is null || !set.Geometry.IsValid) errors.Add($"{set.Id}: invalid geometry.");
            else if (set.Width.IsFinite && set.Width.Value > 0 && set.Gap.Width.IsFinite && set.Gap.Width.Value >= 0
                && !StripLimits.Fits(set, Canvas))
                errors.Add($"{set.Id}: more than {StripLimits.MaxStripsPerSet} strips.");
            else if (!StripLimits.TableFits(set, Canvas))
                errors.Add($"{set.Id}: guide table error above {GuideTable.MaxAllowedErrorPx} px.");
        }

        var bezierIds = BezierStrips.Select(b => b.Id).ToHashSet();
        if (bezierIds.Count != BezierStrips.Count) errors.Add("Duplicate Bézier strip ids.");
        foreach (var b in BezierStrips)
        {
            if (b.Id.Value < 1 || b.Id.Value >= Ids.NextBezierStrip) errors.Add($"{b.Id}: id outside allocator range.");
            if (!b.Width.IsFinite || b.Width.Value <= 0) errors.Add($"{b.Id}: invalid width.");
            if (b.SourceId is { } sid && !sourceIds.Contains(sid)) errors.Add($"{b.Id}: unknown source.");
            if (b.Path is null || !b.Path.IsWellFormed) errors.Add($"{b.Id}: invalid path.");
        }

        bool SetExists(StripSetId id) => id.IsBezierStrips || setIds.Contains(id);
        foreach (var pair in PairPatterns.Keys)
            if (!SetExists(pair.First) || !SetExists(pair.Second)) errors.Add($"Pattern for unknown pair {pair}.");
        foreach (var (pair, ov) in Overrides.Entries)
        {
            if (!SetExists(pair.First.Set) || !SetExists(pair.Second.Set)) errors.Add($"Override for unknown set {pair}.");
            if (pair.First.Set == pair.Second.Set) errors.Add($"Override {pair}: both strips in one set.");
            foreach (var strip in new[] { pair.First, pair.Second })
                if (strip.Set.IsBezierStrips && !bezierIds.Contains(new BezierStripId(strip.Number)))
                    errors.Add($"Override {pair}: unknown Bézier strip.");
            if (!pair.Involves(ov.Top)) errors.Add($"Override {pair}: top strip not in pair.");
            if (ov.Sequence < 1 || ov.Sequence >= Overrides.NextSequence) errors.Add($"Override {pair}: sequence outside range.");
        }

        if (!Shadow.IsValid) errors.Add("Invalid shadow settings.");
        return errors;

        // Counters start at 1 (id 0 and sequence 0 are never allocated) and keep a margin before overflow.
        void CheckCounter(long next, long max, string name)
        {
            if (next < 1 || next > max) errors.Add($"Counter {name} = {next} outside 1..{max}.");
        }
    }
}
