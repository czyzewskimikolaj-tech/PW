using System.Text.Encodings.Web;
using System.Text.Json;
using PhotoWeaving.Core.Collections;
using PhotoWeaving.Core.Model;

namespace PhotoWeaving.Core.Files;

/// <summary>Source location as stored in a <c>.pweave</c> file, before it is resolved against the disk.</summary>
/// <param name="RelativePath">Relative to the directory of the file that stores it, '/'-separated; null when not expressible.</param>
public sealed record StoredSourceLink(SourceId Id, string AbsolutePath, string? RelativePath);

/// <summary>
/// <c>.pweave</c> schema (compact UTF-8 JSON). Lengths are relative to the longer canvas side, points are
/// <c>[x, y]</c>. Maps are written sorted by key, so equal projects give equal bytes.
/// <code>
/// { "format": "pweave", "schemaVersion": 1,
///   "canvas": { "widthPx", "heightPx", "dpi" }, "colorSpace": "srgb" | "adobeRgb",
///   "background": { "transparent", "color": [r, g, b] },
///   "shadow": { "enabled", "blur", "opacity", "offset": [x, y] },
///   "nextIds": { "source", "stripSet", "bezierStrip" },
///   "sources": [ { "id", "widthPx", "heightPx",
///                  "file": { "absolutePath", "relativePath" | null, "sizeBytes"?, "sha256"? },
///                  "transform": { "offset": [x, y], "scale", "rotationDeg" } } ],
///   "stripSets": [ { "id", "number"?, "name"?, "width", "gap": { "enabled", "width" }, "castsShadow"?, "sources": [id],
///                    "geometry": { "type": "straight", "angleDeg", "offset" }
///                              | { "type": "sine", "angleDeg", "amplitude", "frequency", "phaseDeg" }
///                              | { "type": "bezierGuide", "angleDeg", "path": [[x, y]] } } ],
///   "bezierStrips": [ { "id", "width", "source": id | null, "castsShadow"?, "path": [[x, y]] } ],   // list order = stacking order
///   "pairPatterns": [ { "sets": [a, b], "pattern": "plain1x1" | "twill2x1" | "twill2x2" | "basket2x2" | "satin5" } ],
///   "overrides": { "nextSequence", "entries": [[setA, numberA, setB, numberB, top, sequence]] } }
/// </code>
/// A set without <c>number</c> (files written before it existed) gets the smallest number not used by the sets before
/// it, so such files keep the names their list order gave. A set without <c>name</c> shows its default name.
/// <c>castsShadow</c> is written only when false; a missing one (also in files written before it existed) means true.
/// Override entry: strips A &lt; B, <c>top</c> 0 = A on top, 1 = B on top; set 0 = single Bézier strips (number = strip id).
/// </summary>
public static class ProjectJson
{
    public const string FormatName = "pweave";
    public const int SchemaVersion = 1;

    private static readonly JsonWriterOptions WriterOptions = new()
    {
        Indented = false,
        // Keeps non-ASCII path characters readable; the file is never embedded in HTML.
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private static readonly JsonDocumentOptions ReaderOptions = new() { MaxDepth = 16 };

    // ---- Write ----

    /// <summary>Serialises a valid project. Relative source paths are computed against <paramref name="baseDirectory"/>.</summary>
    public static byte[] Write(Project project, string baseDirectory)
    {
        ArgumentNullException.ThrowIfNull(project);
        var errors = project.Validate();
        if (errors.Count > 0)
            throw new InvalidOperationException("Refusing to save an inconsistent project: " + string.Join("; ", errors));

        using var buffer = new MemoryStream();
        using (var w = new Utf8JsonWriter(buffer, WriterOptions))
        {
            w.WriteStartObject();
            w.WriteString("format", FormatName);
            w.WriteNumber("schemaVersion", SchemaVersion);

            w.WriteStartObject("canvas");
            w.WriteNumber("widthPx", project.Canvas.WidthPx);
            w.WriteNumber("heightPx", project.Canvas.HeightPx);
            w.WriteNumber("dpi", project.Canvas.Dpi);
            w.WriteEndObject();

            w.WriteString("colorSpace", ColorSpaceName(project.ColorSpace));

            w.WriteStartObject("background");
            w.WriteBoolean("transparent", project.Background.IsTransparent);
            w.WriteStartArray("color");
            w.WriteNumberValue(project.Background.Color.R);
            w.WriteNumberValue(project.Background.Color.G);
            w.WriteNumberValue(project.Background.Color.B);
            w.WriteEndArray();
            w.WriteEndObject();

            var sh = project.Shadow;
            w.WriteStartObject("shadow");
            w.WriteBoolean("enabled", sh.Enabled);
            w.WriteNumber("blur", sh.Blur.Value);
            w.WriteNumber("opacity", sh.Opacity);
            w.WritePropertyName("offset");
            WritePoint(w, new RelPoint(sh.OffsetX.Value, sh.OffsetY.Value));
            w.WriteEndObject();

            w.WriteStartObject("nextIds");
            w.WriteNumber("source", project.Ids.NextSource);
            w.WriteNumber("stripSet", project.Ids.NextStripSet);
            w.WriteNumber("bezierStrip", project.Ids.NextBezierStrip);
            w.WriteEndObject();

            w.WriteStartArray("sources");
            foreach (var s in project.Sources)
                WriteSource(w, s, baseDirectory);
            w.WriteEndArray();

            w.WriteStartArray("stripSets");
            foreach (var set in project.StripSets)
                WriteStripSet(w, set);
            w.WriteEndArray();

            w.WriteStartArray("bezierStrips");
            foreach (var b in project.BezierStrips)
            {
                w.WriteStartObject();
                w.WriteNumber("id", b.Id.Value);
                w.WriteNumber("width", b.Width.Value);
                if (b.SourceId is { } sid) w.WriteNumber("source", sid.Value);
                else w.WriteNull("source");
                if (!b.CastsShadow) w.WriteBoolean("castsShadow", false);
                w.WritePropertyName("path");
                WritePath(w, b.Path);
                w.WriteEndObject();
            }
            w.WriteEndArray();

            w.WriteStartArray("pairPatterns");
            foreach (var (pair, pattern) in project.PairPatterns.OrderBy(kv => kv.Key.First).ThenBy(kv => kv.Key.Second))
            {
                w.WriteStartObject();
                w.WriteStartArray("sets");
                w.WriteNumberValue(pair.First.Value);
                w.WriteNumberValue(pair.Second.Value);
                w.WriteEndArray();
                w.WriteString("pattern", PatternName(pattern));
                w.WriteEndObject();
            }
            w.WriteEndArray();

            w.WriteStartObject("overrides");
            w.WriteNumber("nextSequence", project.Overrides.NextSequence);
            w.WriteStartArray("entries");
            foreach (var (pair, ov) in project.Overrides.Entries.OrderBy(kv => kv.Key.First).ThenBy(kv => kv.Key.Second))
            {
                w.WriteStartArray();
                w.WriteNumberValue(pair.First.Set.Value);
                w.WriteNumberValue(pair.First.Number);
                w.WriteNumberValue(pair.Second.Set.Value);
                w.WriteNumberValue(pair.Second.Number);
                w.WriteNumberValue(ov.Top == pair.First ? 0 : 1);
                w.WriteNumberValue(ov.Sequence);
                w.WriteEndArray();
            }
            w.WriteEndArray();
            w.WriteEndObject();

            w.WriteEndObject();
        }
        return buffer.ToArray();
    }

    private static void WriteSource(Utf8JsonWriter w, Source s, string baseDirectory)
    {
        w.WriteStartObject();
        w.WriteNumber("id", s.Id.Value);
        w.WriteNumber("widthPx", s.WidthPx);
        w.WriteNumber("heightPx", s.HeightPx);
        w.WriteStartObject("file");
        w.WriteString("absolutePath", s.File.Path);
        if (RelativePath(baseDirectory, s.File.Path) is { } rel) w.WriteString("relativePath", rel);
        else w.WriteNull("relativePath");
        if (s.File.Fingerprint is { } fp)
        {
            w.WriteNumber("sizeBytes", fp.SizeBytes);
            w.WriteString("sha256", fp.Sha256);
        }
        w.WriteEndObject();
        w.WriteStartObject("transform");
        w.WritePropertyName("offset");
        WritePoint(w, s.Transform.Offset);
        w.WriteNumber("scale", s.Transform.Scale);
        w.WriteNumber("rotationDeg", s.Transform.RotationDeg);
        w.WriteEndObject();
        w.WriteEndObject();
    }

    private static void WriteStripSet(Utf8JsonWriter w, StripSet set)
    {
        w.WriteStartObject();
        w.WriteNumber("id", set.Id.Value);
        w.WriteNumber("number", set.Number);
        if (set.Name is { } name) w.WriteString("name", name);
        w.WriteNumber("width", set.Width.Value);
        w.WriteStartObject("gap");
        w.WriteBoolean("enabled", set.Gap.Enabled);
        w.WriteNumber("width", set.Gap.Width.Value);
        w.WriteEndObject();
        if (!set.CastsShadow) w.WriteBoolean("castsShadow", false);
        w.WriteStartArray("sources");
        foreach (var id in set.SourceIds)
            w.WriteNumberValue(id.Value);
        w.WriteEndArray();
        w.WriteStartObject("geometry");
        switch (set.Geometry)
        {
            case StraightGeometry g:
                w.WriteString("type", "straight");
                w.WriteNumber("angleDeg", g.AngleDeg);
                w.WriteNumber("offset", g.Offset.Value);
                break;
            case SineGeometry g:
                w.WriteString("type", "sine");
                w.WriteNumber("angleDeg", g.AngleDeg);
                w.WriteNumber("amplitude", g.Amplitude.Value);
                w.WriteNumber("frequency", g.Frequency);
                w.WriteNumber("phaseDeg", g.PhaseDeg);
                break;
            case BezierGuideGeometry g:
                w.WriteString("type", "bezierGuide");
                w.WriteNumber("angleDeg", g.AngleDeg);
                w.WritePropertyName("path");
                WritePath(w, g.Path);
                break;
            default:
                throw new InvalidOperationException($"Unknown geometry {set.Geometry?.GetType().Name}.");
        }
        w.WriteEndObject();
        w.WriteEndObject();
    }

    private static void WritePoint(Utf8JsonWriter w, RelPoint p)
    {
        w.WriteStartArray();
        w.WriteNumberValue(p.X);
        w.WriteNumberValue(p.Y);
        w.WriteEndArray();
    }

    private static void WritePath(Utf8JsonWriter w, BezierPath path)
    {
        w.WriteStartArray();
        foreach (var p in path.Points)
            WritePoint(w, p);
        w.WriteEndArray();
    }

    /// <summary>'/'-separated path of <paramref name="absolutePath"/> relative to <paramref name="baseDirectory"/>, or null (other drive, not fully qualified).</summary>
    public static string? RelativePath(string baseDirectory, string absolutePath)
    {
        if (!Path.IsPathFullyQualified(absolutePath) || !Path.IsPathFullyQualified(baseDirectory))
            return null;
        var rel = Path.GetRelativePath(baseDirectory, absolutePath);
        if (Path.IsPathRooted(rel))
            return null;
        return rel.Replace(Path.DirectorySeparatorChar, '/');
    }

    // ---- Read ----

    /// <summary>
    /// Parses and validates a document. Throws <see cref="ProjectJsonException"/> (wrapped by <see cref="ProjectFile"/>)
    /// for a foreign document, a newer schema, damaged content or a model that fails <see cref="Project.Validate"/>.
    /// Source paths are returned as stored; resolving them against the disk is <see cref="ProjectFile.Load"/>'s job.
    /// </summary>
    internal static (Project Project, ValueList<StoredSourceLink> Links) Read(ReadOnlyMemory<byte> utf8)
    {
        var span = utf8.Span;
        var start = 0;
        if (span.StartsWith((ReadOnlySpan<byte>)[0xEF, 0xBB, 0xBF])) start = 3;
        while (start < span.Length && span[start] is (byte)' ' or (byte)'\t' or (byte)'\r' or (byte)'\n') start++;
        if (start >= span.Length || span[start] != (byte)'{')
            throw new ProjectJsonException(ProjectFileError.NotProjectFile, "not a JSON object");

        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(utf8[start..], ReaderOptions);
        }
        catch (JsonException e)
        {
            throw new ProjectJsonException(ProjectFileError.Corrupt, $"invalid JSON at line {e.LineNumber + 1}, byte {e.BytePositionInLine + 1}");
        }

        using (doc)
        {
            var root = doc.RootElement;
            if (!root.TryGetProperty("format", out var format) || format.ValueKind != JsonValueKind.String
                || format.GetString() != FormatName)
                throw new ProjectJsonException(ProjectFileError.NotProjectFile, "missing \"format\": \"pweave\"");
            var version = Int(Prop(root, "schemaVersion", "$"), "$.schemaVersion");
            if (version > SchemaVersion)
                throw new ProjectJsonException(ProjectFileError.NewerVersion, $"schema version {version}", version);
            if (version < 1)
                throw new ProjectJsonException(ProjectFileError.Corrupt, $"$.schemaVersion: {version} is not a valid version", version);

            try
            {
                var result = ReadV1(root);
                var errors = result.Project.Validate();
                if (errors.Count > 0)
                    throw new ProjectJsonException(ProjectFileError.InvalidModel, string.Join("; ", errors), version);
                return result;
            }
            catch (ProjectJsonException e) when (e.Version is null)
            {
                throw new ProjectJsonException(e.Error, e.Message, version);
            }
        }
    }

    private static (Project Project, ValueList<StoredSourceLink> Links) ReadV1(JsonElement root)
    {
        var c = Obj(root, "canvas", "$");
        var canvasRequest = Canvas.TryCreate(
            Long(Prop(c, "widthPx", "$.canvas"), "$.canvas.widthPx"),
            Long(Prop(c, "heightPx", "$.canvas"), "$.canvas.heightPx"),
            Num(Prop(c, "dpi", "$.canvas"), "$.canvas.dpi"));
        if (canvasRequest.Canvas is not { } canvas)
            throw new ProjectJsonException(ProjectFileError.InvalidModel, $"$.canvas: rejected ({canvasRequest.Errors})");

        var colorSpace = Str(Prop(root, "colorSpace", "$"), "$.colorSpace") switch
        {
            "srgb" => WorkingColorSpace.Srgb,
            "adobeRgb" => WorkingColorSpace.AdobeRgb,
            var other => throw Bad($"$.colorSpace: unknown value \"{other}\""),
        };

        var bg = Obj(root, "background", "$");
        var bgColor = Arr(Prop(bg, "color", "$.background"), "$.background.color", 3);
        var background = new Background(
            Bool(Prop(bg, "transparent", "$.background"), "$.background.transparent"),
            new ColorRgb8(Byte(bgColor[0], "$.background.color[0]"), Byte(bgColor[1], "$.background.color[1]"),
                Byte(bgColor[2], "$.background.color[2]")));

        var sh = Obj(root, "shadow", "$");
        var shOffset = Point(Prop(sh, "offset", "$.shadow"), "$.shadow.offset");
        var shadow = new ShadowSettings(
            Bool(Prop(sh, "enabled", "$.shadow"), "$.shadow.enabled"),
            new RelLength(Num(Prop(sh, "blur", "$.shadow"), "$.shadow.blur")),
            Num(Prop(sh, "opacity", "$.shadow"), "$.shadow.opacity"),
            new RelLength(shOffset.X), new RelLength(shOffset.Y));

        var ids = Obj(root, "nextIds", "$");
        var allocator = new IdAllocator(
            Int(Prop(ids, "source", "$.nextIds"), "$.nextIds.source"),
            Int(Prop(ids, "stripSet", "$.nextIds"), "$.nextIds.stripSet"),
            Int(Prop(ids, "bezierStrip", "$.nextIds"), "$.nextIds.bezierStrip"));

        var sources = new List<Source>();
        var links = new List<StoredSourceLink>();
        var srcArr = Arr(Prop(root, "sources", "$"), "$.sources");
        for (var i = 0; i < srcArr.Length; i++)
        {
            var at = $"$.sources[{i}]";
            var s = ObjOf(srcArr[i], at);
            var id = new SourceId(Int(Prop(s, "id", at), at + ".id"));
            var f = Obj(s, "file", at);
            var abs = Str(Prop(f, "absolutePath", at + ".file"), at + ".file.absolutePath");
            var relEl = Prop(f, "relativePath", at + ".file");
            var rel = relEl.ValueKind == JsonValueKind.Null ? null : Str(relEl, at + ".file.relativePath");
            SourceFingerprint? fp = null;
            var hasSize = f.TryGetProperty("sizeBytes", out var sizeEl);
            var hasHash = f.TryGetProperty("sha256", out var hashEl);
            if (hasSize != hasHash) throw Bad($"{at}.file: \"sizeBytes\" and \"sha256\" go together");
            if (hasSize)
            {
                fp = new SourceFingerprint(Long(sizeEl, at + ".file.sizeBytes"), Str(hashEl, at + ".file.sha256"));
                if (!fp.IsValid) throw Bad($"{at}.file: invalid size or SHA-256");
            }
            var t = Obj(s, "transform", at);
            var transform = new SourceTransform(
                Point(Prop(t, "offset", at + ".transform"), at + ".transform.offset"),
                Num(Prop(t, "scale", at + ".transform"), at + ".transform.scale"),
                Num(Prop(t, "rotationDeg", at + ".transform"), at + ".transform.rotationDeg"));
            sources.Add(new Source(id,
                Int(Prop(s, "widthPx", at), at + ".widthPx"),
                Int(Prop(s, "heightPx", at), at + ".heightPx"),
                new SourceFileRef(abs) { Fingerprint = fp },
                transform));
            links.Add(new StoredSourceLink(id, abs, rel));
        }

        var sets = new List<StripSet>();
        var setArr = Arr(Prop(root, "stripSets", "$"), "$.stripSets");
        for (var i = 0; i < setArr.Length; i++)
        {
            var at = $"$.stripSets[{i}]";
            var s = ObjOf(setArr[i], at);
            var gap = Obj(s, "gap", at);
            var setSources = Arr(Prop(s, "sources", at), at + ".sources")
                .Select((e, k) => new SourceId(Int(e, $"{at}.sources[{k}]")));
            var number = s.TryGetProperty("number", out var numberEl)
                ? Int(numberEl, at + ".number")
                : ProjectEdits.FreeSetNumber(sets.Select(x => x.Number));
            string? name = s.TryGetProperty("name", out var nameEl) ? Str(nameEl, at + ".name") : null;
            var setCasts = !s.TryGetProperty("castsShadow", out var setCastsEl) || Bool(setCastsEl, at + ".castsShadow");
            sets.Add(new StripSet(
                new StripSetId(Int(Prop(s, "id", at), at + ".id")),
                new RelLength(Num(Prop(s, "width", at), at + ".width")),
                new GapSettings(Bool(Prop(gap, "enabled", at + ".gap"), at + ".gap.enabled"),
                    new RelLength(Num(Prop(gap, "width", at + ".gap"), at + ".gap.width"))),
                ValueList<SourceId>.From(setSources))
            {
                Geometry = ReadGeometry(Obj(s, "geometry", at), at + ".geometry"),
                Number = number,
                Name = name,
                CastsShadow = setCasts,
            });
        }

        var beziers = new List<BezierStrip>();
        var bzArr = Arr(Prop(root, "bezierStrips", "$"), "$.bezierStrips");
        for (var i = 0; i < bzArr.Length; i++)
        {
            var at = $"$.bezierStrips[{i}]";
            var b = ObjOf(bzArr[i], at);
            var srcEl = Prop(b, "source", at);
            SourceId? src = srcEl.ValueKind == JsonValueKind.Null ? null : new SourceId(Int(srcEl, at + ".source"));
            beziers.Add(new BezierStrip(
                new BezierStripId(Int(Prop(b, "id", at), at + ".id")),
                new RelLength(Num(Prop(b, "width", at), at + ".width")),
                src)
            {
                Path = ReadPath(Prop(b, "path", at), at + ".path"),
                CastsShadow = !b.TryGetProperty("castsShadow", out var castsEl) || Bool(castsEl, at + ".castsShadow"),
            });
        }

        var patterns = ValueMap<SetPair, WeavePattern>.Empty;
        var patArr = Arr(Prop(root, "pairPatterns", "$"), "$.pairPatterns");
        for (var i = 0; i < patArr.Length; i++)
        {
            var at = $"$.pairPatterns[{i}]";
            var e = ObjOf(patArr[i], at);
            var pairEl = Arr(Prop(e, "sets", at), at + ".sets", 2);
            var a = new StripSetId(Int(pairEl[0], at + ".sets[0]"));
            var b = new StripSetId(Int(pairEl[1], at + ".sets[1]"));
            if (a == b) throw Bad($"{at}.sets: both sets are {a.Value}");
            var pair = new SetPair(a, b);
            if (patterns.ContainsKey(pair)) throw Bad($"{at}: duplicate pair");
            patterns = patterns.SetItem(pair, ParsePattern(Str(Prop(e, "pattern", at), at + ".pattern"), at + ".pattern"));
        }

        var ov = Obj(root, "overrides", "$");
        var nextSequence = Long(Prop(ov, "nextSequence", "$.overrides"), "$.overrides.nextSequence");
        var entries = ValueMap<StripPair, CrossingOverride>.Empty;
        var ovArr = Arr(Prop(ov, "entries", "$.overrides"), "$.overrides.entries");
        for (var i = 0; i < ovArr.Length; i++)
        {
            var at = $"$.overrides.entries[{i}]";
            var e = Arr(ovArr[i], at, 6);
            var first = new StripRef(new StripSetId(Int(e[0], at + "[0]")), Int(e[1], at + "[1]"));
            var second = new StripRef(new StripSetId(Int(e[2], at + "[2]")), Int(e[3], at + "[3]"));
            if (first == second) throw Bad($"{at}: both strips are {first}");
            var pair = new StripPair(first, second);
            var top = Int(e[4], at + "[4]") switch
            {
                0 => first,
                1 => second,
                var other => throw Bad($"{at}[4]: top must be 0 or 1, found {other}"),
            };
            if (entries.ContainsKey(pair)) throw Bad($"{at}: duplicate pair");
            entries = entries.SetItem(pair, new CrossingOverride(top, Long(e[5], at + "[5]")));
        }

        var project = new Project
        {
            Canvas = canvas,
            ColorSpace = colorSpace,
            Sources = ValueList<Source>.From(sources),
            StripSets = ValueList<StripSet>.From(sets),
            BezierStrips = ValueList<BezierStrip>.From(beziers),
            Background = background,
            Shadow = shadow,
            PairPatterns = patterns,
            Overrides = new OverrideMap(entries, nextSequence),
            Ids = allocator,
        };
        return (project, ValueList<StoredSourceLink>.From(links));
    }

    private static SetGeometry ReadGeometry(JsonElement g, string at)
    {
        var angle = Num(Prop(g, "angleDeg", at), at + ".angleDeg");
        return Str(Prop(g, "type", at), at + ".type") switch
        {
            "straight" => new StraightGeometry(angle, new RelLength(Num(Prop(g, "offset", at), at + ".offset"))),
            "sine" => new SineGeometry(angle,
                new RelLength(Num(Prop(g, "amplitude", at), at + ".amplitude")),
                Num(Prop(g, "frequency", at), at + ".frequency"),
                Num(Prop(g, "phaseDeg", at), at + ".phaseDeg")),
            "bezierGuide" => new BezierGuideGeometry(angle, ReadPath(Prop(g, "path", at), at + ".path")),
            var other => throw Bad($"{at}.type: unknown value \"{other}\""),
        };
    }

    private static BezierPath ReadPath(JsonElement e, string at)
    {
        var pts = Arr(e, at);
        return new BezierPath(ValueList<RelPoint>.From(pts.Select((p, k) => Point(p, $"{at}[{k}]"))));
    }

    private static RelPoint Point(JsonElement e, string at)
    {
        var xy = Arr(e, at, 2);
        return new RelPoint(Num(xy[0], at + "[0]"), Num(xy[1], at + "[1]"));
    }

    private static string ColorSpaceName(WorkingColorSpace cs) => cs switch
    {
        WorkingColorSpace.Srgb => "srgb",
        WorkingColorSpace.AdobeRgb => "adobeRgb",
        _ => throw new ArgumentOutOfRangeException(nameof(cs), cs, null),
    };

    private static string PatternName(WeavePattern p) => p switch
    {
        WeavePattern.Plain1x1 => "plain1x1",
        WeavePattern.Twill2x1 => "twill2x1",
        WeavePattern.Twill2x2 => "twill2x2",
        WeavePattern.Basket2x2 => "basket2x2",
        WeavePattern.Satin5 => "satin5",
        _ => throw new ArgumentOutOfRangeException(nameof(p), p, null),
    };

    private static WeavePattern ParsePattern(string name, string at) => name switch
    {
        "plain1x1" => WeavePattern.Plain1x1,
        "twill2x1" => WeavePattern.Twill2x1,
        "twill2x2" => WeavePattern.Twill2x2,
        "basket2x2" => WeavePattern.Basket2x2,
        "satin5" => WeavePattern.Satin5,
        _ => throw Bad($"{at}: unknown value \"{name}\""),
    };

    // ---- Typed access with JSON-path errors ----

    private static ProjectJsonException Bad(string detail) => new(ProjectFileError.Corrupt, detail);

    private static JsonElement Prop(JsonElement obj, string name, string at) =>
        obj.TryGetProperty(name, out var v) ? v : throw Bad($"{at}: missing \"{name}\"");

    private static JsonElement ObjOf(JsonElement e, string at) =>
        e.ValueKind == JsonValueKind.Object ? e : throw Bad($"{at}: expected object");

    private static JsonElement Obj(JsonElement parent, string name, string at) => ObjOf(Prop(parent, name, at), $"{at}.{name}");

    private static JsonElement[] Arr(JsonElement e, string at, int? length = null)
    {
        if (e.ValueKind != JsonValueKind.Array) throw Bad($"{at}: expected array");
        var items = e.EnumerateArray().ToArray();
        if (length is { } n && items.Length != n) throw Bad($"{at}: expected {n} items, found {items.Length}");
        return items;
    }

    private static double Num(JsonElement e, string at) =>
        e.ValueKind == JsonValueKind.Number && e.TryGetDouble(out var v) && double.IsFinite(v) ? v : throw Bad($"{at}: expected finite number");

    private static int Int(JsonElement e, string at) =>
        e.ValueKind == JsonValueKind.Number && e.TryGetInt32(out var v) ? v : throw Bad($"{at}: expected 32-bit integer");

    private static long Long(JsonElement e, string at) =>
        e.ValueKind == JsonValueKind.Number && e.TryGetInt64(out var v) ? v : throw Bad($"{at}: expected 64-bit integer");

    private static byte Byte(JsonElement e, string at) =>
        e.ValueKind == JsonValueKind.Number && e.TryGetByte(out var v) ? v : throw Bad($"{at}: expected integer 0-255");

    private static bool Bool(JsonElement e, string at) => e.ValueKind switch
    {
        JsonValueKind.True => true,
        JsonValueKind.False => false,
        _ => throw Bad($"{at}: expected true or false"),
    };

    private static string Str(JsonElement e, string at) =>
        e.ValueKind == JsonValueKind.String ? e.GetString()! : throw Bad($"{at}: expected string");
}
