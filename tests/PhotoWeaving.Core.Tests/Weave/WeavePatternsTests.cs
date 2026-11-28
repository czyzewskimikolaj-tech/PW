using CsCheck;
using PhotoWeaving.Core.Model;
using PhotoWeaving.Core.Weave;

namespace PhotoWeaving.Core.Tests.Weave;

/// <summary>Known periods and structure of the weave patterns.</summary>
public class WeavePatternsTests
{
    public static TheoryData<WeavePattern, int, int> Known => new()
    {
        // pattern, period, first-on-top count per row of one period
        { WeavePattern.Plain1x1, 2, 1 },
        { WeavePattern.Twill2x1, 3, 2 },
        { WeavePattern.Twill2x2, 4, 2 },
        { WeavePattern.Basket2x2, 4, 2 },
        { WeavePattern.Satin5, 5, 4 },
    };

    private static bool F(WeavePattern p, int i, int j) => WeavePatterns.FirstOnTop(p, i, j);

    [Theory]
    [MemberData(nameof(Known))]
    public void Period_is_minimal_in_both_directions_and_rows_and_columns_have_the_known_count(WeavePattern p, int period, int perRow)
    {
        Assert.Equal(period, WeavePatterns.Period(p));
        for (var i = -12; i < 12; i++)
            for (var j = -12; j < 12; j++)
            {
                Assert.Equal(F(p, i, j), F(p, i + period, j));
                Assert.Equal(F(p, i, j), F(p, i, j + period));
            }
        for (var q = 1; q < period; q++)
        {
            if (period % q != 0) continue;
            Assert.Contains(Grid(period), c => F(p, c.i, c.j) != F(p, c.i + q, c.j));
            Assert.Contains(Grid(period), c => F(p, c.i, c.j) != F(p, c.i, c.j + q));
        }
        for (var k = 0; k < period; k++)
        {
            Assert.Equal(perRow, Enumerable.Range(0, period).Count(i => F(p, i, k)));
            Assert.Equal(perRow, Enumerable.Range(0, period).Count(j => F(p, k, j)));
        }
    }

    private static IEnumerable<(int i, int j)> Grid(int n) =>
        Enumerable.Range(0, n).SelectMany(i => Enumerable.Range(0, n).Select(j => (i, j)));

    [Fact]
    public void Plain_and_basket_match_their_tables()
    {
        // rows j = 0..3, columns i = 0..3; 1 = first set on top
        int[,] plain = { { 1, 0, 1, 0 }, { 0, 1, 0, 1 }, { 1, 0, 1, 0 }, { 0, 1, 0, 1 } };
        int[,] basket = { { 1, 1, 0, 0 }, { 1, 1, 0, 0 }, { 0, 0, 1, 1 }, { 0, 0, 1, 1 } };
        for (var j = 0; j < 4; j++)
            for (var i = 0; i < 4; i++)
            {
                Assert.Equal(plain[j, i] == 1, F(WeavePattern.Plain1x1, i, j));
                Assert.Equal(basket[j, i] == 1, F(WeavePattern.Basket2x2, i, j));
            }
    }

    [Theory]
    [InlineData(WeavePattern.Twill2x1)]
    [InlineData(WeavePattern.Twill2x2)]
    public void Twill_rows_shift_by_one_strip(WeavePattern p)
    {
        for (var j = -10; j < 10; j++)
            for (var i = -10; i < 10; i++)
                Assert.Equal(F(p, i, j), F(p, i + 1, j - 1));
        Assert.True(F(p, 0, 0) && F(p, 1, 0) && !F(p, -1, 0));
    }

    [Fact]
    public void Satin_has_one_isolated_interlacing_per_row_and_column()
    {
        var points = Grid(5).Where(c => !F(WeavePattern.Satin5, c.i, c.j)).ToList();
        Assert.Equal(5, points.Count);
        Assert.Equal(5, points.Select(c => c.i).Distinct().Count());
        Assert.Equal(5, points.Select(c => c.j).Distinct().Count());
        foreach (var a in points)
            foreach (var b in points.Where(b => b != a))
            {
                int di = Math.Abs(a.i - b.i), dj = Math.Abs(a.j - b.j);
                di = Math.Min(di, 5 - di);
                dj = Math.Min(dj, 5 - dj);
                Assert.True(di > 1 || dj > 1, $"{a} touches {b}");
            }
    }

    [Fact]
    public void Patterns_extend_periodically_to_any_strip_numbers()
    {
        Gen.Select(Gen.Enum<WeavePattern>(), Gen.Int[-1_000_000, 1_000_000], Gen.Int[-1_000_000, 1_000_000], Gen.Int[-1000, 1000])
            .Sample((p, i, j, k) =>
            {
                var n = WeavePatterns.Period(p);
                Assert.Equal(F(p, Mod(i, n), Mod(j, n)), F(p, i, j));
                Assert.Equal(F(p, i, j), F(p, i + k * n, j - k * n));
            });
    }

    private static int Mod(int a, int m) => ((a % m) + m) % m;

    [Fact]
    public void Missing_pair_uses_plain_and_single_strips_use_their_id_as_position()
    {
        var p = WeaveTestData.NewProject(2, bezierStrips: 2);
        var (s1, b1, b2) = (p.StripSets[0].Id, p.BezierStrips[0].Id, p.BezierStrips[1].Id);
        Assert.Equal(WeavePattern.Plain1x1, WeavePatterns.PatternOf(p, new SetPair(s1, StripSetId.BezierStrips)));
        for (var n = -4; n <= 4; n++)
        {
            var pair = new StripPair(StripRef.OfBezier(b1), new StripRef(s1, n));
            var expected = (b1.Value + n) % 2 == 0 ? StripRef.OfBezier(b1) : new StripRef(s1, n);
            Assert.Equal(expected, WeaveOrder.Relation(p, pair).Top);
            Assert.Equal(RelationSource.Pattern, WeaveOrder.Relation(p, pair).Source);
        }
        // Neighbouring ids sit at neighbouring positions: plain 1x1 puts them on opposite sides of the same strip.
        Assert.NotEqual(
            WeaveOrder.Relation(p, new StripPair(StripRef.OfBezier(b1), new StripRef(s1, 0))).Top.Set,
            WeaveOrder.Relation(p, new StripPair(StripRef.OfBezier(b2), new StripRef(s1, 0))).Top.Set);

        var twill = ProjectEdits.SetPairPattern(p, new SetPair(s1, StripSetId.BezierStrips), WeavePattern.Twill2x2);
        var r = WeaveOrder.Relation(twill, new StripPair(StripRef.OfBezier(b1), new StripRef(s1, 2)));
        Assert.Equal(WeavePatterns.FirstOnTop(WeavePattern.Twill2x2, b1.Value, 2), r.Top == StripRef.OfBezier(b1));
    }
}
