using System.Globalization;
using System.Text;

namespace Beutl.Editor.VersionControl;

internal sealed partial class GitCliVersionControlService
{
    // Bounds the memory one read can take; project documents stay far below it.
    internal int RevisionReadLimitBytes { get; set; } = 64 * 1024 * 1024;

    public Task<IReadOnlyDictionary<string, byte[]?>> ReadFilesAsync(
        ProjectRevision revision,
        IReadOnlyCollection<string> paths,
        CancellationToken cancellationToken)
    {
        ThrowIfDisposed();
        _ = ToGitRevision(revision, nameof(revision));
        string[] uniquePaths = ValidateRevisionPaths(paths);
        if (uniquePaths.Length == 0)
        {
            return Task.FromResult<IReadOnlyDictionary<string, byte[]?>>(
                new Dictionary<string, byte[]?>(StringComparer.Ordinal));
        }

        return RunSerializedAsync(
            () => ReadFilesCoreAsync(revision, uniquePaths, cancellationToken),
            cancellationToken);
    }

    public Task<IReadOnlyList<FileChange>> GetChangesAgainstWorkingTreeAsync(
        ProjectRevision revision,
        CancellationToken cancellationToken)
    {
        ThrowIfDisposed();
        _ = ToGitRevision(revision, nameof(revision));
        return RunSerializedAsync(
            () => GetChangesAgainstWorkingTreeCoreAsync(revision, cancellationToken),
            cancellationToken);
    }

    public Task<IReadOnlyList<FileChange>> GetChangesBetweenAsync(
        ProjectRevision from,
        ProjectRevision to,
        CancellationToken cancellationToken)
    {
        ThrowIfDisposed();
        _ = ToGitRevision(from, nameof(from));
        _ = ToGitRevision(to, nameof(to));
        return RunSerializedAsync(
            () => GetChangesBetweenCoreAsync(from, to, cancellationToken),
            cancellationToken);
    }

    public Task<string> GetDiffAgainstWorkingTreeAsync(
        ProjectRevision revision,
        string path,
        CancellationToken cancellationToken)
    {
        ThrowIfDisposed();
        _ = ToGitRevision(revision, nameof(revision));
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        return RunSerializedAsync(
            () => GetDiffAgainstWorkingTreeCoreAsync(revision, path, cancellationToken),
            cancellationToken);
    }

    private static string ToGitRevision(ProjectRevision revision, string paramName)
    {
        ArgumentNullException.ThrowIfNull(revision, paramName);
        switch (revision)
        {
            case ProjectRevision.Head:
                return "HEAD";
            case ProjectRevision.Commit commit:
                GitRevisionValidator.ValidateCommitId(commit.Sha, paramName);
                return commit.Sha;
            case ProjectRevision.ParentOf parentOf:
                GitRevisionValidator.ValidateCommitId(parentOf.Sha, paramName);
                return parentOf.Sha + "^1";
            default:
                throw new ArgumentOutOfRangeException(paramName);
        }
    }

    private static string[] ValidateRevisionPaths(IReadOnlyCollection<string> paths)
    {
        ArgumentNullException.ThrowIfNull(paths);
        var seen = new HashSet<string>(paths.Count, StringComparer.Ordinal);
        var uniquePaths = new List<string>(paths.Count);
        foreach (string path in paths)
        {
            ArgumentException.ThrowIfNullOrEmpty(path, nameof(paths));
            // cat-file reads one object name per line, as a C string. A line break or a NUL would make
            // it read a different path than the one the result is keyed by.
            if (path.AsSpan().IndexOfAny('\n', '\r', '\0') >= 0)
            {
                throw new ArgumentException(
                    "A path must not contain a line break or a NUL character.",
                    nameof(paths));
            }

            if (seen.Add(path))
            {
                uniquePaths.Add(path);
            }
        }

        return [.. uniquePaths];
    }

    private async Task<IReadOnlyDictionary<string, byte[]?>> ReadFilesCoreAsync(
        ProjectRevision revision,
        IReadOnlyList<string> paths,
        CancellationToken cancellationToken)
    {
        RepositoryInfo repository = GetRepository();
        IGitCliRunner runner = await GetInstalledRunnerCoreAsync(cancellationToken).ConfigureAwait(false);
        // Resolved once, so every path comes from one commit even if HEAD moves during the read, and an
        // unknown commit fails instead of reading as a commit that lacks every path.
        string? commitId = await ResolveCommitIdCoreAsync(repository, runner, revision, cancellationToken)
            .ConfigureAwait(false);
        if (commitId is null)
        {
            var missing = new Dictionary<string, byte[]?>(paths.Count, StringComparer.Ordinal);
            foreach (string path in paths)
            {
                missing.Add(path, null);
            }

            return missing;
        }

        int limit = RevisionReadLimitBytes;
        var input = new StringBuilder();
        foreach (string path in paths)
        {
            input.Append(commitId).Append(':').Append(path).Append('\n');
        }

        GitCommandResult result = await runner.RunAsync(
            repository,
            ["cat-file", "--batch"],
            GitCommandOptions.Local with
            {
                StandardInput = input.ToString(),
                CaptureStdoutBytes = true,
                MaxStdoutBytes = limit,
            },
            cancellationToken).ConfigureAwait(false);
        if (result.StdoutTruncated)
        {
            throw new RevisionReadLimitExceededException(limit);
        }

        return ParseBatchOutput(paths, result.StdoutBytes!);
    }

    // Each reply is "<oid> <type> <size>\n<content>\n", or "<name> missing\n" when the revision lacks
    // the path. A missing reply echoes the path, which can contain spaces, so it is recognized by its
    // suffix before a header is split.
    private static Dictionary<string, byte[]?> ParseBatchOutput(
        IReadOnlyList<string> paths,
        byte[] output)
    {
        var files = new Dictionary<string, byte[]?>(paths.Count, StringComparer.Ordinal);
        int position = 0;
        foreach (string path in paths)
        {
            int headerLength = output.AsSpan(position).IndexOf((byte)'\n');
            if (headerLength < 0)
            {
                throw CreateUnexpectedBatchOutputException();
            }

            ReadOnlySpan<byte> header = output.AsSpan(position, headerLength);
            position += headerLength + 1;
            if (header.EndsWith(" missing"u8) || header.EndsWith(" ambiguous"u8))
            {
                files.Add(path, null);
                continue;
            }

            if (!TryParseBatchHeader(header, out bool isBlob, out long size)
                || size > output.Length - position - 1
                || output[position + (int)size] != (byte)'\n')
            {
                throw CreateUnexpectedBatchOutputException();
            }

            files.Add(path, isBlob ? output.AsSpan(position, (int)size).ToArray() : null);
            position += (int)size + 1;
        }

        // Leftover bytes mean the replies no longer line up with the paths they answer.
        if (position != output.Length)
        {
            throw CreateUnexpectedBatchOutputException();
        }

        return files;
    }

    private static bool TryParseBatchHeader(ReadOnlySpan<byte> header, out bool isBlob, out long size)
    {
        isBlob = false;
        size = 0;
        int typeStart = header.IndexOf((byte)' ') + 1;
        int sizeStart = header.LastIndexOf((byte)' ') + 1;
        if (typeStart <= 1
            || sizeStart <= typeStart
            || !long.TryParse(header[sizeStart..], NumberStyles.None, CultureInfo.InvariantCulture, out size))
        {
            return false;
        }

        ReadOnlySpan<byte> type = header[typeStart..(sizeStart - 1)];
        isBlob = type.SequenceEqual("blob"u8);
        return isBlob
               || type.SequenceEqual("tree"u8)
               || type.SequenceEqual("commit"u8)
               || type.SequenceEqual("tag"u8);
    }

    private static GitOperationException CreateUnexpectedBatchOutputException()
        => new(-1, "Unexpected cat-file output.");

    private async Task<IReadOnlyList<FileChange>> GetChangesAgainstWorkingTreeCoreAsync(
        ProjectRevision revision,
        CancellationToken cancellationToken)
    {
        RepositoryInfo repository = GetRepository();
        IGitCliRunner runner = await GetInstalledRunnerCoreAsync(cancellationToken).ConfigureAwait(false);
        string treeish = await ResolveDiffTreeishCoreAsync(repository, runner, revision, cancellationToken)
            .ConfigureAwait(false);
        // Comparing with the working tree hashes each file whose stat data changed through its clean
        // filter, Git LFS included, so like status its time grows with the media.
        GitCommandResult diff = await runner.RunAsync(
            repository,
