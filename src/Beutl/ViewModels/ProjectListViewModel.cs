using System.Collections.ObjectModel;
using System.Collections.Specialized;
using Avalonia.Threading;
using Beutl.Configuration;
using Beutl.Logging;
using Beutl.Services;
using Microsoft.Extensions.Logging;
using Reactive.Bindings;
using Reactive.Bindings.Extensions;

namespace Beutl.ViewModels;

// The sidebar's list of projects: what the start screen lists, the recent projects and then the hosted repositories not
// cloned yet. A project keeps its place when it is opened again, so the rows stay put while the user switches between
// them, and only one that is new to the list comes in, at the top. It lists a project whether or not it is loaded,
// dimming one that is not, and selects the one the editor shows. Selecting a project asks ProjectService to show it, which
// activates its loaded session or reads its file again; selecting a hosted repository asks to open it, as the start
// screen does.
public sealed class ProjectListViewModel : IDisposable
{
    // Each entry keeps a small picture in memory for as long as it is listed.
    private const int ThumbnailDecodeWidth = 128;

    private readonly ILogger _logger = Log.CreateLogger<ProjectListViewModel>();
    private readonly ProjectService _projectService;
    private readonly ViewConfig _viewConfig;
    private readonly MenuBarViewModel _menuBar;
    private readonly ObservableCollection<RecentProjectItem> _items = [];
    private readonly RecentProjectsFeed _feed;
    private readonly MainViewModel? _owner;
    private readonly CompositeDisposable _subscriptions = [];
    private readonly HashSet<string> _removing = new(StringComparer.Ordinal);
    // The loaded projects' files, as spelled and as resolved, so that marking the entries reads nothing from disk.
    private readonly HashSet<string> _loadedFiles = new(StringComparer.Ordinal);
    private readonly HashSet<string> _loadedCanonicalFiles = new(StringComparer.Ordinal);
    private readonly Dictionary<RecentProjectItem, IDisposable> _watchedItems = [];
    private bool _reconcileQueued;
    private bool _syncingSelection;
    // The newest selection made in the list, and whether its request is still under way. While it is, the list keeps
    // showing what was clicked instead of what is active, so a second click does not flicker back.
    private long _latestRequest;
    private bool _latestRequestPending;
    // The project the newest selection in the list asks for, while it is under way; it becomes active from the list.
    private string? _requestedFile;
    // The session whose pane state is current, and whether the state is being put back for it.
    private ProjectSession? _paneSession;
    private bool _restoringPane;
    private bool _disposed;
    // Set while the list of a window writes the setting. Used on the UI thread.
    private static bool s_keepsLastUsed;

    // owner is the window's view model, whose account lists the hosted repositories; null lists none.
    internal ProjectListViewModel(
        ProjectService projectService, ViewConfig viewConfig, MenuBarViewModel menuBar, MainViewModel? owner = null)
    {
        _projectService = projectService;
        _viewConfig = viewConfig;
        _menuBar = menuBar;
        Items = new ReadOnlyObservableCollection<RecentProjectItem>(_items);
        _feed = new RecentProjectsFeed(_items, ThumbnailDecodeWidth, keepsPlaces: true);
        _owner = owner;
        OpenHostedRepositoryAsync = (window, repositoryId) => owner is null
            ? Task.CompletedTask
            : owner.RepositoryClone.OpenAsync(window, new RepositoryOpenRequest(repositoryId, null));

        // The pane of another window is no change for this one. One that no window made, as settings sync brings it, is.
        IsExpanded = viewConfig.IsProjectListExpanded.GetObservable()
            .Where(static _ => !s_keepsLastUsed)
            .ToReactiveProperty()
            .AddTo(_subscriptions);
        // The setting follows the pane, so it is the state last used in any window. A change while a project is active is
        // that project's own, too.
        IsExpanded.Skip(1)
            .Subscribe(value =>
            {
                KeepLastUsed(viewConfig, value);
                if (!_restoringPane && _paneSession?.FilePath is { } file)
                    ProjectViewState.SaveProjectListExpanded(file, value);
            })
            .AddTo(_subscriptions);

        // Before the start screen hears of the project, so the pane comes in as the project had it rather than as
        // the project before it had it.
        projectService.Sessions.ActiveSession
            .Subscribe(RestorePane)
            .AddTo(_subscriptions);

        // The start screen stands for "no project": it shows while none is loaded, and while none is active after
        // the active one was closed. A switch also leaves none active for a moment, between deactivating one session
        // and activating the next, and the start screen must not flash up then. Only a switch deactivates a session,
        // and it says so before the session stops being active; whatever the switch commits last ends the wait.
        var awaitingActivation = new ReactivePropertySlim<bool>().AddTo(_subscriptions);
        projectService.ClosingPreparing += OnClosingPreparing;
        projectService.TransitionCommitted += OnTransitionCommitted;
        projectService.TransitionEnded += OnTransitionEnded;
        _subscriptions.Add(Disposable.Create(() =>
        {
            projectService.ClosingPreparing -= OnClosingPreparing;
            projectService.TransitionCommitted -= OnTransitionCommitted;
            projectService.TransitionEnded -= OnTransitionEnded;
        }));
        ShowsStartScreen = projectService.Sessions.ActiveSession
            .CombineLatest(awaitingActivation, (active, awaiting) => active is null && !awaiting)
            .ToReadOnlyReactivePropertySlim(projectService.Sessions.ActiveSession.Value is null)
            .AddTo(_subscriptions);

        // In a narrow window the pane steps aside and opens only as an overlay, which is not kept: it closes when the
        // window widens or narrows again and when the start screen comes.
        IsNarrow = new ReactivePropertySlim<bool>().AddTo(_subscriptions);
        IsOverlayOpen = new ReactivePropertySlim<bool>().AddTo(_subscriptions);
        IsNarrow.Subscribe(_ => IsOverlayOpen.Value = false).AddTo(_subscriptions);
        ShowsStartScreen.Where(startScreen => startScreen)
            .Subscribe(_ => IsOverlayOpen.Value = false)
            .AddTo(_subscriptions);

        WindowWidth = new ReactivePropertySlim<double>(double.PositiveInfinity).AddTo(_subscriptions);
        PaneWidth = viewConfig.ProjectListWidth.GetObservable()
            .CombineLatest(WindowWidth, (width, _) => CoercePaneWidth(width))
            .ToReadOnlyReactivePropertySlim(CoercePaneWidth(viewConfig.ProjectListWidth.Value))
            .AddTo(_subscriptions);

        // The start screen lists the projects itself, so the pane steps aside while it shows, whatever was chosen.
        ShowsPane = IsExpanded
            .CombineLatest(ShowsStartScreen, IsNarrow, IsOverlayOpen,
                (expanded, startScreen, narrow, overlay) => !startScreen && (narrow ? overlay : expanded))
            .ToReadOnlyReactivePropertySlim(IsExpanded.Value && !ShowsStartScreen.Value)
            .AddTo(_subscriptions);

        Task OnClosingPreparing(ProjectService.ProjectCloseContext context, CancellationToken _)
        {
            if (context.Kind == ProjectService.ProjectCloseKind.Deactivate)
                awaitingActivation.Value = true;
            // The active project leaving records the state it leaves the pane in, also when it was never toggled.
            if (ReferenceEquals(context.Session, _paneSession) && context.Session.FilePath is { } file)
                ProjectViewState.SaveProjectListExpanded(file, IsExpanded.Value);
            return Task.CompletedTask;
        }

        // A switch that fails after deactivating can end with nothing active and no commit to say so.
        void OnTransitionEnded()
        {
            if (Dispatcher.UIThread.CheckAccess())
                awaitingActivation.Value = false;
            else
                Dispatcher.UIThread.Post(() =>
                {
                    if (!_disposed)
                        awaitingActivation.Value = false;
                });
        }

        void OnTransitionCommitted(ProjectService.ProjectTransitionCommit commit)
        {
            awaitingActivation.Value = commit.Change == ProjectService.ProjectSessionChange.Deactivated;
        }

        SelectedItem = new ReactivePropertySlim<RecentProjectItem?>().AddTo(_subscriptions);
        SelectedItem.Skip(1)
            .Subscribe(OnSelectedItemChanged)
            .AddTo(_subscriptions);
        projectService.Sessions.ActiveSession
            .Subscribe(_ =>
            {
                if (!_latestRequestPending)
                    SyncSelection();
            })
            .AddTo(_subscriptions);

        viewConfig.RecentProjects.CollectionChanged += OnRecentProjectsChanged;
        _subscriptions.Add(Disposable.Create(() => viewConfig.RecentProjects.CollectionChanged -= OnRecentProjectsChanged));
        // An entry shows whether its project is loaded, by path: loading, closing and unloading an idle project
        // change it.
        ((INotifyCollectionChanged)projectService.Sessions.Sessions).CollectionChanged += OnLoadedProjectsChanged;
        _items.CollectionChanged += OnItemsChanged;
        _subscriptions.Add(Disposable.Create(() =>
        {
            ((INotifyCollectionChanged)projectService.Sessions.Sessions).CollectionChanged -= OnLoadedProjectsChanged;
            _items.CollectionChanged -= OnItemsChanged;
        }));
        _feed.Bind(viewConfig, owner);
        SyncSelection();
        UpdateLoaded();
    }

    public ReadOnlyObservableCollection<RecentProjectItem> Items { get; }

    // Raised when a hosted repository that is not cloned yet is selected; the view opens it as the start screen does.
    internal event Action<RecentProjectItem>? HostedRepositorySelected;

    internal RecentProjectsFeed Feed => _feed;

    // Opens a hosted repository that is not cloned yet, as the start screen does. Tests stand in for it.
    internal Func<Avalonia.Controls.Window, Guid, Task> OpenHostedRepositoryAsync { get; set; }

    // The entry of the project the editor shows, or the one just selected while it is being shown.
    public ReactivePropertySlim<RecentProjectItem?> SelectedItem { get; }

    // Whether the pane is open. Closed, it takes no room at all. The active project remembers it in its view state
    // and the setting keeps it as last used, across runs and for the windows that open after this one.
    public ReactiveProperty<bool> IsExpanded { get; }

    private static void KeepLastUsed(ViewConfig viewConfig, bool value)
    {
        s_keepsLastUsed = true;
        try
        {
            viewConfig.IsProjectListExpanded.Value = value;
        }
        finally
        {
            s_keepsLastUsed = false;
        }
    }

    public ReadOnlyReactivePropertySlim<bool> ShowsStartScreen { get; }

    // Whether the pane shows now: as IsExpanded keeps it, except beside the start screen, where it never does, and in
    // a narrow window, where it shows only as an overlay.
    public ReadOnlyReactivePropertySlim<bool> ShowsPane { get; }

    // The list's width before it is ever dragged; its divider adds a pixel.
    internal const double DefaultPaneWidth = 256;

    // The narrowest and the widest a drag makes the list. At the narrowest a project's name still reads beside its
    // picture.
    internal const double MinPaneWidth = 180;
    internal const double MaxPaneWidth = 512;

    // A drag that asks for less than this closes the pane instead of leaving a sliver of it.
    internal const double CollapseWidth = MinPaneWidth / 2;

    // What the pane leaves the editor beside it: narrower, its library, player and properties no longer sit side by
    // side comfortably.
    private const double EditorMinWidth = 768;

    // What an overlay leaves of the editor beside it, to click on to close it.
    private const double OverlayMargin = 48;

    // Narrower than this, a window hides the pane, whatever IsExpanded keeps: beside the pane at its default width
    // the editor would get less than EditorMinWidth. 1024 px is also the narrowest common laptop screen, which then
    // keeps the pane.
    internal const double AutoHideWidth = 1024;

    // Whether the window is narrower than AutoHideWidth; the window's view tells.
    public ReactivePropertySlim<bool> IsNarrow { get; }

    // How wide the window is; the window's view tells. Without a window, nothing limits the pane but its own range.
    public ReactivePropertySlim<double> WindowWidth { get; }

    // How wide the list shows, without its divider: as last dragged, within what the window leaves for it. The
    // setting keeps the dragged width meanwhile, so the list is as wide again once the window is.
    public ReadOnlyReactivePropertySlim<double> PaneWidth { get; }

    // The width nearest to the one asked for that the list can take in this window. Beside the editor it leaves the
    // editor EditorMinWidth; over the editor, as in a narrow window, it takes no room from it.
    internal double CoercePaneWidth(double width)
    {
        if (!double.IsFinite(width))
            return DefaultPaneWidth;

        double window = WindowWidth.Value;
        double room = window - (window < AutoHideWidth ? OverlayMargin : EditorMinWidth);
        return Math.Clamp(width, MinPaneWidth, Math.Clamp(room, MinPaneWidth, MaxPaneWidth));
    }

    // Keeps the width a drag ended at.
    internal void SetPaneWidth(double width) => _viewConfig.ProjectListWidth.Value = CoercePaneWidth(width);

    // Closes the pane as the title-bar toggle would: the overlay in a narrow window, otherwise the pane itself.
    internal void Close()
    {
        if (IsNarrow.Value)
            IsOverlayOpen.Value = false;
        else
            IsExpanded.Value = false;
    }

    // Whether the pane is open over the editor, in a narrow window. It leaves IsExpanded, and so what is remembered
    // for the project and as last used, as it is.
    public ReactivePropertySlim<bool> IsOverlayOpen { get; }

    // What the title-bar toggle does: in a narrow window it opens or closes the overlay, otherwise the pane.
    internal void Toggle()
    {
        if (IsNarrow.Value)
            IsOverlayOpen.Value = !IsOverlayOpen.Value;
        else
            IsExpanded.Value = !IsExpanded.Value;
    }

    internal Task CreateNewProjectAsync() => _menuBar.CreateNewProject.ExecuteAsync();

    internal Task OpenProjectAsync() => _menuBar.OpenProject.ExecuteAsync();

    // Whether the project of the entry is loaded now; a hosted repository not cloned yet never is.
    internal bool IsLoaded(RecentProjectItem item)
        => !item.IsRemoteOnly && _projectService.Sessions.Find(item.FullName) is not null;

    // Shows the project of the entry, as selecting it does.
    internal void Open(RecentProjectItem item)
    {
        if (ReferenceEquals(SelectedItem.Value, item))
            OnSelectedItemChanged(item);
        else
            SelectedItem.Value = item;
    }

    // Renames the project of the entry on disk (including its own folder when it has one).
    internal Task RenameAsync(RecentProjectItem item)
    {
        if (_owner is not { } owner || item.IsRemoteOnly)
            return Task.CompletedTask;

        return owner.ProjectDiskRename.RenameAsync(item.FullName);
    }

    // Deletes the project of the entry from disk, for the sidebar and the start screen, after asking. A loaded project
    // is closed first, once the deletion is confirmed, discarding its unsaved edits; a vetoed close deletes nothing.
    internal Task DeleteFromDiskAsync(RecentProjectItem item)
    {
        if (_owner is not { } owner || item.IsRemoteOnly)
            return Task.CompletedTask;

        return IsLoaded(item)
            ? owner.ProjectDiskDeletion.DeleteAsync(item.FullName, () => CloseForDeletionAsync(item))
            : owner.ProjectDiskDeletion.DeleteAsync(item.FullName);
    }

