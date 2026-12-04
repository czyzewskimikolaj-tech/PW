using System.Collections.Concurrent;
using PhotoWeaving.Core.Collections;
using PhotoWeaving.Core.Geometry;
using PhotoWeaving.Core.Model;
using PhotoWeaving.Core.Weave;
using PhotoWeaving.Render.Sources;
using PhotoWeaving.Render.Textures;
using PhotoWeaving.Render.Tiles;
using SkiaSharp;

namespace PhotoWeaving.Render.Shader;

/// <summary>
/// The weave shader of one project version on one frame: scene data, order map and guide textures,
/// compiled variants, and per-tile SkSL shaders with tile-relative uniforms and source crops as children
/// (<see cref="WeaveSksl"/>). Regular sets only; single Bézier strips come with the layer atlases.
/// Thread-safe for building shaders of different tiles concurrently.
/// </summary>
public sealed partial class WeaveShader : IDisposable
{
    private const int MaxCachedEffects = 256;
    private static readonly ConcurrentDictionary<string, SKRuntimeEffect> Effects = new();
    private static readonly ConcurrentDictionary<string, string> FailedSksl = new();
    private readonly ConcurrentDictionary<ShaderVariant, SKRuntimeEffect> _effects = new();
    private readonly ConcurrentDictionary<ShaderVariant, UInt128> _programIds = new();
    private readonly ConcurrentDictionary<ShaderVariant, string> _failed = new();
    private readonly ConcurrentDictionary<ShaderVariant, int> _lengths = new();
    private const int MaxCachedLengths = 4096;
    private static readonly ConcurrentDictionary<(string Scene, ShaderVariant Variant), int> Lengths = new();

    private readonly ShaderScene _scene;
    private readonly string _skslKey;
    private readonly OrderMapTexture? _order;
    private readonly bool _ownsOrder;
    private readonly GuideTable? _table;
    private readonly SKImage? _guide;
    private readonly SKShader? _orderShader;
    private readonly SKShader? _guideShader;

    private WeaveShader(Project project, IReadOnlyDictionary<SourceId, ISourceImage> sources, PixelFrame frame, TilePlanOptions? layerOptions,
        OrderMapTexture? sharedOrder = null, BezierBakePool? bakePool = null)
    {
        LayerOptions = layerOptions ?? TilePlanOptions.Default;
        _bakePool = bakePool ?? new BezierBakePool();
        _scene = ShaderScene.Create(project, sources, frame);
        _skslKey = WeaveSksl.SceneKey(_scene);
        if (_scene.Sets.Count >= 2 || (_scene.Sets.Count >= 1 && _scene.Beziers.Count > 0))
        {
            _ownsOrder = sharedOrder is null;
            _order = sharedOrder ?? new OrderMapTexture(OrderMap.Bake(project));
            _orderShader = _order.Image.ToRawShader(SKShaderTileMode.Clamp, SKShaderTileMode.Clamp, OrderMapTexture.Sampling);
        }
        if (_scene.AnyGuide)
        {
            _table = GuideTable.Build(project.StripSets, frame);
            _guide = GuideTexture.Create(_table);
            _guideShader = _guide.ToRawShader(SKShaderTileMode.Clamp, SKShaderTileMode.Clamp, OrderMapTexture.Sampling);
        }
        FullVariant = new ShaderVariant(ValueList<int>.From(Enumerable.Range(0, _scene.Sets.Count)),
            SourcesOf(Enumerable.Range(0, _scene.Sets.Count)), _scene.ShadowOn, _scene.HasOverrides,
            OverrideCycles: _scene.HasOverrideCycles, ReceiverNeighbours: _scene.ReceiverNeighbours,
            CasterNeighbours: _scene.CasterNeighbours,
            Casters: _scene.Sets.Aggregate(0, (mask, s) => s.CastsShadow ? mask | 1 << s.Position : mask));
    }

    /// <summary>
    /// Shader of <paramref name="project"/> on <paramref name="frame"/> (default: the canvas at full size). Sources
    /// missing from <paramref name="sources"/> render transparent. Single Bézier strips come from per-tile layer
    /// atlases (<see cref="TilePlan"/>).
    /// </summary>
    /// <param name="layerOptions">Layer atlas capacity of the tile plan (default: the atlas slots; tests lower it).</param>
    public static WeaveShader Create(Project project, IReadOnlyDictionary<SourceId, ISourceImage> sources, PixelFrame? frame = null,
        TilePlanOptions? layerOptions = null)
    {
        ArgumentNullException.ThrowIfNull(project);
        ArgumentNullException.ThrowIfNull(sources);
        return new WeaveShader(project, sources, frame ?? PixelFrame.Of(project.Canvas), layerOptions);
    }

    /// <summary>
    /// <see cref="Create"/> with the order map texture of <paramref name="project"/> kept by the caller across project
    /// versions (<see cref="OrderMap.Update"/>, the preview); the shader does not dispose it. With
    /// <paramref name="bakePool"/> the Bézier bake buffers come from the caller's pool (shared by successive frames).
    /// </summary>
    internal static WeaveShader Create(Project project, IReadOnlyDictionary<SourceId, ISourceImage> sources, PixelFrame frame,
        OrderMapTexture sharedOrder, BezierBakePool? bakePool = null) =>
        new(project, sources, frame, null, sharedOrder, bakePool);

    /// <summary>Source slots of the scene (index = slot j of the SkSL uniforms), null where the source has no image.</summary>
    internal IReadOnlyList<SourceSlot?> SourceSlots => _scene.Sources;

    public Project Project => _scene.Project;
    public PixelFrame Frame => _scene.Frame;

    /// <summary>Variant with every set of the project.</summary>
    public ShaderVariant FullVariant { get; }

    /// <summary>Variant for a tile: the sets whose strips or shadows can reach it (<see cref="ShaderScene.Touches"/>).</summary>
    public ShaderVariant VariantFor(TileRect tile)
    {
        var sets = Enumerable.Range(0, _scene.Sets.Count).Where(i => _scene.Touches(_scene.Sets[i], tile)).ToArray();
        return FullVariant with { Sets = ValueList<int>.From(sets), Sources = SourcesOf(sets) };
    }

    /// <summary>
    /// Variant for a block of a tile whose crops are <paramref name="crops"/>: <paramref name="tileVariant"/> reduced to
    /// what the block contains (<see cref="ShaderScene.Reduce"/>). Renders the block's bytes of the tile variant.
    /// </summary>
    internal ShaderVariant VariantFor(TileRect block, ShaderVariant tileVariant, TileCrops crops) =>
        _scene.Reduce(tileVariant, block, crops.Opaque);

    public string Sksl(ShaderVariant variant) => WeaveSksl.Build(_scene, variant);

    /// <summary>
    /// Length of <see cref="Sksl"/> of <paramref name="variant"/>, generated once per variant and shared by the shaders of
    /// scenes with the same <see cref="WeaveSksl.SceneKey"/>: the preview creates a shader for every project version,
    /// and a drag that only moves geometry would otherwise generate the SkSL of every cell again in each frame.
    /// </summary>
    internal int SkslLength(ShaderVariant variant) => _lengths.GetOrAdd(variant, v =>
    {
        var key = (_skslKey, v);
        if (Lengths.TryGetValue(key, out var length)) return length;
        length = Sksl(v).Length;
        if (Lengths.Count >= MaxCachedLengths) Lengths.Clear();
        Lengths.TryAdd(key, length);
        return length;
    });

    /// <summary>The key of this shader's scene in the shared SkSL length cache (tests).</summary>
    internal string SkslSceneKey => _skslKey;

    private ValueList<int> SourcesOf(IEnumerable<int> sets) =>
        ValueList<int>.From(sets.SelectMany(i => _scene.Sets[i].Sources).Where(s => s >= 0).Distinct().Order());

    internal SKRuntimeEffect Effect(ShaderVariant variant) =>
        Compile(variant, out var errors) ?? throw new InvalidOperationException($"SkSL compile failed ({variant}): {errors}");

    /// <summary>
    /// Identity of the compiled program of <paramref name="variant"/>: a hash of its SkSL, equal across shader
    /// instances and across recompiles of the same SkSL (the shared effect cache may hand out a new object).
    /// </summary>
    internal UInt128 ProgramId(ShaderVariant variant)
    {
        Effect(variant);
        return _programIds[variant];
    }

    private static UInt128 ProgramIdOf(string sksl) =>
        System.Buffers.Binary.BinaryPrimitives.ReadUInt128LittleEndian(
            System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(sksl)));

    /// <summary>
    /// Whether <paramref name="variant"/> compiles: false when its program exceeds the Skia SkSL size limit
    /// (<see cref="SizeLimitError"/>); any other compile error throws.
    /// </summary>
    internal bool Fits(ShaderVariant variant)
    {
        if (Compile(variant, out var errors) is not null) return true;
        if (errors?.Contains(SizeLimitError, StringComparison.Ordinal) == true) return false;
        throw new InvalidOperationException($"SkSL compile failed ({variant}): {errors}");
    }

    /// <summary>Skia's compile error of a program over its size limit.</summary>
    internal const string SizeLimitError = "program is too large";

    private SKRuntimeEffect? Compile(ShaderVariant variant, out string? errors)
    {
        errors = null;
        if (_effects.TryGetValue(variant, out var mine)) return mine;
        if (_failed.TryGetValue(variant, out errors)) return null;
        var sksl = Sksl(variant);
        if (FailedSksl.TryGetValue(sksl, out errors))
        {
            _failed.TryAdd(variant, errors);
            return null;
        }
        if (!Effects.TryGetValue(sksl, out var effect))
        {
            effect = SKRuntimeEffect.CreateShader(sksl, out errors);
            if (effect is null)
            {
                if (FailedSksl.Count >= MaxCachedEffects) FailedSksl.Clear();
                FailedSksl.TryAdd(sksl, errors ?? "");
                _failed.TryAdd(variant, errors ?? "");
                return null;
            }
            if (Effects.Count >= MaxCachedEffects) Effects.Clear();
            effect = Effects.GetOrAdd(sksl, effect);
        }
        _programIds.TryAdd(variant, ProgramIdOf(sksl));
        return _effects.GetOrAdd(variant, effect);
    }

    /// <summary>
    /// Variant of <paramref name="cell"/> that depends on the cell alone, not on the tile drawing it: the cell's sets
    /// reduced to its content with no source counted opaque. It holds every part of a block variant of the cell
    /// (<see cref="VariantFor(TileRect, ShaderVariant, TileCrops)"/>): opaque sources of a tile only remove code.
    /// </summary>
    internal ShaderVariant CellVariant(TileRect cell) => _scene.Reduce(VariantFor(cell), cell, 0);

    /// <summary>Source crops of <paramref name="tile"/> for <paramref name="variant"/> and its reductions (disposed with <paramref name="owned"/>).</summary>
    internal TileCrops Crops(TileRect tile, ShaderVariant variant, List<IDisposable> owned)
    {
        var reach = 1.0;
        if (variant.Shadow)
            foreach (var i in variant.Sets) reach = Math.Max(reach, _scene.Sets[i].Shadow.SampleReach + 1);
        if (_scene.ShadowOn)
            foreach (var b in _scene.Beziers) reach = Math.Max(reach, b.Shadow.SampleReach + 1);
        var crops = new Dictionary<int, SourceCrop>();
        var opaque = 0;
        var bezierSources = Enumerable.Range(0, _scene.Sources.Count).Where(j => (_scene.BezierSources >> j & 1) != 0);
        foreach (var j in variant.Sources.Concat(bezierSources).Distinct())
        {
            var src = _scene.Sources[j] ?? throw new InvalidOperationException($"Source slot {j} has no image.");
            var crop = SourceCrop.Read(src.Image, SourceCrop.RegionFor(src, _scene.Frame, tile, reach));
            owned.Add(crop);
            crops[j] = crop;
            if (crop.Opaque) opaque |= 1 << j;
        }
        return new TileCrops(tile, crops, opaque);
    }

    /// <summary>
    /// SkSL shader for <paramref name="tile"/>: drawn at local (0, 0) – (width, height) it renders the tile's pixels
    /// (premultiplied, encoded in the working space). The created child shaders and images go to <paramref name="owned"/>;
    /// the caller disposes them after drawing.
    /// </summary>
    internal SKShader Build(TileRect tile, ShaderVariant variant, List<IDisposable> owned) =>
        Build(variant, Crops(tile, variant, owned), owned);

    /// <summary>Shader drawn at the local coordinates of <paramref name="crops"/>' tile, with a variant for that tile or a block of it.</summary>
    internal SKShader Build(ShaderVariant variant, TileCrops crops, List<IDisposable> owned)
    {
        var tile = crops.Tile;
        var effect = Effect(variant);
        var f = _scene.Frame;
        var u = new SKRuntimeEffectUniforms(effect)
        {
            ["uTile"] = new[] { (float)(tile.X - f.CentreX), (float)(tile.Y - f.CentreY) },
            ["uBg"] = new[] { (float)_scene.Background.R, (float)_scene.Background.G, (float)_scene.Background.B, (float)_scene.Background.A },
            ["uOpacity"] = (float)_scene.ShadowOpacity,
        };
        for (var i = 0; i < variant.Sets.Count; i++)
        {
            var set = _scene.Sets[variant.Sets[i]];
            var axes = set.Layout.Axes;
            u[$"uSetA{i}"] = new[] { (float)axes.AlongX, (float)axes.AlongY, (float)set.PitchPx, (float)set.HalfWidthPx };
            u[$"uSetG{i}"] = GeometryUniform(set);
            u[$"uSetR{i}"] = new[] { (float)(GuideTable.RowsPerSet * set.Position), (float)set.Min, 0f, 0f };
            var sh = set.Shadow;
            u[$"uShd{i}"] = new[] { (float)sh.OffsetX, (float)sh.OffsetY, (float)sh.Radius, (float)sh.RampWidth };
        }

        var children = new SKRuntimeEffectChildren(effect);
        if (variant.Sets.Count >= 2 || (variant.BezierLayers > 0 && variant.Sets.Count >= 1)) children["uOrder"] = _orderShader;
        if (variant.BezierLayers > 0) BindLayers(variant, crops, u, children);
        if (variant.Sets.Any(i => _scene.Sets[i].Kind == CentrelineKind.Guide)) children["uGuide"] = _guideShader;
        var cropSizes = new List<SourceTextureSize>();
        foreach (var j in variant.Sources)
        {
            var src = _scene.Sources[j] ?? throw new InvalidOperationException($"Source slot {j} has no image.");
            var crop = crops.Sources[j];
            cropSizes.Add(new SourceTextureSize(crop.Width, crop.Height, 16));
            var m = src.CentredToModel;
            u[$"uSrcX{j}"] = new[] { (float)m.M11, (float)m.M12, (float)m.Dx };
            u[$"uSrcY{j}"] = new[] { (float)m.M21, (float)m.M22, (float)m.Dy };
            u[$"uSrcE{j}"] = new[] { (float)src.ModelWidth, (float)src.ModelHeight, (float)src.OutputPxPerSourcePx, 0f };
            u[$"uSrcS{j}"] = new[] { (float)src.Image.ScaleX, (float)src.Image.ScaleY };
            var shift = SourceCrop.CoordinateShift;
            var child = crop.Image.ToShader(SKShaderTileMode.Clamp, SKShaderTileMode.Clamp,
                new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.None), SKMatrix.CreateTranslation(crop.X + shift, crop.Y + shift));
            owned.Add(child);
            children[$"uSrc{j}"] = child;
        }
        TextureBudget.Plan(cropSizes, variant.Sets.Count, variant.BezierLayers > 0 ? _scene.Beziers.Count : 0);
        var shader = effect.ToShader(u, children);
        owned.Add(shader);
        return shader;
    }

    private float[] GeometryUniform(SetSlot set)
    {
        var geometry = _scene.Project.StripSets[set.Position].Geometry;
        var f = _scene.Frame;
        switch (geometry)
        {
            case StraightGeometry:
                return [(float)set.Layout.Centreline.Evaluate(0).Position, 0f, 0f, 0f];
            case SineGeometry s:
                return [(float)f.ToPixels(s.Amplitude), (float)(2 * Math.PI * s.Frequency / f.LongSidePx), (float)(s.PhaseDeg * Math.PI / 180), 0f];
            default:
                var row = _table!.Rows[set.Position];
                return [(float)row.AlongStartPx, (float)row.NodeSpacingPx, (float)row.PositionBasePx, (float)row.PositionStepPx];
        }
    }

    public void Dispose()
    {
        _orderShader?.Dispose();
        _guideShader?.Dispose();
        if (_ownsOrder) _order?.Dispose();
        _guide?.Dispose();
    }
}

/// <summary>Source crops read once for a tile; bit j of <see cref="Opaque"/>: the crop of source slot j has alpha 1 everywhere.</summary>
internal sealed record TileCrops(TileRect Tile, IReadOnlyDictionary<int, SourceCrop> Sources, int Opaque)
{
    /// <summary>Layer atlases of the tile (scenes with single Bézier strips).</summary>
    public BezierTileLayers? Layers { get; init; }
}
