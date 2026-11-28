using PhotoWeaving.Core.Collections;
using PhotoWeaving.Core.Geometry;
using PhotoWeaving.Core.Model;

namespace PhotoWeaving.Core.Weave;

/// <summary>Rectangle of texels in the order map.</summary>
public readonly record struct TexelRect(int X, int Y, int Width, int Height)
{
    public bool Contains(int x, int y) => x >= X && x < X + Width && y >= Y && y < Y + Height;
}

/// <summary>
/// One texel of the order map: whether the strip on the tile's x axis lies on top, whether a manual override decided
/// it, and the override's rank (larger = newer; 0 without an override). Packed into 24 bits: bit 23 = x on top,
/// bit 22 = override flag, bits 0–21 = rank; stored as R, G, B = bits 16–23, 8–15, 0–7.
/// </summary>
public readonly record struct OrderTexel(bool XOnTop, bool IsOverride, int Rank)
{
    public const int RankBits = 22;
    public const int MaxRank = (1 << RankBits) - 1;

    public int Pack() => Rank is < 0 or > MaxRank
        ? throw new InvalidOperationException($"Rank {Rank} does not fit in {RankBits} bits.")
        : (XOnTop ? 1 << 23 : 0) | (IsOverride ? 1 << 22 : 0) | Rank;

    public static OrderTexel Unpack(int v) => new((v & (1 << 23)) != 0, (v & (1 << 22)) != 0, v & MaxRank);
}

/// <summary>Guard row of a tile: which strip number outside the window [Min, Min + 511] the row stands for.</summary>
public enum GuardLine
{
    /// <summary>x strip number Min − 1; column e = y strip of the extended window (set tile) or Bézier list index.</summary>
    XBefore,
    /// <summary>x strip number Min + 512; columns as <see cref="XBefore"/>.</summary>
    XAfter,
    /// <summary>y strip number Min − 1 (set-pair tiles only); column e = x strip of the extended window.</summary>
    YBefore,
    /// <summary>y strip number Min + 512 (set-pair tiles only); columns as <see cref="YBefore"/>.</summary>
    YAfter,
}

/// <summary>
/// CPU bake of the over/under order map: pair patterns and manual overrides of the project in one RGB8
/// buffer, row-major, 3 bytes per texel, sampled by the shader without filtering or colour management.
/// <para>
/// Layout (2048 × 1120): six 512 × 512 tiles for the pairs of regular sets by list position (0,1), (0,2), (0,3), (1,2),
/// (1,3), (2,3), four per row from the top left; below them four 512 × 64 tiles "set k × single Bézier strips". In a
/// set-pair tile (a, b) with a &lt; b, x = strip of set a and y = strip of set b; in a Bézier tile x = strip of set k and
/// y = list index of the Bézier strip. A strip number n of the window [Min, Min + 511] sits at <see cref="TexelOf"/>(n)
/// = n mod 512: a set has at most 512 strips on the canvas (<see cref="StripSetLayout.NumberRange"/>).
/// </para>
/// <para>
/// Guard band (rows <see cref="GuardBandTop"/> .. <see cref="Height"/> − 1): n mod 512 aliases Min − 1 with Min + 511
/// and Min + 512 with Min, so the neighbours just outside the window (whose shadow can fall on the canvas) get their own
/// texels. One row per <see cref="GuardLine"/>: four per set-pair tile (rows 4t .. 4t + 3 of the band, 514 texels;
/// column e stands for the other strip number Min − 1 + e of the extended window [Min − 1, Min + 512]), then two per
/// Bézier tile (rows 24 + 2k, 24 + 2k + 1, column = Bézier list index). The shader reads the guard row when a strip
/// number equals Min − 1 or Min + 512 and the main tile otherwise; a pair with both numbers outside the window sits in
/// both guard rows with the same value.
/// </para>
/// <para>
/// Rank = override sequence while the project's sequences fit in 22 bits, so a changed override rewrites only its own
/// texels. Beyond that the ranks are dense (1..N in sequence order) and every override change rebakes the whole map.
/// </para>
/// </summary>
public sealed class OrderMap
{
    public const int SetTileSize = StripLimits.MaxStripsPerSet;
    public const int BezierTileHeight = ProjectLimits.MaxBezierStrips;
    public const int SetPairTileCount = ProjectLimits.MaxStripSets * (ProjectLimits.MaxStripSets - 1) / 2;
    public const int BezierTileCount = ProjectLimits.MaxStripSets;
    public const int TilesPerRow = 4;
    public const int Width = TilesPerRow * SetTileSize;
    public const int SetGuardLines = 4;
    public const int BezierGuardLines = 2;
    /// <summary>Texels of a set-pair guard row: the extended window [Min − 1, Min + 512].</summary>
    public const int GuardLineLength = SetTileSize + 2;
    public const int GuardBandTop = (SetPairTileCount + TilesPerRow - 1) / TilesPerRow * SetTileSize + BezierTileHeight;
    public const int GuardBandHeight = SetPairTileCount * SetGuardLines + BezierTileCount * BezierGuardLines;
    public const int Height = GuardBandTop + GuardBandHeight;
    public const int BytesPerTexel = 3;
    private const int TileCount = SetPairTileCount + BezierTileCount;
    private const int RegionCount = TileCount + GuardBandHeight;

    private static readonly TexelRect Whole = new(0, 0, Width, Height);

    private readonly byte[] _rgb = new byte[Width * Height * BytesPerTexel];
    private Layout _layout;
    private OverrideMap _overrides;

    /// <summary>Texels, row-major, R G B per texel.</summary>
    public ReadOnlySpan<byte> Rgb => _rgb;

    /// <summary>True when override ranks are dense instead of equal to the sequence numbers.</summary>
    public bool DenseRanks => _layout.Dense;

    private OrderMap(Project p)
    {
        _layout = Layout.Of(p);
        _overrides = p.Overrides;
        BakeAll(p);
    }

    public static OrderMap Bake(Project p) => new(p ?? throw new ArgumentNullException(nameof(p)));

    /// <summary>Texel column (set-pair tiles: also row) of strip number <paramref name="number"/>: n mod 512.</summary>
    public static int TexelOf(int number) => ((number % SetTileSize) + SetTileSize) % SetTileSize;

    /// <summary>Tile of the regular sets at list positions <paramref name="a"/> &lt; <paramref name="b"/>.</summary>
    public static TexelRect SetPairTile(int a, int b) => RegionRect(CheckPair(a, b));

    /// <summary>Tile "set at list position <paramref name="setPosition"/> × single Bézier strips".</summary>
    public static TexelRect BezierTile(int setPosition) => RegionRect(SetPairTileCount + CheckSet(setPosition));

    /// <summary>Guard row <paramref name="line"/> of the set-pair tile (a, b).</summary>
    public static TexelRect SetPairGuard(int a, int b, GuardLine line) =>
        RegionRect(TileCount + SetGuardLines * CheckPair(a, b) + (int)line);

    /// <summary>Guard row <paramref name="line"/> (<see cref="GuardLine.XBefore"/> or <see cref="GuardLine.XAfter"/>) of a Bézier tile.</summary>
    public static TexelRect BezierGuard(int setPosition, GuardLine line)
    {
        if (line is not (GuardLine.XBefore or GuardLine.XAfter)) throw new ArgumentOutOfRangeException(nameof(line));
        return RegionRect(TileCount + SetGuardLines * SetPairTileCount + BezierGuardLines * CheckSet(setPosition) + (int)line);
    }

    private static int CheckPair(int a, int b) =>
        a < 0 || b <= a || b >= ProjectLimits.MaxStripSets ? throw new ArgumentOutOfRangeException(nameof(b)) : PairIndex(a, b);

    private static int CheckSet(int s) =>
        s < 0 || s >= ProjectLimits.MaxStripSets ? throw new ArgumentOutOfRangeException(nameof(s)) : s;

    public OrderTexel Read(int x, int y)
    {
        if (!Whole.Contains(x, y)) throw new ArgumentOutOfRangeException(nameof(x));
        var i = (y * Width + x) * BytesPerTexel;
        return OrderTexel.Unpack(_rgb[i] << 16 | _rgb[i + 1] << 8 | _rgb[i + 2]);
    }

    /// <summary>
    /// Map texel of a strip pair, or null when the pair has no texel: a strip outside the extended window
    /// [Min − 1, Min + 512], an unknown strip or two Bézier strips. <c>X</c> is the pair member on the tile's x axis.
    /// A pair with both numbers outside the window has a second texel (<see cref="TexelsFor"/>) of equal value.
    /// </summary>
    public (int X, int Y, StripRef XStrip)? TexelFor(StripPair pair) => TexelsFor(pair) is [var t, ..] ? t : null;

    /// <summary>All texels of a strip pair (0, 1 or 2).</summary>
    public IReadOnlyList<(int X, int Y, StripRef XStrip)> TexelsFor(StripPair pair) =>
        _layout.Locate(pair).Select(l => (RegionRect(l.Region).X + l.U, RegionRect(l.Region).Y + l.V, l.XStrip)).ToArray();

    /// <summary>
    /// Brings the map to <paramref name="p"/> and returns the changed rectangles for the texture upload: the texels of
    /// each changed override, whole tiles with their guard rows whose sets, strip windows, pattern or Bézier list
    /// changed, the whole map otherwise.
    /// </summary>
    public IReadOnlyList<TexelRect> Update(Project p)
    {
        ArgumentNullException.ThrowIfNull(p);
        var layout = Layout.Of(p);
        var old = _layout;
        var oldOverrides = _overrides;
        var overridesChanged = !oldOverrides.Entries.Equals(p.Overrides.Entries);
        _layout = layout;
        _overrides = p.Overrides;

        if (layout.Dense || old.Dense)
        {
            if (!overridesChanged && layout.SameTiles(old)) return [];
            BakeAll(p);
            return [Whole];
        }

        var dirty = new List<TexelRect>();
        var rebaked = new bool[TileCount];
        for (var t = 0; t < TileCount; t++)
        {
            if (Equals(layout.Tiles[t], old.Tiles[t])) continue;
            rebaked[t] = true;
            BakeTile(p, t);
            dirty.AddRange(RegionsOf(t).Select(RegionRect));
        }
        if (!overridesChanged) return dirty;

        var boxes = new (int X0, int Y0, int X1, int Y1)?[RegionCount];
        foreach (var pair in ChangedPairs(oldOverrides.Entries, p.Overrides.Entries))
            foreach (var loc in layout.Locate(pair))
            {
                var t = TileOf(loc.Region);
                if (rebaked[t]) continue;
                p.Overrides.Entries.TryGetValue(pair, out var ov);
                WriteTexel(loc.Region, loc.U, loc.V, ov is null
                    ? PatternTexel(layout.Tiles[t]!.Pattern, loc.XStrip, pair)
                    : OverrideTexel(ov, loc.XStrip, layout.RankOf(ov)));
                var b = boxes[loc.Region];
                boxes[loc.Region] = b is { } r
                    ? (Math.Min(r.X0, loc.U), Math.Min(r.Y0, loc.V), Math.Max(r.X1, loc.U), Math.Max(r.Y1, loc.V))
                    : (loc.U, loc.V, loc.U, loc.V);
            }
        for (var g = 0; g < RegionCount; g++)
            if (boxes[g] is { } r)
            {
                var rect = RegionRect(g);
                dirty.Add(new TexelRect(rect.X + r.X0, rect.Y + r.Y0, r.X1 - r.X0 + 1, r.Y1 - r.Y0 + 1));
            }
        return dirty;
    }

    private static IEnumerable<StripPair> ChangedPairs(ValueMap<StripPair, CrossingOverride> before, ValueMap<StripPair, CrossingOverride> after)
    {
        foreach (var (pair, ov) in after)
            if (!before.TryGetValue(pair, out var old) || old != ov) yield return pair;
        foreach (var pair in before.Keys)
            if (!after.ContainsKey(pair)) yield return pair;
    }

    private void BakeAll(Project p)
    {
        for (var t = 0; t < TileCount; t++) BakeTile(p, t);
    }

    /// <summary>Pattern of the whole tile and its guard rows, then the overrides that fall into them.</summary>
    private void BakeTile(Project p, int t)
    {
        var tile = _layout.Tiles[t];
        foreach (var g in RegionsOf(t))
        {
            var rect = RegionRect(g);
            for (var v = 0; v < rect.Height; v++)
            {
                var row = ((rect.Y + v) * Width + rect.X) * BytesPerTexel;
                for (var u = 0; u < rect.Width; u++)
                {
                    if (tile is not null && StripsAt(tile, g, u, v) is { } s)
                        Store(row + u * BytesPerTexel, PatternTexel(tile.Pattern, s.X, new StripPair(s.X, s.Y)));
                    else
                        _rgb.AsSpan(row + u * BytesPerTexel, BytesPerTexel).Clear();
                }
            }
        }
        if (tile is null) return;
        foreach (var (pair, ov) in p.Overrides.Entries)
            foreach (var loc in _layout.Locate(pair))
                if (TileOf(loc.Region) == t)
                    WriteTexel(loc.Region, loc.U, loc.V, OverrideTexel(ov, loc.XStrip, _layout.RankOf(ov)));
    }

    /// <summary>Strips that texel (u, v) of region <paramref name="g"/> stands for; null for an unused Bézier row.</summary>
    private static (StripRef X, StripRef Y)? StripsAt(Tile tile, int g, int u, int v)
    {
        if (g < TileCount)
        {
            var x = new StripRef(tile.XSet, tile.XRange.Strip(u));
            if (tile.Beziers is not { } ids) return (x, new StripRef(tile.YSet, tile.YRange.Strip(v)));
            return v < ids.Count ? (x, StripRef.OfBezier(ids[v])) : null;
        }
        var line = LineOf(g);
        if (tile.Beziers is { } list)
            return u < list.Count ? (new StripRef(tile.XSet, tile.XRange.Outside(line)), StripRef.OfBezier(list[u])) : null;
        return line is GuardLine.XBefore or GuardLine.XAfter
            ? (new StripRef(tile.XSet, tile.XRange.Outside(line)), new StripRef(tile.YSet, tile.YRange.Extended(u)))
            : (new StripRef(tile.XSet, tile.XRange.Extended(u)), new StripRef(tile.YSet, tile.YRange.Outside(line)));
    }

    private static OrderTexel PatternTexel(WeavePattern pattern, StripRef x, StripPair pair) =>
        new(WeavePatterns.FirstOnTop(pattern, pair.First.Number, pair.Second.Number) == (pair.First == x), false, 0);

    private static OrderTexel OverrideTexel(CrossingOverride ov, StripRef x, long rank) =>
        new(ov.Top == x, true, checked((int)rank));

    private void WriteTexel(int g, int u, int v, OrderTexel texel)
    {
        var rect = RegionRect(g);
        Store(((rect.Y + v) * Width + rect.X + u) * BytesPerTexel, texel);
    }

    private void Store(int i, OrderTexel texel)
    {
        var v = texel.Pack();
        _rgb[i] = (byte)(v >> 16);
        _rgb[i + 1] = (byte)(v >> 8);
        _rgb[i + 2] = (byte)v;
    }

    private static int PairIndex(int a, int b)
    {
        var index = 0;
        for (var i = 0; i < a; i++) index += ProjectLimits.MaxStripSets - 1 - i;
        return index + b - a - 1;
    }

    /// <summary>Regions: tiles 0 .. TileCount − 1, then one per guard row (band row g − TileCount).</summary>
    private static TexelRect RegionRect(int g)
    {
        if (g < SetPairTileCount)
            return new TexelRect(g % TilesPerRow * SetTileSize, g / TilesPerRow * SetTileSize, SetTileSize, SetTileSize);
        if (g < TileCount)
            return new TexelRect((g - SetPairTileCount) * SetTileSize, GuardBandTop - BezierTileHeight, SetTileSize, BezierTileHeight);
        var row = g - TileCount;
        return new TexelRect(0, GuardBandTop + row, row < SetPairTileCount * SetGuardLines ? GuardLineLength : BezierTileHeight, 1);
    }

    private static int TileOf(int g)
    {
        if (g < TileCount) return g;
        var row = g - TileCount;
        return row < SetPairTileCount * SetGuardLines
            ? row / SetGuardLines
            : SetPairTileCount + (row - SetPairTileCount * SetGuardLines) / BezierGuardLines;
    }

    private static GuardLine LineOf(int g)
    {
        var row = g - TileCount;
        return (GuardLine)(row < SetPairTileCount * SetGuardLines
            ? row % SetGuardLines
            : (row - SetPairTileCount * SetGuardLines) % BezierGuardLines);
    }

    private static IEnumerable<int> RegionsOf(int t)
    {
        yield return t;
        if (t < SetPairTileCount)
            for (var l = 0; l < SetGuardLines; l++) yield return TileCount + SetGuardLines * t + l;
        else
            for (var l = 0; l < BezierGuardLines; l++)
                yield return TileCount + SetGuardLines * SetPairTileCount + BezierGuardLines * (t - SetPairTileCount) + l;
    }

    private readonly record struct Loc(int Region, int U, int V, StripRef XStrip);

    /// <summary>Strip window of a set on the canvas: texel k holds strip number Min + ((k − Min) mod 512).</summary>
    private readonly record struct Window(int Min)
    {
        public int Strip(int texel) => Min + TexelOf(texel - Min);
        public bool Contains(int number) => number - (long)Min is >= 0 and < SetTileSize;

        /// <summary>Strip number of column e of a guard row: Min − 1 + e.</summary>
        public int Extended(int e) => Min - 1 + e;

        /// <summary>Column of <paramref name="number"/> in a guard row, or −1 outside [Min − 1, Min + 512].</summary>
        public int ExtendedIndex(int number) => number - (Min - 1L) is var e and >= 0 and < GuardLineLength ? (int)e : -1;

        /// <summary>Strip number of a guard row: Min − 1 (Before) or Min + 512 (After).</summary>
        public int Outside(GuardLine line) => line is GuardLine.XBefore or GuardLine.YBefore ? Min - 1 : Min + SetTileSize;

        /// <summary>Guard side of a number outside the window: 0 = Min − 1, 1 = Min + 512, −1 otherwise.</summary>
        public int Side(int number) => number == Min - 1L ? 0 : number == Min + (long)SetTileSize ? 1 : -1;
    }

    /// <summary>What a tile depends on; an equal signature means equal pattern texels.</summary>
    private sealed record Tile(StripSetId XSet, Window XRange, StripSetId YSet, Window YRange, WeavePattern Pattern,
        ValueList<BezierStripId>? Beziers);

    private sealed class Layout
    {
        public required Tile?[] Tiles { get; init; }
        public required Dictionary<StripSetId, (int Position, Window Window)> Sets { get; init; }
        public required Dictionary<int, int> BezierIndex { get; init; }
        public required bool Dense { get; init; }
        public required Dictionary<long, int>? DenseRanks { get; init; }

        public bool SameTiles(Layout other) => Tiles.SequenceEqual(other.Tiles);

        public long RankOf(CrossingOverride ov) => DenseRanks is { } d ? d[ov.Sequence] : ov.Sequence;

        public static Layout Of(Project p)
        {
            var frame = PixelFrame.Of(p.Canvas);
            var sets = new Dictionary<StripSetId, (int, Window)>();
            for (var i = 0; i < p.StripSets.Count; i++)
            {
                var range = StripSetLayout.Create(p.StripSets[i], frame).NumberRange;
                if (range.Count > SetTileSize)
                    throw new InvalidOperationException($"{p.StripSets[i].Id}: {range.Count} strips exceed the order map ({SetTileSize}).");
                sets[p.StripSets[i].Id] = (i, new Window(range.Min));
            }
            var bezierIds = ValueList<BezierStripId>.From(p.BezierStrips.Select(b => b.Id));
            var bezierIndex = new Dictionary<int, int>();
            for (var k = 0; k < bezierIds.Count; k++) bezierIndex[bezierIds[k].Value] = k;

            var tiles = new Tile?[TileCount];
            var n = p.StripSets.Count;
            for (var a = 0; a < n; a++)
            {
                var (sa, wa) = (p.StripSets[a].Id, sets[p.StripSets[a].Id].Item2);
                for (var b = a + 1; b < n; b++)
                {
                    var (sb, wb) = (p.StripSets[b].Id, sets[p.StripSets[b].Id].Item2);
                    tiles[PairIndex(a, b)] = new Tile(sa, wa, sb, wb, WeavePatterns.PatternOf(p, new SetPair(sa, sb)), null);
                }
                if (bezierIds.Count > 0)
                    tiles[SetPairTileCount + a] = new Tile(sa, wa, StripSetId.BezierStrips, default,
                        WeavePatterns.PatternOf(p, new SetPair(sa, StripSetId.BezierStrips)), bezierIds);
            }

            var layout = new Layout
            {
                Tiles = tiles, Sets = sets, BezierIndex = bezierIndex,
                Dense = p.Overrides.NextSequence - 1 > OrderTexel.MaxRank, DenseRanks = null,
            };
            if (!layout.Dense) return layout;
            var ranks = new Dictionary<long, int>();
            foreach (var ov in p.Overrides.Entries.Where(e => layout.Locate(e.Key).Length > 0).Select(e => e.Value).OrderBy(o => o.Sequence))
                ranks[ov.Sequence] = ranks.Count + 1;
            return new Layout { Tiles = tiles, Sets = sets, BezierIndex = bezierIndex, Dense = true, DenseRanks = ranks };
        }

        /// <summary>Region and texel (u, v) of a pair: one in a tile, one or two in guard rows, none outside the map.</summary>
        public Loc[] Locate(StripPair pair)
        {
            var (a, b) = (pair.First, pair.Second);
            if (a.Set.IsBezierStrips == b.Set.IsBezierStrips)
            {
                if (a.Set.IsBezierStrips || a.Set == b.Set) return [];
                if (!Sets.TryGetValue(a.Set, out var sa) || !Sets.TryGetValue(b.Set, out var sb)) return [];
                if (sa.Position > sb.Position) (a, b, sa, sb) = (b, a, sb, sa);
                var (ea, eb) = (sa.Window.ExtendedIndex(a.Number), sb.Window.ExtendedIndex(b.Number));
                if (ea < 0 || eb < 0) return [];
                var t = PairIndex(sa.Position, sb.Position);
                var (sideA, sideB) = (sa.Window.Side(a.Number), sb.Window.Side(b.Number));
                if (sideA < 0 && sideB < 0) return [new Loc(t, TexelOf(a.Number), TexelOf(b.Number), a)];
                var guard = TileCount + SetGuardLines * t;
                var locs = new List<Loc>(2);
                if (sideA >= 0) locs.Add(new Loc(guard + (int)GuardLine.XBefore + sideA, eb, 0, a));
                if (sideB >= 0) locs.Add(new Loc(guard + (int)GuardLine.YBefore + sideB, ea, 0, a));
                return locs.ToArray();
            }
            var (set, bez) = a.Set.IsBezierStrips ? (b, a) : (a, b);
            if (!Sets.TryGetValue(set.Set, out var s) || !BezierIndex.TryGetValue(bez.Number, out var k)) return [];
            if (s.Window.Contains(set.Number)) return [new Loc(SetPairTileCount + s.Position, TexelOf(set.Number), k, set)];
            var side = s.Window.Side(set.Number);
            if (side < 0) return [];
            return [new Loc(TileCount + SetGuardLines * SetPairTileCount + BezierGuardLines * s.Position + side, k, 0, set)];
        }
    }
}
