using System.Text.Json;
using Avalonia.Controls;
using Avalonia.Headless.NUnit;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Beutl.Api.Services;
using Beutl.Editor.Components.WebBrowserTab;
using Beutl.Editor.Components.WebBrowserTab.ViewModels;
using Beutl.Editor.Components.WebBrowserTab.Views;
using Beutl.Extensibility;
using Beutl.Media.Decoding;
using Beutl.ProjectSystem;
using FluentAvalonia.UI.Controls;

namespace Beutl.HeadlessUITests;

// A BrowserDownloadExtension takes over the files a page offers: the user still confirms each one in the prompt, and
// the file then goes into the project and to the extension instead of through the download options.
[TestFixture]
public sealed class BrowserDownloadExtensionTests
{
    private static readonly Uri s_speechPage = new("https://speech.example/maker");
    private readonly AudioDecoder _decoder = new();

    [SetUp]
    public void RegisterAudioDecoder() => TestShell.Decoders.Register(_decoder);

    [TearDown]
    public void UnregisterAudioDecoder() => TestShell.Decoders.Unregister(_decoder);

    [AvaloniaTest]
    [TestCase(true)]
    [TestCase(false)]
    public async Task DownloadMediaMenuOffersTheCurrentPageBeforeOpeningTheFileOptions(bool handled)
    {
        using var temporary = new TemporaryDirectory();
        var page = new Uri("https://www.youtube.com/watch?v=example&t=3");
        using var browser = Browser.Open(temporary.Path, page);
        var currentVideo = new Uri("https://www.youtube.com/watch?v=second&t=7");
        browser.View.PageScriptRunner = _ => Task.FromResult<string?>(JsonSerializer.Serialize(currentVideo.AbsoluteUri));
        var finished = new TaskCompletionSource<bool>();
        var requests = new List<(IEditorContext, Uri, string?)>();
        browser.Extension.DownloadPage = (editor, address, title, _) =>
        {
            requests.Add((editor, address, title));
            return new ValueTask<bool>(finished.Task);
        };
        var optionsOpened = new List<Uri>();
        browser.View.DownloadOptionsSelector = (uri, _) =>
        {
            optionsOpened.Add(uri);
            return Task.FromResult<WebBrowserTabView.BrowserDownloadOptions?>(null);
        };

        var menu = (FAMenuFlyout)browser.View.FindControl<Button>("BrowserMenuButton")!.Flyout!;
        var download = menu.Items.OfType<FAMenuFlyoutItem>().Single(item => item.Text == Beutl.Language.Strings.WebDownloadMediaMenu);
        download.RaiseEvent(new RoutedEventArgs(FAMenuFlyoutItem.ClickEvent));
        download.RaiseEvent(new RoutedEventArgs(FAMenuFlyoutItem.ClickEvent));
        Assert.That(requests, Is.EqualTo(new[] { ((IEditorContext)browser.Context, currentVideo, (string?)null) }));
        Assert.That(optionsOpened, Is.Empty);
        Assert.That(browser.Extension.Offers, Is.Empty);

        finished.SetResult(handled);
        await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
        Assert.That(optionsOpened, Is.EqualTo(handled ? Array.Empty<Uri>() : new[] { currentVideo }));
    }

    [AvaloniaTest]
    [TestCase(true, true)]
    [TestCase(false, true)]
    [TestCase(true, false)]
    public async Task DownloadMediaMenuUsesTheDisplayedUrlWhenAvailableWithoutExtensions(bool hasProvider, bool isHtml)
    {
        var previous = new Uri("https://player.example/watch?v=first");
        var displayed = new Uri("https://player.example/watch?v=second");
        var context = new BrowserEditorContext(extensions: hasProvider ? new ExtensionProvider(new Beutl.Configuration.ExtensionConfig()) : null);
        using var vm = new WebBrowserTabViewModel(context, previous);
        using var view = CreateView(vm);
        view.PageScriptRunner = _ => Task.FromResult<string?>(isHtml ? displayed.AbsoluteUri : "");

        Task download = view.DownloadMediaAsync(vm.CurrentUri, null, vm.CurrentUri, fromMenu: true);
        var options = (BrowserDownloadOptionsView)view.FindControl<ContentControl>("DownloadOptionsContent")!.Content!;
        options.FindControl<Button>("CancelDownloadOptionsButton")!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        await download;

        Assert.That(options.SourceUrl, Is.EqualTo((isHtml ? displayed : previous).AbsoluteUri));
    }

    [AvaloniaTest]
    [TestCase("GET", true)]
    [TestCase("POST", false)]
    [TestCase(null, false)]
    public void AResponseReachesExtensionsWithTheMethodOfItsRequest(string? method, bool canRequestAgain)
    {
        using var temporary = new TemporaryDirectory();
        using var browser = Browser.Open(temporary.Path, s_speechPage);

        browser.View.OnNativeDownloadRequested(new Uri("https://speech.example/files/speech.mp3"), "speech.mp3",
            new ResponseSource("speech.mp3", method));
        Dispatcher.UIThread.RunJobs();

        BrowserDownloadOffer offer = browser.Extension.Offers.Single();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(offer.RequestMethod, Is.EqualTo(method));
            Assert.That(offer.CanRequestAgain, Is.EqualTo(canRequestAgain));
        }
    }

    [AvaloniaTest]
    public void AFileWithoutASourceReachesExtensionsAsAGet()
    {
        using var temporary = new TemporaryDirectory();
        using var browser = Browser.Open(temporary.Path, s_speechPage);

        browser.View.OnNavigationResponseNotShown(new Uri("https://speech.example/files/speech.mp3"), "speech.mp3");
        Dispatcher.UIThread.RunJobs();

        BrowserDownloadOffer offer = browser.Extension.Offers.Single();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(offer.RequestMethod, Is.EqualTo("GET"));
            Assert.That(offer.CanRequestAgain, Is.True);
        }
    }

    [AvaloniaTest]
    // The browser reads the expression's value back from an envelope of its own. WebView2 returns that envelope as a
    // JSON string and WebKit as it is; either way the extension gets the page's string untouched.
    [TestCase("{\"text\":\"こんにちは\"}", true, TestName = "A JSON string from the page, quoted as WebView2 returns it")]
    [TestCase("{\"text\":\"こんにちは\"}", false, TestName = "A JSON string from the page, as WebKit returns it")]
    [TestCase("\"hello\"", false, TestName = "A string that starts and ends with quotation marks")]
    [TestCase("null", true, TestName = "The string null")]
    [TestCase(null, false, TestName = "An expression whose value is not a string")]
    public async Task AClaimedFileSkipsTheOptionsAndReachesTheExtensionWithWhatThePageShowed(string? pageData, bool quotedByWebView2)
    {
        string envelope = JsonSerializer.Serialize(new { value = pageData });
        string scriptResult = quotedByWebView2 ? JsonSerializer.Serialize(envelope) : envelope;
        using var temporary = new TemporaryDirectory();
        using var browser = Browser.Open(temporary.Path, s_speechPage);
        var scripts = new List<string>();
        browser.View.PageScriptRunner = script =>
        {
            scripts.Add(script);
            return Task.FromResult<string?>(scriptResult);
        };
        var imported = browser.ImportCompletion();

        browser.View.OnGeneratedDownloadRequested(null, "speech.mp3", new GeneratedSource("speech.mp3"));
        Dispatcher.UIThread.RunJobs();
        var progressText = browser.View.FindControl<TextBlock>("DownloadProgressText")!;
        Assert.Multiple(() =>
        {
            // The page was read when it offered the file, before the user confirmed it.
            Assert.That(scripts.Single(), Does.Contain(SpeechSiteExtension.Script));
            Assert.That(progressText.Text, Is.EqualTo(SpeechSiteExtension.Description));
            Assert.That(ToolTip.GetTip(progressText), Is.EqualTo("speech.mp3"));
        });

        browser.Confirm();
        Assert.That(browser.View.FindControl<ContentControl>("DownloadOptionsContent")!.Content,
            Is.Not.InstanceOf<BrowserDownloadOptionsView>());
        await imported.WaitAsync(TimeSpan.FromSeconds(5));

        BrowserDownloadImportContext import = browser.Extension.Imports.Single();
        Assert.Multiple(() =>
        {
            Assert.That(Path.GetDirectoryName(import.FileName), Is.EqualTo(Path.Combine(temporary.Path, "resources", "downloads")));
            Assert.That(File.Exists(import.FileName), Is.True);
            Assert.That(import.PageData, Is.EqualTo(pageData));
            Assert.That(import.EditorContext, Is.SameAs(browser.Context));
            Assert.That(import.Offer.Page, Is.EqualTo(s_speechPage));
            // A blob: address cannot be requested again, so the page that made the file stands for it.
            Assert.That(import.Offer.Source, Is.EqualTo(s_speechPage));
            Assert.That(import.Offer.IsGenerated, Is.True);
            Assert.That(import.Offer.SuggestedName, Is.EqualTo("speech.mp3"));
            Assert.That(browser.Context.Imported, Is.Empty);
            Assert.That(browser.ViewModel.Profile.Downloads.Single().FilePath, Is.EqualTo(import.FileName));
        });
    }

    [AvaloniaTest]
    public async Task AFileTheExtensionDeclinesGoesToTheTimelineAsOneElement()
    {
        using var temporary = new TemporaryDirectory();
        using var browser = Browser.Open(temporary.Path, s_speechPage);
        browser.Extension.Import = (_, _) => ValueTask.FromResult(false);
        var added = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        browser.Context.OnImport = () => added.TrySetResult();

        browser.View.OnGeneratedDownloadRequested(null, "speech.mp3", new GeneratedSource("speech.mp3"));
        Dispatcher.UIThread.RunJobs();
        browser.Confirm();
        await added.Task.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Multiple(() =>
        {
            Assert.That(browser.Extension.Imports, Has.Count.EqualTo(1));
            Assert.That(((ElementSource.File)browser.Context.Imported.Single().Source).FileName,
                Is.EqualTo(browser.Extension.Imports[0].FileName));
        });
    }

    [AvaloniaTest]
    public void AnOfferNoExtensionClaimsKeepsTheDownloadOptions()
    {
        using var temporary = new TemporaryDirectory();
        using var browser = Browser.Open(temporary.Path, new Uri("https://other.example/"));
        var scripts = new List<string>();
        browser.View.PageScriptRunner = script =>
        {
            scripts.Add(script);
            return Task.FromResult<string?>(null);
        };

        browser.View.OnGeneratedDownloadRequested(null, "speech.mp3", new GeneratedSource("speech.mp3"));
        Dispatcher.UIThread.RunJobs();
        Assert.That(browser.View.FindControl<TextBlock>("DownloadProgressText")!.Text, Is.EqualTo("speech.mp3"));
        browser.Confirm();

        Assert.Multiple(() =>
        {
            Assert.That(browser.Extension.Offers.Single().Page, Is.EqualTo(new Uri("https://other.example/")));
            Assert.That(scripts, Is.Empty);
            Assert.That(browser.View.FindControl<ContentControl>("DownloadOptionsContent")!.Content,
                Is.InstanceOf<BrowserDownloadOptionsView>());
            Assert.That(browser.Extension.Imports, Is.Empty);
        });
    }

    [AvaloniaTest]
    public void AnEditorThatCannotSaveIntoAProjectOffersNothingToExtensions()
    {
        var extension = new SpeechSiteExtension();
        var provider = new ExtensionProvider(new Beutl.Configuration.ExtensionConfig());
        provider.AddExtensions(-47004, [extension]);
        // A scene that was never saved has no project folder to put the file in.
        var context = new BrowserEditorContext(new Scene(), extensions: provider);
        using var vm = new WebBrowserTabViewModel(context, s_speechPage);
        using var view = CreateView(vm);
        var window = new Window { Content = view };
        try
        {
            window.Show();
            view.OnNavigationCompleted(null, new WebViewNavigationCompletedEventArgs { Request = s_speechPage, IsSuccess = true });
            view.OnGeneratedDownloadRequested(null, "speech.mp3", new GeneratedSource("speech.mp3"));
            Dispatcher.UIThread.RunJobs();

            Assert.Multiple(() =>
            {
                Assert.That(extension.Offers, Is.Empty);
                Assert.That(view.FindControl<Button>("ConfirmPageDownloadButton")!.IsVisible, Is.True);
                Assert.That(view.FindControl<TextBlock>("DownloadProgressText")!.Text, Is.EqualTo("speech.mp3"));
            });
        }
        finally { window.Close(); }
    }

    [AvaloniaTest]
    public async Task AFailedImportIsReportedAndKeepsTheSavedFile()
    {
        using var temporary = new TemporaryDirectory();
        using var browser = Browser.Open(temporary.Path, s_speechPage);
        browser.Extension.Import = (_, _) => throw new InvalidOperationException("No character for this voice.");
        browser.View.PageScriptRunner = _ => throw new InvalidOperationException("The page has gone.");

        browser.View.OnGeneratedDownloadRequested(null, "speech.mp3", new GeneratedSource("speech.mp3"));
        Dispatcher.UIThread.RunJobs();
        browser.Confirm();
        await WaitUntilAsync(() => browser.Extension.Imports.Count == 1 && !browser.View.FindControl<Button>("DownloadCancelButton")!.IsVisible);

        BrowserDownloadImportContext import = browser.Extension.Imports.Single();
        Assert.Multiple(() =>
        {
            Assert.That(import.PageData, Is.Null);
            Assert.That(File.Exists(import.FileName), Is.True);
            Assert.That(browser.View.FindControl<TextBlock>("DownloadStatusText")!.Text, Is.EqualTo(string.Format(
                Beutl.Language.Strings.WebDownloadImportFailed, Path.GetFileName(import.FileName), "No character for this voice.")));
            Assert.That(browser.Context.Imported, Is.Empty);
        });
    }

    [AvaloniaTest]
    public async Task CancelingWhileTheExtensionImportsReportsACancellationAndKeepsTheFile()
    {
        using var temporary = new TemporaryDirectory();
        using var browser = Browser.Open(temporary.Path, s_speechPage);
        var asking = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        // An extension that asks the user something waits until the prompt's Cancel cancels it.
        browser.Extension.Import = async (_, token) =>
        {
            asking.TrySetResult();
            await Task.Delay(Timeout.Infinite, token);
            return true;
        };

        browser.View.OnGeneratedDownloadRequested(null, "speech.mp3", new GeneratedSource("speech.mp3"));
        Dispatcher.UIThread.RunJobs();
        browser.Confirm();
        await asking.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var cancel = browser.View.FindControl<Button>("DownloadCancelButton")!;
        cancel.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        await WaitUntilAsync(() => !cancel.IsVisible);

        Assert.Multiple(() =>
        {
            Assert.That(browser.View.FindControl<TextBlock>("DownloadStatusText")!.Text,
                Is.EqualTo(Beutl.Language.Strings.WebDownloadCanceled));
            Assert.That(File.Exists(browser.Extension.Imports.Single().FileName), Is.True);
            Assert.That(browser.Context.Imported, Is.Empty);
        });
    }

    [AvaloniaTest]
    public void AFileFromAFrameOfTheNextPageIsNotClaimedForThePageBeingLeft()
    {
        var next = new Uri("https://other.example/");
        using var temporary = new TemporaryDirectory();
        using var browser = Browser.Open(temporary.Path, s_speechPage, includesSubframes: false);
        var scripts = new List<string>();
        // The browser runs scripts of its own when a page loads; only the extension's matter here.
        browser.View.PageScriptRunner = script =>
        {
            if (script.Contains(SpeechSiteExtension.Script, StringComparison.Ordinal)) scripts.Add(script);
            return Task.FromResult<string?>(null);
        };

        // WebView2 can hand over a frame's file of the next page before that page is the committed one.
        browser.View.OnNavigationStarted(null, new WebViewNavigationStartingEventArgs { Request = next });
