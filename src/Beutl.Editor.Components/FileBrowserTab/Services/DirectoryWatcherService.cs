using System.Collections.Concurrent;
using Avalonia.Threading;
using Beutl.Editor.Services;
using Beutl.Logging;
using Microsoft.Extensions.Logging;

namespace Beutl.Editor.Components.FileBrowserTab.Services;

// ディレクトリ変更を監視し、デバウンス付きで変更通知を発行する。
internal sealed partial class DirectoryWatcherService : IDisposable
{
    private static readonly TimeSpan s_debounceInterval = TimeSpan.FromMilliseconds(300);
    private readonly ILogger _logger = Log.CreateLogger<DirectoryWatcherService>();
    private readonly object _stateSync = new();
    // Only background work takes this lock; starting and disposing the same watcher must not overlap.
    private readonly object _watchSetupSync = new();
    private readonly TimeSpan _debounceInterval;
    private readonly Action<Action> _postDelivery;
    private readonly Action<FileSystemWatcher> _startWatcher;
    private readonly ConcurrentDictionary<string, string> _configuredSpecialDirectoryIdentities =
        new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, DirectoryIdentity> _directoryIdentities =
        new(StringComparer.Ordinal);
    // Limit consecutive rearm attempts because persistent failures recur immediately.
    private const int MaxErrorRearms = 3;

    private FileSystemWatcher? _watcher;
    private bool _watcherFailed;
    private string? _watchedCanonicalPath;
    private string? _watchedRequestedPath;
    private CancellationTokenSource? _debounceCts;
    private readonly HashSet<string> _pendingEntryPaths = new(StringComparer.Ordinal);
    private bool _pendingContentChange;
    private int _errorRearmCount;
    private string? _failingCanonicalPath;
    private bool _disposed;
    private long _stateGeneration;
    private long _watchRequest;
    private long _watcherRequest;

    public DirectoryWatcherService()
        : this(
            s_debounceInterval,
            callback => Dispatcher.UIThread.Post(callback, DispatcherPriority.Background))
    {
    }

    internal DirectoryWatcherService(
        TimeSpan debounceInterval,
        Action<Action> postDelivery,
        Action<FileSystemWatcher>? startWatcher = null)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(debounceInterval, TimeSpan.Zero);
        ArgumentNullException.ThrowIfNull(postDelivery);

        _debounceInterval = debounceInterval;
        _postDelivery = postDelivery;
        _startWatcher = startWatcher
                        ?? (static watcher => watcher.EnableRaisingEvents = true);
    }

    // ファイルシステムに変更があったときに発火する。UIスレッドで呼び出される。
    public event Action? Changed;

    // These writes may add/remove visible entries, but do not require reloading unchanged items.
    public event Action<IReadOnlyCollection<string>>? EntriesChanged;

    internal bool IsWatching
    {
        get
        {
            lock (_stateSync)
            {
                return _watcher is not null;
            }
        }
    }

    // 指定パスの監視を開始する。前回の監視は自動的に停止される。
    public Task WatchAsync(string? path, bool includeSubdirectories = true)
    {
        long request;
        CancellationTokenSource? debounce;
        lock (_stateSync)
        {
            if (_disposed)
                return Task.CompletedTask;

            request = ++_watchRequest;
            // Navigation takes effect now, even if native setup is still busy with the old folder.
            _stateGeneration++;
            debounce = _debounceCts;
            _debounceCts = null;
            ClearPendingChanges();
        }
        CancelAndDispose(debounce);

        // Starting a watcher walks the subtree on Linux and calls sync() on macOS.
        // Reserve the request before queuing it so a slow start cannot undo later navigation.
        return Task.Run(() =>
        {
            lock (_watchSetupSync)
            {
                Watch(path, includeSubdirectories, isErrorRearm: false, request);
            }
        });
    }

    private void Watch(string? path, bool includeSubdirectories, bool isErrorRearm, long request)
    {
        FileSystemWatcher? currentWatcher;
        string? watchedCanonicalPath;
        lock (_stateSync)
        {
            if (_disposed || request != _watchRequest)
                return;

            currentWatcher = _watcher;
            watchedCanonicalPath = _watchedCanonicalPath;
        }

        bool pathResolved = TryResolveWatchPath(path, out string? canonicalPath);

        // Only changing folders clears a failure budget.
        if (!isErrorRearm)
            ResetErrorBudget(pathResolved, canonicalPath, request);

        // Recursive watchers consume one inotify descriptor per subdirectory.
        if (currentWatcher is not null
            && currentWatcher.IncludeSubdirectories == includeSubdirectories
            && pathResolved
            && canonicalPath is not null
            && Directory.Exists(canonicalPath)
            && string.Equals(
                watchedCanonicalPath,
                canonicalPath,
                StringComparison.Ordinal)
            && TryKeepCurrentWatcher(currentWatcher, canonicalPath, path!, request))
        {
            return;
        }

        if (!TryDetachWatcher(
                out long watchGeneration,
                out CancellationTokenSource? previousDebounce,
                out FileSystemWatcher? previousWatcher,
                request))
        {
            return;
        }

        ReleaseDetached(previousDebounce, previousWatcher);

        if (!pathResolved || canonicalPath is null || !Directory.Exists(canonicalPath))
            return;

        FileSystemWatcher? nextWatcher = null;
        try
        {
            nextWatcher = CreateWatcher(canonicalPath, includeSubdirectories);
            if (TryInstallWatcher(nextWatcher, watchGeneration, canonicalPath, path!, request))
                nextWatcher = null;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to create FileSystemWatcher for {Path}", canonicalPath);
        }
        finally
        {
            nextWatcher?.Dispose();
        }
    }

    private void ResetErrorBudget(bool pathResolved, string? canonicalPath, long request)
    {
        lock (_stateSync)
        {
            if (_disposed || request != _watchRequest)
                return;

            if (!pathResolved
                || !string.Equals(
                    _failingCanonicalPath,
                    canonicalPath,
                    StringComparison.Ordinal))
            {
                _errorRearmCount = 0;
                _failingCanonicalPath = null;
            }
        }
    }

    // The watcher already covers the folder; only the spelling the items use changes.
    private bool TryKeepCurrentWatcher(FileSystemWatcher currentWatcher, string canonicalPath, string path, long request)
    {
        lock (_stateSync)
        {
            if (!_disposed
                && request == _watchRequest
                && !_watcherFailed
                && ReferenceEquals(_watcher, currentWatcher)
                && string.Equals(
                    _watchedCanonicalPath,
                    canonicalPath,
                    StringComparison.Ordinal))
            {
                _watchedRequestedPath = Path.GetFullPath(path);
                _watcherRequest = request;
                return true;
            }
        }

        return false;
    }

    // Takes the watcher and its pending delivery out of the published state; the returned generation
    // lets the replacement tell whether another Watch or Dispose came in after this one.
    private bool TryDetachWatcher(
        out long generation,
        out CancellationTokenSource? debounce,
        out FileSystemWatcher? watcher,
        long request)
    {
        lock (_stateSync)
        {
            if (_disposed || request != _watchRequest)
            {
                generation = 0;
                debounce = null;
                watcher = null;
                return false;
            }

            generation = ++_stateGeneration;
            debounce = _debounceCts;
            _debounceCts = null;
            ClearPendingChanges();
            watcher = _watcher;
            _watcher = null;
            _watchedCanonicalPath = null;
            _watchedRequestedPath = null;
            return true;
        }
    }

    private void ReleaseDetached(CancellationTokenSource? debounce, FileSystemWatcher? watcher)
    {
        CancelAndDispose(debounce);
        watcher?.Dispose();
        _directoryIdentities.Clear();
    }

    private FileSystemWatcher CreateWatcher(string canonicalPath, bool includeSubdirectories)
    {
        var watcher = new FileSystemWatcher(canonicalPath)
        {
            NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.LastWrite,
            IncludeSubdirectories = includeSubdirectories,
        };

        watcher.Created += OnFileSystemEvent;
        watcher.Deleted += OnFileSystemEvent;
        watcher.Renamed += OnFileSystemEvent;
        watcher.Changed += OnFileSystemEvent;
        watcher.Error += OnWatcherError;
        return watcher;
    }

    // False when a later Watch or Dispose superseded this one; the caller then still owns the watcher.
    private bool TryInstallWatcher(FileSystemWatcher watcher, long generation, string canonicalPath, string path, long request)
    {
        lock (_stateSync)
        {
            if (_disposed || request != _watchRequest || _stateGeneration != generation)
                return false;

            _watcher = watcher;
            _watcherFailed = false;
            _watcherRequest = request;
            _watchedCanonicalPath = canonicalPath;
            _watchedRequestedPath = Path.GetFullPath(path);
        }

        try
        {
            // Publish first so errors raised during startup can rearm, but never hold the UI's
            // state lock while the operating system starts the watcher.
            _startWatcher(watcher);
            return true;
        }
        catch
        {
            lock (_stateSync)
            {
                if (ReferenceEquals(_watcher, watcher))
                {
                    _watcher = null;
                    _watchedCanonicalPath = null;
                    _watchedRequestedPath = null;
                }
            }
            throw;
        }
    }

    // Rebuild after Error; otherwise the current folder stays unwatched.
    internal async void OnWatcherError(object sender, ErrorEventArgs e)
    {
        long request;
        string? requestedPath;
        lock (_stateSync)
        {
            if (_disposed || !ReferenceEquals(_watcher, sender))
                return;
            // A newer same-path request may supersede the repair, but cannot reuse this watcher.
            _watcherFailed = true;
            if (!IsCurrentWatcher(sender))
                return;
            request = _watchRequest;
            requestedPath = _watchedRequestedPath;
        }

        _logger.LogWarning(e.GetException(), "FileSystemWatcher stopped; rebuilding it");

        // Losing the watched root can arrive as an Error. The listing must catch up even
        // when the missing directory prevents the watcher from restarting.
        if (await TryRearmAfterErrorAsync(sender) || (requestedPath is not null && !Directory.Exists(requestedPath)))
        {
            _postDelivery(() =>
            {
                lock (_stateSync)
                {
                    // Resync changes from this request, unless navigation superseded it.
                    if (!_disposed && request == _watchRequest)
