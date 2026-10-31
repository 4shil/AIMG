using System.ComponentModel;
using System.Net;
using Beutl.AgentToolkit.Common;
using Beutl.AgentToolkit.Reconciliation;
using Beutl.Api;
using Beutl.Api.Clients;
using Beutl.Api.Services;
using Beutl.Logging;
using Beutl.Services;
using Microsoft.Extensions.Logging;
using ModelContextProtocol.Server;
using NuGet.Versioning;

namespace Beutl.AgentHost;

// Lets an agent manage the signed-in user's Beutl Store projects as the developer dashboard does (b-editor/beutl#5496).
// Nothing asks the user first: the user decided so on 2026-12-10, and each change shows a notification instead.
[McpServerToolType]
internal sealed class AgentHostStoreTools(EditorService editor)
{
    internal const string PackageIdRule = "A Store package ID has 3 to 50 characters: letters, digits and underscores, "
        + "in parts separated by '.', '-' or '_'.";

    private static readonly ILogger s_logger = Log.CreateLogger<AgentHostStoreTools>();
    private static readonly string[] s_packageTypes = ["extension", "material", "template", "both"];

    public sealed record ProjectSummary(string PackageId, string Kind, bool Public, string DisplayName, string? IconUrl,
        string? LatestVersion, long Downloads);
    public sealed record ProjectListResponse(IReadOnlyList<ProjectSummary> Projects);
    public sealed record Screenshot(string Id, string Url);
    // A language's listing text, as given and as read. "" removes that language's text.
    public sealed record ProjectTranslation(string Lang, string? DisplayName = null, string? ShortDescription = null,
        string? Description = null);
    public sealed record ReleaseTranslation(string Lang, string? ReleaseNotes = null);
    public sealed record ProjectRelease(string Version, string Title, string ReleaseNotes, string TargetVersion, bool Public,
        bool HasFile, long Downloads, IReadOnlyList<ReleaseTranslation> Translations);
    // Missing lists the parts of a store project's listing that are still empty.
    public sealed record ProjectResponse(string PackageId, string Kind, bool Public, string DisplayName,
        string ShortDescription, string Description, string PackageType, IReadOnlyList<string> Tags, string? IconUrl,
        IReadOnlyList<Screenshot> Screenshots, IReadOnlyList<ProjectTranslation> Translations,
        IReadOnlyList<ProjectRelease> Releases, string DashboardUrl, string StoreUrl, IReadOnlyList<string> Missing);
    public sealed record UpdateReleaseResponse(string PackageId, ProjectRelease Release);
    public sealed record DeleteReleaseResponse(string PackageId, string Version, string Status);
    public sealed record DeleteProjectResponse(string PackageId, string Status);

    [McpServerTool(Name = "list_store_projects", ReadOnly = true, OpenWorld = true)]
    [Description("Lists the Beutl Store projects of the user signed in to Beutl, hidden ones included, as the developer dashboard shows them. "
        + "Each has its packageId, kind (store: an extension, material or template, which the Store lists while it is public; library: a package for extension developers), "
        + "whether it is public, display name, icon URL, latest version and downloads. read_store_project shows one in full. "
        + "Errors: sign_in_required, store_request_failed.")]
    public Task<ToolResult<ProjectListResponse>> ListStoreProjects(CancellationToken cancellationToken = default)
        => RunAsync(async (app, token) =>
        {
            DeveloperPackageSummaryResponse[] projects = await StoreProjects.ListAsync(app, token).ConfigureAwait(false);
            return new ProjectListResponse([.. projects.Select(project => new ProjectSummary(project.Name,
                Kind(project.Audience), project.Published, project.DisplayName, project.IconUrl, project.LatestVersion,
                project.Downloads))]);
        }, cancellationToken);

    [McpServerTool(Name = "read_store_project", ReadOnly = true, OpenWorld = true)]
    [Description("Reads one of the signed-in user's Beutl Store projects as its owner sees it, hidden parts included: whether it is public, "
        + "the listing text with its translations in the Store's languages, tags, package type, icon, the screenshots with the ids update_store_project takes, "
        + "and every release with whether it is public and has a file. missing lists what the listing of a store project still lacks "
        + "among displayName, shortDescription, description, icon and screenshots. "
        + "Errors: sign_in_required, store_project_not_found, store_project_not_owned, store_request_failed.")]
    public Task<ToolResult<ProjectResponse>> ReadStoreProject(
        [Description("Package ID of one of the user's projects, as list_store_projects returns it.")] string packageId,
        CancellationToken cancellationToken = default)
        => RunAsync(async (app, token) =>
        {
            RequirePackageId(packageId);
            return ToProject(await StoreProjects.GetAsync(app, packageId, token).ConfigureAwait(false));
        }, cancellationToken);

    [McpServerTool(Name = "update_store_project", Destructive = false, OpenWorld = true)]
    [Description("Changes the Store listing of one of the signed-in user's Beutl Store projects, and shows or hides the project in the Store. "
        + "Pass only what should change, at least one. A project publish_extension created stays hidden until public is true: "
        + "fill its listing first (read_store_project reports what is missing; render screenshots with render_still), and make it public when the user wants it listed. "
        + "public is applied last, once every other change succeeded. "
        + "screenshots is the full list the project keeps, in order: an id from read_store_project keeps that screenshot, an absolute image path uploads a new one, "
        + "and a screenshot left out is deleted. Images are PNG, JPEG, GIF or WebP files of at most 10 MiB. "
        + "Returns the project as read_store_project does. Errors: sign_in_required, store_project_not_found, store_project_not_owned, screenshot_not_found, "
        + "invalid_value (target names the parameter), invalid_image, image_too_large, storage_quota_exceeded, store_request_failed. "
        + "When some changes were saved before a failure, its hint says so; read_store_project then shows the project as it is.")]
    public async Task<ToolResult<ProjectResponse>> UpdateStoreProject(
        [Description("Package ID of one of the user's projects, as list_store_projects returns it.")] string packageId,
        [Description("Name shown in the Store, at most 50 characters.")] string? displayName = null,
        [Description("Summary shown in Store lists, at most 200 characters.")] string? shortDescription = null,
        [Description("Description shown on the project's Store page, at most 1000 characters.")] string? description = null,
        [Description("Tags shown in the Store. Replaces all of them; [] removes them.")] string[]? tags = null,
        [Description("What the project holds: extension, material, template or both. Store projects only.")] string? packageType = null,
        [Description("true lists the project in the Store; false hides it.")] bool? @public = null,
        [Description("Absolute path to the icon image.")] string? icon = null,
        [Description("Every screenshot the project keeps, in order: the id of a screenshot it has, or an absolute path to an image to upload. [] deletes them all.")] string[]? screenshots = null,
        [Description("Listing text per language: [{\"lang\": a language code the Store supports, such as \"ja\", \"en\" or \"zh-CN\", "
            + "\"displayName\", \"shortDescription\", \"description\"}]. The Store rejects a language it does not support. "
            + "A field left out stays as it is; \"\" removes that language's text, so the Store shows the original instead.")] ProjectTranslation[]? translations = null,
        CancellationToken cancellationToken = default)
    {
        bool listingChanged = false;
        bool? madePublic = null;
        // The parameter being applied, which an error names when the Store does not name a field.
        string? step = null;
        try
        {
            RequirePackageId(packageId);
            bool text = displayName is not null || shortDescription is not null || description is not null
                        || tags is not null || packageType is not null || translations is not null;
            if (!text && @public is null && icon is null && screenshots is null)
                throw InvalidValue("Pass at least one change.", null);
            if (packageType is not null && !s_packageTypes.Contains(packageType))
                throw InvalidValue("packageType must be extension, material, template or both.", "packageType");
            if (translations is not null)
                RequireUniqueLanguages(translations.Select(translation => translation?.Lang));
            if (icon is not null && !Path.IsPathFullyQualified(icon))
                throw InvalidValue("Provide an absolute path to the icon image.", "icon");
            if (screenshots?.Any(string.IsNullOrWhiteSpace) == true)
                throw InvalidValue("A screenshot is neither an id nor a path.", "screenshots");

            BeutlApiApplication app = RequireApplication();
            using CancellationTokenSource lifetime = app.CreateLifetimeLinkedTokenSource(cancellationToken);
            CancellationToken token = lifetime.Token;

            // Every image is read and checked before anything is sent, so that a file the Store would refuse changes
            // nothing.
            step = "icon";
            StoreImage? iconImage = icon is null ? null : await StoreProjects.ReadImageAsync(icon, token).ConfigureAwait(false);
            step = "screenshots";
            var uploads = new StoreImage?[screenshots?.Length ?? 0];
            for (int i = 0; i < uploads.Length; i++)
            {
                if (Path.IsPathFullyQualified(screenshots![i]))
                    uploads[i] = await StoreProjects.ReadImageAsync(screenshots[i], token).ConfigureAwait(false);
            }

            string[] current = [];
            if (screenshots is not null)
            {
                DeveloperPackageResponse project = await StoreProjects.GetAsync(app, packageId, token).ConfigureAwait(false);
                current = [.. project.Screenshots.Select(screenshot => screenshot.Id)];
                RequireKnownScreenshots(screenshots, uploads, current);
            }

            DeveloperPackageResponse? latest = null;
            if (text)
            {
                step = null;
                latest = await StoreProjects.UpdateAsync(app, packageId, new UpdateDeveloperPackageRequest
                {
                    DisplayName = displayName,
                    ShortDescription = shortDescription,
                    Description = description,
                    Tags = tags,
                    PackageType = packageType,
                    Translations = translations?.Select(translation => new DeveloperPackageTranslationRequest
                    {
                        Lang = translation.Lang,
                        DisplayName = translation.DisplayName,
                        ShortDescription = translation.ShortDescription,
                        Description = translation.Description,
                    }).ToArray(),
                }, token).ConfigureAwait(false);
                listingChanged = true;
            }

            if (iconImage is not null)
            {
                step = "icon";
                await StoreProjects.SetIconAsync(app, packageId, iconImage, token).ConfigureAwait(false);
                listingChanged = true;
                latest = null;
            }

            if (screenshots is not null)
            {
                step = "screenshots";
                // Uploads first, in the order given; the Store adds each one last.
                string[] wanted = new string[screenshots.Length];
                var added = new List<string>();
                for (int i = 0; i < screenshots.Length; i++)
                {
                    if (uploads[i] is { } image)
                    {
                        DeveloperScreenshotResponse screenshot = await StoreProjects.AddScreenshotAsync(app, packageId, image, token)
                            .ConfigureAwait(false);
                        listingChanged = true;
                        latest = null;
                        wanted[i] = screenshot.Id;
                        added.Add(screenshot.Id);
                    }
                    else
                    {
                        wanted[i] = screenshots[i];
                    }
                }

                var kept = wanted.ToHashSet(StringComparer.Ordinal);
                foreach (string id in current.Where(id => !kept.Contains(id)))
                {
                    await StoreProjects.DeleteScreenshotAsync(app, packageId, id, token).ConfigureAwait(false);
                    listingChanged = true;
                    latest = null;
                }

                // What is left keeps its order, followed by the uploads.
                string[] order = [.. current.Where(kept.Contains), .. added];
                if (!order.SequenceEqual(wanted, StringComparer.Ordinal))
                {
                    await StoreProjects.ReorderScreenshotsAsync(app, packageId, wanted, token).ConfigureAwait(false);
                    listingChanged = true;
                    latest = null;
                }
            }

            // Last, so that a project goes public only with the listing it was meant to have.
            if (@public is { } visible)
            {
                step = "public";
                latest = await StoreProjects.UpdateAsync(app, packageId, new UpdateDeveloperPackageRequest { Published = visible },
                    token).ConfigureAwait(false);
                madePublic = visible;
            }

            step = null;
            latest ??= await StoreProjects.GetAsync(app, packageId, token).ConfigureAwait(false);
            return ToolResult<ProjectResponse>.Success(ToProject(latest));
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            ToolError error = ToToolError(ex, step, release: false, cancellationToken);
            return new ToolResult<ProjectResponse>(null, listingChanged ? AfterPartialChange(error) : error);
        }
        finally
        {
            // What the Store accepted is told even when a later step failed.
            var lines = new List<string>();
            if (listingChanged)
                lines.Add(string.Format(ExtensionsStrings.StoreProject_ListingUpdated, packageId));
            if (madePublic is { } shown)
                lines.Add(string.Format(shown ? ExtensionsStrings.StoreProject_MadePublic : ExtensionsStrings.StoreProject_MadeHidden, packageId));
            if (lines.Count != 0)
                Notify(editor, ExtensionsStrings.StoreProject_Title, string.Join(Environment.NewLine, lines), packageId);
        }
    }

    [McpServerTool(Name = "update_store_release", Destructive = false, OpenWorld = true)]
    [Description("Changes a release of one of the signed-in user's Beutl Store projects: its title, its release notes and their translations in the Store's languages, "
        + "the Beutl versions it targets, and whether it is public. Pass only what should change, at least one. "
        + "A public release is listed in the Store only while its project is public too. Returns the release. "
        + "Errors: sign_in_required, store_project_not_found, store_project_not_owned, release_not_found, "
        + "release_has_no_file (a release without a file cannot be made public), invalid_value, store_request_failed.")]
    public Task<ToolResult<UpdateReleaseResponse>> UpdateStoreRelease(
        [Description("Package ID of one of the user's projects, as list_store_projects returns it.")] string packageId,
        [Description("Version of the release, as read_store_project lists it.")] string version,
        [Description("Release title, at most 50 characters.")] string? title = null,
        [Description("Release notes, at most 1000 characters.")] string? releaseNotes = null,
        [Description("Beutl versions the release supports: a version or a NuGet version range. A store project's release keeps one.")] string? targetVersion = null,
