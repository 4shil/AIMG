using System.Collections.Specialized;
using Avalonia.Threading;
using Beutl.Api;
using Beutl.Api.Clients;
using Beutl.Api.Objects;
using Beutl.Api.Services;
using Beutl.Configuration;
using Beutl.Editor.Components.Helpers;
using Beutl.Editor.Components.VersionControlTab.ViewModels;
using Beutl.Editor.VersionControl;
using Beutl.Language;
using Beutl.Serialization;

namespace Beutl.Services;

internal sealed class SharedMediaFoldersChangedEventArgs(
    Beutl.Serialization.SharedMediaFolders previous,
    Beutl.Serialization.SharedMediaFolders current) : EventArgs
{
    public Beutl.Serialization.SharedMediaFolders Previous { get; } = previous;

    public Beutl.Serialization.SharedMediaFolders Current { get; } = current;
}

internal sealed class SharedMediaFolderArrivedEventArgs(string name, string location) : EventArgs
{
    public string Name { get; } = name;

    public string Location { get; } = location;
}

// Keeps the shared media folders of the editor current with the setting, and lets the editor name and move folders on
// this computer.
internal sealed class SharedMediaFolderService : ISharedMediaFolderHost, IDisposable
{
    private readonly EditorConfig _editorConfig;
    private readonly GitInstallationLocator? _installation;
    private readonly GitRepositoryCloner? _cloner;
    private readonly string? _defaultRoot;
    private readonly object _refreshLock = new();
    private readonly object _creationIdsLock = new();
    private readonly object _downloadsLock = new();
    private readonly Dictionary<(string Owner, string Name), Guid> _creationIds = new();
    private readonly Dictionary<string, ActiveDownload> _downloads = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _downloadFailures = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim _runGate = new(1, 1);
    private CancellationTokenSource? _refreshCancellation;
    private volatile SharedMediaFolders _current = null!;
    private volatile bool _disposed;

    public SharedMediaFolderService(EditorConfig editorConfig)
        : this(editorConfig, installation: null, defaultRoot: null)
    {
    }

    public SharedMediaFolderService(EditorConfig editorConfig, GitInstallationLocator installation)
        : this(editorConfig, installation ?? throw new ArgumentNullException(nameof(installation)), defaultRoot: null)
    {
    }

    internal SharedMediaFolderService(
        EditorConfig editorConfig,
        GitInstallationLocator? installation,
        string? defaultRoot)
    {
        ArgumentNullException.ThrowIfNull(editorConfig);
        _editorConfig = editorConfig;
        _installation = installation;
        _cloner = installation is null ? null : new GitRepositoryCloner(installation);
        _defaultRoot = defaultRoot;
        _current = CreateFolders();
        editorConfig.SharedMediaFolders.CollectionChanged += OnFoldersChanged;
        if (_installation is not null)
        {
            _ = RefreshRemotesAsync(CancellationToken.None);
        }
    }

    public Beutl.Serialization.SharedMediaFolders Current => _current;

    public event EventHandler<SharedMediaFoldersChangedEventArgs>? Changed;

    public event EventHandler<SharedMediaFolderArrivedEventArgs>? FolderArrived;

    public event EventHandler? DownloadsChanged;

    // Test seam: replaces creating the hosted repository and connecting its remote.
    internal Func<string, BeutlApiApplication, AuthenticatedUser, SharedMediaRepository, CancellationToken, Task>?
        ConnectHostedRemoteForTesting
    { get; set; }

    // Test seam: replaces validating and reconnecting an existing hosted repository when a publish is retried.
    internal Func<string, string, BeutlApiApplication, AuthenticatedUser, SharedMediaRepository, CancellationToken, Task>?
        ReconnectHostedRemoteForTesting
    { get; set; }

    // Test seam: replaces the Git runner of the cloner, so tests can hold a download or observe the clone command.
    internal Func<string, IGitCliRunner>? CloneRunnerForTesting { get; set; }

    public string Add(string folderPath)
        => SharedMediaFolderNaming.Add(_editorConfig.SharedMediaFolders, folderPath);

    public void SetLocation(string name, string folderPath)
        => SharedMediaFolderNaming.SetLocation(_editorConfig.SharedMediaFolders, name, folderPath);

    public void Remove(string name)
    {
        _editorConfig.SharedMediaFolders.Remove(name);
    }

    public IReadOnlyCollection<SharedMediaDownload> Downloads
    {
        get
        {
            lock (_downloadsLock)
            {
                return _downloads.Values.Select(static active => active.Download).ToArray();
            }
        }
    }

    public SharedMediaDownload? FindDownload(string name)
    {
        lock (_downloadsLock)
        {
            return _downloads.TryGetValue(name, out ActiveDownload? active) ? active.Download : null;
        }
    }

    public string? GetLastDownloadFailure(string name)
    {
        lock (_downloadsLock)
        {
            return _downloadFailures.TryGetValue(name, out string? reason) ? reason : null;
        }
    }

    public Task<SharedMediaCloneResult> CloneAsync(
        string name, string remote, BeutlApiApplication? api, CancellationToken cancellationToken)
        => CloneAsync(name, remote, Current.GetLocation(name), api, cancellationToken);

    public async Task<SharedMediaCloneResult> CloneAsync(
        string name,
        string remote,
        string destination,
        BeutlApiApplication? api,
        CancellationToken cancellationToken)
        => await CloneInternalAsync(name, remote, destination, api, cloneOverride: null, cancellationToken)
            .ConfigureAwait(false);

    // Test seam: replaces the clone itself while keeping the download tracking, registration and arrival.
    internal Task<SharedMediaCloneResult> CloneWithOverrideAsync(
        string name,
        string remote,
        string destination,
        BeutlApiApplication? api,
        Func<string, string, string, IProgress<string>, BeutlApiApplication?, CancellationToken, Task<SharedMediaCloneResult>>
            cloneOverride,
        CancellationToken cancellationToken)
        => CloneInternalAsync(name, remote, destination, api, cloneOverride, cancellationToken);

    private async Task<SharedMediaCloneResult> CloneInternalAsync(
        string name,
        string remote,
        string destination,
        BeutlApiApplication? api,
        Func<string, string, string, IProgress<string>, BeutlApiApplication?, CancellationToken, Task<SharedMediaCloneResult>>?
            cloneOverride,
        CancellationToken cancellationToken)
    {
        destination = SharedMediaFolderNaming.Normalize(destination);
        ActiveDownload active;
        bool started = false;
        lock (_downloadsLock)
        {
            if (!_downloads.TryGetValue(name, out active!))
            {
                active = new ActiveDownload(
                    new SharedMediaDownload(name, destination),
                    new TaskCompletionSource<SharedMediaCloneResult>(TaskCreationOptions.RunContinuationsAsynchronously));
                _downloads.Add(name, active);
                _downloadFailures.Remove(name);
                started = true;
            }
        }

        if (started)
        {
            DownloadsChanged?.Invoke(this, EventArgs.Empty);
            _ = RunDownloadAsync(name, remote, destination, api, cloneOverride, active);
        }

        return await active.Completion.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
    }

    public IReadOnlyList<string> GetDownloadDestinations(string name)
    {
        var destinations = new List<string>();
        var seen = new HashSet<string>(StringComparer.FromComparison(PathBoundary.Comparison));
        void Add(string path)
        {
            string normalized = SharedMediaFolderNaming.Normalize(path);
            if (seen.Add(normalized))
                destinations.Add(normalized);
        }

        if (_editorConfig.SharedMediaFolders.TryGetValue(name, out string? registered))
            Add(registered);
        Add(Path.Combine(Current.DefaultRoot, name));
        int extraParents = 0;
        foreach ((string otherName, string location) in _editorConfig.SharedMediaFolders)
        {
            if (extraParents >= 2)
                break;
            if (string.Equals(otherName, name, StringComparison.Ordinal))
                continue;
            string? parent = Path.GetDirectoryName(SharedMediaFolderNaming.Normalize(location));
            if (parent is null || !Directory.Exists(parent))
                continue;
            string candidate = SharedMediaFolderNaming.Normalize(Path.Combine(parent, name));
            if (seen.Add(candidate))
            {
                destinations.Add(candidate);
                extraParents++;
            }
        }

        return destinations;
    }

    public async Task<string> ResolvePickedDestinationAsync(
        string name, string remote, string pickedFolder, CancellationToken cancellationToken)
    {
        string picked = SharedMediaFolderNaming.Normalize(pickedFolder);
        // A folder Git cannot examine is not this repository; the download then reports why it cannot proceed.
        if (await IsSameRepositoryTopAsync(picked, remote, cancellationToken).ConfigureAwait(false))
            return picked;

        if (Directory.Exists(picked)
            && !IsDestinationOccupied(picked)
            && string.Equals(Path.GetFileName(picked), name, PathBoundary.Comparison))
        {
            return picked;
        }

        return SharedMediaFolderNaming.Normalize(Path.Combine(picked, name));
    }

    private async Task RunDownloadAsync(
        string name,
        string remote,
        string destination,
        BeutlApiApplication? api,
        Func<string, string, string, IProgress<string>, BeutlApiApplication?, CancellationToken, Task<SharedMediaCloneResult>>?
            cloneOverride,
        ActiveDownload active)
    {
        SharedMediaDownload download = active.Download;
        CancellationToken token = download.Token;
        SharedMediaCloneResult result;
        try
        {
            result = await DownloadCoreAsync(name, remote, destination, api, download, cloneOverride, token)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            result = new SharedMediaCloneResult.Canceled();
        }
        catch (Exception ex)
        {
            string reason = ex is GitOperationException { Stderr.Length: 0 }
                ? Strings.HostedGit_CloneFailed : ex.Message;
            SetDownloadFailure(name, reason);
            result = new SharedMediaCloneResult.Failed(reason);
        }
        finally
        {
            lock (_downloadsLock)
            {
                if (_downloads.TryGetValue(name, out ActiveDownload? current)
                    && ReferenceEquals(current, active))
                {
                    _downloads.Remove(name);
                }
            }
        }

        download.DisposeCancellation();
        DownloadsChanged?.Invoke(this, EventArgs.Empty);
        active.Completion.TrySetResult(result);
    }

    private async Task<SharedMediaCloneResult> DownloadCoreAsync(
        string name,
        string remote,
        string destination,
        BeutlApiApplication? api,
        SharedMediaDownload download,
        Func<string, string, string, IProgress<string>, BeutlApiApplication?, CancellationToken, Task<SharedMediaCloneResult>>?
            cloneOverride,
        CancellationToken token)
    {
        if (await IsSameRepositoryTopAsync(destination, remote, token).ConfigureAwait(false))
        {
            await RegisterAndRaiseAsync(name, destination).ConfigureAwait(false);
            ClearDownloadFailure(name);
            return new SharedMediaCloneResult.FoundExisting(destination);
        }

        if (IsDestinationOccupied(destination))
        {
            string reason = string.Format(Strings.SharedMediaFolder_DestinationNotEmpty, destination);
            SetDownloadFailure(name, reason);
            return new SharedMediaCloneResult.Failed(reason);
        }

        if (cloneOverride is not null)
        {
            try
            {
                var overrideProgress = new DownloadProgress(download);
                SharedMediaCloneResult overrideResult = await cloneOverride(
                        name, remote, destination, overrideProgress, api, token)
                    .ConfigureAwait(false);
                switch (overrideResult)
                {
                    case SharedMediaCloneResult.Cloned cloned:
                        string clonedLocation = SharedMediaFolderNaming.Normalize(cloned.Location);
                        await RegisterAndRaiseAsync(name, clonedLocation).ConfigureAwait(false);
                        ClearDownloadFailure(name);
                        return new SharedMediaCloneResult.Cloned(clonedLocation);
                    case SharedMediaCloneResult.FoundExisting found:
                        string foundLocation = SharedMediaFolderNaming.Normalize(found.Location);
                        await RegisterAndRaiseAsync(name, foundLocation).ConfigureAwait(false);
                        ClearDownloadFailure(name);
                        return new SharedMediaCloneResult.FoundExisting(foundLocation);
                    case SharedMediaCloneResult.Failed failed:
                        SetDownloadFailure(name, failed.Reason);
                        return failed;
                    default:
                        return overrideResult;
                }
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                return new SharedMediaCloneResult.Canceled();
            }
            catch (Exception ex)
            {
                string reason = ex is GitOperationException { Stderr.Length: 0 }
                    ? Strings.HostedGit_CloneFailed : ex.Message;
                SetDownloadFailure(name, reason);
                return new SharedMediaCloneResult.Failed(reason);
            }
        }

        if (_cloner is null)
        {
            string reason = Strings.VersionControl_GitNotInstalled;
            SetDownloadFailure(name, reason);
            return new SharedMediaCloneResult.Failed(reason);
        }

        GitRepositoryCloner cloner = CloneRunnerForTesting is { } runnerFactory
            ? new GitRepositoryCloner(_installation!, runnerFactory)
            : _cloner;
        try
        {
            var progress = new DownloadProgress(download);
            if (HostedGitRemoteUrl.TryGetRepositoryId(remote, out Guid id))
            {
                if (api?.AuthenticatedUser.Value is not { } owner)
                    return new SharedMediaCloneResult.SignInRequired();

                HostedGitRepositoryService service = api.GetResource<HostedGitRepositoryService>();
                GitRepositorySummary repository = await service.GetAsync(id, token, owner)
                    .ConfigureAwait(false);
                await HostedGitRepositoryConnection.ConfigureAsync(service, owner, repository,
                    (hostedRemote, ct) => cloner.CloneAsync(
                        hostedRemote, destination, revision: null, progress, ct),
                    token).ConfigureAwait(false);
            }
            else
            {
                await cloner.CloneAsync(remote, destination, progress: progress,
                    cancellationToken: token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            return new SharedMediaCloneResult.Canceled();
        }
        catch (Exception ex)
        {
            string reason = ex is GitOperationException { Stderr.Length: 0 }
                ? Strings.HostedGit_CloneFailed : ex.Message;
            SetDownloadFailure(name, reason);
            return new SharedMediaCloneResult.Failed(reason);
        }

        await RegisterAndRaiseAsync(name, destination).ConfigureAwait(false);
        ClearDownloadFailure(name);
        return new SharedMediaCloneResult.Cloned(destination);
    }

    private async Task<bool> IsSameRepositoryTopAsync(
        string destination, string remote, CancellationToken cancellationToken)
    {
        if (_installation is null)
            return false;
        try
        {
            using SharedMediaRepository? repository = await SharedMediaRepository.OpenAsync(
                    _installation, destination, cancellationToken)
                .ConfigureAwait(false);
            if (repository is not { IsRepositoryTop: true })
                return false;
            string? origin = await repository.GetRemoteAsync(cancellationToken).ConfigureAwait(false);
            return IsSameRemote(origin, remote);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            return false;
        }
    }

    private static bool IsSameRemote(string? origin, string? remote)
    {
        if (string.IsNullOrWhiteSpace(origin) || string.IsNullOrWhiteSpace(remote))
            return false;
        bool originHosted = HostedGitRemoteUrl.TryGetRepositoryId(origin, out Guid originId);
        bool remoteHosted = HostedGitRemoteUrl.TryGetRepositoryId(remote, out Guid remoteId);
        if (originHosted && remoteHosted)
            return originId == remoteId;
        try
        {
            return string.Equals(
                GitRemoteUrl.Parse(origin).Url,
                GitRemoteUrl.Parse(remote).Url,
                StringComparison.Ordinal);
        }
        catch (ArgumentException)
        {
            return false;
        }
    }

    private static bool IsDestinationOccupied(string destination)
    {
        try
        {
            return File.Exists(destination)
                || (Directory.Exists(destination) && Directory.EnumerateFileSystemEntries(destination).Any());
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return true;
        }
    }

    private async Task RegisterAndRaiseAsync(string name, string destination)
    {
        if (Dispatcher.UIThread.CheckAccess())
        {
            SharedMediaFolderNaming.SetLocation(_editorConfig.SharedMediaFolders, name, destination);
        }
        else
