using PhotoWeaving.Core.Collections;
using PhotoWeaving.Core.Model;

namespace PhotoWeaving.Core.Files;

/// <summary>What "Zbierz pliki" did with one source.</summary>
public enum CollectOutcome
{
    /// <summary>Copied into the collection folder and relinked to the copy.</summary>
    Copied,
    /// <summary>An identical file was already in the folder; relinked to it without keeping a new copy.</summary>
    Reused,
    /// <summary>The source already lies in the collection folder; nothing done.</summary>
    AlreadyCollected,
    /// <summary>The source file is missing; its link is unchanged.</summary>
    Missing,
}

/// <summary>Per-source result. <see cref="ContentChanged"/>: the copied bytes differ from the stored fingerprint (rebuild proxy).</summary>
public sealed record CollectedSource(SourceId Id, CollectOutcome Outcome, string Path, bool ContentChanged);

/// <summary>
/// <see cref="Project"/> has the sources relinked to the copies (made with <see cref="ProjectEdits.SetSourceFile"/>);
/// apply it through <c>ProjectHistory.Apply</c> so the relink is one undo step, then save.
/// </summary>
public sealed record CollectResult(Project Project, ValueList<CollectedSource> Sources);

/// <summary>
/// "Zbierz pliki": copies source files into a folder next to the project and relinks the sources to the
/// copies. Originals are only read; existing files in the folder are never overwritten.
/// </summary>
public static class CollectFiles
{
    public const string DefaultFolderName = "Sources";

    public static string FolderFor(string projectFilePath, string folderName = DefaultFolderName) =>
        Path.Combine(Path.GetDirectoryName(Path.GetFullPath(projectFilePath))!, folderName);

    /// <summary>
    /// Copies every existing source into <see cref="FolderFor"/>. Each copy is written to a temporary file, re-read and
    /// compared with the bytes read from the original, then renamed without overwriting. A file in the folder with the
    /// same content is reused. On failure or cancellation the temporary file, the copies made by this call and the
    /// folder (if this call created it and it is empty) are removed, and the exception propagates; the project is not
    /// changed. <paramref name="progress"/> receives the number of bytes copied since the previous report.
    /// </summary>
    public static CollectResult Collect(Project project, string projectFilePath, string folderName = DefaultFolderName,
        IProgress<long>? progress = null, CancellationToken cancel = default)
    {
        ArgumentNullException.ThrowIfNull(project);
        var folder = FolderFor(projectFilePath, folderName);
        var createdFolder = false;
        var results = new List<CollectedSource>();
        var next = project;
        try
        {
            foreach (var source in project.Sources)
            {
                cancel.ThrowIfCancellationRequested();
                var original = Path.GetFullPath(source.File.Path);
                if (!File.Exists(original))
                {
                    results.Add(new CollectedSource(source.Id, CollectOutcome.Missing, source.File.Path, false));
                    continue;
                }
                if (IsInside(original, folder))
                {
                    results.Add(new CollectedSource(source.Id, CollectOutcome.AlreadyCollected, original, false));
                    continue;
                }

                if (!Directory.Exists(folder))
                {
                    Directory.CreateDirectory(folder);
                    createdFolder = true;
                }
                var (target, fingerprint, outcome) = CopyOrReuse(original, folder, progress, cancel);
                var changed = source.File.Fingerprint is { } stored && stored != fingerprint;
                next = ProjectEdits.SetSourceFile(next, source.Id, new SourceFileRef(target) { Fingerprint = fingerprint });
                results.Add(new CollectedSource(source.Id, outcome, target, changed));
            }
        }
        catch
        {
            foreach (var copied in results.Where(r => r.Outcome == CollectOutcome.Copied))
                AtomicFile.TryDelete(copied.Path);
            if (createdFolder)
                TryDeleteEmptyDirectory(folder);
            throw;
        }
        return new CollectResult(next, ValueList<CollectedSource>.From(results));
    }

    private static (string Target, SourceFingerprint Fingerprint, CollectOutcome Outcome) CopyOrReuse(
        string original, string folder, IProgress<long>? progress, CancellationToken cancel)
    {
        var temp = Path.Combine(folder, $".{Guid.NewGuid():N}.tmp");
        try
        {
            SourceFingerprint read;
            using (var src = SourceFiles.OpenRead(original))
            using (var dst = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                read = SourceFiles.Hash(src, cancel, copyTo: dst, progress: progress);
                dst.Flush(flushToDisk: true);
            }
            var written = SourceFiles.ComputeFingerprint(temp, cancel);
            if (written != read)
                throw new IOException($"Copy of {original} does not match the original.");

            foreach (var candidate in CandidateNames(folder, Path.GetFileName(original)))
            {
                if (File.Exists(candidate))
                {
                    if (new FileInfo(candidate).Length != read.SizeBytes
                        || SourceFiles.ComputeFingerprint(candidate, cancel) != read)
                        continue;
                    AtomicFile.TryDelete(temp);
                    return (candidate, read, CollectOutcome.Reused);
                }
                try
                {
                    File.Move(temp, candidate, overwrite: false);
                    return (candidate, read, CollectOutcome.Copied);
                }
                catch (IOException) when (File.Exists(candidate))
                {
                    // Appeared meanwhile; try the next name.
                }
            }
            throw new IOException($"No free file name for {original} in {folder}.");
        }
        catch
        {
            AtomicFile.TryDelete(temp);
            throw;
        }
    }

    /// <summary>"name.ext", then "name (2).ext", "name (3).ext", …</summary>
    private static IEnumerable<string> CandidateNames(string folder, string fileName)
    {
        yield return Path.Combine(folder, fileName);
        var stem = Path.GetFileNameWithoutExtension(fileName);
        var ext = Path.GetExtension(fileName);
        for (var k = 2; k < 10_000; k++)
            yield return Path.Combine(folder, $"{stem} ({k}){ext}");
    }

    private static bool IsInside(string file, string folder)
    {
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        var prefix = Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder)) + Path.DirectorySeparatorChar;
        return file.StartsWith(prefix, comparison);
    }

    private static void TryDeleteEmptyDirectory(string folder)
    {
        try
        {
            if (Directory.Exists(folder) && !Directory.EnumerateFileSystemEntries(folder).Any())
                Directory.Delete(folder);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // Left in place; empty folder.
        }
    }
}
