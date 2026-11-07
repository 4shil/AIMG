using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Reflection;

using Avalonia.Controls;
using Avalonia.Headless.NUnit;
using Avalonia.Interactivity;
using Avalonia.Platform;
using Avalonia.Threading;

using Beutl.Editor.Components.WebBrowserTab;
using Beutl.Editor.Components.WebBrowserTab.ViewModels;
using Beutl.Editor.Components.WebBrowserTab.Views;
using Beutl.Extensibility;
using Beutl.Testing.Headless;

using Moq;

namespace Beutl.HeadlessUITests;

// A page that opens a new tab gives the tab's first request the page's origin as its referrer, as a browser does.
// Sites that refuse hotlinks answer a download page requested without one with an error.
[TestFixture]
public class BrowserNewTabReferrerTests
{
    private static readonly Uri s_page = new("https://materials.example/sounds/detail/123?from=list");
    private static readonly Uri s_origin = new("https://materials.example/");
    private static readonly Uri s_downloadPage = new("https://downloads.example/sounds/123");
    private static readonly PlatformHandle s_unknownWebView = new(0, "test");

    // Opens a tab for the request from a tab that shows the page, and returns the new tab.
    private static WebBrowserTabViewModel OpenFrom(BrowserProfile profile, Uri page, Uri request,
        Action<WebBrowserTabView>? beforeRequest = null, TabOpeningEditor? editor = null)
    {
        editor ??= new TabOpeningEditor();
        using var opener = new WebBrowserTabViewModel(editor.Mock.Object, page, profile);
        using var view = new WebBrowserTabView(uri => new NativeWebView { Source = uri }, () => (true, null, false))
        { DataContext = opener, OpensPageDownloadOptionsDirectly = false };
        if (beforeRequest == null) view.OnNativeNewWindowRequested(request, page.AbsoluteUri);
        else beforeRequest(view);
        var args = new WebViewNewWindowRequestedEventArgs { Request = request };
        view.OnNewWindowRequested(null, args);
        Assert.That(args.Handled, Is.True);
        return editor.Opened!;
    }

    [AvaloniaTest]
    public void TheNewTabSendsTheOpenersOriginWithItsFirstNavigationOnly()
    {
        using var temporary = new TemporaryDirectory();
        var profile = new BrowserProfile(Path.Combine(temporary.Path, "profile.json"));
        using WebBrowserTabViewModel opened = OpenFrom(profile, s_page, s_downloadPage);
        var created = new List<Uri>();
        var navigations = new List<(Uri Uri, Uri Referrer)>();
        NativeWebView? native = null;
        using var view = new WebBrowserTabView(uri =>
            {
                created.Add(uri);
                return native = new NativeWebView { Source = uri };
            }, () => (true, null, false),
            navigateWithReferrer: (_, uri, referrer) =>
            {
                navigations.Add((uri, referrer));
                return true;
            })
        { DataContext = opened, OpensPageDownloadOptionsDirectly = false };

        // A Source would let NativeWebView request the page without the referrer as soon as its adapter exists.
        Assert.That(created, Is.EqualTo(new[] { WebBrowserTabViewModel.BlankPage }));
        Assert.That(navigations, Is.Empty);
        Assert.That(opened.CurrentUri, Is.EqualTo(s_downloadPage));
        Assert.That(opened.IsLoading.Value, Is.True);

        var adapter = new WebViewAdapterEventArgs(null);
        view.OnAdapterCreated(native, adapter);
        view.OnAdapterCreated(native, adapter);
        Assert.That(navigations, Is.EqualTo(new[] { (s_downloadPage, s_origin) }));

        // NativeWebView never saw the address, so a replacement adapter would start blank.
        view.OnAdapterDestroyed(native, adapter);
        view.OnAdapterCreated(native, adapter);
        Assert.That(navigations, Has.Count.EqualTo(2));

        // Once the page commits, NativeWebView knows its address, and nothing sends the referrer again.
        view.OnNavigationCompleted(native, new WebViewNavigationCompletedEventArgs { Request = s_downloadPage, IsSuccess = true });
        view.OnAdapterDestroyed(native, adapter);
        view.OnAdapterCreated(native, adapter);
        Assert.That(navigations, Has.Count.EqualTo(2));
    }

    [AvaloniaTest]
    public void AnHttpsPageSendsNoReferrerToAnHttpTab()
    {
        using var temporary = new TemporaryDirectory();
        var profile = new BrowserProfile(Path.Combine(temporary.Path, "profile.json"));
        var request = new Uri("http://downloads.example/sounds/123");
        using WebBrowserTabViewModel opened = OpenFrom(profile, s_page, request);
        var created = new List<Uri>();
        NativeWebView? native = null;
        using var view = new WebBrowserTabView(uri =>
            {
                created.Add(uri);
                return native = new NativeWebView { Source = uri };
            }, () => (true, null, false),
            navigateWithReferrer: (_, _, _) => throw new AssertionException("An HTTP page gets no referrer from an HTTPS page."))
        { DataContext = opened, OpensPageDownloadOptionsDirectly = false };
        view.OnAdapterCreated(native, new WebViewAdapterEventArgs(null));

        Assert.That(created, Is.EqualTo(new[] { request }));
    }

    // Once the new tab's page commits, it makes its own requests, though it may still be loading. macOS reports the
    // commit natively; WebView2 reports only main-frame starts until the page has loaded.
    [AvaloniaTest]
    [TestCase(true)]
    [TestCase(false)]
    public void ThePageTheNewTabCommitsOpensWindowsWithItsOwnOrigin(bool webKit)
    {
        using var temporary = new TemporaryDirectory();
        var profile = new BrowserProfile(Path.Combine(temporary.Path, "profile.json"));
        var editor = new TabOpeningEditor();
        using WebBrowserTabViewModel opened = OpenFrom(profile, s_page, s_downloadPage, editor: editor);
        NativeWebView? native = null;
        int navigations = 0;
        using var view = new WebBrowserTabView(uri => native = new NativeWebView { Source = uri }, () => (true, null, false),
            navigationStartedIncludesSubframes: webKit, navigateWithReferrer: (_, _, _) =>
            {
                navigations++;
                return true;
            })
        { DataContext = opened, OpensPageDownloadOptionsDirectly = false };
        var adapter = new WebViewAdapterEventArgs(null);
        view.OnAdapterCreated(native, adapter);
        view.OnNavigationStarted(native, new WebViewNavigationStartingEventArgs { Request = s_downloadPage });
        if (webKit) view.OnNativeNavigationCommitted(s_downloadPage);

        var args = new WebViewNewWindowRequestedEventArgs { Request = new Uri("https://files.example/sounds/123") };
        view.OnNativeNewWindowRequested(args.Request!, s_downloadPage.AbsoluteUri);
        view.OnNewWindowRequested(native, args);

        Assert.That(args.Handled, Is.True);
        using WebBrowserTabViewModel next = editor.Opened!;
        Assert.That(next, Is.Not.SameAs(opened));
        Assert.That(next.TakeOpenerReferrer(), Is.EqualTo(new Uri("https://downloads.example/")));

        // Switching tabs replaces the adapter before the page has loaded, and NativeWebView still knows no address.
        view.OnAdapterDestroyed(native, adapter);
        view.OnAdapterCreated(native, adapter);
        Assert.That(navigations, Is.EqualTo(2));
    }

    // On Linux, the handler keeps the blank page in place of a file WebKitGTK cannot show, and the downloader
    // requests the file again.
    [AvaloniaTest]
    public async Task AFileTheFirstNavigationLeadsToIsRequestedAgainWithTheOpenersOrigin()
    {
        using var temporary = new TemporaryDirectory();
        var profile = new BrowserProfile(Path.Combine(temporary.Path, "profile.json"));
        using WebBrowserTabViewModel opened = OpenFrom(profile, s_page, s_downloadPage);
        var archive = new Uri("https://cdn.example/files/123.zip");
        NativeWebView? native = null;
        using var view = new WebBrowserTabView(uri => native = new NativeWebView { Source = uri }, () => (true, null, false),
            navigationStartedIncludesSubframes: true, handlesMediaResponsesNatively: false,
            navigateWithReferrer: (_, _, _) => true)
        { DataContext = opened, OpensPageDownloadOptionsDirectly = false };
        using var handler = new ReferrerHandler();
        using var client = new HttpClient(handler);
        view.MediaDownloader = new BrowserMediaDownload(client);
        view.DownloadOptionsSelector = (_, _) => Task.FromResult<WebBrowserTabView.BrowserDownloadOptions?>(new(temporary.Path, false));
        var completed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        profile.Downloads.CollectionChanged += (_, _) => completed.TrySetResult();
        var window = new Window { Width = 320, Height = 600, Content = view };
        try
        {
            window.Show();
            view.OnAdapterCreated(native, new WebViewAdapterEventArgs(null));
            view.OnNavigationStarted(native, new WebViewNavigationStartingEventArgs { Request = s_downloadPage });
            view.OnNavigationResponseNotShown(archive, "Sound pack.zip");
            Dispatcher.UIThread.RunJobs();
            var confirm = view.FindControl<Button>("ConfirmPageDownloadButton")!;
            Assert.That(confirm.IsVisible, Is.True);
            confirm.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await completed.Task.WaitAsync(TimeSpan.FromSeconds(5));

            Assert.That(handler.Referrer, Is.EqualTo(s_origin));
        }
        finally { window.Close(); }
    }

    // WebKit reports the referrer it computed for the request, which a noreferrer link leaves out.
    [AvaloniaTest]
    [TestCase(null, null)]
    [TestCase("https://materials.example/sounds/detail/123?from=list", "https://materials.example/")]
    [TestCase("https://player.example/embed/7", "https://player.example/")]
    public void WebKitsReferrerForTheRequestDecidesTheNewTabsReferrer(string? reported, string? expected)
    {
        using var temporary = new TemporaryDirectory();
        var profile = new BrowserProfile(Path.Combine(temporary.Path, "profile.json"));
        using WebBrowserTabViewModel opened = OpenFrom(profile, s_page, s_downloadPage,
            view => view.OnNativeNewWindowRequested(s_downloadPage, reported));

        Assert.That(opened.TakeOpenerReferrer(), Is.EqualTo(expected == null ? null : new Uri(expected)));
    }

    [AvaloniaTest]
    [TestCase("https://materials.example/embed/7", "https://materials.example/", (int)BrowserReferrerPolicy.SameOrigin)]
    [TestCase("https://player.example/embed/7", "https://player.example/", (int)BrowserReferrerPolicy.Origin)]
    [TestCase(null, null, (int)BrowserReferrerPolicy.NoReferrer)]
    public async Task WebKitMediaDownloadsKeepTheReferrerPermissionShownByTheFirstRequest(string? reported, string? expected, int policy)
    {
        using var temporary = new TemporaryDirectory();
        var profile = new BrowserProfile(Path.Combine(temporary.Path, "profile.json"));
        using var vm = new WebBrowserTabViewModel(new BrowserEditorContext(), s_page, profile);
        using var view = new WebBrowserTabView(uri => new NativeWebView { Source = uri }, () => (true, null, false))
        { DataContext = vm };
        view.OnNavigationCompleted(null, new WebViewNavigationCompletedEventArgs { Request = s_page, IsSuccess = true });
        using var handler = new ReferrerHandler();
        using var client = new HttpClient(handler);
        view.MediaDownloader = new BrowserMediaDownload(client);
        view.DownloadOptionsSelector = (_, _) => Task.FromResult<WebBrowserTabView.BrowserDownloadOptions?>(new(temporary.Path, false));

        var media = new Uri(s_origin, "/track.mp3");
        view.OnNativeNewWindowRequested(media, reported);
        var request = new WebViewNewWindowRequestedEventArgs { Request = media };
        view.OnNewWindowRequested(null, request);
        await HeadlessTestHelpers.WaitUntilAsync(() => profile.Downloads.Count == 1);

        Assert.That(request.Handled, Is.True);
        Assert.That(handler.Referrer?.AbsoluteUri, Is.EqualTo(expected));
        Assert.That(profile.Downloads.Single().ReferrerPolicy, Is.EqualTo((BrowserReferrerPolicy)policy));
    }

    // WKWebView and WebKitGTK ask only their own delegates for a page's window.open(), and the handlers report it.
    // Both paths use the referrer reported for this specific request.
    [AvaloniaTest]
    [TestCase(false, null, null)]
    [TestCase(true, null, null)]
    [TestCase(true, "https://materials.example/sounds/detail/123?from=list", "https://materials.example/")]
    public void AWindowThePageOpensBecomesANewTab(bool reported, string? referrer, string? expected)
    {
        using var temporary = new TemporaryDirectory();
        var profile = new BrowserProfile(Path.Combine(temporary.Path, "profile.json"));
        var editor = new TabOpeningEditor();
        using var opener = new WebBrowserTabViewModel(editor.Mock.Object, s_page, profile);
        using var view = new WebBrowserTabView(uri => new NativeWebView { Source = uri }, () => (true, null, false))
        { DataContext = opener, OpensPageDownloadOptionsDirectly = false };

        if (reported) view.OnNativeNewWindowRequested(s_downloadPage, referrer);
        view.OnNativeWindowOpenRequested(s_downloadPage);

        using WebBrowserTabViewModel opened = editor.Opened!;
        Assert.Multiple(() =>
        {
            Assert.That(opened.CurrentUri, Is.EqualTo(s_downloadPage));
            Assert.That(opened.TakeOpenerReferrer(), Is.EqualTo(expected == null ? null : new Uri(expected)));
        });
    }

    [AvaloniaTest]
    public void AReportForAnotherRequestDoesNotAuthorizeAReferrer()
    {
        using var temporary = new TemporaryDirectory();
        var profile = new BrowserProfile(Path.Combine(temporary.Path, "profile.json"));
