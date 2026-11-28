using System.Runtime.InteropServices;
using System.Text.Json.Nodes;

namespace G0;

/// <summary>Compares CPU pattern hashes of two selftest runs; for differing patterns reports bytes and CIEDE2000.</summary>
public static class Compare
{
    public static int Run(string dirA, string dirB, string outDir)
    {
        var a = JsonNode.Parse(File.ReadAllText(Path.Combine(dirA, "selftest.json")))!["patterns"]!.AsArray();
        var b = JsonNode.Parse(File.ReadAllText(Path.Combine(dirB, "selftest.json")))!["patterns"]!.AsArray();
        var res = new JsonArray();
        int same = 0;
        foreach (var pa in a)
        {
            string name = pa!["name"]!.GetValue<string>();
            var pb = b.FirstOrDefault(x => x!["name"]!.GetValue<string>() == name);
            var r = new JsonObject { ["name"] = name, ["shaA"] = pa["sha256"]!.GetValue<string>(), ["shaB"] = pb?["sha256"]?.GetValue<string>() };
            bool identical = pb != null && r["shaA"]!.GetValue<string>() == r["shaB"]?.GetValue<string>();
            r["identical"] = identical;
            if (identical) same++;
            else if (pb != null)
            {
                var ba = File.ReadAllBytes(Path.Combine(dirA, "patterns", name + ".bin"));
                var bb = File.ReadAllBytes(Path.Combine(dirB, "patterns", name + ".bin"));
                bool f32 = pa["depth"]!.GetValue<string>() == "f32";
                long diffBytes = 0;
                for (int i = 0; i < Math.Min(ba.Length, bb.Length); i++) if (ba[i] != bb[i]) diffBytes++;
                var de = DeltaE(ba, bb, f32);
                r["diffBytes"] = diffBytes;
                r["deltaE2000Mean"] = de.mean;
                r["deltaE2000P99"] = de.p99;
                r["deltaE2000Max"] = de.max;
                r["diffPixels"] = de.diffPixels;
            }
            res.Add(r);
        }
        bool ok = same == a.Count;
        var o = new JsonObject { ["mode"] = "compare", ["a"] = dirA, ["b"] = dirB, ["patterns"] = res, ["identical"] = same, ["total"] = a.Count, ["ok"] = ok };
        string detail = string.Join("; ", res.Where(x => !x!["identical"]!.GetValue<bool>())
            .Select(x => $"{x!["name"]}: bytes {x["diffBytes"]}, dE mean {x["deltaE2000Mean"]:F4} p99 {x["deltaE2000P99"]:F4} max {x["deltaE2000Max"]:F4}"));
        Program.WriteJson(outDir, "compare.json", o, $"identical {same}/{a.Count}" + (detail.Length > 0 ? "; " + detail : ""));
        return 0;
    }

    public static (double mean, double p99, double max, long diffPixels) DeltaE(byte[] a, byte[] b, bool f32)
    {
        int n = f32 ? a.Length / 16 : a.Length / 4;
        var fa = f32 ? MemoryMarshal.Cast<byte, float>(a) : default;
        var fb = f32 ? MemoryMarshal.Cast<byte, float>(b) : default;
        var list = new List<double>(n);
        long diffPx = 0;
        for (int i = 0; i < n; i++)
        {
            double[] ca = new double[4], cb = new double[4];
            for (int c = 0; c < 4; c++)
            {
                ca[c] = f32 ? fa[i * 4 + c] : a[i * 4 + c] / 255.0;
                cb[c] = f32 ? fb[i * 4 + c] : b[i * 4 + c] / 255.0;
            }
            // premultiplied over black, as displayed on a dark background
            double d = Ciede2000(Lab(ca), Lab(cb));
            if (d > 0) diffPx++;
            list.Add(d);
        }
        list.Sort();
        return (list.Average(), list[(int)(0.99 * (n - 1))], list[^1], diffPx);
    }

    static double Lin(double c) => c <= 0.04045 ? c / 12.92 : Math.Pow((c + 0.055) / 1.055, 2.4);

    static (double L, double a, double b) Lab(double[] c)
    {
        double r = Lin(Math.Clamp(c[0], 0, 1)), g = Lin(Math.Clamp(c[1], 0, 1)), bl = Lin(Math.Clamp(c[2], 0, 1));
        double x = (0.4124564 * r + 0.3575761 * g + 0.1804375 * bl) / 0.95047;
        double y = 0.2126729 * r + 0.7151522 * g + 0.0721750 * bl;
        double z = (0.0193339 * r + 0.1191920 * g + 0.9503041 * bl) / 1.08883;
        static double F(double t) => t > 216.0 / 24389 ? Math.Cbrt(t) : (24389.0 / 27 * t + 16) / 116;
        double fx = F(x), fy = F(y), fz = F(z);
        return (116 * fy - 16, 500 * (fx - fy), 200 * (fy - fz));
    }

    public static double Ciede2000((double L, double a, double b) p, (double L, double a, double b) q)
    {
        double c1 = Math.Sqrt(p.a * p.a + p.b * p.b), c2 = Math.Sqrt(q.a * q.a + q.b * q.b), cm = (c1 + c2) / 2;
        double g = 0.5 * (1 - Math.Sqrt(Math.Pow(cm, 7) / (Math.Pow(cm, 7) + Math.Pow(25, 7))));
        double a1 = (1 + g) * p.a, a2 = (1 + g) * q.a;
        double C1 = Math.Sqrt(a1 * a1 + p.b * p.b), C2 = Math.Sqrt(a2 * a2 + q.b * q.b);
        double h1 = Hue(p.b, a1), h2 = Hue(q.b, a2);
        double dL = q.L - p.L, dC = C2 - C1, dh;
        if (C1 * C2 == 0) dh = 0;
        else if (Math.Abs(h2 - h1) <= 180) dh = h2 - h1;
        else if (h2 - h1 > 180) dh = h2 - h1 - 360;
        else dh = h2 - h1 + 360;
        double dH = 2 * Math.Sqrt(C1 * C2) * Math.Sin(Rad(dh / 2));
        double Lm = (p.L + q.L) / 2, Cm = (C1 + C2) / 2, hm;
        if (C1 * C2 == 0) hm = h1 + h2;
        else if (Math.Abs(h1 - h2) <= 180) hm = (h1 + h2) / 2;
        else if (h1 + h2 < 360) hm = (h1 + h2 + 360) / 2;
        else hm = (h1 + h2 - 360) / 2;
        double T = 1 - 0.17 * Math.Cos(Rad(hm - 30)) + 0.24 * Math.Cos(Rad(2 * hm)) + 0.32 * Math.Cos(Rad(3 * hm + 6)) - 0.20 * Math.Cos(Rad(4 * hm - 63));
        double dTh = 30 * Math.Exp(-Math.Pow((hm - 275) / 25, 2));
        double Rc = 2 * Math.Sqrt(Math.Pow(Cm, 7) / (Math.Pow(Cm, 7) + Math.Pow(25, 7)));
        double Sl = 1 + 0.015 * Math.Pow(Lm - 50, 2) / Math.Sqrt(20 + Math.Pow(Lm - 50, 2));
        double Sc = 1 + 0.045 * Cm, Sh = 1 + 0.015 * Cm * T;
        double Rt = -Math.Sin(Rad(2 * dTh)) * Rc;
        return Math.Sqrt(Math.Pow(dL / Sl, 2) + Math.Pow(dC / Sc, 2) + Math.Pow(dH / Sh, 2) + Rt * (dC / Sc) * (dH / Sh));
    }

    static double Hue(double b, double a) { double h = Math.Atan2(b, a) * 180 / Math.PI; return h < 0 ? h + 360 : h; }
    static double Rad(double d) => d * Math.PI / 180;
}
