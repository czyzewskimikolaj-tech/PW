using PhotoWeaving.Core.Model;
using PhotoWeaving.Render.Sources;

namespace PhotoWeaving.App.CanvasView;

/// <summary>
/// What the canvas shows: the current project and the pixels (proxies) of its sources. Implemented by the project view
/// model; the canvas re-reads both after <see cref="SceneChanged"/>.
/// </summary>
public interface ICanvasSceneSource
{
    /// <summary>The project to preview; null shows an empty canvas area.</summary>
    Project? Project { get; }

    /// <summary>Source pixels by id; a source missing here renders transparent.</summary>
    IReadOnlyDictionary<SourceId, ISourceImage> Sources { get; }

    /// <summary>Raised on the UI thread after <see cref="Project"/> or <see cref="Sources"/> changed.</summary>
    event EventHandler? SceneChanged;
}

/// <summary>A settable <see cref="ICanvasSceneSource"/> (tests, the demo scene, simple hosts).</summary>
public sealed class CanvasScene : ICanvasSceneSource
{
    private static readonly IReadOnlyDictionary<SourceId, ISourceImage> NoSources = new Dictionary<SourceId, ISourceImage>();

    public CanvasScene(Project? project = null, IReadOnlyDictionary<SourceId, ISourceImage>? sources = null)
    {
        Project = project;
        Sources = sources ?? NoSources;
    }

    public Project? Project { get; private set; }

    public IReadOnlyDictionary<SourceId, ISourceImage> Sources { get; private set; }

    public event EventHandler? SceneChanged;

    /// <summary>Replaces the scene; call on the UI thread.</summary>
    public void Set(Project? project, IReadOnlyDictionary<SourceId, ISourceImage>? sources = null)
    {
        Project = project;
        if (sources is not null) Sources = sources;
        SceneChanged?.Invoke(this, EventArgs.Empty);
    }
}
