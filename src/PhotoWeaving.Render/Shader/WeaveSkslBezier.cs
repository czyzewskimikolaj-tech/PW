using System.Text;
using PhotoWeaving.Core.Weave;

namespace PhotoWeaving.Render.Shader;

/// <summary>
/// Mixed stack of regular sets and single Bézier strips for pixels whose atlas slot 0 holds
/// a strip. Items: variant set slots 0 .. n − 1, then atlas slots (list order). Each stack runs
/// <see cref="WeaveOrder.Resolve"/> generically: list edges between Bézier layers, overrides newest first with transitive
/// closure (skipped when they close a cycle), Kahn's algorithm by pairs won, ties by rank (set position, then list).
/// Absent items contribute exact identities, so every variant containing a pixel renders the same bytes.
/// </summary>
internal static partial class WeaveSksl
{
    private static void AppendBezierRelation(StringBuilder sb, int i, int position)
    {
        var tile = OrderMap.BezierTile(position);
        var guard = OrderMap.BezierGuard(position, GuardLine.XBefore);
        var size = OrderMap.SetTileSize;
        sb.AppendLine($$"""
            float3 relB{{i}}(float a, float L) {
                float ea = a - (uSetR{{i}}.y - 1.0);
                float2 t = ea >= 1.0 && ea <= {{size}}.0 ? float2({{tile.X}}.0 + mod(a, {{size}}.0), {{tile.Y}}.0 + L) : float2(L, {{guard.Y}}.0 + (ea < 1.0 ? 0.0 : 1.0));
                return decodeOrder(uOrder.eval(t + 0.5));
            }
            """);
    }

    private sealed record StackItem(string Presence, string? Strip);

    /// <summary>Emits positions <c>{nm}pos{a}</c> of the stack's items (declared by the caller).</summary>
    private static void AppendStack(StringBuilder sb, string nm, StackItem[] items, int n, int[] positions, bool overrides)
    {
        var N = items.Length;
        for (var a = 0; a < N; a++) sb.AppendLine($"    float {nm}p{a} = {items[a].Presence};");
        bool IsSlot(int a) => a >= n;
        var pairs = new List<(int A, int B)>();
        for (var a = 0; a < N; a++)
            for (var b = a + 1; b < N; b++)
            {
                if (IsSlot(a)) continue;
                pairs.Add((a, b));
                var call = IsSlot(b) ? $"relB{a}({items[a].Strip}, bid{b - n} - 1.0)" : $"rel{a}_{b}({items[a].Strip}, {items[b].Strip})";
                sb.AppendLine($"    float3 {nm}r{a}_{b} = float3(0.0); if ({nm}p{a} * {nm}p{b} > 0.0) {{ {nm}r{a}_{b} = {call}; }}");
            }
        // T(a over b)
        string T(int a, int b) => IsSlot(a) && IsSlot(b) ? (a > b ? "1.0" : "0.0") : a < b ? $"{nm}r{a}_{b}.x" : $"(1.0 - {nm}r{b}_{a}.x)";
        for (var a = 0; a < N; a++)
        {
            var terms = Enumerable.Range(0, N).Where(b => b != a).Select(b => $"{nm}p{b} * {T(a, b)}").ToArray();
            sb.AppendLine($"    float {nm}w{a} = {nm}p{a} * ({(terms.Length == 0 ? "0.0" : string.Join(" + ", terms))});");
        }
        for (var a = 0; a < N; a++)
            for (var b = 0; b < N; b++)
                if (a != b)
                    sb.AppendLine($"    float {nm}B{a}_{b} = {(IsSlot(a) && IsSlot(b) && a < b ? $"{nm}p{a} * {nm}p{b}" : "0.0")};");
        if (overrides && pairs.Count > 0)
        {
            foreach (var (a, b) in pairs) sb.AppendLine($"    float {nm}o{a}_{b} = {nm}p{a} * {nm}p{b} * {nm}r{a}_{b}.y;");
            sb.AppendLine($"    if ({string.Join(" + ", pairs.Select(p => $"{nm}o{p.A}_{p.B}"))} > 0.5) {{");
            for (var round = 0; round < pairs.Count; round++)
            {
                sb.AppendLine("      { float m = -1.0;");
                foreach (var (a, b) in pairs) sb.AppendLine($"        m = max(m, {nm}o{a}_{b} > 0.5 ? {nm}r{a}_{b}.z : -1.0);");
                sb.AppendLine("        if (m >= 0.0) {");
                for (var x = 0; x < N; x++) sb.AppendLine($"          float bt{x} = 0.0; float tp{x} = 0.0;");
                foreach (var (a, b) in pairs)
                {
                    sb.AppendLine($"          {{ float s = {nm}o{a}_{b} > 0.5 && abs({nm}r{a}_{b}.z - m) < 0.5 ? 1.0 : 0.0; {nm}o{a}_{b} -= s;");
                    sb.AppendLine($"            float up = {nm}r{a}_{b}.x > 0.5 ? s : 0.0; float dn = s - up;");
                    sb.AppendLine($"            tp{a} += up; bt{b} += up; tp{b} += dn; bt{a} += dn; }}");
                }
                var cr = new List<string>();
                for (var x = 0; x < N; x++)
                    for (var y = 0; y < N; y++)
                        if (x != y) cr.Add($"tp{x} * {nm}B{x}_{y} * bt{y}");
                sb.AppendLine($"          if ({string.Join(" + ", cr)} < 0.5) {{");
                for (var x = 0; x < N; x++)
                {
                    var bx = string.Join(" + ", Enumerable.Range(0, N).Where(y => y != x).Select(y => $"{nm}B{x}_{y} * bt{y}"));
                    var ty = string.Join(" + ", Enumerable.Range(0, N).Where(y => y != x).Select(y => $"tp{y} * {nm}B{y}_{x}"));
                    sb.AppendLine($"            float X{x} = max(bt{x}, {bx}); float Y{x} = max(tp{x}, {ty});");
                }
                for (var x = 0; x < N; x++)
                    for (var y = 0; y < N; y++)
                        if (x != y) sb.AppendLine($"            {nm}B{x}_{y} = max({nm}B{x}_{y}, X{x} * Y{y});");
                sb.AppendLine("          }");
                sb.AppendLine("        }");
                sb.AppendLine("      }");
            }
            sb.AppendLine("    }");
        }
        for (var a = 0; a < N; a++) sb.AppendLine($"    float {nm}l{a} = 0.0; {nm}pos{a} = 0.0;");
        for (var k = 0; k < N; k++)
        {
            sb.AppendLine("    {");
            for (var a = 0; a < N; a++) sb.AppendLine($"      float U{a} = {nm}p{a} * (1.0 - {nm}l{a});");
            for (var a = 0; a < N; a++)
            {
                var blk = string.Join(" + ", Enumerable.Range(0, N).Where(u => u != a).Select(u => $"U{u} * {nm}B{u}_{a}"));
                sb.AppendLine($"      float K{a} = U{a} > 0.5 && {(blk.Length == 0 ? "0.0" : blk)} < 0.5 ? {nm}w{a} * 256.0 + {positions[a]}.0 : 1000000.0;");
            }
            var mn = Enumerable.Range(1, N - 1).Aggregate("K0", (acc, a) => $"min({acc}, K{a})");
            sb.AppendLine($"      float mn = {mn};");
            for (var a = 0; a < N; a++)
                sb.AppendLine($"      if (K{a} < 999999.0 && abs(K{a} - mn) < 0.25) {{ {nm}pos{a} = {k}.0; {nm}l{a} = 1.0; }}");
            sb.AppendLine("    }");
        }
    }

    private static void AppendMixed(StringBuilder sb, ShaderScene scene, SetSlot[] sets, ShaderVariant v, int[][] rs, int[][] cs)
    {
        var n = sets.Length;
        var B = v.BezierLayers;
        var N = n + B;
        var beziers = (v.Beziers ?? Core.Collections.ValueList<int>.Empty).ToArray();
        var bezSources = beziers.Select(L => scene.Beziers[L].Source).Where(j => j >= 0).Distinct().Order().ToArray();
        var shadow = v.BezierShadow;
        var setCaster = sets.Select(s => shadow && v.Shadow && (v.Casters >> s.Position & 1) != 0).ToArray();
        var overrides = scene.HasOverrides;
        var ranks = sets.Select(s => s.Position).Concat(Enumerable.Range(0, B).Select(k => 4 + k)).ToArray();

        sb.AppendLine("float4 mixed(float2 xy) {");
        sb.AppendLine("    float2 d = xy + uTile;");
        foreach (var j in v.Sources) sb.AppendLine($"    float4 SL{j} = lin{j}(d);");
        for (var i = 0; i < n; i++)
        {
            sb.AppendLine($"    float2 G{i} = geo{i}(d);");
            sb.AppendLine($"    float n{i} = floor(G{i}.x / uSetA{i}.z + 0.5);");
            foreach (var s in rs[i]) sb.AppendLine($"    float k{i}{Slot[s]} = ramp(sd{i}(G{i}, n{i} {SlotOffset[s]}));");
            sb.AppendLine($"    float pr{i} = k{i}z > {Presence} ? 1.0 : 0.0;");
            foreach (var s in rs[i]) sb.AppendLine($"    float4 C{i}{Slot[s]} = float4(0.0); float LT{i}{Slot[s]} = 1.0;");
            sb.AppendLine($"    if (pr{i} > 0.0) {{");
            sb.AppendLine($"        float sum = {string.Join(" + ", rs[i].Select(s => $"k{i}{Slot[s]}"))};");
            sb.AppendLine("        float norm = sum > 1.0 ? 1.0 / sum : 1.0;");
            foreach (var s in rs[i])
                sb.AppendLine($"        if (k{i}{Slot[s]} > 0.0) {{ float sc = src{i}(n{i} {SlotOffset[s]}); C{i}{Slot[s]} = {Pick("sc", CycleSources(sets[i]), j => $"SL{j}", "float4(0.0)")} * (k{i}{Slot[s]} * norm); }}");
            sb.AppendLine("    }");
        }
        for (var k = 0; k < B; k++)
        {
            sb.AppendLine($"    float2 bo{k} = float2(mod({k}.0, uBzA.x), floor({k}.0 / uBzA.x)) * uBzA.y + xy;");
            sb.AppendLine($"    half4 bi{k} = uBzI.eval(bo{k});");
            sb.AppendLine($"    float bid{k} = dec8(bi{k}.r);");
            sb.AppendLine($"    float bu{k} = (dec8(bi{k}.g) * 256.0 + dec8(bi{k}.b)) / 65535.0;");
            sb.AppendLine($"    float bk{k} = 0.0; float bpr{k} = 0.0; float bj{k} = -1.0; float4 bs{k} = float4(0.0); float LB{k} = 1.0;");
            sb.AppendLine($"    if (bid{k} > 0.0) {{");
            sb.AppendLine($"        half4 bd = uBzD.eval(bo{k});");
            sb.AppendLine("        float sd = (dec8(bd.r) * 65536.0 + dec8(bd.g) * 256.0 + dec8(bd.b) - 8388608.0) / 256.0;");
            sb.AppendLine($"        bk{k} = ramp(sd); bpr{k} = bk{k} > {Presence} ? 1.0 : 0.0;");
            for (var b = 0; b < beziers.Length; b++)
                sb.AppendLine($"        if (bid{k} == {beziers[b] + 1}.0) {{ bj{k} = {scene.Beziers[beziers[b]].Source}.0; bs{k} = uBz{b}; }}");
            sb.AppendLine("    }");
            sb.AppendLine($"    float4 BC{k} = float4(0.0);");
            sb.AppendLine($"    if (bpr{k} > 0.0) {{ BC{k} = {Pick($"bj{k}", bezSources, j => $"SL{j}", "float4(0.0)")} * bk{k}; }}");
        }

        if (shadow)
        {
            var opaque = v.OpaqueSources;
            for (var c = 0; c < n; c++)
            {
                if (!setCaster[c]) continue;
                sb.AppendLine($"    float2 q{c} = d - uShd{c}.xy;");
                sb.AppendLine($"    float2 H{c} = geo{c}(q{c});");
                sb.AppendLine($"    float h{c} = floor(H{c}.x / uSetA{c}.z + 0.5);");
                sb.AppendLine($"    float hr{c} = 0.5 * uShd{c}.z;");
                foreach (var j in CycleSources(sets[c]))
                {
                    var q = $"q{c}";
                    sb.AppendLine((opaque >> j & 1) != 0
                        ? $"    float TA{c}_{j} = 1.0;"
                        : $"    float TA{c}_{j} = uShd{c}.z <= 0.0 ? alpha{j}({q}) : 0.25 * (alpha{j}({q} + float2(-hr{c}, -hr{c})) + alpha{j}({q} + float2(hr{c}, -hr{c})) + alpha{j}({q} + float2(-hr{c}, hr{c})) + alpha{j}({q} + float2(hr{c}, hr{c})));");
                }
                foreach (var s in cs[c])
                {
                    sb.AppendLine($"    float M{c}{Slot[s]} = 0.0;");
                    sb.AppendLine($"    {{ float rr = clamp(sd{c}(H{c}, h{c} {SlotOffset[s]}) / uShd{c}.w + 0.5, 0.0, 1.0);");
                    sb.AppendLine($"      if (rr > 0.0) {{ float sc = src{c}(h{c} {SlotOffset[s]}); M{c}{Slot[s]} = uOpacity * rr * {Pick("sc", CycleSources(sets[c]), j => $"TA{c}_{j}", "0.0")}; }} }}");
                }
            }
            for (var k = 0; k < B; k++)
            {
                string A(string q) => Pick($"bj{k}", bezSources, j => $"alpha{j}({q})", "0.0");
                sb.AppendLine($"    float MB{k} = 0.0;");
                sb.AppendLine($"    if (bu{k} > 0.0) {{");
                sb.AppendLine($"        float2 q = d - bs{k}.xy; float hr = 0.5 * bs{k}.z;");
                sb.AppendLine($"        float al = bs{k}.z <= 0.0 ? {A("q")} : 0.25 * ({A("q + float2(-hr, -hr)")} + {A("q + float2(hr, -hr)")} + {A("q + float2(-hr, hr)")} + {A("q + float2(hr, hr)")});");
                sb.AppendLine($"        MB{k} = uOpacity * bu{k} * al;");
                sb.AppendLine("    }");
            }

            var stackId = 0;
            StackItem[] Items(Func<int, StackItem?> setOverride, int forcedSlot)
            {
                var items = new StackItem[N];
                for (var i = 0; i < n; i++) items[i] = setOverride(i) ?? new StackItem($"pr{i}", $"n{i}");
                for (var k = 0; k < B; k++) items[n + k] = new StackItem(k == forcedSlot ? "1.0" : $"bpr{k}", null);
                return items;
            }
            void Stack(StackItem[] items, Action<string> use)
            {
                var nm = $"s{stackId++}";
                for (var a = 0; a < N; a++) sb.AppendLine($"        float {nm}pos{a};");
                sb.AppendLine("        {");
                AppendStack(sb, nm, items, n, ranks, overrides);
                sb.AppendLine("        }");
                use(nm);
            }

            for (var c = 0; c < n; c++)
            {
                if (!setCaster[c]) continue;
                foreach (var s in cs[c])
                {
                    var m = $"M{c}{Slot[s]}";
                    var strip = $"h{c} {SlotOffset[s]}";
                    sb.AppendLine($"    if ({m} > 0.0) {{");
                    Stack(Items(i => i == c ? new StackItem("1.0", strip) : null, -1), nm =>
                    {
                        for (var i = 0; i < n; i++)
                            if (i != c) sb.AppendLine($"        if ({nm}pos{c} > {nm}pos{i}) {{ LT{i}z *= 1.0 - {m}; }}");
                        for (var k = 0; k < B; k++)
                            sb.AppendLine($"        if (bpr{k} > 0.0 && {nm}pos{c} > {nm}pos{n + k}) {{ LB{k} *= 1.0 - {m}; }}");
                    });
                    for (var i = 0; i < n; i++)
                    {
                        if (i == c) continue;
                        foreach (var t in rs[i].Where(t => t != 1))
                        {
                            sb.AppendLine($"      if (pr{i} > 0.0 && k{i}{Slot[t]} > 0.0) {{");
                            var ii = i;
                            Stack(Items(x => x == c ? new StackItem("1.0", strip) : x == ii ? new StackItem("1.0", $"n{ii} {SlotOffset[t]}") : null, -1),
                                nm => sb.AppendLine($"        if ({nm}pos{c} > {nm}pos{ii}) {{ LT{ii}{Slot[t]} *= 1.0 - {m}; }}"));
                            sb.AppendLine("      }");
                        }
                    }
                    sb.AppendLine("    }");
                }
            }
            for (var c = 0; c < B; c++)
            {
                var m = $"MB{c}";
                sb.AppendLine($"    if ({m} > 0.0) {{");
                for (var k = 0; k < c; k++) sb.AppendLine($"        LB{k} *= 1.0 - {m};");
                if (n > 0)
                {
                    var cc = c;
                    Stack(Items(_ => null, c), nm =>
                    {
                        for (var i = 0; i < n; i++) sb.AppendLine($"        if ({nm}pos{n + cc} > {nm}pos{i}) {{ LT{i}z *= 1.0 - {m}; }}");
                    });
                    for (var i = 0; i < n; i++)
                        foreach (var t in rs[i].Where(t => t != 1))
                        {
                            sb.AppendLine($"      if (pr{i} > 0.0 && k{i}{Slot[t]} > 0.0) {{");
                            var ii = i;
                            Stack(Items(x => x == ii ? new StackItem("1.0", $"n{ii} {SlotOffset[t]}") : null, c),
                                nm => sb.AppendLine($"        if ({nm}pos{n + cc} > {nm}pos{ii}) {{ LT{ii}{Slot[t]} *= 1.0 - {m}; }}"));
                            sb.AppendLine("      }");
                        }
                }
                sb.AppendLine("    }");
            }
        }

        for (var a = 0; a < N; a++) sb.AppendLine($"    float mpos{a};");
        sb.AppendLine("    {");
        AppendStack(sb, "m", Items0(), n, ranks, overrides);
        sb.AppendLine("    }");
        sb.AppendLine("    float4 o = uBg;");
        for (var i = 0; i < n; i++)
            sb.AppendLine($"    float4 L{i} = {string.Join(" + ", rs[i].Select(s => $"float4(C{i}{Slot[s]}.rgb * LT{i}{Slot[s]}, C{i}{Slot[s]}.a)"))};");
        for (var k = 0; k < B; k++) sb.AppendLine($"    float4 L{n + k} = float4(BC{k}.rgb * LB{k}, BC{k}.a);");
        string Pres(int a) => a < n ? $"pr{a}" : $"bpr{a - n}";
        for (var k = 0; k < N; k++)
        {
            var sel = string.Join(" + ", Enumerable.Range(0, N).Select(a => $"({Pres(a)} > 0.0 && mpos{a} == {k}.0 ? L{a} : float4(0.0))"));
            sb.AppendLine($"    {{ float4 c = {sel}; o = c + o * (1.0 - c.a); }}");
        }
        sb.AppendLine("    float a = clamp(o.a, 0.0, 1.0);");
        sb.AppendLine("    float4 r = float4(0.0);");
        sb.AppendLine("    if (a > 0.0) { r = float4(toEnc(o.rgb / a) * a, a); }");
        sb.AppendLine("    return r;");
        sb.AppendLine("}");

        StackItem[] Items0()
        {
            var items = new StackItem[N];
            for (var i = 0; i < n; i++) items[i] = new StackItem($"pr{i}", $"n{i}");
            for (var k = 0; k < B; k++) items[n + k] = new StackItem($"bpr{k}", null);
            return items;
        }
    }
}
