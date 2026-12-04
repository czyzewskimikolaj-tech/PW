using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Platform.Storage;
using PhotoWeaving.App.Localization;
using PhotoWeaving.App.ViewModels;
using PhotoWeaving.Core.Files;

namespace PhotoWeaving.App.Views.Dialogs;

/// <summary><see cref="IProjectDialogs"/> with the platform file pickers and modal question windows over <paramref name="owner"/>.</summary>
public sealed class AvaloniaProjectDialogs(Window owner) : IProjectDialogs
{
    private static readonly string[] ImagePatterns = ["*.jpg", "*.jpeg", "*.png", "*.webp", "*.tif", "*.tiff"];

    private static FilePickerFileType ProjectType => new(Localizer.Instance["FileType_Project"])
    {
        Patterns = ["*" + ProjectFile.Extension],
    };

    private static FilePickerFileType ImageType => new(Localizer.Instance["FileType_Images"])
    {
        Patterns = ImagePatterns,
    };

    public async Task<string?> PickProjectToOpenAsync()
    {
        var files = await owner.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = Localizer.Instance["Dialog_Open_Title"],
            AllowMultiple = false,
            FileTypeFilter = [ProjectType],
        });
        return files.Count > 0 ? files[0].TryGetLocalPath() : null;
    }

    public async Task<string?> PickProjectToSaveAsync(string suggestedFileName)
    {
        var file = await owner.StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = Localizer.Instance["Dialog_SaveAs_Title"],
            SuggestedFileName = suggestedFileName,
            DefaultExtension = ProjectFile.Extension.TrimStart('.'),
            FileTypeChoices = [ProjectType],
            ShowOverwritePrompt = true,
        });
        return file?.TryGetLocalPath();
    }

    public async Task<IReadOnlyList<string>> PickSourceFilesAsync()
    {
        var files = await owner.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = Localizer.Instance["Dialog_Import_Title"],
            AllowMultiple = true,
            FileTypeFilter = [ImageType],
        });
        return files.Select(f => f.TryGetLocalPath()).OfType<string>().ToList();
    }

    public async Task<string?> PickRelinkTargetAsync(string missingPath)
    {
        var files = await owner.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = string.Format(CultureInfo.CurrentCulture, Localizer.Instance["Dialog_Relink_Title"],
                Path.GetFileName(missingPath)),
            AllowMultiple = false,
            FileTypeFilter = [ImageType],
        });
        return files.Count > 0 ? files[0].TryGetLocalPath() : null;
    }

    public async Task<SaveChangesAnswer> AskSaveChangesAsync(string projectName)
    {
        var text = string.Format(CultureInfo.CurrentCulture, Localizer.Instance["Dialog_SaveChanges_Text"], projectName);
        var choice = await PromptWindow.ShowAsync(owner, Localizer.Instance["Dialog_SaveChanges_Title"], text,
            [Localizer.Instance["Dialog_Save"], Localizer.Instance["Dialog_DontSave"], Localizer.Instance["Dialog_Cancel"]]);
        return choice switch
        {
            0 => SaveChangesAnswer.Save,
            1 => SaveChangesAnswer.Discard,
            _ => SaveChangesAnswer.Cancel,
        };
    }

    public async Task<RecoveryAnswer> AskRecoverAsync(RecoveryCandidate candidate)
    {
        var name = candidate.ProjectPath is { } path
            ? Path.GetFileNameWithoutExtension(path)
            : Localizer.Instance["Project_Untitled"];
        var when = candidate.WrittenUtc.ToLocalTime().ToString("g", CultureInfo.CurrentCulture);
        var text = string.Format(CultureInfo.CurrentCulture, Localizer.Instance["Dialog_Recover_Text"], name, when);
        var choice = await PromptWindow.ShowAsync(owner, Localizer.Instance["Dialog_Recover_Title"], text,
            [Localizer.Instance["Dialog_Recover"], Localizer.Instance["Dialog_Discard"], Localizer.Instance["Dialog_Later"]]);
        return choice switch
        {
            0 => RecoveryAnswer.Recover,
            1 => RecoveryAnswer.Discard,
            _ => RecoveryAnswer.Later,
        };
    }

    public async Task ShowMessageAsync(string title, string message) =>
        await PromptWindow.ShowAsync(owner, title, message, [Localizer.Instance["Dialog_OK"]]);

    public Task<string?> PickExportFolderAsync(string currentFolder) =>
        PickFolderAsync(Localizer.Instance["Dialog_ExportFolder_Title"], currentFolder);

    public Task<string?> PickCacheDirectoryAsync(string currentDirectory) =>
        PickFolderAsync(Localizer.Instance["Dialog_CacheFolder_Title"], currentDirectory);

    public async Task<bool> ConfirmOverwriteAsync(IReadOnlyList<string> fileNames)
    {
        var text = string.Format(CultureInfo.CurrentCulture, Localizer.Instance["Dialog_Overwrite_Text"],
            string.Join(Environment.NewLine, fileNames));
        var choice = await PromptWindow.ShowAsync(owner, Localizer.Instance["Dialog_Overwrite_Title"], text,
            [Localizer.Instance["Dialog_Replace"], Localizer.Instance["Dialog_Cancel"]]);
        return choice == 0;
    }

    public async Task<bool> ConfirmClearUnusedCacheAsync()
    {
        // Over the cache settings window while it is open, so the question is not hidden behind it.
        var over = owner.OwnedWindows.LastOrDefault(w => w.IsVisible) ?? owner;
        var choice = await PromptWindow.ShowAsync(over, Localizer.Instance["Dialog_ClearCache_Title"],
            Localizer.Instance["Dialog_ClearCache_Text"], [Localizer.Instance["Dialog_Clear"], Localizer.Instance["Dialog_Cancel"]]);
        return choice == 0;
    }

    private async Task<string?> PickFolderAsync(string title, string start)
    {
        var options = new FolderPickerOpenOptions { Title = title, AllowMultiple = false };
        if (Directory.Exists(start)) options.SuggestedStartLocation = await owner.StorageProvider.TryGetFolderFromPathAsync(start);
        var folders = await owner.StorageProvider.OpenFolderPickerAsync(options);
        return folders.Count > 0 ? folders[0].TryGetLocalPath() : null;
    }
}

/// <summary>Small modal window: a message and a row of buttons; returns the index of the clicked button, -1 when closed.</summary>
internal sealed class PromptWindow : Window
{
    private int _result = -1;

    private PromptWindow(string title, string message, IReadOnlyList<string> buttons)
    {
        Title = title;
        CanResize = false;
        ShowInTaskbar = false;
        SizeToContent = SizeToContent.WidthAndHeight;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;

        var text = new TextBlock { Text = message, TextWrapping = Avalonia.Media.TextWrapping.Wrap, MaxWidth = 420 };
        var row = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
        };
        row.Bind(StackPanel.SpacingProperty, row.GetResourceObservable("Pw.Space.2"));
        for (int i = 0; i < buttons.Count; i++)
        {
            int index = i;
            var button = new Button { Content = buttons[i], IsDefault = i == 0, IsCancel = i == buttons.Count - 1 };
            if (i == 0) button.Classes.Add("accent");
            button.Click += (_, _) =>
            {
                _result = index;
                Close();
            };
            row.Children.Add(button);
        }
        var root = new StackPanel();
        root.Bind(StackPanel.SpacingProperty, root.GetResourceObservable("Pw.Space.4"));
        root.Bind(Layoutable.MarginProperty, root.GetResourceObservable("Pw.Space.4", v => v is double d ? new Thickness(d) : v));
        root.Children.Add(text);
        root.Children.Add(row);
        Content = root;
    }

    public static async Task<int> ShowAsync(Window owner, string title, string message, IReadOnlyList<string> buttons)
    {
        var window = new PromptWindow(title, message, buttons) { Icon = owner.Icon };
        if (owner.IsVisible)
        {
            await window.ShowDialog(owner);
            return window._result;
        }
        var closed = new TaskCompletionSource();
        window.Closed += (_, _) => closed.TrySetResult();
        window.Show();
        await closed.Task;
        return window._result;
    }
}
