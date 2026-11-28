using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json.Nodes;
using SkiaSharp;

namespace G0;

public static class SelfTest
{
    public static readonly (string name, int w, int h)[] TableCanvases =
    [
        ("150Mpx-far-corner", 14142, 10607),
        ("side30000-far-corner", 30000, 5000),
    ];

    static bool _quick;

    public static int Run(string outDir, bool quick = false)
    {
        _quick = quick;
        var sw = Stopwatch.StartNew();
        var o = new JsonObject { ["mode"] = "selftest" };
        bool ok = true;

        var tables = new JsonArray();
        foreach (var (name, w, h) in TableCanvases)
        {
            var r = TableCase(name, w, h, 1024, info => SKSurface.Create(info)!, "cpu");
            ok &= r["ok"]!.GetValue<bool>();
            tables.Add(r);
            Program.Log($"table {name}: {r["maxErrPx"]}");
        }
        o["tables24"] = tables;

        var s16 = Src16();
        ok &= s16["ok"]!.GetValue<bool>();
        o["src16f32"] = s16;
        Program.Log("src16");

        var proxies = Enumerable.Range(0, 4).Select(i => Scene.MakeProxy(i)).ToArray();
        var seams = new JsonArray();
        foreach (var (name, w, h) in TableCanvases)
            foreach (bool f32 in new[] { false, true })
            {
                var r = Seams(name, w, h, proxies, f32);
                ok &= r["ok"]!.GetValue<bool>();
                seams.Add(r);
                Program.Log($"seams {name} f32={f32}: {r["diffBytes"]} ({r["wholeMs"]} / {r["tilesMs"]} ms)");
            }
        o["seams"] = seams;

        o["patterns"] = Patterns(proxies, Path.Combine(outDir, "patterns"));

        var de = Ciede2000Reference();
        ok &= de["ok"]!.GetValue<bool>();
        o["ciede2000Reference"] = de;
        Program.Log($"ciede2000 reference: max err {de["maxErr"]}");
        var perTile = new JsonArray();
        foreach (bool opaque in new[] { false, true })
            foreach (bool f32 in new[] { false, true })
            {
                var r = PerTileCase(opaque, f32);
                ok &= r["ok"]!.GetValue<bool>();
                perTile.Add(r);
                Program.Log($"per-tile shader opaque={opaque} f32={f32}: {r["diffBytes"]} bytes differ, tiles by layers {r["tilesByLayers"]!.ToJsonString()}");
            }
        o["perTileShader"] = perTile;
        o["bezHalfDeltaE"] = HalfBakePreview();
        Program.Log($"half bake: {o["bezHalfDeltaE"]!.ToJsonString()}");
        o["ok"] = ok;
        o["durationS"] = sw.Elapsed.TotalSeconds;
        o["modules"] = Program.ModuleReport();

        string Sum(JsonArray a, string key, string fmt) =>
            string.Join(" ", a.Select(x => $"{x!["case"]}{(x["depth"] is { } d ? "/" + d : "")}={Program.Num(x[key]).ToString(fmt, System.Globalization.CultureInfo.InvariantCulture)}"));
        string summary =
            $"ok={ok}; tables24 maxErrPx {Sum(tables, "maxErrPx", "G3")}; " +
            $"src16 passthrough maxErr*65535={s16["passthroughMaxErr65535"]} linearMix={s16["linearMixMaxErr65535"]}; " +
            $"seams diffBytes {Sum(seams, "diffBytes", "F0")}; patterns {o["patterns"]!.AsArray().Count}; " +
            $"ciede2000 ref maxErr {de["maxErr"]}; per-tile shader diffBytes {string.Join(" ", perTile.Select(x => $"{x!["case"]}={x["diffBytes"]}"))}; " +
            $"half bake dE mean {o["bezHalfDeltaE"]!["mean"]} p99 {o["bezHalfDeltaE"]!["p99"]}; " +
            $"tex samples/px <= {string.Join("/", o["patterns"]!.AsArray().Where(x => x!["depth"]!.GetValue<string>() == "8bit").Select(x => x!["textureSamplesPerPixel"]!["upperBoundPerPixel"]))} (2/3/4 sets); {sw.Elapsed.TotalSeconds:F0} s";
        Program.WriteJson(outDir, "selftest.json", o, summary);
        return 0;
    }

    // ---------- 24-bit tables ----------

    const string TableSksl = """
        uniform float2 uOrigin;
        uniform float4 uA;
        uniform float4 uD;
        uniform shader uGuide;
        """;

    const string TableMain = """
        half4 main(float2 xy) {
            float2 p = uOrigin + xy;
            float2 r = p - uA.zw;
            float s = dot(r, uA.xy);
            float t = dot(r, float2(-uA.y, uA.x));
            float2 g = guideAt(t, 0.0, uD.x, uD.y, uD.z);
            return encPos(s - g.x);
        }
        """;

    /// <summary>
    /// Renders a tile in the far corner of the canvas: across-coordinate minus a Hermite-interpolated guide offset
    /// read from 24-bit tables, written back as 24-bit. Compares with the exact double-precision value.
    /// </summary>
    public static JsonObject TableCase(string name, int cw, int ch, int size, Func<SKImageInfo, SKSurface> surfaceFactory, string device)
    {
        var scene = new Scene { CanvasW = cw, CanvasH = ch };
        using var table = Scene.BuildGuideTable(scene, out var q);
        var effect = SKRuntimeEffect.CreateShader(TableSksl + Fixed24.Sksl + Scene.GuideSksl + TableMain, out var err)
                     ?? throw new InvalidOperationException(err);
        int ox = cw - size, oy = ch - size;
        double ang = 30 * Math.PI / 180, nx = Math.Cos(ang), ny = Math.Sin(ang), cx = cw / 2.0, cy = ch / 2.0;
        var u = new SKRuntimeEffectUniforms(effect)
        {
            ["uOrigin"] = new[] { (float)ox, (float)oy },
            ["uA"] = new[] { (float)nx, (float)ny, (float)cx, (float)cy },
            ["uD"] = new[] { (float)scene.GuideT0, (float)scene.GuideStep, (float)Scene.GuideTableN, 0f },
        };
        var c = new SKRuntimeEffectChildren(effect)
        {
            ["uGuide"] = table.ToShader(SKShaderTileMode.Clamp, SKShaderTileMode.Clamp, new SKSamplingOptions(SKFilterMode.Nearest, SKMipmapMode.None)),
        };
        var info = new SKImageInfo(size, size, SKColorType.Rgba8888, SKAlphaType.Premul, null);
        var px = new byte[info.BytesSize];
        var sw = Stopwatch.StartNew();
        using (var surface = surfaceFactory(info))
        using (var shader = effect.ToShader(u, c))
        using (var paint = new SKPaint { Shader = shader, BlendMode = SKBlendMode.Src })
        {
            surface.Canvas.DrawRect(0, 0, size, size, paint);
            surface.Flush(true, true);
            var h = GCHandle.Alloc(px, GCHandleType.Pinned);
            try { if (!surface.ReadPixels(info, h.AddrOfPinnedObject(), info.RowBytes, 0, 0)) throw new InvalidOperationException("read"); }
            finally { h.Free(); }
        }
        double renderMs = sw.Elapsed.TotalMilliseconds;

        // exact reference uses a per-row cache of the guide (t varies along the row)
        double maxErr = 0, sumErr = 0, maxQ = 0;
        int n = Scene.GuideTableN;
        object gate = new();
        Parallel.For(0, size, () => (0.0, 0.0, 0.0), (y, _, acc) =>
        {
            for (int x = 0; x < size; x++)
            {
                double pxx = ox + x + 0.5, pyy = oy + y + 0.5;
                double rx = pxx - cx, ry = pyy - cy;
                double s = rx * nx + ry * ny, t = -rx * ny + ry * nx;
                double got = Fixed24.DecodePos(Fixed24.Get(px, y * size + x));
                double exact = s - scene.GuideExact(t).v;
                // reference from the quantized table with the same Hermite interpolation, in double
                double uu = Math.Clamp((t - scene.GuideT0) / scene.GuideStep, 0, n - 1.001);
                int i = (int)Math.Floor(uu);
                double f = uu - i, f2 = f * f, f3 = f2 * f, st = scene.GuideStep;
                double v = (2 * f3 - 3 * f2 + 1) * q.pos[i] + (f3 - 2 * f2 + f) * q.slope[i] * st + (3 * f2 - 2 * f3) * q.pos[i + 1] + (f3 - f2) * q.slope[i + 1] * st;
                double e = Math.Abs(got - exact), eq = Math.Abs(got - (s - v));
                acc.Item1 = Math.Max(acc.Item1, e);
                acc.Item2 += e;
                acc.Item3 = Math.Max(acc.Item3, eq);
            }
            return acc;
        }, acc => { lock (gate) { maxErr = Math.Max(maxErr, acc.Item1); sumErr += acc.Item2; maxQ = Math.Max(maxQ, acc.Item3); } });

        return new JsonObject
        {
            ["case"] = name,
            ["device"] = device,
            ["canvas"] = new JsonArray(cw, ch),
            ["tileOrigin"] = new JsonArray(ox, oy),
            ["tile"] = size,
            ["tableEntries"] = n,
            ["tableStepPx"] = scene.GuideStep,
            ["maxErrPx"] = maxErr,
            ["meanErrPx"] = sumErr / ((double)size * size),
            ["maxErrVsQuantizedTablePx"] = maxQ,
            ["thresholdPx"] = 0.1,
            ["ok"] = maxErr <= 0.1,
            ["quick"] = _quick ? true : null,
            ["renderMs"] = renderMs,
        };
    }

    // ---------- 16-bit sources into RgbaF32 ----------

    static SKImage Make16(Func<int, (int r, int g, int b)> f)
    {
        const int W = 256, H = 256;
        var px = new ushort[W * H * 4];
        for (int v = 0; v < W * H; v++)
        {
            var (r, g, b) = f(v);
            px[v * 4] = (ushort)r; px[v * 4 + 1] = (ushort)g; px[v * 4 + 2] = (ushort)b; px[v * 4 + 3] = 65535;
        }
        var info = new SKImageInfo(W, H, SKColorType.Rgba16161616, SKAlphaType.Opaque, null);
        var bytes = MemoryMarshal.AsBytes(px.AsSpan()).ToArray();
        using var data = SKData.CreateCopy(bytes);
        return SKImage.FromPixels(info, data, W * 8) ?? throw new InvalidOperationException("16-bit image");
    }

    static float[] RenderF32(string sksl, int w, int h, params (string name, SKImage img)[] children)
    {
        var effect = SKRuntimeEffect.CreateShader(sksl, out var err) ?? throw new InvalidOperationException(err);
        var c = new SKRuntimeEffectChildren(effect);
        foreach (var (name, img) in children)
            c[name] = img.ToShader(SKShaderTileMode.Clamp, SKShaderTileMode.Clamp, new SKSamplingOptions(SKFilterMode.Nearest, SKMipmapMode.None));
        var info = new SKImageInfo(w, h, SKColorType.RgbaF32, SKAlphaType.Premul, null);
        using var surface = SKSurface.Create(info)!;
        using var shader = effect.ToShader(new SKRuntimeEffectUniforms(effect), c);
        using var paint = new SKPaint { Shader = shader, BlendMode = SKBlendMode.Src };
        surface.Canvas.DrawRect(0, 0, w, h, paint);
        var outPx = new float[w * h * 4];
        var hd = GCHandle.Alloc(outPx, GCHandleType.Pinned);
        try { surface.ReadPixels(info, hd.AddrOfPinnedObject(), info.RowBytes, 0, 0); }
        finally { hd.Free(); }
        return outPx;
    }

    static double SrgbToLin(double c) => c <= 0.04045 ? c / 12.92 : Math.Pow((c + 0.055) / 1.055, 2.4);
    static double LinToSrgb(double c) => c <= 0.0031308 ? c * 12.92 : 1.055 * Math.Pow(c, 1 / 2.4) - 0.055;

    static JsonObject Src16()
    {
        using var a = Make16(v => (v, 65535 - v, (int)((v * 7919L) & 0xFFFF)));
        using var b = Make16(v => ((int)((v * 31L) & 0xFFFF), (int)((v * 257L + 12345) & 0xFFFF), v ^ 0xA5A5));
        var pass = RenderF32("uniform shader uS; half4 main(float2 xy) { return uS.eval(xy); }", 256, 256, ("uS", a));
        double maxPass = 0;
        for (int v = 0; v < 65536; v++)
        {
            int r = v, g = 65535 - v, bb = (int)((v * 7919L) & 0xFFFF);
            maxPass = Math.Max(maxPass, Math.Abs(pass[v * 4] - r / 65535.0));
            maxPass = Math.Max(maxPass, Math.Abs(pass[v * 4 + 1] - g / 65535.0));
            maxPass = Math.Max(maxPass, Math.Abs(pass[v * 4 + 2] - bb / 65535.0));
        }

        const string mixSksl = """
            uniform shader uS; uniform shader uT;
            float3 toLin(float3 c) { return mix(c / 12.92, pow((c + 0.055) / 1.055, float3(2.4)), step(0.04045, c)); }
            float3 toSrgb(float3 c) { c = max(c, float3(1e-7)); return mix(c * 12.92, 1.055 * pow(c, float3(1.0 / 2.4)) - 0.055, step(0.0031308, c)); }
            half4 main(float2 xy) {
                float3 l = mix(toLin(float3(uS.eval(xy).rgb)), toLin(float3(uT.eval(xy).rgb)), 0.3);
                return half4(half3(toSrgb(l)), 1.0);
            }
            """;
        var mix = RenderF32(mixSksl, 256, 256, ("uS", a), ("uT", b));
        double maxMix = 0;
        for (int v = 0; v < 65536; v++)
        {
            int[] ca = [v, 65535 - v, (int)((v * 7919L) & 0xFFFF)];
            int[] cb = [(int)((v * 31L) & 0xFFFF), (int)((v * 257L + 12345) & 0xFFFF), v ^ 0xA5A5];
            for (int ch = 0; ch < 3; ch++)
            {
                double l = SrgbToLin(ca[ch] / 65535.0) * 0.7 + SrgbToLin(cb[ch] / 65535.0) * 0.3;
                maxMix = Math.Max(maxMix, Math.Abs(mix[v * 4 + ch] - LinToSrgb(l)));
            }
        }
        return new JsonObject
        {
            ["passthroughMaxErr"] = maxPass,
            ["passthroughMaxErr65535"] = Math.Round(maxPass * 65535, 4),
            ["linearMixMaxErr"] = maxMix,
            ["linearMixMaxErr65535"] = Math.Round(maxMix * 65535, 4),
            ["threshold"] = 1 / 65535.0,
            ["ok"] = maxPass <= 1 / 65535.0,
            ["linearMixOk"] = maxMix <= 1 / 65535.0,
            ["note"] = "ok = 16-bit source -> RgbaF32 passthrough; linearMix = sRGB->linear mix 0.3 -> sRGB in SkSL vs double (informative)",
        };
    }

    // ---------- tile seams ----------

    static JsonObject Seams(string name, int cw, int ch, SKImage[] proxies, bool f32)
    {
        int F = _quick ? 1024 : 4096, T = _quick ? 256 : 1024;
        var scene = Scene.Create(4, cw, ch, proxies, opaqueBackground: false);
        int ox = cw - F, oy = ch - F, bpp = f32 ? 16 : 4;
        var sw = Stopwatch.StartNew();
        var whole = scene.RenderCpu(ox, oy, F, F, f32);
        double wholeMs = sw.Elapsed.TotalMilliseconds;
        sw.Restart();
        long diff = 0;
        int tilesPerSide = F / T;
        Parallel.For(0, tilesPerSide * tilesPerSide, i =>
        {
            int tx = i % tilesPerSide, ty = i / tilesPerSide;
            var tile = scene.RenderCpu(ox + tx * T, oy + ty * T, T, T, f32);
            long d = 0;
            for (int y = 0; y < T; y++)
            {
                var a = tile.AsSpan(y * T * bpp, T * bpp);
                var b = whole.AsSpan(((ty * T + y) * F + tx * T) * bpp, T * bpp);
                if (!a.SequenceEqual(b))
                    for (int k = 0; k < a.Length; k++) if (a[k] != b[k]) d++;
            }
            Interlocked.Add(ref diff, d);
        });
        // coverage sanity: fraction of non-transparent pixels and of distinct colours (scene is not empty)
        long opaque = 0;
        for (int i = 0; i < F * F; i += 97) if (f32 ? BitConverter.ToSingle(whole, i * 16 + 12) > 0 : whole[i * 4 + 3] > 0) opaque++;
        return new JsonObject
        {
            ["case"] = name,
            ["depth"] = f32 ? "f32" : "8bit",
            ["canvas"] = new JsonArray(cw, ch),
            ["fragmentOrigin"] = new JsonArray(ox, oy),
            ["fragment"] = F,
            ["tile"] = T,
            ["diffBytes"] = diff,
            ["ok"] = diff == 0,
            ["coveredSampleFraction"] = Math.Round(opaque / (double)(F * F / 97), 3),
            ["wholeMs"] = wholeMs,
            ["tilesMs"] = sw.Elapsed.TotalMilliseconds,
        };
    }

    // ---------- CIEDE2000 reference, per-tile shader, half-resolution bake ----------

    /// <summary>CIEDE2000 against published pairs (Sharma, Wu, Dalal 2005, table 1: pairs 1, 7, 17, 25).</summary>
    static JsonObject Ciede2000Reference()
    {
        (double L1, double a1, double b1, double L2, double a2, double b2, double de, int pair)[] refs =
        [
            (50.0000, 2.6772, -79.7751, 50.0000, 0.0000, -82.7485, 2.0425, 1),
            (50.0000, 0.0000, 0.0000, 50.0000, -1.0000, 2.0000, 2.3669, 7),
            (50.0000, 2.5000, 0.0000, 73.0000, 25.0000, -18.0000, 27.1492, 17),
            (60.2574, -34.0099, 36.2677, 60.4626, -34.1751, 39.4387, 1.2644, 25),
        ];
        var list = new JsonArray();
        double maxErr = 0;
        foreach (var r in refs)
        {
            double got = Compare.Ciede2000((r.L1, r.a1, r.b1), (r.L2, r.a2, r.b2));
            double back = Compare.Ciede2000((r.L2, r.a2, r.b2), (r.L1, r.a1, r.b1)); // symmetric
            double err = Math.Max(Math.Abs(got - r.de), Math.Abs(back - r.de));
            maxErr = Math.Max(maxErr, err);
            list.Add(new JsonObject { ["pair"] = r.pair, ["expected"] = r.de, ["got"] = Math.Round(got, 6), ["swapped"] = Math.Round(back, 6) });
        }
        return new JsonObject
        {
            ["pairs"] = list, ["maxErr"] = Math.Round(maxErr, 6), ["tolerance"] = 5e-5, ["ok"] = maxErr <= 5e-5,
            ["source"] = "G. Sharma, W. Wu, E. N. Dalal, Color Res. Appl. 30(1), 2005, table 1 (values to 4 decimals)",
        };
    }

    /// <summary>
    /// Per-tile shader variant (only the Bézier layers of strips reaching the tile) against the full shader on the
    /// --write108 scene: tiles chosen so that every layer count 0..4 occurs; must differ in 0 bytes.
    /// </summary>
    static JsonObject PerTileCase(bool opaque, bool f32)
    {
        const int T = 256;
        var scene = Scene.Create(2, Write150.W108, Write150.H108, Scene.MakeProxies(4, opaque), opaqueBackground: false, 4, opaque);
        var groups = new List<(int x, int y)>[Scene.MaxBezLayers + 1];
        for (int l = 0; l < groups.Length; l++) groups[l] = [];
        for (int y = 0; y < scene.CanvasH; y += T)
            for (int x = 0; x < scene.CanvasW; x += T)
                groups[Math.Min(Scene.MaxBezLayers, scene.TouchingStrips(x, y, 1.0, T, T).Length)].Add((x, y));
        int perGroup = _quick ? 1 : 3;
        var tiles = new List<(int x, int y, int layers)>();
        for (int l = 0; l < groups.Length; l++)
        {
            var g = groups[l];
            for (int i = 0; i < Math.Min(perGroup, g.Count); i++)
            {
                var (x, y) = g[perGroup == 1 ? g.Count / 2 : (int)((long)i * (g.Count - 1) / Math.Max(1, perGroup - 1))];
                tiles.Add((x, y, l));
            }
        }
        long diff = 0;
        var sw = Stopwatch.StartNew();
        Parallel.ForEach(tiles, tile =>
        {
            var full = scene.RenderCpu(tile.x, tile.y, 1.0, T, T, f32, perTile: false);
            var part = scene.RenderCpu(tile.x, tile.y, 1.0, T, T, f32, perTile: true);
            long d = 0;
            for (int i = 0; i < full.Length; i++) if (full[i] != part[i]) d++;
            Interlocked.Add(ref diff, d);
        });
        var byLayers = new JsonObject();
        for (int l = 0; l < groups.Length; l++) byLayers[l.ToString()] = tiles.Count(t => t.layers == l);
        var candidates = new JsonObject();
        for (int l = 0; l < groups.Length; l++) candidates[l.ToString()] = groups[l].Count;
        return new JsonObject
        {
            ["case"] = (opaque ? "opaque-" : "") + (f32 ? "f32" : "8bit"),
            ["canvas"] = new JsonArray(scene.CanvasW, scene.CanvasH),
            ["tile"] = T,
            ["tilesByLayers"] = byLayers,
            ["gridTilesByLayers"] = candidates,
            ["diffBytes"] = diff,
            ["ok"] = diff == 0 && tiles.Select(t => t.layers).Distinct().Count() == groups.Count(g => g.Count > 0),
            ["ms"] = Math.Round(sw.Elapsed.TotalMilliseconds),
        };
    }

    /// <summary>ΔE2000 of a CPU render with the half-resolution Bézier distance field against the full bake.</summary>
    public static JsonObject HalfBakeDeltaE(Scene scene, double ox, double oy, double scale, int w, int h)
    {
        var sw = Stopwatch.StartNew();
        var full = scene.RenderCpuWhole(ox, oy, scale, w, h, bezHalf: false);
        var half = scene.RenderCpuWhole(ox, oy, scale, w, h, bezHalf: true);
        var de = Compare.DeltaE(full, half, false);
        return new JsonObject
        {
            ["view"] = new JsonArray(w, h),
            ["scale"] = Math.Round(scale, 4),
            ["mean"] = Math.Round(de.mean, 5),
            ["p99"] = Math.Round(de.p99, 5),
            ["max"] = Math.Round(de.max, 4),
            ["diffPixels"] = de.diffPixels,
            ["thresholdMean"] = 1.0,
            ["thresholdP99"] = 3.0,
            ["note"] = "CPU 8-bit render, half-resolution distance field (bilinear at packing) vs full bake (informative)",
            ["ms"] = Math.Round(sw.Elapsed.TotalMilliseconds),
        };
    }

    /// <summary>Half bake on the bench view of 2 sets (canvas fitted to 1366 x 705, as on the laptop).</summary>
    static JsonObject HalfBakePreview()
    {
        var scene = Scene.Create(2, Write150.W, Write150.H, Scene.MakeProxies(2), opaqueBackground: true);
        double scale = Math.Max(Write150.W / 1366.0, Write150.H / 705.0);
        return HalfBakeDeltaE(scene, 0, 0, scale, (int)Math.Ceiling(Write150.W / scale), (int)Math.Ceiling(Write150.H / scale));
    }

    // ---------- CPU reference patterns (hashes compared across Linux and Windows) ----------

    static JsonArray Patterns(SKImage[] proxies, string dir)
    {
        Directory.CreateDirectory(dir);
        var list = new JsonArray();
        foreach (int sets in new[] { 2, 3, 4 })
            foreach (bool f32 in new[] { false, true })
            {
                int size = f32 ? 512 : 1024;
                var scene = Scene.Create(sets, 14142, 10607, proxies, opaqueBackground: false);
                var px = scene.RenderCpu(14142 / 2 - size / 2, 10607 / 2 - size / 2, size, size, f32);
                string name = $"sets{sets}-{(f32 ? "f32" : "8bit")}";
                File.WriteAllBytes(Path.Combine(dir, name + ".bin"), px);
                list.Add(new JsonObject
                {
                    ["name"] = name,
                    ["w"] = size,
                    ["h"] = size,
                    ["depth"] = f32 ? "f32" : "8bit",
                    ["sha256"] = Convert.ToHexString(SHA256.HashData(px)).ToLowerInvariant(),
                    ["textureSamplesPerPixel"] = scene.Samples.ToJson(),
                });
            }
        return list;
    }
}
