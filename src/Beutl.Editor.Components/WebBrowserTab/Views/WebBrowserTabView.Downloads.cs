using System.Diagnostics.CodeAnalysis;
using System.Net;
using System.Text.Json;

using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;

using Beutl.Controls;
using Beutl.Editor.Components.WebBrowserTab.ViewModels;

namespace Beutl.Editor.Components.WebBrowserTab.Views;

internal partial class WebBrowserTabView
{
    private const int MaxDeferredNativeDownloads = 32;
    private const int MaxNativeDownloadFailures = 32;
    // The options a page opened that the user canceled in a row before its requests are ignored until it reloads.
    private const int PageDownloadDeclinesBeforeSuppression = 2;
    private CancellationTokenSource? _downloadCancellation;
    // Set while the options popup is hidden only because the tab left the window (see HideDownloadOptionsPopupForDetach).
    private bool _downloadOptionsHiddenByDetach;
    private PageDownloadRequest? _pendingPageDownloadRequest;
    private int _pageDownloadDocumentId;
    private bool _pageDownloadRequestsSuppressed;
    private int _pageDownloadDeclines;
    // Changes with each page that loads, so a decline counts only against the page that opened the options.
    private int _pageDownloadPage;
    // The next queued file goes to the notification because the user declined the one before it, even if it has to
    // wait for a page to load first.
    private bool _deferredOfferAfterDecline;
    private bool _pageDownloadNavigationPending;
    private bool _pageDownloadReferrerUncertain;
    private bool _mediaNavigationIntercepted;
    private Uri? _latestNavigationRequest;
    private readonly List<(Uri? Navigation, Uri Download)> _nativeDownloadFailures = [];
    private readonly LinkedList<DeferredDownload> _deferredNativeDownloads = new();

    // An extension's claim is settled when the file arrives, while the page that offered it is still on display. A
    // file from a frame of a page that is still loading belongs to that page, its LoadingPage: it is claimed when that
    // page finishes loading, and offered without a claim if the page fails to load or never becomes the one shown.
    // A file that ended a navigation keeps its own referrer, BlankPage when the navigation had no document.
    private sealed record DeferredDownload(Uri Uri, string? SuggestedName, IBrowserDownloadSource Source,
        BrowserDownloadHandling? Handling, Uri? LoadingPage = null, Uri? Referrer = null);

    private sealed record PageDownloadRequest(Uri Uri, string? SuggestedName, Uri? Referrer, int DocumentId,
        BrowserReferrerPolicy ReferrerPolicy, IBrowserDownloadSource? Source, BrowserDownloadHandling? Handling);

    internal BrowserMediaDownload MediaDownloader { get; set; } = BrowserMediaDownload.Default;
    // A page's download request opens the download options at once, as a click on a download link would. Tests of
    // the notification itself turn this off.
    internal bool OpensPageDownloadOptionsDirectly { get; set; } = true;
    internal Func<Uri, CancellationToken, Task<BrowserDownloadOptions?>>? DownloadOptionsSelector { get; set; }
    internal Func<NativeWebView?, CancellationToken, Task<IReadOnlyList<Cookie>>> DownloadCookiesProvider { get; set; } =
        static async (webView, cancellation) =>
        {
            var handle = OperatingSystem.IsLinux() ? webView?.TryGetPlatformHandle() : null;
            // Avalonia's WPE callback can throw on a cookie with an empty name.
            if (LinuxWebKit.TryGetWebView(handle, out _, out _))
                return await LinuxWebKitCookies.GetAllAsync(handle).WaitAsync(cancellation);

            return webView?.TryGetCookieManager() is { } manager
                ? await manager.GetCookiesAsync().WaitAsync(cancellation)
                : [];
        };
    // Sites tie session cookies to the browser that received them, so a download presents the same user agent.
    // The page reports it asynchronously. NativeWebView.UserAgent would wait on WebKitGTK's GLib thread, which may
    // itself be waiting for this UI thread in a navigation policy decision, and WPE's adapter returns null.
    internal Func<NativeWebView?, Task<string?>> DownloadUserAgentProvider { get; set; } = static async webView =>
    {
        if (webView == null) return null;
        try { return NormalizePageTitle(await webView.InvokeScript("navigator.userAgent")); }
        catch (Exception) { return null; }
    };
    internal sealed record BrowserDownloadOptions(string Directory, bool AddToTimeline)
    {
        // Set when the download button was dragged instead of clicked: the save starts at once, and a drop waits on
        // this task for the saved file.
        internal TaskCompletionSource<string?>? DraggedFile { get; init; }
    }

    internal void OnWindowsNativeDownloadRequested(Uri uri, string suggestedName, IBrowserDownloadSource source) =>
        OnNativeDownloadRequested(uri, suggestedName, source, trackNavigationFailure: true, BrowserReferrerPolicy.NoReferrer);

    internal void OnNativeDownloadRequested(Uri uri, string suggestedName, IBrowserDownloadSource source) =>
        OnNativeDownloadRequested(uri, suggestedName, source, trackNavigationFailure: false, BrowserReferrerPolicy.NoReferrer);

    // The Linux handler kept the previous page in place of a main-frame file WebKitGTK cannot show, and dropped
    // the response. The file is offered to the downloader as if the page had linked to it.
    internal void OnNavigationResponseNotShown(Uri uri, string? suggestedName) =>
        OnNativeDownloadRequested(uri, suggestedName, null, trackNavigationFailure: false, BrowserReferrerPolicy.Origin);

    // Only WebView2 downloads track navigation failures, and each of them comes with its source.
    private void OnNativeDownloadRequested(Uri uri, string? suggestedName, IBrowserDownloadSource? source,
        bool trackNavigationFailure, BrowserReferrerPolicy referrerPolicy)
    {
        if (_disposed || _viewModel == null)
        {
            source?.Dispose();
            return;
        }
        bool mainFrameDownload = trackNavigationFailure && _pageDownloadNavigationPending && _latestNavigationRequest == uri;
        // A response the engine already holds waits while another file's options are open or it is being saved, from
        // any engine; a WebView2 one also waits behind an offered file. One that ends a navigation settles it first.
        if (source != null && !_pageDownloadNavigationPending
            && (_downloadCancellation != null || trackNavigationFailure && _pendingPageDownloadRequest?.Source != null))
        {
            DeferNativeDownload(uri, suggestedName, source);
            return;
        }
        if (trackNavigationFailure && _pageDownloadNavigationPending && !mainFrameDownload)
        {
            // An iframe's response belongs to the page that is still loading. Offer it after that page commits.
            DeferLoadingPageDownload(uri, suggestedName, source!);
            return;
        }
        if (mainFrameDownload)
        {
            // WebView2 forwards a canceled main-frame download navigation as a failure.
            // Redirects also raise NavigationStarting, so the final download URI must match
            // the active main-frame request. An iframe download cannot borrow another URI's marker.
            _nativeDownloadFailures.Add((_latestNavigationRequest, uri));
            if (_nativeDownloadFailures.Count > MaxNativeDownloadFailures) _nativeDownloadFailures.RemoveAt(0);
        }
        _latestNavigationRequest = null;
        bool endsNavigation = _pageDownloadNavigationPending;
        if (endsNavigation) SettleAbortedPageNavigation();
        else InvalidatePageDownloadRequests();
        _viewModel.RestoreCommittedPage();
        UpdateBlankPageState();
        // Keep history retries conservative; the current transfer retains the browser's original response. A file
        // that ended a navigation has no document of its own, so its metadata must not name the page it left.
        Uri? referrer = endsNavigation ? WebBrowserTabViewModel.BlankPage : null;
        if (source != null && _downloadCancellation != null) DeferNativeDownload(uri, suggestedName, source, referrer: referrer);
        else QueuePageDownloadRequest(uri, suggestedName, referrerPolicy, source, referrer: referrer);
        // The queued request keeps its conservative metadata; later links belong to the restored document.
        _pageDownloadReferrerUncertain = !BrowserMediaDownload.IsHttpUri(_viewModel.CurrentUri);
    }

    // A page script generated the file, and the engine holds it. No navigation took place, so the page and its loading
    // state stay as they are. The file is credited to the document on display, even while another one loads, unless
    // the engine names a creator from another site: an embedded document must not pass its file off as the page's.
    // A handler names the document when the committed page can lag behind it, as WebView2's does.
    internal void OnGeneratedDownloadRequested(Uri? creator, string suggestedName, IBrowserDownloadSource source,
        Uri? document = null)
    {
        if (_disposed || _viewModel is not { } vm)
        {
            source.Dispose();
            return;
        }
        Uri page = document ?? vm.CommittedUri;
        Uri credited = creator == null || BrowserMediaDownload.IsSameOrigin(creator, page) ? page : creator;
        if (IsPageDownloadOfferBlocked) DeferNativeDownload(credited, suggestedName, source, page);
        else QueuePageDownloadRequest(credited, suggestedName, BrowserReferrerPolicy.NoReferrer, source, page);
    }

    // One offer at a time, and none while a page loads, a download runs or the user dismissed this page's offers.
    private bool IsPageDownloadOfferBlocked => _disposed || _viewModel == null || _pageDownloadRequestsSuppressed
        || _pageDownloadNavigationPending || _pendingPageDownloadRequest != null || _downloadCancellation != null;

    // The page on display offered the file unless the caller knows the document that did.
    private BrowserDownloadHandling? ClaimDownload(Uri uri, string? suggestedName, IBrowserDownloadSource? source, Uri? page)
    {
        if (_viewModel is not { } vm) return null;
        // Without a source, the browser requests the address itself with a GET.
        var offer = new BrowserDownloadOffer(uri, page ?? vm.CommittedUri, suggestedName, source?.IsGenerated == true)
        {
            RequestMethod = source == null ? "GET" : source.RequestMethod
        };
        return vm.ClaimDownload(offer, RunPageScriptAsync);
    }

    // After the user declines a file, the next one waiting is offered in the notification, so a page that queued
    // several files cannot keep opening the options each time the user cancels them.
    private void OfferNextDeferredNativeDownload(bool afterDecline = false)
    {
        _deferredOfferAfterDecline |= afterDecline;
        if (_deferredNativeDownloads.Count == 0)
        {
            _deferredOfferAfterDecline = false;
            return;
        }
        if (IsPageDownloadOfferBlocked) return;
        afterDecline = _deferredOfferAfterDecline;
        _deferredOfferAfterDecline = false;
        var deferred = _deferredNativeDownloads.First!.Value;
        _deferredNativeDownloads.RemoveFirst();
        // A file whose page never finished loading holds no claim, so it is offered without one.
        OfferPageDownload(deferred.Uri, deferred.SuggestedName, BrowserReferrerPolicy.NoReferrer, deferred.Source, deferred.Handling,
            openOptions: !afterDecline, referrer: deferred.Referrer);
    }

    // The files that frames of the page offered while it loaded are claimed as soon as it is the page on display, even
    // while their prompts wait behind an earlier one, so their scripts read the page that produced them.
    private void SettleLoadingPageClaims(Uri page, bool committed)
    {
        for (LinkedListNode<DeferredDownload>? node = _deferredNativeDownloads.First; node != null; node = node.Next)
        {
            if (node.Value is not { LoadingPage: { } loading } deferred || loading != page) continue;
            BrowserDownloadHandling? handling = committed && loading == _viewModel?.CommittedUri
                ? ClaimDownload(deferred.Uri, deferred.SuggestedName, deferred.Source, loading)
                : null;
            node.Value = deferred with { Handling = handling, LoadingPage = null };
        }
    }

    // A file waits unless this page's offers were dismissed or the queue is full; one that cannot wait is dropped.
    private bool CanDefer(IBrowserDownloadSource source)
    {
        if (!_pageDownloadRequestsSuppressed && _deferredNativeDownloads.Count < MaxDeferredNativeDownloads) return true;
        source.Dispose();
        return false;
    }

    private void DeferNativeDownload(Uri uri, string? suggestedName, IBrowserDownloadSource source,
        Uri? page = null, Uri? referrer = null)
    {
        if (!CanDefer(source)) return;
        _deferredNativeDownloads.AddLast(new DeferredDownload(uri, suggestedName, source,
            ClaimDownload(uri, suggestedName, source, page), Referrer: referrer));
    }

    // The page a frame's file belongs to is the main-frame request still loading, if the engine reported one.
    private void DeferLoadingPageDownload(Uri uri, string? suggestedName, IBrowserDownloadSource source)
    {
        if (!CanDefer(source)) return;
        _deferredNativeDownloads.AddLast(new DeferredDownload(uri, suggestedName, source, null,
            LoadingPage: _latestNavigationRequest));
    }

    private void PreservePendingNativeDownload()
    {
        if (_pendingPageDownloadRequest is not { Source: { } source } pending) return;
        ClearPageDownloadRequest(disposeSource: false);
        if (_deferredNativeDownloads.Count >= MaxDeferredNativeDownloads)
        {
            _deferredNativeDownloads.Last!.Value.Source.Dispose();
            _deferredNativeDownloads.RemoveLast();
        }
        _deferredNativeDownloads.AddFirst(new DeferredDownload(pending.Uri, pending.SuggestedName, source, pending.Handling,
            Referrer: pending.Referrer));
        // It was waiting in the notification, and returns there rather than opening the options.
        _deferredOfferAfterDecline = true;
    }

    private void ClearDeferredNativeDownloads()
    {
        foreach (var deferred in _deferredNativeDownloads) deferred.Source.Dispose();
        _deferredNativeDownloads.Clear();
    }

    private bool ConsumeNativeDownloadFailure(Uri? request, Uri fallback)
    {
        int index = _nativeDownloadFailures.FindIndex(item =>
            request != null ? request == item.Navigation || request == item.Download : fallback == item.Download);
        if (index < 0 && request == null && _latestNavigationRequest == null && _nativeDownloadFailures.Count > 0)
            index = 0;
        if (index < 0) return false;
        _nativeDownloadFailures.RemoveAt(index);
        return true;
    }

    // Capture explicit download links as well as media links added dynamically by the page.
    internal const string DownloadLinkScript = """
        (() => {
            if (window.__beutlDownloadsInstalled) return;
            window.__beutlDownloadsInstalled = true;
            document.addEventListener('click', event => {
                if (!event.isTrusted || event.button !== 0 || event.ctrlKey || event.metaKey || event.shiftKey || event.altKey) return;
                const link = event.target.closest?.('a[href]');
                if (!link) return;
                // A media link opening a new tab receives the native window request's referrer policy.
                const target = link.getAttribute('target') ?? document.querySelector('base[target]')?.target;
                if (!link.hasAttribute('download') && target?.toLowerCase() === '_blank') return;
                const url = new URL(link.href, document.baseURI);
                if (!['http:', 'https:'].includes(url.protocol)) return;
                if (!link.hasAttribute('download') && !/\.(mp4|webm|mov|mkv|avi|mpeg|mp3|m4a|wav|flac|ogg|opus|aac|jpg|jpeg|png|gif|webp|bmp|svg)$/i.test(url.pathname)) return;
                if (typeof window.invokeCSharpAction !== 'function') return;
                let policy = link.referrerPolicy;
                if (!policy && typeof window.__beutlReferrerPolicy === 'function') {
                    policy = window.__beutlReferrerPolicy();
                } else if (!policy) {
                    const policies = ['no-referrer','no-referrer-when-downgrade','origin','origin-when-cross-origin',
                        'same-origin','strict-origin','strict-origin-when-cross-origin','unsafe-url'];
                    for (const meta of document.querySelectorAll('meta[name],meta[http-equiv]')) {
                        if (meta.name.toLowerCase() !== 'referrer' && meta.httpEquiv.toLowerCase() !== 'referrer-policy') continue;
                        const candidate = meta.content.trim().toLowerCase();
                        if (policies.includes(candidate)) policy = candidate;
                    }
                }
                if (!policy && typeof window.__beutlDocumentReferrerPolicy === 'string') {
                    policy = window.__beutlDocumentReferrerPolicy;
                }
                const noReferrer = link.rel.toLowerCase().split(/\s+/).includes('noreferrer') || policy === 'no-referrer';
                const referrerPolicy = noReferrer ? 'no-referrer' : policy === 'same-origin' ? 'same-origin' : policy ? 'origin' : 'document';
                event.preventDefault();
                event.stopImmediatePropagation();
                window.invokeCSharpAction(JSON.stringify({kind:'beutl-download',url:url.href,name:link.getAttribute('download'),referrerPolicy}));
            }, true);
        })()
        """;

    private async Task InstallDownloadLinkHandlerAsync(NativeWebView webView)
    {
        try
        {
            await webView.InvokeScript(DownloadLinkScript);
        }
        catch
        {
            // A navigation can dispose the old document before script installation completes.
        }
    }

    internal void OnWebMessageReceived(object? sender, WebMessageReceivedEventArgs e)
    {
        if (IsPageDownloadOfferBlocked) return;
        if (e.Body is not { Length: > 0 and < 16384 } body) return;
        try
        {
            using JsonDocument document = JsonDocument.Parse(body);
            JsonElement root = document.RootElement;
            if (TryReadDownloadMessage(root, out Uri? uri, out string? name))
                QueuePageDownloadRequest(uri, name, ReadReferrerPolicy(root));
        }
        catch (JsonException)
        {
            // Ignore messages from pages that use their own bridge protocol.
        }
    }

    // The message DownloadLinkScript posts for a captured link.
    private static bool TryReadDownloadMessage(JsonElement root, [NotNullWhen(true)] out Uri? uri, out string? name)
    {
        uri = null;
        name = null;
        if (root.ValueKind == JsonValueKind.Object
            && root.TryGetProperty("kind", out var kind) && kind.ValueKind == JsonValueKind.String
            && kind.GetString() == "beutl-download"
            && root.TryGetProperty("url", out var url) && url.ValueKind == JsonValueKind.String
            && Uri.TryCreate(url.GetString(), UriKind.Absolute, out uri) && BrowserMediaDownload.IsHttpUri(uri))
        {
            name = root.TryGetProperty("name", out var fileName) && fileName.ValueKind == JsonValueKind.String
                ? fileName.GetString() : null;
            return true;
        }

        return false;
    }

    private BrowserReferrerPolicy DocumentReferrerPolicy
        => (_nativeBrowserHandler as WindowsBrowserDownloadHandler)?.DocumentReferrerPolicy ?? BrowserReferrerPolicy.Origin;

    private BrowserReferrerPolicy ReadReferrerPolicy(JsonElement root)
    {
        BrowserReferrerPolicy policy = BrowserReferrerPolicy.Origin;
        if (root.TryGetProperty("referrerPolicy", out var policyNode))
        {
            policy = policyNode.ValueKind == JsonValueKind.String ? policyNode.GetString() switch
            {
                "origin" => BrowserReferrerPolicy.Origin,
                "same-origin" => BrowserReferrerPolicy.SameOrigin,
                "document" => DocumentReferrerPolicy,
                _ => BrowserReferrerPolicy.NoReferrer
            } : BrowserReferrerPolicy.NoReferrer;
        }

        return policy;
    }

    private void QueuePageDownloadRequest(Uri uri, string? suggestedName, BrowserReferrerPolicy referrerPolicy = BrowserReferrerPolicy.Origin,
        IBrowserDownloadSource? downloadSource = null, Uri? page = null, Uri? referrer = null)
    {
        if (IsPageDownloadOfferBlocked)
        {
            downloadSource?.Dispose();
            return;
        }
        OfferPageDownload(uri, suggestedName, referrerPolicy, downloadSource,
            ClaimDownload(uri, suggestedName, downloadSource, page), referrer: referrer);
    }

    private void OfferPageDownload(Uri uri, string? suggestedName, BrowserReferrerPolicy referrerPolicy,
        IBrowserDownloadSource? downloadSource, BrowserDownloadHandling? handling, bool openOptions = true, Uri? referrer = null)
    {
        if (IsPageDownloadOfferBlocked)
        {
            downloadSource?.Dispose();
            return;
        }
        var owner = _viewModel;
        var source = _webView;
        int documentId = _pageDownloadDocumentId;
        // BlankPage deliberately prevents the downloader's direct-navigation fallback from
        // using destination cookies when the surviving document's origin is unknown.
        referrer ??= DocumentReferrer;
        var request = new PageDownloadRequest(uri, suggestedName, referrer, documentId, referrerPolicy, downloadSource, handling);
        // A generated file's address is the site credited with it, which says less than the file's name.
        string shown = downloadSource?.IsGenerated == true && !string.IsNullOrEmpty(suggestedName) ? suggestedName : uri.AbsoluteUri;
        // An extension that takes the file over says what confirming does; the name stays in the tooltip.
        string detail = string.IsNullOrWhiteSpace(handling?.Description) ? shown : handling.Description;
        _pendingPageDownloadRequest = request;
        Dispatcher.UIThread.Post(() =>
        {
            if (_disposed || owner == null || !ReferenceEquals(owner, _viewModel) || !ReferenceEquals(source, _webView)
                || documentId != _pageDownloadDocumentId || _pageDownloadRequestsSuppressed || _pageDownloadNavigationPending
                || !ReferenceEquals(_pendingPageDownloadRequest, request) || _downloadCancellation != null) return;

            // The options open in place of the page, never in place of a panel the user has open. A file an extension
            // takes over is saved without the options, so it waits in the notification for the user to confirm what
            // the extension says it will do.
            if (IsAgentWaitingForDownload
                || (openOptions && OpensPageDownloadOptionsDirectly && handling == null && !ToolPanel.IsVisible))
            {
                _ = StartPageDownloadAsync(request);
                return;
            }

            SetDownloadRunning(false);
            DownloadStatusText.MaxLines = 1;
            DownloadStatusText.TextTrimming = Avalonia.Media.TextTrimming.CharacterEllipsis;
            DownloadStatusText.Text = Strings.BrowserPageDownloadRequest;
