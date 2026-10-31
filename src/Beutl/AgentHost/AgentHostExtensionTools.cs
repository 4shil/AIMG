using System.ComponentModel;
using System.Net;
using Beutl.AgentToolkit.Common;
using Beutl.AgentToolkit.Reconciliation;
using Beutl.AgentToolkit.Tools;
using Beutl.Api;
using Beutl.Api.Clients;
using Beutl.Api.Objects;
using Beutl.Api.Services;
using Beutl.Logging;
using Beutl.Services;
using Beutl.ViewModels.ExtensionsPages;
using Microsoft.Extensions.Logging;
using ModelContextProtocol.Server;
using NuGet.Packaging;
using NuGet.Packaging.Core;
using NuGet.Versioning;
using Refit;

namespace Beutl.AgentHost;

[McpServerToolType]
internal sealed class AgentHostExtensionTools(EditorService editor, ProjectService projects) : ToolBase
{
    private const string StoreRetryHint =
        "Try again later, or install the extension from a file with install_extension and its path.";
    private static readonly ILogger s_logger = Log.CreateLogger<AgentHostExtensionTools>();

    public sealed record SearchItem(string PackageId, string? DisplayName, string Publisher, string? Description, bool Paid, bool Owned);
    public sealed record SearchResponse(IReadOnlyList<SearchItem> Extensions);
    public sealed record InstalledItem(string PackageId, string? InstalledVersion, string? LoadedVersion,
        string? PendingInstallVersion, bool PendingUninstall, bool RestartRequired);
    // BeutlVersion is the version of this Beutl, which an extension built for it references Beutl.Extensibility.Sdk at.
    public sealed record ListResponse(string BeutlVersion, IReadOnlyList<InstalledItem> Extensions);
    public sealed record InstallResponse(string PackageId, string Version, string Status, bool Loaded, bool RestartRequired);
    public sealed record ReloadResponse(
        string Name, string BeutlVersion, string Status, bool OldBuildCollected, int ObjectsTakenOut,
        IReadOnlyList<string> ObjectsNotTakenOut, int ObjectsPutBack, IReadOnlyList<string> ObjectsNotPutBack,
        int TabsReopened, IReadOnlyList<string> TabsMissing, bool UndoHistoryCleared, string? LoadError);
    // Listed is true only while the project and this release are both public.
    public sealed record PublishResponse(string PackageId, string Version, string Status, string DashboardUrl,
        bool ProjectCreated, bool Listed, AgentHostStoreTools.ProjectResponse Project);

    [McpServerTool(Name = "search_extensions", ReadOnly = true, OpenWorld = true)]
    [Description("Searches the Beutl Store for extensions. Use a returned packageId with install_extension.")]
    public ValueTask<ToolResult<SearchResponse>> SearchExtensions(
        [Description("Search terms for the extension name or description.")] string query,
        [Description("Number of results to skip.")] int offset = 0,
        [Description("Maximum results to return, from 1 to 30.")] int limit = 20,
        CancellationToken cancellationToken = default)
        => ExecuteAsync(async () =>
        {
            if (string.IsNullOrWhiteSpace(query)) throw ReconcileException.Rejected("Provide a search query.", "query");
            if (offset < 0) throw ReconcileException.Rejected("Offset must be nonnegative.", "offset");
            if (limit is < 1 or > 30) throw ReconcileException.Rejected("Limit must be between 1 and 30.", "limit");

            return await LoadStoreAsync(
                (discover, token) => discover.Search(query.Trim(), token, offset, limit, PackageKindFilter.Extension),
                cancellationToken);
        });

    [McpServerTool(Name = "list_store_extensions", ReadOnly = true, OpenWorld = true)]
    [Description("Lists the extensions featured in the Beutl Store. Use offset and limit to page through the list.")]
    public ValueTask<ToolResult<SearchResponse>> ListStoreExtensions(
        [Description("Number of results to skip.")] int offset = 0,
        [Description("Maximum results to return, from 1 to 30.")] int limit = 20,
        CancellationToken cancellationToken = default)
        => ExecuteAsync(async () =>
        {
            if (offset < 0) throw ReconcileException.Rejected("Offset must be nonnegative.", "offset");
            if (limit is < 1 or > 30) throw ReconcileException.Rejected("Limit must be between 1 and 30.", "limit");

            return await LoadStoreAsync(
                (discover, token) => discover.GetFeatured(token, offset, limit, PackageKindFilter.Extension),
                cancellationToken);
        });

    [McpServerTool(Name = "list_installed_extensions", ReadOnly = true, OpenWorld = false)]
    [Description("Lists extensions installed in the Beutl profile, the version loaded in this editor, and pending package changes.")]
    public ValueTask<ToolResult<ListResponse>> ListInstalledExtensions(CancellationToken cancellationToken = default)
        => ExecuteAsync(async () =>
        {
            var app = RequireApplication();
            await editor.ExtensionStartupRestrictedMode.WaitAsync(cancellationToken).ConfigureAwait(false);
            using var lease = await app.Lock.LockAsync(cancellationToken).ConfigureAwait(false);
            var installed = app.GetResource<InstalledPackageRepository>().GetProfilePackages()
                .Where(package => PackageManager.ReadInstalledPackage(package)?.Tags.GetPackageKind() == PackageKind.Extension)
                .ToLookup(package => package.Id, StringComparer.OrdinalIgnoreCase);
            var loaded = app.GetResource<PackageManager>().LoadedPackage
                .Where(package => !package.SideLoad)
                .Select(package => new PackageIdentity(package.Name, NuGetVersion.Parse(package.Version)))
                .ToLookup(package => package.Id, StringComparer.OrdinalIgnoreCase);
            var (installs, uninstalls) = app.GetResource<PackageChangesQueue>().GetProfileChanges();
            // The queue is shared with materials and templates, so keep only changes that belong to extensions.
            PackageIdentity[] extensionInstalls = [.. installs.Where(IsExtension)];
            PackageIdentity[] extensionUninstalls = [.. uninstalls.Where(IsExtension)];
            var pending = extensionInstalls.ToLookup(package => package.Id, StringComparer.OrdinalIgnoreCase);
            var pendingRemoval = extensionUninstalls.Select(package => package.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
            string[] names = [.. installed.Select(entry => entry.Key).Concat(loaded.Select(entry => entry.Key))
                .Concat(pending.Select(entry => entry.Key)).Concat(pendingRemoval)
                .Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase)];
            return new ListResponse(BeutlApplication.Version, [.. names.Select(name =>
            {
                string? installedVersion = LatestVersion(installed[name]);
                string? loadedVersion = LatestVersion(loaded[name]);
                bool pendingUninstall = pendingRemoval.Contains(name);
                return new InstalledItem(name, installedVersion, loadedVersion, LatestVersion(pending[name]), pendingUninstall,
                    installedVersion != loadedVersion || pending.Contains(name) || pendingUninstall);
            })]);

            bool IsExtension(PackageIdentity package)
            {
                // An installed or loaded extension identifies every queued change for the same package.
                if (installed.Contains(package.Id) || loaded.Contains(package.Id))
                    return true;

                try
                {
                    LocalPackage? local = PackageManager.ReadInstalledPackage(package);
                    if (local is null)
                    {
                        string directory = Helper.ResolveInstalledDirectory(package);
                        if (Directory.Exists(directory))
                        {
                            using var reader = new PackageFolderReader(directory);
                            local = new LocalPackage(reader.NuspecReader);
                        }
                    }
                    if (local is not null)
                        return local.Tags.GetPackageKind() == PackageKind.Extension;

                    // A failed install can leave the archive without extracting it.
                    string archive = Helper.GetNupkgFilePath(package.Id, package.Version.ToString());
                    if (!File.Exists(archive))
                        return false;
                    using FileStream stream = File.OpenRead(archive);
                    return Helper.ReadLocalPackageFromNupkgFile(stream)?.Tags.GetPackageKind() == PackageKind.Extension;
                }
                catch (Exception ex) when (ex is not OutOfMemoryException)
                {
                    s_logger.LogWarning(ex, "Could not determine the kind of pending package {PackageId}.", package.Id);
                    return false;
                }
            }
        });

    // Destructive, the default: a reload replaces the extension's objects and clears undo histories.
    [McpServerTool(Name = "reload_extension", OpenWorld = false)]
    [Description("Loads an extension you are developing from its build output folder into the running editor, or reloads it after each rebuild, without closing the project. Its objects in the open scenes and its tool tabs come back as the new build, with their values and state; the undo history of the scenes that use it is cleared. The last build that loaded stays loaded across restarts. "
        + "To make one: when `dotnet` is missing, install the .NET SDK with dotnetup; create a class library whose project is `<Project Sdk=\"Beutl.Extensibility.Sdk/VERSION\">`, VERSION being beutlVersion from list_installed_extensions (on a development build of Beutl, the newest release before it), with the package source https://nuget.beditor.net/v3/index.json (guide: https://docs.beutl.beditor.net/extensions/create-csproj). Leave DebugApplication off, so the build is not copied to the sideload folder. "
        + "Build with `dotnet build`, then call this with the output folder. Types from the build are written `[AssemblyName]Namespace:Type` in apply_edit, or `[AssemblyName]:Type` when the namespace is the assembly name.")]
    public async Task<ToolResult<ReloadResponse>> ReloadExtension(
        [Description("Absolute path to the build output folder that holds the extension's assembly, such as bin/Debug/net11.0.")] string path,
        [Description("The extension's assembly name, when the folder does not show which assembly it is.")] string? assemblyName = null,
        CancellationToken cancellationToken = default)
    {
        try
        {
            if (!Path.IsPathFullyQualified(path))
                throw ReconcileException.Rejected("Provide an absolute path to the build output folder.", "path");
            var app = RequireApplication();
            if (await editor.ExtensionStartupRestrictedMode.WaitAsync(cancellationToken).ConfigureAwait(false))
            {
                throw new ReconcileException(new ToolError("extension_restricted_mode",
                    "Beutl started without extensions after a crash, so none load until it restarts normally."));
            }

            // The same lock as install_extension, so that an install and a first load of the same name do not both pass
            // their conflict checks.
            using var lease = await app.Lock.LockAsync(cancellationToken).ConfigureAwait(false);
            var reloader = new DevelopmentExtensionReloader(
                app.GetResource<PackageManager>(),
                app.GetResource<InstalledPackageRepository>(),
                editor,
                editor.AppServices.GetService(typeof(INotificationService)) as INotificationService);
            DevelopmentReloadReport report = await reloader.ReloadAsync(path, assemblyName, cancellationToken)
                .ConfigureAwait(false);
            return ToolResult<ReloadResponse>.Success(new ReloadResponse(
                report.Name, BeutlApplication.Version,
                report.LoadError is not null ? "load_failed" : report.FirstLoad ? "loaded" : "reloaded",
                report.OldBuildCollected, report.ObjectsTakenOut, report.ObjectsNotTakenOut, report.ObjectsPutBack,
                report.ObjectsNotPutBack, report.TabsReopened, report.TabsMissing, report.HistoriesCleared > 0,
                report.LoadError));
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (ReconcileException ex)
        {
            return new ToolResult<ReloadResponse>(null, ex.Error);
        }
        catch (DevelopmentReloadException ex)
        {
            return ToolResult<ReloadResponse>.Failure(ex.Code, ex.Message, path);
        }
    }

    [McpServerTool(Name = "publish_extension", Destructive = false, OpenWorld = true)]
    [Description("Publishes a release of an extension to the Beutl Store with the signed-in user's Beutl account. "
        + "Pack it first with `dotnet pack`; the release takes its title from Title and its notes from PackageReleaseNotes in the project. "
        + "When the user has no project with the package ID yet, this creates one, hidden: the Store lists it only once update_store_project makes it public. "
        + "Returns published with projectCreated, listed (true only while the project and this release are both public) and the project as read_store_project returns it, "
        + "whose missing lists what its listing still lacks. "
        + "Errors: sign_in_required, extension_not_owned, version_exists, package_id_unavailable, invalid_package_id, invalid_package, "
        + "package_too_large, storage_quota_exceeded, publish_failed.")]
    public async Task<ToolResult<PublishResponse>> PublishExtension(
        [Description("Absolute path to the .nupkg file.")] string path,
        CancellationToken cancellationToken = default)
    {
        PackageToPublish? package = null;
        bool created = false;
        bool published = false;
        try
        {
            if (!Path.IsPathFullyQualified(path) || !Path.GetExtension(path).Equals(".nupkg", StringComparison.OrdinalIgnoreCase))
                throw ReconcileException.Rejected("Provide an absolute path to a .nupkg file.", "path");
            var app = RequireApplication();
            using var lifetime = app.CreateLifetimeLinkedTokenSource(cancellationToken);
            CancellationToken token = lifetime.Token;
            package = await PackagePublisher.ReadAsync(path, token).ConfigureAwait(false);

            // The owner's view tells a missing project from another user's, hidden ones included.
            DeveloperPackageResponse project;
            try
            {
                project = await StoreProjects.GetAsync(app, package.Id, token).ConfigureAwait(false);
            }
            catch (StoreProjectException ex) when (ex.Failure == StoreProjectFailure.ProjectNotFound)
            {
                project = await StoreProjects.CreateAsync(app, package.Id, token).ConfigureAwait(false);
                created = true;
            }

            PackagePublisher.RequireNewVersion(package, project.Releases.Select(release => release.Version));
            await PackagePublisher.PublishAsync(app, package, token).ConfigureAwait(false);
            published = true;

            project = await StoreProjects.GetAsync(app, package.Id, token).ConfigureAwait(false);
            bool listed = project.Published && PackagePublisher.HasVersion(package,
                project.Releases.Where(release => release.Published).Select(release => release.Version));
            return ToolResult<PublishResponse>.Success(new PublishResponse(package.Id, package.Version, "published",
                PackagePublisher.DashboardUrl(package.Id), created, listed, AgentHostStoreTools.ToProject(project)));
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (ReconcileException ex)
        {
            return new ToolResult<PublishResponse>(null, ex.Error);
        }
        catch (PackagePublishException ex)
        {
            ToolError error = ex.Failure switch
            {
                PackagePublishFailure.SignInRequired => new ToolError("sign_in_required", ex.Message,
                    Hint: "Ask the user to sign in to Beutl, then call this again."),
                PackagePublishFailure.InvalidPackage => new ToolError("invalid_package", ex.Message, "path"),
                PackagePublishFailure.TooLarge => new ToolError("package_too_large", ex.Message, "path"),
                // The project went away after it was looked up.
                PackagePublishFailure.PackageNotFound => new ToolError("store_project_not_found", ex.Message,
                    Hint: "Call this again to create the project."),
                PackagePublishFailure.NotOwner => new ToolError("extension_not_owned", ex.Message,
                    Hint: "Use a package ID of the user's own project."),
                PackagePublishFailure.VersionExists => new ToolError("version_exists", ex.Message,
                    Hint: "Raise Version in the project and pack it again."),
                PackagePublishFailure.QuotaExceeded => new ToolError("storage_quota_exceeded", ex.Message),
                _ => new ToolError("publish_failed", ex.Message),
            };
            return new ToolResult<PublishResponse>(null, AfterPartialPublish(error));
        }
        catch (StoreProjectException ex)
        {
            ToolError error = ex.Failure switch
