using System.Text.Json.Nodes;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Headless.NUnit;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Beutl.Controls;
using Beutl.Editor.Components.WebBrowserTab;
using Beutl.Editor.Components.WebBrowserTab.ViewModels;
using Beutl.Editor.Components.WebBrowserTab.Views;
using Beutl.Extensibility;
using Beutl.Language;
using Beutl.Testing.Headless;
using Beutl.ViewModels.Dock;
using Dock.Model.Controls;
using Dock.Model.Core;
using FluentAvalonia.UI.Controls;
using Reactive.Bindings;

namespace Beutl.HeadlessUITests;

[TestFixture]
public class WebBrowserTabLifecycleTests
{
    [AvaloniaTest]
    public void ClosingBrowserContext_ReleasesViewWithTheExistingDockHost()
    {
        var context = new BrowserEditorContext();
        using var vm = new WebBrowserTabViewModel(context);
        using var view = new WebBrowserTabView(uri => new NativeWebView { Source = uri }, () => (true, null, false));
        view.DataContext = vm;
        var dockable = new BeutlToolDockable(vm, null!) { ToolContent = view };

        dockable.Dispose();

        Assert.That(view.FindControl<ContentControl>("WebViewHost")!.Content, Is.Null);
        Assert.That(dockable.ToolContent, Is.Null);
    }

    // A web view starts on the blank page, which loads before the address a new tab was given.
    // WebView2 reports that it starts on it as well.
    [AvaloniaTest]
    [TestCase(false)]
    [TestCase(true)]
    public void FirstAddressOfABlankTab_IsStillLoadingWhenTheBlankPageHasLoaded(bool reportsStart)
    {
        using var vm = new WebBrowserTabViewModel(new BrowserEditorContext(), WebBrowserTabViewModel.BlankPage);
        var native = new NativeWebView();
        using var view = new WebBrowserTabView(_ => native, () => (true, null, false), navigationStartedIncludesSubframes: !reportsStart)
        { DataContext = vm };
        var page = new Uri("https://example.com/");
        vm.Address.Value = page.AbsoluteUri;
        view.NavigateFromAddress();

        view.OnNavigationStarted(native, new WebViewNavigationStartingEventArgs { Request = WebBrowserTabViewModel.BlankPage });
        view.OnNavigationCompleted(native, new WebViewNavigationCompletedEventArgs { Request = WebBrowserTabViewModel.BlankPage, IsSuccess = true });
        using (Assert.EnterMultipleScope())
        {
            Assert.That(vm.CurrentUri, Is.EqualTo(page));
            Assert.That(vm.IsLoading.Value, Is.True);
        }

        view.OnNavigationCompleted(native, new WebViewNavigationCompletedEventArgs { Request = page, IsSuccess = true });
        Assert.That(vm.IsLoading.Value, Is.False);
    }

    [AvaloniaTest]
    public void ReboundView_IsReleasedOnlyByItsCurrentContext()
    {
        var context = new BrowserEditorContext();
        using var first = new WebBrowserTabViewModel(context);
        using var second = new WebBrowserTabViewModel(context);
        var nativeView = new NativeWebView();
        using var view = new WebBrowserTabView(_ => nativeView, () => (true, null, false));
        view.DataContext = first;
        view.DataContext = second;
        first.Dispose();
        Assert.That(view.FindControl<ContentControl>("WebViewHost")!.Content, Is.SameAs(nativeView));
        second.Dispose();
        Assert.That(view.FindControl<ContentControl>("WebViewHost")!.Content, Is.Null);
    }

    [AvaloniaTest]
    public void DisposedBrowserView_DoesNotReactivateWhenReboundToItsOriginalContext()
    {
        var context = new BrowserEditorContext();
        using var browserVm = new WebBrowserTabViewModel(context);
        int browserCreations = 0;
        using var browser = new WebBrowserTabView(uri =>
        {
            browserCreations++;
            return new NativeWebView { Source = uri };
        }, () => (true, null, false));
        browser.DataContext = browserVm;
        browser.Dispose();
        browser.DataContext = null;
        browser.DataContext = browserVm;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(browserCreations, Is.EqualTo(1));
            Assert.That(browser.FindControl<ContentControl>("WebViewHost")!.Content, Is.Null);
        }
    }

    [AvaloniaTest]
    public void DownloadHistory_UsesInlinePanelAndOnlyRemovesMetadata()
    {
        using var temporary = new TemporaryDirectory();
        string root = temporary.Path;
        Directory.CreateDirectory(root);
        string file = Path.Combine(root, "clip.mp4");
        File.WriteAllText(file, "test");
        var profile = new BrowserProfile(Path.Combine(root, "profile.json"));
        profile.AddDownload(new Uri("https://example.com/clip.mp4"), file);
        using var vm = new WebBrowserTabViewModel(new BrowserEditorContext(), WebBrowserTabViewModel.BlankPage, profile);
        using var view = new WebBrowserTabView(_ => new NativeWebView(), () => (true, null, false));
        view.DataContext = vm;
        var window = new Window { Content = view, Width = 640, Height = 720 };
        try
        {
            window.Show();
            var menu = (FAMenuFlyout)view.FindControl<Button>("BrowserMenuButton")!.Flyout!;
            menu.Items.OfType<FAMenuFlyoutItem>().Single(item => item.Text == Strings.BrowserDownloads)
                .RaiseEvent(new RoutedEventArgs(FAMenuFlyoutItem.ClickEvent));
            Dispatcher.UIThread.RunJobs();
            Assert.That(view.FindControl<Grid>("ToolPanel")!.IsVisible, Is.True);
            var content = view.FindControl<ContentControl>("ToolPanelContent")!;
            Assert.That(content.GetVisualDescendants().OfType<ItemsControl>().Single().ItemCount, Is.EqualTo(1));
            content.GetVisualDescendants().OfType<Button>().Single(button => button.Classes.Contains("removeHistory"))
                .RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.That(profile.Downloads, Is.Empty);
            Assert.That(File.Exists(file), Is.True);
            Assert.That(window.GetVisualDescendants().OfType<FAContentDialog>(), Is.Empty);
            profile.AddDownload(new Uri("https://example.com/missing.mp4"), Path.Combine(root, "missing.mp4"));
            Dispatcher.UIThread.RunJobs();
            Assert.That(content.GetVisualDescendants().OfType<Button>().Single(button => Equals(button.Content, Strings.Open)).IsEnabled, Is.False);
            view.CloseBrowserPanel();
            Assert.That(view.FindControl<Grid>("BrowserSurface")!.IsVisible, Is.True);
        }
        finally { window.Close(); }
    }

    [AvaloniaTest]
    public void ExplicitMediaAddress_StillRequestsDownloadOnMacOS()
    {
        var google = new Uri("https://www.google.com/");
        var media = new Uri("https://example.com/video.mp4");
        var nativeView = new NativeWebView { Source = google };
        using var vm = new WebBrowserTabViewModel(new BrowserEditorContext(), google);
        using var view = new WebBrowserTabView(_ => nativeView, () => (true, null, false),
            navigationStartedIncludesSubframes: true);
        view.DataContext = vm;
        Uri? requested = null;
        view.DownloadOptionsSelector = (uri, _) =>
        {
            requested = uri;
            return Task.FromResult<WebBrowserTabView.BrowserDownloadOptions?>(null);
        };
        vm.Address.Value = media.AbsoluteUri;
        view.NavigateFromAddress();
        Assert.That(requested, Is.EqualTo(media));
        Assert.That(nativeView.Source, Is.EqualTo(google));
    }

    [AvaloniaTest]
    public void SubframeNavigation_DoesNotReplaceTopLevelAddressOrStartDownloads()
    {
        var google = new Uri("https://www.google.com/");
        using var vm = new WebBrowserTabViewModel(new BrowserEditorContext(), google);
        using var view = new WebBrowserTabView(uri => new NativeWebView { Source = uri },
            () => (true, null, false), navigationStartedIncludesSubframes: true, handlesMediaResponsesNatively: true);
        view.DataContext = vm;
        vm.CompleteNavigation(google, true, false, false);
        vm.SetPageTitle(google, "Google");

        foreach (string address in new[] { "https://ogs.google.com/widget/app/so?origin=https%3A%2F%2Fwww.google.com", "https://media.example/frame.mp4", "about:blank" })
        {
            var starting = new WebViewNavigationStartingEventArgs { Request = new Uri(address) };
            view.OnNavigationStarted(null, starting);
            Assert.Multiple(() =>
            {
                Assert.That(starting.Cancel, Is.False);
                Assert.That(vm.CurrentUri, Is.EqualTo(google));
                Assert.That(vm.Address.Value, Is.EqualTo(google.AbsoluteUri));
                Assert.That(vm.Header.Value, Is.EqualTo("Google"));
                Assert.That(vm.IsLoading.Value, Is.False);
                Assert.That(vm.AddressSuggestions, Is.EqualTo(new[] { google.AbsoluteUri }));
            });
        }

        var next = new Uri("https://example.com/page");
        view.OnNativeNavigationStarted();
        Assert.That(vm.IsLoading.Value, Is.True);
        Assert.That(vm.Header.Value, Is.EqualTo("Google"));
        view.OnNavigationCompleted(null, new WebViewNavigationCompletedEventArgs { Request = next, IsSuccess = true });
        Assert.That(vm.IsLoading.Value, Is.False);
        Assert.That(vm.CurrentUri, Is.EqualTo(next));
        Assert.That(vm.Address.Value, Is.EqualTo(next.AbsoluteUri));
    }

    [AvaloniaTest]
    public void DefaultNavigationMode_KeepsTheTopLevelPageWhenAWebKitSubframeStarts()
    {
        if (OperatingSystem.IsWindows()) Assert.Ignore("WebView2 reports only main-frame navigation starts.");
        var results = new Uri("https://www.google.com/search?q=beutl");
        using var vm = new WebBrowserTabViewModel(new BrowserEditorContext(), results);
        using var view = new WebBrowserTabView(uri => new NativeWebView { Source = uri }, () => (true, null, false));
        view.DataContext = vm;
        vm.CompleteNavigation(results, true, false, false);

        // WebKitGTK reports the about:blank iframes of a Google results page as navigation starts,
        // and never completes them as top-level navigations.
        view.OnNavigationStarted(null, new WebViewNavigationStartingEventArgs { Request = WebBrowserTabViewModel.BlankPage });

        Assert.Multiple(() =>
        {
            Assert.That(vm.CurrentUri, Is.EqualTo(results));
            Assert.That(vm.Address.Value, Is.EqualTo(results.AbsoluteUri));
            Assert.That(vm.IsLoading.Value, Is.False);
        });
    }

    [AvaloniaTest]
    public void SubframeNavigationMode_AllowsSrcdocFramesWithoutChangingTopLevelPage()
    {
        var page = new Uri("https://example.com/captcha");
        using var vm = new WebBrowserTabViewModel(new BrowserEditorContext(), page);
        using var view = new WebBrowserTabView(
            uri => new NativeWebView { Source = uri },
            () => (true, null, false),
            navigationStartedIncludesSubframes: true);
        view.DataContext = vm;
        vm.CompleteNavigation(page, true, false, false);

        var starting = new WebViewNavigationStartingEventArgs { Request = new Uri("about:srcdoc") };
        view.OnNavigationStarted(null, starting);

        Assert.Multiple(() =>
        {
            Assert.That(starting.Cancel, Is.False);
            Assert.That(vm.CurrentUri, Is.EqualTo(page));
            Assert.That(vm.Address.Value, Is.EqualTo(page.AbsoluteUri));
            Assert.That(vm.IsLoading.Value, Is.False);
        });
    }

    [AvaloniaTest]
    public void MainFrameNavigationMode_CancelsSrcdocNavigation()
    {
        var page = new Uri("https://example.com/");
        using var vm = new WebBrowserTabViewModel(new BrowserEditorContext(), page);
        using var view = new WebBrowserTabView(
            uri => new NativeWebView { Source = uri },
            () => (true, null, false),
            navigationStartedIncludesSubframes: false);
        view.DataContext = vm;
        vm.CompleteNavigation(page, true, false, false);

        var starting = new WebViewNavigationStartingEventArgs { Request = new Uri("about:srcdoc") };
        view.OnNavigationStarted(null, starting);

        Assert.That(starting.Cancel, Is.True);
    }

    [AvaloniaTest]
    public void BrowserSettingsMenu_UsesApplicationSettingsHost()
    {
        var host = new SettingsHostProbe();
        using var vm = new WebBrowserTabViewModel(new BrowserEditorContext(settingsHost: host));
        using var view = new WebBrowserTabView(uri => new NativeWebView { Source = uri }, () => (false, null, false));
        view.DataContext = vm;
        var window = new Window { Content = view };
        try
        {
            window.Show();
            var menu = (FAMenuFlyout)view.FindControl<Button>("BrowserMenuButton")!.Flyout!;
            menu.Items.OfType<FAMenuFlyoutItem>().Single(x => x.Text == Strings.BrowserSettings)
                .RaiseEvent(new RoutedEventArgs(FAMenuFlyoutItem.ClickEvent));
            Assert.That(host.Owner, Is.SameAs(window));
            Assert.That(window.GetVisualDescendants().OfType<FAContentDialog>(), Is.Empty);
        }
        finally { window.Close(); }
    }

    [AvaloniaTest]
    public void BlankPage_ShowsBookmarksWithOpenAndRemoveActions_WithoutBookmarkMenu()
    {
        using var temporary = new TemporaryDirectory();
        string root = temporary.Path;
        var profile = new BrowserProfile(Path.Combine(root, "profile.json"));
        var uri = new Uri("https://example.com/page");
        using var vm = new WebBrowserTabViewModel(new BrowserEditorContext(), WebBrowserTabViewModel.BlankPage, profile);
        using var view = new WebBrowserTabView(url => new NativeWebView { Source = url }, () => (true, null, false));
        view.DataContext = vm;
        var window = new Window { Content = view, Width = 640, Height = 720 };
        try
        {
            window.Show();
            HeadlessTestHelpers.Render(3);
            HeadlessCapture.SaveIfRequested(window, nameof(WebBrowserTabLifecycleTests), "start-page");
            var menu = (FAMenuFlyout)view.FindControl<Button>("BrowserMenuButton")!.Flyout!;
            Assert.That(menu.Items.OfType<FAMenuFlyoutItem>().Any(item => item.Text == Strings.BrowserBookmarks
                || item.Text == Strings.BrowserAddBookmark), Is.False);
            Assert.That(view.FindControl<Button>("BookmarkButton"), Is.Null);
            Assert.That(view.FindControl<Beutl.Controls.EmptyState>("BrowserEmptyState")!.IsVisible, Is.True);
            var intro = view.FindControl<Beutl.Controls.EmptyState>("BrowserEmptyState")!;
            Assert.That(intro.GetVisualDescendants().OfType<TextBlock>().Select(text => text.Text),
                Does.Contain(Strings.WebBrowser).And.Contain(Strings.BrowserStartDescription)
                    .And.Not.Contain(Strings.BrowserBookmarksEmpty).And.Not.Contain(Strings.BrowserBookmarksHint));
            view.FindControl<Button>("StartBrowsingButton")!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.That(view.FindControl<WebBrowserAddressBox>("AddressTextBox")!.IsFocused, Is.True);
            Assert.That(vm.CurrentUri, Is.EqualTo(WebBrowserTabViewModel.BlankPage));
            Dispatcher.UIThread.RunJobs();
            view.FindControl<Button>("AddBookmarkButton")!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.That(view.FindControl<Border>("BookmarkEditor")!.IsVisible, Is.True);
            Assert.That(view.FindControl<Beutl.Controls.EmptyState>("BrowserEmptyState")!.IsVisible, Is.False);
            view.FindControl<TextBox>("BookmarkUrlInput")!.Text = "javascript:alert(1)";
            view.FindControl<Button>("SaveBookmarkButton")!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.That(profile.Bookmarks, Is.Empty);
            Assert.That(view.FindControl<TextBlock>("BookmarkEditorError")!.Text, Is.Not.Empty);
            Assert.That(view.FindControl<TextBlock>("BookmarkEditorError")!.IsVisible, Is.True);
            view.FindControl<TextBox>("BookmarkUrlInput")!.Text = uri.AbsoluteUri;
            view.FindControl<TextBox>("BookmarkNameInput")!.Text = "Example";
            view.FindControl<Button>("SaveBookmarkButton")!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.That(view.FindControl<Border>("BookmarkEditor")!.IsVisible, Is.False);
            Assert.That(view.FindControl<Beutl.Controls.EmptyState>("BrowserEmptyState")!.IsVisible, Is.False);
            Dispatcher.UIThread.RunJobs();
            Assert.That(view.GetVisualDescendants().OfType<TextBlock>()
                .Where(text => text.IsEffectivelyVisible)
                .Select(text => text.Text), Does.Not.Contain(Strings.NewTab)
                .And.Not.Contain(Strings.WebBrowser)
                .And.Not.Contain(Strings.BrowserStartDescription)
                .And.Not.Contain(Strings.BrowserStartSearch)
                .And.Not.Contain(Strings.BrowserBookmarks));
            Assert.That(profile.Bookmarks.Single().Url, Is.EqualTo(uri.AbsoluteUri));
            vm.CompleteNavigation(WebBrowserTabViewModel.BlankPage, true, false, false);
            Dispatcher.UIThread.RunJobs();
            Assert.That(view.FindControl<ScrollViewer>("BlankPagePanel")!.IsVisible, Is.True);
            var items = view.FindControl<ItemsControl>("BookmarkItems")!;
            Assert.That(items.ItemCount, Is.EqualTo(1));
            Assert.That(items.GetVisualDescendants().OfType<TextBlock>().Select(text => text.Text),
                Does.Contain("example.com").And.Not.Contain(uri.AbsoluteUri));
            items.GetVisualDescendants().OfType<Button>().Single(button => button.Classes.Contains("removeBookmark"))
                .RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.That(profile.Bookmarks, Is.Empty);
            Assert.That(view.FindControl<Beutl.Controls.EmptyState>("BrowserEmptyState")!.IsVisible, Is.True);
            Assert.That(view.FindControl<StackPanel>("BookmarkListPanel")!.IsVisible, Is.False);
            profile.AddBookmark(uri, "Example");
            Dispatcher.UIThread.RunJobs();
            items.GetVisualDescendants().OfType<Button>().Single(button => button.Classes.Contains("openBookmark"))
                .RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.That(vm.CurrentUri, Is.EqualTo(uri));
            Assert.That(view.FindControl<ScrollViewer>("BlankPagePanel")!.IsVisible, Is.False);
            Assert.That(window.GetVisualDescendants().OfType<FAContentDialog>(), Is.Empty);
        }
        finally { window.Close(); }
    }

    [AvaloniaTest]
    [TestCase(320)]
    [TestCase(640)]
    public void BlankPage_RestoresBookmarksAndSwitchesStatesWithoutHorizontalOverflow(int width)
    {
        using var temporary = new TemporaryDirectory();
        string root = temporary.Path;
        var profile = new BrowserProfile(Path.Combine(root, "profile.json"));
        profile.AddBookmark(new Uri("https://www.pexels.com/ja-jp/videos/"), "Pexels — 動画素材");
        profile.AddBookmark(new Uri("https://www.youtube.com/"), "YouTube");
        profile.AddBookmark(new Uri("https://docs.beutl.com/reference/a-long-page-address"),
            "Beutl ドキュメント — エフェクトとアニメーションのリファレンス");
        using var vm = new WebBrowserTabViewModel(new BrowserEditorContext(), WebBrowserTabViewModel.BlankPage,
            new BrowserProfile(Path.Combine(root, "profile.json")));
        using var view = new WebBrowserTabView(url => new NativeWebView { Source = url }, () => (true, null, false));
        view.DataContext = vm;
        var window = new Window
        {
            Content = view,
            Width = width,
            Height = 520,
            RequestedThemeVariant = Avalonia.Styling.ThemeVariant.Dark
        };
        try
        {
            window.Show();
            Dispatcher.UIThread.RunJobs();
            var blank = view.FindControl<ScrollViewer>("BlankPagePanel")!;
            var empty = view.FindControl<Beutl.Controls.EmptyState>("BrowserEmptyState")!;
            var list = view.FindControl<StackPanel>("BookmarkListPanel")!;
            var editor = view.FindControl<Border>("BookmarkEditor")!;
            Assert.That(empty.IsVisible, Is.False);
            Assert.That(list.IsVisible, Is.True);
            Assert.That(blank.Extent.Width, Is.LessThanOrEqualTo(blank.Viewport.Width));
            foreach (var button in list.GetVisualDescendants().OfType<Button>())
            {
                Point position = button.TranslatePoint(default, blank)!.Value;
                Assert.That(position.X, Is.GreaterThanOrEqualTo(0));
                Assert.That(position.X + button.Bounds.Width, Is.LessThanOrEqualTo(blank.Bounds.Width));
            }

            view.FindControl<Button>("AddAnotherBookmarkButton")!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.That(editor.IsVisible, Is.True);
            Assert.That(empty.IsVisible, Is.False);
            Assert.That(list.IsVisible, Is.False);
            view.FindControl<Button>("CancelBookmarkButton")!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.That(editor.IsVisible, Is.False);
            Assert.That(list.IsVisible, Is.True);

            vm.Profile.Bookmarks.Clear();
            Dispatcher.UIThread.RunJobs();
            Assert.That(empty.IsVisible, Is.True);
            Assert.That(list.IsVisible, Is.False);
            Assert.That(blank.Extent.Width, Is.LessThanOrEqualTo(blank.Viewport.Width));
            Point emptyPosition = empty.TranslatePoint(default, blank)!.Value;
            Assert.That(emptyPosition.Y + empty.Bounds.Height / 2, Is.EqualTo(blank.Bounds.Height / 2).Within(1));

            vm.Profile.AddBookmark(new Uri("https://example.com/"), "Example");
            Assert.That(empty.IsVisible, Is.False);
            Assert.That(list.IsVisible, Is.True);
        }
        finally { window.Close(); }
    }

    [AvaloniaTest]
    public async Task PrivacyChanges_CancelPendingSuggestionsAcrossTabsAndClearAddressHistory()
    {
        using var temporary = new TemporaryDirectory();
        string root = temporary.Path;
        var profile = new BrowserProfile(Path.Combine(root, "profile.json"));
        using var firstVm = new WebBrowserTabViewModel(new BrowserEditorContext(), WebBrowserTabViewModel.BlankPage, profile);
        using var secondVm = new WebBrowserTabViewModel(new BrowserEditorContext(), WebBrowserTabViewModel.BlankPage, profile);
        using var first = new WebBrowserTabView(uri => new NativeWebView { Source = uri }, () => (false, null, false));
        using var second = new WebBrowserTabView(uri => new NativeWebView { Source = uri }, () => (false, null, false));
        first.DataContext = firstVm;
        second.DataContext = secondVm;
        var window = new Window { Content = new StackPanel { Children = { first, second } } };
        try
        {
            window.Show();
            var address = first.FindControl<WebBrowserAddressBox>("AddressTextBox")!;
            address.Focus();
            Dispatcher.UIThread.RunJobs();
            var response = new TaskCompletionSource<IReadOnlyList<string>>();
            address.SuggestionDelay = TimeSpan.Zero;
            address.SuggestionProvider = (_, _) => response.Task;
            Task pending = address.RefreshSearchSuggestionsAsync("old query");
            profile.UpdateSettings(BrowserSearchEngine.Bing, false, false);
            response.SetResult(["stale result"]);
            await pending;
            Assert.That(first.FindControl<Popup>("SearchSuggestionsPopup")!.IsOpen, Is.False);
            Assert.That(address.SuggestionsEnabled, Is.False);
            Assert.That(second.FindControl<WebBrowserAddressBox>("AddressTextBox")!.SuggestionsEnabled, Is.False);
            firstVm.CompleteNavigation(new Uri("https://example.com/one"), true, false, false);
            secondVm.CompleteNavigation(new Uri("https://example.com/two"), true, false, false);
            profile.ClearHistory();
            Assert.That(firstVm.AddressSuggestions, Is.Empty);
            Assert.That(secondVm.AddressSuggestions, Is.Empty);
        }
        finally { window.Close(); }
    }

    [AvaloniaTest]
    public async Task PageTools_UseEscapedQueriesAndBoundZoom()
    {
        using var view = new WebBrowserTabView(uri => new NativeWebView { Source = uri }, () => (false, null, false));
        var scripts = new List<string>();
        view.PageScriptRunner = script =>
        {
            scripts.Add(script);
            return Task.FromResult<string?>(script.Contains("const percent") ? "\"true\"" : "{\"Index\":1,\"Count\":2}");
        };
        view.FindControl<Border>("FindPanel")!.IsVisible = true;
        view.FindControl<TextBox>("FindTextBox")!.Text = "quote \" and slash \\";
        await view.FindInPageAsync(0);
        Assert.That(view.FindControl<TextBlock>("FindCountText")!.Text, Does.Contain("1").And.Contain("2"));
        await view.SetPageZoomAsync(300);
        Assert.That(view.FindControl<FAMenuFlyoutItem>("ZoomResetMenuItem")!.Text, Does.EndWith("(200%)"));
        Assert.That(scripts[0], Does.Contain(System.Text.Json.JsonSerializer.Serialize("quote \" and slash \\")));
        await view.SetPageZoomAsync(10);
        Assert.That(view.FindControl<FAMenuFlyoutItem>("ZoomResetMenuItem")!.Text, Does.EndWith("(50%)"));
    }

    [AvaloniaTest]
    [TestCase(320)]
    [TestCase(640)]
    public void SearchSuggestions_DoNotResizePageWhenOpenedOrClosed(int width)
    {
        var uri = new Uri("https://example.com/page");
        using var vm = new WebBrowserTabViewModel(new BrowserEditorContext(), uri);
        using var view = new WebBrowserTabView(url => new NativeWebView { Source = url }, () => (true, null, false));
