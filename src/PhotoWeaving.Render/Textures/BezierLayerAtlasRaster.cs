namespace PhotoWeaving.Render.Textures;

/// <summary>
/// Distance from a polyline on a grid of sample points (originX + i, originY + j), exact where it is ≤ the reach.
/// Every point within the reach has its nearest polyline point inside a segment's perpendicular slab (a rectangle of
/// half width = reach) or at a vertex, inside that vertex's cone (the outer wedge between the two segment normals, a
/// half disc at the ends). Each such region is scanned row by row and the exact point–segment distance of its own
/// segments is taken, so the minimum equals a full scan while most pixels are touched once or twice.
/// </summary>
internal sealed class PolylineDistanceField
{
    private const double Pad = 1e-4;

    private readonly double[] _distance;
    private readonly int[] _stamp;
    private readonly int[] _rowMin;
    private readonly int[] _rowMax;
    private int _generation;
    private double _originX, _originY;
    private int _width, _height;

    public PolylineDistanceField(int maxWidth, int maxHeight)
    {
        _distance = new double[maxWidth * maxHeight];
        _stamp = new int[maxWidth * maxHeight];
        _rowMin = new int[maxHeight];
        _rowMax = new int[maxHeight];
        MaxWidth = maxWidth;
        MaxHeight = maxHeight;
    }

    public int MaxWidth { get; }
    public int MaxHeight { get; }
    public int Width => _width;
    public int Height => _height;
    public int RowMin(int j) => _rowMin[j];
    public int RowMax(int j) => _rowMax[j];

    public long ScratchBytes => (long)_distance.Length * (sizeof(double) + sizeof(int)) + 2L * _rowMin.Length * sizeof(int);

    /// <summary>Distance at sample (i, j), or +∞ when no region of the last rasterised polyline covered it.</summary>
    public double At(int i, int j)
    {
        var k = j * _width + i;
        return _stamp[k] == _generation ? _distance[k] : double.PositiveInfinity;
    }

    public void Rasterize(IReadOnlyList<(double X, double Y)> poly, double reach, double originX, double originY, int width, int height)
    {
        if (width > MaxWidth || height > MaxHeight) throw new ArgumentOutOfRangeException(nameof(width));
        if (++_generation == int.MaxValue)
        {
            Array.Clear(_stamp);
            _generation = 1;
        }
        (_originX, _originY, _width, _height) = (originX, originY, width, height);
        Array.Fill(_rowMin, int.MaxValue, 0, height);
        Array.Fill(_rowMax, -1, 0, height);
        var n = poly.Count - 1;
        if (n < 1) return;
        var r = reach + Pad;
        Span<Constraint> c = stackalloc Constraint[4];
        for (var k = 0; k < n; k++)
        {
            var (a, b) = (poly[k], poly[k + 1]);
            double ex = b.X - a.X, ey = b.Y - a.Y, len = Math.Sqrt(ex * ex + ey * ey);
            if (len == 0)
            {
                Scan(c[..0], a, r, Math.Min(a.Y, b.Y) - r, Math.Max(a.Y, b.Y) + r, Math.Min(a.X, b.X) - r, Math.Max(a.X, b.X) + r, poly, k, k);
                continue;
            }
            double ux = ex / len, uy = ey / len, nx = -uy, ny = ux;
            double au = a.X * ux + a.Y * uy, bu = b.X * ux + b.Y * uy, an = a.X * nx + a.Y * ny;
            c[0] = new Constraint(ux, uy, -au + Pad);
            c[1] = new Constraint(-ux, -uy, bu + Pad);
            c[2] = new Constraint(-nx, -ny, r + an);
            c[3] = new Constraint(nx, ny, r - an);
            Scan(c, null, 0, Math.Min(a.Y, b.Y) - r, Math.Max(a.Y, b.Y) + r, Math.Min(a.X, b.X) - r, Math.Max(a.X, b.X) + r, poly, k, k);
        }
        for (var v = 0; v <= n; v++)
        {
            var p = poly[v];
            var m = 0;
            // Nearest point at the vertex: past the end of the incoming segment and before the start of the outgoing one.
            if (v > 0 && Direction(poly[v - 1], p) is var (ix, iy) && (ix != 0 || iy != 0))
                c[m++] = new Constraint(ix, iy, -(p.X * ix + p.Y * iy) + Pad);
            if (v < n && Direction(p, poly[v + 1]) is var (ox, oy) && (ox != 0 || oy != 0))
                c[m++] = new Constraint(-ox, -oy, p.X * ox + p.Y * oy + Pad);
            Scan(c[..m], p, r, p.Y - r, p.Y + r, p.X - r, p.X + r, poly, Math.Max(v - 1, 0), Math.Min(v, n - 1));
        }
    }

    private static (double X, double Y) Direction((double X, double Y) a, (double X, double Y) b)
    {
        double ex = b.X - a.X, ey = b.Y - a.Y, len = Math.Sqrt(ex * ex + ey * ey);
        return len == 0 ? (0, 0) : (ex / len, ey / len);
    }

    /// <summary>Scans the convex region {a·x + b·y + c ≥ 0 for all constraints} ∩ disc and keeps the minimum distance to segments s0..s1.</summary>
    private void Scan(ReadOnlySpan<Constraint> cs, (double X, double Y)? disc, double radius,
        double y0, double y1, double x0, double x1, IReadOnlyList<(double X, double Y)> poly, int s0, int s1)
    {
        if (x1 < _originX - Pad || x0 > _originX + _width - 1 + Pad) return;
        var j0 = Math.Max(0, (int)Math.Ceiling(y0 - _originY - Pad));
        var j1 = Math.Min(_height - 1, (int)Math.Floor(y1 - _originY + Pad));
        var r2 = radius * radius;
        var (a0, b0, a1, b1, two) = (poly[s0], poly[s0 + 1], poly[s1], poly[s1 + 1], s1 != s0);
        for (var j = j0; j <= j1; j++)
        {
            var y = _originY + j;
            double lo = double.NegativeInfinity, hi = double.PositiveInfinity;
            var empty = false;
            foreach (var c in cs)
            {
                var v = c.B * y + c.C;
                if (c.A > 0) lo = Math.Max(lo, -v / c.A);
                else if (c.A < 0) hi = Math.Min(hi, -v / c.A);
                else if (v < 0) { empty = true; break; }
            }
            if (empty) continue;
            if (disc is { } d)
            {
                var dy = y - d.Y;
                var rem = r2 - dy * dy;
                if (rem < 0) continue;
                var s = Math.Sqrt(rem);
                lo = Math.Max(lo, d.X - s);
                hi = Math.Min(hi, d.X + s);
            }
            if (!(lo <= hi)) continue;
            var i0 = (int)Math.Max(0, Math.Ceiling(Math.Max(lo - _originX - Pad, -1)));
            var i1 = (int)Math.Min(_width - 1, Math.Floor(Math.Min(hi - _originX + Pad, _width)));
            if (i0 > i1) continue;
            if (i0 < _rowMin[j]) _rowMin[j] = i0;
            if (i1 > _rowMax[j]) _rowMax[j] = i1;
            var row = j * _width;
            for (var i = i0; i <= i1; i++)
            {
                var x = _originX + i;
                var dist = PointSegmentDistance(x, y, a0, b0);
                if (two) dist = Math.Min(dist, PointSegmentDistance(x, y, a1, b1));
                var k = row + i;
                if (_stamp[k] != _generation)
                {
                    _stamp[k] = _generation;
                    _distance[k] = dist;
                }
                else if (dist < _distance[k]) _distance[k] = dist;
            }
        }
    }

    /// <summary>Same arithmetic as the Core index (<c>Geom.PointSegmentDistance</c>), so distances match it exactly.</summary>
    internal static double PointSegmentDistance(double px, double py, (double X, double Y) a, (double X, double Y) b)
    {
        double ex = b.X - a.X, ey = b.Y - a.Y;
        double len2 = ex * ex + ey * ey;
        var t = len2 > 0 ? Math.Clamp(((px - a.X) * ex + (py - a.Y) * ey) / len2, 0, 1) : 0;
        double dx = px - (a.X + t * ex), dy = py - (a.Y + t * ey);
        return Math.Sqrt(dx * dx + dy * dy);
    }

    private readonly record struct Constraint(double A, double B, double C);
}
