using PhotoWeaving.Core.Model;

namespace PhotoWeaving.Core.Weave;

/// <summary>
/// Weave patterns of a pair of sets. Position (i, j): i = strip number of the pair's first set
/// (lower <see cref="StripSetId"/>; for single Bézier strips, set 0, the strip id), j = strip number of the second set.
/// The first set plays the warp: the pattern says whether its strip lies on top.
/// </summary>
public static class WeavePatterns
{
    /// <summary>Default pattern of a pair without an explicit choice (1x1).</summary>
    public const WeavePattern Default = WeavePattern.Plain1x1;

    // Orientation of the asymmetric patterns. Twill 2x1 and satin 5 show the first set (lower id) on top
    // more often (2/3, 4/5); twill diagonals rise with i + j; satin uses move number 2.
    public static bool FirstOnTop(WeavePattern pattern, int i, int j) => pattern switch
    {
        WeavePattern.Plain1x1 => Mod((long)i + j, 2) == 0,
        WeavePattern.Twill2x1 => Mod((long)i + j, 3) < 2,
        WeavePattern.Twill2x2 => Mod((long)i + j, 4) < 2,
        WeavePattern.Basket2x2 => Mod((long)FloorDiv(i, 2) + FloorDiv(j, 2), 2) == 0,
        WeavePattern.Satin5 => Mod(i - 2L * j, 5) != 0,
        _ => throw new ArgumentOutOfRangeException(nameof(pattern)),
    };

    /// <summary>Repeat of the pattern along i and along j (the same for all v1 patterns).</summary>
    public static int Period(WeavePattern pattern) => pattern switch
    {
        WeavePattern.Plain1x1 => 2,
        WeavePattern.Twill2x1 => 3,
        WeavePattern.Twill2x2 => 4,
        WeavePattern.Basket2x2 => 4,
        WeavePattern.Satin5 => 5,
        _ => throw new ArgumentOutOfRangeException(nameof(pattern)),
    };

    public static WeavePattern PatternOf(Project p, SetPair pair) =>
        p.PairPatterns.TryGetValue(pair, out var pattern) ? pattern : Default;

    private static long Mod(long a, int m)
    {
        var r = a % m;
        return r < 0 ? r + m : r;
    }

    private static int FloorDiv(int a, int b)
    {
        var q = a / b;
        return a % b != 0 && (a < 0) != (b < 0) ? q - 1 : q;
    }
}
