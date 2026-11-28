using System.Diagnostics;
using PhotoWeaving.Core.Files;
using PhotoWeaving.Core.Model;
using PhotoWeaving.Imaging.Cache;
using PhotoWeaving.Imaging.Sources;

namespace PhotoWeaving.Cli.Commands;

/// <summary>
/// An opened <c>.pweave</c> with its sources served by <see cref="ProjectSources"/> over a cache directory, waited until
/// every source has settled (<see cref="SourceStage.Ready"/>, <see cref="SourceStage.ProxyOnly"/>). Source files are only read.
/// </summary>
internal sealed class ProjectSession : IDisposable
{
    private ProjectSession(string path, Project project, CacheStore store, ProjectSources sources)
    {
        ProjectPath = path;
        Project = project;
        Store = store;
        Sources = sources;
    }

    public string ProjectPath { get; }

    public Project Project { get; }

    public CacheStore Store { get; }

    public ProjectSources Sources { get; }

    /// <param name="relinks">Source id → new file, for sources moved away from both stored locations.</param>
    /// <exception cref="CliException"><see cref="ExitCodes.ProjectFile"/> or <see cref="ExitCodes.Sources"/>.</exception>
    public static ProjectSession Open(string path, IReadOnlyDictionary<int, string> relinks, CacheSettings cache, TimeSpan wait,
        TextWriter err, CancellationToken cancellationToken)
    {
        LoadedProject loaded;
        try
        {
            loaded = ProjectFile.Load(path);
        }
        catch (ProjectFileException e)
        {
            var details = e.Details.Count > 0 ? ": " + string.Join("; ", e.Details.Take(3)) : "";
            throw new CliException(ExitCodes.ProjectFile, $"Cannot open project {e.FilePath} ({e.Error}){details}");
        }

        var project = loaded.Project;
        foreach (var (id, file) in relinks)
        {
            if (project.Sources.All(s => s.Id.Value != id))
                throw new CliException(ExitCodes.Usage, $"--source {id}: the project has no source {id}.");
            if (!File.Exists(file)) throw new CliException(ExitCodes.Sources, $"--source {id}: file not found: {file}");
            var relinked = SourceFiles.Relink(project, new SourceId(id), file, cancellationToken);
            project = relinked.Project;
            if (relinked.Check.State == SourceFileState.Changed)
                err.WriteLine($"warning: source {id} relinked to a file with different content: {file}");
        }

        var checks = SourceFiles.CheckAll(project, cancellationToken);
        var missing = checks.Where(c => c.State == SourceFileState.Missing).ToList();
        if (missing.Count > 0)
        {
            var list = string.Join("; ", missing.Select(c => $"{c.Id.Value}: {project.GetSource(c.Id).File.Path}"));
            throw new CliException(ExitCodes.Sources, $"Missing source files (relink with --source ID=PATH): {list}");
        }

        foreach (var c in checks.Where(c => c.State == SourceFileState.Changed))
            err.WriteLine($"warning: source {c.Id.Value} changed since the project was saved; its proxy and pyramid are rebuilt: {project.GetSource(c.Id).File.Path}");

        CacheStore store;
        try
        {
            store = CacheStore.Open(cache);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException)
        {
            throw new CliException(ExitCodes.Failure, $"Cannot open cache directory {cache.Directory}: {e.Message}");
        }

        var sources = new ProjectSources(store, project.Canvas.LongSidePx);
        var session = new ProjectSession(Path.GetFullPath(path), project, store, sources);
        try
        {
            foreach (var c in checks) sources.Add(c.Id, project.GetSource(c.Id).File.Path, c.Current!);
            session.WaitSettled(wait, cancellationToken);
            return session;
        }
        catch
        {
            session.Dispose();
            throw;
        }
    }

    private void WaitSettled(TimeSpan wait, CancellationToken cancellationToken)
    {
        var watch = Stopwatch.StartNew();
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var snapshot = Sources.Current;
            var states = Project.Sources.Select(s => snapshot[s.Id]).ToList();
            if (states.FirstOrDefault(s => s?.Stage == SourceStage.Failed) is { } failed)
                throw new CliException(ExitCodes.Sources,
                    $"Source {failed.Id.Value} cannot be read ({failed.Error}): {Project.GetSource(failed.Id).File.Path}");
            if (states.All(s => s?.Stage is SourceStage.Ready or SourceStage.ProxyOnly)) return;
            if (watch.Elapsed > wait)
                throw new CliException(ExitCodes.Sources, "Sources not ready in time: "
                    + string.Join("; ", states.Select(s => s is null ? "?" : $"{s.Id.Value}:{s.Stage} {s.BuildProgress:P0}")));
            Thread.Sleep(20);
        }
    }

    public void Dispose()
    {
        Sources.Dispose();
        Store.Dispose();
    }
}
