using System.Diagnostics.CodeAnalysis;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Beutl.Api;
using Beutl.Editor.Components.Helpers;
using Beutl.Helpers;
using Beutl.Logging;
using Beutl.Services;
using Beutl.Services.SleepPrevention;
using Beutl.ViewModels;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Beutl.Views;

// The main windows on the screen. Every one is made here, on the runtime they share, and the first one is nothing special
// once it is made. This tells the runtime which window the user is in, keeps the lifetime's MainWindow at that one, so that
// code that looks it up finds a window that is open, and brings a window to the front when something is asked for there.
// App has one of these, and a test has one with a lifetime of its own. Used on the UI thread.
internal sealed class MainWindows : IDisposable
{
    private readonly ILogger _logger = Log.CreateLogger<MainWindows>();
    private readonly AppRuntime _runtime;
    private readonly IClassicDesktopStyleApplicationLifetime? _lifetime;
    private readonly Func<Window> _createWindow;
    private readonly Func<SceneWindow> _createSceneWindow;
    private readonly Func<EditorService, IDisposable> _keepAwake;
    private readonly List<MainWindowEntry> _windows = [];
    private readonly TaskCompletionSource _opened = new();
    private readonly IDisposable _openings;

    // The lifetime is null in the previewer, which shows no window. Tests give their own way to make a window and the window of
    // a scene, and to keep the system awake while the outputs of one run.
    public MainWindows(
        AppRuntime runtime,
        IClassicDesktopStyleApplicationLifetime? lifetime,
        Func<Window>? createWindow = null,
        Func<EditorService, IDisposable>? keepAwake = null,
        Func<SceneWindow>? createSceneWindow = null)
    {
        _runtime = runtime;
        _lifetime = lifetime;
        _createWindow = createWindow ?? (static () => OperatingSystem.IsMacOS() ? new MacWindow() : new MainWindow());
        _createSceneWindow = createSceneWindow ?? (static () => new SceneWindow());
        _keepAwake = keepAwake ?? KeepAwakeWhileOutputsRun;
        _runtime.LastUsedWindowChanged += OnLastUsedWindowChanged;
        _runtime.WindowClosed += OnWindowClosed;
        _runtime.LoadedProjects.RequestedElsewhere += OnProjectRequestedElsewhere;
        _runtime.LoadedProjects.ItemRequestedElsewhere += OnItemRequestedElsewhere;
        _runtime.WindowOpener = OpenBeside;
        // Windows of any kind, as the user is in a main window while in one that belongs to it.
        _openings = Window.WindowOpenedEvent.AddClassHandler(typeof(Window), OnAnyWindowOpening);
    }

    // Completes once a main window has opened.
    public Task Opened => _opened.Task;

    // Whether another window would open (AppRuntime.CanOpenWindow).
    public bool CanOpenWindow => _runtime.CanOpenWindow;

    public bool TryOpen([NotNullWhen(true)] out MainViewModel? opened) => TryOpen(null, out opened);

    // Opens another main window, with projects of its own and the start screen, beside the window it is opened from. That is
    // the one used last when nobody says which. False when Beutl is about to exit (AppRuntime.CanOpenWindow), and then nothing
    // is made.
    public bool TryOpen(Window? opener, [NotNullWhen(true)] out MainViewModel? opened)
    {
        Dispatcher.UIThread.VerifyAccess();
        opened = null;
        if (!_runtime.CanOpenWindow)
        {
            _logger.LogInformation("Did not open another window, as Beutl is about to exit.");
            return false;
        }

        opener ??= _runtime.LastUsedWindow is { } lastUsed ? Find(lastUsed) : null;
        MainViewModel viewModel = CreateViewModel();
        try
        {
            Start(viewModel);
            Window window = CreateWindow(viewModel);
            // Instead of the bounds saved last, which it has got with its view model and the first window has too.
            if (opener is not null)
            {
                WindowPlacement.PlaceBeside(
                    window, opener, _windows.Select(static entry => entry.Window).Where(other => other != window));
            }

            window.Show();
        }
        catch
        {
            // Without its window nothing would close it.
            if (Find(viewModel) is { } window)
            {
                window.DataContext = null;
                window.Close();
            }

            viewModel.Dispose();
            throw;
        }

        opened = viewModel;
        return true;
    }

    // What the user asks for in a main window, which is the opener: the window that shows viewModel, and never a tool window
    // of it, which would give the new one its size.
    private MainViewModel? OpenBeside(MainViewModel viewModel)
        => Find(viewModel) is { } opener && TryOpen(opener, out MainViewModel? opened) ? opened : null;

    // The three steps of a main window. App takes them one by one for the first window, between its own: the view model
    // beside the other slow parts of the startup, its start after the startup tasks, and the window once the theme is there.
    // The lifetime then shows it.
    public MainViewModel CreateViewModel() => new(_runtime);

    // What the startup found out for every window, and the window's own live MCP endpoint.
    public void Start(MainViewModel viewModel)
    {
        viewModel.EditorService.ExtensionStartupRestrictedMode = _runtime.ExtensionStartupRestrictedMode;
        viewModel.AgentHostEndpoint.StartInBackground();
    }

    public Window CreateWindow(MainViewModel viewModel)
    {
        Window window = _createWindow();
        window.DataContext = viewModel;
        HostServices.SetFrom(window, viewModel.Services);
        WindowFocusGuard.Add(window);
        var entry = new MainWindowEntry(window, viewModel, _keepAwake(viewModel.EditorService));
        _windows.Add(entry);
        viewModel.EditorService.Window = window;
        viewModel.EditorService.OpenSceneWindow = scene => OpenSceneWindow(entry, scene);
        viewModel.EditorService.ShowSceneWindow = static scene =>
        {
            if (scene.Window is { IsVisible: true } sceneWindow)
                BringToFront(sceneWindow);
        };
        if (_lifetime is not null && ReferenceEquals(_runtime.LastUsedWindow, viewModel))
            _lifetime.MainWindow = window;

        window.Opened += (_, _) => _opened.TrySetResult();
        // Coming back to Beutl fetches what other environments changed (#5189). The service is looked up each time: it is
        // null when the home's sync files cannot be used.
        window.Activated += (_, _) => _runtime.SettingsSync?.OnMainWindowActivated();
        window.Closed += (_, _) => OnClosed(entry);
        return window;
    }

    private static IDisposable KeepAwakeWhileOutputsRun(EditorService editors)
        => new OutputSleepBlocker(
            editors.RunningOutputs,
            static () => SleepInhibitor.AcquireAsync(Strings.Output_KeepAwakeReason),
            OutputSleepBlocker.DefaultReleaseDelay);

    private void OnClosed(MainWindowEntry entry)
    {
        Remove(entry);
        // Its menus follow the key map, which the windows share, for as long as it has a view model, and would keep it. The last
        // one goes with the process.
        if (_windows.Count > 0)
            entry.Window.DataContext = null;
    }

    private void Remove(MainWindowEntry entry)
    {
        _windows.Remove(entry);
        EditorService editors = entry.ViewModel.EditorService;
        editors.Window = null;
        editors.OpenSceneWindow = null;
        editors.ShowSceneWindow = null;
        // Its scenes go with it: their windows belong to it, though not owned by it.
        foreach (SceneWindow sceneWindow in entry.SceneWindows.ToArray())
            sceneWindow.CloseWithMainWindow();
        entry.Dispose();
    }

    // The window of a scene that has just left the main window of entry, beside it. Null when that one is closing.
    private SceneWindow? OpenSceneWindow(MainWindowEntry entry, SceneInItsOwnWindow scene)
    {
        if (!_windows.Contains(entry) || !_runtime.IsOpen(entry.ViewModel) || entry.ViewModel.IsClosing)
            return null;

        // The editor area of the main window has let go of the editor, and its layout has to end before the editor is shown
        // anywhere else.
        entry.Window.UpdateLayout();
        var viewModel = new SceneWindowViewModel(entry.ViewModel, scene);
        SceneWindow window = _createSceneWindow();
        window.MainWindow = entry.Window;
        HostServices.SetFrom(window, entry.ViewModel.Services);
        WindowFocusGuard.Add(window);
        window.DataContext = viewModel;
        scene.Window = window;
        entry.SceneWindows.Add(window);
        window.Closed += (_, _) =>
        {
            entry.SceneWindows.Remove(window);
            if (ReferenceEquals(scene.Window, window))
                scene.Window = null;
            window.DataContext = null;
            viewModel.Dispose();
        };
        // One that opens again with its project goes where it was, and any other beside the main window.
        IEnumerable<Window> others = _windows.Select(static other => other.Window).Concat(entry.SceneWindows).Where(other => other != window);
        SavedWindowBounds? saved = scene.Saved?.Bounds;
        if (scene.Saved is not null)
            WindowPlacement.PlaceSaved(window, saved, entry.Window, others);
        else
            WindowPlacement.PlaceBeside(window, entry.Window, others);

        // One that the user opens takes the keyboard, as any new window does. One that opens again with its project leaves it to
        // the main window, where the user opened the project, and the user goes to it as to any other window.
        bool mainWasActive = entry.Window.IsActive;
        bool showActivated = window.ShowActivated;
        if (scene.Saved is not null)
            window.ShowActivated = false;
        window.Show();
        window.ShowActivated = showActivated;
        WindowPlacement.ApplySavedState(window, saved);
        // Windows activates a window that it maximizes, with no way to keep it in the background. The project opened in the
        // main window, which keeps the keyboard.
        if (scene.Saved is not null && mainWasActive && !entry.Window.IsActive)
            entry.Window.Activate();

        return window;
    }

    // The window that shows viewModel, or null before it is made and once it has closed.
    public Window? Find(MainViewModel viewModel) => FindEntry(viewModel)?.Window;

    private MainWindowEntry? FindEntry(MainViewModel viewModel)
        => _windows.Find(entry => ReferenceEquals(entry.ViewModel, viewModel));

    // The view of a main window that shows its notifications and its tutorials. Null for a window without one, as in a test.
    public static MainView? FindMainView(Window window) => window.Content as MainView;

    // The view that shows the notifications of a window: that of a main window or of the window of a scene.
    public static INotificationHost? FindNotificationHost(Window window) => window.Content as INotificationHost;

    // Where what belongs to the application shows its notifications: the window used last. With none open any more that is the
    // last one, for as long as it drains.
    public MainView? FindLastUsedView()
    {
        Window? window = _runtime.LastUsedWindow is { } viewModel ? Find(viewModel) : _lifetime?.MainWindow;
        return window is { IsVisible: true } ? FindMainView(window) : null;
    }

    // Restores it when it is minimized. A window that belongs to a minimized one is hidden with it.
    public static void BringToFront(Window window)
    {
        for (WindowBase? current = window; current is not null; current = current.Owner)
        {
            if (current is Window { WindowState: WindowState.Minimized } minimized)
                minimized.WindowState = WindowState.Normal;
        }

