using System.Security.Cryptography;
using System.Text;
using Beutl.Language;
using Microsoft.Extensions.Logging;

namespace Beutl.Editor.VersionControl;

internal sealed partial class GitCliVersionControlService
{
    private sealed record LfsAttributeQueryResult(
        HashSet<string> CoveredPaths,
        bool IsComplete);

    private sealed record LfsPrefetchTarget(
        string Reference,
        IReadOnlyList<string> PathArguments);

    private async Task PrefetchBranchLfsObjectsCoreAsync(
        string name,
        CancellationToken cancellationToken)
    {
        ValidateSwitchBranchName(name);
        IReadOnlyList<BranchInfo> branches = await GetBranchesCoreAsync(cancellationToken)
            .ConfigureAwait(false);
        // A branch only origin has so far is checked out from its remote-tracking ref.
        string reference = !ContainsLocalBranch(branches, name) && ContainsOriginOnlyBranch(branches, name)
            ? $"{OriginRefPrefix}{name}"
            : name;
        await PrefetchLfsObjectsCoreAsync(
                reference,
                LfsPrefetchScope.RepositoryWide,
                cancellationToken)
            .ConfigureAwait(false);
    }

    private Task PrefetchCommitLfsObjectsCoreAsync(
        string sha,
        LfsPrefetchScope scope,
        CancellationToken cancellationToken,
        IProgress<string>? progress)
    {
        GitRevisionValidator.ValidateCommitId(sha, nameof(sha));
        return PrefetchLfsObjectsCoreAsync(sha, scope, cancellationToken, progress);
    }

    private async Task PrefetchLfsObjectsCoreAsync(
        string reference,
        LfsPrefetchScope scope,
        CancellationToken cancellationToken,
        IProgress<string>? progress = null)
    {
        RepositoryInfo repository = GetRepository();
        (GitAvailability availability, IGitCliRunner runner) = await GetInstalledRuntimeCoreAsync(
                cancellationToken)
            .ConfigureAwait(false);

        if (!availability.LfsInstalled)
        {
            if (await TargetContainsLfsPointerAsync(
                    repository,
                    runner,
                    reference,
                    scope,
                    cancellationToken)
                .ConfigureAwait(false))
            {
                throw new InvalidOperationException(
                    "The target revision contains Git LFS files, but Git LFS is not installed. Install Git LFS before switching or restoring this revision.");
            }

            return;
        }

        LfsPrefetchTarget target = await GetLfsPrefetchTargetAsync(
                repository,
                runner,
                reference,
                scope,
                cancellationToken)
            .ConfigureAwait(false);

        IReadOnlyList<RemoteInfo> remotes = await GetRemotesCoreAsync(cancellationToken)
            .ConfigureAwait(false);
        if (remotes.Count == 0)
        {
            if (await HasUncachedLfsObjectsAsync(
                    repository,
                    runner,
                    target.Reference,
                    target.PathArguments,
                    cancellationToken)
                    .ConfigureAwait(false))
            {
                throw new InvalidOperationException(
                    "The transition requires Git LFS objects that are missing or corrupt, and no remote is configured.");
            }

            return;
        }

        try
        {
            progress?.Report(Strings.VersionControl_FetchingLfs);
            await runner.RunAsync(
                repository,
                [
                    .. s_lfsPathFilterOverrides,
                    "-c",
                    "lfs.fetchrecentalways=false",
                    "lfs",
                    "fetch",
                    .. target.PathArguments,
                    remotes[0].Name,
                    target.Reference,
                ],
                NetworkOptions(progress) with { MaxStdoutBytes = MaxLfsFetchOutputBytes },
                cancellationToken).ConfigureAwait(false);
        }
        catch (GitOperationException ex)
        {
            // The objects may already be cached, so an unreachable endpoint must not turn an
            // otherwise working transition into an error. What it must not do is let the caller
            // close the project and leave the checkout's own smudge filter to download the missing
            // content uncancellably, so the failure is only absorbed when the target needs nothing
            // that is not already in the local object store.
            if (await HasUncachedLfsObjectsAsync(
                    repository,
                    runner,
                    target.Reference,
                    target.PathArguments,
                    cancellationToken)
                    .ConfigureAwait(false))
            {
                throw;
            }

            _logger.LogWarning(
                ex,
                "Could not prefetch Git LFS objects for '{Reference}', but every object it needs is already cached.",
                reference);
        }
    }

    internal static async Task<bool> TargetContainsLfsPointerAsync(
        RepositoryInfo repository,
        IGitCliRunner runner,
        string reference,
        LfsPrefetchScope scope,
        CancellationToken cancellationToken)
    {
        var grepArguments = new List<string>
        {
            "grep",
            "-l",
            "-z",
            "--full-name",
            "--no-textconv",
            "--no-ext-grep",
            "-F",
            "-e",
            "version https://git-lfs.github.com/spec/v1",
            "-e",
            "version http://git-media.io/v/2",
            "-e",
            "version https://hawser.github.com/spec/v1",
            reference,
        };
        if (scope == LfsPrefetchScope.ProjectPathspec && repository.Pathspec != ".")
        {
            grepArguments.Add("--");
            grepArguments.Add(repository.Pathspec);
        }
        else if (scope != LfsPrefetchScope.RepositoryWide
                 && scope != LfsPrefetchScope.ProjectPathspec)
        {
            throw new ArgumentOutOfRangeException(nameof(scope));
        }

        GitCommandResult candidates;
        try
        {
            // The search reads every blob of the target, media included.
            candidates = await runner.RunAsync(
                    repository,
                    grepArguments,
                    new GitCommandOptions(
                        GitCommandExecutionKind.LocalUnbounded,
                        MaxStdoutBytes: MaxLfsObjectListOutputBytes,
                        CaptureStdoutBytes: true),
                    cancellationToken)
                .ConfigureAwait(false);
        }
        catch (GitOperationException ex) when (ex.ExitCode == 1)
        {
            return false;
        }

        if (candidates.StdoutTruncated)
        {
            throw new InvalidOperationException(
                "The target revision contains too many possible Git LFS pointer files to inspect safely.");
        }

        string candidateOutput;
        try
        {
            candidateOutput = s_strictUtf8.GetString(candidates.StdoutBytes!);
        }
        catch (DecoderFallbackException ex)
        {
            throw new InvalidOperationException(
                "Git returned a non-UTF-8 Git LFS pointer candidate path.",
                ex);
        }

        IReadOnlyList<string> records = GitCliRunner.SplitNullSeparated(candidateOutput);
        if (records.Count > MaxLfsPointerCandidates)
        {
            throw new InvalidOperationException(
                "The target revision contains too many possible Git LFS pointer files to inspect safely.");
        }

        string expectedPrefix = reference + ":";
        foreach (string record in records)
        {
            if (!record.StartsWith(expectedPrefix, StringComparison.Ordinal)
                || record.Length == expectedPrefix.Length)
            {
                throw new InvalidOperationException(
                    "Git returned an invalid Git LFS pointer candidate path.");
            }

            string objectExpression = reference + ":" + record[expectedPrefix.Length..];
            GitCommandResult blob = await runner.RunAsync(
                    repository,
                    ["cat-file", "blob", objectExpression],
                    GitCommandOptions.Local with
                    {
                        MaxStdoutBytes = GitLfsFormat.MaxPointerBytes,
                        CaptureStdoutBytes = true,
                    },
                    cancellationToken)
                .ConfigureAwait(false);
            if (GitLfsFormat.IsLfsPointer(blob.StdoutBytes!))
            {
                return true;
            }
        }

        return false;
    }

    // Fails safe: anything that stops this from proving the objects are present - an unreadable
    // listing, an unknown storage layout, an unparsable line - counts as uncached, so the caller
    // aborts while it still can instead of closing the project first.
    private async Task<bool> HasUncachedLfsObjectsAsync(
        RepositoryInfo repository,
        IGitCliRunner runner,
        string reference,
        IReadOnlyList<string> lfsPathArguments,
        CancellationToken cancellationToken)
    {
        string storage;
        try
        {
            storage = await GetLfsObjectStorageAsync(repository, runner, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (GitOperationException ex)
        {
            LogWarningBestEffort(
                ex,
                "Could not locate the Git LFS object storage required by a transition target.");
            return true;
        }

        GitCommandResult listed;
        IReadOnlyList<string> requiredObjects;
        try
        {
            listed = await runner.RunAsync(
                repository,
                [
                    .. s_lfsPathFilterOverrides,
                    "lfs",
                    "ls-files",
                    "--long",
                    "--json",
                    .. lfsPathArguments,
                    reference,
                ],
                GitCommandOptions.Local with
                {
                    MaxStdoutBytes = MaxLfsObjectListOutputBytes,
                },
                cancellationToken).ConfigureAwait(false);

            if (listed.StdoutTruncated
                || !GitLfsFormat.TryParseCanonicalLfsObjectList(listed.Stdout, out requiredObjects))
            {
                return true;
            }
        }
        catch (GitOperationException jsonFailure)
        {
            // --json was added in Git LFS 3.2. Older clients can still prove their cache from the
            // legacy listing: only the OID prefix is a record boundary, so embedded filename
            // newlines are continuations rather than malformed records.
            try
            {
                listed = await runner.RunAsync(
                    repository,
                    [
                        .. s_lfsPathFilterOverrides,
                        "lfs",
                        "ls-files",
                        "--long",
                        .. lfsPathArguments,
                        reference,
                    ],
                    GitCommandOptions.Local with
                    {
                        MaxStdoutBytes = MaxLfsObjectListOutputBytes,
                    },
                    cancellationToken).ConfigureAwait(false);
            }
            catch (GitOperationException legacyFailure)
            {
                LogWarningBestEffort(
                    new AggregateException(jsonFailure, legacyFailure),
                    "Could not list the Git LFS objects required by a transition target.");
                return true;
            }

            if (listed.StdoutTruncated
                || !GitLfsFormat.TryParseCanonicalLfsObjectLines(listed.Stdout, out requiredObjects))
            {
                return true;
            }
        }

        var verifiedObjects = new HashSet<string>(StringComparer.Ordinal);
        foreach (string oid in requiredObjects)
        {
            if (verifiedObjects.Add(oid)
                && !await IsCachedLfsObjectValidAsync(
                        storage,
                        oid,
                        cancellationToken)
                    .ConfigureAwait(false))
            {
                return true;
            }
        }

        return false;
    }

    private static async Task<bool> IsCachedLfsObjectValidAsync(
        string storage,
        string oid,
        CancellationToken cancellationToken)
    {
        string path = Path.Combine(storage, oid[..2], oid[2..4], oid);
        try
        {
            await using var stream = new FileStream(
                path,
                new FileStreamOptions
                {
                    Mode = FileMode.Open,
                    Access = FileAccess.Read,
                    Share = FileShare.Read,
                    Options = FileOptions.Asynchronous | FileOptions.SequentialScan,
                });
            using SHA256 sha256 = SHA256.Create();
            byte[] actual = await sha256.ComputeHashAsync(stream, cancellationToken)
                .ConfigureAwait(false);
            byte[] expected = Convert.FromHexString(oid);
            return CryptographicOperations.FixedTimeEquals(actual, expected);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static async Task<LfsPrefetchTarget> GetLfsPrefetchTargetAsync(
        RepositoryInfo repository,
        IGitCliRunner runner,
