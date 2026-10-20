namespace Beutl.Editor.VersionControl;

internal sealed partial class GitCliVersionControlService
{
    private async Task EnsureRepositoryHygieneSerializedCoreAsync(CancellationToken cancellationToken)
    {
        RepositoryInfo repository = GetRepository();
        (GitAvailability availability, IGitCliRunner runner)
            = await GetInstalledRuntimeCoreAsync(cancellationToken).ConfigureAwait(false);

        try
        {
            await EnsureRepositoryHygienePreflightCoreAsync(
                    repository,
                    runner,
                    cancellationToken)
                .ConfigureAwait(false);
        }
        catch (Exception ex)
            when (ex is VersionControlConflictedException or DetachedHeadNotSupportedException)
        {
            // Opening keeps such a repository tracked until the state is resolved outside Beutl, so the
            // next commit finishes this hygiene instead of recording a snapshot without it.
            _hygieneDeferred = true;
            throw;
        }

        bool lfsRequested = _installationLocator.Config.UseLfsWhenAvailable.Value;
        await EnsureRepositoryHygieneCoreAsync(
                repository,
                runner,
                lfsRequested && availability.LfsInstalled,
                // Every machine using this repository shares the block. Only turning the
                // setting off while the project is open is a decision about it.
                removeManagedLfs: !lfsRequested && _lastLfsRequested == true,
                cancellationToken)
            .ConfigureAwait(false);
        _lastLfsRequested = lfsRequested;
        _hygieneDeferred = false;
    }

    private async Task InitializeCoreAsync(
        InitOptions options,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(options.TargetRepository);
        string projectRoot = options.TargetRepository.ProjectRoot;

        (GitAvailability availability, IGitCliRunner runner)
            = await GetInstalledRuntimeCoreAsync(cancellationToken).ConfigureAwait(false);
        (RepositoryInfo repository, RepositoryInfo? discoveredRepository) = await ResolveInitializationRepositoryAsync(
                options,
                projectRoot,
                runner,
                cancellationToken)
            .ConfigureAwait(false);

        if (Repository is not null
            && !RepositoryInfo.AreSamePath(Repository.ProjectRoot, projectRoot)
            && Repository != repository)
        {
            throw new InvalidOperationException(
                "This service is already associated with a different project.");
        }

        await EnsureInitializationIdentityAsync(
                options,
                repository,
                runner,
                cancellationToken)
            .ConfigureAwait(false);

        EnsureHygienePathsAreSafe(repository);
        if (discoveredRepository is not null)
        {
            await EnsureInitializationPreflightCoreAsync(
                    repository,
                    runner,
                    cancellationToken)
                .ConfigureAwait(false);
            Repository = repository;
        }
        else
        {
            // Before git init there is no repository to ask what it ignores, so an unignored nested
            // repository is refused only at the first snapshot, which leaves the new repository without
            // a commit for the next initialization to continue.
            repository = await CreateRepositoryAsync(
                    repository,
                    projectRoot,
                    options,
                    runner,
                    cancellationToken)
                .ConfigureAwait(false);
        }

        if (options.Identity is not null)
        {
            await SetLocalIdentityCoreAsync(
                    repository,
                    runner,
                    options.Identity,
                    cancellationToken)
                .ConfigureAwait(false);
        }

        await WriteInitialHygieneFilesAsync(
                repository,
                runner,
                options,
                availability,
                cancellationToken)
            .ConfigureAwait(false);

        WorkspaceStatus status = await GetStatusCoreAsync(
                repository,
                runner,
                cancellationToken,
                CreateSnapshotExcludePathspecs(repository))
            .ConfigureAwait(false);
        if (!status.IsClean)
        {
            await RaiseLargeMediaNoticeIfNeededAsync(
                    repository,
                    runner,
                    status,
                    cancellationToken)
                .ConfigureAwait(false);
        }

        await RaiseIgnoredProjectFilesNoticeIfNeededAsync(
                repository,
                runner,
                cancellationToken)
            .ConfigureAwait(false);

        await CommitInitialSnapshotAsync(
                repository,
                runner,
                cancellationToken)
            .ConfigureAwait(false);

        TryEnsureWatcher();
        await TryRaiseLfsQuotaNoticeIfNeededAsync(
            repository,
            runner).ConfigureAwait(false);
        await TryQueueStatusChangedCoreAsync(cancellationToken).ConfigureAwait(false);
    }

    private static async Task<(RepositoryInfo Repository, RepositoryInfo? Discovered)>
        ResolveInitializationRepositoryAsync(
            InitOptions options,
            string projectRoot,
            IGitCliRunner runner,
            CancellationToken cancellationToken)
    {
        RepositoryInfo? discoveredRepository = Directory.Exists(projectRoot)
            ? await DiscoverRepositoryCoreAsync(
                    projectRoot,
                    runner,
                    cancellationToken)
                .ConfigureAwait(false)
            : null;
        if (discoveredRepository is { IsNestedInForeignRepo: true })
        {
            if (discoveredRepository != options.TargetRepository)
            {
                throw new EnclosingRepositoryConsentRequiredException(discoveredRepository);
            }

            return (discoveredRepository, discoveredRepository);
        }

        if (discoveredRepository is not null)
        {
            if (discoveredRepository != options.TargetRepository)
            {
                throw new InvalidOperationException(
                    "The selected repository does not match the repository containing the project.");
            }

            return (discoveredRepository, discoveredRepository);
        }

        if (options.TargetRepository.IsNestedInForeignRepo)
        {
            throw new InvalidOperationException(
                "The selected existing repository no longer contains the project.");
        }

        return (options.TargetRepository, null);
    }

    private static async Task EnsureInitializationIdentityAsync(
        InitOptions options,
        RepositoryInfo repository,
        IGitCliRunner runner,
        CancellationToken cancellationToken)
    {
        GitIdentity? identity = options.Identity;
        if (identity is not null)
        {
            ValidateIdentity(identity);
        }
        else if (Directory.Exists(repository.RepoRoot))
        {
            identity = await GetIdentityCoreAsync(
                    repository,
                    runner,
                    cancellationToken)
                .ConfigureAwait(false);
        }

        if (identity is null)
        {
            throw new GitIdentityRequiredException();
        }
    }

    private async Task<RepositoryInfo> CreateRepositoryAsync(
        RepositoryInfo repository,
        string projectRoot,
        InitOptions options,
        IGitCliRunner runner,
        CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(projectRoot);
        Repository = repository;
        // Follow init.defaultBranch as git init does. An invalid value makes git init itself fail, so
        // main replaces it for that one command.
        string? configuredBranch = await GetConfiguredInitialBranchAsync(
                repository,
                runner,
                cancellationToken)
            .ConfigureAwait(false);
        bool useConfiguredBranch = configuredBranch is not null
                                   && await IsValidInitialBranchNameAsync(
                                           repository,
                                           runner,
                                           configuredBranch,
                                           cancellationToken)
                                       .ConfigureAwait(false);
        string[] initArguments = configuredBranch is null || useConfiguredBranch
            ? ["init"]
            : ["-c", "init.defaultBranch=main", "init"];
        string initialBranch = useConfiguredBranch ? configuredBranch! : "main";
        await runner.RunAsync(
            repository,
            initArguments,
            GitCommandOptions.Local,
            cancellationToken).ConfigureAwait(false);
        await runner.RunAsync(
            repository,
            ["symbolic-ref", "HEAD", $"refs/heads/{initialBranch}"],
            GitCommandOptions.Local,
            cancellationToken).ConfigureAwait(false);

        RepositoryInfo? initializedRepository = await DiscoverRepositoryCoreAsync(
                projectRoot,
                runner,
                cancellationToken)
            .ConfigureAwait(false);
        if (initializedRepository is not null
            && initializedRepository != options.TargetRepository)
        {
            throw new InvalidOperationException(
                "The initialized repository could not be resolved safely.");
        }

        if (initializedRepository is not null)
        {
            repository = initializedRepository;
            Repository = repository;
        }

        return repository;
    }

    private async Task WriteInitialHygieneFilesAsync(
        RepositoryInfo repository,
        IGitCliRunner runner,
        InitOptions options,
        GitAvailability availability,
        CancellationToken cancellationToken)
    {
        string ignorePath = Path.Combine(repository.ProjectRoot, ".gitignore");
        string attributesPath = Path.Combine(repository.ProjectRoot, ".gitattributes");
        bool useLfs = options.UseLfsWhenAvailable && availability.LfsInstalled;
        bool removeManagedLfs = false;
        if (useLfs)
        {
            useLfs = await TryInstallLfsLocallyAsync(
                    repository,
                    runner,
                    cancellationToken)
                .ConfigureAwait(false);
            removeManagedLfs = !useLfs;
        }

        await EnsureLinesAsync(
                ignorePath,
                ProjectPathRules.GitIgnoreLines,
                cancellationToken)
            .ConfigureAwait(false);
        await EnsureAttributesAsync(
                attributesPath,
                useLfs,
                removeManagedLfs,
                cancellationToken)
            .ConfigureAwait(false);
        _lastLfsRequested = options.UseLfsWhenAvailable;
