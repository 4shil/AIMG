using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;

using Avalonia.Controls;
using Avalonia.Platform;
using Avalonia.Threading;

using static Beutl.Editor.Components.WebBrowserTab.LinuxWebKit;

namespace Beutl.Editor.Components.WebBrowserTab;

// Avalonia's WebKitGTK adapter returns from response policy decisions without deciding, so WebKit uses every
// response and shows a file it cannot display, such as an archive, as text in place of the page. An emission hook
// sees each decision before the adapter's handler: it ignores such a main-frame file, which keeps the page and
// stops the transfer, and reports the file so that the downloader can request it instead.
// A file a page script generated cannot be requested again, so its download is taken from WebKit instead.
// A page's window.open() only emits create, which the adapter does not handle, so a hook reports its page as well.
[SupportedOSPlatform("linux")]
internal sealed partial class LinuxBrowserDownloadHandler : IDisposable
{
    private const int NewWindowDecision = 1; // WEBKIT_POLICY_DECISION_TYPE_NEW_WINDOW_ACTION
    private const int ResponseDecision = 2; // WEBKIT_POLICY_DECISION_TYPE_RESPONSE
    private static readonly Lock s_lock = new();
    private static readonly Dictionary<nint, LinuxBrowserDownloadHandler> s_handlers = [];

    private readonly Api _api;
    private readonly nint _webView;
    private readonly Action<Uri, string?> _onDownload;
    private readonly Action<Uri?, string, IBrowserDownloadSource, Uri?> _onGeneratedDownload;
    private readonly Action<Uri, string?> _onNewWindowRequested;
    private readonly Action<Uri> _onWindowOpened;
    private nint _referrerPolicyScript;
    private volatile bool _disposed;

    private LinuxBrowserDownloadHandler(Api api, nint webView, Action<Uri, string?> onDownload,
        Action<Uri?, string, IBrowserDownloadSource, Uri?> onGeneratedDownload, Action<Uri, string?> onNewWindowRequested,
        Action<Uri> onWindowOpened)
    {
        _api = api;
        _webView = webView;
        _onDownload = onDownload;
        _onGeneratedDownload = onGeneratedDownload;
        _onNewWindowRequested = onNewWindowRequested;
        _onWindowOpened = onWindowOpened;
    }

    internal static LinuxBrowserDownloadHandler? TryAttach(IPlatformHandle? handle, Action<Uri, string?> onDownload,
        Action<Uri?, string, IBrowserDownloadSource, Uri?> onGeneratedDownload, Action<Uri, string?> onNewWindowRequested,
        Action<Uri> onWindowOpened)
    {
        if (!TryGetWebView(handle, out nint webView, out bool wpe) || webView == 0
            || (wpe ? Api.Wpe : Api.Gtk).Value is not { } api) return null;
        // Retain before dispatch; release on GLib too because the last unref can destroy a widget.
        var handler = new LinuxBrowserDownloadHandler(api, ObjectRef(webView), onDownload, onGeneratedDownload,
            onNewWindowRequested, onWindowOpened);
        lock (s_lock) s_handlers[handler._webView] = handler;
        return handler;
    }

    // WPE installs no download-started hook, so it cannot adopt a generated download; leaving a
    // blob: policy decision undecided there would let WebKit save the file outside the app's flow.
    internal bool CanAdoptGeneratedDownloads
        => IsAdoptionAvailable(_disposed, _api.IsWpe, _api.DownloadHookInstalled, _api.PolicyHookInstalled);

    internal static bool IsAdoptionAvailable(bool disposed, bool isWpe, bool downloadHookInstalled, bool policyHookInstalled)
        => !disposed && !isWpe && downloadHookInstalled && policyHookInstalled;

    internal static bool IsGeneratedDownloadAdoptionAvailable(NativeWebView? webView)
    {
        if (webView?.TryGetPlatformHandle() is not { } handle) return false;
        if (!TryGetWebView(handle, out nint view, out _) || view == 0) return false;
        lock (s_lock)
            return s_handlers.TryGetValue(view, out LinuxBrowserDownloadHandler? handler)
                && handler.CanAdoptGeneratedDownloads;
    }

    internal Task InstallAsync() => OnGlibAsync(() =>
    {
        if (_disposed) return;
        _api.InstallHooks();
        _referrerPolicyScript = _api.AddReferrerPolicyScript(_webView);
    });

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        lock (s_lock)
        {
            if (s_handlers.TryGetValue(_webView, out var current) && current == this) s_handlers.Remove(_webView);
        }
        _ = OnGlibAsync(() =>
        {
            if (_referrerPolicyScript != 0) _api.RemoveReferrerPolicyScript(_webView, _referrerPolicyScript);
            ObjectUnref(_webView);
        });
    }

    // Runs on the GLib thread during the decision, so it must not wait for the UI thread, which may be waiting for GLib.
    private void Decide(nint decision)
    {
        if (!_api.IsMainFrameResponse(decision)) return;
        nint response = _api.GetResponse(decision);
        // Both blob links reach navigation policy. Only a document goes on to response policy:
        // a link with download goes straight to download-started. Stop the document before commit.
        string? address = _api.GetUri(response);
        if (address?.StartsWith("blob:", StringComparison.OrdinalIgnoreCase) == true)
        {
            _api.Ignore(decision);
            return;
        }

        if (_api.IsMimeTypeSupported(decision)) return;
        // The downloader requests the file again, which only reproduces a complete GET.
        if (_api.GetMethod(decision) != "GET" || _api.GetStatusCode(response) != 200
            || !Uri.TryCreate(address, UriKind.Absolute, out Uri? uri) || !BrowserMediaDownload.IsHttpUri(uri)) return;
        string? name = _api.GetSuggestedFilename(response);
        _api.Ignore(decision);
        Dispatcher.UIThread.Post(() =>
        {
            if (!_disposed) _onDownload(uri, name);
        });
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int OnDecidePolicy(nint hint, uint count, nint values, nint data)
    {
        try
        {
            // decide-policy passes the web view, the decision and its type, each in a 24-byte GValue.
            int type = count >= 3 ? GetEnum(values + 48) : 0;
            if (type is ResponseDecision or NewWindowDecision)
            {
                LinuxBrowserDownloadHandler? handler;
                lock (s_lock) s_handlers.TryGetValue(GetObject(values), out handler);
                if (handler is not { _disposed: false }) return 1;
                if (type == ResponseDecision) handler.Decide(GetObject(values + 24));
                else
                {
                    nint decision = GetObject(values + 24);
                    handler.ReportWindow(handler._api.GetNavigationAction(decision), open: false);
                    // The GTK adapter reports the link. Prevent create from opening it a second time.
                    handler._api.Ignore(decision);
                }
            }
        }
        catch
        {
            // Exceptions must not escape a native hook. WebKit then uses the response.
        }
        return 1; // Keep the hook installed.
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int OnCreate(nint hint, uint count, nint values, nint data)
    {
        try
        {
            // create passes the web view and the navigation action, each in a 24-byte GValue. The web view it asks
            // for is never made, so the page gets null back from window.open().
            if (count >= 2)
            {
                LinuxBrowserDownloadHandler? handler;
                lock (s_lock) s_handlers.TryGetValue(GetObject(values), out handler);
                // WPE raises NewWindowRequested from create itself. GTK needs us to open the tab.
                if (handler is { _disposed: false })
                    handler.ReportWindow(GetBoxed(values + 24), open: !handler._api.IsWpe);
            }
        }
        catch
        {
            // Exceptions must not escape a native hook. The page then opens nothing.
        }
        return 1; // Keep the hook installed.
    }

    private void ReportWindow(nint action, bool open)
    {
        if (action == 0 || _api.ReadWindowRequest(action) is not { } request) return;
        void Report()
