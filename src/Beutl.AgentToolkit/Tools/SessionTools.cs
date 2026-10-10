using System.Collections;
using System.ComponentModel;
using System.Globalization;
using System.Text.Json.Serialization;
using Beutl.AgentToolkit.Common;
using Beutl.AgentToolkit.Extensions;
using Beutl.AgentToolkit.Reconciliation;
using Beutl.AgentToolkit.Rendering;
using Beutl.AgentToolkit.Sessions;
using Beutl.AgentToolkit.Workspace;
using Beutl.Animation;
using Beutl.Editor;
using Beutl.Engine;
using Beutl.JsonConverters;
using Beutl.ProjectSystem;
using Beutl.Serialization;
using Beutl.Utilities;
using ModelContextProtocol.Server;
using NuGet.Versioning;

namespace Beutl.AgentToolkit.Tools;

public sealed record SceneSummary(string SceneId, string Name, int Width, int Height, string Start, string Duration, int Elements)
{
    public string? SceneFile { get; init; }
}

public sealed record SessionSummary(IReadOnlyList<SceneSummary> Scenes);

public sealed record RecoveryIncident(
    string SceneId,
    string SceneName,
    string ElementFile,
    string Reason,
    string? TypeName,
    string? Message);

public sealed record OpenProjectResponse(string Session, string Source, SessionSummary Summary)
{
    public IReadOnlyList<string> Warnings { get; init; } = [];

    public IReadOnlyList<RecoveryIncident> RecoveryIncidents { get; init; } = [];

    /// <summary>
    /// The Beutl version that last saved the project, as its project file records it, or <see langword="null"/>
    /// when the file records none or the value is not a version.
    /// </summary>
    public string? LastSavedWith { get; init; }
}

public sealed record CreateProjectResponse(string Session, string SavedPath, SessionSummary Summary)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<string>? Warnings { get; init; }
}

public sealed record AddSceneResponse(string SceneId, string Session, SessionSummary Summary);

public sealed record SaveProjectResponse(string SavedPath)
{
    public bool Saved { get; init; } = true;

    public string? Session { get; init; }

    public string? Source { get; init; }

    public string? Message { get; init; }
}

public sealed record OperationStatusResponse(
    bool HasActiveSession,
    string? Session,
    string? Source,
    bool? IsDirty,
    bool SaveProjectSupported,
    bool HasLongRunningOperation,
    string Message);

[McpServerToolType]
public sealed class SessionTools(
    IProjectSessionGateway projects,
    AgentSessionManager sessions,
    DestructiveGuard destructiveGuard,
    RenderJobManager renderJobs,
    IInstalledExtensionPackages? extensionPackages = null) : ToolBase
{
    [McpServerTool(Name = "open_project")]
    [Description("Opens a Beutl .bep project from an absolute local path and returns its scene IDs. Live MCP calls must still pass sceneId on each subsequent scene operation; stdio selects a file-backed session. In the in-app host this loads the project into the instance's Beutl window, which shows it only while it shows no project (a project it has loaded already, shown or kept in the background, is used as it is; live tools reach the scenes of every loaded project, and the session is LiveEditor), and a project that another window has is refused with the instanceId of that window; in the stdio host it opens a file-backed session, and warns, naming the instance, when a running Beutl has the project loaded too: that editor reads what the session saves once reload_from_disk is called there.")]
    public ValueTask<ToolResult<OpenProjectResponse>> OpenProject(
        [Description("Absolute path of the .bep project file.")]
        string path,
        CancellationToken cancellationToken = default)
    {
        return ExecuteAsync(async () =>
        {
            string fullPath = ToolPaths.RequireAbsolute(path, nameof(path));
            ValidateProjectFileExtension(fullPath, nameof(path));
            if (!File.Exists(fullPath))
            {
                throw new ReconcileException(new ToolError(ErrorCode.MediaNotFound, $"Project file not found: {fullPath}", fullPath));
            }

            ProjectSessionResult result = await projects.OpenProjectAsync(fullPath, cancellationToken).ConfigureAwait(false);
            DeserializationWarningCollection recovery = result.Session.ReadOnSession(
                () => CollectDeserializationWarnings(result.Project, extensionPackages?.Packages ?? []));
            return new OpenProjectResponse(
                result.Session.SessionId,
                result.Session.Source.ToString(),
                CreateSummary(result.Session, result.Project))
            {
                Warnings = [.. recovery.Warnings, .. result.Warnings],
                RecoveryIncidents = recovery.RecoveryIncidents,
                LastSavedWith = result.Session.ReadOnSession(() => RootFileVersions.GetLastSavedVersion(result.Project)),
            };
        });
    }

    private const string KeptUnknownDataConsequence =
        "Beutl keeps that data when it saves the project, but does not show or use it, and documents leave out "
        + "the members it does not know. The lastSavedWith field names the version that last saved the "
        + "project, when the project file records one.";

    private static DeserializationWarningCollection CollectDeserializationWarnings(
        Project project, IReadOnlyList<InstalledExtensionPackage> installedPackages)
    {
        var warnings = new List<string>();
        var incidents = new List<RecoveryIncident>();
        foreach (Scene scene in project.Items.OfType<Scene>())
        {
            foreach (Element element in scene.Children)
            {
                IFallback[] fallbacks = SerializedGraphTraversal.Enumerate(element)
                    .OfType<IFallback>()
                    .ToArray();

                string elementFile = DescribeElementFile(scene, element);
                AddFallbackIncidents(scene, elementFile, fallbacks, incidents);
                AddSuppressedRecoveryIncidents(scene, elementFile, element, incidents);
            }
        }

        // The objects whose types belong to an installed package that this host could not use: the package did not load, or
        // one of its types did not. The warning names that package and why; the extension is installed, so it is not said
        // to be missing.
        IReadOnlyList<(InstalledExtensionPackage Package, int Objects)> held =
            InstalledExtensionPackageNotes.FindUnresolved(installedPackages, incidents);
        // A project that a newer Beutl saved can also hold members this build does not know, which make no recovery
        // incident, so its incidents alone do not show that all of its unknown data is of those packages.
        bool onlyHeld = held.Count > 0
                        && held.Sum(entry => entry.Objects) == incidents.Count
                        && !WasSavedByNewerBeutl(project);
        string heldNotes = InstalledExtensionPackageNotes.Describe(held);
        if (onlyHeld)
        {
            warnings.Add(
                $"This project contains data of installed extension packages whose types this host could not load: {heldNotes}. "
                + "render_still, render_storyboard and export_video draw the project without those objects. "
                + KeptUnknownDataConsequence);
        }
        else
        {
            // The notice the editor shows when it opens the project. The version it names comes from the file, so it
            // is returned in LastSavedWith rather than in this text.
            if (RootFileVersions.HasKeptUnknownData(project))
            {
                warnings.Add(
                    "This project contains data from a newer version of Beutl or from an extension that is not installed. "
                    + KeptUnknownDataConsequence);
            }

            if (held.Count > 0)
            {
                warnings.Add(
                    $"Some of that data is of installed extension packages whose types this host could not load: {heldNotes}. "
                    + "render_still, render_storyboard and export_video draw the project without those objects.");
            }
        }

        return new DeserializationWarningCollection(warnings, incidents);
    }

    private static bool WasSavedByNewerBeutl(Project project)
    {
        return RootFileVersions.GetLastSavedVersion(project) is { } saved
               && NuGetVersion.TryParse(saved, out NuGetVersion? savedVersion)
               && NuGetVersion.TryParse(BeutlApplication.Version, out NuGetVersion? running)
               && savedVersion > running;
    }

    private static string DescribeElementFile(Scene scene, Element element)
    {
        return element.Uri is { IsFile: true } uri
            && scene.Uri is { IsFile: true } sceneUri
            ? Path.GetRelativePath(
                Path.GetDirectoryName(sceneUri.LocalPath)!,
                uri.LocalPath).Replace('\\', '/')
            : element.Name.Value;
    }

    private static void AddFallbackIncidents(
        Scene scene,
        string elementFile,
        IFallback[] fallbacks,
        List<RecoveryIncident> incidents)
    {
        foreach (IFallback fallback in fallbacks)
        {
            fallback.TryGetTypeName(out string? typeName);
            if (string.Equals(
                    typeName,
                    IdentityHelper.WriteDiscriminator(fallback.GetType()),
                    StringComparison.Ordinal))
            {
                typeName = null;
            }

            incidents.Add(new RecoveryIncident(
                scene.Id.Value.ToString(),
                scene.Name.Value,
                elementFile,
                fallback.Reason.ToString(),
                typeName,
                fallback.ErrorMessage));
        }
    }

    private static void AddSuppressedRecoveryIncidents(
        Scene scene,
        string elementFile,
        Element element,
        List<RecoveryIncident> incidents)
    {
        if (element.SuppressedStorageSource is { HasNonFallbackIncidents: true } source)
        {
            foreach (SuppressedRecoveryIncident recoveryIncident in source.RecoveryIncidents!)
            {
                incidents.Add(new RecoveryIncident(
                    scene.Id.Value.ToString(),
                    scene.Name.Value,
                    elementFile,
                    recoveryIncident.Reason,
                    recoveryIncident.TypeName,
                    recoveryIncident.Message));
            }
        }
    }

    private sealed record DeserializationWarningCollection(
        IReadOnlyList<string> Warnings,
        IReadOnlyList<RecoveryIncident> RecoveryIncidents);

    [McpServerTool(Name = "create_project")]
    [Description("Creates and saves a new Beutl .bep project with one scene and returns its scene ID. Live MCP calls must still pass sceneId on each subsequent scene operation; stdio selects a file-backed session. In the in-app host the project is loaded into the instance's Beutl window, which shows it only while it shows no project (LiveEditor session); in the stdio host it becomes a file-backed session. Paths without an extension are saved as .bep; .beutl is reserved for project packages.")]
    public ValueTask<ToolResult<CreateProjectResponse>> CreateProject(
        [Description("Absolute project file path; project files use path, while render/export outputs use outputPath/outputDirectory.")]
        string path,
        int width,
        int height,
        int frameRate,
        [Description("The scene's length, which must be positive: " + AgentTime.Forms + ".")]
        string duration,
        [Description("Frame-rate denominator: frameRate 30000 with 1001 makes 29.97 fps.")]
        int frameRateDenominator = 1,
        bool confirmOverwrite = false,
        CancellationToken cancellationToken = default)
    {
        return ExecuteAsync(async () =>
        {
            ValidateProjectSettings(width, height, frameRate, frameRateDenominator);
            string writePath = NormalizeProjectPath(path, nameof(path));
            destructiveGuard.EnsureOverwriteAllowed(writePath, confirmOverwrite);

            ProjectSessionResult result = await projects.CreateProjectAsync(
                new ProjectCreateOptions(
                    writePath,
                    width,
                    height,
                    ReduceFrameRate(frameRate, frameRateDenominator),
                    ParsePositiveTimeSpan(duration, nameof(duration))),
                cancellationToken).ConfigureAwait(false);
            return new CreateProjectResponse(
                result.Session.SessionId,
                result.Project.Uri!.LocalPath,
                CreateSummary(result.Session, result.Project))
            {
                Warnings = result.Warnings.Count == 0 ? null : result.Warnings
            };
        });
    }
