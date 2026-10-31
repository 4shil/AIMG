using Avalonia.Threading;
using Beutl.AgentToolkit.Common;
using Beutl.AgentToolkit.Reconciliation;
using Beutl.AgentToolkit.Sessions;
using Beutl.Editor;
using Beutl.Editor.VersionControl;
using Beutl.ProjectSystem;
using Beutl.Serialization;
using Beutl.Services;
using Beutl.ViewModels;
using Microsoft.Extensions.DependencyInjection;

namespace Beutl.AgentHost;

// A scene that live tools reach. Session is the loaded project it belongs to, or null for the scene of an open tab outside
// any project; IsShown says whether it belongs to what the editor shows.
internal readonly record struct LiveScene(Scene Scene, ProjectSession? Session, bool IsShown);

public sealed class EditorProjectSessionGateway(
    ProjectService projectService,
    EditorService editorService,
    AgentEditFollower? follower = null)
    : IProjectSessionGateway, IProjectSceneRemovalGateway, ILiveProjectVersionControlGateway, ILiveProjectAssetGateway
{
    // The toolkit edits every project loaded in this window: the one the editor shows and those it keeps in the
    // background. Opening a project shows it only while the editor shows no project, as a project the user is in is never
    // replaced on the screen; otherwise it is loaded in the background, or attached as it is, with its edits, when it is
    // loaded already.
    public async ValueTask<ProjectSessionResult> OpenProjectAsync(string fullPath, CancellationToken cancellationToken = default)
    {
        return await Dispatcher.UIThread.InvokeAsync(async () =>
        {
            bool showsNothing = projectService.Sessions.ActiveSession.Value is null;
            if (projectService.Sessions.Find(fullPath) is { } loaded && !showsNothing)
                return AttachToOpenProject(loaded.Project);

            // The client works with this window. One that has the project is not brought to the front for it, as the
            // user did not ask for that.
            if (projectService.Sessions.FindElsewhere(fullPath) is { } window)
                throw OpenElsewhere(fullPath, window);

            ProjectSession? session = showsNothing
                ? await projectService.EnsureSessionAsync(fullPath)
                : await projectService.LoadSessionInBackgroundAsync(fullPath, cancellationToken);
            if (session is null)
            {
                // Another window can have taken the project while this one waited for its turn.
                if (projectService.Sessions.FindElsewhere(fullPath) is { } other)
                    throw OpenElsewhere(fullPath, other);

                throw new ReconcileException(new ToolError(
                    ErrorCode.ValidationRejected,
                    $"The Beutl editor could not open '{fullPath}'.",
                    fullPath,
                    "Check the editor notification for the failure reason (unreadable file, version mismatch, ...)."));
            }

            return AttachToOpenProject(session.Project);
        });
    }

    private static ReconcileException OpenElsewhere(string fullPath, ProjectSessionRegistry window)
    {
        string? instance = FindInstance(window);
        return new ReconcileException(new ToolError(
            ErrorCode.ValidationRejected,
            $"'{fullPath}' is open in {DescribeOtherWindow(instance)}.",
            fullPath,
            instance is null
                ? "Work on the project in the window that has it, or close it there first."
                : $"Pass instanceId '{instance}' on every call to work on the project in the window that has it, or close it there first."));
    }

    public async ValueTask<ProjectSessionResult> CreateProjectAsync(ProjectCreateOptions options, CancellationToken cancellationToken = default)
    {
        string fullPath = Path.GetFullPath(options.ProjectPath);
        // The file belongs to this window from before it is written until its project is open.
        using ProjectFileReservation reservation = await Dispatcher.UIThread.InvokeAsync(() =>
        {
            RequireNotLoaded(fullPath);
            return projectService.Sessions.TryReserve(fullPath) ?? throw new SessionUnavailableException();
        });

        using (await BeginNewProjectFileWriteAsync(fullPath, cancellationToken))
        {
            Project project = ProjectOperations.CreateProject(options);
            ProjectOperations.Save(project);
        }
        return await OpenProjectAsync(fullPath, cancellationToken).ConfigureAwait(false);
    }

    // Reserves the write of a new project in the workspace of its file, not the active project's: a loaded project
    // whose files overlap it holds the write back, and an unrelated one does not. Nothing holds that workspace while
    // the write waits, so it can be let go meanwhile; the lease is then taken again on the one the file has now. The
    // file is checked once more with the lease held, as a project can be opened at the path while the write waits.
    private async Task<IProjectFileWriteLease> BeginNewProjectFileWriteAsync(string fullPath, CancellationToken cancellationToken)
    {
        while (true)
        {
            EditorWorkspace workspace = await Dispatcher.UIThread.InvokeAsync(() => editorService.WorkspaceForFile(fullPath));
            IProjectFileWriteLease lease = await workspace.BeginProjectFileWriteAsync(cancellationToken);
            try
            {
                bool held = await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    RequireNotLoaded(fullPath);
                    return ReferenceEquals(editorService.WorkspaceForFile(fullPath), workspace);
                });
                if (held)
                    return lease;
            }
            catch
            {
                lease.Dispose();
                throw;
            }

            lease.Dispose();
        }
    }

    public async ValueTask<ProjectSceneResult> AddSceneAsync(IEditingSession activeSession, SceneCreateOptions options, CancellationToken cancellationToken = default)
    {
        return await Dispatcher.UIThread.InvokeAsync(async () =>
        {
            // The project of the caller's session, shown or not. Adding a scene saves it, so its own files are reserved.
            Project project = RequireLoadedProject(activeSession);
            using var fileWrite = await editorService.WorkspaceFor(project).BeginProjectFileWriteAsync(cancellationToken);
            if (activeSession is LiveEditingSession liveSession && !liveSession.ProbeIsAlive())
            {
                throw new SessionUnavailableException();
            }

            // The caller's session must still edit a scene of that project. If the project was closed, or closed and
            // opened again, while the write waited, its Root scene is no longer in the loaded project, so adding a scene
            // to `project` would mutate a different document than the client is editing.
            if (!ReferenceEquals(RequireLoadedProject(activeSession), project))
            {
                throw new SessionUnavailableException();
            }

            if (project.FileGuard?.Check() == false)
                throw new ReconcileException(new ToolError(ErrorCode.ProjectConflict, "The project file changed on disk.", "project"));

            Scene scene;
            using (editorService.SuppressProjectItemActivation())
            {
                scene = ProjectOperations.AddScene(project, options);
            }
            try
            {
                StoreAddedScene(project, scene);
            }
            catch (ProjectFileConflictException)
            {
                project.Items.Remove(scene);
                throw new ReconcileException(new ToolError(ErrorCode.ProjectConflict, "The project file changed on disk.", "project"));
            }
            catch
            {
                // A failed write (permissions, disk, serialization) must not leave the unsaved scene
                // behind in the live editor.
                project.Items.Remove(scene);
                throw;
            }
            // Bind the new scene without selecting it. Subsequent calls still name their own
            // sceneId rather than inheriting this operation's target or the visible editor.
            LiveEditingSession session = BindScene(scene, inheritDockLayout: true);
            return new ProjectSceneResult(scene, project, session);
        });
    }

    // The new scene, then the project file alone, as the editor's New Scene writes them. The project's other scenes stay
    // as they are on disk: their editors may hold unsaved edits, and a scene that another loaded project shares may have
    // been saved there since this project read it.
    private static void StoreAddedScene(Project project, Scene scene)
    {
        CoreSerializer.StoreToUri(scene, scene.Uri!);
        CoreSerializer.StoreToUri(project, project.Uri!, CoreSerializationMode.Write);
    }

    async ValueTask<SceneRemoval> IProjectSceneRemovalGateway.RemoveSceneAsync(
        Guid sceneId, CancellationToken cancellationToken)
    {
        string? requestProject = RequestProjectFile;
        return await Dispatcher.UIThread.InvokeAsync(async () =>
        {
            Scene scene = FindScene(sceneId, requestProject);
            Project project = scene.FindHierarchicalParent<Project>() ?? throw new SessionUnavailableException();
            Uri? uri = scene.Uri;
            var result = await editorService.RemoveSceneFromProjectAsync(projectService, project, scene, cancellationToken);
            return SceneRemoval.FromResult(result, uri);
        });
    }

    async ValueTask<ProjectAssetService.Inspection> ILiveProjectAssetGateway.InspectProjectAssetsAsync(
        Guid? sceneId, CancellationToken cancellationToken)
    {
        string? requestProject = RequestProjectFile;
        return await Dispatcher.UIThread.InvokeAsync(() =>
        {
            var (project, assets) = ResolveProjectAssets(sceneId, requestProject);
            return assets.InspectAsync(project, cancellationToken);
        });
    }

    async ValueTask<ProjectAssetItem[]> ILiveProjectAssetGateway.OrganizeProjectAssetsAsync(
        Guid? sceneId, ProjectAssetAction action, Func<ProjectAssetPreview, ProjectAssetItem[]> select,
        CancellationToken cancellationToken)
    {
        string? requestProject = RequestProjectFile;
        return await Dispatcher.UIThread.InvokeAsync(async () =>
        {
            var (project, assets) = ResolveProjectAssets(sceneId, requestProject);
            ProjectAssetPreview preview = await assets.PreviewAsync(project, cancellationToken);
            ProjectAssetItem[] selected = select(preview);
            await assets.ApplyAsync(project, preview, action, selected, cancellationToken);
            return selected;
        });
    }

    // A scene ID names its project, shown or not, without creating or selecting an editor tab. Without one, the project of
