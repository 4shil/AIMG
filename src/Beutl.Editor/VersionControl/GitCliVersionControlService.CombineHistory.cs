using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Beutl.Language;

namespace Beutl.Editor.VersionControl;

// Combines a snapshot and everything before it into one parentless snapshot, on every branch and tag
// of the repository and of origin, so the media only the earlier snapshots used is no longer
// referenced and the host can free it. The trees stay; only new commit and tag objects are written.
internal sealed partial class GitCliVersionControlService
{
    // Other copies of the repository recognize the rewrite by this trailer (#5537).
    internal const string CombinedHistoryTrailerKey = "Beutl-History-Combined";
    internal const string CombineBackupRefPrefix = "refs/beutl/combine-backup/";
    internal const string CombineRemoteTagRefPrefix = "refs/beutl/combine-remote/tags/";
    internal const string CombinePendingRefPrefix = "refs/beutl/combine-pending/";
    private const string CombineJournalGitPath = "beutl/combine-history.json";
    private const string CombineObjectsGitPath = "beutl/combine-objects";

    private static readonly byte[][] s_signatureHeaders =
    [
        "gpgsig "u8.ToArray(),
        "gpgsig-sha256 "u8.ToArray(),
        "mergetag "u8.ToArray(),
    ];

    private static readonly byte[][] s_tagSignatureStarts =
    [
        "-----BEGIN PGP SIGNATURE-----"u8.ToArray(),
        "-----BEGIN PGP MESSAGE-----"u8.ToArray(),
        "-----BEGIN SSH SIGNATURE-----"u8.ToArray(),
        "-----BEGIN SIGNED MESSAGE-----"u8.ToArray(),
    ];

    private static readonly GitCommandOptions s_unbounded = new(GitCommandExecutionKind.LocalUnbounded);

    private sealed record CombineContext(
        RepositoryInfo Repository,
        IGitCliRunner Runner,
        bool HasOrigin,
        CheckedOutBranchTip Head,
        IReadOnlyList<CombineRef> Refs,
        IReadOnlyDictionary<string, CombineCommitNode> Graph,
        CombineHistoryPlan Plan);

    private async Task<CombineHistoryPreview> PreviewCombineHistoryCoreAsync(
        string sha,
        bool fetch,
        IProgress<string>? progress,
        CancellationToken cancellationToken)
    {
        (RepositoryInfo repository, IGitCliRunner runner, _, CombineHistoryJournal? journal) =
            await BeginCombineAsync(sha, mutates: false, cancellationToken).ConfigureAwait(false);
        if (journal is not null)
        {
            return new CombineHistoryPreview(
                journal.BaseCommit,
                DateTimeOffset.MinValue,
                CombinedSnapshotCount: 0,
                FreedLfsBytes: 0,
                RemovedTags: [],
                HasChanges: true,
                ResumesPendingPush: true);
        }

        bool hasOrigin = await GetOriginUrlAsync(repository, runner, cancellationToken).ConfigureAwait(false) is not null;
        if (hasOrigin && fetch)
        {
            await FetchForCombineAsync(repository, runner, progress, cancellationToken).ConfigureAwait(false);
        }

        CombineContext context = await CreateCombineContextAsync(repository, runner, hasOrigin, sha, cancellationToken)
            .ConfigureAwait(false);
        CombineHistoryPlan plan = context.Plan;
        long freed = plan.HasChanges
            ? await EstimateFreedLfsBytesAsync(context, cancellationToken).ConfigureAwait(false)
            : 0;
        // The plan holds the full id an abbreviated one resolved to.
        return new CombineHistoryPreview(
            plan.BaseCommit,
            DateTimeOffset.FromUnixTimeSeconds(context.Graph[plan.BaseCommit].CommitterTime),
            plan.CombinedSnapshotCount,
            freed,
            plan.RemovedTagNames,
            plan.HasChanges,
            ResumesPendingPush: false);
    }

    // Rewrites the local refs. Nothing here reaches the network, so it can run while the project is
    // closed; PublishCombinedHistoryCoreAsync sends the result afterwards.
    private async Task CombineHistoryCoreAsync(string sha, CancellationToken cancellationToken)
    {
        (RepositoryInfo repository, IGitCliRunner runner, string journalPath, CombineHistoryJournal? pending) =
            await BeginCombineAsync(sha, mutates: true, cancellationToken).ConfigureAwait(false);
        if (pending is not null)
        {
            throw new InvalidOperationException(Strings.VersionControl_CombineHistoryResume);
        }

        bool hasOrigin = await GetOriginUrlAsync(repository, runner, cancellationToken).ConfigureAwait(false) is not null;
        CombineContext context = await CreateCombineContextAsync(repository, runner, hasOrigin, sha, cancellationToken)
            .ConfigureAwait(false);
        CombineHistoryPlan plan = context.Plan;
        if (!plan.HasChanges)
        {
            throw new InvalidOperationException(Strings.VersionControl_CombineHistoryNothingToCombine);
        }

        bool sha256 = await IsSha256RepositoryAsync(repository, runner, cancellationToken).ConfigureAwait(false);
        var rewrites = new Dictionary<string, string>(StringComparer.Ordinal);
        var commitObjects = new List<(string Id, byte[] Content)>();
        IReadOnlyDictionary<string, byte[]> raw = await ReadRawObjectsAsync(
                repository,
                runner,
                plan.Roots.Concat(plan.Rewritten),
                cancellationToken)
            .ConfigureAwait(false);
        var rootIds = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (string root in plan.Roots)
        {
            byte[] content = CreateCombinedRootCommit(raw[root], root);
            string id = HashGitObject("commit", content, sha256);
            commitObjects.Add((id, content));
            rootIds[root] = id;
        }

        foreach ((string commit, string root) in plan.CombinedInto)
        {
            rewrites[commit] = rootIds[root];
        }

        // A root of its own wins over the range that took its commit, so its ref keeps its files.
        foreach ((string root, string id) in rootIds)
        {
            rewrites[root] = id;
        }

        RewriteCommits(plan.Rewritten, context.Graph, raw, rewrites, commitObjects, sha256);

        IReadOnlyDictionary<string, byte[]> rawTags = await ReadRawObjectsAsync(
                repository,
                runner,
                plan.TouchedRefs
                    .Where(reference => reference.IsAnnotatedTag && !plan.IsRemovedTag(reference))
                    .Select(static reference => reference.Value),
                cancellationToken)
            .ConfigureAwait(false);
        var tagObjects = new List<(string Id, byte[] Content)>();
        foreach ((string tag, byte[] content) in rawTags)
        {
            byte[] rewritten = RewriteTagObject(content, rewrites[PeelTagObject(content)]);
            string id = HashGitObject("tag", rewritten, sha256);
            tagObjects.Add((id, rewritten));
            rewrites[tag] = id;
        }

        await WriteGitObjectsAsync(repository, runner, "commit", commitObjects, cancellationToken)
            .ConfigureAwait(false);
        await WriteGitObjectsAsync(repository, runner, "tag", tagObjects, cancellationToken)
            .ConfigureAwait(false);

        string? NewValue(CombineRef reference)
            => plan.IsRemovedTag(reference) ? null : rewrites[reference.Value];

        CombineRef current = plan.TouchedRefs.Single(reference =>
            string.Equals(reference.Name, context.Head.RefName, StringComparison.Ordinal));
        var journal = new CombineHistoryJournal
        {
            BaseCommit = plan.BaseCommit,
            CheckedOutRef = current.Name,
            CheckedOutOld = current.Value,
            CheckedOutNew = NewValue(current)!,
            Rewrites = rewrites,
        };
        var transaction = new StringBuilder();
        foreach (CombineRef reference in plan.TouchedRefs.Where(static reference => !reference.IsRemote))
        {
            string backup = CombineBackupRefPrefix + reference.Name;
            journal.BackupRefs.Add(backup);
            transaction.Append(CultureInfo.InvariantCulture, $"update {backup} {reference.Value}\n");
            transaction.Append(NewValue(reference) is { } value
                ? $"update {reference.Name} {value} {reference.Value}\n"
                : $"delete {reference.Name} {reference.Value}\n");
        }

        if (context.HasOrigin)
        {
            foreach (CombineRef reference in plan.TouchedRefs
                         .Where(static reference => reference.IsRemote)
                         .OrderBy(static reference => reference.IsTag)
                         .ThenBy(static reference => reference.Name, StringComparer.Ordinal))
            {
                journal.Pushes.Add(new CombineHistoryPush
                {
                    RemoteRef = reference.RemoteRef!,
                    TrackingRef = reference.Name,
                    Old = reference.Value,
                    New = NewValue(reference),
                    IsBranch = !reference.IsTag,
                });
            }
        }

        // No local ref reaches a rewritten tip only origin has, so a pending ref keeps it from
        // being collected until its push succeeds.
        foreach (CombineHistoryPush push in journal.Pushes.Where(static push => push.New is not null))
        {
            transaction.Append(CultureInfo.InvariantCulture, $"update {CombinePendingRefPrefix}{push.TrackingRef} {push.New}\n");
        }

        // The journal is written first, so a crash after the refs moved still leaves it.
        await journal.SaveAsync(journalPath).ConfigureAwait(false);
        try
        {
            await runner.RunAsync(
                    repository,
                    ["update-ref", "--stdin"],
                    GitCommandOptions.Local with { StandardInput = transaction.ToString() },
                    CancellationToken.None)
                .ConfigureAwait(false);
        }
        catch
        {
            // A failure can come after the transaction committed, such as a timeout while a hook
            // runs. The journal goes only when the checked-out branch shows it did not.
            string? value = await TryResolveRefAsync(repository, runner, current.Name, CancellationToken.None)
                .ConfigureAwait(false);
            if (string.Equals(value, current.Value, StringComparison.Ordinal))
            {
                File.Delete(journalPath);
            }

            throw;
        }

        journal.LocalRefsUpdated = true;
        await journal.SaveAsync(journalPath).ConfigureAwait(false);

        // The checked-out branch keeps its tree, so the index still matches the new HEAD.
        try
        {
            await runner.RunAsync(
                    repository,
                    ["diff-index", "--cached", "--quiet", "HEAD", "--"],
                    GitCommandOptions.Local,
                    CancellationToken.None)
                .ConfigureAwait(false);
        }
        catch (GitOperationException ex) when (ex.ExitCode == 1)
        {
            throw new InvalidOperationException(
                "The index no longer matches the combined history. The old history is kept under "
                + CombineBackupRefPrefix + ".");
        }

        await TryQueueStatusChangedCoreAsync(CancellationToken.None).ConfigureAwait(false);
    }

    // Sends a combined history to origin one ref at a time, then drops the backups and shrinks the
    // local copy. A failure keeps the journal, so the next combine resumes here.
    private async Task<RemoteOpResult> PublishCombinedHistoryCoreAsync(
        IProgress<string>? progress,
        CancellationToken cancellationToken)
    {
        RepositoryInfo repository = GetRepository();
        IGitCliRunner runner = await GetInstalledRunnerCoreAsync(cancellationToken).ConfigureAwait(false);
        string journalPath = await ResolveGitPathAsync(repository, runner, CombineJournalGitPath, cancellationToken)
            .ConfigureAwait(false);
        CombineHistoryJournal? journal = await LoadAppliedJournalAsync(
                repository,
                runner,
                journalPath,
                cancellationToken)
            .ConfigureAwait(false);
        if (journal is null)
        {
            return new RemoteOpResult.Success();
        }

        if (journal.Pushes.Any(static push => !push.Done))
        {
            RemoteOpResult? failure = await PushCombinedRefsAsync(
                    repository,
                    runner,
                    journal,
                    journalPath,
                    progress,
                    cancellationToken)
                .ConfigureAwait(false);
            if (failure is not null)
            {
                await TryQueueStatusChangedCoreAsync(CancellationToken.None).ConfigureAwait(false);
                return failure;
            }
        }

        await CleanUpCombinedHistoryAsync(repository, runner, journal, journalPath).ConfigureAwait(false);
        await TryQueueStatusChangedCoreAsync(CancellationToken.None).ConfigureAwait(false);
        return new RemoteOpResult.Success();
    }

    // The journal of a combine whose refs moved. One whose refs never moved, because the process
    // stopped between writing it and moving them, changed nothing and is discarded.
    private static async Task<CombineHistoryJournal?> LoadAppliedJournalAsync(
        RepositoryInfo repository,
        IGitCliRunner runner,
        string journalPath,
        CancellationToken cancellationToken)
    {
        CombineHistoryJournal? journal = await CombineHistoryJournal.LoadAsync(journalPath, cancellationToken)
            .ConfigureAwait(false);
        if (journal is null || journal.LocalRefsUpdated)
        {
            return journal;
        }

        string? value = await TryResolveRefAsync(repository, runner, journal.CheckedOutRef, cancellationToken)
            .ConfigureAwait(false);
        if (!string.Equals(value, journal.CheckedOutNew, StringComparison.Ordinal))
        {
            File.Delete(journalPath);
            return null;
        }

        journal.LocalRefsUpdated = true;
        await journal.SaveAsync(journalPath).ConfigureAwait(false);
        return journal;
    }

    private async Task<RemoteOpResult?> PushCombinedRefsAsync(
        RepositoryInfo repository,
        IGitCliRunner runner,
        CombineHistoryJournal journal,
        string journalPath,
        IProgress<string>? progress,
        CancellationToken cancellationToken)
    {
        string? originUrl = await GetOriginUrlAsync(repository, runner, cancellationToken).ConfigureAwait(false);
        if (originUrl is null)
        {
            return new RemoteOpResult.Failed(Strings.VersionControl_CombineHistoryOriginMissing);
        }

        try
        {
            await FetchForCombineAsync(repository, runner, progress, cancellationToken).ConfigureAwait(false);
        }
        catch (GitOperationException ex)
        {
            CaptureRecoverableLock(ex);
            return MapRemoteFailure(ex);
        }

        // Someone may have pushed since the history was combined. Their commits are recreated on the
        // combined history, exactly as the combine would have done, and the lease follows them.
        foreach (CombineHistoryPush push in journal.Pushes.Where(static push => !push.Done))
        {
            string? current = await TryResolveRefAsync(repository, runner, push.TrackingRef, cancellationToken)
                .ConfigureAwait(false);
            if (string.Equals(current, push.New, StringComparison.Ordinal))
            {
                push.Done = true;
            }
            else if (current is null)
            {
                // Origin no longer has the ref, so it reaches nothing old there.
                push.Done = true;
            }
            else if (!string.Equals(current, push.Old, StringComparison.Ordinal))
            {
                if (!push.IsBranch)
                {
                    return new RemoteOpResult.Failed(string.Format(
                        CultureInfo.CurrentCulture,
                        Strings.VersionControl_CombineHistoryRemoteChangedFormat,
                        push.RemoteRef));
                }

                // Only commits added on top are carried over. A branch reset to something else is the
                // user's to look at, so the journal stays and the combine reports it.
                if (!await IsAncestorAsync(repository, runner, push.Old, current, cancellationToken).ConfigureAwait(false))
                {
                    return new RemoteOpResult.Failed(string.Format(
                        CultureInfo.CurrentCulture,
                        Strings.VersionControl_CombineHistoryRemoteChangedFormat,
                        push.RemoteRef));
                }

                push.New = await RewriteMovedBranchAsync(repository, runner, journal, current, cancellationToken)
                    .ConfigureAwait(false);
                push.Old = current;
                await runner.RunAsync(
                        repository,
                        ["update-ref", CombinePendingRefPrefix + push.TrackingRef, push.New],
                        GitCommandOptions.Local,
                        CancellationToken.None)
                    .ConfigureAwait(false);
            }
        }

        await journal.SaveAsync(journalPath).ConfigureAwait(false);

        IReadOnlyList<string> pushUrls = await GetOriginPushUrlsAsync(repository, runner, cancellationToken)
            .ConfigureAwait(false);
        bool isHosted = IsHostedOrigin(pushUrls, originUrl);
        foreach (CombineHistoryPush push in journal.Pushes.Where(static push => !push.Done))
        {
            progress?.Report(string.Format(
                CultureInfo.CurrentCulture,
                Strings.VersionControl_CombineHistorySendingFormat,
                push.RemoteRef));
            string[] arguments =
            [
                .. s_lfsUploadAgentOverrides,
                "push",
                "--progress",
                // Only the journaled ref goes, whatever push.followTags says.
                "--no-follow-tags",
                $"--force-with-lease={push.RemoteRef}:{push.Old}",
                "origin",
                push.New is null ? $":{push.RemoteRef}" : $"{push.New}:{push.RemoteRef}",
            ];
            try
            {
                await RunPushWithLfsRetryAsync(repository, runner, arguments, isHosted, progress, cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (GitOperationException ex)
            {
                CaptureRecoverableLock(ex);
                if (ex.Stderr.Contains("stale info", StringComparison.Ordinal))
                {
                    return new RemoteOpResult.Failed(string.Format(
                        CultureInfo.CurrentCulture,
                        Strings.VersionControl_CombineHistoryRemoteChangedFormat,
                        push.RemoteRef));
                }

                return MapRemoteFailure(ex);
            }

            string pending = CombinePendingRefPrefix + push.TrackingRef;
            await runner.RunAsync(
                    repository,
                    ["update-ref", "--stdin"],
                    GitCommandOptions.Local with
                    {
                        StandardInput = push.New is null
                            ? $"delete {push.TrackingRef}\n"
                            : $"update {push.TrackingRef} {push.New}\ndelete {pending}\n",
                    },
                    CancellationToken.None)
                .ConfigureAwait(false);
            push.Done = true;
            await journal.SaveAsync(journalPath).ConfigureAwait(false);
        }

        return null;
    }

    private async Task<string> RewriteMovedBranchAsync(
        RepositoryInfo repository,
        IGitCliRunner runner,
        CombineHistoryJournal journal,
        string tip,
        CancellationToken cancellationToken)
    {
        if (journal.Rewrites.TryGetValue(tip, out string? mapped))
        {
            return mapped;
        }

        IEnumerable<string> known = journal.Pushes.Select(static push => push.Old)
            .Concat(journal.Rewrites.Keys)
            .Distinct(StringComparer.Ordinal);
        Dictionary<string, CombineCommitNode> graph = await ReadCommitGraphAsync(
                repository,
                runner,
                [tip, .. known.Select(static commit => "^" + commit)],
                cancellationToken)
            .ConfigureAwait(false);
        string[] commits = graph.Keys.OrderBy(commit => graph[commit].Order).ToArray();
        IReadOnlyDictionary<string, byte[]> raw = await ReadRawObjectsAsync(repository, runner, commits, cancellationToken)
            .ConfigureAwait(false);
        bool sha256 = await IsSha256RepositoryAsync(repository, runner, cancellationToken).ConfigureAwait(false);
        var objects = new List<(string Id, byte[] Content)>();
        RewriteCommits(commits, graph, raw, journal.Rewrites, objects, sha256);
        await WriteGitObjectsAsync(repository, runner, "commit", objects, cancellationToken).ConfigureAwait(false);
        return journal.Rewrites[tip];
    }

    private async Task CleanUpCombinedHistoryAsync(
        RepositoryInfo repository,
        IGitCliRunner runner,
        CombineHistoryJournal journal,
        string journalPath)
    {
        GitCommandResult privateRefs = await runner.RunAsync(
                repository,
                ["for-each-ref", "--format=%(refname)", CombineBackupRefPrefix, CombineRemoteTagRefPrefix, CombinePendingRefPrefix],
                GitCommandOptions.Local,
                CancellationToken.None)
            .ConfigureAwait(false);
        string deletions = string.Concat(
            privateRefs.Stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Concat(journal.BackupRefs)
                .Distinct(StringComparer.Ordinal)
                .Select(static name => $"delete {name}\n"));
        if (deletions.Length > 0)
        {
            await runner.RunAsync(
                    repository,
                    ["update-ref", "--stdin"],
                    GitCommandOptions.Local with { StandardInput = deletions },
                    CancellationToken.None)
                .ConfigureAwait(false);
        }

        File.Delete(journalPath);

        // The reflogs still reach the old commits. The stash keeps its entries in its reflog, so it
        // is left alone.
        string[] names = [];
        try
        {
            GitCommandResult refs = await runner.RunAsync(
                    repository,
                    ["for-each-ref", "--format=%(refname)"],
                    GitCommandOptions.Local,
                    CancellationToken.None)
                .ConfigureAwait(false);
            names = refs.Stdout
                .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Where(static name => !string.Equals(name, "refs/stash", StringComparison.Ordinal))
                .Prepend("HEAD")
                .ToArray();
        }
        catch (GitOperationException ex)
        {
            LogWarningBestEffort(ex, "Failed to list the refs after combining the history.");
        }

        await ShrinkLocalCopyAsync(repository, runner, names, "combining the history").ConfigureAwait(false);
    }

    // Expires the given reflogs and prunes Git LFS objects no snapshot needs any more, so the local
    // copy shrinks after a rewrite. Best effort: a failure only leaves the copy larger.
    private async Task ShrinkLocalCopyAsync(
        RepositoryInfo repository,
        IGitCliRunner runner,
        IReadOnlyList<string> reflogs,
        string operation)
    {
        try
        {
            if (reflogs.Count > 0)
            {
                await runner.RunAsync(
                        repository,
                        ["reflog", "expire", "--expire=now", "--expire-unreachable=now", .. reflogs],
                        s_unbounded,
                        CancellationToken.None)
                    .ConfigureAwait(false);
            }
        }
        catch (GitOperationException ex)
        {
            LogWarningBestEffort(ex, $"Failed to expire the reflogs after {operation}.");
        }

        try
        {
            // A store set with lfs.storage can be shared with other repositories, whose media a
            // prune here would delete; only the repository's own store is pruned.
            if (await IsLfsInstalledForRepositoryAsync(repository, runner, CancellationToken.None)
                    .ConfigureAwait(false)
                && !await HasSharedLfsStorageAsync(repository, runner).ConfigureAwait(false))
            {
                await runner.RunAsync(
                        repository,
                        ["lfs", "prune"],
                        s_unbounded,
                        CancellationToken.None)
                    .ConfigureAwait(false);
            }
        }
        catch (GitOperationException ex)
        {
            LogWarningBestEffort(ex, $"Failed to prune Git LFS objects after {operation}.");
        }
    }

    // The checks a preview and a combine share, and the journal an earlier combine left.
    private async Task<(RepositoryInfo Repository, IGitCliRunner Runner, string JournalPath, CombineHistoryJournal? Journal)>
        BeginCombineAsync(string sha, bool mutates, CancellationToken cancellationToken)
    {
        GitRevisionValidator.ValidateCommitId(sha, nameof(sha));
        RepositoryInfo repository = GetRepository();
        EnsureCombineAllowed(repository);
        if (mutates)
        {
            EnsureWorktreeMutationAllowed();
        }

        await EnsureNotConflictedCoreAsync(cancellationToken).ConfigureAwait(false);
        IGitCliRunner runner = await GetInstalledRunnerCoreAsync(cancellationToken).ConfigureAwait(false);
        await EnsureNoExternalRepositoryOperationAsync(repository, runner, cancellationToken).ConfigureAwait(false);
        string journalPath = await ResolveGitPathAsync(repository, runner, CombineJournalGitPath, cancellationToken)
            .ConfigureAwait(false);
        CombineHistoryJournal? journal = await LoadAppliedJournalAsync(repository, runner, journalPath, cancellationToken)
            .ConfigureAwait(false);
        return (repository, runner, journalPath, journal);
    }

    private static void EnsureCombineAllowed(RepositoryInfo repository)
    {
        // An enclosing repository holds files that are not the project's, and its history is not
        // Beutl's to rewrite.
        if (repository.IsNestedInForeignRepo)
        {
            throw new InvalidOperationException(Strings.VersionControl_CombineHistoryEnclosingRepository);
        }
    }

    // Fetches every branch of origin into the remote-tracking refs and its tags into a private
    // namespace, so local tags origin does not have are neither pruned nor overwritten.
    private static Task FetchForCombineAsync(
        RepositoryInfo repository,
        IGitCliRunner runner,
        IProgress<string>? progress,
        CancellationToken cancellationToken)
    {
        string[] arguments =
        [
            "fetch",
            .. (progress is null ? Array.Empty<string>() : new[] { "--progress" }),
            "--no-tags",
            "--prune",
            "origin",
            $"+refs/heads/*:{OriginRefPrefix}*",
            $"+refs/tags/*:{CombineRemoteTagRefPrefix}*",
        ];
        return runner.RunAsync(repository, arguments, GitCommandOptions.Network, cancellationToken, progress);
    }

    private async Task<CombineContext> CreateCombineContextAsync(
        RepositoryInfo repository,
        IGitCliRunner runner,
        bool hasOrigin,
        string sha,
        CancellationToken cancellationToken)
    {
        GitCommandResult shallow = await runner.RunAsync(
                repository,
                ["rev-parse", "--is-shallow-repository"],
                GitCommandOptions.Local,
                cancellationToken)
            .ConfigureAwait(false);
        if (string.Equals(shallow.Stdout.Trim(), "true", StringComparison.Ordinal))
        {
            throw new InvalidOperationException("The history of a shallow clone cannot be combined.");
        }

        CheckedOutBranchTip head = await GetCheckedOutBranchTipCoreAsync(repository, runner, cancellationToken)
            .ConfigureAwait(false);
        IReadOnlyList<CombineRef> refs = await ReadCombineRefsAsync(repository, runner, hasOrigin, cancellationToken)
            .ConfigureAwait(false);
        Dictionary<string, CombineCommitNode> graph = await ReadCommitGraphAsync(
                repository,
                runner,
                refs.Select(static reference => reference.Commit).Distinct(StringComparer.Ordinal).ToArray(),
                cancellationToken)
