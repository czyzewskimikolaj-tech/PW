using System.Security.Cryptography;
using System.Text;

namespace PhotoWeaving.Core.Files;

/// <summary>A recovery file left by autosave. <see cref="ProjectPath"/> is null for a project that was never saved.</summary>
public sealed record RecoveryCandidate(string RecoveryPath, string? ProjectPath, DateTime WrittenUtc);

/// <summary>
/// Recovery files: <c>.pweave</c> documents (same format and schema version) written by <see cref="Autosave"/>.
/// A recovery file is offered when it is newer than the project file it belongs to.
/// </summary>
public static class Recovery
{
    public const string Extension = ProjectFile.Extension + ".autosave";

    private const string UntitledPrefix = "untitled-";

    /// <summary>
    /// Recovery file of a saved project: always in <paramref name="recoveryDirectory"/>, never next
    /// to the project; the name is the SHA-256 (hex) of the full project path, case-folded on Windows.
    /// </summary>
    public static string PathFor(string recoveryDirectory, string projectPath)
    {
        var full = Path.GetFullPath(projectPath);
        var key = OperatingSystem.IsWindows() ? full.ToUpperInvariant() : full;
        var hash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(key)));
        return Path.Combine(Path.GetFullPath(recoveryDirectory), hash + Extension);
    }

    /// <summary>Recovery file of a never-saved project in one application session, in <paramref name="recoveryDirectory"/>.</summary>
    public static string UntitledPath(string recoveryDirectory, Guid session) =>
        Path.Combine(Path.GetFullPath(recoveryDirectory), $"{UntitledPrefix}{session:N}{Extension}");

    /// <summary>
    /// The recovery file of <paramref name="projectPath"/> if it is newer than the project file, or the project file
    /// no longer exists; otherwise null.
    /// </summary>
    public static RecoveryCandidate? Find(string projectPath, string recoveryDirectory)
    {
        var full = Path.GetFullPath(projectPath);
        var project = new FileInfo(full);
        var projectTime = project.Exists ? project.LastWriteTimeUtc : DateTime.MinValue;
        var recovery = new FileInfo(PathFor(recoveryDirectory, full));
        return recovery.Exists && recovery.LastWriteTimeUtc > projectTime
            ? new RecoveryCandidate(recovery.FullName, full, recovery.LastWriteTimeUtc)
            : null;
    }

    /// <summary>Recovery files of never-saved projects in <paramref name="recoveryDirectory"/>, newest first.</summary>
    public static IReadOnlyList<RecoveryCandidate> FindUntitled(string recoveryDirectory)
    {
        var dir = new DirectoryInfo(Path.GetFullPath(recoveryDirectory));
        if (!dir.Exists) return [];
        return dir.EnumerateFiles(UntitledPrefix + "*" + Extension)
            .OrderByDescending(f => f.LastWriteTimeUtc)
            .Select(f => new RecoveryCandidate(f.FullName, null, f.LastWriteTimeUtc))
            .ToList();
    }

    /// <summary>
    /// Opens a recovery file like a project. Relative source paths resolve against the project's folder (they were
    /// written against it), for an untitled project against the recovery directory.
    /// </summary>
    /// <exception cref="ProjectFileException">As <see cref="ProjectFile.Load(string)"/>.</exception>
    public static LoadedProject Load(RecoveryCandidate candidate)
    {
        ArgumentNullException.ThrowIfNull(candidate);
        var baseDirectory = Path.GetDirectoryName(candidate.ProjectPath ?? Path.GetFullPath(candidate.RecoveryPath))!;
        return ProjectFile.Load(candidate.RecoveryPath, baseDirectory);
    }
}
