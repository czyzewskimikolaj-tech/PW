using PhotoWeaving.Core.Collections;
using PhotoWeaving.Core.Model;

namespace PhotoWeaving.Core.Files;

/// <summary>Which stored location of a source was found on disk when the project was opened.</summary>
public enum SourceLinkResolution
{
    /// <summary>Found at the path relative to the project file (project moved together with its sources).</summary>
    Relative,
    /// <summary>Found at the stored absolute path.</summary>
    Absolute,
    /// <summary>Neither location exists; the source needs relinking (<see cref="SourceFiles.Relink"/>).</summary>
    Missing,
}

/// <summary>Where a source of an opened project was looked for and found.</summary>
public sealed record SourceLocation(SourceId Id, string Path, SourceLinkResolution Resolution, StoredSourceLink Stored)
{
    public bool IsMissing => Resolution == SourceLinkResolution.Missing;
}

/// <summary>Opened project: the model with resolved source paths, and how each source was found.</summary>
public sealed record LoadedProject(Project Project, ValueList<SourceLocation> Sources)
{
    public IEnumerable<SourceId> MissingSources => Sources.Where(s => s.IsMissing).Select(s => s.Id);
}

/// <summary>
/// Saving and opening <c>.pweave</c> files. Only project files are written; source files are never opened here.
/// </summary>
public static class ProjectFile
{
    public const string Extension = ".pweave";

    /// <summary>
    /// Writes <paramref name="project"/> atomically: a temporary file in the same directory is written and flushed, then
    /// renamed over <paramref name="path"/>, so a crash leaves either the old or the new file.
    /// </summary>
    /// <exception cref="ProjectFileException"><see cref="ProjectFileError.InvalidModel"/> when <see cref="Project.Validate"/>
    /// fails (nothing is written), <see cref="ProjectFileError.WriteFailed"/> when writing fails,
    /// <see cref="ProjectFileError.TargetIsSource"/> when <paramref name="path"/> is one of the project's source files
    /// (sources are never overwritten).</exception>
    public static void Save(Project project, string path)
    {
        var full = System.IO.Path.GetFullPath(path);
        Save(project, full, System.IO.Path.GetDirectoryName(full)!);
    }

    /// <summary>
    /// <see cref="Save(Project, string)"/> with relative source paths computed against <paramref name="baseDirectory"/>
    /// instead of the file's directory (recovery files stored away from the project).
    /// </summary>
    internal static void Save(Project project, string path, string baseDirectory)
    {
        ArgumentNullException.ThrowIfNull(project);
        var full = System.IO.Path.GetFullPath(path);
        var errors = project.Validate();
        if (errors.Count > 0)
            throw new ProjectFileException(ProjectFileError.InvalidModel, full, errors);
        if (project.Sources.FirstOrDefault(s => SamePath(s.File.Path, full)) is { } source)
            throw new ProjectFileException(ProjectFileError.TargetIsSource, full, [$"Target is the file of source {source.Id}."]);
        var bytes = ProjectJson.Write(project, baseDirectory);
        try
        {
            AtomicFile.Write(full, bytes);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            throw new ProjectFileException(ProjectFileError.WriteFailed, full, [e.Message], inner: e);
        }
    }

    /// <summary>Full-path comparison; case-insensitive on Windows, where the file system usually is.</summary>
    internal static bool SamePath(string a, string b) =>
        string.Equals(System.IO.Path.GetFullPath(a), System.IO.Path.GetFullPath(b),
            OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);

    /// <summary>
    /// Reads, validates (<see cref="Project.Validate"/>) and resolves source paths: the relative location first, then the
    /// absolute one; a source found at neither keeps its absolute path and is reported as missing.
    /// </summary>
    /// <exception cref="ProjectFileException">Any failure, with <see cref="ProjectFileException.Error"/> saying why.</exception>
    public static LoadedProject Load(string path)
    {
        var full = System.IO.Path.GetFullPath(path);
        return Load(full, System.IO.Path.GetDirectoryName(full)!);
    }

    /// <summary><see cref="Load(string)"/> resolving relative source paths against <paramref name="baseDirectory"/>.</summary>
    internal static LoadedProject Load(string path, string baseDirectory)
    {
        var full = System.IO.Path.GetFullPath(path);
        byte[] bytes;
        try
        {
            bytes = File.ReadAllBytes(full);
        }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException)
        {
            throw new ProjectFileException(ProjectFileError.NotFound, full, inner: e);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            throw new ProjectFileException(ProjectFileError.Unreadable, full, [e.Message], inner: e);
        }

        Project project;
        ValueList<StoredSourceLink> links;
        try
        {
            (project, links) = ProjectJson.Read(bytes);
        }
        catch (ProjectJsonException e)
        {
            throw new ProjectFileException(e.Error, full, e.Message.Split("; "), e.Version, e);
        }

        var locations = links.Select(l => Resolve(l, baseDirectory)).ToList();
        var sources = project.Sources.Select(s =>
        {
            var loc = locations.First(l => l.Id == s.Id);
            return loc.Path == s.File.Path ? s : s with { File = s.File with { Path = loc.Path } };
        });
        return new LoadedProject(project with { Sources = ValueList<Source>.From(sources) }, ValueList<SourceLocation>.From(locations));
    }

    private static SourceLocation Resolve(StoredSourceLink link, string directory)
    {
        if (link.RelativePath is { } rel)
        {
            var candidate = System.IO.Path.GetFullPath(System.IO.Path.Combine(directory,
                rel.Replace('/', System.IO.Path.DirectorySeparatorChar)));
            if (File.Exists(candidate))
                return new SourceLocation(link.Id, candidate, SourceLinkResolution.Relative, link);
        }
        return File.Exists(link.AbsolutePath)
            ? new SourceLocation(link.Id, link.AbsolutePath, SourceLinkResolution.Absolute, link)
            : new SourceLocation(link.Id, link.AbsolutePath, SourceLinkResolution.Missing, link);
    }
}

/// <summary>Write-to-temporary-then-rename, so readers never see a half-written file.</summary>
internal static class AtomicFile
{
    public static void Write(string path, ReadOnlySpan<byte> bytes)
    {
        var dir = Path.GetDirectoryName(path)!;
        var temp = Path.Combine(dir, $".{Path.GetFileName(path)}.{Guid.NewGuid():N}.tmp");
        try
        {
            using (var fs = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                fs.Write(bytes);
                fs.Flush(flushToDisk: true);
            }
            File.Move(temp, path, overwrite: true);
        }
        catch
        {
            TryDelete(temp);
            throw;
        }
    }

    public static void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // Leftover temporary file; harmless, the next write uses a new name.
        }
    }
}
