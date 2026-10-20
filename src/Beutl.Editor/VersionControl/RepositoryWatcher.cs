namespace Beutl.Editor.VersionControl;

internal sealed class RepositoryChangedEventArgs(RepositoryChangeKind kind) : EventArgs
{
    public RepositoryChangeKind Kind { get; } = kind;
}

internal sealed class RepositoryWatcher : IDisposable
{
    private static readonly string[] AncestorRuleFileNames = [".gitignore", ".gitattributes"];

    // The metadata subdirectories that get their own watcher, in the order they are attached and refreshed.
    private static readonly (string Name, bool IncludeSubdirectories)[] s_metadataSubdirectories =
    [
        ("refs", true),
        ("info", false),
        ("reftable", true),
    ];

    internal static readonly TimeSpan DebounceInterval = TimeSpan.FromMilliseconds(500);
    internal static readonly TimeSpan MaximumDebounceDelay = TimeSpan.FromSeconds(2);

    private readonly object _sync = new();
    private readonly string _repoRoot;
    private readonly string _projectRoot;
    private readonly ITimer _debounceTimer;
    private readonly TimeProvider _timeProvider;
    private readonly Func<string, FileSystemWatcher> _watcherFactory;
    private readonly Action<FileSystemWatcher> _watcherEnabler;
    private readonly Func<string, string[]> _listDirectory;
    private readonly Action<string>? _onProbe;
    private readonly Dictionary<string, string[]> _ancestorEntries = new(StringComparer.Ordinal);
    private readonly string? _canonicalProjectRoot;
    private readonly List<FileSystemWatcher> _watchers = [];
    private long? _debounceWindowStartedTimestamp;
    private RepositoryChangeKind _pendingKind;
    private bool _disposed;

    internal RepositoryWatcher(RepositoryInfo repository, TimeProvider? timeProvider = null)
        : this(repository, timeProvider ?? TimeProvider.System, startWatching: true)
    {
    }

    internal RepositoryWatcher(
        RepositoryInfo repository,
        TimeProvider timeProvider,
        bool startWatching,
        Func<string, FileSystemWatcher>? watcherFactory = null,
        Action<FileSystemWatcher>? watcherEnabler = null,
        Func<string, string[]>? listDirectory = null,
        Action<string>? onProbe = null)
    {
        ArgumentNullException.ThrowIfNull(repository);
        ArgumentNullException.ThrowIfNull(timeProvider);
        _repoRoot = repository.RepoRoot;
        _projectRoot = repository.ProjectRoot;
        _timeProvider = timeProvider;
        _watcherFactory = watcherFactory ?? (static path => new FileSystemWatcher(path));
        _watcherEnabler = watcherEnabler ?? (static watcher => watcher.EnableRaisingEvents = true);
        _listDirectory = listDirectory ?? Directory.GetFileSystemEntries;
        _onProbe = onProbe;
        _canonicalProjectRoot = ResolveProjectRoot();
        _debounceTimer = timeProvider.CreateTimer(
            static state => ((RepositoryWatcher)state!).QueueChanged(),
            this,
            Timeout.InfiniteTimeSpan,
            Timeout.InfiniteTimeSpan);

        if (startWatching)
        {
            try
            {
                Start();
            }
            catch
            {
                Dispose();
                throw;
            }
        }
    }

    public event EventHandler? Changed;

    internal static bool ShouldExcludePath(string projectRoot, string path)
    {
        FilePathComparison.ResolutionContext context = FilePathComparison.CreateResolutionContext();
        string? canonicalRoot = TryResolveCanonicalRoot(context, projectRoot);
        return canonicalRoot is null
            || ShouldExcludeFromCanonicalRoot(canonicalRoot, context, path, projectRoot);
    }

    private static bool ShouldExcludeFromCanonicalRoot(
        string canonicalRoot,
        FilePathComparison.ResolutionContext context,
        string path,
        string? suppliedRoot = null)
    {
        if (!TryGetCanonicalRelativePath(canonicalRoot, context, path, suppliedRoot, out string? relativePath))
        {
            return true;
        }

        return IsExcludedRelativePath(relativePath, canonicalRoot, context);
    }

    private static bool IsExcludedRelativePath(
        string relativePath,
        string canonicalRoot,
        FilePathComparison.ResolutionContext context)
    {
        if (ProjectPathRules.IsTemporaryFile(relativePath))
        {
            return true;
        }

        string parent = canonicalRoot;
        foreach (string segment in relativePath.Split(
                     [Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar],
                     StringSplitOptions.RemoveEmptyEntries))
        {
            if (AreSameChildPath(context, parent, segment, ".git")
                || AreSameChildPath(context, parent, segment, EditorConstants.BeutlFolder))
            {
                return true;
            }

            parent = Path.Combine(parent, segment);
        }

        return false;
    }

    internal static bool ShouldIncludeGitMetadataPath(string metadataRoot, string path)
    {
        if (!TryGetCanonicalRelativePath(metadataRoot, path, out string? relativePath))
        {
            return false;
        }

        relativePath = NormalizeDirectorySeparators(relativePath);

        string fileName = Path.GetFileName(relativePath);
        if (fileName.EndsWith(".lock", StringComparison.OrdinalIgnoreCase)
            || fileName.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        return relativePath is "index"
                   or "HEAD"
                   or "packed-refs"
                   or "config"
                   or "config.worktree"
                   or "info/exclude"
                   // Repository-local attributes outrank every .gitattributes file, so a change to
                   // text, eol or filter here can make project paths modified on its own.
                   or "info/attributes"
                   or "reftable"
                   or "refs"
               || relativePath.StartsWith("reftable/", StringComparison.Ordinal)
               || relativePath.StartsWith("refs/", StringComparison.Ordinal);
    }

    private static string NormalizeDirectorySeparators(string path)
        => OperatingSystem.IsWindows() ? path.Replace('\\', '/') : path;

    private static bool AreSameChildPath(
        FilePathComparison.ResolutionContext context,
        string parent,
        string leftName,
        string rightName)
    {
        return FilePathComparison.TryAreSameChildPath(
                   context,
                   parent,
                   leftName,
                   rightName,
                   out bool areSame)
               && areSame;
    }

    private static bool IsPathResolutionFailure(Exception ex)
        => ex is IOException
            or UnauthorizedAccessException
            or NotSupportedException
            or ArgumentException;

    private static string? TryResolveCanonicalRoot(
        FilePathComparison.ResolutionContext context,
        string root)
    {
        try
        {
            return Path.TrimEndingDirectorySeparator(context.ResolveCanonicalPath(root));
        }
        catch (Exception ex) when (IsPathResolutionFailure(ex))
        {
            return null;
        }
    }

    // List each ancestor once while resolving the root, then answer later events from that snapshot.
    // Only ancestors are cached: a directory inside the project can be renamed, so its listing has
    // to stay fresh or a stale case/normalization variant would keep excluding the new spelling.
    private string? ResolveProjectRoot()
    {
        try
        {
            var startupContext = new FilePathComparison.ResolutionContext(path =>
            {
                string[] entries = _listDirectory(path);
                _ancestorEntries[Path.TrimEndingDirectorySeparator(path)] = entries;
                return entries;
            }, useNativeEntryNames: true);
            string canonicalRoot = Path.TrimEndingDirectorySeparator(
                startupContext.ResolveCanonicalPath(_projectRoot));
            _ancestorEntries.Remove(canonicalRoot);
            return canonicalRoot;
        }
        catch (Exception ex) when (IsPathResolutionFailure(ex))
        {
            return null;
        }
    }

    // macOS queries one entry at a time instead of listing the folder; the other platforms read
    // verified ancestors from the startup snapshot and list only directories inside the project.
    private FilePathComparison.ResolutionContext CreateEventContext()
        => new(path => _ancestorEntries.TryGetValue(
                Path.TrimEndingDirectorySeparator(path),
                out string[]? entries)
                ? entries
                : _listDirectory(path),
            useNativeEntryNames: true,
            onProbe: _onProbe);

    // Starts resolution at the already canonical root, so a file event pays neither ancestor
    // listings nor ancestor probes. Other spellings fall back to a full resolution.
    private static bool TryGetCanonicalRelativePath(
        string canonicalRoot,
        FilePathComparison.ResolutionContext context,
        string path,
        string? suppliedRoot,
        out string relativePath)
    {
        try
        {
            if (!context.TryResolveBelowCanonicalRoot(
                    canonicalRoot, RebaseBelowRoot(canonicalRoot, suppliedRoot, path), out string identity))
            {
                relativePath = string.Empty;
                return false;
            }

            if (string.Equals(canonicalRoot, identity, StringComparison.Ordinal))
            {
                relativePath = ".";
                return true;
            }

            string prefix = canonicalRoot.EndsWith(Path.DirectorySeparatorChar)
                || canonicalRoot.EndsWith(Path.AltDirectorySeparatorChar)
                    ? canonicalRoot
                    : canonicalRoot + Path.DirectorySeparatorChar;
            if (!identity.StartsWith(prefix, StringComparison.Ordinal))
            {
                relativePath = string.Empty;
                return false;
            }

            relativePath = identity[prefix.Length..];
            return true;
        }
        catch (Exception ex) when (IsPathResolutionFailure(ex))
        {
            relativePath = string.Empty;
            return false;
        }
    }

    // FileSystemWatcher reports paths with the supplied root's spelling, which can differ from the
    // canonical one (for example /var -> /private/var). Rebase that known prefix so resolution can
    // start at the canonical root. Aliases and other spellings keep the original path and take the
    // full resolution instead.
    private static string RebaseBelowRoot(string canonicalRoot, string? suppliedRoot, string path)
    {
        if (suppliedRoot is null) return path;
        string prefix = Path.TrimEndingDirectorySeparator(suppliedRoot)
                        + Path.DirectorySeparatorChar;
        return path.StartsWith(prefix, StringComparison.Ordinal)
            ? canonicalRoot + Path.DirectorySeparatorChar + path[prefix.Length..]
            : path;
    }

    private static bool TryGetCanonicalRelativePath(
        string root,
        string path,
        out string relativePath)
    {
        try
        {
            string canonicalRoot = Path.TrimEndingDirectorySeparator(
                FilePathComparison.ResolveCanonicalPath(root));
            string canonicalPath = Path.TrimEndingDirectorySeparator(
                FilePathComparison.ResolveCanonicalPath(path));
            if (!FilePathComparison.IsSameOrDescendant(canonicalRoot, canonicalPath))
            {
                relativePath = string.Empty;
                return false;
            }

            if (string.Equals(canonicalRoot, canonicalPath, StringComparison.Ordinal))
            {
                relativePath = ".";
                return true;
            }

            string prefix = canonicalRoot.EndsWith(Path.DirectorySeparatorChar)
                || canonicalRoot.EndsWith(Path.AltDirectorySeparatorChar)
                    ? canonicalRoot
                    : canonicalRoot + Path.DirectorySeparatorChar;
            if (!canonicalPath.StartsWith(prefix, StringComparison.Ordinal))
            {
                relativePath = string.Empty;
                return false;
            }

            relativePath = canonicalPath[prefix.Length..];
            return true;
        }
        catch (Exception ex) when (IsPathResolutionFailure(ex))
        {
            relativePath = string.Empty;
            return false;
        }
    }

    internal static (string GitDirectory, string CommonDirectory)? ResolveGitMetadataDirectories(
        string repoRoot)
    {
        string normalizedRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(repoRoot));
        string? gitDirectory = TryReadGitDirectory(normalizedRoot);
        if (gitDirectory is null)
        {
            return null;
        }

        gitDirectory = Path.TrimEndingDirectorySeparator(Path.GetFullPath(gitDirectory));
        if (!Directory.Exists(gitDirectory))
        {
            return null;
        }

        string? commonDirectory = TryReadCommonDirectory(gitDirectory);
        if (commonDirectory is null)
        {
            return null;
        }

        commonDirectory = Path.TrimEndingDirectorySeparator(Path.GetFullPath(commonDirectory));
        return Directory.Exists(commonDirectory)
            ? (gitDirectory, commonDirectory)
            : null;
    }

    // The .git directory, or the directory a .git file points at; null when there is neither or the file is unusable.
    private static string? TryReadGitDirectory(string normalizedRoot)
    {
        string dotGitPath = Path.Combine(normalizedRoot, ".git");
        if (Directory.Exists(dotGitPath))
        {
            return dotGitPath;
        }

        if (!File.Exists(dotGitPath))
        {
            return null;
        }

        string pointer;
        try
        {
            pointer = File.ReadLines(dotGitPath).FirstOrDefault()?.Trim() ?? string.Empty;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }

        const string Prefix = "gitdir:";
        if (!pointer.StartsWith(Prefix, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        string gitDirectoryValue = pointer[Prefix.Length..].Trim();
        if (string.IsNullOrEmpty(gitDirectoryValue))
        {
            return null;
        }

        return Path.IsPathFullyQualified(gitDirectoryValue)
            ? gitDirectoryValue
            : Path.Combine(normalizedRoot, gitDirectoryValue);
    }

    // The directory a commondir file names, or the git directory itself; null when commondir cannot be read.
    private static string? TryReadCommonDirectory(string gitDirectory)
    {
        string commonDirectory = gitDirectory;
        string commonDirectoryFile = Path.Combine(gitDirectory, "commondir");
        if (File.Exists(commonDirectoryFile))
        {
            try
            {
                string commonDirectoryValue = File.ReadLines(commonDirectoryFile)
                    .FirstOrDefault()?.Trim() ?? string.Empty;
                if (!string.IsNullOrEmpty(commonDirectoryValue))
                {
                    commonDirectory = Path.IsPathFullyQualified(commonDirectoryValue)
                        ? commonDirectoryValue
                        : Path.Combine(gitDirectory, commonDirectoryValue);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return null;
            }
