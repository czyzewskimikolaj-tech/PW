using PhotoWeaving.Core.Geometry;
using PhotoWeaving.Core.Model;
using PhotoWeaving.Render.Reference;
using PhotoWeaving.Render.Shader;
using PhotoWeaving.Render.Sources;
using PhotoWeaving.Render.Textures;
using PhotoWeaving.Render.Tiles;
using SkiaSharp;

namespace PhotoWeaving.Render.Preview;

/// <summary>
/// Everything the preview keeps for one project version on one frame: the weave shader, per-cell shaders (built once,
/// drawn every frame), Bézier layer atlases per plan tile, SkSL-limit verdicts and the background reference results of
/// cells over the limit. Used from the render thread; reference results arrive from worker threads under <see cref="_sync"/>.
/// </summary>
internal sealed class PreviewFrameState : IDisposable
{
    private readonly PreviewOptions _options;
    private readonly Dictionary<int, SourceCrop> _crops;
    private readonly int _opaque;
    private readonly Dictionary<(int X, int Y), Cell> _cells = new();
    private readonly Dictionary<TileRect, LayerEntry> _layers = new();
    private readonly Dictionary<TileRect, ReferenceEntry> _reference = new();
    private readonly HashSet<TileRect> _requested = new();
    private readonly HashSet<TileRect> _failed = new();
    private readonly Lazy<ReferenceRenderer> _referenceRenderer;
    private readonly CancellationTokenSource _cts = new();
    private readonly object _sync = new();
    private readonly HashSet<UInt128>? _programs;
    private const int MaxPrograms = 256;
    private long _layerBytes;
    private bool _disposed;

    public PreviewFrameState(Project project, IReadOnlyDictionary<SourceId, ISourceImage> sources, PixelFrame frame,
        OrderMapTexture order, IReadOnlyDictionary<SourceId, PreviewSourceTexture> textures, PreviewOptions options,
        BezierBakePool? bakePool = null, HashSet<UInt128>? programs = null)
    {
        Frame = frame;
        _options = options;
        _programs = programs;
        Shader = WeaveShader.Create(project, sources, frame, order, bakePool);
        _referenceRenderer = new Lazy<ReferenceRenderer>(() => ReferenceRenderer.Create(project, sources, frame), LazyThreadSafetyMode.ExecutionAndPublication);
        _crops = new Dictionary<int, SourceCrop>();
        var below = new List<SourceId>();
        foreach (var slot in Shader.SourceSlots)
        {
            if (slot is null || !textures.TryGetValue(slot.Id, out var texture)) continue;
            _crops[slot.Index] = texture.Crop;
            if (texture.Crop.Opaque) _opaque |= 1 << slot.Index;
            if (slot.OutputPxPerSourcePx * Math.Min(slot.Image.ScaleX, slot.Image.ScaleY) > 1 + 1e-9) below.Add(slot.Id);
        }
        SourcesBelowFrameResolution = below;
    }

    public PixelFrame Frame { get; }

    public WeaveShader Shader { get; }

    public IReadOnlyList<SourceId> SourcesBelowFrameResolution { get; }

    public long LastUsed { get; set; }

    public CancellationToken Cancellation => _cts.Token;

    public int CachedCells => _cells.Count;

    /// <summary>Shader pieces built so far (each once per frame state unless evicted).</summary>
    public long Builds { get; private set; }

    public long LayerBakes { get; private set; }

    /// <summary>Longest SkSL of the shader pieces built so far; counted only with <see cref="PreviewOptions.MaxShaderSkslLength"/>.</summary>
    public int LongestShaderSksl { get; private set; }

    /// <summary>The cell at (<paramref name="x"/>, <paramref name="y"/>) is built.</summary>
    public bool HasCell(int x, int y) => _cells.ContainsKey((x, y));

    /// <summary>
    /// Programs new to the renderer that renders at rest may still draw (<see cref="PreviewOptions.NewProgramsAfterCompleteFrame"/>);
    /// set by the renderer before each render, used up by the cells built again in it.
    /// </summary>
    public int NewProgramAllowance { get; set; }

    /// <summary>
    /// The cell of the frame grid at (<paramref name="x"/>, <paramref name="y"/>), built on first use. A cell built
    /// without a program new to the renderer (<see cref="PreviewOptions.NewProgramsInMotion"/>) is built again at rest:
    /// at once, or with <see cref="PreviewOptions.NewProgramsAfterCompleteFrame"/> when <see cref="NewProgramAllowance"/>
    /// is left or one of its programs has been drawn since.
    /// </summary>
    public Cell CellAt(int x, int y, long stamp, bool motion = false)
    {
        if (_cells.TryGetValue((x, y), out var cell) && cell.Provisional && !motion
            && (!_options.NewProgramsAfterCompleteFrame || NewProgramAllowance > 0 || cell.Pieces.Any(p => p.NewProgram is { } np && _programs!.Contains(np))))
        {
            _cells.Remove((x, y));
            cell.Dispose();
            cell = null;
        }
        if (cell is null)
        {
            cell = Build(new TileRect(x, y, Math.Min(_options.CellSize, Frame.WidthPx - x), Math.Min(_options.CellSize, Frame.HeightPx - y)), stamp, motion);
            _cells[(x, y)] = cell;
        }
        cell.Stamp = stamp;
        foreach (var p in cell.Pieces)
            if (p.Layers is not null) p.Layers.Stamp = stamp;
        return cell;
    }

    private Cell Build(TileRect rect, long stamp, bool motion)
    {
        var pieces = new List<Piece>(1);
        if (!Shader.HasBeziers)
            pieces.Add(BuildPiece(rect, rect, null, null, motion));
        else
            foreach (var (piece, tile) in Shader.Pieces(rect))
            {
                var layers = Layers(tile, stamp);
                pieces.Add(BuildPiece(piece, tile.Rect, tile, layers, motion));
            }
        return new Cell(rect, pieces);
    }

    private Piece BuildPiece(TileRect piece, TileRect anchor, PlannedTile? planned, LayerEntry? layers, bool motion)
    {
        Builds++;
        var crops = new TileCrops(anchor, _crops, _opaque) { Layers = layers?.Layers };
        var tileVariant = Shader.VariantFor(anchor);
        var v = Shader.VariantFor(piece, tileVariant, crops);
        if (layers is not null) v = Shader.WithLayers(v, piece, layers.Layers);
        if (_options.MaxShaderSkslLength is { } max)
        {
            var length = Shader.SkslLength(v);
            if (length > max) return new Piece(piece, anchor, null, [], layers);
            LongestShaderSksl = Math.Max(LongestShaderSksl, length);
        }

        var verdict = Shader.CellVariant(piece);
        if (layers is not null) verdict = Shader.WithLayers(verdict, piece, layers.Layers);
        if (!Shader.Fits(verdict)) return new Piece(piece, anchor, null, [], layers);

        if (_programs is not null)
        {
            var program = Shader.ProgramId(v);
            if (!_programs.Contains(program)
                && (motion ? !_options.NewProgramsInMotion : _options.NewProgramsAfterCompleteFrame && NewProgramAllowance-- <= 0))
                return new Piece(piece, anchor, null, [], layers) { NewProgram = program };
            if (_programs.Count >= MaxPrograms) _programs.Clear();
            _programs.Add(program);
        }

        var owned = new List<IDisposable>();
        var shader = Shader.Build(v, crops, owned);
        return new Piece(piece, anchor, shader, owned, layers);
    }

    private LayerEntry Layers(PlannedTile tile, long stamp)
    {
        if (_layers.TryGetValue(tile.Rect, out var entry)) return entry;
        var owned = new List<IDisposable>();
        var layers = Shader.BakeLayers(tile.Rect, tile, owned);
        LayerBakes++;
        var cols = BezierLayerAtlas.Width / layers.Size;
        var rows = Math.Max(1, (layers.SlotCount + cols - 1) / cols) * layers.Size;
        var bytes = 3L * BezierLayerAtlas.Width * rows * BezierLayerAtlas.BytesPerTexel;
        entry = new LayerEntry(tile.Rect, layers, owned, bytes) { Stamp = stamp };
        _layers[tile.Rect] = entry;
        _layerBytes += bytes;
        return entry;
    }

    /// <summary>
    /// The finished reference image of <paramref name="piece"/>, or null (then the piece is requested once).
    /// <paramref name="failed"/>: its render failed (<see cref="MarkFailed"/>); it is not requested again.
    /// </summary>
    public SKImage? ReferenceImage(TileRect piece, long stamp, out bool request, out bool failed)
    {
        lock (_sync)
        {
            request = false;
            failed = false;
            if (_reference.TryGetValue(piece, out var done))
            {
                done.Stamp = stamp;
                return done.Image;
            }
            if (_failed.Contains(piece))
            {
                failed = true;
                return null;
            }
            request = _requested.Add(piece);
            return null;
        }
    }

    /// <summary>The reference render of a requested piece threw (worker thread); the piece is no longer pending.</summary>
    public void MarkFailed(TileRect piece)
    {
        lock (_sync) _failed.Add(piece);
    }

    /// <summary>Computes the reference pixels of <paramref name="piece"/> (worker thread) on at most <paramref name="maxThreads"/> threads (−1: no limit).</summary>
    public void RunReference(TileRect piece, int maxThreads = -1)
    {
        if (_cts.IsCancellationRequested) return;
        var bytes = _referenceRenderer.Value.Render8(piece, maxThreads);
        if (_cts.IsCancellationRequested) return;
        var info = new SKImageInfo(piece.Width, piece.Height, SKColorType.Rgba8888, SKAlphaType.Premul);
        var image = SKImage.FromPixelCopy(info, bytes) ?? throw new InvalidOperationException("Reference image failed.");
        lock (_sync)
        {
            if (_disposed)
            {
                image.Dispose();
                return;
            }
            _reference[piece] = new ReferenceEntry(image) { Stamp = LastUsed };
        }
    }

    /// <summary>Forgets a requested piece that was never computed (job dropped), so it can be requested again.</summary>
    public void Unrequest(TileRect piece)
    {
        lock (_sync) _requested.Remove(piece);
    }

    /// <summary>Drops cells, layer atlases and reference images beyond the caps, oldest first, never those of <paramref name="stamp"/>.</summary>
    public void Trim(long stamp)
    {
        if (_cells.Count > _options.MaxCachedCells)
            foreach (var cell in _cells.Values.Where(c => c.Stamp != stamp).OrderBy(c => c.Stamp).Take(_cells.Count - _options.MaxCachedCells / 2).ToArray())
            {
                _cells.Remove((cell.Rect.X, cell.Rect.Y));
                cell.Dispose();
            }
        if (_layerBytes > _options.MaxLayerBytes)
            foreach (var entry in _layers.Values.Where(e => e.Stamp != stamp).OrderBy(e => e.Stamp).ToArray())
            {
                if (_layerBytes <= _options.MaxLayerBytes / 2) break;
                foreach (var cell in _cells.Values.Where(c => c.Pieces.Any(p => p.Layers == entry)).ToArray())
                {
                    _cells.Remove((cell.Rect.X, cell.Rect.Y));
                    cell.Dispose();
                }
                _layers.Remove(entry.Tile);
                _layerBytes -= entry.Bytes;
                entry.Dispose();
            }
        lock (_sync)
            if (_reference.Count > _options.MaxReferenceCells)
                foreach (var (piece, entry) in _reference.Where(e => e.Value.Stamp != stamp).OrderBy(e => e.Value.Stamp)
                             .Take(_reference.Count - _options.MaxReferenceCells / 2).ToArray())
                {
                    _reference.Remove(piece);
                    _requested.Remove(piece);
                    entry.Image.Dispose();
                }
    }

    public void Dispose()
    {
        _cts.Cancel();
        foreach (var cell in _cells.Values) cell.Dispose();
        _cells.Clear();
        foreach (var entry in _layers.Values) entry.Dispose();
        _layers.Clear();
        lock (_sync)
        {
            _disposed = true;
            foreach (var entry in _reference.Values) entry.Image.Dispose();
            _reference.Clear();
        }
        Shader.Dispose();
    }

    /// <summary>One cell of the frame grid: its pieces (one per plan tile it meets; one without Bézier strips).</summary>
    internal sealed class Cell(TileRect rect, List<Piece> pieces) : IDisposable
    {
        public TileRect Rect { get; } = rect;
        public List<Piece> Pieces { get; } = pieces;
        public long Stamp { get; set; }

        /// <summary>A piece waits for a program new to the renderer: the reference draws it until the cell is built at rest.</summary>
        public bool Provisional { get; } = pieces.Any(p => p.NewProgram is not null);

        public void Dispose()
        {
            foreach (var p in Pieces) p.Dispose();
        }
    }

    /// <summary>
    /// A drawable part of a cell: <see cref="Shader"/> drawn at local coordinates of <see cref="Anchor"/> (the tile its
    /// uniforms and layer atlases are relative to), or null when the piece is over the SkSL limit (reference render).
    /// </summary>
    internal sealed class Piece(TileRect rect, TileRect anchor, SKShader? shader, List<IDisposable> owned, LayerEntry? layers) : IDisposable
    {
        public TileRect Rect { get; } = rect;
        public TileRect Anchor { get; } = anchor;
        public SKShader? Shader { get; } = shader;
        public LayerEntry? Layers { get; } = layers;

        /// <summary>The program of its shader (<see cref="WeaveShader.ProgramId"/>), built without it because the renderer has not drawn that program yet.</summary>
        public UInt128? NewProgram { get; init; }

        public void Dispose()
        {
            for (var i = owned.Count - 1; i >= 0; i--) owned[i].Dispose();
        }
    }

    internal sealed class LayerEntry(TileRect tile, BezierTileLayers layers, List<IDisposable> owned, long bytes) : IDisposable
    {
        public TileRect Tile { get; } = tile;
        public BezierTileLayers Layers { get; } = layers;
        public long Bytes { get; } = bytes;
        public long Stamp { get; set; }

        public void Dispose() => owned.ForEach(d => d.Dispose());
    }

    private sealed class ReferenceEntry(SKImage image)
    {
        public SKImage Image { get; } = image;
        public long Stamp { get; set; }
    }
}
