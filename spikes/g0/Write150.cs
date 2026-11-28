using System.Buffers.Binary;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json.Nodes;
using NetVips;
using SkiaSharp;

namespace G0;

/// <summary>
/// Streams a 150 Mpx (or 108 Mpx) render (CPU shader, tiles 1024 x Band) into libvips through a virtual,
/// uncompressed, stripped TIFF served by a custom source. No full-size buffer exists anywhere.
/// </summary>
public static class Write150
{
    public const int W = 14142, H = 10607, Band = 256, TileW = 1024;
    public const int W108 = 12000, H108 = 9000;

    /// <summary>--write150: 4 sets + 4 sources, 14 142 x 10 607.</summary>
    public static int Run(string format, string outDir) => Run(format, outDir, "write150", W, H, 4, 4, threshold: null, perTile: false, opaque: false);

    /// <summary>--write108: 2 sets + 2 sources, 12 000 x 9 000, JPEG; export time (sources are generated, not read from disk).</summary>
    /// <param name="bez">false: no individual Bézier strips (shader without Bézier layers), to show their share of the time.</param>
    /// <param name="perTile">--tile-shader: per tile, the shader variant with only the Bézier strips reaching the tile</param>
    /// <param name="opaque">--opaque: opaque sources without an edge in view, shader without shadow alpha reads</param>
    public static int Run108(string outDir, bool bez, bool perTile = false, bool opaque = false) =>
        Run("jpeg", outDir, "write108" + (bez ? "" : "-nobez") + (perTile ? "-tile" : "") + (opaque ? "-opaque" : ""),
            W108, H108, 2, bez ? 4 : 0, threshold: 60, perTile, opaque);

    static int Run(string format, string outDir, string mode, int W, int H, int sets, int bezStrips, double? threshold, bool perTile, bool opaque)
    {
        format = format.ToLowerInvariant();
        bool sixteen = format == "tiff16";
        bool alpha = format != "jpeg";
        string ext = format switch
        {
            "jpeg" => ".jpg", "png" => ".png", "webp" or "webp-lossless" => ".webp", "tiff8" or "tiff16" => ".tif",
            _ => throw new ArgumentException("format: jpeg|png|webp|webp-lossless|tiff8|tiff16"),
        };

        NetVips.Cache.Max = 0;
        NetVips.Cache.MaxFiles = 0;
        NetVips.Cache.MaxMem = 0;

        var proxies = Scene.MakeProxies(4, opaque);
        var scene = Scene.Create(sets, W, H, proxies, opaqueBackground: !alpha, bezStrips, opaque);
        scene.PerTileShader = perTile;
        long baseline = Process.GetCurrentProcess().WorkingSet64;

        string final = Path.Combine(outDir, mode + "-" + format + ext);
        string tmp = final + ".part" + ext;
        var sw = Stopwatch.StartNew();
        using var mem = new MemSampler();
        var tiff = new VirtualTiff(scene, W, H, alpha ? 4 : 3, sixteen);
        using (var source = new SourceCustom())
        {
            source.OnRead += tiff.Read;
            source.OnSeek += tiff.Seek;
            using var img = Image.NewFromSource(source, access: Enums.Access.Sequential);
            var opts = new VOption();
            switch (format)
            {
                case "jpeg": opts.Add("Q", 90); break;
                case "png": opts.Add("compression", 6); break;
                case "webp": opts.Add("Q", 90); opts.Add("effort", 4); break;
                case "webp-lossless": opts.Add("lossless", true); opts.Add("effort", 4); break;
                default: opts.Add("compression", Enums.ForeignTiffCompression.Deflate); opts.Add("predictor", Enums.ForeignTiffPredictor.Horizontal); break;
            }
            img.WriteToFile(tmp, opts);
        }
        File.Move(tmp, final, overwrite: true);
        double seconds = sw.Elapsed.TotalSeconds;
        mem.Dispose();
        long size = new FileInfo(final).Length;

        // verify the written file header
        int vw, vh, vb; string vf;
        // format is an enum in NetVips 3
        using (var check = Image.NewFromFile(final, access: Enums.Access.Sequential))
        { vw = check.Width; vh = check.Height; vb = check.Bands; vf = check.Format.ToString(); }
        File.Delete(final);

        long peakOs = MemSampler.OsPeakWorkingSet();
        double mb(long b) => Math.Round(b / 1048576.0, 1);
        // per-tile variant: tiles by number of Bézier layers in their shader, and the eval sites averaged over tiles
        JsonObject? tileStats = null;
        if (perTile)
        {
            long tiles = scene.TilesByLayers.Sum();
            var byLayers = new JsonObject();
            double sites = 0, upper = 0;
            for (int l = 0; l < scene.TilesByLayers.Length; l++)
            {
                if (scene.TilesByLayers[l] == 0) continue;
                var c = scene.Variant(l).count;
                byLayers[l.ToString()] = new JsonObject
                {
                    ["tiles"] = scene.TilesByLayers[l], ["upperBoundPerPixel"] = c.Total, ["cpuEvalSites"] = c.CpuEvalSites,
                };
                sites += (double)scene.TilesByLayers[l] * c.CpuEvalSites;
                upper += (double)scene.TilesByLayers[l] * c.Total;
            }
            tileStats = new JsonObject
            {
                ["tiles"] = tiles,
                ["byBezierLayers"] = byLayers,
                ["meanCpuEvalSites"] = tiles == 0 ? null : Math.Round(sites / tiles, 2),
                ["meanUpperBoundPerPixel"] = tiles == 0 ? null : Math.Round(upper / tiles, 2),
                ["note"] = "tile = 1024 x 256 render call; strips reaching a tile: polyline box + half width + bake margin, united with the box moved by the shadow offset",
            };
        }
        var o = new JsonObject
        {
            ["mode"] = mode,
            ["format"] = format,
            ["sets"] = sets,
            ["sources"] = sets,
            ["bezierStrips"] = scene.Bez.Length,
            ["textureSamplesPerPixel"] = scene.Samples.ToJson(),
            ["opaque"] = opaque,
            ["perTileShader"] = perTile,
            ["perTileStats"] = tileStats,
            ["sourcesFromDisk"] = false,
            ["note"] = "sources are generated 2560 px proxies in memory; reading/decoding source files from disk is not included",
            ["size"] = new JsonArray(W, H),
            ["megapixels"] = Math.Round((double)W * H / 1e6, 2),
            ["bands"] = alpha ? 4 : 3,
            ["bits"] = sixteen ? 16 : 8,
            ["seconds"] = Math.Round(seconds, 2),
            ["fileMB"] = mb(size),
            ["readBack"] = $"{vw}x{vh}x{vb} {vf}",
            ["peakWorkingSetMB"] = mb(Math.Max(peakOs, mem.PeakWorkingSet)),
            ["peakPrivateMB"] = mb(mem.PeakPrivate),
            ["baselineWorkingSetMB"] = mb(baseline),
            ["bandsRendered"] = tiff.BandsRendered,
            ["bandsTotal"] = (H + Band - 1) / Band,
            ["thresholdMB"] = 1536,
            ["ok"] = Math.Max(peakOs, mem.PeakWorkingSet) <= 1536L * 1048576 && vw == W && vh == H,
            ["thresholdSeconds"] = threshold,
            ["okSeconds"] = threshold == null ? null : seconds <= threshold,
            ["vipsConcurrency"] = NetVips.NetVips.Concurrency,
        };
        Program.WriteJson(outDir, $"{mode}-{format}.json", o,
            $"{format}: {o["seconds"]} s, peak WS {o["peakWorkingSetMB"]} MB, private {o["peakPrivateMB"]} MB, file {o["fileMB"]} MB, bands {tiff.BandsRendered}/{o["bandsTotal"]}, ok={o["ok"]}");
        return 0;
    }

    sealed class VirtualTiff
    {
        readonly Scene _scene;
        readonly int W, H, _spp, _bps;
        readonly byte[] _header;
        readonly long _dataStart, _rowBytes, _total;
        long _pos;
        int _band = -1;
        byte[] _bandBuf = [];
        public int BandsRendered;
        [ThreadStatic] static byte[]? _tTile;

        public VirtualTiff(Scene scene, int width, int height, int spp, bool sixteen)
        {
            _scene = scene;
            W = width; H = height;
            _spp = spp;
            _bps = sixteen ? 2 : 1;
            _rowBytes = (long)W * spp * _bps;
            int strips = (H + Band - 1) / Band;
            var tags = new List<(ushort tag, ushort type, uint count, uint value)>();
            int nTags = spp == 4 ? 11 : 10;
            uint ifdSize = (uint)(2 + nTags * 12 + 4);
            uint bpsOff = 8 + ifdSize, offOff = bpsOff + (uint)(spp * 2), cntOff = offOff + (uint)(strips * 4);
            _dataStart = (cntOff + strips * 4 + 15) / 16 * 16;
            _total = _dataStart + _rowBytes * H;
            if (_total > uint.MaxValue) throw new InvalidOperationException("classic TIFF limit");
            tags.Add((256, 4, 1, (uint)W));
            tags.Add((257, 4, 1, (uint)H));
            tags.Add((258, 3, (uint)spp, bpsOff));
            tags.Add((259, 3, 1, 1));
            tags.Add((262, 3, 1, 2));
            tags.Add((273, 4, (uint)strips, offOff));
            tags.Add((277, 3, 1, (uint)spp));
            tags.Add((278, 4, 1, Band));
            tags.Add((279, 4, (uint)strips, cntOff));
            tags.Add((284, 3, 1, 1));
            if (spp == 4) tags.Add((338, 3, 1, 2)); // unassociated alpha
            _header = new byte[_dataStart];
            var h = _header.AsSpan();
            h[0] = (byte)'I'; h[1] = (byte)'I';
            BinaryPrimitives.WriteUInt16LittleEndian(h[2..], 42);
            BinaryPrimitives.WriteUInt32LittleEndian(h[4..], 8);
            BinaryPrimitives.WriteUInt16LittleEndian(h[8..], (ushort)tags.Count);
            for (int i = 0; i < tags.Count; i++)
            {
                var e = h[(10 + i * 12)..];
                var (tag, type, count, value) = tags[i];
                BinaryPrimitives.WriteUInt16LittleEndian(e, tag);
                BinaryPrimitives.WriteUInt16LittleEndian(e[2..], type);
                BinaryPrimitives.WriteUInt32LittleEndian(e[4..], count);
                if (type == 3 && count == 1) BinaryPrimitives.WriteUInt16LittleEndian(e[8..], (ushort)value);
                else BinaryPrimitives.WriteUInt32LittleEndian(e[8..], value);
            }
            BinaryPrimitives.WriteUInt32LittleEndian(h[(int)(8 + ifdSize - 4)..], 0);
            for (int i = 0; i < spp; i++) BinaryPrimitives.WriteUInt16LittleEndian(h[(int)(bpsOff + i * 2)..], (ushort)(_bps * 8));
            for (int s = 0; s < strips; s++)
            {
                int rows = Math.Min(Band, H - s * Band);
                BinaryPrimitives.WriteUInt32LittleEndian(h[(int)(offOff + s * 4)..], (uint)(_dataStart + _rowBytes * s * Band));
                BinaryPrimitives.WriteUInt32LittleEndian(h[(int)(cntOff + s * 4)..], (uint)(_rowBytes * rows));
            }
        }

        public long Seek(long offset, SeekOrigin origin)
        {
            _pos = origin switch { SeekOrigin.Begin => offset, SeekOrigin.Current => _pos + offset, _ => _total + offset };
            return _pos;
        }

        public int Read(byte[] buffer, int length)
        {
            int done = 0;
            while (done < length && _pos < _total)
            {
                int n;
                if (_pos < _dataStart)
                {
                    n = (int)Math.Min(length - done, _dataStart - _pos);
                    Array.Copy(_header, _pos, buffer, done, n);
                }
                else
                {
                    long rel = _pos - _dataStart;
                    int row = (int)(rel / _rowBytes);
                    int band = row / Band;
                    EnsureBand(band);
                    long inBand = rel - (long)band * Band * _rowBytes;
                    n = (int)Math.Min(length - done, _bandBuf.LongLength - inBand);
                    Array.Copy(_bandBuf, inBand, buffer, done, n);
                }
                done += n;
                _pos += n;
            }
            return done;
        }

        void EnsureBand(int band)
        {
            if (band == _band) return;
            _band = band;
            BandsRendered++;
            int y0 = band * Band, rows = Math.Min(Band, H - y0);
            if (_bandBuf.Length != _rowBytes * rows) _bandBuf = new byte[_rowBytes * rows];
            int tiles = (W + TileW - 1) / TileW;
            bool f32 = _bps == 2;
            Parallel.For(0, tiles, t =>
            {
                int x0 = t * TileW, w = Math.Min(TileW, W - x0);
                _tTile ??= new byte[TileW * Band * 16];
                var px = _scene.RenderCpu(x0, y0, w, rows, f32, _tTile);
                for (int y = 0; y < rows; y++)
                {
                    long dst = y * _rowBytes + (long)x0 * _spp * _bps;
                    for (int x = 0; x < w; x++)
                    {
                        if (f32)
                        {
                            var f = MemoryMarshal.Cast<byte, float>(px.AsSpan((y * w + x) * 16, 16));
                            float a = f[3], inv = a > 0 ? 1f / a : 0f;
                            for (int c = 0; c < _spp; c++)
                            {
                                float v = c == 3 ? a : f[c] * inv;
                                ushort u = (ushort)Math.Clamp((int)MathF.Round(v * 65535f), 0, 65535);
                                BinaryPrimitives.WriteUInt16LittleEndian(_bandBuf.AsSpan((int)(dst + (x * _spp + c) * 2)), u);
                            }
                        }
                        else
                        {
                            int o = (y * w + x) * 4;
                            int a = px[o + 3];
                            for (int c = 0; c < _spp; c++)
                            {
                                int v = c == 3 || a == 255 ? px[o + c] : a == 0 ? 0 : Math.Min(255, (px[o + c] * 255 + a / 2) / a);
                                _bandBuf[dst + x * _spp + c] = (byte)v;
                            }
                        }
                    }
                }
            });
        }
    }
}
