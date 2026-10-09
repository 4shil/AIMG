using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Beutl.AgentHost;
using Beutl.Agents;
using Beutl.Editor.Components.AgentTab;
#if DEBUG
using Avalonia.Diagnostics;
#endif
using Avalonia.Input.Platform;
using Avalonia.Markup.Xaml;
using Avalonia.Platform;
using Avalonia.Styling;
using Avalonia.Threading;
using Beutl.Api;
using Beutl.Api.Services;
using Beutl.Api.Services.SettingsSync;
using Beutl.Configuration;
using Beutl.Controls;
using Beutl.Controls.NativeContextMenu;
using Beutl.Controls.PropertyEditors;
using Beutl.Controls.Styling;
using Beutl.Editor.Components.FileBrowserTab.Services;
using Beutl.Editor.Components.Helpers;
using Beutl.Editor.Components.PropertyEditors.Services;
using Beutl.Editor.VersionControl;
using Beutl.Graphics.Backend;
using Beutl.Helpers;
using Beutl.Html;
using Beutl.Logging;
using Beutl.Media.Decoding;
using Beutl.NodeGraph.Composition;
using Beutl.NodeGraph.Nodes;
using Beutl.Pages;
using Beutl.Pages.SettingsPages;
using Beutl.RuntimeComponents;
using Beutl.Services;
using Beutl.Services.PrimitiveImpls;
using Beutl.Services.StartupTasks;
using Beutl.Services.Tutorials;
using Beutl.ViewModels;
using Beutl.Views;
using FluentAvalonia.Core;
using FluentAvalonia.Styling;
using Microsoft.Extensions.Logging;
using Reactive.Bindings;
using LibraryService = Beutl.Services.LibraryService;

namespace Beutl;

public sealed class App : Application
{
    private static readonly ILogger s_logger = Log.CreateLogger<App>();
    private FluentAvaloniaTheme? _theme;
    private ThemeService? _themeService;
    private AppIconService? _appIconService;
    private AppRuntime? _runtime;
    private MainWindows? _windows;
    // Of the first window, until that window is made.
    private MainViewModel? _firstViewModel;
    private Media.FontWatcher? _fontWatcher;
    private readonly LibraryService _libraryService = new();
    private readonly ObjectTemplateService _objectTemplateService;
    private readonly ITutorialService _tutorialService;
    private readonly GlobalConfiguration _configuration;
    private readonly Media.FontManager _fonts;
    private readonly DecoderRegistry _decoders;
    // The software that is installed while Beutl runs, such as the browser that draws HTML clips.
    private readonly RuntimeComponentManager _components = new();
    private readonly RuntimeComponentNotifier _componentNotifier;
    private readonly ExtensionComponentRecorder _componentRecorder;
    // Those of the application, which show in the window used last. Each main window has its own.
    private readonly INotificationService _notifications;
    private readonly AppUpdateController _appUpdateController;
    private readonly ColorPaletteService _colorPalettes = new(Preferences.Default, Preferences.DefaultStore.CanSave);
    private readonly EditorServiceRegistry _appServices;
    private readonly SharedMediaFolderService _sharedMediaFolderService;
    private readonly SharedMediaRepositoryService _sharedMediaRepositoryService;
    private readonly string _sessionId;
    private ProxyMediaServices? _proxyMediaServices;
    private Startup? _startUp;
    private LoadSideloadExtensionTask? _sideloadExtensionTask;
    private readonly SemaphoreSlim _beutlLinkGate = new(1, 1);
    private readonly CancellationTokenSource _activationCts = new();

    public App() : this(new GlobalConfiguration(), string.Empty)
    {
    }

    internal App(GlobalConfiguration configuration, string sessionId)
    {
        _configuration = configuration;
        _notifications = new NotificationService(new NotificationServiceHandler(() => _windows?.FindLastUsedView()));
        _tutorialService = new TutorialServiceHandler(configuration.TutorialConfig, () => _runtime?.LastUsedWindow);
        _appUpdateController = new AppUpdateController(configuration.UpdateConfig, _notifications, () => _runtime);
        _componentNotifier = new RuntimeComponentNotifier(_components, _notifications);
        _componentRecorder = new ExtensionComponentRecorder(_components, BeutlEnvironment.GetHomeDirectoryPath());
        _components.Register(new NodeComponent());
        _decoders = new DecoderRegistry(configuration.ExtensionConfig)
        {
            // HTML clips are drawn by CEF in a worker. It is downloaded without asking when a page first needs it. The preview goes on
            // drawing meanwhile, and the renders that write their output wait for it.
            HtmlPages = new CefHtmlPageProvider(new BackgroundCefInstallPolicy(_components.Register(new CefComponent()))),
        };
        _components.Installed += installer =>
        {
            if (installer.Component.Refresh == RuntimeComponentRefresh.Media)
                _decoders.Invalidate();
        };
        _fonts = new Media.FontManager(configuration.FontConfig);
        _objectTemplateService = new ObjectTemplateService(new SceneRenderServices(_fonts, _decoders, configuration.EditorConfig, configuration.ProxyStoreConfig));
        _sessionId = sessionId;
        var gitInstallation = new GitInstallationLocator(configuration.VersionControlConfig);
        _sharedMediaFolderService = new SharedMediaFolderService(
            configuration.EditorConfig,
            gitInstallation);
        _sharedMediaRepositoryService = new SharedMediaRepositoryService(gitInstallation);
        _appServices = new EditorServiceRegistry()
            .Add(() => _configuration)
            .Add(() => _fonts)
            .Add(() => _decoders)
            .Add(() => _components)
            .Add(() => _componentNotifier)
            .Add(() => _notifications)
            .Add(() => _sharedMediaFolderService)
            .Add(() => _sharedMediaRepositoryService)
            .AddOwned<IAgentNotificationSoundPlayer>(() => new AgentNotificationSoundPlayer())
            .Add(() => _appUpdateController)
            .Add(() => _libraryService)
            .Add(() => _objectTemplateService)
            .AddOwned(() => new FileThumbnailService(_decoders, _objectTemplateService))
            .Add<ITutorialService>(() => _tutorialService)
            .Add(() => _colorPalettes)
            .Add<ProxyMediaServices>(() => _proxyMediaServices)
            // Created with the runtime's API application, for the Account settings page and the Settings dialog.
            .Add<SettingsSyncService>(() => _runtime?.SettingsSync)
            // Lets the mobile app control this desktop; the Account settings and the mobile preview reach it.
            .Add<RemoteControlService>(() => _runtime?.RemoteControl)
            // For what needs the application and is not made by it, such as the Restart button of the extensions.
            .Add(() => _runtime);
    }

    public override void Initialize()
    {
        using Activity? activity = Telemetry.StartActivity("App.Initialize");

        GlobalConfiguration config = _configuration;
        ViewConfig view = config.ViewConfig;

        // Beutl's own motion reads the setting where it runs (UiMotion.IsReduced); FluentAvalonia has one switch.
        view.ReduceMotion.GetObservable().Subscribe(reduced => FAUISettings.SetAnimationsEnabledAtAppLevel(!reduced));

        GraphicsContextFactory.SelectGpuByName(config.GraphicsConfig.SelectedGpuName.Value);

        AvaloniaXamlLoader.Load(this);
#if DEBUG
        this.AttachDeveloperTools();
#endif
        // Before the first window opens, so that it opens with its icon. The OS integrations wait for ThemeService's
        // first apply below.
        _appIconService = new AppIconService(this, view, AppIconPlatformIntegrations.ForCurrentOS());
        _appIconService.Start();
        RegisterBundledEngineFonts(_fonts);
        MainViewModel first = GetFirstViewModel();
        _startUp = GetRuntime().RunStartupTasks(first);
        GetWindows().Start(first);
        _sideloadExtensionTask = _startUp.GetTask<LoadSideloadExtensionTask>();
        _startUp.WaitAll().ContinueWith(_ => _startUp = null);
        ApplyDockStringOverrides();

        _theme = (FluentAvaloniaTheme)Styles[0];

        activity?.AddEvent(new ActivityEvent("Xaml_Loaded"));

        _themeService = new ThemeService(_theme!, view, new ExtensionContext(_appServices));
        _themeService.Start();

        if (!OperatingSystem.IsWindows())
        {
            _theme.RemoveRange(1, _theme.Count - 1);
        }
    }

    // The same fonts and order as the UI, shared with the standalone MCP server (Beutl.AgentToolkit).
    internal static void RegisterBundledEngineFonts(Media.FontManager fonts)
    {
        Media.BundledFonts.Apply(fonts, CultureInfo.CurrentUICulture);
    }

    private void ApplyDockStringOverrides()
    {
        Resources["ToolChromeControlFloatString"] = DockStrings.ToolChromeControlFloatString;
        Resources["ToolChromeControlDockString"] = DockStrings.ToolChromeControlDockString;
        Resources["ToolChromeControlAutoHideString"] = DockStrings.ToolChromeControlAutoHideString;
        Resources["ToolChromeControlCloseString"] = DockStrings.ToolChromeControlCloseString;

        Resources["ToolTabStripItemFloatString"] = DockStrings.ToolTabStripItemFloatString;
        Resources["ToolTabStripItemFloatAllString"] = DockStrings.ToolTabStripItemFloatAllString;
        Resources["ToolTabStripItemDockString"] = DockStrings.ToolTabStripItemDockString;
        Resources["ToolTabStripItemAutoHideString"] = DockStrings.ToolTabStripItemAutoHideString;
        Resources["ToolTabStripItemCloseString"] = DockStrings.ToolTabStripItemCloseString;

        Resources["ToolPinItemControlFloatString"] = DockStrings.ToolPinItemControlFloatString;
        Resources["ToolPinItemControlShowString"] = DockStrings.ToolPinItemControlShowString;
        Resources["ToolPinItemControlCloseString"] = DockStrings.ToolPinItemControlCloseString;

        Resources["DragPreviewControlFloatString"] = DockStrings.DragPreviewControlFloatString;
    }

    public override void RegisterServices()
    {
        using Activity? activity = Telemetry.StartActivity("App.RegisterServices");

        base.RegisterServices();

        UiExceptionBoundary.Install(Dispatcher.UIThread, _notifications);
        RegisterProcessServices(_libraryService, GetContextCommandManager, () =>
        {
            try
            {
                _proxyMediaServices = new ProxyMediaServices(_configuration, _notifications, _decoders);
            }
            catch (Exception ex)
            {
                s_logger.LogWarning(ex, "Proxy media services failed to initialize.");
            }

            // Making the view model of the first main window is slow too.
            _ = GetFirstViewModel();
            if (ApplicationLifetime is IControlledApplicationLifetime lifetime)
                GetRuntime().RegisterExitHandler(lifetime);
        });
    }

    // The process-wide hooks and registrations that the app and the UI tests share.
