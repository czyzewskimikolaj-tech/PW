using System.Diagnostics;
using System.Runtime.InteropServices;
using PhotoWeaving.App.CanvasView;
using PhotoWeaving.Core.Model;
using PhotoWeaving.Imaging.Color;
using PhotoWeaving.Imaging.Import;
using PhotoWeaving.Render.Sources;

namespace PhotoWeaving.App.ViewModels;

/// <summary>
/// <see cref="ICanvasSceneSource"/> over the open document: the current project of <see cref="ProjectViewModel"/> and
/// the editing proxies of <see cref="SourcesViewModel.GetProxy"/>. Rebuilt after <see cref="ProjectViewModel.ProjectChanged"/>
/// and <see cref="SourcesViewModel.ProxiesChanged"/> (both on the UI thread); a source without a proxy is left out and
/// renders transparent. Image instances are kept while proxy, source size and working space stay the same, so the
/// preview does not upload unchanged textures again.
/// A proxy whose profile is not the working space is converted once in the background (<see cref="WorkingSpaceProxy"/>,
/// 8 B/px held while the proxy and working space stay); until the conversion lands the proxy is shown unconverted
/// (<see cref="ProxySourceImage"/>), then <see cref="SceneChanged"/> swaps in <see cref="WorkingSpaceProxySourceImage"/>.
/// A failed conversion is dropped and reported in <see cref="ConversionError"/>; that proxy stays unconverted until its
/// proxy or the working space changes (no retry loop on a profile that cannot be read).
/// Must be created and used on the UI thread (the captured <see cref="SynchronizationContext"/>).
/// </summary>
public sealed class ProjectCanvasScene : ICanvasSceneSource, IDisposable
{
    private static readonly IReadOnlyDictionary<SourceId, ISourceImage> NoSources = new Dictionary<SourceId, ISourceImage>();

    private readonly ProjectViewModel _project;
    private readonly SynchronizationContext _ui;
    private readonly Dictionary<SourceId, Conversion> _conversions = new();
    private readonly Dictionary<SourceId, (ProxyImage Proxy, WorkingColorSpace Space)> _failed = new();
    private readonly Func<ProxyImage, WorkingColorSpace, CancellationToken, WorkingSpaceProxy?> _convert;
    private IReadOnlyDictionary<SourceId, ISourceImage> _sources = NoSources;
    private bool _disposed;

    public ProjectCanvasScene(ProjectViewModel project) : this(project, WorkingSpaceProxy.Convert)
    {
    }

    /// <summary>Test seam: <paramref name="convert"/> replaces <see cref="WorkingSpaceProxy.Convert"/>.</summary>
    internal ProjectCanvasScene(ProjectViewModel project, Func<ProxyImage, WorkingColorSpace, CancellationToken, WorkingSpaceProxy?> convert)
    {
        _project = project ?? throw new ArgumentNullException(nameof(project));
        _convert = convert ?? throw new ArgumentNullException(nameof(convert));
        _ui = SynchronizationContext.Current ?? throw new InvalidOperationException("Create the scene on the UI thread.");
        _project.ProjectChanged += OnProjectChanged;
        _project.Sources.ProxiesChanged += OnProxiesChanged;
        Rebuild();
    }

    public Project? Project => _disposed ? null : _project.Project;

    public IReadOnlyDictionary<SourceId, ISourceImage> Sources => _disposed ? NoSources : _sources;

    /// <summary>Colour conversions of proxies still running.</summary>
    public int PendingConversions => _conversions.Values.Count(c => !c.Task.IsCompleted);

    /// <summary>Memory held by converted proxies (<see cref="WorkingSpaceProxy.Bytes"/>), bytes.</summary>
    public long ConvertedBytes => _conversions.Values.Sum(c => c.Task.IsCompletedSuccessfully ? c.Task.Result?.Bytes ?? 0 : 0);

    /// <summary>The last failed colour conversion of a proxy (the proxy is shown unconverted); null when none failed.</summary>
    public Exception? ConversionError { get; private set; }

    /// <summary>Sources whose proxy is shown unconverted because its colour conversion failed.</summary>
    public IReadOnlyCollection<SourceId> FailedConversions => _failed.Keys;

    public event EventHandler? SceneChanged;

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _project.ProjectChanged -= OnProjectChanged;
        _project.Sources.ProxiesChanged -= OnProxiesChanged;
        foreach (var c in _conversions.Values) c.Cancel();
        _conversions.Clear();
        _sources = NoSources;
        SceneChanged?.Invoke(this, EventArgs.Empty);
    }

    private void OnProjectChanged(object? sender, ProjectChangedEventArgs e) => Refresh();

    private void OnProxiesChanged(object? sender, EventArgs e) => Refresh();

    private void Refresh()
    {
        if (_disposed) return;
        Rebuild();
        SceneChanged?.Invoke(this, EventArgs.Empty);
    }

    private void Rebuild()
    {
        var project = _project.Project;
        var space = project.ColorSpace;
        var next = new Dictionary<SourceId, ISourceImage>();
        var same = true;
        var live = new HashSet<SourceId>();
        foreach (var source in project.Sources)
        {
            if (_project.Sources.GetProxy(source.Id) is not { } proxy) continue;
            var converted = Converted(source.Id, proxy, space, live);
            _sources.TryGetValue(source.Id, out var old);
            ISourceImage image;
            if (converted is not null)
            {
                image = old is WorkingSpaceProxySourceImage w && w.Matches(converted, source)
                    ? w
                    : new WorkingSpaceProxySourceImage(converted, source);
            }
            else
            {
                image = old is ProxySourceImage p && p.Matches(proxy, source, space)
                    ? p
                    : new ProxySourceImage(proxy, source, space);
            }
            next[source.Id] = image;
            same &= ReferenceEquals(image, old);
        }
        foreach (var id in _conversions.Keys.Where(id => !live.Contains(id)).ToList())
        {
            _conversions[id].Cancel();
            _conversions.Remove(id);
        }
        foreach (var id in _failed.Keys.Where(id => !live.Contains(id)).ToList()) _failed.Remove(id);
        if (same && next.Count == _sources.Count) return;
        _sources = next;
    }

    /// <summary>
    /// The finished working-space copy of <paramref name="proxy"/>, or null while it is converting or when no
    /// conversion is needed. Starts the conversion on first sight of a proxy / working space pair.
    /// </summary>
    private WorkingSpaceProxy? Converted(SourceId id, ProxyImage proxy, WorkingColorSpace space, HashSet<SourceId> live)
    {
        if (_conversions.TryGetValue(id, out var c) && (!ReferenceEquals(c.Proxy, proxy) || c.Space != space))
        {
            c.Cancel();
            _conversions.Remove(id);
            c = null;
        }
        if (c is null)
        {
            if (WorkingSpaceProxy.IsIdentity(proxy, space)) return null;
            live.Add(id);
            if (_failed.TryGetValue(id, out var failed) && ReferenceEquals(failed.Proxy, proxy) && failed.Space == space) return null;
            _failed.Remove(id);
            c = new Conversion(proxy, space, _convert);
            _conversions[id] = c;
            var started = c;
            c.Task.ContinueWith(t => _ui.Post(_ => Completed(id, started), null), CancellationToken.None,
                TaskContinuationOptions.NotOnCanceled, TaskScheduler.Default);
        }
        live.Add(id);
        return c.Task.IsCompletedSuccessfully ? c.Task.Result : null;
    }

    /// <summary>A conversion finished (UI thread): on failure it leaves the dictionary and is reported.</summary>
    private void Completed(SourceId id, Conversion conversion)
    {
        if (conversion.Task.Exception is { } error && _conversions.TryGetValue(id, out var current) && ReferenceEquals(current, conversion))
        {
            _conversions.Remove(id);
            _failed[id] = (conversion.Proxy, conversion.Space);
            ConversionError = error.InnerExceptions.Count == 1 ? error.InnerException : error;
            Trace.TraceError($"Preview colour conversion of source {id.Value}: {ConversionError}");
        }
        Refresh();
    }

    private sealed class Conversion
    {
        private readonly CancellationTokenSource _cancel = new();

        public Conversion(ProxyImage proxy, WorkingColorSpace space,
            Func<ProxyImage, WorkingColorSpace, CancellationToken, WorkingSpaceProxy?> convert)
        {
            Proxy = proxy;
            Space = space;
            var token = _cancel.Token;
            Task = System.Threading.Tasks.Task.Run(() => convert(proxy, space, token), token);
        }

        public ProxyImage Proxy { get; }

        public WorkingColorSpace Space { get; }

        public Task<WorkingSpaceProxy?> Task { get; }

        public void Cancel() => _cancel.Cancel();
    }
}

/// <summary>
/// A proxy converted to the working space (<see cref="WorkingSpaceProxy"/>) for the preview renderer: straight 16-bit
/// RGBA, the values the export reads from the same proxy. Scale = model source size / proxy size per axis. Thread-safe.
/// </summary>
public sealed class WorkingSpaceProxySourceImage : ISourceImage
{
    public WorkingSpaceProxySourceImage(WorkingSpaceProxy pixels, Source source)
    {
        Pixels = pixels ?? throw new ArgumentNullException(nameof(pixels));
        ArgumentNullException.ThrowIfNull(source);
        SourceWidthPx = source.WidthPx;
        SourceHeightPx = source.HeightPx;
        ScaleX = (double)source.WidthPx / pixels.Width;
        ScaleY = (double)source.HeightPx / pixels.Height;
    }

    public WorkingSpaceProxy Pixels { get; }

    public int SourceWidthPx { get; }

    public int SourceHeightPx { get; }

    public WorkingColorSpace WorkingSpace => Pixels.Space;

    public int Width => Pixels.Width;

    public int Height => Pixels.Height;

    public double ScaleX { get; }

    public double ScaleY { get; }

    public SourceSampleType SampleType => SourceSampleType.UInt16;

    public SourceAlphaMode AlphaMode => SourceAlphaMode.Straight;

    public bool Matches(WorkingSpaceProxy pixels, Source source) =>
        ReferenceEquals(pixels, Pixels) && source.WidthPx == SourceWidthPx && source.HeightPx == SourceHeightPx;

    public void ReadRegion(int x, int y, int width, int height, Span<byte> destination, int strideBytes)
    {
        if (x < 0 || y < 0 || width < 0 || height < 0 || x + width > Width || y + height > Height)
            throw new ArgumentOutOfRangeException(nameof(x), "Region outside the image.");
        var bytes = MemoryMarshal.AsBytes(Pixels.Samples.Span);
        int rowBytes = width * 8, sourceStride = Width * 8;
        for (var row = 0; row < height; row++)
            bytes.Slice((y + row) * sourceStride + x * 8, rowBytes).CopyTo(destination.Slice(row * strideBytes, rowBytes));
    }
}

/// <summary>
/// A <see cref="ProxyImage"/> read by the preview renderer without copying: 8-bit premultiplied RGBA rows straight from
/// <see cref="ProxyImage.Pixels"/>, scale = model source size / proxy size per axis. The proxy keeps the source profile;
/// the pixels are used as working-space values. That is exact when the profile is the working space (untagged file in
/// an sRGB project, or the embedded ICC equal to the working-space profile, <see cref="MatchesWorkingSpace"/>);
/// <see cref="ProjectCanvasScene"/> uses it for other profiles only while their conversion runs. Thread-safe: the
/// proxy is immutable.
/// </summary>
public sealed class ProxySourceImage : ISourceImage
{
    public ProxySourceImage(ProxyImage proxy, Source source, WorkingColorSpace workingSpace)
    {
        Proxy = proxy ?? throw new ArgumentNullException(nameof(proxy));
        ArgumentNullException.ThrowIfNull(source);
        SourceWidthPx = source.WidthPx;
        SourceHeightPx = source.HeightPx;
        WorkingSpace = workingSpace;
        ScaleX = (double)source.WidthPx / proxy.Width;
        ScaleY = (double)source.HeightPx / proxy.Height;
        MatchesWorkingSpace = WorkingSpaceProxy.IsIdentity(proxy, workingSpace);
    }

    public ProxyImage Proxy { get; }

    public int SourceWidthPx { get; }

    public int SourceHeightPx { get; }

    public WorkingColorSpace WorkingSpace { get; }

    /// <summary>The proxy profile is the working space, so its pixels are exact working-space values.</summary>
    public bool MatchesWorkingSpace { get; }

    public int Width => Proxy.Width;

    public int Height => Proxy.Height;

    public double ScaleX { get; }

    public double ScaleY { get; }

    public SourceSampleType SampleType => SourceSampleType.UInt8;

    public SourceAlphaMode AlphaMode => SourceAlphaMode.Premultiplied;

    public bool Matches(ProxyImage proxy, Source source, WorkingColorSpace workingSpace) =>
        ReferenceEquals(proxy, Proxy) && source.WidthPx == SourceWidthPx && source.HeightPx == SourceHeightPx
        && workingSpace == WorkingSpace;

    public void ReadRegion(int x, int y, int width, int height, Span<byte> destination, int strideBytes)
    {
        if (x < 0 || y < 0 || width < 0 || height < 0 || x + width > Width || y + height > Height)
            throw new ArgumentOutOfRangeException(nameof(x), "Region outside the image.");
        var pixels = Proxy.Pixels.Span;
        int rowBytes = width * ProxyImage.BytesPerPixel, sourceStride = Proxy.RowBytes;
        for (var row = 0; row < height; row++)
            pixels.Slice((y + row) * sourceStride + x * ProxyImage.BytesPerPixel, rowBytes)
                .CopyTo(destination.Slice(row * strideBytes, rowBytes));
    }
}
