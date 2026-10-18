using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text.Json;

using Avalonia.Platform;

using static Beutl.Controls.ObjCRuntime;

namespace Beutl.Editor.Components.WebBrowserTab;

// NativeWebView does not expose navigation responses. Inspect them before WebKit discards
// attachments, and forward all other delegate messages to Avalonia's navigation delegate.
// Download links to files a page script generated become WebKit downloads here as well.
[SupportedOSPlatform("macos")]
internal sealed partial class MacOSBrowserDownloadHandler : IDisposable
{
    private const string LibObjC = "/usr/lib/libobjc.A.dylib";
    private static readonly Dictionary<nint, MacOSBrowserDownloadHandler> s_handlers = [];
    private static readonly nint s_responsePolicy = Selector("webView:decidePolicyForNavigationResponse:decisionHandler:");
    private static readonly nint s_respondsToSelector = Selector("respondsToSelector:");
    private static readonly string[] s_historyKeys = ["loading", "canGoBack", "canGoForward"];
    private static readonly nint s_delegateClass = CreateDelegateClass();
    private static readonly nint s_uiDelegateClass = CreateUIDelegateClass();
    private readonly Action<Uri, string, IBrowserDownloadSource> _onDownload;
    private readonly Action<Uri?, string, IBrowserDownloadSource, Uri?> _onGeneratedDownload;
    private readonly Action<Uri> _onNavigationCommitted;
    private readonly Action<bool> _onNavigationStarted;
    private readonly Action _onNavigationFailed;
    private readonly Action<Uri?> _onHistoryChanged;
    private readonly Action<Uri, string?> _onNewWindowRequested;
    private readonly Action<Uri> _onWindowOpened;
    private readonly Dictionary<nint, NativeDownload> _pendingDownloads = [];
    private readonly BrowserDownloadNavigation _navigation = new();
    private readonly BrowserNavigationCancellations _cancellations = new(
        static navigation => Send(navigation, Selector("retain")),
        static navigation => SendVoid(navigation, Selector("release")));
    private readonly nint _originalDelegate;
    private nint _webView;
    // Identity only: a late failure must not finish a newer load, even after its document commits.
    private nint _loadingNavigation;
    private nint _delegate;
    private nint _uiDelegate;
    private bool _awaitingHistoryLoad;
    private (nint Navigation, string Origin, BrowserReferrerPolicy Policy)? _pendingDocumentPolicy;

    private MacOSBrowserDownloadHandler(nint webView, Action<Uri, string, IBrowserDownloadSource> onDownload,
        Action<Uri?, string, IBrowserDownloadSource, Uri?> onGeneratedDownload, Action<Uri> onNavigationCommitted,
        Action<bool> onNavigationStarted, Action onNavigationFailed, Action<Uri?> onHistoryChanged,
        Action<Uri, string?> onNewWindowRequested, Action<Uri> onWindowOpened)
    {
        _webView = webView;
        _onDownload = onDownload;
        _onGeneratedDownload = onGeneratedDownload;
        _onNavigationCommitted = onNavigationCommitted;
        _onNavigationStarted = onNavigationStarted;
        _onNavigationFailed = onNavigationFailed;
        _onHistoryChanged = onHistoryChanged;
        _onNewWindowRequested = onNewWindowRequested;
        _onWindowOpened = onWindowOpened;
        InstallReferrerPolicyScript(webView);
        _originalDelegate = Send(Send(webView, Selector("navigationDelegate")), Selector("retain"));
        _delegate = Send(s_delegateClass, Selector("new"));
        s_handlers.Add(_delegate, this);
        SendVoid(webView, Selector("setNavigationDelegate:"), _delegate);
        foreach (string key in s_historyKeys)
            SendVoid(webView, Selector("addObserver:forKeyPath:options:context:"), _delegate, AutoreleasedString(key), 0, 0);
        // Avalonia sets no UI delegate, which leaves a page's window.open() with nothing to open.
        if (Send(webView, Selector("UIDelegate")) == 0)
        {
            _uiDelegate = Send(s_uiDelegateClass, Selector("new"));
            s_handlers.Add(_uiDelegate, this);
            SendVoid(webView, Selector("setUIDelegate:"), _uiDelegate);
        }
    }

    internal static MacOSBrowserDownloadHandler? TryAttach(IPlatformHandle? handle, Action<Uri, string, IBrowserDownloadSource> onDownload,
        Action<Uri?, string, IBrowserDownloadSource, Uri?> onGeneratedDownload, Action<Uri> onNavigationCommitted,
        Action<bool> onNavigationStarted, Action onNavigationFailed, Action<Uri?> onHistoryChanged,
        Action<Uri, string?> onNewWindowRequested, Action<Uri> onWindowOpened)
    {
        if (handle is not IAppleWKWebViewPlatformHandle apple) return null;
        nint webView = apple.GetWKWebViewRetained();
        return webView == 0 ? null
            : new MacOSBrowserDownloadHandler(webView, onDownload, onGeneratedDownload, onNavigationCommitted, onNavigationStarted,
                onNavigationFailed, onHistoryChanged, onNewWindowRequested, onWindowOpened);
    }

    private static void InstallReferrerPolicyScript(nint webView)
    {
        nint configuration = Send(webView, Selector("configuration"));
        nint controller = Send(configuration, Selector("userContentController"));
        // WKUserContentController only removes scripts as a group. Leave the script owned by the
        // controller alongside Avalonia's bridge, and reuse it if this WebView is attached again.
        nint source = AutoreleasedString(BrowserReferrerPolicyScript.Source);
        nint scripts = Send(controller, Selector("userScripts"));
        nint count = Send(scripts, Selector("count"));
        for (nint i = 0; i < count; i++)
        {
            nint existing = Send(scripts, Selector("objectAtIndex:"), i);
            if (SendBool(Send(existing, Selector("source")), Selector("isEqualToString:"), source)) return;
        }
        const nint atDocumentStart = 0; // WKUserScriptInjectionTimeAtDocumentStart
        nint script = InitUserScript(Send(GetClass("WKUserScript"), Selector("alloc")),
            Selector("initWithSource:injectionTime:forMainFrameOnly:"), source, atDocumentStart, 1);
        try { SendVoid(controller, Selector("addUserScript:"), script); }
        finally { SendVoid(script, Selector("release")); }
    }

    public void Dispose()
    {
        _pendingDocumentPolicy = null;
        if (_webView == 0) return;
        foreach (string key in s_historyKeys)
            SendVoid(_webView, Selector("removeObserver:forKeyPath:"), _delegate, AutoreleasedString(key));
        // Keep the WebView alive until its original delegate has been restored.
        if (Send(_webView, Selector("navigationDelegate")) == _delegate)
            SendVoid(_webView, Selector("setNavigationDelegate:"), _originalDelegate);
        if (_uiDelegate != 0)
        {
            if (Send(_webView, Selector("UIDelegate")) == _uiDelegate)
                SendVoid(_webView, Selector("setUIDelegate:"), 0);
            s_handlers.Remove(_uiDelegate);
            SendVoid(_uiDelegate, Selector("release"));
            _uiDelegate = 0;
        }
        ReleaseFrames();
        _cancellations.Dispose();
        foreach ((nint response, NativeDownload download) in _pendingDownloads)
        {
            download.Dispose();
            SendVoid(response, Selector("release"));
        }
        _pendingDownloads.Clear();
        s_handlers.Remove(_delegate);
        SendVoid(_delegate, Selector("release"));
        SendVoid(_originalDelegate, Selector("release"));
        SendVoid(_webView, Selector("release"));
        _delegate = 0;
        _webView = 0;
    }

    private static unsafe nint CreateDelegateClass()
    {
        nint type = objc_allocateClassPair(GetClass("NSObject"), "BeutlDownloadNavigationDelegate", 0);
        class_addMethod(type, s_responsePolicy,
            (nint)(delegate* unmanaged[Cdecl]<nint, nint, nint, nint, nint, void>)&OnNavigationResponse, "v@:@@@");
        class_addMethod(type, Selector("webView:navigationResponse:didBecomeDownload:"),
            (nint)(delegate* unmanaged[Cdecl]<nint, nint, nint, nint, nint, void>)&OnResponseBecameDownload, "v@:@@@");
        class_addMethod(type, Selector("webView:decidePolicyForNavigationAction:decisionHandler:"),
            (nint)(delegate* unmanaged[Cdecl]<nint, nint, nint, nint, nint, void>)&OnNavigationAction, "v@:@@@");
        class_addMethod(type, Selector("webView:navigationAction:didBecomeDownload:"),
            (nint)(delegate* unmanaged[Cdecl]<nint, nint, nint, nint, nint, void>)&OnActionBecameDownload, "v@:@@@");
        class_addMethod(type, Selector("webView:didCommitNavigation:"),
            (nint)(delegate* unmanaged[Cdecl]<nint, nint, nint, nint, void>)&OnNavigationCommitted, "v@:@@");
        class_addMethod(type, Selector("webView:didStartProvisionalNavigation:"),
            (nint)(delegate* unmanaged[Cdecl]<nint, nint, nint, nint, void>)&OnNavigationStarted, "v@:@@");
        class_addMethod(type, Selector("observeValueForKeyPath:ofObject:change:context:"),
            (nint)(delegate* unmanaged[Cdecl]<nint, nint, nint, nint, nint, nint, void>)&OnHistoryChanged, "v@:@@@^v");
        class_addMethod(type, Selector("webView:didFailProvisionalNavigation:withError:"),
            (nint)(delegate* unmanaged[Cdecl]<nint, nint, nint, nint, nint, void>)&OnNavigationFailed, "v@:@@@");
        class_addMethod(type, Selector("webView:didFailNavigation:withError:"),
            (nint)(delegate* unmanaged[Cdecl]<nint, nint, nint, nint, nint, void>)&OnNavigationFailed, "v@:@@@");
        class_addMethod(type, s_respondsToSelector,
            (nint)(delegate* unmanaged[Cdecl]<nint, nint, nint, byte>)&RespondsToSelector, "c@::");
        class_addMethod(type, Selector("forwardingTargetForSelector:"),
            (nint)(delegate* unmanaged[Cdecl]<nint, nint, nint, nint>)&ForwardingTarget, "@@::");
        objc_registerClassPair(type);
        return type;
    }

    private static unsafe nint CreateUIDelegateClass()
    {
        nint type = objc_allocateClassPair(GetClass("NSObject"), "BeutlWindowOpenUIDelegate", 0);
        class_addMethod(type, Selector("webView:createWebViewWithConfiguration:forNavigationAction:windowFeatures:"),
            (nint)(delegate* unmanaged[Cdecl]<nint, nint, nint, nint, nint, nint, nint>)&OnCreateWebView, "@@:@@@@");
        objc_registerClassPair(type);
        return type;
    }

    // A page's window.open() asks the UI delegate for a web view, without asking the navigation delegate first. The
    // page opens in a new tab instead, with the referrer WebKit computed for the request as for a link with
    // target="_blank", and the page gets null back.
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static nint OnCreateWebView(nint self, nint selector, nint webView, nint configuration, nint navigationAction,
        nint windowFeatures)
    {
        try
        {
            if (s_handlers.TryGetValue(self, out var handler))
            {
                nint request = Send(navigationAction, Selector("request"));
                string? address = GetAddress(request);
                if (Uri.TryCreate(address, UriKind.Absolute, out Uri? uri) && BrowserMediaDownload.IsHttpUri(uri))
                {
                    handler._onNewWindowRequested(uri, GetHeader(request, "Referer"));
                    handler._onWindowOpened(uri);
                }
            }
        }
        catch
        {
            // Exceptions must not escape a native callback. The page then opens nothing.
        }
        return 0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static byte RespondsToSelector(nint self, nint selector, nint requestedSelector) =>
        (byte)(class_respondsToSelector(s_delegateClass, requestedSelector)
            || (s_handlers.TryGetValue(self, out var handler)
                && SendBool(handler._originalDelegate, s_respondsToSelector, requestedSelector)) ? 1 : 0);

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static nint ForwardingTarget(nint self, nint selector, nint requestedSelector) =>
        s_handlers.TryGetValue(self, out var handler) ? handler._originalDelegate : 0;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void OnNavigationAction(nint self, nint selector, nint webView, nint navigationAction, nint decisionHandler)
    {
        s_handlers.TryGetValue(self, out var handler);
        if (handler != null)
        {
            try
            {
                nint request = Send(navigationAction, Selector("request"));
                if (IsGeneratedFileDownload(navigationAction, request))
                {
                    // Avalonia's delegate can only allow or cancel it, and Beutl cancels these schemes.
                    // Only this policy hands the page's file, from any frame, to a WebKit download.
                    InvokeBlock(decisionHandler, 2); // WKNavigationActionPolicy.Download
                    return;
                }
                nint targetFrame = Send(navigationAction, Selector("targetFrame"));
                bool isMainFrame = targetFrame != 0 && SendBool(targetFrame, Selector("isMainFrame"));
                if (targetFrame != 0 && !isMainFrame)
                {
                    // Avalonia's NavigationStarted omits frame identity. Keep embedded documents
                    // (including CAPTCHA srcdoc frames) out of the app's top-level URL policy.
                    handler.RecordFrame(targetFrame);
                    InvokeBlock(decisionHandler, 1); // WKNavigationActionPolicy.Allow
                    return;
                }
                string? address = GetAddress(request);
                Uri.TryCreate(address, UriKind.Absolute, out Uri? uri);
                handler._navigation.RecordRequest(uri, ToManagedString(Send(request, Selector("HTTPMethod"))), isMainFrame);
                // A new window has no target frame. Avalonia raises NewWindowRequested from the policy decision this
                // forwards to, after the request names the referrer WebKit computed for it, or none.
                if (targetFrame == 0 && uri != null) handler._onNewWindowRequested(uri, GetHeader(request, "Referer"));
            }
            catch
            {
                // An unknown request must never inherit permission to replay an earlier GET.
                handler._navigation.RecordRequest(null, null, true);
            }
        }

        if (handler != null && SendBool(handler._originalDelegate, s_respondsToSelector, selector))
            SendVoid(handler._originalDelegate, selector, webView, navigationAction, decisionHandler);
        else
            InvokeBlock(decisionHandler, 1); // WKNavigationActionPolicy.Allow
    }

    // A download link to a file the page generated. WKNavigationAction reports the download attribute since
    // macOS 11.3, the release that added the policy which turns the action into a download.
    private static bool IsGeneratedFileDownload(nint navigationAction, nint request)
    {
        nint shouldPerformDownload = Selector("shouldPerformDownload");
        return SendBool(navigationAction, s_respondsToSelector, shouldPerformDownload)
            && SendBool(navigationAction, shouldPerformDownload)
            && IsGeneratedFileRequest(request);
    }

    // Reads only the scheme, without copying a data: URL that holds the whole file.
    private static bool IsGeneratedFileRequest(nint request) => BrowserMediaDownload.IsGeneratedFileAddress(
        GetScheme(request) + ":");

    private static string? GetScheme(nint request) =>
        ToManagedString(Send(Send(request, Selector("URL")), Selector("scheme")));

    // The absoluteString of the URL of a request, a response or the web view.
    private static string? GetAddress(nint owner) =>
        ToManagedString(Send(Send(owner, Selector("URL")), Selector("absoluteString")));

    // A blob: URL names the origin that created it. A data: URL names no one, so the frame whose link
    // started the download is its creator.
    private static Uri? GetGeneratedFileCreator(nint navigationAction, nint request)
    {
        if (string.Equals(GetScheme(request), "blob", StringComparison.OrdinalIgnoreCase))
        {
            return BrowserMediaDownload.GetGeneratedFileOrigin(GetAddress(request));
        }
        nint origin = Send(Send(navigationAction, Selector("sourceFrame")), Selector("securityOrigin"));
