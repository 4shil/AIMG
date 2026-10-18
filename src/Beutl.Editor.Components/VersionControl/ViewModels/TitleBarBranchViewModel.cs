using System.Collections.ObjectModel;
using System.Globalization;
using System.Reactive.Disposables;
using Beutl.Api;
using Beutl.Editor.VersionControl;
using Beutl.Logging;
using Beutl.Services;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Reactive.Bindings;
using Reactive.Bindings.Extensions;

namespace Beutl.Editor.Components.VersionControl.ViewModels;

internal sealed class TitleBarBranchViewModel : IDisposable
{
    private readonly INotificationService _notifications;
    internal INotificationService Notifications => _notifications;

    private readonly ILogger _logger = Log.CreateLogger<TitleBarBranchViewModel>();
    private readonly IProjectVersionControlCoordinator _coordinator;
    private readonly BeutlApiApplication? _api;
    private readonly Action<Action> _postToUi;
    private readonly CompositeDisposable _disposables = [];
    private readonly CancellationTokenSource _lifetimeCancellation = new();
    private readonly ObservableCollection<TitleBarBranchItemViewModel> _branches = [];
    private IProjectVersionControlService? _service;
    private CancellationTokenSource? _serviceBindingCancellation;
    private int _serviceRevision;
    private int _statusRevision;
    private long _lastStatusSequence;
    // Each branch read is numbered as it starts, so that one which ends late cannot replace a list
    // read after it. The number of the shown read is read and written only on the UI thread.
    private int _branchReadCount;
    private int _shownBranchRead;
    private int _eventRefreshPending;
    private int _eventRefreshScheduled;
    private bool _gitAvailable;
    private bool _coordinatorGitAvailable;
    private bool _disposed;
    private bool _isFlyoutOpen;
    private readonly HostedGitRemoteLookup _hostedLookup = new();
    private string? _currentWebRef;

    internal TitleBarBranchViewModel(INotificationService notifications,
        IReadOnlyReactiveProperty<IProjectVersionControlService?> serviceSource,
        IReadOnlyReactiveProperty<bool> gitAvailabilitySource,
        IProjectVersionControlCoordinator coordinator,
        BeutlApiApplication? api = null)
        : this(
            notifications, serviceSource,
            gitAvailabilitySource,
            coordinator,
            VersionControlUiThread.Post,
            api)
    {
    }

    internal TitleBarBranchViewModel(INotificationService notifications,
        IReadOnlyReactiveProperty<IProjectVersionControlService?> serviceSource,
        IReadOnlyReactiveProperty<bool> gitAvailabilitySource,
        IProjectVersionControlCoordinator coordinator,
        Action<Action> postToUi,
        BeutlApiApplication? api = null)
    {
        _notifications = notifications;
        _coordinator = coordinator;
        _api = api;
        _postToUi = postToUi;
        _coordinatorGitAvailable = gitAvailabilitySource.Value;

        Branches =
            new ReadOnlyObservableCollection<TitleBarBranchItemViewModel>(
                _branches);
        IsVisible = new ReactivePropertySlim<bool>()
            .DisposeWith(_disposables);
        IsBusy = new ReactivePropertySlim<bool>()
            .DisposeWith(_disposables);
        DisplayText = new ReactivePropertySlim<string>()
            .DisposeWith(_disposables);
        CurrentBranchName = new ReactivePropertySlim<string>()
            .DisposeWith(_disposables);
        AheadBehindText = new ReactivePropertySlim<string>()
            .DisposeWith(_disposables);
        AheadCount = new ReactivePropertySlim<int>()
            .DisposeWith(_disposables);
        BehindCount = new ReactivePropertySlim<int>()
            .DisposeWith(_disposables);
        HasAhead = new ReactivePropertySlim<bool>()
            .DisposeWith(_disposables);
        HasBehind = new ReactivePropertySlim<bool>()
            .DisposeWith(_disposables);
        CreateBranchCommand = new AsyncReactiveCommand(
                IsVisible.CombineLatest(
                    IsBusy,
                    static (visible, busy) => visible && !busy))
            .WithSubscribe(() => VersionControlCommandBoundary.RunAsync(_notifications,
                CreateBranchAsync,
                _logger,
                nameof(CreateBranchCommand)))
            .DisposeWith(_disposables);
        IsHostedGitRemote = new ReactivePropertySlim<bool>().DisposeWith(_disposables);
        OpenOnWebCommand = new AsyncReactiveCommand(IsHostedGitRemote.AsObservable())
            .WithSubscribe(() => VersionControlCommandBoundary.RunAsync(_notifications,
                OpenOnWebAsync, _logger, nameof(OpenOnWebCommand)))
            .DisposeWith(_disposables);
        RequestNewBranchNameAsync = static () => Task.FromResult<string?>(null);

        Initialization = RebindServiceAsync(serviceSource.Value);
        serviceSource
            .Subscribe(OnServicePublished)
            .DisposeWith(_disposables);
        gitAvailabilitySource
            .Subscribe(OnGitAvailabilityPublished)
            .DisposeWith(_disposables);
    }

    internal ReadOnlyObservableCollection<TitleBarBranchItemViewModel> Branches { get; }

    internal ReactivePropertySlim<bool> IsVisible { get; }

    internal ReactivePropertySlim<bool> IsBusy { get; }

    internal ReactivePropertySlim<string> DisplayText { get; }

    internal ReactivePropertySlim<string> CurrentBranchName { get; }

    internal ReactivePropertySlim<string> AheadBehindText { get; }

    internal ReactivePropertySlim<int> AheadCount { get; }

    internal ReactivePropertySlim<int> BehindCount { get; }

    internal ReactivePropertySlim<bool> HasAhead { get; }

    internal ReactivePropertySlim<bool> HasBehind { get; }

    internal AsyncReactiveCommand CreateBranchCommand { get; }

    public ReactivePropertySlim<bool> IsHostedGitRemote { get; }

    public AsyncReactiveCommand OpenOnWebCommand { get; }

    internal Func<Uri, Task<bool>> LaunchUriAsync { get; set; } = static _ => Task.FromResult(false);

    internal async Task OpenOnWebAsync()
    {
        if (_hostedLookup.GetWebUri(_currentWebRef) is { } uri)
            await LaunchUriAsync(uri);
    }

    internal Func<Task<string?>> RequestNewBranchNameAsync { get; set; }

    // Test seam: the latest asynchronous refresh, which tests await.
    internal Task Initialization { get; private set; }

    internal async Task PrepareFlyoutAsync(
        CancellationToken cancellationToken = default)
    {
        if (_disposed)
        {
            return;
        }

        _isFlyoutOpen = true;
        await RefreshAsync(cancellationToken);
    }

    internal void CloseFlyout() => _isFlyoutOpen = false;

    internal Task RefreshAsync(CancellationToken cancellationToken = default)
        => RefreshAsync(refreshBranches: true, cancellationToken);

    private async Task RefreshAsync(bool refreshBranches, CancellationToken cancellationToken)
    {
        if (_disposed)
        {
            return;
        }

        IProjectVersionControlService? service = _service;
        CancellationTokenSource? bindingCancellation =
            Volatile.Read(ref _serviceBindingCancellation);
        if (service is null || bindingCancellation is null)
        {
            return;
        }

        CancellationToken bindingToken = bindingCancellation.Token;
        if (bindingToken.IsCancellationRequested)
        {
            return;
        }

        using CancellationTokenSource linkedCancellation = CancellationTokenSource.CreateLinkedTokenSource(
            bindingToken,
            cancellationToken);
        await RefreshCoreAsync(
            service,
            _serviceRevision,
            linkedCancellation.Token,
            refreshBranches);
    }

    internal async Task SwitchBranchAsync(
        string branchName,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(branchName);
        if (_disposed
            || !IsVisible.Value
            || IsBusy.Value
            || _branches.FirstOrDefault(branch =>
                string.Equals(
                    branch.Name,
                    branchName,
                    StringComparison.Ordinal)) is not { IsCurrent: false })
        {
            return;
        }

        if (!TryGetLifetimeToken(out CancellationToken lifetimeToken))
        {
            return;
        }

        IsBusy.Value = true;
        using var operationCancellation =
            CancellationTokenSource.CreateLinkedTokenSource(
                cancellationToken,
                lifetimeToken);
        await RunBusyBranchOperationAsync(
            token => _coordinator.SwitchBranchAsync(branchName, token),
            operationCancellation.Token);
    }

    internal async Task CreateBranchAsync()
    {
        if (_disposed || !IsVisible.Value || IsBusy.Value)
        {
            return;
        }

        IProjectVersionControlService? service = _service;
        int revision = _serviceRevision;
        if (service is null
            || !IsCurrentServiceBinding(service, revision, CancellationToken.None))
        {
            return;
        }

        if (!TryGetLifetimeToken(out CancellationToken lifetimeToken))
        {
            return;
        }

        string? branchName = await RequestNewBranchNameAsync();
        if (!IsCurrentServiceBinding(service, revision, lifetimeToken)
            || string.IsNullOrWhiteSpace(branchName))
        {
            return;
        }

        IsBusy.Value = true;
        using var operationCancellation =
            CancellationTokenSource.CreateLinkedTokenSource(
                lifetimeToken);
        await RunBusyBranchOperationAsync(
            token => _coordinator.CreateBranchAsync(branchName.Trim(), token),
            operationCancellation.Token);
    }

    // The caller sets IsBusy before it links the operation's cancellation; this clears it again.
    private async Task RunBusyBranchOperationAsync(
        Func<CancellationToken, Task> operation,
        CancellationToken cancellationToken)
    {
        try
        {
            await operation(cancellationToken);
            await RefreshAsync(cancellationToken);
        }
        catch (OperationCanceledException)
            when (_lifetimeCancellation.IsCancellationRequested)
        {
        }
        finally
        {
            if (!_disposed)
            {
                IsBusy.Value = false;
            }
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _lifetimeCancellation.Cancel();
        CancellationTokenSource? bindingCancellation =
            Interlocked.Exchange(ref _serviceBindingCancellation, null);
        bindingCancellation?.Cancel();
        bindingCancellation?.Dispose();
        DetachService();
        ClearBranches();
        _disposables.Dispose();
        _lifetimeCancellation.Dispose();
    }

    internal static string FormatDisplayText(
        string branchName,
        int ahead,
        int behind)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(branchName);

        string result = branchName;
        if (ahead > 0)
        {
            result += $" ↑{ahead.ToString(CultureInfo.CurrentCulture)}";
        }

        if (behind > 0)
        {
            result += $" ↓{behind.ToString(CultureInfo.CurrentCulture)}";
        }

        return result;
    }

    private void OnServicePublished(IProjectVersionControlService? service)
    {
        _postToUi(() =>
        {
            if (!_disposed && !ReferenceEquals(service, _service))
            {
                Initialization = RebindServiceAsync(service);
            }
        });
    }

    private async Task RebindServiceAsync(IProjectVersionControlService? service)
    {
        int revision = Interlocked.Increment(ref _serviceRevision);
        var replacementCancellation = new CancellationTokenSource();
        CancellationTokenSource? previousCancellation =
            Interlocked.Exchange(
                ref _serviceBindingCancellation,
                replacementCancellation);
        previousCancellation?.Cancel();
        previousCancellation?.Dispose();
        CancellationToken cancellationToken = replacementCancellation.Token;

        DetachService();
        _service = service;
        ResetState();
        _lastStatusSequence = 0;
        if (service is null)
        {
