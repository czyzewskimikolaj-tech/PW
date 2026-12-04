using System.Globalization;
using System.Text;
using PhotoWeaving.Core.Geometry;
using PhotoWeaving.Core.Model;
using PhotoWeaving.Core.Weave;
using PhotoWeaving.Render.Reference;
using PhotoWeaving.Render.Tiles;

namespace PhotoWeaving.Render.Shader;

/// <summary>
/// SkSL generator of the weave shader: one program for the GPU preview and the CPU tile render, the
/// semantics of <see cref="Reference.ReferenceRenderer"/> for regular sets.
/// <para>Coordinates: <c>d = xy + uTile</c> is the pixel centre relative to the frame centre, where <c>uTile</c> is the
/// tile origin relative to the frame centre (half-integers, exact in float32), so every tile computes bit-identical
/// values for a pixel. Per set i (variant slot): <c>uSetA{i}</c> = (along x, along y, pitch, half
/// width), <c>uSetG{i}</c> = centreline parameters (straight: offset; sine: A, ω, φ; guide: start, spacing, position
/// base, position step), <c>uSetR{i}</c> = (guide texture row, Min of the order map window), <c>uShd{i}</c> = shadow
/// (offset x, offset y, radius, ramp width). Per source j: <c>uSrcX{j}</c>, <c>uSrcY{j}</c> = rows of centred frame →
/// model pixels, <c>uSrcE{j}</c> = (model width, model height, output px per source px), <c>uSrcS{j}</c> = (image scale
/// x, y), child <c>uSrc{j}</c> = crop of the source as premultiplied encoded float, bilinear, clamp, evaluated at image
/// pixels + <see cref="SourceCrop.CoordinateShift"/>.
/// Children <c>uOrder</c> (order map, ≥ 2 sets) and <c>uGuide</c> (guide table, a guide set); the two layer atlases of
/// single Bézier strips take the remaining two of the 8 texture slots.</para>
/// <para>Per pixel: each set gives its nearest strip and the neighbours ±1 (signed distance, 1 px ramp, summed and
/// normalised into one layer); the stack order follows <see cref="WeaveOrder.Resolve"/> from the order map texels
/// (overrides newest first unless they close a cycle, then fewest pair wins at the bottom, ties by set position);
/// casters at q = p − offset give mask = opacity · ramp(sd / B) · mean alpha of 4 taps at q ± radius / 2; a receiver's
/// colour is multiplied by (1 − mask) for every caster of another set above it in the pixel's stack with both put in
/// their sets' places; layers are composited bottom-up with premultiplied "over" in linear light, then encoded.</para>
/// </summary>
internal static partial class WeaveSksl
{
    /// <summary>Order map texel coordinates of a set-pair tile and its guard rows.</summary>
    private static (int X, int Y, int Guard) PairTile(int a, int b)
    {
        var tile = OrderMap.SetPairTile(a, b);
        var guard = OrderMap.SetPairGuard(a, b, GuardLine.XBefore);
        return (tile.X, tile.Y, guard.Y);
    }

    /// <summary>
    /// Everything <see cref="Build"/> reads from <paramref name="scene"/> besides the variant: scenes with equal keys
    /// give the same SkSL for every variant. Geometry, crops and colours reach the shader as uniforms or textures and
    /// stay out of the key. Keep it in step with <see cref="Build"/>.
    /// </summary>
    internal static string SceneKey(ShaderScene scene)
    {
        var sb = new StringBuilder();
        sb.Append(scene.ColorSpace).Append('|').Append(scene.HasOverrides);
        foreach (var s in scene.Sets)
            sb.Append(CultureInfo.InvariantCulture, $"|S{s.Position},{s.Kind},{string.Join(',', s.Sources)},")
                .Append(CultureInfo.InvariantCulture, $"{(float)s.Shadow.OffsetX:R},{(float)s.Shadow.OffsetY:R},{(float)s.Shadow.Radius:R}");
        foreach (var b in scene.Beziers) sb.Append(CultureInfo.InvariantCulture, $"|B{b.Source}");
        return sb.ToString();
    }

    public static string Build(ShaderScene scene, ShaderVariant v)
    {
        var sets = v.Sets.Select(p => scene.Sets[p]).ToArray();
        var n = sets.Length;
        var casters = sets.Select(set => (v.Casters >> set.Position & 1) != 0).ToArray();
        var shadow = v.Shadow && n >= 2 && casters.Any(c => c);
        var sb = new StringBuilder(32 * 1024);

        sb.AppendLine("uniform float2 uTile;");
        sb.AppendLine("uniform float4 uBg;");
        sb.AppendLine("uniform float uOpacity;");
        var mixed = v.BezierLayers > 0;
        if (n >= 2 || (mixed && n >= 1)) sb.AppendLine("uniform shader uOrder;");
        if (mixed)
        {
            sb.AppendLine("uniform shader uBzI; uniform shader uBzD; uniform float4 uBzA;");
            for (var b = 0; b < (v.Beziers?.Count ?? 0); b++) sb.AppendLine($"uniform float4 uBz{b};");
        }
        if (sets.Any(s => s.Kind == CentrelineKind.Guide)) sb.AppendLine("uniform shader uGuide;");
        for (var i = 0; i < n; i++)
            sb.AppendLine($"uniform float4 uSetA{i}; uniform float4 uSetG{i}; uniform float4 uSetR{i}; uniform float4 uShd{i};");
        foreach (var j in v.Sources)
            sb.AppendLine($"uniform shader uSrc{j}; uniform float3 uSrcX{j}; uniform float3 uSrcY{j}; uniform float4 uSrcE{j}; uniform float2 uSrcS{j};");

        sb.AppendLine("float ramp(float v) { return clamp(v + 0.5, 0.0, 1.0); }");
        if (scene.ColorSpace == WorkingColorSpace.AdobeRgb)
        {
            var g = F(Reference.TransferCurve.AdobeRgbGamma);
            sb.AppendLine($"float3 toLin(float3 c) {{ return pow(clamp(c, 0.0, 1.0), float3({g})); }}");
            sb.AppendLine($"float3 toEnc(float3 c) {{ return pow(clamp(c, 0.0, 1.0), float3(1.0 / {g})); }}");
        }
        else
        {
            sb.AppendLine("""
                float3 toLin(float3 c) {
                    c = clamp(c, 0.0, 1.0);
                    return mix(pow((c + 0.055) / 1.055, float3(2.4)), c / 12.92, step(c, float3(0.04045)));
                }
                float3 toEnc(float3 c) {
                    c = clamp(c, 0.0, 1.0);
                    return mix(1.055 * pow(c, float3(1.0 / 2.4)) - 0.055, c * 12.92, step(c, float3(0.0031308)));
                }
                """);
        }
        sb.AppendLine("float dec8(half v) { return floor(float(v) * 255.0 + 0.5); }");

        if (sets.Any(s => s.Kind == CentrelineKind.Guide)) AppendGuide(sb);
        foreach (var j in v.Sources) AppendSource(sb, j, (v.OpaqueSources >> j & 1) != 0);
        for (var i = 0; i < n; i++) AppendSet(sb, i, sets[i]);
        var rs = sets.Select(set => Slots((v.ReceiverNeighbours >> set.Position & 1) != 0)).ToArray();
        var cs = sets.Select(set => Slots((v.CasterNeighbours >> set.Position & 1) != 0)).ToArray();
        if (n >= 2)
        {
            AppendOrderDecode(sb);
            for (var i = 0; i < n; i++)
                for (var j = i + 1; j < n; j++) AppendRelation(sb, i, j, sets[i].Position, sets[j].Position);
            if (v.Overrides && v.OverrideCycles)
            {
                var sites = Sites(n, shadow, rs, cs, casters).ToArray();
                if (sites.Any(v.CyclesAt)) AppendOrder(sb, n, true, true, "order");
                if (!sites.All(v.CyclesAt)) AppendOrder(sb, n, true, false, NoCycleOrder);
            }
            else
                AppendOrder(sb, n, v.Overrides, false, "order");
        }
        else if (mixed && n >= 1) AppendOrderDecode(sb);
        if (!mixed)
        {
            AppendMain(sb, sets, v, shadow, rs, cs, casters);
            return sb.ToString();
        }
        for (var i = 0; i < n; i++) AppendBezierRelation(sb, i, sets[i].Position);
        var main = new StringBuilder();
        AppendMain(main, sets, v, shadow, rs, cs, casters);
        sb.Append(main.ToString().Replace("half4 main(float2 xy) {", "float4 mainSets(float2 xy) {").Replace("return half4(r);", "return r;"));
        AppendMixed(sb, scene, sets, v, rs, cs);
        sb.AppendLine("""
            half4 main(float2 xy) {
                float4 r;
                if (uBzI.eval(xy).r > 0.0) { r = mixed(xy); } else { r = mainSets(xy); }
                return half4(r);
            }
            """);
        return sb.ToString();
    }

    private static void AppendGuide(StringBuilder sb)
    {
        var row = GuideTable.TexelsPerRow;
        sb.AppendLine($$"""
            float gfix(float row, float L) {
                float2 t = L < {{row}}.0 ? float2(L, row) : float2(L - {{row}}.0, row + 1.0);
                half4 c = uGuide.eval(t + 0.5);
                return dec8(c.r) * 65536.0 + dec8(c.g) * 256.0 + dec8(c.b);
            }
            float gslope(float q) { return (q - {{GuideTable.SlopeZero}}.0) / {{1 << GuideTable.SlopeFractionBits}}.0; }
            float gtau(float row, float j) { return gfix(row, {{GuideTable.BreakBase}}.0 + {{GuideTable.TexelsPerBreak}}.0 * j) / {{1 << GuideTable.BreakFractionBits}}.0; }
            float2 hermite(float p0, float m0, float p1, float m1, float h, float t) {
                float t2 = t * t;
                float t3 = t2 * t;
                float pos = (2.0 * t3 - 3.0 * t2 + 1.0) * p0 + (t3 - 2.0 * t2 + t) * h * m0 + (-2.0 * t3 + 3.0 * t2) * p1 + (t3 - t2) * h * m1;
                float der = ((6.0 * t2 - 6.0 * t) * p0 + (3.0 * t2 - 4.0 * t + 1.0) * h * m0 + (-6.0 * t2 + 6.0 * t) * p1 + (3.0 * t2 - 2.0 * t) * h * m1) / h;
                return float2(pos, der);
            }
            // GuideTable.Decode: g = (start, spacing, position base, position step); returns (position, slope).
            float2 guideAt(float along, float row, float4 g) {
                float h = g.y;
                float x = (along - g.x) / h;
                float i = clamp(floor(x), 0.0, {{GuideTable.NodesPerRow - 2}}.0);
                float t = x - i;
                float o = {{GuideTable.TexelsPerNode}}.0 * i;
                float p0 = g.z + gfix(row, o) * g.w;
                float m0 = gslope(gfix(row, o + 1.0));
                float p1 = g.z + gfix(row, o + 3.0) * g.w;
                float m1 = gslope(gfix(row, o + 4.0));
                if (t < 0.0) { return float2(p0 + m0 * t * h, m0); }
                if (t > 1.0) { return float2(p1 + m1 * (t - 1.0) * h, m1); }
                float f0 = gfix(row, o + 2.0);
                float f1 = gfix(row, o + 5.0);
                if (f0 == f1) { return hermite(p0, m0, p1, m1, h, t); }
                float lo = f0;
                float hi = f1;
                for (int s = 0; s < {{GuideTable.BreakSearchSteps}}; s++) {
                    if (lo < hi) {
                        float mid = floor((lo + hi) * 0.5);
                        if (gtau(row, mid) <= t) { lo = mid + 1.0; } else { hi = mid; }
                    }
                }
                float j = lo - 1.0;
                float tl = 0.0; float pl = p0; float ml = m0; float tr = 1.0; float pr = p1; float mr = m1;
                if (j >= f0) {
                    float b = {{GuideTable.BreakBase}}.0 + {{GuideTable.TexelsPerBreak}}.0 * j;
                    tl = gtau(row, j); pl = g.z + gfix(row, b + 1.0) * g.w; ml = gslope(gfix(row, b + 3.0));
                }
                if (j + 1.0 < f1) {
                    float b = {{GuideTable.BreakBase}}.0 + {{GuideTable.TexelsPerBreak}}.0 * (j + 1.0);
                    tr = gtau(row, j + 1.0); pr = g.z + gfix(row, b + 1.0) * g.w; mr = gslope(gfix(row, b + 2.0));
                }
                return hermite(pl, ml, pr, mr, (tr - tl) * h, (t - tl) / (tr - tl));
            }
            """);
    }

    /// <summary>
    /// Source j: model coordinates, bilinear sample, linear colour and alpha. Bilinear weights of 4 texels with alpha 1
    /// do not always sum to exactly 1 in float32, so alpha ≥ 1 − 2⁻²⁰ counts as 1 (below the 16-bit step 1.5 · 10⁻⁵): an
    /// opaque crop then samples alpha 1 exactly, and an opaque source of a block (alpha and edge weight 1 at every
    /// sample, <see cref="ShaderVariant.OpaqueSources"/>) drops the edge and alpha code with the same results.
    /// </summary>
    private static void AppendSource(StringBuilder sb, int j, bool opaque)
    {
        sb.AppendLine($$"""
            float2 model{{j}}(float2 d) { float3 h = float3(d, 1.0); return float2(dot(uSrcX{{j}}, h), dot(uSrcY{{j}}, h)); }
            float4 sample{{j}}(float2 m) {
                float4 c = float4(uSrc{{j}}.eval(m / uSrcS{{j}} + {{SourceCrop.CoordinateShift}}.0));
                c.a = c.a >= {{AlphaOne}} ? 1.0 : c.a;
                return c;
            }
            """);
        if (opaque)
        {
            sb.AppendLine($"float4 lin{j}(float2 d) {{ float4 c = sample{j}(model{j}(d)); return float4(toLin(c.rgb), 1.0); }}");
            return;
        }
        sb.AppendLine($$"""
            float edge{{j}}(float2 m) { return ramp(min(m.x, uSrcE{{j}}.x - m.x) * uSrcE{{j}}.z) * ramp(min(m.y, uSrcE{{j}}.y - m.y) * uSrcE{{j}}.z); }
            float4 lin{{j}}(float2 d) {
                float2 m = model{{j}}(d);
                float e = edge{{j}}(m);
                float4 r = float4(0.0);
                if (e > 0.0) {
                    float4 c = sample{{j}}(m);
                    if (c.a > 0.0) { r = float4(toLin(c.rgb / c.a) * c.a, c.a) * e; }
                }
                return r;
            }
            float alpha{{j}}(float2 d) {
                float2 m = model{{j}}(d);
                float e = edge{{j}}(m);
                float r = 0.0;
                if (e > 0.0) { r = e * sample{{j}}(m).a; }
                return r;
            }
            """);
    }

    /// <summary>1 − 2⁻²⁰ (exact in float32).</summary>
    private static readonly string Presence = F(ReferenceRenderer.PresenceThreshold);

    private const string AlphaOne = "0.99999904632568359375";

    private static void AppendSet(StringBuilder sb, int i, SetSlot set)
    {
        sb.AppendLine($"float2 geo{i}(float2 d) {{");
        sb.AppendLine($"    float along = d.x * uSetA{i}.x + d.y * uSetA{i}.y;");
        sb.AppendLine($"    float across = d.x * -uSetA{i}.y + d.y * uSetA{i}.x;");
        switch (set.Kind)
        {
            case CentrelineKind.Straight:
                sb.AppendLine($"    return float2(across - uSetG{i}.x, 1.0);");
                break;
            case CentrelineKind.Sine:
                sb.AppendLine($"    float a = uSetG{i}.y * along + uSetG{i}.z;");
                sb.AppendLine($"    float s = uSetG{i}.x * uSetG{i}.y * cos(a);");
                sb.AppendLine($"    return float2(across - uSetG{i}.x * sin(a), sqrt(1.0 + s * s));");
                break;
            default:
                sb.AppendLine($"    float2 g = guideAt(along, uSetR{i}.x, uSetG{i});");
                sb.AppendLine("    return float2(across - g.x, sqrt(1.0 + g.y * g.y));");
                break;
        }
        sb.AppendLine("}");
        sb.AppendLine($"float sd{i}(float2 G, float m) {{ return (uSetA{i}.w - abs(G.x - m * uSetA{i}.z)) / G.y; }}");
        sb.AppendLine($"float src{i}(float m) {{");
        if (set.Sources.Length == 0)
            sb.AppendLine("    return -1.0;");
        else
        {
            sb.AppendLine($"    float k = mod(m, {set.Sources.Length}.0);");
            sb.AppendLine($"    float s = {set.Sources[^1]}.0;");
            for (var k = set.Sources.Length - 2; k >= 0; k--)
                sb.AppendLine($"    if (k < {k}.5) {{ s = {set.Sources[k]}.0; }}");
            sb.AppendLine("    return s;");
        }
        sb.AppendLine("}");
    }

    private static void AppendOrderDecode(StringBuilder sb) =>
        sb.AppendLine("""
            // OrderTexel: (x strip on top, override flag, rank)
            float3 decodeOrder(half4 c) {
                float r = dec8(c.r);
                return float3(r >= 128.0 ? 1.0 : 0.0, mod(r, 128.0) >= 64.0 ? 1.0 : 0.0, mod(r, 64.0) * 65536.0 + dec8(c.g) * 256.0 + dec8(c.b));
            }
            """);

    /// <summary>Relation of strip a of slot i and strip b of slot j (i &lt; j, so set i is the tile's x axis).</summary>
    private static void AppendRelation(StringBuilder sb, int i, int j, int posA, int posB)
    {
        var (x0, y0, guard) = PairTile(posA, posB);
        var size = OrderMap.SetTileSize;
        sb.AppendLine($$"""
            float3 rel{{i}}_{{j}}(float a, float b) {
                float ea = a - (uSetR{{i}}.y - 1.0);
                float eb = b - (uSetR{{j}}.y - 1.0);
                bool ia = ea >= 1.0 && ea <= {{size}}.0;
                bool ib = eb >= 1.0 && eb <= {{size}}.0;
                float2 t;
                if (ia && ib) { t = float2({{x0}}.0 + mod(a, {{size}}.0), {{y0}}.0 + mod(b, {{size}}.0)); }
                else if (!ia) { t = float2(clamp(eb, 0.0, {{size + 1}}.0), {{guard}}.0 + (ea < 1.0 ? 0.0 : 1.0)); }
                else { t = float2(ea, {{guard}}.0 + (eb < 1.0 ? 2.0 : 3.0)); }
                return decodeOrder(uOrder.eval(t + 0.5));
            }
            """);
    }

    private static IEnumerable<(int I, int J)> Pairs(int n)
    {
        for (var i = 0; i < n; i++)
            for (var j = i + 1; j < n; j++) yield return (i, j);
    }

    private static readonly string[] Unit = ["float4(1.0, 0.0, 0.0, 0.0)", "float4(0.0, 1.0, 0.0, 0.0)", "float4(0.0, 0.0, 1.0, 0.0)", "float4(0.0, 0.0, 0.0, 1.0)"];
    private static readonly string[] Comp = ["x", "y", "z", "w"];

    /// <summary>
    /// <c>float4 order(pv, r_ij…)</c>: stack position of each present layer (pv = 1), <see cref="WeaveOrder.Resolve"/>
    /// for regular sets. B{a} is row a of "a lies below b", wins = pairs won among present layers. Without override
    /// cycles (<see cref="ShaderVariant.OverrideCycles"/>) B holds the override edges themselves: Resolve keeps all of
    /// them, and Kahn's algorithm over a DAG picks the same layers from its edges as from their transitive closure
    /// (a layer is ready once its direct lower layers are placed, which were placed only after theirs). With cycles,
    /// B is built newest override first and transitively closed, skipping an override that would close a cycle.
    /// </summary>
    private static void AppendOrder(StringBuilder sb, int n, bool overrides, bool cycles, string name)
    {
        var pairs = Pairs(n).ToArray();
        var args = string.Join(", ", pairs.Select(p => $"float3 r{p.I}{p.J}"));
        sb.AppendLine($"float4 {name}(float4 pv, {args}) {{");
        string Top(int a, int b) => a < b ? $"r{a}{b}.x" : $"(1.0 - r{b}{a}.x)";
        var wins = Enumerable.Range(0, 4).Select(a => a >= n ? "0.0"
            : $"pv.{Comp[a]} * ({string.Join(" + ", Enumerable.Range(0, n).Where(b => b != a).Select(b => $"pv.{Comp[b]} * {Top(a, b)}"))})");
        sb.AppendLine($"    float4 wins = float4({string.Join(", ", wins)});");
        if (overrides)
            foreach (var (i, j) in pairs)
                sb.AppendLine($"    float o{i}{j} = pv.{Comp[i]} * pv.{Comp[j]} * r{i}{j}.y;");
        if (overrides && !cycles)
        {
            // a lies below b: the pair's override puts b on top
            string Below(int a, int b) => a == b || a >= n || b >= n ? "0.0" : a < b ? $"o{a}{b} * (1.0 - r{a}{b}.x)" : $"o{b}{a} * r{b}{a}.x";
            for (var a = 0; a < 4; a++)
                sb.AppendLine(a < n
                    ? $"    float4 B{a} = float4({string.Join(", ", Enumerable.Range(0, 4).Select(b => Below(a, b)))});"
                    : $"    float4 B{a} = float4(0.0);");
        }
        else
            for (var a = 0; a < 4; a++) sb.AppendLine($"    float4 B{a} = float4(0.0);");
        if (overrides && cycles)
        {
            sb.AppendLine($"    if ({string.Join(" + ", pairs.Select(p => $"o{p.I}{p.J}"))} > 0.5) {{");
            for (var round = 0; round < pairs.Length; round++)
            {
                sb.AppendLine("        {");
                sb.AppendLine("            float m = -1.0;");
                foreach (var (i, j) in pairs) sb.AppendLine($"            m = max(m, o{i}{j} > 0.5 ? r{i}{j}.z : -1.0);");
                sb.AppendLine("            if (m >= 0.0) {");
                sb.AppendLine("                float4 u = float4(0.0);");
                sb.AppendLine("                float4 v = float4(0.0);");
                foreach (var (i, j) in pairs)
                {
                    sb.AppendLine($"                float s{i}{j} = o{i}{j} > 0.5 && abs(r{i}{j}.z - m) < 0.5 ? 1.0 : 0.0;");
                    sb.AppendLine($"                o{i}{j} -= s{i}{j};");
                    sb.AppendLine($"                u += s{i}{j} * (r{i}{j}.x > 0.5 ? {Unit[j]} : {Unit[i]});");
                    sb.AppendLine($"                v += s{i}{j} * (r{i}{j}.x > 0.5 ? {Unit[i]} : {Unit[j]});");
                }
                sb.AppendLine("                float4 bu = float4(dot(B0, u), dot(B1, u), dot(B2, u), dot(B3, u));");
                sb.AppendLine("                if (dot(v, bu) < 0.5) {");
                sb.AppendLine("                    float4 X = max(u, bu);");
                sb.AppendLine("                    float4 Y = max(v, v.x * B0 + v.y * B1 + v.z * B2 + v.w * B3);");
                for (var a = 0; a < n; a++) sb.AppendLine($"                    B{a} = max(B{a}, X.{Comp[a]} * Y);");
                sb.AppendLine("                }");
                sb.AppendLine("            }");
                sb.AppendLine("        }");
            }
            sb.AppendLine("    }");
        }
        sb.AppendLine("    float4 key0 = wins * 8.0 + float4(0.0, 1.0, 2.0, 3.0);");
        sb.AppendLine("    float4 placed = float4(0.0);");
        sb.AppendLine("    float4 pos = float4(0.0);");
        for (var k = 0; k < n; k++)
        {
            sb.AppendLine("    {");
            sb.AppendLine("        float4 U = pv * (1.0 - placed);");
            sb.AppendLine("        float4 blocked = U.x * B0 + U.y * B1 + U.z * B2 + U.w * B3;");
            sb.AppendLine("        float4 ready = U * step(blocked, float4(0.5));");
            sb.AppendLine("        float4 key = mix(float4(1000000.0), key0, ready);");
            sb.AppendLine("        float mn = min(min(key.x, key.y), min(key.z, key.w));");
            sb.AppendLine("        float4 one = ready * step(abs(key - mn), float4(0.25));");
            sb.AppendLine($"        pos += one * {k}.0;");
            sb.AppendLine("        placed += one;");
            sb.AppendLine("    }");
        }
        sb.AppendLine("    return pos;");
        sb.AppendLine("}");
    }

    /// <summary>Order function without the cycle resolution, for stacks whose strips carry no override cycle.</summary>
    private const string NoCycleOrder = "orderN";

    /// <summary>Order function of stack <paramref name="site"/> (<see cref="ShaderVariant.CycleSites"/>).</summary>
    private static string OrderOf(ShaderVariant v, int site) => v.Overrides && v.OverrideCycles && !v.CyclesAt(site) ? NoCycleOrder : "order";

    /// <summary>The stacks the program resolves (<see cref="ShaderVariant.CycleSites"/> numbering).</summary>
    private static IEnumerable<int> Sites(int n, bool shadow, int[][] rs, int[][] cs, bool[] casters)
    {
        yield return ShaderVariant.MainSite;
        if (!shadow) yield break;
        for (var c = 0; c < n; c++)
            if (casters[c])
                foreach (var s in cs[c]) yield return ShaderVariant.CasterSite(c, s);
        for (var r = 0; r < n; r++)
            foreach (var t in rs[r].Where(t => t != 1))
                for (var c = 0; c < n; c++)
                    if (c != r && casters[c])
                        foreach (var s in cs[c]) yield return ShaderVariant.LitSite(r, t, c, s);
    }

    private static readonly string[] Slot = ["m", "z", "p"];
    private static readonly int[] AllSlots = [0, 1, 2];
    private static readonly int[] NearestSlot = [1];

    /// <summary>Slots a set evaluates: the nearest strip, and its neighbours ±1 unless their contribution is always zero.</summary>
    private static int[] Slots(bool neighbours) => neighbours ? AllSlots : NearestSlot;
    private static readonly string[] SlotOffset = ["- 1.0", "", "+ 1.0"];

    /// <summary>Distinct bound sources of a set's cycle (slot −1 = no image: transparent).</summary>
    private static int[] CycleSources(SetSlot set) => set.Sources.Where(j => j >= 0).Distinct().Order().ToArray();

    /// <summary>Selects <c>value(j)</c> for source slot <paramref name="slot"/> among <paramref name="sources"/>, else <paramref name="none"/>.</summary>
    private static string Pick(string slot, IEnumerable<int> sources, Func<int, string> value, string none) =>
        sources.Reverse().Aggregate(none, (rest, j) => $"({slot} == {j}.0 ? {value(j)} : {rest})");

    private static void AppendMain(StringBuilder sb, SetSlot[] sets, ShaderVariant v, bool shadow, int[][] rs, int[][] cs, bool[] casters)
    {
        var sources = v.Sources;
        var n = sets.Length;
        sb.AppendLine("half4 main(float2 xy) {");
        sb.AppendLine("    float2 d = xy + uTile;");
        // A source's linear colour at d is the same for every strip that shows it: once per source.
        foreach (var j in sources) sb.AppendLine($"    float4 SL{j} = lin{j}(d);");
        for (var i = 0; i < n; i++)
        {
            sb.AppendLine($"    float2 G{i} = geo{i}(d);");
            sb.AppendLine($"    float n{i} = floor(G{i}.x / uSetA{i}.z + 0.5);");
            foreach (var s in rs[i]) sb.AppendLine($"    float k{i}{Slot[s]} = ramp(sd{i}(G{i}, n{i} {SlotOffset[s]}));");
            sb.AppendLine($"    float pr{i} = k{i}z > {Presence} ? 1.0 : 0.0;");
            foreach (var s in rs[i]) sb.AppendLine($"    float4 C{i}{Slot[s]} = float4(0.0);");
            sb.AppendLine($"    if (pr{i} > 0.0) {{");
            sb.AppendLine($"        float sum = {string.Join(" + ", rs[i].Select(s => $"k{i}{Slot[s]}"))};");
            sb.AppendLine("        float norm = sum > 1.0 ? 1.0 / sum : 1.0;");
            foreach (var s in rs[i])
                sb.AppendLine($"        if (k{i}{Slot[s]} > 0.0) {{ float sc = src{i}(n{i} {SlotOffset[s]}); C{i}{Slot[s]} = {Pick("sc", CycleSources(sets[i]), j => $"SL{j}", "float4(0.0)")} * (k{i}{Slot[s]} * norm); }}");
            sb.AppendLine("    }");
        }
        if (n == 0)
        {
            sb.AppendLine("    float4 o = uBg;");
        }
        else
        {
            var pairs = Pairs(n).ToArray();
            foreach (var (i, j) in pairs)
            {
                sb.AppendLine($"    float3 P{i}{j} = float3(0.0);");
                sb.AppendLine($"    if (pr{i} * pr{j} > 0.0) {{ P{i}{j} = rel{i}_{j}(n{i}, n{j}); }}");
            }
            var pv = $"float4({string.Join(", ", Enumerable.Range(0, 4).Select(i => i < n ? $"pr{i}" : "0.0"))})";
            if (shadow) AppendShadow(sb, sets, pairs, rs, cs, casters, v);
            sb.AppendLine(n >= 2
                ? $"    float4 pos = {OrderOf(v, ShaderVariant.MainSite)}({pv}, {string.Join(", ", pairs.Select(p => $"P{p.I}{p.J}"))});"
                : "    float4 pos = float4(0.0);");
            sb.AppendLine("    float4 o = uBg;");
            for (var i = 0; i < n; i++) sb.AppendLine($"    float4 L{i} = {string.Join(" + ", rs[i].Select(s => $"C{i}{Slot[s]}"))};");
            for (var k = 0; k < n; k++)
            {
                var sel = string.Join(" + ", Enumerable.Range(0, n).Select(i => $"(pr{i} > 0.0 && pos.{Comp[i]} == {k}.0 ? L{i} : float4(0.0))"));
                sb.AppendLine($"    {{ float4 c = {sel}; o = c + o * (1.0 - c.a); }}");
            }
        }
        sb.AppendLine("    float a = clamp(o.a, 0.0, 1.0);");
        sb.AppendLine("    float4 r = float4(0.0);");
        sb.AppendLine("    if (a > 0.0) { r = float4(toEnc(o.rgb / a) * a, a); }");
        sb.AppendLine("    return half4(r);");
        sb.AppendLine("}");
    }

    /// <summary>Casters, their relations to the other sets' strips, and the lit factor of every contribution.</summary>
    private static void AppendShadow(StringBuilder sb, SetSlot[] sets, (int I, int J)[] pairs, int[][] rs, int[][] cs, bool[] casters, ShaderVariant v)
    {
        var n = sets.Length;
        var opaque = v.OpaqueSources;
        // Relation of (strip a of slot i, strip b of slot j) as seen with the lower slot first.
        string Rel(int i, string a, int j, string b) => i < j ? $"rel{i}_{j}({a}, {b})" : $"rel{j}_{i}({b}, {a})";

        // Blurred caster alpha (mean of 4 taps at q ± radius / 2) depends on the shadow shape and the source only: once per
        // (shape, source). Sets whose limited shapes have the same float uniforms share the taps of the first such set.
        var group = new int[n];
        for (var c = 0; c < n; c++)
        {
            group[c] = c;
            for (var g = 0; g < c; g++)
                if (casters[g] && SameShape(sets[g].Shadow, sets[c].Shadow)) { group[c] = g; break; }
        }
        for (var g = 0; g < n; g++)
        {
            if (!casters[g] || group[g] != g) continue;
            var used = Enumerable.Range(0, n).Where(c => casters[c] && group[c] == g).SelectMany(c => CycleSources(sets[c])).Distinct().Order().ToArray();
            if (used.Any(j => (opaque >> j & 1) == 0)) sb.AppendLine($"    float hr{g} = 0.5 * uShd{g}.z;");
            foreach (var j in used)
            {
                var q = $"(d - uShd{g}.xy)";
                sb.AppendLine((opaque >> j & 1) != 0
                    ? $"    float TA{g}_{j} = 1.0;"
                    : $"    float TA{g}_{j} = uShd{g}.z <= 0.0 ? alpha{j}({q}) : 0.25 * (alpha{j}({q} + float2(-hr{g}, -hr{g})) + alpha{j}({q} + float2(hr{g}, -hr{g})) + alpha{j}({q} + float2(-hr{g}, hr{g})) + alpha{j}({q} + float2(hr{g}, hr{g})));");
            }
        }
        for (var c = 0; c < n; c++)
        {
            if (!casters[c]) continue;
            var others = Enumerable.Range(0, n).Where(r => r != c).ToArray();
            sb.AppendLine($"    float2 q{c} = d - uShd{c}.xy;");
            sb.AppendLine($"    float hh{c} = 0.0;");
            foreach (var s in cs[c])
            {
                sb.AppendLine($"    float M{c}{Slot[s]} = 0.0;");
                foreach (var j in others) sb.AppendLine($"    float3 Q{c}{Slot[s]}_{j} = float3(0.0);");
            }
            sb.AppendLine($"    if ({string.Join(" + ", others.Select(r => $"pr{r}"))} > 0.0) {{");
            sb.AppendLine($"        float2 H = geo{c}(q{c});");
            sb.AppendLine($"        float h = floor(H.x / uSetA{c}.z + 0.5);");
            sb.AppendLine($"        hh{c} = h;");
            foreach (var s in cs[c])
            {
                var m = $"h {SlotOffset[s]}";
                sb.AppendLine($"        {{ float rr = clamp(sd{c}(H, {m}) / uShd{c}.w + 0.5, 0.0, 1.0);");
                sb.AppendLine("          if (rr > 0.0) {");
                sb.AppendLine($"            float sc = src{c}({m});");
                sb.AppendLine($"            float al = {Pick("sc", CycleSources(sets[c]), j => $"TA{group[c]}_{j}", "0.0")};");
                sb.AppendLine($"            M{c}{Slot[s]} = uOpacity * rr * al;");
                sb.AppendLine($"            if (M{c}{Slot[s]} > 0.0) {{");
                foreach (var j in others)
                    sb.AppendLine($"              if (pr{j} > 0.0) {{ Q{c}{Slot[s]}_{j} = {Rel(c, m, j, $"n{j}")}; }}");
                sb.AppendLine("            }");
                sb.AppendLine("          }");
                sb.AppendLine("        }");
            }
            sb.AppendLine("    }");
        }

        // Neighbour receivers (slots m, p): their relation to the other sets' primaries.
        for (var r = 0; r < n; r++)
            foreach (var t in rs[r].Where(t => t != 1))
            {
                var others = Enumerable.Range(0, n).Where(j => j != r).ToArray();
                foreach (var j in others) sb.AppendLine($"    float3 N{r}{Slot[t]}_{j} = float3(0.0);");
                sb.AppendLine($"    if (k{r}{Slot[t]} > 0.0) {{");
                foreach (var j in others)
                    sb.AppendLine($"        if (pr{j} > 0.0) {{ N{r}{Slot[t]}_{j} = {Rel(r, $"n{r} {SlotOffset[t]}", j, $"n{j}")}; }}");
                sb.AppendLine("    }");
            }

        // A receiver on its primary strip leaves the stack of the other primaries and the caster strip: one order per
        // caster strip serves every receiver set.
        for (var c = 0; c < n; c++)
            foreach (var s in casters[c] ? cs[c] : [])
            {
                var pv = $"float4({string.Join(", ", Enumerable.Range(0, 4).Select(i => i >= n ? "0.0" : i == c ? "1.0" : $"pr{i}"))})";
                var rels = string.Join(", ", pairs.Select(p => p.I == c || p.J == c ? $"Q{c}{Slot[s]}_{(p.I == c ? p.J : p.I)}" : $"P{p.I}{p.J}"));
                sb.AppendLine($"    float4 S{c}{Slot[s]} = float4(0.0);");
                sb.AppendLine($"    if (M{c}{Slot[s]} > 0.0) {{ S{c}{Slot[s]} = {OrderOf(v, ShaderVariant.CasterSite(c, s))}({pv}, {rels}); }}");
            }

        // Lit factor per contribution: casters in set order, strips ascending (the reference's product order).
        for (var r = 0; r < n; r++)
            foreach (var t in rs[r])
            {
                var lit = $"lit{r}{Slot[t]}";
                sb.AppendLine($"    float {lit} = 1.0;");
                sb.AppendLine($"    if (k{r}{Slot[t]} > 0.0) {{");
                for (var c = 0; c < n; c++)
                {
                    if (c == r || !casters[c]) continue;
                    foreach (var s in cs[c])
                    {
                        var mask = $"M{c}{Slot[s]}";
                        if (t == 1)
                        {
                            sb.AppendLine($"        if ({mask} > 0.0 && S{c}{Slot[s]}.{Comp[c]} > S{c}{Slot[s]}.{Comp[r]}) {{ {lit} *= 1.0 - {mask}; }}");
                            continue;
                        }
                        // stack: primaries of the other present sets, caster c (strip hh + s), receiver r (strip n + t)
                        var pv = $"float4({string.Join(", ", Enumerable.Range(0, 4).Select(i => i >= n ? "0.0" : i == c || i == r ? "1.0" : $"pr{i}"))})";
                        string RelOf(int i, int j)
                        {
                            if (i != c && j != c && i != r && j != r) return $"P{i}{j}";
                            if (i == c || j == c)
                            {
                                var other = i == c ? j : i;
                                if (other != r) return $"Q{c}{Slot[s]}_{other}";
                                return Rel(c, $"hh{c} {SlotOffset[s]}", r, $"n{r} {SlotOffset[t]}");
                            }
                            return $"N{r}{Slot[t]}_{(i == r ? j : i)}";
                        }
                        var rels = string.Join(", ", pairs.Select(p => RelOf(p.I, p.J)));
                        sb.AppendLine($"        if ({mask} > 0.0) {{");
                        sb.AppendLine($"            float4 sp = {OrderOf(v, ShaderVariant.LitSite(r, t, c, s))}({pv}, {rels});");
                        sb.AppendLine($"            if (sp.{Comp[c]} > sp.{Comp[r]}) {{ {lit} *= 1.0 - {mask}; }}");
                        sb.AppendLine("        }");
                    }
                }
                sb.AppendLine($"        C{r}{Slot[t]} = float4(C{r}{Slot[t]}.rgb * {lit}, C{r}{Slot[t]}.a);");
                sb.AppendLine("    }");
            }
    }

    private static bool SameShape(ShadowShape a, ShadowShape b) =>
        (float)a.OffsetX == (float)b.OffsetX && (float)a.OffsetY == (float)b.OffsetY && (float)a.Radius == (float)b.Radius;

    private static string F(double v)
    {
        var s = v.ToString("R", CultureInfo.InvariantCulture);
        if (!s.Contains('.') && !s.Contains('E')) s += ".0";
        return s.Replace("E", "e");
    }
}
