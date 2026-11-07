using System.Net.Http;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Headless.NUnit;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Avalonia.Xaml.Interactivity;
using Beutl.Controls;
using Beutl.Editor.Components.WebBrowserTab;
using Beutl.Editor.Components.WebBrowserTab.ViewModels;
using Beutl.Editor.Components.WebBrowserTab.Views;
using Beutl.Editor.Services;
using Beutl.Extensibility;
using Beutl.Language;
using Beutl.ProjectSystem;
using Beutl.Services;
using Beutl.Testing.Headless;
using FluentAvalonia.UI.Controls;
using Moq;

namespace Beutl.HeadlessUITests;

[TestFixture]
public class BrowserToolPanelsTests
{
    [AvaloniaTest]
    [TestCase(320, false)]
    [TestCase(640, false)]
    [TestCase(320, true)]
    [TestCase(640, true)]
    public void Address_input_matches_buttons_and_keeps_focus_and_text_entry(int width, bool light)
    {
        string root = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var uri = new Uri("https://example.com/long/path?q=value");
        using var vm = new WebBrowserTabViewModel(CreateContext(root), uri, new BrowserProfile(Path.Combine(root, "profile.json")));
        using var view = new WebBrowserTabView(_ => new NativeWebView(), () => (false, null, false)) { OpensPageDownloadOptionsDirectly = false };
        view.DataContext = vm;
        vm.CompleteNavigation(uri, true, false, false);
        var window = new Window { Content = view, Width = width, Height = 400, RequestedThemeVariant = light ? ThemeVariant.Light : ThemeVariant.Dark };
        try
        {
            window.Show();
            WebBrowserAddressBox address = view.FindControl<WebBrowserAddressBox>("AddressTextBox")!;
            Button menu = view.FindControl<Button>("BrowserMenuButton")!;
            address.SuggestionsEnabled = false;
            menu.Focus();
            HeadlessTestHelpers.Render();
            Border border = address.GetVisualDescendants().OfType<Border>().Single(b => b.Name == "PART_BorderElement");
            Assert.That(address.Theme, Is.SameAs(view.FindResource("LayerHeaderNameTextBoxTheme")));
            Assert.That(border.BorderThickness, Is.EqualTo(default(Thickness)));
            Assert.That(((ISolidColorBrush)border.Background!).Color.A, Is.Zero);
            CheckHeight();
            HeadlessCapture.SaveIfRequested(window, nameof(BrowserToolPanelsTests), $"address-idle-{width}-{light}");

            window.MouseMove(address.TranslatePoint(new Point(address.Bounds.Width / 2, address.Bounds.Height / 2), window)!.Value);
            HeadlessTestHelpers.Render();
            CheckHeight();
            HeadlessCapture.SaveIfRequested(window, nameof(BrowserToolPanelsTests), $"address-hover-{width}-{light}");

            address.Focus(NavigationMethod.Tab);
            HeadlessTestHelpers.Render();
            CheckHeight();
            Assert.That(address.SelectedText, Is.EqualTo(uri.AbsoluteUri));
            Assert.That(address.BorderThickness, Is.EqualTo(default(Thickness)));
            HeadlessCapture.SaveIfRequested(window, nameof(BrowserToolPanelsTests), $"address-focused-{width}-{light}");
            window.KeyTextInput("検索テスト");
            Assert.That(address.Address, Is.EqualTo("検索テスト"));
            menu.Focus();
            HeadlessTestHelpers.Render();
            Assert.That(address.Text, Is.EqualTo("検索テスト"));
            CheckHeight();

            void CheckHeight()
            {
                Assert.That(address.Bounds.Height, Is.EqualTo(menu.Bounds.Height));
                Assert.That(address.TranslatePoint(default, view)!.Value.Y,
                    Is.EqualTo(menu.TranslatePoint(default, view)!.Value.Y));
            }
        }
        finally { window.Close(); }
    }

    [AvaloniaTest]
    [TestCase(320)]
    [TestCase(640)]
    public async Task PanelsRemainReadableAndDownloadActionsStayVisible(int width)
    {
        string root = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        string file = Path.Combine(root, "森林の木漏れ日.mp4");
        File.WriteAllText(file, "media");
        var profile = new BrowserProfile(Path.Combine(root, "profile.json"));
        profile.AddDownload(new Uri("https://photos.example.com/reference.png"), Path.Combine(root, "reference.png"));
        profile.AddDownload(new Uri("https://videos.example.com/forest.mp4"), file);
        var uri = new Uri("https://example.com/");
        using var vm = new WebBrowserTabViewModel(CreateContext(root), uri, profile);
        using var view = new WebBrowserTabView(url => new NativeWebView { Source = url }, () => (true, null, false)) { OpensPageDownloadOptionsDirectly = false };
        view.DataContext = vm;
        vm.CompleteNavigation(uri, true, false, false);
        var window = new Window { Content = view, Width = width, Height = 640, RequestedThemeVariant = ThemeVariant.Dark };
        try
        {
            window.Show();
            OpenMenu(view, Strings.BrowserDownloads);
            Dispatcher.UIThread.RunJobs();
            AssertFits(view);
            var header = view.FindControl<ToolTabBar>("ToolPanelHeader")!;
            var addressBar = view.FindControl<ToolTabBar>("AddressBar")!;
            var close = view.FindControl<Button>("CloseBrowserPanelButton")!;
            var menu = view.FindControl<Button>("BrowserMenuButton")!;
            double closeRight = close.TranslatePoint(default, header)!.Value.X + close.Bounds.Width;
            double menuRight = menu.TranslatePoint(default, addressBar)!.Value.X + menu.Bounds.Width;
            Assert.Multiple(() =>
            {
                Assert.That(header.Bounds.Height, Is.EqualTo(addressBar.Bounds.Height),
                    "the panel header should match the address bar height");
                Assert.That(header.Bounds.Width - closeRight, Is.EqualTo(addressBar.Bounds.Width - menuRight),
                    "the panel close button should have the same right inset as the address bar menu");
                Assert.That(close.Bounds.Size, Is.EqualTo(menu.Bounds.Size),
                    "the two bars should use the same icon button size");
            });
            HeadlessCapture.SaveIfRequested(window, nameof(BrowserToolPanelsTests), $"history-{width}");
            profile.ClearHistory();
            Dispatcher.UIThread.RunJobs();
            HeadlessCapture.SaveIfRequested(window, nameof(BrowserToolPanelsTests), $"history-empty-{width}");

            Task<WebBrowserTabView.BrowserDownloadOptions?> pending = view.ChooseDownloadOptionsAsync(
                new Uri("https://videos.example.com/forest-light.mp4?download=true"), default);
            Dispatcher.UIThread.RunJobs();
            AssertFits(view);
            var options = (BrowserDownloadOptionsView)view.FindControl<ContentControl>("DownloadOptionsContent")!.Content!;
            var confirm = options.FindControl<Button>("ConfirmDownloadButton")!;
            Assert.That(ToolTip.GetTip(confirm), Is.EqualTo(Strings.BrowserDownloadDragHint));
            // The dialog fades and grows in like the command palette, then settles at rest.
            var card = view.FindControl<Border>("DownloadOptionsCard")!;
            Assert.Multiple(() =>
            {
                Assert.That(card.Opacity, Is.EqualTo(0));
                Assert.That(card.RenderTransform, Is.TypeOf<ScaleTransform>());
            });
            await HeadlessTestHelpers.WaitUntilAsync(
                () => { HeadlessTestHelpers.Render(); return card.Opacity == 1 && card.RenderTransform is null; },
                message: "The download options did not settle open.");
            Point confirmPosition = confirm.TranslatePoint(default, window)!.Value;
            Assert.That(confirmPosition.Y + confirm.Bounds.Height, Is.LessThanOrEqualTo(window.Bounds.Height));
            // The options are a popup under the address bar: on this tall tab their card takes the height of
            // its content, so the download button is not pinned to the bottom of the window.
            Assert.Multiple(() =>
            {
                Assert.That(view.FindControl<Popup>("DownloadOptionsPopup")!.IsOpen, Is.True);
                Assert.That(card.Bounds.Height, Is.LessThan(window.Bounds.Height - addressBar.Bounds.Height));
                Assert.That(confirmPosition.Y + confirm.Bounds.Height,
                    Is.LessThan(window.Bounds.Height - addressBar.Bounds.Height));
                // The popup width is capped (600px, minus the card's side margins) and centered under
                // the address bar, however wide the tab is.
                Assert.That(card.Bounds.Width, Is.LessThanOrEqualTo(600 - 16));
                double cardCenterX = card.TranslatePoint(default, view)!.Value.X + card.Bounds.Width / 2;
                Assert.That(cardCenterX, Is.EqualTo(view.Bounds.Width / 2).Within(2));
            });
            Assert.That(options.SelectedDirectory, Is.EqualTo(Path.Combine(root, "resources", "downloads")));
            HeadlessCapture.SaveIfRequested(window, nameof(BrowserToolPanelsTests), $"download-options-{width}");
            window.Height = 360;
            window.UpdateLayout();
            confirmPosition = confirm.TranslatePoint(default, window)!.Value;
            Assert.That(confirmPosition.Y + confirm.Bounds.Height, Is.LessThanOrEqualTo(window.Bounds.Height));
            Assert.That(confirmPosition.Y, Is.GreaterThan(0));
            view.CloseBrowserPanel();
            Assert.That(await pending, Is.Null);

            window.Height = 220;
            view.PageScriptRunner = _ => Task.FromResult<string?>("{\"Index\":2,\"Count\":24}");
            OpenMenu(view, Strings.BrowserFindMenu);
            view.FindControl<TextBox>("FindTextBox")!.Text = "forest";
            Dispatcher.UIThread.RunJobs();
            await view.FindInPageAsync(0);
            window.UpdateLayout();
            AssertFits(view);
            // The banner popup is width-capped and centered like the download dialog.
            var bannerScroll = view.FindControl<ScrollViewer>("BannerScroll")!;
            await HeadlessTestHelpers.WaitUntilAsync(
                () => { HeadlessTestHelpers.Render(); return bannerScroll.Opacity == 1 && bannerScroll.RenderTransform is null; },
                message: "The find banner did not settle open.");
            var findPanel = view.FindControl<Border>("FindPanel")!;
            double findCenterX = findPanel.TranslatePoint(default, view)!.Value.X + findPanel.Bounds.Width / 2;
            Assert.That(findCenterX, Is.EqualTo(view.Bounds.Width / 2).Within(2));
            Assert.That(view.FindControl<Button>("FindNextButton")!.IsEnabled, Is.True);
            Assert.That(view.FindControl<TextBox>("FindTextBox")!.Bounds.Width, Is.GreaterThan(140));
            Assert.That(view.FindControl<TextBlock>("FindStatusText")!.IsVisible, Is.False);
            Assert.That(view.FindControl<TextBlock>("FindCountText")!.IsEffectivelyVisible, Is.True);
            Assert.That(view.FindControl<TextBlock>("FindCountText")!.Text, Is.EqualTo(string.Format(Strings.BrowserFindCount, 2, 24)));
            HeadlessCapture.SaveIfRequested(window, nameof(BrowserToolPanelsTests), $"find-{width}");
            view.PageScriptRunner = _ => Task.FromResult<string?>("{\"Index\":0,\"Count\":0}");
            await view.FindInPageAsync(0);
            Assert.That(view.FindControl<Button>("FindNextButton")!.IsEnabled, Is.False);
            Assert.That(view.FindControl<TextBlock>("FindStatusText")!.Text, Is.EqualTo(Strings.BrowserFindNoResults));
            HeadlessCapture.SaveIfRequested(window, nameof(BrowserToolPanelsTests), $"find-no-results-{width}");
            view.PageScriptRunner = _ => Task.FromResult<string?>(null);
            await view.FindInPageAsync(0);
            Assert.That(view.FindControl<TextBlock>("FindCountText")!.Text, Is.Empty);
            Assert.That(view.FindControl<TextBlock>("FindStatusText")!.Text, Is.EqualTo(Strings.BrowserFindUnavailable));
            HeadlessCapture.SaveIfRequested(window, nameof(BrowserToolPanelsTests), $"find-unavailable-{width}");
        }
        finally { window.Close(); Directory.Delete(root, true); }
    }

    [AvaloniaTest]
    [TestCase(320)]
    [TestCase(640)]
    public void LongPanelTitlesWrapWithoutClippingOrHidingTheCloseButton(int width)
    {
        using var view = new WebBrowserTabView(_ => new NativeWebView(), () => (false, null, false)) { OpensPageDownloadOptionsDirectly = false };
        var window = new Window { Content = view, Width = width, Height = 360 };
        bool closed = false;
        try
        {
            // A fixed title stays long enough to wrap whichever language and wording the UI uses.
            string title = string.Join(" ", Enumerable.Repeat("Download the requested file", 6));
            view.ShowBrowserPanel(title, new TextBlock { Text = "Content" }, () => closed = true);
            window.Show();
            Dispatcher.UIThread.RunJobs();
            AssertFits(view);

            var header = view.FindControl<ToolTabBar>("ToolPanelHeader")!;
            var addressBar = view.FindControl<ToolTabBar>("AddressBar")!;
            var titleText = view.FindControl<TextBlock>("ToolPanelTitle")!;
            var close = view.FindControl<Button>("CloseBrowserPanelButton")!;
            Point titlePosition = titleText.TranslatePoint(default, header)!.Value;
            Assert.Multiple(() =>
            {
                Assert.That(header.Bounds.Height, Is.GreaterThan(addressBar.Bounds.Height));
                Assert.That(titlePosition.Y, Is.GreaterThanOrEqualTo(0));
                Assert.That(titlePosition.Y + titleText.Bounds.Height, Is.LessThanOrEqualTo(header.Bounds.Height));
                Assert.That(close.IsEffectivelyVisible, Is.True);
            });

            close.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.That(closed, Is.True);
            Assert.That(view.FindControl<Grid>("ToolPanel")!.IsVisible, Is.False);
        }
        finally { window.Close(); }
    }

    [AvaloniaTest]
    [TestCase("navigation", true)]
    [TestCase("zoom", true)]
    [TestCase("same zoom", true)]
    [TestCase("same zoom", false)]
    [TestCase("current", true)]
    [TestCase("current", false)]
    public async Task ZoomFailuresOnlyAffectThePageAndZoomThatRequestedThem(string supersededBy, bool throws)
    {
        using var vm = new WebBrowserTabViewModel(TestShell.CreateEditorContextMock().Object, new Uri("https://original.example/"));
        using var view = new WebBrowserTabView(uri => new NativeWebView { Source = uri }, () => (true, null, false),
            getPageTitle: _ => Task.FromResult<string?>("Page"))
        { DataContext = vm, OpensPageDownloadOptionsDirectly = false };
        var pending = new TaskCompletionSource<string?>();
        view.PageScriptRunner = _ => pending.Task;
        Task zoom = view.SetPageZoomAsync(110);
        view.PageScriptRunner = _ => Task.FromResult<string?>("true");
        if (supersededBy == "navigation")
            view.OnNavigationCompleted(null, new WebViewNavigationCompletedEventArgs
            { Request = new Uri("https://next.example/"), IsSuccess = true });
        else if (supersededBy == "zoom")
            await view.SetPageZoomAsync(120);
        else if (supersededBy == "same zoom")
            await view.SetPageZoomAsync(110);

        view.OnWebMessageReceived(null, new WebMessageReceivedEventArgs
        { Body = """{"kind":"beutl-download","url":"https://files.example/movie.mp4"}""" });
        Dispatcher.UIThread.RunJobs();
        Assert.That(view.FindControl<Button>("ConfirmPageDownloadButton")!.IsVisible, Is.True);
        if (throws) pending.SetException(new InvalidOperationException("The previous script context was destroyed."));
        else pending.SetResult("false");
        await zoom;
        bool current = supersededBy == "current";
        Assert.That(view.FindControl<Button>("ConfirmPageDownloadButton")!.IsVisible, Is.EqualTo(!current));
        Assert.That(view.FindControl<TextBlock>("DownloadStatusText")!.Text,
            Is.EqualTo(current ? Strings.BrowserPageToolsUnavailable : Strings.BrowserPageDownloadRequest));
    }

    [AvaloniaTest]
    public async Task FindFeedbackIndicatesWhenTheMatchLimitIsReached()
    {
        using var view = new WebBrowserTabView(_ => new NativeWebView(), () => (false, null, false)) { OpensPageDownloadOptionsDirectly = false };
        view.FindControl<Border>("FindPanel")!.IsVisible = true;
        view.FindControl<TextBox>("FindTextBox")!.Text = "a";
        view.PageScriptRunner = _ => Task.FromResult<string?>("{\"Index\":1,\"Count\":1000,\"LimitReached\":true}");
        await view.FindInPageAsync(0);
        Assert.That(view.FindControl<TextBlock>("FindCountText")!.Text,
            Is.EqualTo(string.Format(Strings.BrowserFindCount, 1, "1000+")));
        Assert.That(view.FindControl<Button>("FindNextButton")!.IsEnabled, Is.True);
    }

    [AvaloniaTest]
    public async Task FindFeedbackIgnoresResultsFromAnOlderRequest()
    {
        using var view = new WebBrowserTabView(_ => new NativeWebView(), () => (false, null, false)) { OpensPageDownloadOptionsDirectly = false };
        view.FindControl<Border>("FindPanel")!.IsVisible = true;
        var first = new TaskCompletionSource<string?>();
        var second = new TaskCompletionSource<string?>();
        view.PageScriptRunner = _ => first.Task;
        view.FindControl<TextBox>("FindTextBox")!.Text = "first";
        Task oldRequest = view.FindInPageAsync(0);
        view.PageScriptRunner = _ => second.Task;
        view.FindControl<TextBox>("FindTextBox")!.Text = "second";
        Task newRequest = view.FindInPageAsync(0);
        second.SetResult("{\"Index\":2,\"Count\":3}");
        await newRequest;
        first.SetResult("{\"Index\":0,\"Count\":0}");
        await oldRequest;
        Assert.That(view.FindControl<TextBlock>("FindCountText")!.Text, Is.EqualTo(string.Format(Strings.BrowserFindCount, 2, 3)));
        Assert.That(view.FindControl<TextBlock>("FindStatusText")!.IsVisible, Is.False);
        Assert.That(view.FindControl<Button>("FindNextButton")!.IsEnabled, Is.True);
    }

    [AvaloniaTest]
    public void UnsavedProjectsDisableUnavailableChoicesAndOtherTabsKeepTheirSelection()
    {
        var first = new BrowserDownloadOptionsView(new Uri("https://example.com/media.mp4"), "/project-a", "/materials-a", true);
        var second = new BrowserDownloadOptionsView(new Uri("https://example.com/media.mp4"), "/project-b", "/materials-b", true);
        var unsaved = new BrowserDownloadOptionsView(new Uri("https://example.com/media.mp4"), null, "/materials", false);
        var window = new Window { Content = new StackPanel { Children = { first, second, unsaved } } };
        try
        {
            window.Show();
            second.FindControl<RadioButton>("MaterialsDestination")!.IsChecked = true;
            Assert.That(first.SelectedDirectory, Is.EqualTo("/project-a"));
            Assert.That(second.SelectedDirectory, Is.EqualTo("/materials-b"));
            Assert.That(unsaved.SelectedDirectory, Is.EqualTo("/materials"));
            Assert.That(unsaved.FindControl<RadioButton>("ProjectDestination")!.IsEnabled, Is.False);
            Assert.That(unsaved.FindControl<CheckBox>("AddToTimelineCheckBox")!.IsEnabled, Is.False);
            Assert.That(unsaved.AddToTimeline, Is.False);
        }
        finally { window.Close(); }
    }

    [AvaloniaTest]
    public void CustomDestination_PicksFolderBeforeConfirmingAndDragRequiresIt()
    {
        // The remembered folder is process-wide: another test that picks one must not change this test's start.
        string? remembered = BrowserDownloadOptionsView.RememberedCustomDirectory;
        BrowserDownloadOptionsView.RememberedCustomDirectory = null;
        var options = new BrowserDownloadOptionsView(new Uri("https://example.com/media.mp4"), "/project", "/materials", true);
        var window = new Window { Content = options, Width = 480, Height = 640 };
        try
        {
            window.Show();
            bool confirmed = false;
            options.Confirmed += () => confirmed = true;
            var custom = options.FindControl<RadioButton>("CustomDestination")!;
            var browse = options.FindControl<Button>("BrowseCustomDestinationButton")!;
            var confirm = options.FindControl<Button>("ConfirmDownloadButton")!;
            var behavior = Interaction.GetBehaviors(confirm).OfType<BrowserDownloadDragBehavior>().Single();
            options.DragDataFactory = directory => new BrowserDownloadDragData("media.mp4",
                "https://example.com/media.mp4", Task.FromResult<string?>(directory));

            Assert.That(browse.IsEnabled, Is.False);
            custom.IsChecked = true;
            Assert.That(browse.IsEnabled, Is.True);
            Assert.That(options.SelectedDirectory, Is.Null);
            // No folder has been picked, so a drag cannot start a download to nowhere.
            Assert.That(behavior.CreateDragData!(), Is.Null);

            // Canceling the picker at confirm keeps the options open and confirms nothing.
            options.FolderPicker = () => Task.FromResult<string?>(null);
            confirm.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Dispatcher.UIThread.RunJobs();
            Assert.That(confirmed, Is.False);
            Assert.That(options.SelectedDirectory, Is.Null);

            // Browsing picks the folder, and the choice is then offered for the next download.
            options.FolderPicker = () => Task.FromResult<string?>("/custom-folder");
            browse.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Dispatcher.UIThread.RunJobs();
            Assert.That(options.CustomDirectory, Is.EqualTo("/custom-folder"));
            Assert.That(options.SelectedDirectory, Is.EqualTo("/custom-folder"));
            Assert.That(options.GetVisualDescendants().OfType<TextBlock>().Select(text => text.Text),
                Does.Contain("/custom-folder"));
            Assert.That(behavior.CreateDragData!()?.File.Result, Is.EqualTo("/custom-folder"));

            var next = new BrowserDownloadOptionsView(new Uri("https://example.com/media.mp4"), "/project", "/materials", true);
            Assert.That(next.CustomDirectory, Is.EqualTo("/custom-folder"));
            Assert.That(next.SelectedDirectory, Is.EqualTo("/project"));

            confirm.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Dispatcher.UIThread.RunJobs();
            Assert.That(confirmed, Is.True);
        }
        finally
        {
            window.Close();
            BrowserDownloadOptionsView.RememberedCustomDirectory = remembered;
        }
    }

    [AvaloniaTest]
    public void SupersededFolderPick_DoesNotReplaceNewerFolder()
    {
        string? remembered = BrowserDownloadOptionsView.RememberedCustomDirectory;
        BrowserDownloadOptionsView.RememberedCustomDirectory = null;
        var options = new BrowserDownloadOptionsView(new Uri("https://example.com/media.mp4"), "/project", "/materials", true);
        var window = new Window { Content = options, Width = 480, Height = 640 };
        try
        {
            window.Show();
            var browse = options.FindControl<Button>("BrowseCustomDestinationButton")!;
            var picks = new List<TaskCompletionSource<string?>>();
            options.FolderPicker = () =>
            {
                var pick = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
                picks.Add(pick);
                return pick.Task;
            };

            browse.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            browse.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Dispatcher.UIThread.RunJobs();
            Assert.That(picks, Has.Count.EqualTo(2));

            picks[1].SetResult("/new-folder");
            Dispatcher.UIThread.RunJobs();
            Assert.That(options.CustomDirectory, Is.EqualTo("/new-folder"));

            // The earlier picker finishes last; its folder must not replace the newer pick.
            picks[0].SetResult("/old-folder");
            Dispatcher.UIThread.RunJobs();
            Assert.That(options.CustomDirectory, Is.EqualTo("/new-folder"));
