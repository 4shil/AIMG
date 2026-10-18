using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Platform;
using Avalonia.Threading;
using Avalonia.VisualTree;

using Beutl.Editor.Components.WebBrowserTab;
using Beutl.Editor.Components.WebBrowserTab.ViewModels;

namespace Beutl.Editor.Components.WebBrowserTab.Views;

internal partial class WebBrowserTabView : UserControl, IDisposable, IWebViewReparentingContent
{
    internal static readonly Uri LinuxWebViewSetupGuide = new(
        "https://docs.avaloniaui.net/docs/app-development/embedding-web-content#linux");

    private readonly Func<Uri, NativeWebView> _createWebView;
    private readonly Func<(bool IsAvailable, string? Detail, bool ShowLinuxRuntimeHelp)> _getWebViewAvailability;
    private readonly Func<Uri, Task<bool>>? _launchInDefaultBrowser;
    private readonly Func<NativeWebView, Task<string?>> _getPageTitle;
    private readonly Func<NativeWebView, Task<string?>> _getPageContentType;
    private readonly Func<NativeWebView, bool> _canReparentWebView;
    private readonly Func<NativeWebView, Uri, Uri, bool> _navigateWithReferrer;
    private readonly Func<NativeWebView, IAsyncDisposable> _beginReparenting;
    private readonly bool _navigationStartedIncludesSubframes;
    private readonly bool _handlesMediaResponsesNatively;
    private bool? _generatedDownloadAdoptionOverride;
    private readonly bool? _reportsNavigationCommits;
    private NativeWebView? _webView;
    private BrowserAdBlockSession? _adBlockSession;
    private IDisposable? _nativeBrowserHandler;
    private int _nativeDownloadHandlerVersion;
    private WebBrowserTabViewModel? _viewModel;
    // A tool tab that is not shown is out of the visual tree, where NativeWebView destroys its native web view. The
    // page would then load again, without its state or its referrer, once the tab is shown, so a scope keeps it meanwhile.
    private IAsyncDisposable? _hiddenScope;
    private bool _disposed;

    public WebBrowserTabView()
        : this(static uri => new NativeWebView { Source = uri }, GetWebViewAvailability, faviconLoader: BrowserFaviconLoader.Default)
    {
    }

    internal WebBrowserTabView(
        Func<Uri, NativeWebView> createWebView,
        Func<(bool IsAvailable, string? Detail, bool ShowLinuxRuntimeHelp)> getWebViewAvailability,
        Func<Uri, Task<bool>>? launchInDefaultBrowser = null,
        Func<NativeWebView, Task<string?>>? getPageTitle = null,
        Func<NativeWebView, bool>? canReparentWebView = null,
        bool? navigationStartedIncludesSubframes = null,
        BrowserFaviconLoader? faviconLoader = null,
        bool? handlesMediaResponsesNatively = null,
        bool? generatedDownloadAdoptionOverride = null,
        Func<NativeWebView, Task<string?>>? getPageContentType = null,
        Func<NativeWebView, Uri, Uri, bool>? navigateWithReferrer = null,
        Func<NativeWebView, IAsyncDisposable>? beginReparenting = null,
        bool? reportsNavigationCommits = null)
    {
        _createWebView = createWebView;
        _getWebViewAvailability = getWebViewAvailability;
        _launchInDefaultBrowser = launchInDefaultBrowser;
        _getPageTitle = getPageTitle ?? (static webView => webView.InvokeScript("document.title"));
        _getPageContentType = getPageContentType ?? (static webView => webView.InvokeScript("document.contentType"));
        _canReparentWebView = canReparentWebView ?? (static webView => webView.TryGetPlatformHandle() is not null);
        _navigateWithReferrer = navigateWithReferrer ?? NavigateWithReferrer;
        _beginReparenting = beginReparenting ?? (static webView => webView.BeginReparentingAsync());
        // WKWebView, WebKitGTK and WPE all report subframe navigations through NavigationStarted.
        _navigationStartedIncludesSubframes = navigationStartedIncludesSubframes ?? (OperatingSystem.IsMacOS() || OperatingSystem.IsLinux());
        // The macOS and Windows handlers turn a main-frame media response into a download. WebKitGTK shows media
        // itself, so Linux checks the request or the shown page instead.
        _handlesMediaResponsesNatively = handlesMediaResponsesNatively ?? !OperatingSystem.IsLinux();
        _generatedDownloadAdoptionOverride = generatedDownloadAdoptionOverride;
        _reportsNavigationCommits = reportsNavigationCommits;
        FaviconLoader = faviconLoader;
        InitializeComponent();
        foreach (Control banner in new Control[] { ErrorBanner, AgentPanel, DownloadStatusPanel, FindPanel })
            banner.PropertyChanged += OnBannerPropertyChanged;
        PropertyChanged += OnViewPropertyChanged;
        AddressTextBox.SearchSuggestionsChanged += OnSearchSuggestionsChanged;
        AddHandler(KeyDownEvent, OnBrowserKeyDown, RoutingStrategies.Tunnel);
        WebViewHost.AddHandler(KeyDownEvent, OnWebViewKeyDown, RoutingStrategies.Bubble);
        Loaded += OnLoaded;
    }

    public BrowserFaviconLoader? FaviconLoader { get; }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        // The popups belong to this tab's window; leaving it must not leave them floating over another tab.
        // The banners reopen on return from their visibility; the download options hide without declining
        // the choice and are restored on attach, as the panel hosting them stayed with the tab before.
        BannerPopup.IsOpen = false;
        HideDownloadOptionsPopupForDetach();
        if (!_disposed
            && _hiddenScope == null
            && _webView is { } webView
            && ReferenceEquals(WebViewHost.Content, webView)
            && _canReparentWebView(webView))
        {
            _hiddenScope = _beginReparenting(webView);
        }
    }

    // The web view attaches after this view and takes its native web view back, and the scope ends after that. Avalonia
    // begins no other scope until it has let one go, so a tab hidden again before then keeps this one.
    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        UpdateBannerPopup();
        RestoreDownloadOptionsPopup();
        if (_hiddenScope == null) return;
        Dispatcher.UIThread.Post(() =>
        {
            if (this.IsAttachedToVisualTree()) EndHiddenScope();
        }, DispatcherPriority.Loaded);
    }

    // Ended while the tab is still out of the tree, the scope destroys the native web view.
    private void EndHiddenScope()
    {
        if (_hiddenScope is not { } scope) return;
        _hiddenScope = null;
        _ = scope.DisposeAsync().AsTask();
    }

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);

        if (_disposed) return;
        var viewModel = DataContext as WebBrowserTabViewModel;
        if (ReferenceEquals(_viewModel, viewModel))
        {
            return;
        }

        WebBrowserTabViewModel? previousViewModel = _viewModel;
        ResetPageStateForRebind();
        UnsubscribeFromViewModel();
        _viewModel = viewModel;
        if (viewModel == null)
        {
            AddressTextBox.SuggestionsEnabled = false;
            AddressTextBox.SuggestionProvider = static (_, _) => Task.FromResult<IReadOnlyList<string>>([]);
            DisposeWebView();
            UpdateBlankPageState();
            OnCancelBookmarkEditorClick(this, new RoutedEventArgs());
            return;
        }
        if (_webView != null && previousViewModel != null && _webView.Source == viewModel.CurrentUri)
        {
            // The document is still displayed, so keep its commit across a context rebind.
            // Source may be a provisional URL; the previous model knows the last loaded page.
            viewModel.AdoptCommittedPage(previousViewModel);
        }
        AttachToViewModel(viewModel);
    }

    // Work, offers and panels that belong to the page the previous context was showing.
    private void ResetPageStateForRebind()
    {
        _adBlockSession?.Dispose();
        _adBlockSession = null;
        _nativeNewWindow = null;
        _openerNavigation = null;
        _downloadCancellation?.Cancel();
        _agentDownload?.Cancel();
        _agentDownload = null;
        ClearDeferredNativeDownloads();
        ResetPageDownloadRequests();
        CloseBrowserPanel();
        BannerPopup.IsOpen = false;
        _pageRevision++;
        _findRequest?.Cancel();
        AddressTextBox.CancelSearchSuggestions();
    }

    private void UnsubscribeFromViewModel()
    {
        if (_viewModel != null)
        {
            DetachAgent(_viewModel);
            _viewModel.Disposing -= Dispose;
            _viewModel.Profile.SettingsChanged -= OnProfileChanged;
            _viewModel.Profile.Bookmarks.CollectionChanged -= OnBookmarksChanged;
            _viewModel.Profile.Downloads.CollectionChanged -= OnDownloadHistoryChanged;
        }
    }

    private void AttachToViewModel(WebBrowserTabViewModel viewModel)
    {
        viewModel.Disposing += Dispose;
        viewModel.Profile.SettingsChanged += OnProfileChanged;
        viewModel.Profile.Bookmarks.CollectionChanged += OnBookmarksChanged;
        viewModel.Profile.Downloads.CollectionChanged += OnDownloadHistoryChanged;
        AttachAgent(viewModel);
        UpdateBlankPageState();
        OnCancelBookmarkEditorClick(this, new RoutedEventArgs());
        OnProfileChanged();
        UpdateBannerPopup();

        if (_webView is { } webView)
        {
            Uri uri = viewModel.CurrentUri;
            _adBlockSession = CreateAdBlockSession(webView, viewModel.Profile, uri);
            bool held = HoldAdapterAddress(uri);
            if (webView.Source != uri)
            {
                InvalidatePageDownloadRequests(navigationStarted: true);
                viewModel.BeginNavigation(uri);
                if (!held) webView.Source = uri;
            }
        }

        EnsureWebView();
    }

    private void OnLoaded(object? sender, RoutedEventArgs e)
    {
        EnsureWebView();
    }

    private void EnsureWebView()
    {
        if (_disposed || _viewModel == null || _webView != null)
        {
            return;
        }

        (bool isAvailable, string? detail, bool showLinuxRuntimeHelp) = _getWebViewAvailability();
        if (!isAvailable)
        {
            _viewModel.SetWebViewUnavailable(detail, showLinuxRuntimeHelp);
            return;
        }

        Uri initialUri = _viewModel.CurrentUri;
        bool downloadInitialMedia = BrowserMediaDownload.IsMediaLink(initialUri);
        Uri? openerReferrer = _viewModel.TakeOpenerReferrer();
        if (downloadInitialMedia)
            _viewModel.CompleteNavigation(WebBrowserTabViewModel.BlankPage, true, false, false);
        if (initialUri != WebBrowserTabViewModel.BlankPage && !downloadInitialMedia)
            _viewModel.BeginNavigation(initialUri);
        // NativeWebView requests its Source without headers as soon as its adapter exists. A tab a page opened
        // starts blank instead, and its adapter, or ad blocking once its rules are in place, sends the referrer.
        _openerNavigation = openerReferrer != null && !downloadInitialMedia && BrowserMediaDownload.IsHttpUri(initialUri)
            ? (initialUri, openerReferrer)
            : null;
        _openerNavigationIssued = false;
        NativeWebView webView = _createWebView(downloadInitialMedia || _openerNavigation != null || _viewModel.Profile.BlockAds
            ? WebBrowserTabViewModel.BlankPage : initialUri);
        _adBlockSession = CreateAdBlockSession(webView, _viewModel.Profile,
            downloadInitialMedia ? WebBrowserTabViewModel.BlankPage : initialUri);
        webView.EnvironmentRequested += OnEnvironmentRequested;
        webView.AdapterCreated += LinuxWebKitCookies.PersistCookies;
        webView.AdapterCreated += OnAdapterCreated;
        webView.AdapterDestroyed += OnAdapterDestroyed;
        webView.NavigationStarted += OnNavigationStarted;
        webView.NavigationCompleted += OnNavigationCompleted;
        webView.NewWindowRequested += OnNewWindowRequested;
        webView.WebMessageReceived += OnWebMessageReceived;
        _webView = webView;
        BrowserWebViewRegistry.Register(webView);
        WebViewHost.Content = webView;
        if (downloadInitialMedia)
        {
            WebBrowserTabViewModel initiatingViewModel = _viewModel;
            Dispatcher.UIThread.Post(() =>
            {
                if (ReferenceEquals(_viewModel, initiatingViewModel)) _ = DownloadMediaAsync(initialUri, null, openerReferrer);
            });
        }
    }

    private BrowserAdBlockSession CreateAdBlockSession(NativeWebView webView, BrowserProfile profile, Uri initialUri) =>
        new(webView, profile, initialUri, ShowToolStatus,
            navigate: uri => ResumeNavigation(webView, uri), getPage: () => AdBlockPage(webView));

    // NativeWebView issues its last address before AdapterCreated. Hold the first document until the
    // native handlers can observe its response and install the script that runs at document start.
    private Uri? _pendingAdapterAddress;

    private void OnEnvironmentRequested(object? sender, WebViewEnvironmentRequestedEventArgs e)
    {
        BrowserWebViewEnvironment.Configure(sender, e);
        if (sender is NativeWebView webView && e is WindowsWebView2EnvironmentRequestedEventArgs
            or AppleWKWebViewEnvironmentRequestedEventArgs or GtkWebViewEnvironmentRequestedEventArgs
            or LinuxWpeWebViewEnvironmentRequestedEventArgs)
            PrepareNativeAdapter(webView);
    }

    private void PrepareNativeAdapter(NativeWebView webView)
    {
        if (_viewModel == null) return;
        _pendingAdapterAddress = _viewModel.CurrentUri;
        webView.Navigate(WebBrowserTabViewModel.BlankPage);
    }

    private bool HoldAdapterAddress(Uri uri)
    {
        if (_pendingAdapterAddress == null) return false;
        _pendingAdapterAddress = uri;
        return true;
    }

    private void SupersedeHeldAdapterAddress(Uri? request)
    {
        if (_pendingAdapterAddress == null || request == null || !BrowserMediaDownload.IsHttpUri(request)) return;
        // Keep holding address bar requests until setup finishes, without replaying the previous address.
        _pendingAdapterAddress = WebBrowserTabViewModel.BlankPage;
        _openerNavigation = null;
    }

    internal async void OnAdapterCreated(object? sender, WebViewAdapterEventArgs e)
    {
        if (_disposed || _webView == null)
        {
            return;
        }

        _hasAdapter = true;
        int handlerVersion = InvalidateNativeDownloads();
        UpdateHistoryState();
        IPlatformHandle? handle = e.TryGetPlatformHandle();
        NativeWebView webView = _webView;
        // An agent that opens the tab is active before there is a web view.
        if (_viewModel?.Agent.IsActive.Value == true) KeepFocusFromPage(handle, true);
        if (_pendingPageDownloadRequest?.Source != null) ClearPageDownloadRequest();
        _nativeBrowserHandler?.Dispose();
        bool IsCurrent() => handlerVersion == _nativeDownloadHandlerVersion && ReferenceEquals(webView, _webView);
        void OnDownload(Uri uri, string name, IBrowserDownloadSource source)
        {
            if (!IsCurrent())
            {
                source.Dispose();
                return;
            }
            if (OperatingSystem.IsWindows()) OnWindowsNativeDownloadRequested(uri, name, source);
