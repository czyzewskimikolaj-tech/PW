using PhotoWeaving.Core.Model;

namespace PhotoWeaving.Core.Geometry;

/// <summary>
/// Per-row parameters of <see cref="GuideTable"/> (small per-set constants, passed to the shader).
/// Node i sits at along position <see cref="AlongStartPx"/> + i · <see cref="NodeSpacingPx"/> from the frame centre.
/// Decoded position = <see cref="PositionBasePx"/> + q · <see cref="PositionStepPx"/>; decoded slope = (q − 2²³) / 2¹⁴.
/// <see cref="MaxInterpolationErrorPx"/> is the largest perpendicular error |g − g_table| / √(1 + g′²) found by sampling
/// every interval, densely around breakpoints.
/// </summary>
public sealed record GuideTableRow(
    StripSetId SetId,
    SetAxes Axes,
    double AlongStartPx,
    double NodeSpacingPx,
    double PositionBasePx,
    double PositionStepPx,
    double PitchPx,
    double HalfWidthPx,
    double MaxQuantizationErrorPx,
    double MaxInterpolationErrorPx);

/// <summary>
/// Guide table: the centreline position and slope of each strip set at evenly spaced nodes along the set,
/// plus a variable-length list of breakpoints, as 24-bit fixed-point numbers in RGB texels (A = 255, so premultiplication
/// leaves RGB intact; R = high byte). A set owns <see cref="RowsPerSet"/> texture rows of <see cref="TexelsPerRow"/> texels,
/// read as one run of <see cref="TexelsPerSet"/> texels: texel L of set r is at (L mod <see cref="TexelsPerRow"/>,
/// <see cref="RowsPerSet"/> · r + L / <see cref="TexelsPerRow"/>).
/// <para>
/// Node i (texels 3i .. 3i + 2): position, slope, and the index of the first breakpoint of interval [node i, node i + 1]
/// (node N − 1 holds the total, so interval i owns breakpoints [first(i), first(i + 1))). Breakpoint j (texels
/// <see cref="BreakBase"/> + 4j ..): code κ (the breakpoint lies at fraction κ / 2²⁴ of its interval; strictly increasing
/// within an interval), position, slope left and right of it. A guide's g′ jumps at segment joints (corners), which a
/// cubic between nodes cannot follow; an interval with breakpoints is interpolated piecewise by cubic Hermite pieces
/// between the node and breakpoint values, so any number of short segments per interval stays exact at the corners.
/// More than <see cref="MaxBreaks"/> breakpoints in the frame: the ones with the smallest slope jumps are dropped and
/// <see cref="GuideTableRow.MaxInterpolationErrorPx"/> shows the effect (the model then rejects the set, <see cref="StripLimits.TableFits"/>).
/// </para>
/// This is only the CPU buffer; the texture is created in Render. <see cref="Evaluate"/> is the reference decoder that the shader mirrors.
/// </summary>
public sealed class GuideTable
{
    public const int NodesPerRow = 2048;
    public const int TexelsPerNode = 3;
    public const int TexelsPerBreak = 4;
    public const int TexelsPerRow = 12288;
    public const int RowsPerSet = 2;
    public const int TexelsPerSet = TexelsPerRow * RowsPerSet;
    public const int BreakBase = TexelsPerNode * NodesPerRow;
    public const int MaxBreaks = (TexelsPerSet - BreakBase) / TexelsPerBreak;
    /// <summary>Iterations of the shader's binary search over the breakpoints of one interval: 2^13 ≥ <see cref="MaxBreaks"/> + 1.</summary>
    public const int BreakSearchSteps = 13;
    public const int BytesPerTexel = 4;
    public const int BytesPerRow = TexelsPerRow * BytesPerTexel;
    public const int BytesPerSet = TexelsPerSet * BytesPerTexel;

    public const int FixedBits = 24;
    public const int FixedMax = (1 << FixedBits) - 1;
    public const int SlopeZero = 1 << 23;
    public const int SlopeFractionBits = 14;
    public const int BreakFractionBits = 24;
    public static readonly double SlopeUnit = 1.0 / (1 << SlopeFractionBits);
    public static readonly double MaxEncodableSlope = (FixedMax - SlopeZero) * SlopeUnit;

    /// <summary>Smallest position step (2⁻¹⁶ px); larger ranges use the smallest power of two that fits 24 bits.</summary>
    public const int MinPositionStepExponent = -16;

    public PixelFrame Frame { get; }
    public IReadOnlyList<GuideTableRow> Rows { get; }

    /// <summary>RGBA8 texels, <see cref="Rows"/>.Count × <see cref="RowsPerSet"/> texture rows of <see cref="TexelsPerRow"/>.</summary>
    public byte[] Pixels { get; }

    private GuideTable(PixelFrame frame, IReadOnlyList<GuideTableRow> rows, byte[] pixels)
    {
        Frame = frame;
        Rows = rows;
        Pixels = pixels;
    }

    /// <summary>Largest allowed table error (position, perpendicular) on the canvas.</summary>
    public const double MaxAllowedErrorPx = 0.1;

    /// <summary>
    /// <see cref="GuideTableRow.MaxInterpolationErrorPx"/> of the row <paramref name="set"/> would get on <paramref name="frame"/>.
    /// Guide geometry scales with the frame, so the canvas frame is the worst case of its proxies.
    /// </summary>
    public static double ErrorPx(StripSet set, PixelFrame frame) =>
        BuildRow(StripSetLayout.Create(set, frame), new byte[BytesPerSet]).MaxInterpolationErrorPx;

    /// <summary>Builds one row per set, in the order given (project order).</summary>
    public static GuideTable Build(IReadOnlyList<StripSet> sets, PixelFrame frame)
    {
        var pixels = new byte[sets.Count * BytesPerSet];
        var rows = new GuideTableRow[sets.Count];
        for (var r = 0; r < sets.Count; r++)
            rows[r] = BuildRow(StripSetLayout.Create(sets[r], frame), pixels.AsSpan(r * BytesPerSet, BytesPerSet));
        return new GuideTable(frame, rows, pixels);
    }

    private static GuideTableRow BuildRow(StripSetLayout layout, Span<byte> row)
    {
        var line = layout.Centreline;
        var start = layout.AlongMin;
        var h = (layout.AlongMax - layout.AlongMin) / (NodesPerRow - 1);
        var pos = new double[NodesPerRow];
        var slope = new double[NodesPerRow];
        for (var i = 0; i < NodesPerRow; i++)
            (pos[i], slope[i]) = line.Evaluate(start + i * h);

        var candidates = new List<(int Interval, Break B)>();
        foreach (var b in line.Breakpoints)
        {
            if (!(b >= layout.AlongMin && b <= layout.AlongMax)) continue;
            var x = (b - start) / h;
            var i = (int)Math.Clamp(Math.Floor(x), 0, NodesPerRow - 2);
            var code = (int)Math.Round((x - i) * (1 << BreakFractionBits));
            var (left, right) = line.SlopesAt(b);
            if (code <= 0 || code >= 1 << BreakFractionBits)
            {
                // Breakpoint on node j (within 2⁻²⁵ of the spacing): node j takes the right slope, and the interval ending
                // at node j keeps the left slope through a breakpoint at its far end.
                var j = code <= 0 ? i : i + 1;
                slope[j] = right;
                if (j == 0) continue;
                (i, code) = (j - 1, FixedMax);
            }
            candidates.Add((i, new Break(code, line.Evaluate(b).Position, left, right)));
        }
        var breaks = SortedBreaks(candidates);

        var positions = pos.Concat(breaks.Select(k => k.B.Position));
        var (posBase, step) = PositionScale(positions.Min(), positions.Max());
        int Quantize(double p) => (int)Math.Clamp(Math.Round((p - posBase) / step), 0, FixedMax);
        var quantErr = 0.0;
        var next = 0;
        for (var i = 0; i < NodesPerRow; i++)
        {
            while (next < breaks.Count && breaks[next].Interval < i) next++;
            var q = Quantize(pos[i]);
            quantErr = Math.Max(quantErr, Math.Abs(posBase + q * step - pos[i]));
            Write(row, TexelsPerNode * i, q);
            Write(row, TexelsPerNode * i + 1, EncodeSlope(slope[i]));
            Write(row, TexelsPerNode * i + 2, i == NodesPerRow - 1 ? breaks.Count : next);
        }
        for (var j = 0; j < breaks.Count; j++)
        {
            var k = breaks[j].B;
            var o = BreakBase + TexelsPerBreak * j;
            Write(row, o, k.Code);
            Write(row, o + 1, Quantize(k.Position));
            Write(row, o + 2, EncodeSlope(k.Left));
            Write(row, o + 3, EncodeSlope(k.Right));
            quantErr = Math.Max(quantErr, Math.Abs(posBase + Quantize(k.Position) * step - k.Position));
        }
        for (var t = BreakBase + TexelsPerBreak * breaks.Count; t < TexelsPerSet; t++) Write(row, t, 0);

        var provisional = new GuideTableRow(layout.SetId, layout.Axes, start, h, posBase, step,
            layout.PitchPx, layout.HalfWidthPx, quantErr, 0);
        // Probes: three per node interval, a fan around every breakpoint, and three inside every piece between breakpoints.
        var pieceProbes = new List<double>();
        foreach (var b in line.Breakpoints) pieceProbes.Add(b);
        pieceProbes.Sort();
        var probes = Enumerable.Range(0, NodesPerRow - 1).SelectMany(i => new[] { 0.25, 0.5, 0.75 }.Select(t => start + (i + t) * h))
            .Concat(line.Breakpoints.SelectMany(b => Enumerable.Range(-8, 17).Select(k => b + k * h / 8)))
            .Concat(Enumerable.Range(0, Math.Max(0, pieceProbes.Count - 1))
                .Where(j => pieceProbes[j + 1] - pieceProbes[j] < h)
                .SelectMany(j => new[] { 0.25, 0.5, 0.75 }.Select(t => pieceProbes[j] + t * (pieceProbes[j + 1] - pieceProbes[j]))))
            .Where(v => v >= layout.AlongMin && v <= layout.AlongMax);
        var interpErr = 0.0;
        foreach (var v in probes)
        {
            var (g, m) = line.Evaluate(v);
            interpErr = Math.Max(interpErr, Math.Abs(Decode(provisional, row, v).Position - g) / Math.Sqrt(1 + m * m));
        }
        return provisional with { MaxInterpolationErrorPx = interpErr };
    }

    /// <summary>
    /// Breakpoints by interval and code; equal codes in one interval merge (left slope of the first, right slope of the
    /// last). Beyond <see cref="MaxBreaks"/> the smallest slope jumps are dropped.
    /// </summary>
    private static List<(int Interval, Break B)> SortedBreaks(List<(int Interval, Break B)> candidates)
    {
        var sorted = candidates.OrderBy(c => c.Interval).ThenBy(c => c.B.Code).ToList();
        var merged = new List<(int Interval, Break B)>();
        foreach (var c in sorted)
        {
            if (merged.Count > 0 && merged[^1].Interval == c.Interval && merged[^1].B.Code == c.B.Code)
                merged[^1] = (c.Interval, merged[^1].B with { Right = c.B.Right });
            else merged.Add(c);
        }
        if (merged.Count <= MaxBreaks) return merged;
        return merged.Select((c, k) => (c, k)).OrderByDescending(e => Math.Abs(e.c.B.Right - e.c.B.Left)).Take(MaxBreaks)
            .OrderBy(e => e.k).Select(e => e.c).ToList();
    }

    private readonly record struct Break(int Code, double Position, double Left, double Right);

    /// <summary>Base rounded down to a multiple of the step; step = smallest power of two with the range in 24 bits.</summary>
    public static (double Base, double Step) PositionScale(double min, double max)
    {
        var exp = MinPositionStepExponent;
        while (true)
        {
            var step = Math.ScaleB(1.0, exp);
            var b = Math.Floor(min / step) * step;
            if ((max - b) / step <= FixedMax) return (b, step);
            exp++;
        }
    }

    public static int EncodeSlope(double slope) =>
        (int)Math.Clamp(Math.Round(slope / SlopeUnit) + SlopeZero, 0, FixedMax);

    public static double DecodeSlope(int q) => (q - SlopeZero) * SlopeUnit;

    /// <summary>Reference decoder of row <paramref name="row"/> at along position <paramref name="along"/> (px from the frame centre).</summary>
    public (double Position, double Slope) Evaluate(int row, double along) =>
        Decode(Rows[row], Pixels.AsSpan(row * BytesPerSet, BytesPerSet), along);

    /// <summary>Strip hit at canvas pixel (x, y) computed from the table, as the shader will.</summary>
    public StripHit Hit(int row, double x, double y)
    {
        var r = Rows[row];
        var dx = x - Frame.CentreX;
        var dy = y - Frame.CentreY;
        var (g, slope) = Evaluate(row, r.Axes.Along(dx, dy));
        return StripSetLayout.HitAcross(r.Axes.Across(dx, dy) - g, slope, r.PitchPx, r.HalfWidthPx);
    }

    /// <summary>24-bit value of texel <paramref name="texel"/> (0 ≤ texel &lt; <see cref="TexelsPerSet"/>) of set row <paramref name="row"/>.</summary>
    public int ReadFixed(int row, int texel) => Read(Pixels.AsSpan(row * BytesPerSet, BytesPerSet), texel);

    /// <summary>Number of breakpoints stored for set row <paramref name="row"/>.</summary>
    public int BreakCount(int row) => ReadFixed(row, TexelsPerNode * (NodesPerRow - 1) + 2);

    private static (double Position, double Slope) Decode(GuideTableRow r, ReadOnlySpan<byte> row, double along)
    {
        var h = r.NodeSpacingPx;
        var x = (along - r.AlongStartPx) / h;
        var i = (int)Math.Clamp(Math.Floor(x), 0, NodesPerRow - 2);
        var t = x - i;
        var o = TexelsPerNode * i;
        var p0 = r.PositionBasePx + Read(row, o) * r.PositionStepPx;
        var m0 = DecodeSlope(Read(row, o + 1));
        var p1 = r.PositionBasePx + Read(row, o + TexelsPerNode) * r.PositionStepPx;
        var m1 = DecodeSlope(Read(row, o + TexelsPerNode + 1));
        if (t < 0) return (p0 + m0 * t * h, m0);
        if (t > 1) return (p1 + m1 * (t - 1) * h, m1);
        var f0 = Read(row, o + 2);
        var f1 = Read(row, o + TexelsPerNode + 2);
        if (f0 == f1) return Hermite(p0, m0, p1, m1, h, t);

        // Count of breakpoints of this interval at or before t (fixed number of steps, as in the shader).
        int lo = f0, hi = f1;
        for (var step = 0; step < BreakSearchSteps && lo < hi; step++)
        {
            var mid = (lo + hi) / 2;
            if (Tau(row, mid) <= t) lo = mid + 1; else hi = mid;
        }
        var j = lo - 1;
        double tl = 0, pl = p0, ml = m0, tr = 1, pr = p1, mr = m1;
        if (j >= f0)
        {
            var b = BreakBase + TexelsPerBreak * j;
            (tl, pl, ml) = (Tau(row, j), r.PositionBasePx + Read(row, b + 1) * r.PositionStepPx, DecodeSlope(Read(row, b + 3)));
        }
        if (j + 1 < f1)
        {
            var b = BreakBase + TexelsPerBreak * (j + 1);
            (tr, pr, mr) = (Tau(row, j + 1), r.PositionBasePx + Read(row, b + 1) * r.PositionStepPx, DecodeSlope(Read(row, b + 2)));
        }
        return Hermite(pl, ml, pr, mr, (tr - tl) * h, (t - tl) / (tr - tl));
    }

    private static double Tau(ReadOnlySpan<byte> row, int breakIndex) =>
        Math.ScaleB(Read(row, BreakBase + TexelsPerBreak * breakIndex), -BreakFractionBits);

    /// <summary>Cubic Hermite on an interval of length <paramref name="h"/> at fraction <paramref name="t"/>: position and derivative.</summary>
    private static (double Position, double Slope) Hermite(double p0, double m0, double p1, double m1, double h, double t)
    {
        var t2 = t * t;
        var t3 = t2 * t;
        var pos = (2 * t3 - 3 * t2 + 1) * p0 + (t3 - 2 * t2 + t) * h * m0 + (-2 * t3 + 3 * t2) * p1 + (t3 - t2) * h * m1;
        var der = ((6 * t2 - 6 * t) * p0 + (3 * t2 - 4 * t + 1) * h * m0 + (-6 * t2 + 6 * t) * p1 + (3 * t2 - 2 * t) * h * m1) / h;
        return (pos, der);
    }

    private static void Write(Span<byte> row, int texel, int q)
    {
        var o = texel * BytesPerTexel;
        row[o] = (byte)(q >> 16);
        row[o + 1] = (byte)(q >> 8);
        row[o + 2] = (byte)q;
        row[o + 3] = 255;
    }

    private static int Read(ReadOnlySpan<byte> row, int texel)
    {
        var o = texel * BytesPerTexel;
        return (row[o] << 16) | (row[o + 1] << 8) | row[o + 2];
    }
}
