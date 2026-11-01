using System.Collections.ObjectModel;
using System.Reactive.Linq;
using Avalonia.Threading;
using Beutl.AgentHost;
using Beutl.Api;
using Beutl.Api.Services;
using Beutl.Api.Services.SettingsSync;
using Beutl.Configuration;
using Beutl.Editor;
using Beutl.Editor.Components.AgentTab;
using Beutl.Editor.Components.VersionControl.ViewModels;
using Beutl.Editor.Services.Captions;
using Beutl.Editor.VersionControl;
using Beutl.Logging;
using Beutl.Media.Decoding;
using Beutl.RuntimeComponents;
using Beutl.Services;
using Beutl.Services.PrimitiveImpls;
using Beutl.ViewModels.ExtensionsPages;
using Beutl.Views;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Reactive.Bindings;

namespace Beutl.ViewModels;

public sealed partial class MainViewModel : BasePageViewModel
{
    // What Beutl runs once per process, which its main windows share. This view model owns what belongs to one window.
    private readonly AppRuntime _app;
    internal readonly BeutlApiApplication _beutlClients;
    private readonly ObjectTemplateService _objectTemplateService;
    // Those of the application. What is made for this window gets Services.
    internal IServiceProvider AppServices => _app.AppServices;
    // The same, with the notifications of this window.
    internal IServiceProvider Services { get; }
    internal GlobalConfiguration Configuration => _app.Configuration;
    internal string SessionId => _app.SessionId;
    internal RunningOutputsExitPrompt ExitPrompt { get; }
    // What this window has on the ledger of the loaded projects: its services, and the registry of its projects unless
    // others share it.
    private readonly IDisposable _ledgerEntries;
    private readonly ProjectService _projectService;
    private readonly EditorService _editorService;
    private readonly VersionControlCoordinators _versionControl;
    // Unloads the projects in the background that have been idle for the time the settings give.
    private readonly ProjectIdleUnloader _idleUnloader;
    internal CaptionDocumentSerializer CaptionSerializer => _app.CaptionCatalog.Serializer;
    private readonly AgentHostEndpoint _agentHostEndpoint;
    private readonly BeutlAgentWorkspaceHost _agentWorkspaceHost;
    private readonly ILogger _logger = Log.CreateLogger<MainViewModel>();
    private readonly object _disposeGate = new();
    private Task? _disposeTask;
    private Task<bool>? _closeForShutdownTask;

    public MainViewModel(IServiceProvider appServices, string sessionId)
        : this(appServices, sessionId, null)
    {
    }

    internal MainViewModel(
        IServiceProvider appServices,
        string sessionId,
        Action<BeutlApiApplication>? shutdownHandoff,
        Func<TimeSpan, Task>? waitForPackageInstallerIdle = null)
        : this(new AppRuntime(appServices, sessionId, shutdownHandoff, waitForPackageInstallerIdle))
    {
    }

    // app can be the runtime of other windows too, and this window has its own projects on the ledger of them all. The
    // constructors above make a runtime for this window alone.
    internal MainViewModel(AppRuntime app)
    {
        _app = app;
        _beutlClients = app.ApiApplication;
        _objectTemplateService = AppServices.GetRequiredService<ObjectTemplateService>();
        // Composition root: own the editor-session services here and thread the instances
        // down to child view models and services.
        var sessions = new ProjectSessionRegistry(app.LoadedProjects);
        var notifications = new WindowNotificationService(
            () => _editorService?.Window, AppServices.GetRequiredService<INotificationService>());
        Services = new MainWindowServices(AppServices, notifications);
        _editorService = new EditorService(ExtensionProvider, Services, sessions);
        _projectService = new ProjectService(Configuration.ViewConfig, AppServices.GetRequiredService<Beutl.Media.FontManager>(),
            notifications, _editorService)
        {
            SharedMediaFolders = AppServices.GetService<SharedMediaFolderService>(),
        };
        IDisposable services = sessions.AddServices(_projectService, _editorService);
        _ledgerEntries = new CompositeDisposable(services, sessions);
        _editorService.ProjectFonts = _projectService.GetFonts;
        _editorService.ActivateLoadedProject = async project => project.Uri is { IsFile: true } uri
            && await _projectService.EnsureSessionAsync(uri.LocalPath) is { } session
            && ReferenceEquals(session.Project, project);
        // A scene in a window of its own waits through a transition for its tab, which can come back, and is gone after one.
        _editorService.IsTransitionUnderWay = () => _projectService.CurrentTransition is not null;
        _projectService.TransitionEnded += () => _editorService.RefreshDetachedScenes(settled: true);
        DecoderRegistry decoders = AppServices.GetRequiredService<DecoderRegistry>();
        // Each loaded project has its own asset host and palettes, in its workspace.
        _editorService.ProjectAssetsFactory = workspace => new ProjectAssetCoordinator(_projectService, workspace, decoders);
        // One coordinator per loaded project, each tracking its own repository.
        _versionControl = new VersionControlCoordinators(_projectService, _editorService);
        ExitPrompt = new RunningOutputsExitPrompt(_editorService);
        _editorService.PlaybackStarted = app.PauseOtherWindows;
        _editorService.FrameCacheBudget = app.FrameCacheBudget;
        _ = new ProjectThumbnailService(_projectService, _editorService, _versionControl);
        _editorService.ApiApplication = _beutlClients;
        _agentHostEndpoint = new AgentHostEndpoint(_projectService, _editorService, _app.SessionId);
        _editorService.AgentHost = _agentHostEndpoint;
        _editorService.BrowserSettingsHost = new BrowserSettingsHost(CreateSettingsDialog);
        _editorService.StorageProviders = new Beutl.Editor.Components.FileBrowserTab.FileBrowserStorageProviderRegistry(
            new BeutlStorageProvider(notifications, _beutlClients, CreateSettingsDialog));
        string beutlHome = Path.GetFullPath(BeutlEnvironment.GetHomeDirectoryPath());
        var agentWorkspaceHost = _agentWorkspaceHost = new BeutlAgentWorkspaceHost(
            app.AgentRuntimeManager, _agentHostEndpoint, Configuration.AiAgentConfig, beutlHome, CreateSettingsDialog,
            AppServices.GetService<IAgentNotificationSoundPlayer>());
        _editorService.AgentWorkspaceHost = agentWorkspaceHost;
        // An agent thread works on the project file its tab was opened for, which keys that project's session.
        agentWorkspaceHost.ThreadSessions.BeginProjectActivity =
            projectFile => _editorService.ActivityOfFile(projectFile).Begin(SessionActivityKind.AgentThread);
        // Once that project is no longer loaded in this window, because it was closed, moved to another window or renamed,
        // its running turns stop, as they do when the window closes. A version-control restore reopens it in the same
        // transition, so its turns go on.
        _projectService.TransitionEnded += () => Dispatcher.UIThread.Post(() =>
            _editorService.AgentWorkspaceHost?.ThreadSessions.StopTurnsOfProjectsNotLoaded(
                file => _projectService.Sessions.Find(file) is not null, AgentStrings.TurnStoppedProjectLeft));

        RepositoryClone = new RepositoryCloneWorkflow(_beutlClients, _projectService, _versionControl, Configuration);
        // What the user picks of a scene in a window of its own brings that window to the front.
        Commands = new WindowCommands(window: this, main: this, _editorService.SelectedTabItem, _editorService.ShowTabItem);
        ProjectDiskDeletion = new ProjectDiskDeletion(_projectService, _editorService);
        ProjectDiskRename = new ProjectDiskRename(_projectService, _editorService);
        SceneDiskRename = new SceneDiskRename(_projectService, _editorService);

        IsProjectOpened = _projectService.IsOpened;
        NameOfOpenProject = _projectService.CurrentProject.Select(v =>
                v is { Uri.LocalPath: { } path } ? Path.GetFileName(path) : null)
            .ToReadOnlyReactivePropertySlim();
        WindowTitle = NameOfOpenProject.Select(v => string.IsNullOrWhiteSpace(v) ? "AIMG" : $"AIMG - {v}")
            .ToReadOnlyReactivePropertySlim("AIMG");
        TitleBreadcrumbBar = new TitleBreadcrumbBarViewModel(this, _editorService);
        TitleBarBranch = new TitleBarBranchViewModel(notifications,
            _editorService.ProjectVersionControlService,
            _versionControl.IsGitAvailable,
            _versionControl,
            _beutlClients);
        Status = new TitleBarStatusViewModel(
            IsRunningStartupTasks,
            _editorService,
            _agentHostEndpoint,
            _beutlClients.AuthenticatedUser,
            AppServices.GetRequiredService<AppUpdateController>().Status,
            AppServices.GetRequiredService<AppUpdateController>().ShowDialog,
            agentWorkspaceHost.ThreadSessions.RunningCount,
            AppServices.GetRequiredService<RuntimeComponentManager>(),
            CreateSettingsDialog);

        EditorHost = new EditorHostViewModel(_projectService, _editorService);
        _idleUnloader = new ProjectIdleUnloader(
            _projectService,
            _editorService,
            Configuration.EditorConfig,
            sweepInterval: ProjectIdleUnloader.DefaultSweepInterval);
        ProjectList = new ProjectListViewModel(_projectService, Configuration.ViewConfig, MenuBar, this);
        ChatToMotion = new ChatToMotionViewModel(this);
        _editorService.IsProjectListExpanded = ProjectList.IsExpanded;

        app.AddWindow(this);
    }

    public bool IsDebuggerAttached { get; } = Debugger.IsAttached;

    public ReactivePropertySlim<bool> IsRunningStartupTasks => _app.IsRunningStartupTasks;

    public ReadOnlyReactivePropertySlim<string?> NameOfOpenProject { get; }

    public ReadOnlyReactivePropertySlim<string> WindowTitle { get; }

    public TitleBreadcrumbBarViewModel TitleBreadcrumbBar { get; }

    internal TitleBarBranchViewModel TitleBarBranch { get; }

    public TitleBarStatusViewModel Status { get; }

    public EditorHostViewModel EditorHost { get; }

    public ProjectListViewModel ProjectList { get; }

    public ChatToMotionViewModel ChatToMotion { get; }

