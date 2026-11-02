using System.Collections.ObjectModel;
using System.Net;
using System.Windows.Input;
using Avalonia.Controls;
using Avalonia.Threading;
using Beutl.Api;
using Beutl.Api.Clients;
using Beutl.Api.Objects;
using Beutl.Api.Services;
using Beutl.Editor.Components.FileBrowserTab;
using Beutl.Editor.Components.FileBrowserTab.ViewModels;
using Beutl.Logging;
using Beutl.Pages;
using Beutl.Services;
using Beutl.Views.Tools;
using Microsoft.Extensions.Logging;
using Reactive.Bindings;
using Refit;
using Icon = FluentIcons.Common.Icon;

namespace Beutl.ViewModels.Tools;

internal sealed record CloudStorageItem(string Id, string Name, bool IsFolder, string Details, Icon Icon = Icon.Document, StorageEntryResponse? Entry = null, string Location = "")
{
    public StorageItemActivity Activity { get; } = new();
    public string SizeText => CloudStorageViewModel.FormatBytes(Entry?.Size ?? 0);
    public string VisibilityText => CloudStorageViewModel.VisibilityLabel(Entry?.Visibility ?? "");
    public string CreatedText => Entry?.CreatedAt.ToLocalTime().ToString("g") ?? "";
    public bool Can(string action) => Entry?.Actions.Contains(action, StringComparer.Ordinal) == true;
    public string ToolTip => $"{Name}{Environment.NewLine}{Details}";
}

internal sealed partial class CloudStorageViewModel : IFileBrowserStorageBrowser, IFileBrowserStorageNavigation
{
    private readonly INotificationService _notifications;

    private readonly BeutlApiApplication _clients;
    private readonly Func<SettingsDialogViewModel> _createSettings;
    private readonly CompositeDisposable _disposables = [];
    private readonly ILogger _logger = Log.CreateLogger<CloudStorageViewModel>();
    private readonly CancellationTokenSource _lifetime = new();
    private readonly ObservableCollection<FileBrowserStorageBreadcrumb> _breadcrumbs = [];
    private CancellationTokenSource? _load;
    private AuthenticatedUser? _owner;
    private StorageFolderResponse[] _folders = [];
    private string? _folderId;
    private string? _nextCursor;
    private CancellationTokenSource? _usageLoad;
    private readonly HashSet<string> _fileIds = new(StringComparer.Ordinal);
    private long _version;
    private bool _disposed;
    private readonly Dictionary<string, (StorageResponse Response, DateTimeOffset Expires, long Access)> _folderCache = [];
    private long _cacheAccess;
    private readonly Func<DateTimeOffset> _utcNow;
    private FolderPrefetch? _prefetch;

    public CloudStorageViewModel(INotificationService notifications,
        BeutlApiApplication clients,
        Func<SettingsDialogViewModel> createSettings,
        Func<DateTimeOffset>? utcNow = null)
    {
        _notifications = notifications;
        _clients = clients;
        _createSettings = createSettings;
        _utcNow = utcNow ?? (() => DateTimeOffset.UtcNow);
        CancelTransfer.Subscribe(() => _transfer?.Cancel()).DisposeWith(_disposables);
        CancelTransfer.DisposeWith(_disposables);
        Breadcrumbs = new(_breadcrumbs);
        ShowPlaceholders = IsLoadingVisible.CombineLatest(HasListing, (loading, loaded) => loading && !loaded)
            .ToReadOnlyReactivePropertySlim().DisposeWith(_disposables);

        // Navigation and refresh may replace an in-flight append request.
        Refresh = new AsyncReactiveCommand(SignedIn.CombineLatest(IsBusy, (signedIn, busy) => signedIn && !busy)).DisposeWith(_disposables);
        Refresh.Subscribe(() => Task.WhenAll(LoadAsync(), LoadUsageAsync())).DisposeWith(_disposables);
        CycleViewMode = new ReactiveCommand().DisposeWith(_disposables);
        CycleViewMode.Subscribe(() => ViewMode.Value = ViewMode.Value == FileBrowserViewMode.Icon
            ? FileBrowserViewMode.List : FileBrowserViewMode.Icon).DisposeWith(_disposables);
        RetryLoadMore = new AsyncReactiveCommand(SignedIn.CombineLatest(IsLoadingMore,
            (signedIn, loading) => signedIn && !loading)).DisposeWith(_disposables);
        RetryLoadMore.Subscribe(() => LoadMoreAsync(retry: true)).DisposeWith(_disposables);

        clients.AuthenticatedUser.Subscribe(user =>
        {
            if (Dispatcher.UIThread.CheckAccess())
                AuthenticationChanged(user);
            else
                Dispatcher.UIThread.Post(() => AuthenticationChanged(user));
        }).DisposeWith(_disposables);
    }

    ICommand IFileBrowserStorageBrowser.Refresh => Refresh;
    ICommand IFileBrowserStorageNavigation.CycleViewMode => CycleViewMode;
    IReadOnlyReactiveProperty<FileBrowserViewMode> IFileBrowserStorageNavigation.ViewMode => ViewMode;
    public ReadOnlyObservableCollection<FileBrowserStorageBreadcrumb> Breadcrumbs { get; }
    public ReactivePropertySlim<FileBrowserViewMode> ViewMode { get; } = new(FileBrowserViewMode.Icon);
    public ReactiveCommand CycleViewMode { get; }
    public Control CreateView() => new CloudStorageView { DataContext = this };
    public ObservableCollection<CloudStorageItem> Items { get; } = [];
    public ReactivePropertySlim<bool> SignedIn { get; } = new();
    public ReactivePropertySlim<bool> IsLoading { get; } = new();
    public ReactivePropertySlim<bool> IsLoadingVisible { get; } = new();
    public ReactivePropertySlim<bool> IsLoadingMoreVisible { get; } = new();
    public ReadOnlyReactivePropertySlim<bool> ShowPlaceholders { get; }
    public ReactivePropertySlim<bool> IsEmpty { get; } = new();
    public ReactivePropertySlim<bool> HasListing { get; } = new();
    public ReactivePropertySlim<bool> HasUsage { get; } = new();
    public ReactivePropertySlim<bool> IsLoadingMore { get; } = new();
    public ReactivePropertySlim<bool> HasMore { get; } = new();
    public ReactivePropertySlim<string?> LoadMoreError { get; } = new();
    public ReactivePropertySlim<string> UsageText { get; } = new("");
    public ReactivePropertySlim<double> UsagePercent { get; } = new();
    public ReactivePropertySlim<string?> Error { get; } = new();
    public AsyncReactiveCommand Refresh { get; }
    public AsyncReactiveCommand RetryLoadMore { get; }

    private void AuthenticationChanged(AuthenticatedUser? user)
    {
        // A newer account may already have replaced this notification while the UI was busy.
        if (_disposed || !ReferenceEquals(_clients.AuthenticatedUser.Value, user)) return;
        CancelActions();
        ClearFolderCache();
        ++_version;
        _load?.Cancel();
        _load = null;
        _folders = [];
        _folderId = null;
        _nextCursor = null;
        _breadcrumbs.Clear();
        _breadcrumbs.Add(new(Strings.CloudStorage, null));
        Error.Value = null;
        ClearLoadingFlags();
        ClearListing(clearUsage: true);
        _usageLoad?.Cancel();
        _owner = user;
        SignedIn.Value = _owner != null;
        if (SignedIn.Value)
        {
            _ = LoadAsync();
            _ = LoadUsageAsync();
        }
    }

    internal Task LoadAsync()
    {
        if (_disposed || IsBusy.Value) return Task.CompletedTask;
        _folderCache.Remove(_folderId ?? "");
        return LoadPageAsync(append: false);
    }

    internal Task LoadMoreAsync(bool retry = false)
    {
        if (_disposed || IsBusy.Value || IsLoading.Value || IsLoadingMore.Value || !HasMore.Value || Error.Value != null
            || (!retry && LoadMoreError.Value != null))
            return Task.CompletedTask;
        return LoadPageAsync(append: true);
    }

    private async Task LoadPageAsync(bool append)
    {
        if (_disposed || _owner is not { } user
            || !ReferenceEquals(_clients.AuthenticatedUser.Value, user)) return;
        _load?.Cancel();
        using var operation = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        _load = operation;
        IsLoadingVisible.Value = false;
        IsLoadingMoreVisible.Value = false;
        if (!append)
        {
            ++_version;
            IsLoading.Value = true;
            IsLoadingMore.Value = false;
            Error.Value = null;
            LoadMoreError.Value = null;
            // Keep the current folder visible until a refresh succeeds. Navigation and account
            // changes clear it explicitly so files never appear under the wrong path or account.
        }
        else
        {
            IsLoadingMore.Value = true;
            LoadMoreError.Value = null;
        }
        long version = _version;
        string? folder = _folderId;
        string? cursor = append ? _nextCursor : null;
        _ = ShowLoadingAfterDelayAsync(operation);
        try
        {
            StorageResponse response;
            if (!append && _prefetch is { } prefetch && prefetch.FolderId == folder && ReferenceEquals(prefetch.User, user))
            {
                // Promote the hover/focus request instead of starting the same request again.
                _prefetch = null;
                using var cancellation = operation.Token.Register(prefetch.Cancel);
                response = await prefetch.Request.WaitAsync(operation.Token);
            }
            else
            {
                response = await FetchPageAsync(user, folder, cursor, operation.Token);
            }
            if (!IsCurrent()) return;
            if (append && response.ParentId != folder)
            {
                // A deleted folder resolves to the root on the server. Never mix its files
                // into the old folder's accumulated listing.
                _clients.CommitForAuthenticatedUser(user, () => ResetFolder(response.ParentId), operation.Token);
                await LoadAsync();
                return;
            }
            _clients.CommitForAuthenticatedUser(user,
                () => Apply(response, append, cursor), operation.Token);
        }
        catch (OperationCanceledException) when (operation.IsCancellationRequested) { }
        catch (ApiException ex) when (ex.StatusCode == HttpStatusCode.NotFound && folder != null && IsCurrent())
        {
            ClearFolderCache();
            ResetFolder(null);
            await LoadAsync();
        }
        catch (Exception ex)
        {
            if (!IsCurrent()) return;
            _logger.LogError(ex, "Failed to load cloud storage.");
            if (append)
                LoadMoreError.Value = Strings.CloudStorageLoadMoreFailed;
            else
                Error.Value = ex is ApiException { StatusCode: HttpStatusCode.NotFound or HttpStatusCode.NotImplemented }
                    ? Strings.CloudStorageUnavailable : Strings.CloudStorageLoadFailed;
        }
        finally
        {
            if (ReferenceEquals(_load, operation))
            {
                _load = null;
                if (!_disposed && version == _version)
                {
                    ClearLoadingFlags();
                }
            }
        }

        bool IsCurrent() => !_disposed && version == _version
            && ReferenceEquals(_clients.AuthenticatedUser.Value, user);
    }

    private async Task ShowLoadingAfterDelayAsync(CancellationTokenSource operation)
    {
        try
        {
            await Task.Delay(200, operation.Token);
            if (_disposed || !ReferenceEquals(_load, operation)) return;
            IsLoadingVisible.Value = IsLoading.Value;
            IsLoadingMoreVisible.Value = IsLoadingMore.Value;
        }
        catch (OperationCanceledException) when (operation.IsCancellationRequested) { }
    }

    private void Apply(StorageResponse response, bool append, string? requestedCursor, bool cache = true)
    {
        if (!append)
        {
            Items.Clear();
            _fileIds.Clear();
            _folderId = response.ParentId;
            _folders = response.Path.Concat(response.Entries.Where(x => x.Kind == "folder")
                .Select(x => new StorageFolderResponse { Id = x.Id, Name = x.Name, ParentId = x.ParentId }))
                .DistinctBy(x => x.Id).ToArray();
