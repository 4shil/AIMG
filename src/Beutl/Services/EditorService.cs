using System.Diagnostics.CodeAnalysis;
using Avalonia.Threading;
using Beutl.Api.Services;
using Beutl.Configuration;
using Beutl.Editor;
using Beutl.Editor.Components.Helpers;
using Beutl.Editor.VersionControl;
using Beutl.Logging;
using Beutl.ProjectSystem;
using Beutl.Serialization;
using Beutl.Services;
using Beutl.ViewModels;
using Beutl.ViewModels.Dock;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Reactive.Bindings;

namespace Beutl.Services;

public sealed partial class EditorService
    : Beutl.Editor.Services.IEditorFileUsage,
        IProjectFileWriteAdmissionHost,
        IEditorWindowHost
{
    public bool IsFileInUse(string path, bool isDirectory) => IsAnyFileInUse([(path, isDirectory)]);

    // Looks at every loaded project and every editor, whether its project is active or in the background, in this
    // window or another one. The objects are walked once and each folder is listed once, however many files are asked
    // about.
    public bool IsAnyFileInUse(IReadOnlyCollection<(string Path, bool IsDirectory)> files)
    {
        Dispatcher.UIThread.VerifyAccess();
        if (files.Count == 0) return false;

        FilePathComparison.ResolutionContext paths = FilePathComparison.CreateResolutionContext();
        var exactFiles = new HashSet<string>(StringComparer.Ordinal);
        var folders = new List<string>();
        foreach ((string path, bool isDirectory) in files)
        {
            string canonicalPath = paths.ResolveCanonicalPath(path);
            if (isDirectory)
                folders.Add(canonicalPath);
            else
                exactFiles.Add(canonicalPath);
        }

        IEnumerable<CoreObject> roots = EditorsOfEveryWindow.SelectMany(editors => editors.AllTabItems)
            .Select(item => item.Context.Value?.Object)
            .OfType<CoreObject>();
        foreach (Project project in _sessions.Sessions.Select(session => session.Project)
                     .Concat(_sessions.Ledger.GetProjectsOfOthers(_sessions)))
        {
            roots = roots.Concat(project.Items).Prepend(project);
        }

        var filesFree = new HashSet<string>(StringComparer.Ordinal);
        // An open scene is also a project item.
        return roots.Distinct<CoreObject>(ReferenceEqualityComparer.Instance)
            .Any(root => CoreSerializer.Visit(root, visit => FileSourceFiles.EnumerateReferencedPaths(visit.Value).Any(Matches)));

        bool Matches(string file)
        {
            if (!filesFree.Add(file)) return false;

            string canonicalFile = paths.ResolveCanonicalPath(file);
            return exactFiles.Contains(canonicalFile)
                   || folders.Exists(folder => FilePathComparison.IsSameOrDescendantCanonicalPath(folder, canonicalFile));
        }
    }

    internal Beutl.Editor.Components.WebBrowserTab.IBrowserSettingsHost? BrowserSettingsHost { get; set; }
    internal Beutl.Editor.Components.FileBrowserTab.FileBrowserStorageProviderRegistry? StorageProviders { get; set; }
    // Whether the project list of the window is open, which a dock layout keeps with it; the shell sets it.
    internal IReactiveProperty<bool>? IsProjectListExpanded { get; set; }
    // Told of every editor whose player has started, on the UI thread; the shell sets it.
    internal Action<EditViewModel>? PlaybackStarted { get; set; }

    // Makes the asset host of a project's workspace.
    internal Func<EditorWorkspace, ProjectAssetCoordinator>? ProjectAssetsFactory { get; set; }

    // The asset host of the active project.
    internal ProjectAssetCoordinator? ProjectAssets => ActiveWorkspace.Value.ProjectAssets;
    internal Beutl.Editor.Components.AgentTab.IAgentWorkspaceHost? AgentWorkspaceHost { get; set; }
    // The live MCP endpoint of the window.
    internal Beutl.AgentHost.AgentHostEndpoint? AgentHost { get; set; }
    internal Beutl.Api.BeutlApiApplication? ApiApplication { get; set; }
    internal Task<bool> ExtensionStartupRestrictedMode { get; set; } = Task.FromResult(false);
    // The main window that shows the editors. Null before it is made, once it has closed or is about to while other windows
    // stay, and for a test without one.
    internal Avalonia.Controls.Window? Window
    {
        get;
        set
        {
            IsWindowClosed = value is null && (IsWindowClosed || field is not null);
            field = value;
        }
    }

    internal bool IsWindowClosed { get; private set; }

    Avalonia.Controls.Window? IEditorWindowHost.Window => Window;

    bool IEditorWindowHost.IsWindowClosed => IsWindowClosed;

    private readonly CoreList<EditorTabItem> _tabItems;
    private readonly ILogger _logger = Log.CreateLogger<EditorService>();
    private readonly ExtensionProvider _extensionProvider;
    private readonly Action<Project, Uri> _serializeProject;
    private int _projectItemActivationSuppressionCount;

    internal bool ActivateAddedProjectItems => Volatile.Read(ref _projectItemActivationSuppressionCount) == 0;

    internal IDisposable SuppressProjectItemActivation()
    {
        Dispatcher.UIThread.VerifyAccess();
        _projectItemActivationSuppressionCount++;
        return Disposable.Create(() =>
        {
            Dispatcher.UIThread.VerifyAccess();
            _projectItemActivationSuppressionCount--;
        });
    }

    // The services of the window that shows the editors, or of the application in a test.
    internal IServiceProvider AppServices { get; }

    internal EditorService(
        ExtensionProvider extensionProvider, IServiceProvider appServices, ProjectSessionRegistry sessions)
        : this(
            extensionProvider,
            // The project file alone: the editors that hold edits save their scenes.
            static (project, uri) => CoreSerializer.StoreToUri(project, uri, CoreSerializationMode.Write),
            appServices,
            sessions)
    {
    }

    // sessions are the loaded projects whose editors this service holds: those of its window.
    internal EditorService(
        ExtensionProvider extensionProvider,
        Action<Project, Uri> serializeProject,
        IServiceProvider appServices,
        ProjectSessionRegistry sessions)
    {
        ArgumentNullException.ThrowIfNull(extensionProvider);
        ArgumentNullException.ThrowIfNull(serializeProject);
        ArgumentNullException.ThrowIfNull(appServices);
        ArgumentNullException.ThrowIfNull(sessions);
        AppServices = appServices;

        _extensionProvider = extensionProvider;
        _serializeProject = serializeProject;
        _tabItems = new() { ResetBehavior = ResetBehavior.Remove };
        _sessions = sessions;
        _shellWorkspace = new EditorWorkspace(this, projectFile: null);
        _activeWorkspace = new ReactivePropertySlim<EditorWorkspace>(_shellWorkspace);
        // Follows the active session from the moment it changes, so the open tabs and the workspace that owns them
        // never disagree. The registry can outlive this service, so it holds it only weakly.
        FollowSessions(_sessions, this);
        // The registry can already hold projects this service did not see being loaded, such as the ones loaded
        // before a window makes its services. Their workspaces belong in the ledger as much as a later load's.
        OnSessionsChanged();
        LifecycleActivity = _lifecycleActivity.ToReadOnlyReactivePropertySlim();
        ProjectVersionControlService = _projectVersionControlService.ToReadOnlyReactivePropertySlim();
        HostProjectFileWriteAdmission.RegisterHost(this);
        InitializeSceneWindows();
    }

    // Answers only for contexts in this service's own tabs, open or put aside with an inactive session, read at
    // the moment of the write, so a second EditorService in the process never gates a tab that belongs to this
    // one, and a context whose tab has closed is no longer admitted. A tab is admitted by the workspace of its
    // project, so a write in one project never waits for another.
    IProjectFileWriteAdmission? IProjectFileWriteAdmissionHost.TryGetAdmission(IEditorContext context)
    {
        foreach (EditorTabItem item in _tabItems)
        {
            if (ReferenceEquals(item.Context.Value, context))
                return ActiveWorkspace.Value;
        }

        foreach (EditorWorkspace workspace in Workspaces)
        {
            if (workspace.InactiveTabs is { } tabs && tabs.Items.Any(item => ReferenceEquals(item.Context.Value, context)))
                return workspace;
        }

        return null;
    }

    public ICoreList<EditorTabItem> TabItems => _tabItems;

    internal ExtensionProvider ExtensionProvider => _extensionProvider;

    public IReactiveProperty<EditorTabItem?> SelectedTabItem { get; } = new ReactivePropertySlim<EditorTabItem?>();

    // Whether editor is on the screen: in the main window, as its selected tab, or in a window of its own. Follows the tabs and
    // their contexts, starting with the current answer on subscribe.
    internal IObservable<bool> IsSelectedEditor(IEditorContext editor)
        => SelectedTabItem
            .CombineLatest(_detachedOnScreen, static (selected, detached) => selected is null ? detached : detached.Add(selected))
            .Select(tabs => tabs.IsEmpty
                ? Observable.Return(false)
                : tabs.Select(tab => tab.Context.Select(context => ReferenceEquals(context, editor)))
                    .CombineLatest(static shown => shown.Any(static value => value)))
            .Switch()
            .DistinctUntilChanged();

    // What the version control tracking the active project shows of it.
    internal IReadOnlyReactiveProperty<IProjectVersionControlService?>
        ProjectVersionControlService
    { get; }

    // The version control tracking the active project.
    internal IProjectVersionControlCoordinator? ProjectVersionControlCoordinator => ActiveWorkspace.Value.VersionControl;

    // The fonts a scene editor forks: the fork of its project's session while the project is loaded, else the host's.
    internal Func<Project?, Beutl.Media.FontManager>? ProjectFonts { get; set; }

    internal IProjectVersionControlSession? ProjectVersionControlSession
        => ProjectVersionControlCoordinator as IProjectVersionControlSession;

