using Beutl.Language;

namespace Beutl.Editor.VersionControl;

internal sealed partial class GitCliVersionControlService
{
    private async Task<bool> RevisionContainsProjectFileCoreAsync(
        string sha,
        string projectFile,
        CancellationToken cancellationToken)
    {
        RepositoryInfo repository = GetRepository();
        IGitCliRunner runner = await GetInstalledRunnerCoreAsync(cancellationToken)
            .ConfigureAwait(false);
        // Relative to the repository root, which a nested project's path in a commit starts at.
        string relativeProjectFile = GetRepositoryRelativeProjectFilePath(repository, projectFile);
        try
        {
            await runner.RunAsync(
                repository,
                ["cat-file", "-e", $"{sha}:{relativeProjectFile}"],
                GitCommandOptions.Local,
                cancellationToken).ConfigureAwait(false);
            return true;
        }
        catch (GitOperationException ex) when (ex.ExitCode == 128)
        {
            return false;
        }
    }

    internal static WorkspaceStatus ParseStatus(string output)
    {
        string? branch = null;
        string? headCommit = null;
        bool isDetachedHead = false;
        int ahead = 0;
        int behind = 0;
        bool hasConflicts = false;
        var changes = new List<FileChange>();
        IReadOnlyList<string> records = GitCliRunner.SplitNullSeparated(output);

        for (int index = 0; index < records.Count; index++)
        {
            string record = records[index];
            if (record.StartsWith("# branch.oid ", StringComparison.Ordinal))
            {
                string oid = record["# branch.oid ".Length..];
                headCommit = oid == "(initial)" ? null : oid;
            }
            else if (record.StartsWith("# branch.head ", StringComparison.Ordinal))
            {
                string head = record["# branch.head ".Length..];
                isDetachedHead = head == "(detached)";
                branch = isDetachedHead ? null : head;
            }
            else if (record.StartsWith("# branch.ab ", StringComparison.Ordinal))
            {
                string[] values = record["# branch.ab ".Length..].Split(' ', StringSplitOptions.RemoveEmptyEntries);
                foreach (string value in values)
                {
                    if (value.Length < 2)
                    {
                        continue;
                    }

                    if (value[0] == '+'
                        && int.TryParse(value.AsSpan(1), out int parsedAhead))
                    {
                        ahead = parsedAhead;
                    }
                    else if (value[0] == '-'
                             && int.TryParse(value.AsSpan(1), out int parsedBehind))
                    {
                        behind = parsedBehind;
                    }
                }
            }
            else if (record.StartsWith("1 ", StringComparison.Ordinal))
            {
                string statusCode = GetField(record, 1);
                string path = GetTailAfterSpaces(record, 8);
                changes.Add(new FileChange(path, MapStatus(statusCode)));
            }
            else if (record.StartsWith("2 ", StringComparison.Ordinal))
            {
                string renameOrCopy = GetField(record, 8);
                string path = GetTailAfterSpaces(record, 9);
                string? oldPath = ++index < records.Count ? records[index] : null;
                changes.Add(renameOrCopy.StartsWith('C')
                    ? new FileChange(path, FileChangeStatus.Added)
                    : new FileChange(path, FileChangeStatus.Renamed, oldPath));
            }
            else if (record.StartsWith("u ", StringComparison.Ordinal))
            {
                string path = GetTailAfterSpaces(record, 10);
                changes.Add(new FileChange(path, FileChangeStatus.Modified));
                hasConflicts = true;
            }
            else if (record.StartsWith("? ", StringComparison.Ordinal))
            {
                changes.Add(new FileChange(record[2..], FileChangeStatus.Added));
            }
        }

        return new WorkspaceStatus(branch, ahead, behind, changes, hasConflicts, isDetachedHead)
        {
            HeadCommit = headCommit,
        };
    }

    internal static IReadOnlyList<CommitInfo> ParseHistory(string output)
    {
        string[] fields = output.Split('\0');
        var commits = new List<CommitInfo>(fields.Length / 6);
        int index = 0;
        while (index + 5 < fields.Length)
        {
            if (!DateTimeOffset.TryParse(
                    fields[index + 3],
                    System.Globalization.CultureInfo.InvariantCulture,
                    System.Globalization.DateTimeStyles.RoundtripKind,
                    out DateTimeOffset authorDate))
            {
                break;
            }

            commits.Add(new CommitInfo(
                fields[index],
                fields[index + 1],
                fields[index + 4],
                fields[index + 2],
                authorDate,
                ParseSnapshotKind(fields[index + 5])));
            index += 6;
            while (index < fields.Length && fields[index].Length == 0)
            {
                index++;
            }
        }

        return commits;
    }

    internal static IReadOnlyList<FileChange> ParseCommitFiles(string output)
    {
        IReadOnlyList<string> fields = GitCliRunner.SplitNullSeparated(output);
        var changes = new List<FileChange>();
        for (int index = 0; index < fields.Count;)
        {
            string status = fields[index++].Trim();
            if (status.Length == 0 || index >= fields.Count)
            {
                break;
            }

            char statusCode = status[0];
            if (statusCode is 'R' or 'C')
            {
                if (index + 1 >= fields.Count)
                {
                    break;
                }

                string oldPath = fields[index++];
                string path = fields[index++];
                changes.Add(statusCode == 'C'
                    ? new FileChange(path, FileChangeStatus.Added)
                    : new FileChange(path, FileChangeStatus.Renamed, oldPath));
            }
            else
            {
                string path = fields[index++];
                changes.Add(new FileChange(path, MapNameStatus(statusCode)));
            }
        }

        return changes;
    }

    private static string GetField(string record, int fieldIndex)
    {
        string[] fields = record.Split(' ', fieldIndex + 2, StringSplitOptions.None);
        return fields.Length > fieldIndex ? fields[fieldIndex] : string.Empty;
    }

    private static string GetTailAfterSpaces(string record, int spaces)
    {
        int position = -1;
        for (int index = 0; index < spaces; index++)
        {
            position = record.IndexOf(' ', position + 1);
            if (position < 0)
            {
                return string.Empty;
            }
        }

        return record[(position + 1)..];
    }

    private static FileChangeStatus MapStatus(string statusCode)
    {
        if (statusCode.Contains('D'))
        {
            return FileChangeStatus.Deleted;
        }

        if (statusCode.Contains('A'))
        {
            return FileChangeStatus.Added;
        }

        return FileChangeStatus.Modified;
    }

    private async Task<WorkspaceStatus> GetStatusCoreAsync(CancellationToken cancellationToken)
    {
        RepositoryInfo repository = GetRepository();
        IGitCliRunner runner = await GetInstalledRunnerCoreAsync(cancellationToken).ConfigureAwait(false);
        WorkspaceStatus status = await GetStatusCoreAsync(
                repository,
                runner,
                cancellationToken,
                extraPathspecs: null)
            .ConfigureAwait(false);
        if (status.Branch is null
            || (await GetRemotesCoreAsync(cancellationToken).ConfigureAwait(false)).Count == 0)
        {
            return status;
        }

        // Counts stay against origin even when the branch tracks a different remote, but the origin
        // branch is whichever one this branch actually tracks: synthesizing it from the local name
        // answers for an unrelated branch whenever the two names differ.
        string? upstream = await TryGetUpstreamRefAsync(repository, runner, cancellationToken)
            .ConfigureAwait(false);
        if (upstream is not null && upstream.StartsWith(OriginRefPrefix, StringComparison.Ordinal))
        {
            // Porcelain status already counted against this upstream. Avoid starting two more
            // processes and walking the same history again on every background refresh.
            return status;
        }

        string originBranchRef = $"{OriginRefPrefix}{status.Branch}";
        if (!await RefExistsAsync(repository, runner, originBranchRef, cancellationToken)
                .ConfigureAwait(false))
        {
            return status with { Ahead = 0, Behind = 0 };
        }

        GitCommandResult counts = await runner.RunAsync(
            repository,
            ["rev-list", "--left-right", "--count", $"HEAD...{originBranchRef}"],
            GitCommandOptions.Local,
            cancellationToken).ConfigureAwait(false);
        (int ahead, int behind) = ParseAheadBehindCounts(counts.Stdout);
        return status with { Ahead = ahead, Behind = behind };
    }

    private static async Task<string?> TryGetUpstreamRefAsync(
        RepositoryInfo repository,
        IGitCliRunner runner,
        CancellationToken cancellationToken)
    {
        try
        {
            GitCommandResult result = await runner.RunAsync(
                repository,
                ["rev-parse", "--symbolic-full-name", "@{upstream}"],
                GitCommandOptions.Local,
                cancellationToken).ConfigureAwait(false);
            string upstream = result.Stdout.Trim();
            return upstream.Length == 0 ? null : upstream;
        }
        catch (GitOperationException)
        {
            // No upstream configured, which git reports as a failure rather than empty output.
            return null;
        }
    }

    internal Task<bool> HasConfiguredUpstreamAsync(CancellationToken cancellationToken)
    {
        ThrowIfDisposed();
        return RunSerializedAsync(
            async () =>
            {
                RepositoryInfo repository = GetRepository();
                IGitCliRunner runner = await GetInstalledRunnerCoreAsync(cancellationToken)
                    .ConfigureAwait(false);
                if (await TryGetUpstreamRefAsync(repository, runner, cancellationToken)
                        .ConfigureAwait(false) is not null)
                {
                    return true;
                }

                // A first push that stopped after setting the branch configuration but before Git recorded the
                // remote-tracking ref still leaves a configured upstream. Read that configuration directly.
                string branchRef;
                try
                {
                    branchRef = (await runner.RunAsync(
                        repository,
                        ["symbolic-ref", "--quiet", "HEAD"],
                        GitCommandOptions.Local,
                        cancellationToken).ConfigureAwait(false)).Stdout.Trim();
                }
                catch (GitOperationException)
                {
                    // A detached HEAD has no branch whose upstream could be configured.
                    return false;
                }

                if (branchRef.Length == 0)
                {
                    return false;
                }

                BranchUpstreamConfiguration? upstream = await TryGetBranchUpstreamConfigurationAsync(
                        repository,
                        runner,
                        branchRef,
                        cancellationToken)
                    .ConfigureAwait(false);
                return upstream is not null;
            },
            cancellationToken);
    }

    private static async Task<IReadOnlyList<string>> GetOriginPushUrlsAsync(
        RepositoryInfo repository, IGitCliRunner runner, CancellationToken cancellationToken)
    {
        try
        {
            GitCommandResult result = await runner.RunAsync(
                repository,
                ["remote", "get-url", "--push", "--all", "origin"],
                GitCommandOptions.Local,
                cancellationToken).ConfigureAwait(false);
            string[] urls = result.Stdout
                .Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries)
                .Select(static line => line.Trim())
                .Where(static line => line.Length > 0)
                .ToArray();
            if (urls.Length == 1 && urls[0] == "origin")
            {
                bool explicitConfig = await HasConfigKeyAsync("remote.origin.pushurl").ConfigureAwait(false)
                    || await HasConfigKeyAsync("remote.origin.url").ConfigureAwait(false);
                if (!explicitConfig)
                    return [];
            }

            return urls;
        }
        catch (GitOperationException)
        {
            return [];
        }

        async Task<bool> HasConfigKeyAsync(string key)
        {
            try
            {
                GitCommandResult check = await runner.RunAsync(
                    repository,
                    ["config", "--get-all", key],
                    GitCommandOptions.Local,
                    cancellationToken).ConfigureAwait(false);
                return !string.IsNullOrWhiteSpace(check.Stdout);
            }
            catch (GitOperationException)
            {
                return false;
            }
        }
    }

    // Verified rather than matched: for-each-ref treats its operand as a pattern, so asking for
    // refs/remotes/origin/foo also succeeds when only refs/remotes/origin/foo/bar exists.
    internal static async Task<bool> RefExistsAsync(
        RepositoryInfo repository,
        IGitCliRunner runner,
