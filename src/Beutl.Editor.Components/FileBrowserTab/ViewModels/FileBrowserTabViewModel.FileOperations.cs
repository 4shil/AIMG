using System.Diagnostics.CodeAnalysis;
using Beutl.Editor.Components.FileBrowserTab.Services;
using Beutl.Editor.Components.Helpers;
using Beutl.Editor.Services;
using Beutl.Editor.VersionControl;
using Beutl.Services;
using FluentAvalonia.UI.Controls;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Beutl.Editor.Components.FileBrowserTab.ViewModels;

public sealed partial class FileBrowserTabViewModel
{
    public void OpenFile(string path)
    {
        try
        {
            Process.Start(new ProcessStartInfo(path)
            {
                UseShellExecute = true
            });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to open file {Path}", path);
            _editorContext.GetRequiredService<INotificationService>().ShowError(Strings.Open, MessageStrings.OperationFailed);
        }
    }

    public async Task OpenInFileManagerAsync(FileSystemItemViewModel item)
    {
        string path = item.FullPath;
        if (item.IsDirectory ? !Directory.Exists(path) : !File.Exists(path))
        {
            _editorContext.GetRequiredService<INotificationService>().ShowError(FileManagerLauncher.MenuHeader, MessageStrings.FileDoesNotExist);
            return;
        }

        await FileManagerLauncher.RevealAsync(_editorContext.GetRequiredService<INotificationService>(), path, item.IsDirectory, LaunchFileManagerAsync, _logger);
    }

    public bool IsSharedMediaFolderAvailable
        => _editorContext.GetService<ISharedMediaFolderHost>() is not null;

    public string? GetSharedMediaFolderName(FileSystemItemViewModel item)
    {
        if (!item.IsDirectory || _editorContext.GetService<ISharedMediaFolderHost>() is not { } host)
            return null;

        string path = Path.TrimEndingDirectorySeparator(Path.GetFullPath(item.FullPath));
        foreach ((string name, string location) in host.Current.Locations)
        {
            if (string.Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(location)), path, PathBoundary.Comparison))
                return name;
        }

        return null;
    }

    public bool UseAsSharedMediaFolder(FileSystemItemViewModel item)
    {
        if (!item.IsDirectory || _editorContext.GetService<ISharedMediaFolderHost>() is not { } host)
            return false;
        if (GetSharedMediaFolderName(item) is not null)
            return false;

        string name = host.Add(item.FullPath);
        _editorContext.GetRequiredService<INotificationService>().Show(
            Strings.SharedMediaFolder,
            string.Format(Strings.SharedMediaFolderAdded, name),
            NotificationType.Information);
        return true;
    }

    private bool CanMutateItem(FileSystemItemViewModel item) => CanMutateAll([(item.FullPath, item.IsDirectory)]);

    private bool CanMutateAll(IReadOnlyList<FileSystemItemViewModel> items)
    {
        return CanMutateAll([.. items.Select(item => (item.FullPath, item.IsDirectory))]);
    }

    private bool CanMutateAll(IReadOnlyCollection<(string Path, bool IsDirectory)> entries)
    {
        if (_disposed) return false;
        try
        {
            bool inUse = _editorContext.GetService<IEditorFileUsage>() is { } usage
                ? usage.IsAnyFileInUse(entries)
                : _editorContext.Object.Uri is { IsFile: true } own && entries.Any(entry => entry.IsDirectory
                    ? FilePathComparison.IsSameOrDescendant(entry.Path, own.LocalPath)
                    : FilePathComparison.AreSameCanonicalPath(entry.Path, own.LocalPath));
            if (!inUse) return true;
            _editorContext.GetRequiredService<INotificationService>().ShowError(Strings.File, MessageStrings.FileInUse);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not verify whether {Paths} are in use.", entries.Select(entry => entry.Path));
            _editorContext.GetRequiredService<INotificationService>().ShowError(Strings.File, MessageStrings.OperationFailed);
        }
        return false;
    }

    public async Task DeleteItemAsync(FileSystemItemViewModel item)
    {
        if (!CanMutateItem(item)) return;
        var dialog = CreateDeleteConfirmation(string.Format(MessageStrings.ConfirmDeleteFile, item.Name.Value));

        FAContentDialogResult result = await ConfirmAsync(dialog);
        if (result == FAContentDialogResult.Primary)
        {
            if (!CanMutateItem(item)) return;
            if (!TryBeginProjectFileWrite(Strings.Delete, out IProjectFileWriteLease? fileWrite))
                return;

            using (fileWrite)
                try
                {
                    DeleteEntry(item);
                }
                catch (Exception ex)
                {
                    ReportDeleteFailure(ex, item);
                }
        }
    }

    public async Task DeleteItemsAsync(IReadOnlyList<FileSystemItemViewModel> items)
    {
        if (!CanMutateAll(items)) return;
        if (items.Count == 0)
            return;

        if (items.Count == 1)
        {
            await DeleteItemAsync(items[0]);
            return;
        }

        var dialog = CreateDeleteConfirmation(string.Format(Strings.DeleteSelectedItems, items.Count));

        FAContentDialogResult result = await ConfirmAsync(dialog);
        if (result == FAContentDialogResult.Primary)
        {
            if (!CanMutateAll(items)) return;
            if (!TryBeginProjectFileWrite(Strings.Delete, out IProjectFileWriteLease? fileWrite))
                return;

            using (fileWrite)
                foreach (var item in items)
                {
                    try
                    {
                        DeleteEntry(item);
                    }
                    catch (Exception ex)
                    {
                        ReportDeleteFailure(ex, item);
                    }
                }
        }
    }

    private static FAContentDialog CreateDeleteConfirmation(string content)
    {
        return new FAContentDialog
        {
            Title = Strings.Delete,
            Content = content,
            PrimaryButtonText = Strings.Yes,
            CloseButtonText = Strings.No,
            DefaultButton = FAContentDialogButton.Close
        };
    }

    private static void DeleteEntry(FileSystemItemViewModel item)
    {
        if (item.IsDirectory)
        {
            Directory.Delete(item.FullPath, true);
        }
        else
        {
            File.Delete(item.FullPath);
        }
    }

    private void ReportDeleteFailure(Exception ex, FileSystemItemViewModel item)
    {
        _logger.LogError(ex, "Failed to delete {Path}", item.FullPath);
        _editorContext.GetRequiredService<INotificationService>().ShowError(Strings.Delete, MessageStrings.OperationFailed);
    }

    public void CreateNewFolder()
    {
        if (string.IsNullOrEmpty(RootPath.Value) || !Directory.Exists(RootPath.Value))
            return;

        string baseName = Strings.NewFolder;
        string newFolderPath = Path.Combine(RootPath.Value, baseName);
        int counter = 1;

        while (Directory.Exists(newFolderPath))
        {
            newFolderPath = Path.Combine(RootPath.Value, $"{baseName} ({counter})");
            counter++;
        }

        if (!TryBeginProjectFileWrite(Strings.NewFolder, out IProjectFileWriteLease? fileWrite))
            return;

        using (fileWrite)
            try
            {
                Directory.CreateDirectory(newFolderPath);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Failed to create folder at {Path}", newFolderPath);
                _editorContext.GetRequiredService<INotificationService>().ShowError(Strings.NewFolder, MessageStrings.OperationFailed);
            }
    }

    public async Task RenameItemAsync(FileSystemItemViewModel item, string newName)
    {
        if (!CanMutateItem(item)) return;
        if (string.IsNullOrWhiteSpace(newName) || newName == item.FileName)
            return;

        string newPath = Path.Combine(Path.GetDirectoryName(item.FullPath)!, newName);

        if (File.Exists(newPath) || Directory.Exists(newPath))
        {
            var dialog = new FAContentDialog
            {
                Title = Strings.Error,
                Content = string.Format(MessageStrings.RenameConflict, item.Name.Value, newName),
                CloseButtonText = Strings.Close
            };
            await dialog.ShowForEditorAsync(_editorContext);
            return;
        }

        if (!TryBeginProjectFileWrite(Strings.Rename, out IProjectFileWriteLease? fileWrite))
            return;

        using (fileWrite)
            try
            {
                if (item.IsDirectory)
                {
                    Directory.Move(item.FullPath, newPath);
                }
                else
                {
                    File.Move(item.FullPath, newPath);
                }
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Failed to rename {OldPath} to {NewPath}", item.FullPath, newPath);
                _editorContext.GetRequiredService<INotificationService>().ShowError(Strings.Rename, MessageStrings.OperationFailed);
            }
    }

    /// <summary>
    /// Copies a file. A test replaces it to hold a copy until the test releases it.
    /// </summary>
    internal Action<string, string> CopyFile { get; set; } = static (source, destination) => File.Copy(source, destination);

    /// <summary>
    /// How long a copy or move runs before a notification offers to cancel it.
    /// </summary>
    internal TimeSpan TransferNotificationDelay { get; set; } = TimeSpan.FromSeconds(1);

    public Task TransferFilesToDirectoryAsync(
        IEnumerable<(string LocalPath, bool IsDirectory)> files, string targetDir, bool move)
    {
        string? allowedRoot = IsHomeView.Value ? _projectDirectory : RootPath.Value;
        return TransferFilesAsync(move, files, targetDir, allowedRoot, () => targetDir);
    }

    // Runs on the thread pool. A failure is logged and counted, so the caller reports it on the UI thread.
    private int CopyFilesToDirectoryCore(
        IReadOnlyList<(string LocalPath, bool IsDirectory)> files,
        string targetDir,
        string? allowedRoot,
        IReadOnlySet<string> merging,
        CancellationToken cancellationToken)
    {
        int failures = 0;
        foreach (var (localPath, isDir) in files)
        {
            if (cancellationToken.IsCancellationRequested)
                break;

            string destPath = Path.Combine(targetDir, Path.GetFileName(localPath));

            try
            {
                if (!isDir)
                {
                    if (!File.Exists(destPath))
                    {
                        CopyFile(localPath, destPath);
                    }
                }
                else if (Directory.Exists(localPath))
                {
                    // A folder that is already there is copied into only when the user chose to merge.
                    if (!Directory.Exists(destPath) || merging.Contains(localPath))
                    {
                        if (string.IsNullOrEmpty(allowedRoot))
                            throw new IOException("The file browser has no root directory.");

                        int skippedLinks = FileCopyService.CopyDirectoryRecursive(localPath, destPath, allowedRoot, CopyFile, cancellationToken);
                        if (skippedLinks > 0)
