using System.Runtime.Versioning;
using System.Text.Json;

using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Platform;
using Avalonia.Threading;

using Beutl.Editor.Components.WebBrowserTab.ViewModels;

namespace Beutl.Editor.Components.WebBrowserTab.Views;

internal partial class WebBrowserTabView
{
    // A tab that a page opened goes to its first address with the origin that page sends. Switching tabs replaces
    // the adapter, and NativeWebView knows no address until the page has loaded, so each new adapter asks again.
    // Until the page commits, the tab's blank initial document belongs to that page, so its downloads send the
    // origin too. WebView2 reports no commit before the page has loaded, so on Windows that ends when the
    // navigation starts; until the commit, only WebView2's own downloads answer it there.
    private (Uri Uri, Uri Referrer)? _openerNavigation;
    private bool _openerNavigationIssued;
    private bool _openerPageCommitted;
    // The referrer WebKit computed for the latest new window request, from the page's policy and the link's rel.
    private (Uri Request, Uri? Referrer)? _nativeNewWindow;

    private bool ReportsNavigationCommits => _reportsNavigationCommits ?? _nativeBrowserHandler is MacOSBrowserDownloadHandler;

    // The page whose document makes the current requests. BlankPage stands for a document of unknown origin.
    private Uri? DocumentReferrer => (_openerPageCommitted ? null : _openerNavigation?.Referrer)
        ?? (_pageDownloadReferrerUncertain
            ? (ReportsNavigationCommits ? _viewModel?.CommittedUri : WebBrowserTabViewModel.BlankPage)
            : _viewModel?.CurrentUri);

    internal void OnNativeNavigationCommitted(Uri uri)
    {
        if (_disposed) return;
        _viewModel?.CommitNavigation(uri);
        // The page loading now makes its own requests, before NavigationCompleted reports it loaded.
        if (uri != WebBrowserTabViewModel.BlankPage) _openerPageCommitted = true;
    }

    internal void OnNativeNavigationStarted(bool history = false)
    {
        if (_disposed) return;
        InvalidatePageDownloadRequests(navigationStarted: history);
        if (_adBlockSession?.IsPreparing != true) _viewModel?.BeginNavigation();
    }

    private void OnNativeNavigationFailed()
    {
        if (_webView == null || _viewModel == null) return;
        CompleteNavigation(_latestNavigationRequest ?? _viewModel.CurrentUri, false);
    }

    private void OnNativeHistoryChanged(Uri? restored)
    {
        if (_disposed || _viewModel == null || _webView == null || _adBlockSession?.IsPreparing == true) return;
        if (restored == null)
        {
            UpdateHistoryState();
            return;
        }
        _viewModel.CompleteNavigation(restored, true, _webView.CanGoBack, _webView.CanGoForward);
        UpdateBlankPageState();
        _ = UpdatePageTitleAsync(restored);
    }

    private static readonly Uri SrcdocPage = new("about:srcdoc");

    // The constructor override stands in for the native handler in tests; otherwise the handler
    // registered for this web view reports whether it can adopt a generated download.
    [SupportedOSPlatform("linux")]
    private bool CanAdoptGeneratedDownloads => _generatedDownloadAdoptionOverride
        ?? LinuxBrowserDownloadHandler.IsGeneratedDownloadAdoptionAvailable(_webView);

    internal void OnNavigationStarted(object? sender, WebViewNavigationStartingEventArgs e)
    {
        if (sender is NativeWebView webView && !ReferenceEquals(webView, _webView)) return;
        if (e.Cancel) return;
        Uri? request = e.Request;
        // WebKitGTK and WPE report subframe navigations here without frame identity, so an
        // <iframe srcdoc="..."> arrives as about:srcdoc. Allow it when subframes share this
        // callback, and leave top-level navigation and download state untouched.
        if (_navigationStartedIncludesSubframes && request == SrcdocPage) return;
        // A page script's blob: link reaches WebKit's policy decision, which the GTK adapter
        // forwards to webkit_policy_decision_ignore when canceled. Leaving it undecided lets WebKit
        // turn a download link into a download that LinuxBrowserDownloadHandler adopts, but only
        // when that handler's adoption hook is installed. data: stays canceled: a page can
        // otherwise show a data:text/html document in the tab.
        if (OperatingSystem.IsLinux() && _navigationStartedIncludesSubframes
            && CanAdoptGeneratedDownloads
            && string.Equals(request?.Scheme, "blob", StringComparison.OrdinalIgnoreCase)) return;
        if (request is { } unsupportedRequest && unsupportedRequest != WebBrowserTabViewModel.BlankPage
            && !BrowserMediaDownload.IsHttpUri(unsupportedRequest))
        {
            e.Cancel = true;
            if (!_navigationStartedIncludesSubframes) _viewModel?.BeginNavigation(unsupportedRequest);
            return;
        }

        SupersedeHeldAdapterAddress(request);
        _latestNavigationRequest = request;
        if (_nativeBrowserHandler is WindowsBrowserDownloadHandler windows) windows.BeginDocument(request);

        // WebKit reports subframe policy decisions here without frame identity; only the macOS delegate
        // can filter them here. The WebKit backends report main-frame load starts separately.
        // App-initiated navigation and explicit download links are handled separately.
        if (_navigationStartedIncludesSubframes)
        {
            // Without a native response handler, a media request must become a download offer here,
            // even though a subframe may have made it; WebKit would otherwise play it in the page.
            if (!_handlesMediaResponsesNatively
                && TryInterceptMediaNavigation(e, _pageDownloadNavigationPending || _viewModel?.IsLoadingRequestedAddress == true)) return;
            // Expire script offers at the policy decision, but keep a captured native response
            // until the WK delegate confirms that a new main-frame navigation has started.
            if (_pendingPageDownloadRequest?.Source == null) InvalidatePageDownloadRequests();
            return;
        }

        _pageRevision++;
        _findRequest?.Cancel();
        if (_nativeBrowserHandler is not WindowsBrowserDownloadHandler && TryInterceptMediaNavigation(e, true)) return;

        if (request != null && !IsPageBeforeRequestedAddress(request))
        {
            PreservePendingNativeDownload();
            InvalidatePageDownloadRequests(navigationStarted: true);
            _openerPageCommitted = true;
            _viewModel?.BeginNavigation(request);
        }
    }

    // A media request that may come from a subframe only settles a navigation the app started;
    // otherwise it must leave the top-level page's loading and failure state alone.
    private bool TryInterceptMediaNavigation(WebViewNavigationStartingEventArgs e, bool settlesNavigation)
    {
        if (e.Request is not { } mediaUri || !BrowserMediaDownload.IsMediaLink(mediaUri)) return false;
        e.Cancel = true;
        StopCanceledGtkNavigation();
        _latestNavigationRequest = null;
        if (settlesNavigation)
        {
            // A redirect can turn an in-flight page navigation into a download. Its document
            // origin is no longer confirmed, and cancellation must release the request gate.
            if (_pageDownloadNavigationPending) SettleAbortedPageNavigation();
            else InvalidatePageDownloadRequests();
            _mediaNavigationIntercepted = true;
            _viewModel?.StopNavigation();
        }
        else
        {
            ClearPageDownloadRequest();
        }
        QueuePageDownloadRequest(mediaUri, null);
        return true;
    }

    // Avalonia's WebKitGTK adapter reports a canceled policy decision as handled without ignoring it,
    // and WebKit uses a decision released undecided, so the media would still replace the page.
    private void StopCanceledGtkNavigation()
    {
        if (!OperatingSystem.IsLinux() || _webView is not { } webView
            || webView.TryGetPlatformHandle() is not IGtkWebViewPlatformHandle) return;
        // The GLib thread waits for this handler; stopping synchronously here would deadlock.
        Dispatcher.UIThread.Post(() =>
        {
            if (!_disposed && ReferenceEquals(_webView, webView)) webView.Stop();
        });
    }

    internal void OnNavigationCompleted(object? sender, WebViewNavigationCompletedEventArgs e)
    {
        if (sender is NativeWebView webView && !ReferenceEquals(webView, _webView)) return;
        // Avalonia drops the navigation ID; the Windows handler filters superseded completions.
        if (_nativeBrowserHandler is WindowsBrowserDownloadHandler { HandlesNavigation: true }) return;
        // A blob: URL shown as a document, or one whose navigation failed, still completes here so
        // the tab's address, history and page tools follow what WebKit actually did.
        CompleteNavigation(e.Request, e.IsSuccess);
    }

    // A web view starts on the blank page. While the address asked for is still to come, the tab goes on loading that.
    private bool IsPageBeforeRequestedAddress(Uri uri) => uri == WebBrowserTabViewModel.BlankPage
        && _viewModel is { IsLoadingRequestedAddress: true } viewModel && viewModel.CurrentUri != WebBrowserTabViewModel.BlankPage;

    private void CompleteNavigation(Uri? request, bool isSuccess)
    {
        if (_adBlockSession?.IsPreparing == true) return;
        if (_viewModel == null || _webView == null)
        {
            return;
        }

        // The canceled media never replaced the document. Its failure may arrive even after
        // the offer is dismissed or downloaded, so track it independently of the confirmation UI.
        Uri uri = request ?? _webView.Source;
        if (isSuccess && IsPageBeforeRequestedAddress(uri)) return;
        if (isSuccess) SupersedeHeldAdapterAddress(uri);
        if (!isSuccess && ConsumeNativeDownloadFailure(request, uri))
        {
            return;
        }
        if (isSuccess)
        {
            // An iframe download can overlap this page load without producing a top-level failure.
            _nativeDownloadFailures.RemoveAll(item => item.Navigation == uri);
        }
        if (uri == _latestNavigationRequest) _latestNavigationRequest = null;
        if (!isSuccess && _mediaNavigationIntercepted) return;

        // WKWebView reports a page once it has loaded, after its scripts could already generate a file. That file
        // does not expire with the load; it is offered again below.
        if (isSuccess && _pendingPageDownloadRequest?.Source?.IsGenerated == true) PreservePendingNativeDownload();
        if (isSuccess) ResetPageDownloadRequests();
        else SettleAbortedPageNavigation();
        if (isSuccess && uri != WebBrowserTabViewModel.BlankPage) _openerNavigation = null;
        _pageRevision++;
        _findRequest?.Cancel();
        var (canGoBack, canGoForward) = ReadHistoryState(_webView, _viewModel);
        _viewModel.CompleteNavigation(uri, isSuccess, canGoBack, canGoForward);
        UpdateBlankPageState();
        SettleLoadingPageClaims(uri, isSuccess);
        OfferNextDeferredNativeDownload();
        if (isSuccess && uri != WebBrowserTabViewModel.BlankPage)
        {
            _ = UpdatePageTitleAsync(uri);
            _ = InstallDownloadLinkHandlerAsync(_webView);
            _ = SetPageZoomAsync(_zoomPercent);
            if (FindPanel.IsVisible) _ = FindInPageAsync(0);
            // WebView2 handles attachment responses itself; an inline media page still offers a download.
            if (_nativeBrowserHandler is WindowsBrowserDownloadHandler && BrowserMediaDownload.IsMediaLink(uri))
                QueuePageDownloadRequest(uri, null);
            // Linux sees no response before showing it, so media served without a media extension is found here.
            else if (!_handlesMediaResponsesNatively) _ = OfferInlineMediaPageAsync(uri);
        }
    }

    internal Task UpdatePageTitleAsync(Uri uri)
    {
        WebBrowserTabViewModel? viewModel = _viewModel;
        if (viewModel == null) return Task.CompletedTask;
        return QueryPageAsync(_getPageTitle, () => ReferenceEquals(_viewModel, viewModel),
            title => viewModel.SetPageTitle(uri, title));
    }

    internal Task OfferInlineMediaPageAsync(Uri uri)
    {
        // On Linux a page-initiated navigation start changes the download document, not the page revision.
        int documentId = _pageDownloadDocumentId;
        // WebKit reports the response type of a document it shows as media.
        return QueryPageAsync(_getPageContentType, () => documentId == _pageDownloadDocumentId, contentType =>
        {
            if (BrowserMediaDownload.IsMediaType(contentType)) QueuePageDownloadRequest(uri, null);
        });
    }

    // Runs a page script and applies its answer on the UI thread, unless the page has changed since it was asked.
    private async Task QueryPageAsync(Func<NativeWebView, Task<string?>> query, Func<bool> isCurrent, Action<string?> apply)
    {
        NativeWebView? webView = _webView;
        int revision = _pageRevision;
        if (webView == null) return;

        string? result;
        try
        {
            result = NormalizePageTitle(await query(webView));
