using Beutl;
using Beutl.AgentToolkit.Common;
using Beutl.AgentToolkit.Reconciliation;
using Beutl.Editor;
using Beutl.Logging;
using Beutl.ProjectSystem;
using Beutl.Serialization;
using Microsoft.Extensions.Logging;

namespace Beutl.AgentToolkit.Sessions;

public sealed record ProjectCreateOptions(
    string ProjectPath,
    int Width,
    int Height,
    Rational FrameRate,
    TimeSpan Duration,
    int SampleRate = 48000,
    string? Name = null);

public sealed record SceneCreateOptions(
    int Width,
    int Height,
    TimeSpan Start,
    TimeSpan Duration,
    string? Name = null,
    Rational? FrameRate = null,
    int? SampleRate = null,
    SpeakerLayout? ChannelLayout = null);

public sealed record ProjectUriState(
    Uri? ProjectUri,
    IReadOnlyList<(Scene Scene, Uri? Uri)> Scenes,
    IReadOnlyList<(Element Element, Uri? Uri)> Elements);

public static class ProjectOperations
{
    private static readonly ILogger s_logger = Log.CreateLogger(typeof(ProjectOperations));

    public static Project CreateProject(ProjectCreateOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);

        string projectPath = Path.GetFullPath(options.ProjectPath);
        string projectName = options.Name ?? Path.GetFileNameWithoutExtension(projectPath);
        string projectDirectory = Path.GetDirectoryName(projectPath)
                                  ?? throw new InvalidOperationException("Project path must have a directory.");
        string scenePath = ReserveUniqueScenePath(
            projectDirectory,
            projectName,
            new HashSet<string>(StringComparer.FromComparison(PathBoundary.Comparison)));

        var scene = new Scene(options.Width, options.Height, projectName)
        {
            Uri = CreateFileUri(scenePath),
            Duration = { Value = MediaTime.FromTimeSpan(options.Duration) },
            FrameRate = { Value = options.FrameRate },
            SampleRate = { Value = options.SampleRate },
        };

        var project = new Project
        {
            Uri = CreateFileUri(projectPath),
            Items = { scene },
        };

        return project;
    }

    public static Scene AddScene(Project project, SceneCreateOptions options)
    {
        ArgumentNullException.ThrowIfNull(project);
        ArgumentNullException.ThrowIfNull(options);

        if (project.Uri is null)
        {
            throw new InvalidOperationException("Project must have a Uri before scenes can be added.");
        }

        string projectDirectory = GetProjectDirectory(project.Uri);
        string sceneName = options.Name ?? $"Scene{project.Items.Count + 1}";
        ValidateSceneName(sceneName);

        var scene = new Scene(options.Width, options.Height, sceneName)
        {
            Uri = DeriveUniqueSceneUri(project, projectDirectory, sceneName, exclude: null),
            Start = { Value = MediaTime.FromTimeSpan(options.Start) },
            Duration = { Value = MediaTime.FromTimeSpan(options.Duration) },
        };
        if (options.FrameRate is { } frameRate)
            scene.FrameRate.Value = frameRate;
        if (options.SampleRate is { } sampleRate)
            scene.SampleRate.Value = sampleRate;
        if (options.ChannelLayout is { } channelLayout)
            scene.ChannelLayout.Value = channelLayout;

        project.Items.Add(scene);
        return scene;
    }

    internal static Scene FindScene(Project project, Guid id)
    {
        Scene[] matches = project.Items.OfType<Scene>().Where(scene => scene.Id.Value == id).Take(2).ToArray();
        return matches.Length switch
        {
            1 => matches[0],
            0 => throw new ReconcileException(new ToolError(
                ErrorCode.StaleHandle, "The scene is not in the project.", id.ToString())),
            _ => throw new ReconcileException(new ToolError(
                ErrorCode.ValidationRejected, "More than one scene in the project has this ID.", id.ToString()))
        };
    }

    // Save mutates the open graph BEFORE the fallible project write (rehoming out-of-project
    // sidecars, nulling duplicates, assigning missing URIs); a failed save must be able to put the
    // original locations back so the project is left exactly as it was.
    public static ProjectUriState CaptureUriState(Project project)
    {
        ArgumentNullException.ThrowIfNull(project);

        var scenes = new List<(Scene Scene, Uri? Uri)>();
        var elements = new List<(Element Element, Uri? Uri)>();
        foreach (Scene scene in project.Items.OfType<Scene>())
        {
            scenes.Add((scene, scene.Uri));
            foreach (Element element in scene.Children)
            {
                elements.Add((element, element.Uri));
            }
        }

        return new ProjectUriState(project.Uri, scenes, elements);
    }

    public static void RestoreUriState(Project project, ProjectUriState state)
    {
        ArgumentNullException.ThrowIfNull(project);
        ArgumentNullException.ThrowIfNull(state);

        project.Uri = state.ProjectUri;
        foreach ((Scene scene, Uri? uri) in state.Scenes)
        {
            scene.Uri = uri;
        }

        foreach ((Element element, Uri? uri) in state.Elements)
        {
            element.Uri = uri;
        }
    }

    public static void Save(Project project) => Save(project, detachedElements: null);

    // detachedElements are the elements that left the project's scenes since the last save: the files of those are
    // deleted before the scenes are written.
    internal static void Save(Project project, DetachedElementFiles? detachedElements)
    {
        ArgumentNullException.ThrowIfNull(project);

        if (project.Uri is null)
        {
            throw new InvalidOperationException("Project must have a Uri before it can be saved.");
        }

        string projectDirectory = GetProjectDirectory(project.Uri);

        foreach (Scene scene in project.Items.OfType<Scene>())
        {
            RehomeSidecarsOutsideProject(project, projectDirectory, scene);
        }

        // Two scenes or two elements loaded from a hand-edited project can carry the same in-project
        // sidecar Uri; StoreToUri writes each referenced sidecar to its Uri, so the later object would
        // overwrite the earlier one and a reopen would lose it. Keep the first occurrence and null the
        // rest so the Ensure* helpers below regenerate them on distinct paths.
        NullDuplicateSidecarUris(project);

        foreach (Scene scene in project.Items.OfType<Scene>())
        {
            EnsureSceneUri(project, scene);
            EnsureElementUris(scene);
        }

        if (detachedElements is not { HasPending: true })
        {
            CoreSerializer.StoreToUri(project, project.Uri);
            return;
        }

        // A save that deleted files and then failed would leave the last saved project without them, so the deletions and
        // the writes are one transaction, the caller's if it runs one: a failure puts the deleted files back with the
        // files the save replaced. The elements are settled only once it commits, and stay pending for the next save.
        using StorageWriteTransaction? owned = StorageWriteTransaction.Current is null ? StorageWriteTransaction.Begin() : null;
        StorageWriteTransaction transaction = StorageWriteTransaction.Current!;
        List<Element> settled = DeleteFilesOfDetachedElements(project, projectDirectory, detachedElements);
        CoreSerializer.StoreToUri(project, project.Uri);
        transaction.OnCommit(() => detachedElements.Settle(settled));
        owned?.Commit();
    }

    // The editor's auto-save deletes the file of an element that left its scene, and the scene then drops the exclusion that
    // the removal left (AutoSaveService). A file session saves the whole project, so the elements it saw leave are settled
    // here before the scenes are written, which prune the exclusions of element files that are gone as they save. Only the
    // files of those elements go: never one that no element of the project named, and none outside the folder of the scene
    // the element left, which a save of the project does not own. A file that is gone already, such as one an agent moved
    // itself, needs nothing. Returns the elements that need no later attempt.
    private static List<Element> DeleteFilesOfDetachedElements(
        Project project,
        string projectDirectory,
        DetachedElementFiles detachedElements)
    {
        var settled = new List<Element>();
        (Element Element, Scene Scene)[] pending = detachedElements.Pending();
        if (pending.Length == 0)
        {
            return settled;
        }

        // The files the project names. An element that came back, such as by undo, keeps its file, and so does another
        // element on the same file. The scene and project files are written next.
        var inUse = new HashSet<string>(StringComparer.FromComparison(PathBoundary.Comparison))
        {
            ResolveSidecarPath(project.Uri!),
        };
        foreach (Scene scene in project.Items.OfType<Scene>())
        {
            if (scene.Uri is { IsFile: true } sceneUri)
            {
                inUse.Add(ResolveSidecarPath(sceneUri));
            }

            foreach (Element element in scene.Children)
            {
                if (element.Uri is { IsFile: true } elementUri)
                {
                    inUse.Add(ResolveSidecarPath(elementUri));
                }
            }
        }

        string canonicalProjectDirectory = ResolveDirectoryPath(projectDirectory);
        foreach (IGrouping<Scene, Element> left in pending.GroupBy(static item => item.Scene, static item => item.Element))
        {
            // The project does not save a scene that left it, so what its elements left behind is not this save's to
            // clean up. They stay pending in case the scene is added again.
            if (!project.Items.Contains(left.Key))
            {
                continue;
            }

            string? canonicalSceneDirectory = left.Key.Uri is { IsFile: true } sceneUri
                ? ResolveDirectoryPath(GetSceneDirectory(sceneUri))
                : null;
            foreach (Element element in left)
            {
                string? path = canonicalSceneDirectory is null
                    ? null
                    : FindFileToDelete(element, canonicalSceneDirectory, canonicalProjectDirectory, inUse);
                if (path is null)
                {
                    settled.Add(element);
                    continue;
                }

                try
                {
                    if (File.Exists(path))
                    {
                        StorageWriteTransaction.Delete(path);
                    }

                    settled.Add(element);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    // The save goes on. The scene keeps the exclusion of a file that is still there, and the next save
                    // tries again.
                    s_logger.LogWarning(ex, "The file of an element that left its scene could not be deleted: {Path}", path);
                }
            }
        }

        return settled;
    }

    // The file a save deletes for an element that left a scene, or null when the element has none that is the project's to
    // delete.
    private static string? FindFileToDelete(
        Element element,
        string canonicalSceneDirectory,
        string canonicalProjectDirectory,
        IReadOnlySet<string> inUse)
    {
