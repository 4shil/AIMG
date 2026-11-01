using System.Text.Json;
using System.Text.Json.Nodes;
using Avalonia.Controls;
using Beutl.Configuration;
using Beutl.Editor;
using Beutl.Editor.Components.Helpers;
using Beutl.Logging;
using Beutl.ProjectSystem;
using Beutl.Serialization;
using FluentAvalonia.UI.Controls;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Beutl.Services;

// What renaming a scene on disk moves: Path is the scene's own folder when IsFolder is set,
// otherwise the scene file alone.
internal sealed record SceneDiskRenameTarget(string SceneFile, string Path, bool IsFolder);

// Renames a scene on disk (its own folder and .scene file when laid out as <name>/<name>.scene, otherwise
// the .scene file alone), updates the scene's Name property, the parent project's items reference, the
// scene's view-state file, ProjectViewState's selected-scene path, and RecentFiles.
internal sealed class SceneDiskRename(ProjectService projectService, EditorService editorService)
{
    private static readonly ILogger s_logger = Log.CreateLogger<SceneDiskRename>();

    private INotificationService Notifications => editorService.AppServices.GetRequiredService<INotificationService>();

    private ViewConfig ViewConfig => editorService.AppServices.GetRequiredService<GlobalConfiguration>().ViewConfig;

    // Test seam: shows the rename dialog and returns its result. Without it the dialog shows in the window of the scene.
    internal Func<FAContentDialog, Task<FAContentDialogResult>>? ConfirmAsync { get; set; }

    // Test seam: replaces the dialog prompt directly when set.
    internal Func<SceneDiskRenameTarget, Task<string?>>? PromptNewNameAsync { get; set; }

    public async Task<string?> RenameAsync(Project? project, Scene scene)
    {
        ArgumentNullException.ThrowIfNull(scene);
        if (scene.Uri is not { IsFile: true } sceneUri)
        {
            Notifications.ShowInformation(Strings.RenameScene, MessageStrings.FileDoesNotExist);
            return null;
        }

        string sceneFile = Path.GetFullPath(sceneUri.LocalPath);
        bool ownedByProject = project is { Uri.IsFile: true } && project.Items.Contains(scene);
        string? projectFile = ownedByProject ? Path.GetFullPath(project!.Uri!.LocalPath) : null;

        IReadOnlyList<string> protectedFolders = ProjectDiskDeletion.GetProtectedFolders();
        SceneDiskRenameTarget? target = await Task.Run(() => Resolve(sceneFile, projectFile, protectedFolders));
        if (target is null)
        {
            Notifications.ShowInformation(Strings.RenameScene, MessageStrings.FileDoesNotExist);
            return null;
        }

        // In the window that shows the scene, which can be one of its own.
        IEditorWindowHost dialogHost = editorService.TryGetTabItem(scene, out EditorTabItem? tab)
                                       && tab.Context.Value is IEditorWindowHost editor
            ? editor
            : editorService;
        string? newName = await AskNewNameAsync(target, dialogHost);
        if (string.IsNullOrWhiteSpace(newName))
            return null;

        string currentName = Path.GetFileNameWithoutExtension(target.SceneFile);
        if (string.Equals(newName, currentName, StringComparison.Ordinal))
            return null;

        if (!DocumentRenameHelpers.IsValidFileSystemName(newName))
        {
            Notifications.ShowError(Strings.RenameScene, MessageStrings.InvalidString);
            return null;
        }

        return ownedByProject
            ? await RenameProjectSceneAsync(projectFile!, target, newName, protectedFolders)
            : await RenameStandaloneSceneAsync(scene, target, newName, protectedFolders);
    }

    private async Task<string?> RenameProjectSceneAsync(
        string projectFile,
        SceneDiskRenameTarget target,
        string newName,
        IReadOnlyList<string> protectedFolders)
    {
        EditorWorkspace ownWorkspace = editorService.WorkspaceForFile(projectFile);
        if (ownWorkspace.HasActiveOutputOperations || ownWorkspace.IsWorktreeMutationActive)
        {
            Notifications.ShowError(Strings.RenameScene, MessageStrings.ProjectBusyCannotRename);
            return null;
        }

        await using ProjectService.ProjectTransitionScope transition =
            await projectService.BeginRenameTransitionAsync(this);

        // Until the project is open again, no other window opens a project that uses the scene, or replaces files
        // around it.
        await transition.HoldOpeningsAsync();
        if (!transition.TryKeepFile(projectFile))
        {
            Notifications.ShowError(Strings.RenameScene, MessageStrings.ProjectBusyCannotRename);
            return null;
        }

        ProjectSession? session = projectService.Sessions.Find(projectFile);
        if (session is null)
        {
            Notifications.ShowError(Strings.RenameScene, MessageStrings.OperationFailed);
            return null;
        }

        bool wasActive = ReferenceEquals(projectService.Sessions.ActiveSession.Value, session);
        IDisposable? lifecycleActivity = wasActive
            ? ownWorkspace.BeginLifecycleActivity(ProjectLifecycleActivity.RenamingScene)
            : null;
        try
        {
            try
            {
                await transition.CloseSessionAsync(session, ProjectService.ProjectCloseIntent.SaveChanges);
            }
            catch (ProjectCloseAbortedException)
            {
                return null;
            }

            if (projectService.Sessions.Find(projectFile) is not null)
                return null;

            if (IsInUse(target))
            {
                if (wasActive)
                    await TryReopenProjectAsync(transition, projectFile);
                return null;
            }

            using IDisposable? reservation = editorService.TryReserveForFileChange(ownWorkspace);
            if (reservation is null)
            {
                Notifications.ShowError(Strings.RenameScene, MessageStrings.ProjectBusyCannotRename);
                if (wasActive)
                    await TryReopenProjectAsync(transition, projectFile);

                return null;
            }

            (string newSceneFile, _) = ComputeDestination(target, newName);
            DocumentRenameOutcome outcome;
            try
            {
                outcome = await Task.Run(() =>
                    RenameIfUnchanged(target.SceneFile, projectFile, target, newName, protectedFolders));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or ArgumentException)
            {
                s_logger.LogError(ex, "Failed to rename scene {Path} to {NewName}.", target.Path, newName);
                Notifications.ShowError(Strings.RenameScene, ex.Message);
                if (wasActive)
                {
                    reservation.Dispose();
                    await TryReopenProjectAsync(transition, projectFile);
                }

                return null;
            }

            if (outcome != DocumentRenameOutcome.Renamed)
            {
                DocumentRenameHelpers.ReportFailure(Notifications, Strings.RenameScene, outcome);
                if (wasActive)
                {
                    reservation.Dispose();
                    await TryReopenProjectAsync(transition, projectFile);
                }

                return null;
            }

            DocumentRenameHelpers.UpdateRecentPathsForSceneRename(ViewConfig, target.SceneFile, newSceneFile);
            // A window of the scene's own waits for it under its new name.
            editorService.MoveDetachedScenes(
                DocumentRenameHelpers.CreatePathMap(target.SceneFile, newSceneFile, isFolder: false));

            reservation.Dispose();

            if (wasActive)
                await TryReopenProjectAsync(transition, projectFile);

            return newSceneFile;
        }
        finally
        {
            lifecycleActivity?.Dispose();
        }
    }

    private async Task<string?> RenameStandaloneSceneAsync(
        Scene scene,
        SceneDiskRenameTarget target,
        string newName,
        IReadOnlyList<string> protectedFolders)
    {
        EditorWorkspace shell = editorService.ShellWorkspace;
        if (shell.HasActiveOutputOperations || shell.IsWorktreeMutationActive)
        {
            Notifications.ShowError(Strings.RenameScene, MessageStrings.ProjectBusyCannotRename);
            return null;
        }

        if (!editorService.TryGetTabItem(scene, out EditorTabItem? tabItem))
            return null;

        bool wasSelected = ReferenceEquals(editorService.SelectedTabItem.Value, tabItem);
        await editorService.CloseTabItem(tabItem);
        if (editorService.TabItems.Contains(tabItem))
            return null;

        string? renamedFile = null;
        await projectService.RunExclusiveOfOpeningsAsync(async () =>
        {
            if (IsInUse(target))
            {
                ReopenStandaloneScene(target.SceneFile, wasSelected);
                return;
            }

            using IDisposable? reservation = editorService.TryReserveForFileChange(shell);
            if (reservation is null)
            {
                Notifications.ShowError(Strings.RenameScene, MessageStrings.ProjectBusyCannotRename);
                ReopenStandaloneScene(target.SceneFile, wasSelected);
                return;
            }

            (string newSceneFile, _) = ComputeDestination(target, newName);
            DocumentRenameOutcome outcome;
            try
            {
                outcome = await Task.Run(() =>
                    RenameIfUnchanged(target.SceneFile, projectFile: null, target, newName, protectedFolders));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or ArgumentException)
            {
                s_logger.LogError(ex, "Failed to rename standalone scene {Path} to {NewName}.", target.Path, newName);
                Notifications.ShowError(Strings.RenameScene, ex.Message);
                reservation.Dispose();
                ReopenStandaloneScene(target.SceneFile, wasSelected);
                return;
            }

            if (outcome != DocumentRenameOutcome.Renamed)
            {
                DocumentRenameHelpers.ReportFailure(Notifications, Strings.RenameScene, outcome);
                reservation.Dispose();
                if (outcome != DocumentRenameOutcome.Missing)
                    ReopenStandaloneScene(target.SceneFile, wasSelected);
                return;
            }

            DocumentRenameHelpers.UpdateRecentPathsForSceneRename(ViewConfig, target.SceneFile, newSceneFile);
            reservation.Dispose();

            ReopenStandaloneScene(newSceneFile, wasSelected);
            renamedFile = newSceneFile;
        });

        return renamedFile;
    }

    private void ReopenStandaloneScene(string sceneFile, bool activate)
    {
        try
        {
            if (!File.Exists(sceneFile))
                return;

            ProjectItem item = CoreSerializer.RestoreFromUri<ProjectItem>(UriHelper.CreateFromPath(sceneFile));
            if (activate)
                editorService.ActivateTabItem(item);
            else
                editorService.GetOrCreateBackgroundTabItem(item);
        }
        catch (Exception ex)
        {
            s_logger.LogError(ex, "Failed to reopen standalone scene after rename. File: {File}", sceneFile);
        }
    }

    internal static SceneDiskRenameTarget? Resolve(
        string sceneFile,
        string? projectFile,
        IReadOnlyCollection<string> protectedFolders)
    {
        if (!File.Exists(sceneFile))
            return null;

        string? folder = Path.GetDirectoryName(sceneFile);
        return folder is not null && IsScenesOwnFolder(sceneFile, folder, projectFile, protectedFolders)
            ? new SceneDiskRenameTarget(sceneFile, folder, IsFolder: true)
            : new SceneDiskRenameTarget(sceneFile, sceneFile, IsFolder: false);
    }

    internal static (string NewSceneFile, string NewPath) ComputeDestination(
        SceneDiskRenameTarget target,
        string newName)
        => DocumentRenameHelpers.ComputeDestination(
            target.SceneFile, target.Path, target.IsFolder, newName, EditorConstants.SceneFileExtension);

    internal static DocumentRenameOutcome RenameIfUnchanged(
        string sceneFile,
        string? projectFile,
        SceneDiskRenameTarget confirmed,
        string newName,
        IReadOnlyCollection<string> protectedFolders)
    {
        if (!DocumentRenameHelpers.IsValidFileSystemName(newName))
            throw new ArgumentException(MessageStrings.InvalidString, nameof(newName));

        SceneDiskRenameTarget? current = Resolve(sceneFile, projectFile, protectedFolders);
        if (current is null)
            return DocumentRenameOutcome.Missing;

        if (current != confirmed)
            return DocumentRenameOutcome.Changed;

        (string newSceneFile, string newPath) = ComputeDestination(current, newName);
        if (DocumentRenameHelpers.HasRenameConflict(
                current.SceneFile, current.Path, current.IsFolder, newSceneFile, newPath))
        {
            return DocumentRenameOutcome.Conflict;
        }

        // Read and prepare JSON updates before mutating disk so corrupt files fail cleanly without touching disk.
        byte[] originalSceneBytes = File.ReadAllBytes(current.SceneFile);
        JsonObject sceneJson = ParseJsonObject(originalSceneBytes, current.SceneFile);
        sceneJson[nameof(CoreObject.Name)] = newName;

        JsonObject? updatedProjectJson = null;
        if (projectFile is not null)
        {
            byte[] originalProjectBytes = File.ReadAllBytes(projectFile);
            JsonObject projectJson = ParseJsonObject(originalProjectBytes, projectFile);
            if (TryRewriteProjectItemReference(projectJson, projectFile, current.SceneFile, newSceneFile))
                updatedProjectJson = projectJson;
        }

        string oldStem = Path.GetFileNameWithoutExtension(current.SceneFile);
        string movedSceneSource = current.IsFolder
            ? Path.Combine(newPath, Path.GetFileName(current.SceneFile))
            : current.SceneFile;
        bool folderMoved = false;
        bool sceneFileMoved = false;
        bool sceneJsonWritten = false;
        try
        {
            if (current.IsFolder)
            {
                DocumentRenameHelpers.MoveEntry(current.Path, newPath, isDirectory: true);
                folderMoved = true;
            }

            DocumentRenameHelpers.MoveEntry(movedSceneSource, newSceneFile, isDirectory: false);
            sceneFileMoved = true;

            sceneJson.JsonSave(newSceneFile);
            sceneJsonWritten = true;

            if (projectFile is not null && updatedProjectJson is not null)
                updatedProjectJson.JsonSave(projectFile);
        }
        catch
        {
            if (sceneJsonWritten)
            {
                try { DocumentRenameHelpers.WriteBytesAtomically(newSceneFile, originalSceneBytes); }
                catch (Exception rollbackEx) { s_logger.LogError(rollbackEx, "Failed to restore scene JSON during rollback."); }
            }

            if (sceneFileMoved)
            {
                try { DocumentRenameHelpers.MoveEntry(newSceneFile, movedSceneSource, isDirectory: false); }
                catch (Exception rollbackEx) { s_logger.LogError(rollbackEx, "Failed to roll back scene file move."); }
            }

            if (folderMoved)
            {
                try { DocumentRenameHelpers.MoveEntry(newPath, current.Path, isDirectory: true); }
                catch (Exception rollbackEx) { s_logger.LogError(rollbackEx, "Failed to roll back scene folder move."); }
            }

            throw;
        }

        // Best-effort sidecar updates after the core rename succeeded.
        MoveSceneViewState(newSceneFile, oldStem, newName);
        if (projectFile is not null)
            ProjectViewState.UpdateRenamedScenePath(projectFile, current.SceneFile, newSceneFile);

