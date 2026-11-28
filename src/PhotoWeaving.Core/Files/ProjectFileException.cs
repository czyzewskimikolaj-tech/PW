namespace PhotoWeaving.Core.Files;

/// <summary>Why a project or recovery file could not be read or written. The UI builds the message from PL/EN resources.</summary>
public enum ProjectFileError
{
    /// <summary>The file does not exist.</summary>
    NotFound,
    /// <summary>The file exists but could not be read (access denied, sharing violation, device error).</summary>
    Unreadable,
    /// <summary>The file is not a <c>.pweave</c> document (not a JSON object, or the format marker is missing).</summary>
    NotProjectFile,
    /// <summary>Written by a newer version of the application (<see cref="ProjectFileException.FoundVersion"/> &gt; <see cref="ProjectJson.SchemaVersion"/>).</summary>
    NewerVersion,
    /// <summary>Broken JSON or a missing/mistyped field; <see cref="ProjectFileException.Details"/> names the JSON path.</summary>
    Corrupt,
    /// <summary>Well-formed file whose content violates model invariants (<see cref="Model.Project.Validate"/>).</summary>
    InvalidModel,
    /// <summary>Writing the file (or its temporary file) failed; the previous file, if any, is unchanged.</summary>
    WriteFailed,
    /// <summary>The target path is one of the project's source files; nothing is written (sources are never overwritten).</summary>
    TargetIsSource,
}

/// <summary>Described failure of a project file operation. <see cref="Exception.Message"/> is English, for logs.</summary>
public sealed class ProjectFileException : Exception
{
    public ProjectFileError Error { get; }
    public string FilePath { get; }
    /// <summary>Schema version found in the file, when it was read.</summary>
    public int? FoundVersion { get; }
    /// <summary>JSON paths or invariant violations explaining <see cref="Error"/>.</summary>
    public IReadOnlyList<string> Details { get; }

    public ProjectFileException(ProjectFileError error, string filePath, IReadOnlyList<string>? details = null,
        int? foundVersion = null, Exception? inner = null)
        : base(BuildMessage(error, filePath, details, foundVersion), inner)
    {
        Error = error;
        FilePath = filePath;
        FoundVersion = foundVersion;
        Details = details ?? [];
    }

    private static string BuildMessage(ProjectFileError error, string filePath, IReadOnlyList<string>? details, int? version)
    {
        var text = error switch
        {
            ProjectFileError.NotFound => "Project file not found",
            ProjectFileError.Unreadable => "Project file cannot be read",
            ProjectFileError.NotProjectFile => "Not a PhotoWeaving project file",
            ProjectFileError.NewerVersion => $"Project file uses schema version {version}, this application reads up to {ProjectJson.SchemaVersion}",
            ProjectFileError.Corrupt => "Project file is damaged",
            ProjectFileError.InvalidModel => "Project file content is inconsistent",
            ProjectFileError.WriteFailed => "Project file could not be written",
            ProjectFileError.TargetIsSource => "Target is a source file of the project",
            _ => error.ToString(),
        };
        var detail = details is { Count: > 0 } ? ": " + string.Join("; ", details.Take(5)) : "";
        return $"{text} ({filePath}){detail}";
    }
}

/// <summary>Malformed content found while parsing; converted to <see cref="ProjectFileException"/> with the file path.</summary>
internal sealed class ProjectJsonException(ProjectFileError error, string detail, int? version = null) : Exception(detail)
{
    public ProjectFileError Error { get; } = error;
    public int? Version { get; } = version;
}
