using Beutl.Media;
using Beutl.Media.Html;
using Beutl.Media.Pixel;

namespace Beutl.Html.Tests;

/// <summary>The engine's browser, backed by the worker: what it opens, what it draws, and what it does without CEF.</summary>
[TestFixture]
[NonParallelizable]
public sealed class CefHtmlPageProviderTests
{
    private HtmlWorkerProcess? _process;
    private string? _scratch;

    [TearDown]
    public void StopWorker()
    {
        _process?.Dispose();
        if (_scratch is not null && Directory.Exists(_scratch))
        {
            Directory.Delete(_scratch, recursive: true);
        }

        _scratch = null;
    }

    private string WritePage(string html)
    {
        _scratch ??= Path.Combine(Path.GetTempPath(), "beutl-html-provider-" + Guid.NewGuid().ToString("N"));
        string folder = Path.Combine(_scratch, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, "index.html"), html);
        return folder;
    }

    private CefHtmlPageProvider CreateProvider(Func<string?> root, ICefInstallPolicy? policy = null)
    {
        _process = new HtmlWorkerProcess(root, AppContext.BaseDirectory);
        return new CefHtmlPageProvider(policy, new HtmlWorkerClient(_process));
    }

    private static HtmlPageRequest Request(string page, int width = 400, int height = 200, float scale = 1f)
        => new(CefTestEnvironment.PageFolder(page), "index.html", width, height, scale);

    [Test]
    public void A_page_file_that_is_not_there_is_reported_without_starting_a_worker()
    {
        CefHtmlPageProvider provider = CreateProvider(() => null);

        HtmlPageException? failure = Assert.Throws<HtmlPageException>(
            () => provider.Open(new HtmlPageRequest(Path.GetTempPath(), "beutl-missing-" + Guid.NewGuid().ToString("N") + ".html", 8, 8), CancellationToken.None));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(failure!.Failure, Is.EqualTo(HtmlPageFailure.PageMissing));
            Assert.That(_process!.IsRunning, Is.False);
        }
    }

    [Test]
    public void Without_CEF_the_browser_is_reported_as_missing_and_the_policy_is_asked_once()
    {
        int asked = 0;
        CefHtmlPageProvider provider = CreateProvider(() => null, new DelegatePolicy((CancellationToken _, out string? failure) =>
        {
            asked++;
            failure = "Not installed, and the person said no.";
            return false;
        }));

        HtmlPageException? failure = Assert.Throws<HtmlPageException>(() => provider.Open(Request("seek-box"), CancellationToken.None));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(failure!.Failure, Is.EqualTo(HtmlPageFailure.RendererMissing));
            Assert.That(failure.Message, Is.EqualTo("Not installed, and the person said no."));
            Assert.That(asked, Is.EqualTo(1));
        }
    }

    // A browser that is being downloaded is not one that cannot be had: the engine reports the first as waiting and the second as a failure.
    [TestCase(true, HtmlPageFailure.RendererInstalling, TestName = "A_policy_that_is_downloading_CEF_makes_the_page_fail_as_installing")]
    [TestCase(false, HtmlPageFailure.RendererMissing, TestName = "A_policy_that_cannot_install_CEF_makes_the_page_fail_as_missing")]
    public void A_page_fails_as_installing_only_when_the_policy_says_that_CEF_is_being_downloaded(bool installing, HtmlPageFailure expected)
    {
        var policy = new ResultPolicy(new CefInstallResult(false, "The reason.", installing));
        CefHtmlPageProvider provider = CreateProvider(() => null, policy);

        HtmlPageException? failure = Assert.Throws<HtmlPageException>(() => provider.Open(Request("seek-box"), CancellationToken.None));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(failure!.Failure, Is.EqualTo(expected));
            Assert.That(failure.Message, Is.EqualTo("The reason."));
            Assert.That(policy.Asked, Is.EqualTo(1));
        }
    }

    [Test]
    public void A_worker_that_did_not_start_in_time_is_a_failed_open_and_not_a_cancellation()
    {
        CefHtmlPageProvider provider = CreateProvider(() => null);
        // The same OperationCanceledException as a start-up deadline throws, from the same place and with the caller's token
        // still live, which a worker that was shut down while the page waited for it throws at once.
        _process!.Dispose();

        HtmlPageException? failure = Assert.Throws<HtmlPageException>(() => provider.Open(Request("seek-box"), CancellationToken.None));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(failure!.Failure, Is.EqualTo(HtmlPageFailure.Failed));
            Assert.That(failure.InnerException, Is.InstanceOf<OperationCanceledException>());
            Assert.That(failure.Message, Does.Contain("did not start in time"));
        }
    }

    [Test]
    public void A_cancellation_by_the_caller_stays_a_cancellation()
    {
        CefHtmlPageProvider provider = CreateProvider(() => null);
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();

        Assert.Catch<OperationCanceledException>(() => provider.Open(Request("seek-box"), cancellation.Token));
    }

    [Test]
    public void Without_a_policy_the_browser_is_reported_as_missing_too()
    {
        CefHtmlPageProvider provider = CreateProvider(() => null);

        HtmlPageException? failure = Assert.Throws<HtmlPageException>(() => provider.Open(Request("seek-box"), CancellationToken.None));

        Assert.That(failure!.Failure, Is.EqualTo(HtmlPageFailure.RendererMissing));
    }

    [Test]
    public void A_policy_that_cannot_install_is_not_asked_again_by_the_same_open()
    {
        int asked = 0;
        // It says it installed, but CEF is still not there: the page is not opened in a loop.
        CefHtmlPageProvider provider = CreateProvider(() => null, new DelegatePolicy((CancellationToken _, out string? failure) =>
        {
            asked++;
            failure = null;
            return true;
        }));

        HtmlPageException? failure = Assert.Throws<HtmlPageException>(() => provider.Open(Request("seek-box"), CancellationToken.None));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(failure!.Failure, Is.EqualTo(HtmlPageFailure.RendererMissing));
            Assert.That(asked, Is.EqualTo(1));
        }
    }

    [Test]
    public void A_policy_that_installs_lets_the_same_open_go_on_and_draw_the_page()
    {
        CefTestEnvironment.RequireRenderer();
        bool installed = false;
        CefHtmlPageProvider provider = CreateProvider(() => installed ? CefTestEnvironment.Root : null, new DelegatePolicy((CancellationToken _, out string? failure) =>
        {
            installed = true;
            failure = null;
            return true;
        }));

        using IHtmlPage page = provider.Open(Request("seek-box"), CancellationToken.None);
        using Bitmap frame = page.Render(0.5, null, CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(installed, Is.True);
            Assert.That(page.HasFrameContract, Is.True);
            Assert.That(page.Duration, Is.EqualTo(2.0));
            Assert.That(frame.Width, Is.EqualTo(400));
            Assert.That(frame.Height, Is.EqualTo(200));
        }
    }

    [Test]
    public void A_page_is_drawn_as_premultiplied_srgb_pixels_that_are_transparent_where_nothing_is_drawn()
    {
        CefTestEnvironment.RequireRenderer();
        CefHtmlPageProvider provider = CreateProvider(() => CefTestEnvironment.Root);

        using IHtmlPage page = provider.Open(Request("alpha", 400, 200), CancellationToken.None);
        using Bitmap frame = page.Render(0, null, CancellationToken.None);

        Bgra8888 half = frame.GetRow<Bgra8888>(50)[50];
        Bgra8888 solid = frame.GetRow<Bgra8888>(50)[150];
        Bgra8888 empty = frame.GetRow<Bgra8888>(150)[300];
        using (Assert.EnterMultipleScope())
        {
            Assert.That(frame.ColorType, Is.EqualTo(BitmapColorType.Bgra8888));
            Assert.That(frame.AlphaType, Is.EqualTo(BitmapAlphaType.Premul));
            Assert.That(frame.ColorSpace.IsSrgb, Is.True);
            Assert.That((solid.B, solid.G, solid.R, solid.A), Is.EqualTo(((byte)255, (byte)0, (byte)0, (byte)255)));
            // Half red over nothing, multiplied by its alpha: red is half, and so is alpha.
            Assert.That(half.A, Is.InRange(126, 129));
            Assert.That(half.R, Is.InRange(126, 129));
            Assert.That((half.G, half.B), Is.EqualTo(((byte)0, (byte)0)));
            Assert.That((empty.B, empty.G, empty.R, empty.A), Is.EqualTo(((byte)0, (byte)0, (byte)0, (byte)0)));
        }
    }

    [Test]
    public void A_page_is_seeked_to_each_time_it_is_asked_to_draw_and_is_drawn_at_twice_the_density_when_asked()
    {
        CefTestEnvironment.RequireRenderer();
        CefHtmlPageProvider provider = CreateProvider(() => CefTestEnvironment.Root);

        using IHtmlPage page = provider.Open(Request("seek-box", 400, 200, 2f), CancellationToken.None);
        using Bitmap atStart = page.Render(0, null, CancellationToken.None);
        using Bitmap atHalf = page.Render(0.5, null, CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That((atStart.Width, atStart.Height), Is.EqualTo((800, 400)));
            // The box is 100 CSS pixels wide, at 0 and then at 100 pixels.
            Assert.That(atStart.GetRow<Bgra8888>(200)[100].R, Is.EqualTo(255));
            Assert.That(atStart.GetRow<Bgra8888>(200)[300].A, Is.Zero);
            Assert.That(atHalf.GetRow<Bgra8888>(200)[100].A, Is.Zero);
            Assert.That(atHalf.GetRow<Bgra8888>(200)[300].R, Is.EqualTo(255));
        }
    }

    [Test]
    public void The_variables_given_to_a_page_are_the_ones_it_reads_and_a_change_loads_it_again()
    {
        CefTestEnvironment.RequireRenderer();
        CefHtmlPageProvider provider = CreateProvider(() => CefTestEnvironment.Root);

        using IHtmlPage page = provider.Open(
            Request("variables-seek", 100, 100) with { VariablesJson = """{"color":"#ff0000"}""" }, CancellationToken.None);
        using Bitmap red = page.Render(0, """{"color":"#ff0000"}""", CancellationToken.None);
        using Bitmap blue = page.Render(0, """{"color":"#0000ff"}""", CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(red.GetRow<Bgra8888>(50)[50].R, Is.EqualTo(255));
            Assert.That(blue.GetRow<Bgra8888>(50)[50].B, Is.EqualTo(255));
            Assert.That(blue.GetRow<Bgra8888>(50)[50].R, Is.Zero);
        }
    }

    // A syntax error stops the page from defining the contract, and both are said once, with the first frame that draws the page.
    [Test]
    public void A_syntax_error_while_the_page_loads_is_reported_with_the_first_frame_and_not_the_second()
    {
        CefTestEnvironment.RequireRenderer();
        CefHtmlPageProvider provider = CreateProvider(() => CefTestEnvironment.Root);
        string folder = WritePage("""
            <!doctype html>
            <html>
            <head><meta charset="utf-8"><style>html, body { margin: 0; background: transparent; }</style></head>
            <body>
            <div id="box" style="position:absolute;left:0;top:0;width:20px;height:20px;background:#f00"></div>
            <script>
              function broken( {
            </script>
            </body>
            </html>
            """);

        using IHtmlPage page = provider.Open(new HtmlPageRequest(folder, "index.html", 100, 100), CancellationToken.None);
        using HtmlFrame first = page.RenderFrame(0, null, CancellationToken.None);
        using HtmlFrame second = page.RenderFrame(0.5, null, CancellationToken.None);

        string[] syntax = [.. first.Warnings.Where(w => w.StartsWith("console: Uncaught SyntaxError", StringComparison.Ordinal))];
        using (Assert.EnterMultipleScope())
        {
            Assert.That(syntax, Has.Length.EqualTo(1));
            Assert.That(syntax[0], Does.Match(@"\(index\.html:\d+\)$"));
            Assert.That(syntax[0], Does.Contain("Uncaught SyntaxError"));
            Assert.That(first.Warnings, Has.Some.Contain("window.__hf"), "the contract that the syntax error kept the page from defining");
            Assert.That(first.Warnings, Has.None.Contain("hc-"));
            Assert.That(first.Warnings, Has.None.Contain(".invalid"));
            Assert.That(second.Warnings, Is.Empty, "the load warnings are said with the first frame only.");
        }
    }

    // What the page writes to its console, what the browser refuses, and what a frame could not load are all said with the first frame,
    // alongside what its seek reported there; the frame at another time says only its own seek.
    [Test]
    public void What_the_page_reported_while_it_loaded_is_with_the_first_frame_and_the_seek_is_with_its_own()
    {
        CefTestEnvironment.RequireRenderer();
        CefHtmlPageProvider provider = CreateProvider(() => CefTestEnvironment.Root);
        string folder = WritePage("""
            <!doctype html>
            <html>
            <head>
            <meta charset="utf-8">
            <style>html, body { margin: 0; background: transparent; }</style>
            <script src="https://example.com/blocked.js"></script>
            </head>
            <body>
            <iframe src="data:text/html,hi"></iframe>
            <script>
              console.error('load failed');
              window.__hf = {
                duration: 1,
                seek: function (t) { console.error('seek at ' + t); }
              };
            </script>
            </body>
            </html>
            """);

        using IHtmlPage page = provider.Open(new HtmlPageRequest(folder, "index.html", 100, 100), CancellationToken.None);
        using HtmlFrame first = page.RenderFrame(0, null, CancellationToken.None);
        using HtmlFrame second = page.RenderFrame(0.5, null, CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(first.Warnings, Has.Some.EqualTo("console: load failed"));
            Assert.That(first.Warnings, Has.Some.Contain("https://example.com/blocked.js"), "the refused script");
            Assert.That(first.Warnings, Has.Some.StartsWith("blocked request: data:text/html"));
            Assert.That(first.Warnings, Has.Some.StartsWith("a frame did not load:"));
