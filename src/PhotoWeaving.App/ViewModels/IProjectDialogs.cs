using PhotoWeaving.Core.Files;

namespace PhotoWeaving.App.ViewModels;

/// <summary>Answer to "save changes?" before New, Open or closing the window.</summary>
public enum SaveChangesAnswer
{
    Save,
    Discard,
    Cancel,
}

/// <summary>Answer to the recovery offer after a crash.</summary>
public enum RecoveryAnswer
{
    /// <summary>Open the recovered state.</summary>
    Recover,
    /// <summary>Delete the recovery file.</summary>
    Discard,
    /// <summary>Keep the recovery file and ask again next time.</summary>
    Later,
}

/// <summary>
/// File pickers and questions of the project workflow. The window implements it with Avalonia dialogs; tests use a
/// scripted fake, so the view models run headless. All texts come from <see cref="Localization.Localizer"/>.
/// </summary>
public interface IProjectDialogs
{
    /// <summary>Path of a <c>.pweave</c> file to open, or null when cancelled.</summary>
    Task<string?> PickProjectToOpenAsync();

    /// <summary>Target path for "Save as", or null when cancelled.</summary>
    Task<string?> PickProjectToSaveAsync(string suggestedFileName);

    /// <summary>Source images to import (JPEG, PNG, WebP, TIFF); empty when cancelled.</summary>
    Task<IReadOnlyList<string>> PickSourceFilesAsync();

    /// <summary>New location of a missing source, or null when cancelled.</summary>
    Task<string?> PickRelinkTargetAsync(string missingPath);

    Task<SaveChangesAnswer> AskSaveChangesAsync(string projectName);

    Task<RecoveryAnswer> AskRecoverAsync(RecoveryCandidate candidate);

    /// <summary>Informational or error message with a single OK button.</summary>
    Task ShowMessageAsync(string title, string message);

    /// <summary>Folder for exported files, starting at <paramref name="currentFolder"/>; null when cancelled.</summary>
    Task<string?> PickExportFolderAsync(string currentFolder);

    /// <summary>New cache folder, starting at <paramref name="currentDirectory"/>; null when cancelled.</summary>
    Task<string?> PickCacheDirectoryAsync(string currentDirectory);

    /// <summary>True when the listed existing files may be replaced by the export.</summary>
    Task<bool> ConfirmOverwriteAsync(IReadOnlyList<string> fileNames);

    /// <summary>True when the cache files the open project does not use may be deleted.</summary>
    Task<bool> ConfirmClearUnusedCacheAsync();
}
