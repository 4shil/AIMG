using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Reactive.Linq;
using System.Reactive.Threading.Tasks;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.Marshalling;
using System.Text;
using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Input;
using Avalonia.Input.Raw;
using Avalonia.Interactivity;
using Avalonia.Platform;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Beutl.Editor.Components.WebBrowserTab;
using Beutl.Editor.Components.WebBrowserTab.ViewModels;
using Beutl.Editor.Components.WebBrowserTab.Views;
using Beutl.Extensibility;
using Beutl.Language;
using Beutl.Testing.Headless;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Moq;
using static Beutl.Controls.ObjCRuntime;
using Pointer = Avalonia.Input.Pointer;

namespace Beutl.HeadlessUITests;

// WKWebView must run on the process main thread, outside the headless dispatcher.
internal static partial class NativeBrowserFrameTestHost
{
    // A hosted runner can take ten times as long as a desktop, and an engine starts for every scenario (#4749).
    internal static readonly TimeSpan ScenarioLimit = TimeSpan.FromSeconds(150);

    internal static int Run(string[] args)
    {
        BeutlHomeIsolation.Begin("beutl-native-browser-frames");
        OpenALPreload.EnsureLoaded();
        try
        {
            return AppBuilder.Configure<TestApp>().UsePlatformDetect()
                .AfterSetup(_ => Dispatcher.UIThread.Post(() => CheckNavigation(args[0])))
                .StartWithClassicDesktopLifetime(args, ShutdownMode.OnExplicitShutdown);
        }
        finally { BeutlHomeIsolation.End(); }
    }

    private static async void CheckNavigation(string scenario)
    {
        if (Application.Current?.ApplicationLifetime is not IClassicDesktopStyleApplicationLifetime lifetime)
            return;
        Window? window = null;
        int exitCode = 1;
        try
        {
            if (scenario == "--native-browser-download-methods")
            {
                window = new Window { Width = 480, Height = 320, Opacity = 0, ShowActivated = false, ShowInTaskbar = false };
                window.Show();
                using var downloadTimeout = new CancellationTokenSource(ScenarioLimit);
                await CheckDownloadMethodsAsync(window, downloadTimeout.Token);
                exitCode = 0;
                return;
            }
            if (scenario == "--native-browser-download-referrers")
            {
                window = new Window { Width = 480, Height = 320, Opacity = 0, ShowActivated = false, ShowInTaskbar = false };
                window.Show();
                using var downloadTimeout = new CancellationTokenSource(ScenarioLimit);
                await CheckPageLinkDownloadReferrersAsync(window, downloadTimeout.Token);
                exitCode = 0;
                return;
            }
            if (scenario == "--native-browser-referrers")
            {
                window = new Window { Width = 480, Height = 320, Opacity = 0, ShowActivated = false, ShowInTaskbar = false };
                window.Show();
                using var referrerTimeout = new CancellationTokenSource(ScenarioLimit);
                await CheckNewTabReferrersAsync(window, referrerTimeout.Token);
                exitCode = 0;
                return;
            }
            if (scenario == "--native-browser-cookie-clear")
            {
                window = new Window { Width = 480, Height = 320, Opacity = 0, ShowActivated = false, ShowInTaskbar = false };
                window.Show();
                using var cookieTimeout = new CancellationTokenSource(ScenarioLimit);
                exitCode = await CheckLinuxCookieClearAsync(window, cookieTimeout.Token) ? 0 : SkippedExitCode;
                return;
            }
            if (scenario == "--native-browser-linux-focus")
            {
                window = new Window { Width = 480, Height = 320, Opacity = 0, ShowActivated = false, ShowInTaskbar = false };
                window.Show();
                using var focusTimeout = new CancellationTokenSource(ScenarioLimit);
                exitCode = await CheckLinuxFocusAsync(window, focusTimeout.Token) ? 0 : SkippedExitCode;
                return;
            }
            if (scenario == "--native-browser-direct-navigation")
            {
                window = new Window { Width = 480, Height = 320, Opacity = 0, ShowActivated = false, ShowInTaskbar = false };
                window.Show();
                using var navigationTimeout = new CancellationTokenSource(ScenarioLimit);
                await CheckDirectStartupNavigationAsync(window, navigationTimeout.Token);
                exitCode = 0;
                return;
            }
            if (scenario is "--native-browser-agent" or "--native-browser-agent-background" or "--native-browser-agent-download"
                or "--native-browser-agent-screenshot" or "--native-browser-agent-requests"
                or "--native-browser-agent-frames" or "--native-browser-agent-upload"
                or "--native-browser-agent-form" or "--native-browser-agent-focus")
            {
                window = new Window { Width = 800, Height = 600, Opacity = 0, ShowActivated = false, ShowInTaskbar = false };
                window.Show();
                using var agentTimeout = new CancellationTokenSource(ScenarioLimit);
                if (scenario == "--native-browser-agent") await CheckAgentToolsAsync(window, agentTimeout.Token);
                else if (scenario == "--native-browser-agent-download") await CheckAgentDownloadsAsync(window, agentTimeout.Token);
                else if (scenario == "--native-browser-agent-form") await CheckAgentFormAsync(window, agentTimeout.Token);
                else if (scenario == "--native-browser-agent-focus") await CheckAgentFocusAsync(window, agentTimeout.Token);
                else if (scenario == "--native-browser-agent-upload") await CheckAgentUploadsAsync(window, agentTimeout.Token);
                else if (scenario == "--native-browser-agent-frames") await CheckAgentFramesAsync(window, agentTimeout.Token);
                else if (scenario == "--native-browser-agent-requests") await CheckAgentRequestsAsync(window, agentTimeout.Token);
                else if (scenario == "--native-browser-agent-screenshot") await CheckAgentScreenshotsAsync(window, agentTimeout.Token);
                else await CheckAgentInBackgroundAsync(window, agentTimeout.Token);
                exitCode = 0;
                return;
            }
            if (scenario == "--native-browser-adblock-reference")
            {
                window = new Window { Width = 480, Height = 320, Opacity = 0, ShowActivated = false, ShowInTaskbar = false };
                window.Show();
                using var adBlockTimeout = new CancellationTokenSource(ScenarioLimit);
                await CheckAdBlockReferenceAsync(window, adBlockTimeout.Token);
                exitCode = 0;
                return;
            }
            if (scenario == "--native-browser-superseded-navigation")
            {
                window = new Window { Width = 480, Height = 320, Opacity = 0, ShowActivated = false, ShowInTaskbar = false };
                window.Show();
                using var navigationTimeout = new CancellationTokenSource(ScenarioLimit);
                await CheckSupersededNavigationAsync(window, navigationTimeout.Token);
                exitCode = 0;
                return;
            }
            using var temporary = new TemporaryDirectory();
            await using WebApplication? server = scenario == "--native-browser-history" ? null : await ServePageAsync("""
                <script>
                    window.loadedFrames = [];
                    addEventListener('message', e => loadedFrames.push(e.data));
                </script>
                <iframe srcdoc="<script>parent.postMessage('srcdoc', '*')</script>"></iframe>
                <iframe src="data:text/html,<script>parent.postMessage('data', '*')</script>"></iframe>
                <script>
                    const frame = document.createElement('iframe');
                    frame.src = URL.createObjectURL(new Blob(
                        ["<script>parent.postMessage('blob', '*')<\/script>"], {type:'text/html'}));
                    document.body.append(frame);
                </script>
                """);
            var webView = new NativeWebView();
            webView.EnvironmentRequested += (_, e) =>
            {
                if (e is AppleWKWebViewEnvironmentRequestedEventArgs apple) apple.NonPersistentDataStore = true;
            };
            bool windowsHistory = OperatingSystem.IsWindows() && scenario == "--native-browser-history";
            // A failed startup URL creates an error page that WebView2 can retry during the history checks. The frames page is on
            // localhost: from a same-site page, WebKit can send a link's request on a connection CheckPageLoading never accepts.
            Uri page = windowsHistory ? WebBrowserTabViewModel.BlankPage
                : server == null ? new Uri("https://page.example/") : new UriBuilder(server.Urls.Single()) { Host = "localhost" }.Uri;
            using var vm = new WebBrowserTabViewModel(new BrowserEditorContext(), page);
            using var view = new WebBrowserTabView(_ => webView, () => (true, null, false)) { DataContext = vm };
            window = new Window { Content = view, Width = 640, Height = 480, ShowActivated = false, ShowInTaskbar = false };
            window.Show();
            using var timeout = new CancellationTokenSource(ScenarioLimit);
            if (scenario == "--native-browser-history")
            {
                await CheckHistoryAsync(view, webView, vm, timeout.Token);
                exitCode = 0;
                return;
            }
            var loaded = new TaskCompletionSource();
            webView.NavigationCompleted += (_, e) =>
            {
                if (e.Request == page) loaded.TrySetResult();
            };
            await loaded.Task.WaitAsync(timeout.Token);
            while (await webView.InvokeScript("window.loadedFrames?.length === 3") != "true")
                await Task.Delay(50, timeout.Token);

            Assert.That(vm.CurrentUri, Is.EqualTo(page));
            Assert.That(vm.ErrorMessage.Value, Is.Null);

            // The frame fix must not relax the existing policy for actual page navigations.
            string file = Path.Combine(temporary.Path, "local.html");
            Directory.CreateDirectory(temporary.Path);
            File.WriteAllText(file, "Local page");
            var localUri = new Uri(file);
            var canceled = new TaskCompletionSource<bool>();
            webView.NavigationStarted += (_, e) =>
            {
                if (e.Request == localUri) canceled.TrySetResult(e.Cancel);
            };
            webView.Navigate(localUri);
            Assert.That(await canceled.Task.WaitAsync(timeout.Token), Is.True);
            Assert.That(vm.CurrentUri, Is.EqualTo(page));
            await CheckPageLoading(view, webView, vm, timeout.Token);
            Console.WriteLine("Embedded srcdoc, data and blob frames loaded; top-level file navigation stayed blocked.");
            exitCode = 0;
        }
        catch (Exception ex) { Console.Error.WriteLine(ex); }
        finally
        {
            window?.Close();
            lifetime.Shutdown(exitCode);
        }
    }

    // Tells NativeNavigation that the scenario cannot run on this system, as Assert.Ignore would in-process.
    internal const int SkippedExitCode = 77;
    internal const string InsecureHost = "insecure.test";

    private static async Task<bool> CheckLinuxCookieClearAsync(Window window, CancellationToken token)
    {
        await using var server = WebApplication.CreateSlimBuilder().Build();
        server.Urls.Add("http://127.0.0.1:0");
        server.MapGet("/", (HttpContext context) =>
        {
            context.Response.Headers.SetCookie = new Microsoft.Extensions.Primitives.StringValues(
                ["session=one; Path=/; HttpOnly", "persistent=two; Max-Age=3600; Path=/; HttpOnly", "abc"]);
            return Results.Content("<html><body>Cookies</body></html>", "text/html");
        });
        var before = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var after = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        server.MapGet("/cookies/{phase}", (HttpContext context, string phase) =>
        {
            (phase == "before" ? before : after).TrySetResult(
                context.Request.Headers.TryGetValue("Cookie", out var cookies) ? cookies.ToString() : null);
            return Results.NoContent();
        });
        await server.StartAsync(token);

        var page = new Uri(server.Urls.Single());
        var browser = new NativeWebView();
        // The host sets AIMG_HOME before starting Avalonia, so persistence uses a throwaway store.
        browser.AdapterCreated += LinuxWebKitCookies.PersistCookies;
        var loaded = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        browser.NavigationCompleted += (_, e) =>
        {
            if (e.IsSuccess && e.Request == page) loaded.TrySetResult();
        };
        window.Content = browser;
        browser.Navigate(page);
        await loaded.Task.WaitAsync(token);

        var handle = browser.TryGetPlatformHandle();
        if (!LinuxWebKitCookies.CanListCookies(handle))
        {
            Console.WriteLine("This WebKit cannot list cookies (webkit_cookie_manager_get_all_cookies needs WebKit 2.42).");
            return false;
        }
        var cookies = await LinuxWebKitCookies.GetAllAsync(handle).WaitAsync(token);
        Assert.That(cookies.Select(cookie => (cookie.Name, cookie.Value)),
            Is.EquivalentTo(new[] { ("session", "one"), ("persistent", "two") }));
        await browser.InvokeScript("void fetch('/cookies/before', { cache: 'no-store' });").WaitAsync(token);
        Assert.That(await before.Task.WaitAsync(token), Does.Contain("session=one").And.Contain("persistent=two"));

        var clear = LinuxWebKitCookies.CreateClearAction([handle]);
        Assert.That<Func<Task>?>(clear, Is.Not.Null);
        await clear!().WaitAsync(token);

        await Assert.MultipleAsync(async () =>
        {
            Assert.That(await LinuxWebKitCookies.GetAllAsync(handle).WaitAsync(token), Is.Empty);
            await browser.InvokeScript("void fetch('/cookies/after', { cache: 'no-store' });").WaitAsync(token);
            Assert.That(await after.Task.WaitAsync(token), Is.Null);
        });
        return true;
    }

    private static async Task<bool> CheckLinuxFocusAsync(Window window, CancellationToken token)
    {
        if (!OperatingSystem.IsLinux()) return false;

        await using WebApplication server = await ServePageAsync("<html><body><input id='box' type='text'></body></html>");
        var page = new Uri(server.Urls.Single());
        var browser = new NativeWebView();
        var loaded = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        browser.NavigationCompleted += (_, e) =>
        {
            if (e.IsSuccess && e.Request == page) loaded.TrySetResult();
        };

        using var vm = new WebBrowserTabViewModel(new BrowserEditorContext(), page);
        using var view = new WebBrowserTabView(_ => browser, () => (true, null, false)) { DataContext = vm };
        int leakedToWindow = 0;
        window.AddHandler(InputElement.KeyDownEvent, (_, _) => leakedToWindow++, RoutingStrategies.Bubble);
        window.Content = view;
        await loaded.Task.WaitAsync(token);

        IPlatformHandle? handle = browser.TryGetPlatformHandle();
        if (handle is not IGtkWebViewPlatformHandle gtk || handle.HandleDescriptor != "XID" || handle.Handle == 0 || gtk.WebKitWebView == 0)
        {
            Console.WriteLine("Linux X11 focus test requires the GTK X11 WebKit adapter.");
            return false;
        }

        const nint keyPressAndReleaseMask = 0x3;
        nint? mask = null;
        while (mask is null || (mask.Value & keyPressAndReleaseMask) != keyPressAndReleaseMask)
        {
            mask = await LinuxWebKitFocus.ReadDoNotPropagateMaskAsync(handle.Handle).WaitAsync(token);
            if (mask is not null && (mask.Value & keyPressAndReleaseMask) == keyPressAndReleaseMask) break;
            await Task.Delay(20, token);
        }

        Assert.That(mask!.Value & keyPressAndReleaseMask, Is.EqualTo(keyPressAndReleaseMask),
            "WebKitGTK's embedded X11 window must block core KeyPress/KeyRelease propagation to Avalonia.");

        // 1. Send a real core X11 KeyPress with propagate=True to WebKitGTK's X11 window.
        // Without do_not_propagate_mask, X11 propagates this event up to Avalonia's host window.
        nint hostXid = window.TryGetPlatformHandle()?.Handle ?? 0;
        Assert.That(hostXid, Is.Not.EqualTo(nint.Zero));
        await SendX11KeyPressAsync(handle.Handle, 0x06d /* XK_m */, state: 0).WaitAsync(token);
        await Task.Delay(100, token);
        Assert.That(leakedToWindow, Is.Zero,
            "Core X11 KeyPress on the embedded WebKitGTK window must not propagate to Avalonia's host window.");

        // 2. Focus the page input and send a native GTK key-press-event for 'm'; it must enter the input without triggering Avalonia shortcuts.
        await browser.InvokeScript("document.getElementById('box').focus()").WaitAsync(token);
        await SendGtkKeyPressAsync(gtk.WebKitWebView, 0x06d /* GDK_KEY_m */, state: 0, text: "m").WaitAsync(token);
        string? typedValue = null;
        for (int attempt = 0; attempt < 25; attempt++)
        {
            typedValue = WebBrowserTabView.NormalizePageTitle(await browser.InvokeScript("document.getElementById('box').value").WaitAsync(token));
            if (typedValue == "m") break;
            await Task.Delay(20, token);
        }
        Assert.Multiple(() =>
        {
            Assert.That(typedValue, Is.EqualTo("m"), "Native GTK key input must type into the focused page input.");
            Assert.That(leakedToWindow, Is.Zero, "Typing into the page input must not trigger Avalonia shortcuts.");
        });

        // 3. Browser-local shortcuts (Ctrl+F, Ctrl++) must still work from GTK key-press-event while the page has focus.
        const uint gdkControlMask = 1u << 2;
        const uint gdkShiftMask = 1u << 0;
        await SendGtkKeyPressAsync(gtk.WebKitWebView, 0x02b /* GDK_KEY_plus */, gdkControlMask | gdkShiftMask).WaitAsync(token);
        var zoomReset = view.FindControl<FluentAvalonia.UI.Controls.FAMenuFlyoutItem>("ZoomResetMenuItem")!;
        for (int attempt = 0; attempt < 25; attempt++)
        {
            if (zoomReset.Text?.Contains("110%", StringComparison.Ordinal) == true) break;
            await Task.Delay(20, token);
        }
        Assert.That(zoomReset.Text, Does.Contain("110%"), "Ctrl++ inside the page must invoke browser zoom.");

        await SendGtkKeyPressAsync(gtk.WebKitWebView, 0x066 /* GDK_KEY_f */, gdkControlMask).WaitAsync(token);
        Border findPanel = view.FindControl<Border>("FindPanel")!;
        for (int attempt = 0; attempt < 25; attempt++)
        {
            if (findPanel.IsVisible) break;
            await Task.Delay(20, token);
        }
        Assert.That(findPanel.IsVisible, Is.True, "Ctrl+F inside the page must open the browser find panel.");

        // 4. Once focus leaves NativeWebView (Ctrl+F moved focus to FindTextBox -> move to Window), X11 KeyPress on the host window reaches Avalonia normally.
        window.Focusable = true;
        window.Focus();
        await SendX11KeyPressAsync(hostXid, 0x06d /* XK_m */, state: 0).WaitAsync(token);
        for (int attempt = 0; attempt < 25; attempt++)
        {
            if (leakedToWindow > 0) break;
            await Task.Delay(20, token);
        }
        Assert.That(leakedToWindow, Is.GreaterThan(0),
            "After focus leaves the browser, X11 KeyPress on the host window must reach Avalonia normally.");

        return true;
    }

    private static async Task CheckDirectStartupNavigationAsync(Window window, CancellationToken token)
    {
        await using var server = WebApplication.CreateSlimBuilder().Build();
        server.Urls.Add("http://127.0.0.1:0");
        int initialRequests = 0;
        server.MapGet("/initial", () =>
        {
            Interlocked.Increment(ref initialRequests);
            return Results.Content("<title>Initial HTTP page</title>", "text/html");
        });
        server.MapGet("/direct", () => Results.Content("""
            <title>Direct page</title>
            <script>window.addEventListener('load', () => window.invokeCSharpAction(document.title));</script>
            """, "text/html"));
        await server.StartAsync(token);
        var origin = new Uri(server.Urls.Single());
        var initialPage = new Uri(origin, "/initial");
        var directPage = new Uri(origin, "/direct");
        var browser = new NativeWebView();
        using var vm = new WebBrowserTabViewModel(new BrowserEditorContext(), initialPage);
        using var view = new WebBrowserTabView(uri =>
        {
            browser.Source = uri;
            return browser;
        }, () => (true, null, false))
        { DataContext = vm };
        var loaded = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        browser.WebMessageReceived += (_, e) =>
        {
            if (e.Body == "Direct page") loaded.TrySetResult();
        };
        browser.NavigationStarted += (_, e) =>
        {
            if (e.Cancel) loaded.TrySetException(new AssertionException($"Startup navigation with scheme '{e.Request?.Scheme}' was canceled."));
        };
        browser.EnvironmentRequested += (_, e) =>
        {
            if (e is AppleWKWebViewEnvironmentRequestedEventArgs apple) apple.NonPersistentDataStore = true;
            vm.Address.Value = directPage.AbsoluteUri;
            view.NavigateFromAddress();
        };
        window.Content = view;
        await loaded.Task.WaitAsync(token);
        Assert.That(Volatile.Read(ref initialRequests), Is.Zero, "The held HTTP address was superseded by the address bar navigation.");
    }

    // Serves the page at the root of a local server, so the tab opens it as it opens any address.
    private static async Task<WebApplication> ServePageAsync(string html)
    {
        WebApplication server = WebApplication.CreateSlimBuilder().Build();
        server.Urls.Add("http://127.0.0.1:0");
        server.MapGet("/", () => Results.Content(html, "text/html"));
        await server.StartAsync();
        return server;
    }

    private static Task SendX11KeyPressAsync(nint targetWindow, nuint keysym, uint state)
    {
        return LinuxWebKit.OnGlibAsync(() =>
        {
            nint gdkDisplay = GdkDisplayGetDefault();
            nint xDisplay = GdkX11DisplayGetXDisplay(gdkDisplay);
            uint keycode = XKeysymToKeycode(xDisplay, keysym);
            var ev = new XKeyEventBuffer
            {
                Type = 2, // KeyPress
                Display = xDisplay,
                Window = targetWindow,
                Root = XDefaultRootWindow(xDisplay),
                State = state,
                Keycode = keycode,
                SameScreen = 1
            };
            XSendEvent(xDisplay, targetWindow, propagate: 1, eventMask: 1 /* KeyPressMask */, ref ev);
            XSync(xDisplay, 0);
        });
    }

    private static unsafe Task SendGtkKeyPressAsync(nint gtkWidget, uint keyval, uint state, string? text = null)
    {
        return LinuxWebKit.OnGlibAsync(gtkWidget, () =>
        {
            GtkWidgetGrabFocus(gtkWidget);
            nint gdkDisplay = GdkDisplayGetDefault();
            nint xDisplay = GdkX11DisplayGetXDisplay(gdkDisplay);
            ushort keycode = (ushort)XKeysymToKeycode(xDisplay, keyval);
            nint gdkWindow = GtkWidgetGetWindow(gtkWidget);
            nint evPtr = GdkEventNew(8 /* GDK_KEY_PRESS */);
            nint textPtr = text != null ? Marshal.StringToCoTaskMemUTF8(text) : 0;
            try
            {
                var ev = (GdkEventKey*)evPtr;
                ev->Window = gdkWindow != 0 ? LinuxWebKit.ObjectRef(gdkWindow) : 0;
                ev->SendEvent = 1;
                ev->State = state;
                ev->Keyval = keyval;
                ev->Length = text?.Length ?? 0;
                ev->String = textPtr;
                ev->HardwareKeycode = keycode;
                GtkWidgetEvent(gtkWidget, evPtr);
                ev->String = 0;
            }
            finally
            {
                if (textPtr != 0) Marshal.FreeCoTaskMem(textPtr);
                GdkEventFree(evPtr);
            }
        });
    }

    [StructLayout(LayoutKind.Explicit, Size = 192)]
    private struct XKeyEventBuffer
    {
        [FieldOffset(0)] public int Type;
        [FieldOffset(8)] public nuint Serial;
        [FieldOffset(16)] public int SendEvent;
        [FieldOffset(24)] public nint Display;
        [FieldOffset(32)] public nint Window;
        [FieldOffset(40)] public nint Root;
        [FieldOffset(48)] public nint Subwindow;
        [FieldOffset(56)] public nuint Time;
        [FieldOffset(64)] public int X;
        [FieldOffset(68)] public int Y;
        [FieldOffset(72)] public int XRoot;
        [FieldOffset(76)] public int YRoot;
        [FieldOffset(80)] public uint State;
        [FieldOffset(84)] public uint Keycode;
        [FieldOffset(88)] public int SameScreen;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct GdkEventKey
    {
        public int Type;
        public nint Window;
        public sbyte SendEvent;
        public uint Time;
        public uint State;
        public uint Keyval;
        public int Length;
        public nint String;
        public ushort HardwareKeycode;
        public byte Group;
        public uint IsModifier;
    }

    [LibraryImport("libgdk-3.so.0", EntryPoint = "gdk_display_get_default")]
    private static partial nint GdkDisplayGetDefault();

    [LibraryImport("libgdk-3.so.0", EntryPoint = "gdk_x11_display_get_xdisplay")]
    private static partial nint GdkX11DisplayGetXDisplay(nint display);

    [LibraryImport("libgdk-3.so.0", EntryPoint = "gdk_event_new")]
    private static partial nint GdkEventNew(int type);

    [LibraryImport("libgdk-3.so.0", EntryPoint = "gdk_event_free")]
    private static partial void GdkEventFree(nint ev);

    [LibraryImport("libgtk-3.so.0", EntryPoint = "gtk_widget_grab_focus")]
    private static partial void GtkWidgetGrabFocus(nint widget);

    [LibraryImport("libgtk-3.so.0", EntryPoint = "gtk_widget_get_window")]
    private static partial nint GtkWidgetGetWindow(nint widget);

    [LibraryImport("libgtk-3.so.0", EntryPoint = "gtk_widget_event")]
    private static partial int GtkWidgetEvent(nint widget, nint ev);

    [LibraryImport("libX11.so.6")]
    private static partial nint XDefaultRootWindow(nint display);

    [LibraryImport("libX11.so.6")]
    private static partial uint XKeysymToKeycode(nint display, nuint keysym);

    [LibraryImport("libX11.so.6")]
    private static partial int XSendEvent(nint display, nint window, int propagate, nint eventMask, ref XKeyEventBuffer ev);

    [LibraryImport("libX11.so.6")]
    private static partial int XSync(nint display, int discard);

    private static async Task CheckSupersededNavigationAsync(Window window, CancellationToken token)
    {
        await using var server = WebApplication.CreateSlimBuilder().Build();
        server.Urls.Add("http://127.0.0.1:0");
        var finish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var hanging = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        server.MapGet("/fast", () => Results.Content("<html><body>fast</body></html>", "text/html"));
        server.MapGet("/stream", async (HttpContext context) =>
        {
            context.Response.ContentType = "text/html";
            // WebKit holds back a streaming document's first few bytes.
            await context.Response.WriteAsync("<html><body><!--" + new string('x', 4096) + "-->start", token);
            await context.Response.Body.FlushAsync(token);
            await finish.Task.WaitAsync(token);
            await context.Response.WriteAsync("</body></html>", token);
        });
        server.MapGet("/slow", async (HttpContext context, int ms) =>
        {
            context.Response.ContentType = "text/html";
            // Starting B's response makes WebView2 complete the superseded document while B is still loading.
            // WebKit cancels the streaming page (-999) before B starts, so B must stay loading after the cancellation.
            await context.Response.WriteAsync("<html><body>", token);
            await context.Response.Body.FlushAsync(token);
            await Task.Delay(ms, token);
            await context.Response.WriteAsync("slow</body></html>", token);
        });
        server.MapGet("/redirect", (HttpContext context) => Results.Redirect(context.Request.Query["to"].ToString()));
        server.MapGet("/hang", async () =>
        {
            hanging.TrySetResult();
            await finish.Task.WaitAsync(token);
            return Results.Content("<html><body>done</body></html>", "text/html");
        });
        await server.StartAsync(token);
        var origin = new Uri(server.Urls.Single());
        var browser = new NativeWebView();
        using var vm = new WebBrowserTabViewModel(new BrowserEditorContext(), WebBrowserTabViewModel.BlankPage);
        using var view = new WebBrowserTabView(_ => browser, () => (true, null, false)) { DataContext = vm };
        window.Content = view;
        Button ToolbarButton(string tip) => view.GetVisualDescendants().OfType<Button>()
            .Single(button => Equals(ToolTip.GetTip(button), tip));

        void Navigate(Uri uri)
        {
            vm.Address.Value = uri.AbsoluteUri;
            view.NavigateFromAddress();
        }

        async Task Load(Uri expected, Action navigate, Func<Task>? whileLoading = null)
        {
            var loaded = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            void Completed(object? sender, WebViewNavigationCompletedEventArgs e)
            {
                if (e.IsSuccess && e.Request == expected) loaded.TrySetResult();
            }
            browser.NavigationCompleted += Completed;
            try
            {
                navigate();
                if (whileLoading != null) await whileLoading();
                await loaded.Task.WaitAsync(token);
                Assert.Multiple(() =>
                {
                    Assert.That(vm.IsLoading.Value, Is.False);
                    Assert.That(vm.CurrentUri, Is.EqualTo(expected));
                    Assert.That(vm.ErrorMessage.Value, Is.Null);
                });
            }
            finally { browser.NavigationCompleted -= Completed; }
        }

        try
        {
            var fast = new Uri(origin, "/fast");
            await Load(fast, () => Navigate(fast));
            Button stop = ToolbarButton(Strings.Stop);
            Button refresh = ToolbarButton(Strings.Refresh);
            Navigate(new Uri(origin, "/stream"));
            // Scripts can see the body once the streaming document has committed, before it finishes loading.
            while ((await browser.InvokeScript("document.body ? document.body.textContent : ''"))?.Contains("start", StringComparison.Ordinal) != true)
                await Task.Delay(20, token);

            var slow = new Uri(origin, "/slow?ms=1500");
            await Load(slow, () => Navigate(slow), async () =>
            {
                await Task.Delay(400, token);
                Assert.Multiple(() =>
                {
                    Assert.That(vm.IsLoading.Value, Is.True, "The next navigation must still be loading at 400 ms.");
                    Assert.That(vm.CurrentUri, Is.EqualTo(slow), "The superseded completion must not restore the streaming page's address.");
                    Assert.That(vm.ErrorMessage.Value, Is.Null);
                    Assert.That(stop.IsVisible, Is.True);
                });
            });

            var redirected = new Uri(origin, "/fast?n=R");
            await Load(redirected, () => Navigate(new Uri(origin, "/redirect?to=/fast?n=R")));

            var stopped = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            void Stopped(object? sender, WebViewNavigationCompletedEventArgs e)
            {
                if (!e.IsSuccess) stopped.TrySetResult();
            }
            browser.NavigationCompleted += Stopped;
            try
            {
                Navigate(new Uri(origin, "/hang"));
                await hanging.Task.WaitAsync(token);
                stop.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                // On macOS, Stop clears loading synchronously and Avalonia only reports finished loads.
                if (OperatingSystem.IsWindows()) await stopped.Task.WaitAsync(token);
                Assert.That(vm.IsLoading.Value, Is.False);
                Assert.That(vm.ErrorMessage.Value, Is.Null);
            }
            finally { browser.NavigationCompleted -= Stopped; }

            await Load(redirected, () =>
            {
                refresh.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Assert.That(vm.IsLoading.Value, Is.True);
            });

            var refused = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            void Refused(object? sender, WebViewNavigationCompletedEventArgs e)
            {
                if (!e.IsSuccess) refused.TrySetResult();
            }
            browser.NavigationCompleted += Refused;
            try
            {
                Navigate(new Uri(origin, "/redirect?to=beutl-test:probe"));
                if (OperatingSystem.IsWindows()) await refused.Task.WaitAsync(token);
                else
                {
                    // The macOS handler reports the policy failure directly to the tab.
                    while (vm.IsLoading.Value) await Task.Delay(20, token);
                }
            }
            finally { browser.NavigationCompleted -= Refused; }
            Assert.That(vm.IsLoading.Value, Is.False);

            var optionsRequested = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            view.DownloadOptionsSelector = (_, _) =>
            {
                optionsRequested.TrySetResult();
                return Task.FromResult<WebBrowserTabView.BrowserDownloadOptions?>(null);
            };
            await browser.InvokeScript("""
                window.invokeCSharpAction(JSON.stringify({kind: 'beutl-download', url: location.origin + '/file.mp3'}))
                """);
            await Task.WhenAny(optionsRequested.Task, Task.Delay(TimeSpan.FromSeconds(3), token));
            Assert.That(optionsRequested.Task.IsCompleted, Is.True,
                "DownloadOptionsSelector must be called after the refused redirect.");
        }
        finally { finish.TrySetResult(); }
    }

    private static async Task CheckAdBlockReferenceAsync(Window window, CancellationToken token)
    {
        var webView = new NativeWebView();
        webView.EnvironmentRequested += BrowserWebViewEnvironment.Configure;
        var loaded = new TaskCompletionSource();
        webView.NavigationCompleted += (_, _) => loaded.TrySetResult();
        window.Content = webView;
        webView.NavigateToString("<p>ready</p>");
        await loaded.Task.WaitAsync(token);

        var handle = (IWindowsWebView2PlatformHandle)webView.TryGetPlatformHandle()!;
        nint pointer = handle.CoreWebView2;
        Assert.That(pointer, Is.Not.EqualTo(nint.Zero));
        var page = new Uri("https://page.example/");
        const int Cycles = 3;
        // Guard references keep an over-release from destroying the adapter's object.
        for (int i = 0; i < Cycles; i++) Marshal.AddRef(pointer);
        int before = ReferenceCount(pointer);
        int after;
        try
        {
            for (int i = 0; i < Cycles; i++)
            {
                using var backend = new WindowsAdBlockBackend(handle, BrowserAdBlockTestRules.Parse("||ads.example^"), () => page);
                await backend.EnableAsync();
            }
        }
        finally
        {
            after = ReferenceCount(pointer);
            // Restore lost references before releasing the guards so a failure can be reported safely.
            for (int i = after; i < before; i++) Marshal.AddRef(pointer);
            for (int i = 0; i < Cycles; i++) Marshal.Release(pointer);
        }
        Assert.That(after, Is.EqualTo(before), "Creating and disposing the ad-block backend must not change the adapter's ICoreWebView2 reference count.");
        Assert.That(await webView.InvokeScript("1 + 1"), Is.EqualTo("2"));

        static int ReferenceCount(nint unknown)
        {
            Marshal.AddRef(unknown);
            return Marshal.Release(unknown);
        }
    }

    private static async Task CheckPageLoading(WebBrowserTabView view, NativeWebView webView, WebBrowserTabViewModel vm, CancellationToken token)
    {
        List<bool> states = [];
        using var subscription = vm.IsLoading.Subscribe(states.Add);
        await webView.InvokeScript("""
            const extra = document.createElement('iframe');
            extra.srcdoc = "<script>parent.postMessage('extra', '*')<\/script>";
            document.body.append(extra);
            """);
        while (await webView.InvokeScript("window.loadedFrames.includes('extra')") != "true")
            await Task.Delay(20, token);
        Assert.That(states, Is.EqualTo(new[] { false }));

        // Hold back the response so a page-initiated link must show its loading state before it commits.
        using var server = new TcpListener(IPAddress.Loopback, 0);
        server.Start();
        var destination = new Uri($"http://127.0.0.1:{((IPEndPoint)server.LocalEndpoint).Port}/");
        var completed = new TaskCompletionSource();
        webView.NavigationCompleted += (_, e) =>
        {
            if ((e.Request ?? webView.Source) == destination && e.IsSuccess) completed.TrySetResult();
        };
        Task started = vm.IsLoading.FirstAsync(loading => loading).ToTask(token);
        await webView.InvokeScript($"const link = document.createElement('a'); link.href = '{destination}'; link.click();");
        using var client = await server.AcceptTcpClientAsync(token);
        await started;
        Assert.That(vm.IsLoading.Value, Is.True);
        await client.GetStream().WriteAsync("HTTP/1.1 200 OK\r\nConnection: close\r\nContent-Length: 2\r\nContent-Type: text/html\r\n\r\nOK"u8.ToArray(), token);
        await completed.Task.WaitAsync(token);
        Assert.That(states, Is.EqualTo(new[] { false, true, false }));

        client.Close();
        states.Clear();
        started = vm.IsLoading.FirstAsync(loading => loading).ToTask(token);
        await webView.InvokeScript("location.assign('/slow')");
        using var slow = await server.AcceptTcpClientAsync(token);
        await started;
        Button stop = view.GetVisualDescendants().OfType<Button>().Single(b => Equals(ToolTip.GetTip(b), Strings.Stop));
        stop.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Assert.That(states, Is.EqualTo(new[] { true, false }));
        Assert.That(vm.ErrorMessage.Value, Is.Null);

        server.Stop();
        states.Clear();
        Task failed = vm.ErrorMessage.FirstAsync(message => message == Strings.WebPageLoadFailed).ToTask(token);
        await webView.InvokeScript("location.assign('/offline')");
        await failed;
        Assert.That(states, Is.EqualTo(new[] { true, false }));
    }

    private static async Task CheckPageLinkDownloadReferrersAsync(Window window, CancellationToken token)
    {
        await using var server = WebApplication.CreateSlimBuilder().Build();
        server.Urls.Add("http://127.0.0.1:0");
        var requests = System.Threading.Channels.Channel.CreateUnbounded<string>();
        var probes = System.Threading.Channels.Channel.CreateUnbounded<string>();
        int sourceRequests = 0;
        server.MapGet("/media.mp3", (HttpContext context) =>
        {
            requests.Writer.TryWrite(context.Request.Headers.Referer.ToString());
            return Results.Bytes("ID3sample"u8.ToArray(), "audio/mpeg");
        });
        server.MapGet("/referrer-probe", (HttpContext context) =>
        {
            probes.Writer.TryWrite(context.Request.Headers.Referer.ToString());
            return Results.NoContent();
        });
        server.MapGet("/source", (HttpContext context) =>
        {
            Interlocked.Increment(ref sourceRequests);
            var query = context.Request.Query;
            if (query.TryGetValue("header", out var header)) context.Response.Headers["Referrer-Policy"] = header;
            string meta = query.TryGetValue("meta", out var policy) ? $"<meta name='referrer' content='{policy}'>" : "";
            string linkPolicy = query.TryGetValue("link", out policy) ? $" referrerpolicy='{policy}'" : "";
            string destination = query.ContainsKey("cross") ? $"http://localhost:{context.Connection.LocalPort}/media.mp3" : "/media.mp3";
            string mutation = query.ContainsKey("prepend") ? "document.head.prepend(meta); probe();" : """
                document.head.append(meta);
                const remove = () => { meta.remove(); probe(); };
                """;
            if (!query.ContainsKey("prepend"))
                mutation += query.ContainsKey("later") ? "setTimeout(remove, 0);" : "remove();";
            string script = query.TryGetValue("apply", out var applied) ? $$"""
                <script>
                    (() => {
                        const meta = document.createElement('meta');
                        meta.name = 'referrer';
                        meta.content = {{JsonSerializer.Serialize(applied.ToString())}};
                        const probe = () => { void fetch('/referrer-probe', { cache: 'no-store' }); };
                        {{mutation}}
                    })();
                </script>
                """ : "";
            return Results.Content($"{meta}{script}<a href='{destination}'{linkPolicy}>download</a>", "text/html");
        });
        server.MapGet("/plain", () => Results.Content("<title>Plain</title>", "text/html"));
        server.MapGet("/media-referrer", () => Results.Content("""
            <meta id='earlier' name='referrer' content='no-referrer'>
            <meta name='referrer' content='strict-origin'>
