namespace Beutl.AgentToolkit.Installation;

internal enum AgentToolkitInstallationState
{
    UpToDate,
    Outdated,

    // The folder is not there, as when its drive is disconnected.
    FolderMissing,
}

// An installation as it is on the disk now, with what is left of what it installed.
internal sealed record AgentToolkitInstallationStatus(
    AgentToolkitInstallation Installation,
    bool HasSkills,
    bool HasSubagents,
    bool HasMcp,
    AgentToolkitInstallationState State)
{
    // This build ships something newer than what is installed. An Outdated installation without it only differs in the
    // optional skills, which a setting turned on or off since.
    public bool IsBehindBundle { get; init; }
}

// What an install writes for the agent of Target.
internal sealed record AgentToolkitInstallRequest(AgentToolkitTarget Target)
{
    public bool InstallSkills { get; init; } = true;

    public bool InstallSubagents { get; init; } = true;

    public bool InstallMcp { get; init; } = true;

    // Null when no server was found, and nothing is registered then.
    public AgentToolkitMcpServerCommand? McpServer { get; init; }

    public IReadOnlySet<string> OptionalGroups { get; init; } = AgentToolkitOptionalGroups.None;
}

internal sealed record AgentToolkitInstallReport(
    IReadOnlyList<string> InstalledFiles,
    IReadOnlyList<BackedUpFile> BackedUpFiles,
    IReadOnlyList<string> RemovedFiles,
    ManualMcpEdit? ManualMcpEdit,
    IReadOnlyList<string> CliErrors);

// The places of an installation, null where it has nothing.
internal sealed record AgentToolkitDestinations(string? Skills, string? Subagents, string? Mcp)
{
    // What other installations use too, and so stays.
    public IReadOnlyList<string> Shared { get; init; } = [];
}

// ManualRemoval is a configuration file to edit by hand, which Beutl does not rewrite.
internal sealed record AgentToolkitUninstallReport(
    int RemovedFileCount, IReadOnlyList<string> KeptFiles, bool RemovedMcp, string? ManualRemoval, IReadOnlyList<string> CliErrors);

/// <summary>
/// Installs the toolkit for agents, and keeps the record of where each installation is, whether it is what this build
/// ships, and what to remove.
/// </summary>
internal sealed class AgentToolkitInstallationManager
{
    // The settings page and the startup notice of any window change the one manifest, so they take turns.
    private static readonly SemaphoreSlim s_gate = new(1, 1);

    private readonly Lazy<IReadOnlyList<AgentToolkitAsset>> _assets = new(BundledAgentToolkitAssets.Load);

    public string ManifestPath { get; init; } = AgentToolkitInstallManifestStore.GetDefaultPath();

    public IReadOnlyList<AgentToolkitAsset> Assets
    {
        get => _assets.Value;
        init => _assets = new Lazy<IReadOnlyList<AgentToolkitAsset>>(value);
    }

    // The folder of the global scope.
    public string UserProfile { get; init; } = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

    // Decides which agent an unrecorded installation in a folder of several agents is shown as.
    public string? PreferredAgentId { get; init; }

    // Whether installs of earlier versions, which recorded no MCP registrations, are expected to have made them.
    public bool ExpectsUnrecordedMcp { get; init; } = true;

    public Func<McpCliCommand, Task<McpCliResult>> RunMcpCli { get; init; } = command => McpCliRunner.RunAsync(command);

    // The server discovers the editors of this profile through AIMG_HOME and authenticates to
    // them itself, so the agent config never holds a process-specific URL or the bearer token.
    // Absolute, because the agent host starts the server from a working directory of its own.
    // The server reads no settings, so the entry also names the optional skills it is to serve.
    public static IReadOnlyDictionary<string, string> GetMcpServerEnvironment(IReadOnlySet<string> optionalGroups)
    {
        var environment = new Dictionary<string, string>
        {
            [BeutlEnvironment.HomeVariable] = Path.GetFullPath(BeutlEnvironment.GetHomeDirectoryPath())
        };
        if (optionalGroups.Count > 0)
            environment[AgentToolkitOptionalGroups.EnvironmentVariable] = AgentToolkitOptionalGroups.Format(optionalGroups);
        return environment;
    }

    // The command that registers the server with an agent whose registrations only its CLI changes.
    public static McpCliCommand? BuildRegistration(
        AgentToolkitTarget target, AgentToolkitMcpServerCommand server, IReadOnlySet<string> optionalGroups)
        => AgentMcpCliCommands.BuildStdio(
            target.AgentId, target.Scope, AgentToolkitInstallOptions.DefaultServerName,
            server.Command, server.Arguments, GetMcpServerEnvironment(optionalGroups));

    // Where an install for the agent goes, in the global scope under UserProfile.
    public AgentToolkitTarget Resolve(
        string agentId, AgentInstallScope scope, string projectRoot = "", AgentToolkitOverrides? overrides = null)
        => AgentToolkitTarget.Resolve(agentId, scope, projectRoot, overrides ?? new AgentToolkitOverrides(), UserProfile);

    public AgentToolkitTarget GetTarget(AgentToolkitInstallation installation)
        => Resolve(installation.AgentId, installation.Scope, installation.Root, new AgentToolkitOverrides(
            installation.Skills?.Directory, installation.Subagents?.Directory,
            installation.McpConfigFileName, installation.McpServersPropertyName));

    // optionalGroups are the ones the settings turn on now.
    public IReadOnlyList<AgentToolkitInstallationStatus> List(IReadOnlySet<string> optionalGroups)
        => LoadManifest() is { } manifest
            ? [.. manifest.Installations!.Select(installation => Describe(manifest, installation, optionalGroups)).OfType<AgentToolkitInstallationStatus>()]
            : [];

    // The manifest with every installation and registration in it, whichever version wrote it.
    private AgentToolkitInstallManifest? LoadManifest()
    {
        if (AgentToolkitInstallManifestStore.Load(ManifestPath) is not { } manifest)
            return null;

        // Earlier versions recorded a file by the way it was written, which can lead through a link.
        manifest = manifest with { Files = [.. manifest.Files.Select(file => file with { Path = ResolvePath(file.Path) })] };

        // Without the unrecorded registrations, an update would leave their old entries, which hold a token, where they are.
        if (manifest.McpTargets is null && AgentToolkitInstallManifestStore.IsMcpLayoutOutdated(manifest))
        {
            manifest = manifest with
            {
                McpTargets = AgentToolkitInstallationFinder.FindUnrecordedMcp(manifest, UserProfile, ExpectsUnrecordedMcp),
            };
        }

        return manifest with { Installations = AgentToolkitInstallationFinder.Find(manifest, PreferredAgentId, UserProfile) };
    }

    // Null when nothing is left of it: its files were removed by hand.
    private AgentToolkitInstallationStatus? Describe(
        AgentToolkitInstallManifest manifest, AgentToolkitInstallation installation, IReadOnlySet<string> optionalGroups)
    {
        if (!Directory.Exists(installation.Root))
        {
            return new AgentToolkitInstallationStatus(
                installation, installation.Skills is not null, installation.Subagents is not null,
                installation.McpLocation is not null, AgentToolkitInstallationState.FolderMissing);
        }

        InstalledFileRecord[] skills = GetFiles(manifest, installation, installation.Skills, AgentToolkitAssetKind.Skill);
        InstalledFileRecord[] subagents = GetFiles(manifest, installation, installation.Subagents, AgentToolkitAssetKind.Subagent);
        InstalledMcpTarget? mcp = FindMcpTarget(manifest, installation);
        if (skills.Length == 0 && subagents.Length == 0 && mcp is null)
            return null;

        bool behind = mcp is { Layout: < AgentToolkitInstallManifest.CurrentMcpLayout }
                      || (skills.Length > 0 && IsBehind(installation, installation.Skills!, AgentToolkitAssetKind.Skill, skills))
                      || (subagents.Length > 0
                          && IsBehind(installation, installation.Subagents!, AgentToolkitAssetKind.Subagent, subagents));
        bool otherSkills = skills.Length > 0
                           && !GetOptionalGroups(installation, installation.Skills!, skills).SetEquals(optionalGroups);
        return new AgentToolkitInstallationStatus(
            installation, skills.Length > 0, subagents.Length > 0, mcp is not null,
            behind || otherSkills ? AgentToolkitInstallationState.Outdated : AgentToolkitInstallationState.UpToDate)
        {
            IsBehindBundle = behind,
        };
    }

    // Compares what an installation took with the same part of what this build ships: a change to an optional group it
    // left out asks for no update.
    private bool IsBehind(
        AgentToolkitInstallation installation, InstalledAssets installed, AgentToolkitAssetKind kind, InstalledFileRecord[] files)
    {
        AgentToolkitAsset[] offered =
        [
            .. Assets.Where(asset => asset.Kind == kind).Offered(GetOptionalGroups(installation, installed, files))
        ];
        if (installed.Hash is { } hash)
            return hash != AgentToolkitInstallManifestStore.ComputeAssetsHash(offered);

        SubagentFileFormat format = AgentCatalog.Find(installation.AgentId)?.SubagentFormat ?? SubagentFileFormat.Markdown;
        string directory = TryGetDirectory(installation.Root, installed.Directory) ?? "";
        Dictionary<string, string> current = offered
            .Select(asset => AgentToolkitInstaller.Render(asset, format))
            .ToDictionary(
                file => Path.GetFullPath(Path.Combine(directory, file.RelativePath)),
                file => AgentToolkitInstallManifestStore.ComputeContentHash(file.Content),
                AgentToolkitInstallManifestStore.PathComparer);
        return current.Any(expected => !files.Any(file =>
                   AgentToolkitInstallManifestStore.PathComparer.Equals(file.Path, expected.Key)
                   && string.Equals(file.Sha256, expected.Value, StringComparison.OrdinalIgnoreCase)))
               // An update removes a file that is no longer shipped, unless it was edited.
               || files.Any(file => !current.ContainsKey(file.Path) && AgentToolkitInstallManifestStore.IsUnedited(file) == true);
    }

    private IReadOnlySet<string> GetOptionalGroups(
        AgentToolkitInstallation installation, InstalledAssets installed, InstalledFileRecord[] files)
    {
        if (installed.Hash is not null)
            return (installed.OptionalGroups ?? []).ToHashSet(StringComparer.Ordinal);

        string directory = TryGetDirectory(installation.Root, installed.Directory) ?? "";
        HashSet<string> paths = files.Select(file => file.Path).ToHashSet(AgentToolkitInstallManifestStore.PathComparer);
        return Assets
            .Where(asset => asset.OptionalGroup is not null
                            && paths.Contains(Path.GetFullPath(Path.Combine(directory, asset.RelativePath))))
            .Select(asset => asset.OptionalGroup!)
            .ToHashSet(StringComparer.Ordinal);
    }

    public Task<AgentToolkitInstallReport> UpdateAsync(
        AgentToolkitInstallationStatus status, AgentToolkitMcpServerCommand? mcpServer, IReadOnlySet<string> optionalGroups)
        => InstallAsync(CreateUpdate(status, status.Installation, mcpServer, optionalGroups));

    public Task<AgentToolkitInstallReport> InstallAsync(AgentToolkitInstallRequest request)
        => ChangeAsync(() => InstallCoreAsync(request));

    // Goes on in root with an installation whose folder was moved there or renamed, and brings it up to date.
    public Task<AgentToolkitInstallReport> RelocateAsync(
        AgentToolkitInstallationStatus status, string root, AgentToolkitMcpServerCommand? mcpServer,
        IReadOnlySet<string> optionalGroups)
        => ChangeAsync(() =>
        {
            root = Path.GetFullPath(root);
            if (LoadManifest() is { } manifest)
                AgentToolkitInstallManifestStore.Save(ManifestPath, Relocate(manifest, status.Installation.Root, root));
            return InstallCoreAsync(CreateUpdate(status, status.Installation with { Root = root }, mcpServer, optionalGroups));
        });

    private AgentToolkitInstallRequest CreateUpdate(
        AgentToolkitInstallationStatus status, AgentToolkitInstallation installation,
        AgentToolkitMcpServerCommand? mcpServer, IReadOnlySet<string> optionalGroups) => new(GetTarget(installation))
        {
            InstallSkills = status.HasSkills,
            InstallSubagents = status.HasSubagents,
            InstallMcp = status.HasMcp,
            McpServer = mcpServer,
            OptionalGroups = optionalGroups,
        };

    private static async Task<T> ChangeAsync<T>(Func<Task<T>> change)
    {
        await s_gate.WaitAsync().ConfigureAwait(false);
        try
        {
            return await Task.Run(change).ConfigureAwait(false);
        }
        finally
        {
            s_gate.Release();
        }
    }

    // Everything recorded in the folder moved with it, whichever agent it is for, so that the files are still told from
    // the ones the user edited. What was already recorded in the new folder comes first.
    private static AgentToolkitInstallManifest Relocate(AgentToolkitInstallManifest manifest, string oldRoot, string newRoot)
    {
        // The files and registrations are recorded by their canonical paths.
        string from = ResolvePath(oldRoot), to = ResolvePath(newRoot);
        StringComparer paths = AgentToolkitInstallManifestStore.PathComparer;
        return manifest with
        {
            Files =
            [
                .. manifest.Files.OrderBy(file => IsInside(file.Path, from))
                    .Select(file => file with { Path = Move(file.Path) }).DistinctBy(file => file.Path, paths)
            ],
            McpTargets =
            [
                .. (manifest.McpTargets ?? []).OrderBy(target => IsInside(target.Location, from))
                    .Select(target => target with { Location = Move(target.Location) }).DistinctBy(target => target.Location, paths)
            ],
            Installations =
            [
                .. manifest.Installations!.OrderBy(IsMoved)
                    .Select(installation => IsMoved(installation)
                        ? installation with
                        {
                            Root = newRoot,
                            McpLocation = installation.McpLocation is { } location ? Move(location) : null,
                        }
                        : installation)
                    .DistinctBy(installation => (installation.AgentId, installation.Scope, ResolvePath(installation.Root)))
            ],
        };

        bool IsMoved(AgentToolkitInstallation installation) => paths.Equals(ResolvePath(installation.Root), from);
        string Move(string path) => IsInside(path, from) ? Path.Combine(to, Path.GetRelativePath(from, path)) : path;
    }

    private static string ResolvePath(string path)
    {
        try
        {
            return FilePathComparison.ResolveCanonicalPath(path);
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException or NotSupportedException)
        {
            return path;
        }
    }

    // By the canonical paths alone, for a folder that need not be there.
    private static bool IsInside(string path, string folder)
        => path.StartsWith(Path.TrimEndingDirectorySeparator(folder) + Path.DirectorySeparatorChar,
            OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);

    // Tells what was removed by hand, and is no longer recorded, from what is on a drive that is not connected.
    private static Func<string, bool> CreateRemovedCheck(AgentToolkitInstallManifest manifest)
    {
        string[] missingRoots =
            [.. manifest.Installations!.Where(installation => !Directory.Exists(installation.Root)).Select(installation => ResolvePath(installation.Root))];
        return path => AgentToolkitInstallManifestStore.IsMissing(path) && !missingRoots.Any(root => IsInside(path, root));
    }

    private async Task<AgentToolkitInstallReport> InstallCoreAsync(AgentToolkitInstallRequest request)
    {
        AgentToolkitTarget target = request.Target;
        AgentToolkitMcpServerCommand? server = string.IsNullOrWhiteSpace(request.McpServer?.Command) ? null : request.McpServer;
        bool installSubagents = request.InstallSubagents && target.SubagentsDirectory is not null;
        AgentToolkitInstallManifest? previous = LoadManifest();
        AgentToolkitInstallResult result = await AgentToolkitInstaller.InstallAsync(
            new AgentToolkitInstallOptions
            {
                AgentRoot = target.Root,
                SkillsDirectory = target.SkillsDirectory,
                SubagentsDirectory = target.SubagentsDirectory ?? "agents",
                SubagentFormat = target.SubagentFormat,
                InstallSkills = request.InstallSkills,
                InstallSubagents = installSubagents,
                InstallMcp = request.InstallMcp && target.McpConfigFileName is not null && server is not null,
                McpConfigFileName = target.McpConfigFileName ?? ".mcp.json",
                McpConfigRoot = target.McpConfigRoot,
                McpConfigFormat = target.McpConfigFormat,
                McpServersPropertyName = target.McpServersPropertyName,
                McpTypeValue = target.McpTypeValue,
                McpCommand = server?.Command,
                McpArguments = server?.Arguments ?? [],
                McpEnvironment = GetMcpServerEnvironment(request.OptionalGroups),
                // The recorded hashes tell an untouched earlier install from a file the user edited.
                PreviousFiles = previous?.Files ?? [],
                OptionalGroups = request.OptionalGroups,
            },
            Assets).ConfigureAwait(false);

        var cliErrors = new List<string>();
        InstalledMcpTarget? mcp = result.McpConfigPath is { } configPath
            ? new InstalledMcpTarget(configPath, IsConfigFile: true, AgentToolkitInstallManifest.CurrentMcpLayout)
            {
                ServersPropertyName = target.McpServersPropertyName,
                ConfigFormat = target.McpConfigFormat,
            }
            : request.InstallMcp && target.UseCliForMcp && server is not null
              && await RegisterThroughCliAsync(target, server, request.OptionalGroups, cliErrors).ConfigureAwait(false)
                ? new InstalledMcpTarget(target.CliLocation, IsConfigFile: false, AgentToolkitInstallManifest.CurrentMcpLayout)
                : null;

        IReadOnlyList<string> removed = Record(request, installSubagents, result, mcp);
