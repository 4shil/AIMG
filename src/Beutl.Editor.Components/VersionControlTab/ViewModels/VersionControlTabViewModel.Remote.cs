using System.Reactive.Disposables;
using Beutl.Api;
using Beutl.Api.Objects;
using Beutl.Api.Services;
using Beutl.Editor.Components.VersionControl.ViewModels;
using Beutl.Editor.VersionControl;
using Beutl.Services;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Beutl.Editor.Components.VersionControlTab.ViewModels;

internal partial class VersionControlTabViewModel
{
    private string? _currentOrigin;
    private string? _currentBranch;

    internal Dictionary<(string Owner, string Name), Guid> RepositoryCreationIds { get; } = [];
    internal Func<ConnectRemoteContext, Func<GitRemoteUrl, CancellationToken, Task>, CancellationToken, Task<bool>>?
        RequestRemoteConnectionAsync
    { get; set; }

    public async Task SetRemoteAsync()
    {
        RemoteMutationLease? lease = TryAcquireRemoteMutation();
        if (lease is not null)
        {
            try
            {
                await ConfigureRemoteAsync(publish: false);
            }
            finally
            {
                lease.Release();
            }
        }
    }

    public async Task PublishBranchAsync()
    {
        RemoteMutationLease? lease = TryAcquireRemoteMutation();
        if (lease is null)
        {
            return;
        }

        TaskCompletionSource publishCompletion = new(
            TaskCreationOptions.RunContinuationsAsynchronously);
        _remoteOperationCompletion = publishCompletion;
        try
        {
            if (await ConfigureRemoteAsync(publish: true))
            {
                await RunRemoteOperationAsync(
                    (progress, cancellationToken) => _versionControlCoordinator!.PushAsync(
                        progress,
                        cancellationToken),
                    Strings.VersionControl_Pushing,
                    lease,
                    publishCompletion);
            }
        }
        finally
        {
            publishCompletion.TrySetResult();
            lease.Release();
        }
    }

    private RemoteMutationLease? TryAcquireRemoteMutation()
    {
        var lease = new RemoteMutationLease(this);
        return Interlocked.CompareExchange(ref _remoteMutationOwner, lease, null) is null
            ? lease
            : null;
    }

    private async Task<bool> ConfigureRemoteAsync(bool publish)
    {
        if (!TryCaptureServiceContext(
                out IProjectVersionControlCoordinator? coordinator,
                out IProjectVersionControlService? service,
                out int revision,
                out CancellationToken cancellationToken))
        {
            return false;
        }

        // The caller's lease keeps a remote operation from running at the same time.
        Debug.Assert(!IsRemoteOperationRunning.Value);
        using IDisposable configuring = BeginRemoteConfiguration();
        try
        {
            if (RequestRemoteConnectionAsync is not { } showDialog)
                return false;

            string? expectedOrigin = (await service.GetRemotesAsync(cancellationToken)).FirstOrDefault()?.Url;
            if (!IsCurrentService(service, revision, cancellationToken))
                return false;

            if (publish && expectedOrigin is not null)
            {
                SetOrigin(expectedOrigin);
                StatusMessage.Value = Strings.HostedGit_OriginAlreadyConfigured;
                return false;
            }

            Project? project = (_editorContext.Object as IHierarchical)?.FindHierarchicalParent<Project>();
            string? projectName = project?.Name.Value;
            if (string.IsNullOrWhiteSpace(projectName))
            {
                projectName = project?.Uri is { IsFile: true } projectUri
                    ? Path.GetFileNameWithoutExtension(projectUri.LocalPath)
                    : Path.GetFileName(service.Repository?.ProjectRoot) ?? string.Empty;
            }
            var context = new ConnectRemoteContext(projectName, expectedOrigin is not null,
                GetRemoteUrlForPresentation(expectedOrigin), publish);
            string? normalizedUrl = null;
            if (!await showDialog(context, ApplyRemoteAsync, cancellationToken))
                return false;

            async Task ApplyRemoteAsync(GitRemoteUrl url, CancellationToken token)
            {
                token.ThrowIfCancellationRequested();
                await coordinator.SetRemoteAsync(url, expectedOrigin, token);
                normalizedUrl = url.Url;
            }

            if (!IsCurrentService(service, revision, cancellationToken))
                return false;

            await RefreshRemotesAsync(
                service,
                cancellationToken,
                serviceRevision: revision,
                freshness: () => IsCurrentService(service, revision, cancellationToken));
            if (!IsCurrentService(service, revision, cancellationToken))
            {
                return false;
            }

            if (normalizedUrl is not null && !HasRemote.Value)
            {
                SetOrigin(normalizedUrl);
            }

            StatusMessage.Value = Strings.VersionControl_RemoteConnected;
            return true;
        }
        catch (Exception ex) when (ex is ArgumentException or GitCredentialStorageException)
        {
            if (IsCurrentService(service, revision, cancellationToken))
            {
                Notifications.ShowError(Strings.VersionControl_ErrorTitle, ex.Message);
            }
            return false;
        }
        catch (OperationCanceledException)
        {
            return false;
        }
        catch (ObjectDisposedException) when (!IsCurrentService(service, revision, cancellationToken))
        {
            return false;
        }
        catch (Exception ex)
        {
            if (IsCurrentService(service, revision, cancellationToken))
            {
                _logger.LogError(ex, "Failed to configure the remote.");
                Notifications.ShowError(
                    Strings.VersionControl_ErrorTitle,
                    string.Format(Strings.VersionControl_RemoteConnectFailedFormat, ex.Message));
            }
            return false;
        }
    }

    public Task PushAsync()
    {
        return RunRemoteOperationAsync(
            (progress, cancellationToken) => _versionControlCoordinator!.PushAsync(
                progress,
                cancellationToken),
            Strings.VersionControl_Pushing,
            lease: null);
    }

    // Test seam: tests await these after starting an operation through a command.
    internal Task RemoteOperationCompletion => _remoteOperationCompletion.Task;
    internal Task ConfigureRemoteCompletion => _configureRemoteCompletion.Task;

    public Task PullAsync()
    {
        return RunRemoteOperationAsync(
            (progress, cancellationToken) => _versionControlCoordinator!.PullAsync(progress, cancellationToken),
            Strings.VersionControl_Pulling);
    }

    private Task PruneLocalLfsAsync()
        => RunRemoteOperationAsync(
            (_, cancellationToken) => _versionControlCoordinator!.PruneLocalLfsAsync(cancellationToken),
            Strings.VersionControl_PruneLocalLfsChecking,
            successMessage: Strings.VersionControl_PruneLocalLfsDone);

    // The coordinator reports a finished combine: this tab is closed with the project on the way.
    internal Task CombineHistoryAsync(CommitInfo commit)
    {
        return RunRemoteOperationAsync(
            (progress, cancellationToken) => _versionControlCoordinator!.CombineHistoryAsync(
                commit.Sha,
                progress,
                cancellationToken),
            Strings.VersionControl_CombiningHistory);
    }

    private async Task RefreshRemotesAsync(
        IProjectVersionControlService service,
        CancellationToken cancellationToken,
        int? statusRefreshRevision = null,
        int? serviceRevision = null,
        Func<bool>? freshness = null)
    {
        RemoteInfo? remote = (await service.GetRemotesAsync(cancellationToken))
            .FirstOrDefault();
        if (cancellationToken.IsCancellationRequested
            || !ReferenceEquals(service, _service)
            || serviceRevision is { } bindingRevision
            && bindingRevision != Volatile.Read(ref _serviceRevision)
            || statusRefreshRevision is { } revision
            && !IsCurrentStatusRefresh(service, revision, cancellationToken)
            || freshness is not null
            && !freshness())
        {
            return;
        }

        SetOrigin(remote?.Url);
    }

    private readonly HostedGitRemoteLookup _hostedLookup = new();

    private void SetOrigin(string? origin)
    {
        _currentOrigin = origin;
        HasRemote.Value = origin is not null;
        RemoteUrl.Value = GetRemoteUrlForPresentation(origin);
        BeutlApiApplication? api = origin is null ? null : _editorContext.GetService<BeutlApiApplication>();
        _hostedLookup.Update(origin, api, _serviceBindingCancellation?.Token ?? CancellationToken.None, _postToUi,
            hosted => HostedRepositoryId.Value = hosted?.RepositoryId);
    }

    internal async Task OpenOnWebAsync(string? commit = null)
    {
        if (_hostedLookup.GetWebUri(commit ?? _currentBranch) is { } uri)
            await LaunchUriAsync(uri);
    }

    private async Task ReconnectHostedRemoteAsync(IProjectVersionControlService expectedService, string id, AuthenticatedUser owner)
    {
        if (HostedRepositoryId.Value != id
            || !TryCaptureServiceContext(out var coordinator, out var service, out int revision, out CancellationToken token)
            || !ReferenceEquals(service, expectedService)
            || _editorContext.GetService<BeutlApiApplication>() is not { } api
            || !ReferenceEquals(api.AuthenticatedUser.Value, owner)
            || TryAcquireRemoteMutation() is not { } lease)
            return;

        using IDisposable configuring = BeginRemoteConfiguration();
        string? origin = _currentOrigin;
        try
        {
            var hosted = api.GetResource<HostedGitRepositoryService>();
            var repository = await hosted.GetAsync(Guid.Parse(id), token, owner);
            await HostedGitRepositoryConnection.ConfigureAsync(hosted, owner, repository,
                (remote, ct) => coordinator.SetRemoteAsync(remote, origin, ct), token);
            if (IsCurrentService(service, revision, token))
            {
                await RefreshRemotesAsync(service, token, serviceRevision: revision);
