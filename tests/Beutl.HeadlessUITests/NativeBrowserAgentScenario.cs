using System.Diagnostics;
using System.Text.RegularExpressions;
using Avalonia.Controls;
using Avalonia.Platform;
using Beutl.AgentHost;
using Beutl.AgentToolkit.Browser;
using Beutl.AgentToolkit.Common;
using Beutl.Editor.Components.WebBrowserTab;
using Beutl.Editor.Components.WebBrowserTab.ViewModels;
using Beutl.Editor.Components.WebBrowserTab.Views;
using Beutl.Extensibility;
using Beutl.ProjectSystem;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using ModelContextProtocol.Protocol;
using SkiaSharp;
using static Beutl.Controls.ObjCRuntime;

namespace Beutl.HeadlessUITests;

// The browser tools against the system's own web view: the page script must read, click, type and evaluate in
// each engine, and each engine hands its answer back in its own form.
internal static partial class NativeBrowserFrameTestHost
{
    private const string AgentPage = """
        <!doctype html><html><head><meta charset="utf-8"><title>Sound shop</title>
        <meta http-equiv="Content-Security-Policy" content="script-src 'unsafe-inline'">
        <style>body{margin:0;font:14px sans-serif} #tall{height:3000px}</style></head><body>
        <nav aria-label="Main"><a id="next" href="/next">Next page</a></nav>
        <main>
        <h1>Free sound effects</h1>
        <p>雨の音 and <b>royalty free</b> sounds.</p>
        <form onsubmit="window.submitted=(window.submitted||0)+1; return false;">
          <label for="q">Search sounds</label> <input id="q" type="search" placeholder="e.g. rain">
          <input id="pw" type="password" aria-label="Password">
          <button>Search</button>
        </form>
        <button id="dl" onclick="window.downloads=(window.downloads||0)+1">Download rain</button>
        <div id="menu" onmouseenter="document.getElementById('sub').hidden=!document.getElementById('sub').hidden">Formats<div id="sub" hidden>Lossless only</div></div>
        <button id="del" onclick="window.deleted = confirm('Delete rain?')">Delete</button>
        <button id="later" onclick="setTimeout(() => { document.getElementById('status').textContent = 'Results ready'; }, 600)">Load results</button>
        <div id="status"></div>
        <input id="trap" aria-label="Trap" onkeydown="document.getElementById('pw').focus()">
        <iframe id="frame" src="/frame"></iframe>
        <p id="long"></p>
        <script>document.getElementById('long').textContent = 'start ' + '雨😀'.repeat(900) + ' end';</script>
        <div id="tall">tall</div>
        </main>
        <script>window.addEventListener('load', () => window.invokeCSharpAction('ready'));</script>
        </body></html>
        """;

    private static async Task CheckAgentToolsAsync(Window window, CancellationToken token)
    {
        await using var server = WebApplication.CreateSlimBuilder().Build();
        server.Urls.Add("http://127.0.0.1:0");
        server.MapGet("/", () => Results.Content(AgentPage, "text/html"));
        server.MapGet("/frame", () => Results.Content(
            "<!doctype html><button onclick=\"confirm('Frame?')\">In frame</button><input aria-label='Frame field'>", "text/html"));
        server.MapGet("/next", () => Results.Content(
            "<!doctype html><title>Second page</title><h1>Second page</h1>"
            + "<script>window.addEventListener('load', () => window.invokeCSharpAction('ready'));</script>", "text/html"));
        await server.StartAsync(token);
        var page = new Uri(server.Urls.Single() + "/");

        var browser = new NativeWebView();
        using var vm = new WebBrowserTabViewModel(new BrowserEditorContext(), page);
        using var view = new WebBrowserTabView(uri =>
        {
            browser.Source = uri;
            return browser;
        }, () => (true, null, false))
        { DataContext = vm };
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        browser.WebMessageReceived += (_, e) =>
        {
            if (e.Body == "ready") ready.TrySetResult();
        };
        browser.EnvironmentRequested += (_, e) =>
        {
            if (e is AppleWKWebViewEnvironmentRequestedEventArgs apple) apple.NonPersistentDataStore = true;
        };
        window.Content = view;
        await ready.Task.WaitAsync(token);

        // The user's answer is the headless tests' subject; here agents are allowed up front.
        BrowserAgentPermissions.Allow(vm.Profile, always: false);
        var tools = new BrowserTools(new TabDriver(vm));

        BrowserReadPageResponse outline = Value(await tools.BrowserReadPage(cancellationToken: token));
        Console.WriteLine(outline.Content);
        Assert.Multiple(() =>
        {
            Assert.That(outline.Page.Title, Is.EqualTo("Sound shop"));
            Assert.That(outline.Content, Does.Contain("heading \"Free sound effects\""));
            Assert.That(outline.Content, Does.Contain("link \"Next page\""));
            // Text outside ASCII survives the engine's own encoding of the answer.
            Assert.That(outline.Content, Does.Contain("text \"雨の音 and royalty free sounds.\""));
            Assert.That(outline.Viewport.PageHeight, Is.GreaterThan(3000));
        });
        string search = Regex.Match(outline.Content, @"searchbox ""Search sounds"" \[(e\w+)\]").Groups[1].Value;
        string password = Regex.Match(outline.Content, @"textbox ""Password"" \[(e\w+)\]").Groups[1].Value;
        Assert.That(search, Is.Not.Empty);
        Assert.That(password, Is.Not.Empty);

        BrowserTypeResponse typed = Value(await tools.BrowserType("heavy rain", @ref: search, pressEnter: true, cancellationToken: token));
        Assert.Multiple(() =>
        {
            Assert.That(typed.Value, Is.EqualTo("heavy rain"));
            Assert.That(typed.EnterAction, Is.EqualTo("submit"));
        });
        Assert.That(Value(await tools.BrowserEvaluate("[window.submitted, document.getElementById('q').value]", cancellationToken: token)).Result,
            Is.EqualTo("[1,\"heavy rain\"]"));
        Assert.That((await tools.BrowserType("secret", @ref: password, cancellationToken: token)).Error?.Code,
            Is.EqualTo(ErrorCode.ValidationRejected));

        BrowserFindResponse found = Value(await tools.BrowserFind(query: "download", cancellationToken: token));
        Assert.That(found.Matches.Select(match => match.Element), Has.Some.StartsWith("button \"Download rain\""));
        Value(await tools.BrowserClick(@ref: found.Matches[0].Ref, cancellationToken: token));
        Assert.That(Value(await tools.BrowserEvaluate("window.downloads", cancellationToken: token)).Result, Is.EqualTo("1"));

        // Statements run as a function body, with await, even though the page forbids eval.
        BrowserEvaluateResponse awaited = Value(await tools.BrowserEvaluate(
            "await new Promise(done => setTimeout(done, 20));\nconst values = [1, 2];\nreturn values;", cancellationToken: token));
        Assert.That(awaited.Result, Is.EqualTo("[1,2]"));
        Assert.That(Value(await tools.BrowserEvaluate("(() => { throw new TypeError('boom') })()", cancellationToken: token)).Exception,
            Does.Contain("boom"));
        Assert.That((await tools.BrowserEvaluate("return (", cancellationToken: token)).Error?.Code, Is.EqualTo(ErrorCode.ValidationRejected));
        // A script whose answer was lost has run, and does not run again.
        Assert.That(Value(await new BrowserTools(new TabDriver(vm, losesFirstAnswer: true)).BrowserEvaluate(
            "window.ran = (window.ran || 0) + 1", cancellationToken: token)).Result, Is.EqualTo("1"));
        Assert.That(Value(await tools.BrowserEvaluate("window.ran", cancellationToken: token)).Result, Is.EqualTo("1"));

        // What a script shows on hover appears, and is read after it.
        string menu = Value(await tools.BrowserFind(selector: "#menu", cancellationToken: token)).Matches.Single().Ref;
        Assert.That(outline.Content, Does.Not.Contain("Lossless only"));
        Value(await tools.BrowserHover(@ref: menu, cancellationToken: token));
        Assert.That(Value(await tools.BrowserReadPage(@ref: menu, cancellationToken: token)).Content, Does.Contain("Lossless only"));

        // The pointer is already there, so what it opened on entering stays open.
        Value(await tools.BrowserHover(@ref: menu, cancellationToken: token));
        Assert.That(Value(await tools.BrowserReadPage(@ref: menu, cancellationToken: token)).Content, Does.Contain("Lossless only"));

        // A key whose handler moves the focus to the password field types nothing there.
        string trap = Value(await tools.BrowserFind(selector: "#trap", cancellationToken: token)).Matches.Single().Ref;
        Assert.That((await tools.BrowserPressKey("x", @ref: trap, cancellationToken: token)).Error?.Code, Is.EqualTo(ErrorCode.ValidationRejected));
        Assert.That(Value(await tools.BrowserEvaluate("document.getElementById('pw').value", cancellationToken: token)).Result, Is.EqualTo("\"\""));

        // A confirm the page opens does not hold the page up: it is cancelled, unless the agent chose OK beforehand.
        string delete = Value(await tools.BrowserFind(selector: "#del", cancellationToken: token)).Matches.Single().Ref;
        Assert.That(Value(await tools.BrowserClick(@ref: delete, cancellationToken: token)).Dialogs,
            Is.EqualTo(new[] { new BrowserDialog("confirm", "Delete rain?", false) }));
        Value(await tools.BrowserHandleDialog(true, message: "Delete rain?", cancellationToken: token));
        Assert.That(Value(await tools.BrowserClick(@ref: delete, cancellationToken: token)).Dialogs,
            Is.EqualTo(new[] { new BrowserDialog("confirm", "Delete rain?", true) }));

        // The chosen answer is for the next action alone. An action that opens no dialog uses it up, and one
        // chosen for another message does not apply, so neither says OK to this confirm.
        Value(await tools.BrowserHandleDialog(true, cancellationToken: token));
        Value(await tools.BrowserHover(@ref: menu, cancellationToken: token));
        Assert.That(Value(await tools.BrowserClick(@ref: delete, cancellationToken: token)).Dialogs!.Single().Accepted, Is.False);
        Value(await tools.BrowserHandleDialog(true, message: "Delete everything?", cancellationToken: token));
        Assert.That(Value(await tools.BrowserClick(@ref: delete, cancellationToken: token)).Dialogs!.Single().Accepted, Is.False);
        Value(await tools.BrowserHandleDialog(true, cancellationToken: token));
        Value(await tools.BrowserClick(@ref: delete, cancellationToken: token));
        Assert.That(Value(await tools.BrowserEvaluate("window.deleted", cancellationToken: token)).Result, Is.EqualTo("true"));

        // A frame has its own confirm, which is answered as the page's own is.
        BrowserMatch inner = Value(await tools.BrowserFind(query: "In frame", cancellationToken: token)).Matches[0];
        Assert.That(Value(await tools.BrowserClick(@ref: inner.Ref, cancellationToken: token)).Dialogs,
            Is.EqualTo(new[] { new BrowserDialog("confirm", "Frame?", false) }));

        // The focus can be in the frame, where text without a ref then goes.
        BrowserMatch field = Value(await tools.BrowserFind(query: "Frame field", cancellationToken: token)).Matches[0];
        Value(await tools.BrowserClick(@ref: field.Ref, cancellationToken: token));
        BrowserTypeResponse framed = Value(await tools.BrowserType("in the frame", cancellationToken: token));
        Assert.That(framed.Value, Is.EqualTo("in the frame"));
        Assert.That(framed.Element, Does.Contain(field.Ref));

        // A paragraph longer than a part goes on in the next one, with nothing left out and no character cut in half.
        var article = new System.Text.StringBuilder();
        int? cursor = 0;
        while (cursor is { } from)
        {
            BrowserReadPageResponse part = Value(await tools.BrowserReadPage(
                mode: "text", cursor: from, maxChars: 1000, cancellationToken: token));
            Assert.That(part.Content.Length, Is.LessThanOrEqualTo(1000));
            article.Append(part.Content);
            cursor = part.NextCursor;
        }
        Assert.That(article.ToString(), Does.Contain("start " + string.Concat(Enumerable.Repeat("雨😀", 900)) + " end"));

        // Content that arrives later is waited for, and a wait for what never comes ends in time.
        string later = Value(await tools.BrowserFind(selector: "#later", cancellationToken: token)).Matches.Single().Ref;
        Value(await tools.BrowserClick(@ref: later, cancellationToken: token));
        BrowserWaitResponse waited = Value(await tools.BrowserWaitFor(text: "results READY", seconds: 10, cancellationToken: token));
        Assert.Multiple(() =>
        {
            Assert.That(waited.Satisfied, Is.True);
            Assert.That(waited.Matched, Is.EqualTo("text"));
        });
        Assert.That(Value(await tools.BrowserWaitFor(text: "never shown", seconds: 0.5, cancellationToken: token)).Satisfied, Is.False);

        BrowserScrollResponse scrolled = Value(await tools.BrowserScroll(to: "bottom", cancellationToken: token));
        Assert.Multiple(() =>
        {
            Assert.That(scrolled.Moved, Is.True);
            Assert.That(scrolled.ScrollTop, Is.EqualTo(scrolled.MaxScrollTop).Within(1));
        });

        // A click that leaves the page is waited for, and its refs end with the page.
        string next = Value(await tools.BrowserFind(selector: "#next", cancellationToken: token)).Matches.Single().Ref;
        BrowserClickResponse clicked = Value(await tools.BrowserClick(@ref: next, cancellationToken: token));
        Assert.Multiple(() =>
        {
            Assert.That(clicked.Page.Url, Is.EqualTo(new Uri(page, "/next").AbsoluteUri));
            Assert.That(clicked.Page.IsLoading, Is.False);
        });
        Assert.That(Value(await tools.BrowserReadPage(mode: "text", cancellationToken: token)).Content, Is.EqualTo("# Second page"));
        Assert.That((await tools.BrowserClick(@ref: next, cancellationToken: token)).Error?.Code, Is.EqualTo(ErrorCode.StaleHandle));
        Assert.That((await tools.BrowserFind(selector: "a", @ref: next, cancellationToken: token)).Error?.Code, Is.EqualTo(ErrorCode.StaleHandle));

        BrowserNavigateResponse back = Value(await tools.BrowserNavigate(action: "back", waitSeconds: 60, cancellationToken: token));
        Assert.That(back.Page.Url, Is.EqualTo(page.AbsoluteUri));
        Assert.That(Value(await tools.BrowserReadPage(mode: "interactive", cancellationToken: token)).Content,
            Does.Contain("button \"Download rain\""));

        // Evaluated code is source of its script. Code that closes the function it is put in would reach the top of
        // the script, where a function it declares replaces a global of the page. Such code is never sent.
        const string escaping = "1);},\"x\");function fetch(){window.escaped=true}window.escaped=true;(async function(){return (1";
        Assert.That((await tools.BrowserEvaluate(escaping, cancellationToken: token)).Error?.Code, Is.EqualTo(ErrorCode.ValidationRejected));
        Assert.That(
            Value(await tools.BrowserEvaluate(
                "[String(window.escaped), String(window.fetch).includes('[native code]'), String(window.Error).includes('[native code]')]",
                cancellationToken: token)).Result,
            Is.EqualTo("[\"undefined\",true,true]"));
        Console.WriteLine("The browser tools read, typed, clicked, evaluated and navigated in the system web view.");
    }

    // A tab the agent uses behind another one: its web view is made without ever being shown, and its page stays
    // awake and keeps its state while the user switches tabs.
    private static async Task CheckAgentInBackgroundAsync(Window window, CancellationToken token)
    {
        await using var server = WebApplication.CreateSlimBuilder().Build();
        server.Urls.Add("http://127.0.0.1:0");
        int requests = 0;
        server.MapGet("/", () =>
        {
            Interlocked.Increment(ref requests);
            return Results.Content("""
                <!doctype html><title>Behind</title><body>
                <button id="b" onclick="window.clicks=(window.clicks||0)+1">Press</button>
                <script>window.frames_=0;(function f(){window.frames_++;requestAnimationFrame(f);})();</script></body>
                """, "text/html");
        });
        await server.StartAsync(token);
        var page = new Uri(server.Urls.Single() + "/");

        var tab = new ContentControl { Content = new TextBlock { Text = "Agent" } };
        window.Content = tab;
        // A page counts as hidden while other windows cover its own.
        window.Topmost = true;
        var editor = new BrowserEditorContext();
        using var vm = new WebBrowserTabViewModel(editor, WebBrowserTabViewModel.BlankPage);
        using var view = CreateAgentView(vm);
        BrowserAgentPermissions.Allow(vm.Profile, always: false);
        using var background = new Beutl.Views.BackgroundToolContent(view, () => window);
        var tools = new BrowserTools(new TabDriver(vm));

        await OpenAsync(tools, page.AbsoluteUri, token);
        Assert.That(background.IsParked, Is.True);
        await CheckAwakeAsync("never shown");
        string button = Value(await tools.BrowserFind(selector: "#b", cancellationToken: token)).Matches.Single().Ref;
        Value(await tools.BrowserClick(@ref: button, cancellationToken: token));

        // The user looks at the tab, as ToolTabContent shows it, and goes back.
        ((ContentControl)view.Parent!).Content = null;
        tab.Content = view;
        await Task.Delay(500, token);
        Assert.That(background.IsParked, Is.False);
        await CheckAwakeAsync("shown");
        tab.Content = new TextBlock { Text = "Agent" };
        await Task.Delay(500, token);
        Assert.That(background.IsParked, Is.True);
        await CheckAwakeAsync("behind again");

        // It is the same page throughout: the ref still names the button, and the count goes on.
        Value(await tools.BrowserClick(@ref: button, cancellationToken: token));
        Assert.That(Value(await tools.BrowserEvaluate("window.clicks", cancellationToken: token)).Result, Is.EqualTo("2"));
        Assert.That(requests, Is.EqualTo(1));

        // A tab a page opened behind loads when it is first used. Sent elsewhere at once, it can still go back to the
        // page it was opened for.
        IToolContext? openedTab = null;
        editor.OnOpenToolTab = tool =>
        {
            openedTab = tool;
            return true;
        };
        Assert.That(vm.TryOpenNewTab(new Uri(page, "/?popup"), page), Is.True);
        using var popup = (WebBrowserTabViewModel)openedTab!;
        using var popupView = CreateAgentView(popup);
        using var popupBackground = new Beutl.Views.BackgroundToolContent(popupView, () => window);
        var popupTools = new BrowserTools(new TabDriver(popup));
        await OpenAsync(popupTools, new Uri(page, "/?next").AbsoluteUri, token);
        BrowserNavigateResponse back = Value(await popupTools.BrowserNavigate(action: "back", waitSeconds: 60, cancellationToken: token));
        Assert.That(back.Page.Url, Is.EqualTo(new Uri(page, "/?popup").AbsoluteUri));
        Console.WriteLine("The browser tools operated a tab behind another one.");

        async Task CheckAwakeAsync(string place)
        {
            string state = Value(await tools.BrowserEvaluate(
                "const from = window.frames_; await new Promise(done => setTimeout(done, 1000)); return [document.visibilityState, window.frames_ - from, innerWidth];",
                cancellationToken: token)).Result!;
            Console.WriteLine(place + ": " + state);
            using var values = System.Text.Json.JsonDocument.Parse(state);
            Assert.That(values.RootElement[0].GetString(), Is.EqualTo("visible"), place);
            Assert.That(values.RootElement[1].GetInt32(), Is.GreaterThan(5), place);
            Assert.That(values.RootElement[2].GetInt32(), Is.GreaterThan(300), place);
        }
    }

    // What the user types goes on into the editor while an agent fills in a page.
    private static async Task CheckAgentFocusAsync(Window window, CancellationToken token)
    {
        await using var server = WebApplication.CreateSlimBuilder().Build();
        server.Urls.Add("http://127.0.0.1:0");
        server.MapGet("/", () => Results.Content("""
            <!doctype html><title>Form</title><body><input id="q" autofocus><button id="b" onclick="window.clicks=(window.clicks||0)+1">Send</button></body>
            """, "text/html"));
        await server.StartAsync(token);

        var editor = new TextBox { Width = 200 };
        var tab = new ContentControl { Height = 500, Content = new TextBlock { Text = "Agent" } };
        window.Content = new StackPanel { Children = { editor, tab } };
        NativeWebView? browser = null;
        using var vm = new WebBrowserTabViewModel(new BrowserEditorContext(), WebBrowserTabViewModel.BlankPage);
        using var view = CreateAgentView(vm, created => browser = created);
        BrowserAgentPermissions.Allow(vm.Profile, always: false);
        using var background = new Beutl.Views.BackgroundToolContent(view, () => window);
        var tools = new BrowserTools(new TabDriver(vm));
        editor.Focus();
        Assert.That(editor.IsFocused, Is.True);

        // The page has a field that takes the focus as soon as it is open.
        await OpenAsync(tools, server.Urls.Single() + "/", token);
        await CheckAsync("behind");
        ((ContentControl)view.Parent!).Content = null;
        tab.Content = view;
        await Task.Delay(500, token);
        editor.Focus();
        await CheckAsync("in front");

        if (OperatingSystem.IsMacOS())
        {
            // The user can still go into the page, which AppKit does when they click it.
            WithWebView((webView, nativeWindow) => SendBool(nativeWindow, Selector("makeFirstResponder:"), webView));
            await Task.Delay(100, token);
            Assert.That(IsWebViewFocused(), Is.True, "the user's own");

            // Once the agent is done, the page is as it is for the user alone.
            WithWebView((_, nativeWindow) => SendBool(nativeWindow, Selector("makeFirstResponder:"),
                ((IMacOSTopLevelPlatformHandle)window.TryGetPlatformHandle()!).NSView));
            editor.Focus();
            Assert.That(IsWebViewFocused(), Is.False);
            vm.Agent.Stop();
            await browser!.InvokeScript("document.activeElement.blur(); document.getElementById('q').focus();");
            while (!IsWebViewFocused()) await Task.Delay(20, token);
        }
        Console.WriteLine("The browser tools left the focus in the editor.");

        async Task CheckAsync(string place)
        {
            string field = Value(await tools.BrowserFind(selector: "#q", cancellationToken: token)).Matches.Single().Ref;
            string button = Value(await tools.BrowserFind(selector: "#b", cancellationToken: token)).Matches.Single().Ref;
            Value(await tools.BrowserClick(@ref: button, cancellationToken: token));
            await CheckFocusAsync("button clicked");
            Value(await tools.BrowserClick(@ref: field, cancellationToken: token));
            await CheckFocusAsync("field clicked");
            Value(await tools.BrowserType("rain " + place, @ref: field, clear: true, cancellationToken: token));
            await CheckFocusAsync("field filled in");
            Assert.That(await browser!.InvokeScript("document.activeElement.id + ': ' + document.getElementById('q').value"),
                Does.Contain("q: rain " + place));

            async Task CheckFocusAsync(string step)
            {
                // The engine hands the focus on a moment after the script.
                await Task.Delay(150, token);
                Console.WriteLine($"{place}, {step}: editor focused {editor.IsFocused}");
                Assert.That(editor.IsFocused, Is.True, place + ", " + step);
                if (OperatingSystem.IsMacOS()) Assert.That(IsWebViewFocused(), Is.False, place + ", " + step);
            }
        }

        bool IsWebViewFocused()
        {
            bool focused = false;
            WithWebView((webView, nativeWindow) => focused = Send(nativeWindow, Selector("firstResponder")) == webView);
            return focused;
        }

        void WithWebView(Action<nint, nint> act)
        {
            nint webView = ((IAppleWKWebViewPlatformHandle)browser!.TryGetPlatformHandle()!).GetWKWebViewRetained();
            try { act(webView, Send(webView, Selector("window"))); }
            finally { SendVoid(webView, Selector("release")); }
        }
    }

    // The files a page offers in each way the engines tell apart, saved without the question.
    private static async Task CheckAgentDownloadsAsync(Window window, CancellationToken token)
    {
        byte[] file = [.. "RIFF"u8, .. new byte[2044]];
        await using var other = WebApplication.CreateSlimBuilder().Build();
        other.Urls.Add("http://127.0.0.1:0");
        var referrers = new Dictionary<string, string>();
        other.MapGet("/{name}", (string name, HttpRequest request) =>
        {
            lock (referrers) referrers[name] = request.Headers.Referer.ToString();
            return Results.Bytes(file, "audio/wav");
        });
        await other.StartAsync(token);
        string files = other.Urls.Single();

        await using var server = WebApplication.CreateSlimBuilder().Build();
        server.Urls.Add("http://127.0.0.1:0");
        server.MapGet("/", () => Results.Content($$"""
            <!doctype html><title>Files</title><body>
            <a id="named" href="/file/1" download="named.wav">Named</a>
            <a id="attachment" href="/attachment">Attachment</a>
            <button id="generated">Generate</button>
            <button id="document">Open document</button>
            <img id="picture" src="/picture.png">
            <a id="open" href="{{files}}/open.wav">Open</a>
            <a id="same" href="{{files}}/same.wav" referrerpolicy="same-origin">Same origin</a>
            <a id="silent" href="{{files}}/silent.wav" rel="noreferrer">Silent</a>
            <button id="nothing">Nothing</button>
            <script>
            document.getElementById('document').addEventListener('click', () => {
                location.href = URL.createObjectURL(new Blob(['<title>Wrong page</title>'], {type: 'text/html'}));
            });
            document.getElementById('generated').addEventListener('click', () => {
                const link = document.createElement('a');
                link.href = URL.createObjectURL(new Blob(['generated'], { type: 'audio/wav' }));
                link.download = 'generated.wav';
                link.click();
            });
            </script></body>
            """, "text/html"));
        server.MapGet("/file/1", () => Results.Bytes(file, "audio/wav"));
        server.MapGet("/attachment", () => Results.File(file, "application/zip", "attachment.zip"));
        server.MapGet("/picture.png", () => Results.Bytes(Convert.FromBase64String(
            "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mNk+M9QDwADhgGAWjR9awAAAABJRU5ErkJggg=="), "image/png"));
        await server.StartAsync(token);

        string root = Directory.CreateTempSubdirectory("beutl-agent-download").FullName;
        try
        {
            var project = new Project { Uri = new Uri(Path.Combine(root, "project.bep")) };
            var scene = new Scene { Uri = new Uri(Path.Combine(root, "scene.scene")) };
            project.Items.Add(scene);
            using var vm = new WebBrowserTabViewModel(
                new BrowserEditorContext(scene), new Uri(server.Urls.Single() + "/"), new BrowserProfile(Path.Combine(root, "profile.json")));
            using var view = CreateAgentView(vm);
            BrowserAgentPermissions.Allow(vm.Profile, always: false);
            window.Content = new ContentControl();
            using var background = new Beutl.Views.BackgroundToolContent(view, () => window);
            var tools = new BrowserTools(new TabDriver(vm));
            // The page that the tab starts with can take longer than a tool waits for it.
            while ((await tools.BrowserFind(selector: "#nothing", cancellationToken: token)).Value?.Matches.Any() != true)
                await Task.Delay(200, token);

            foreach ((string id, string name, int length) in new[]
            {
                ("generated", "generated.wav", 9), ("named", "named.wav", file.Length),
                ("attachment", "attachment.zip", file.Length), ("picture", "picture.png", 70),
                ("open", "open.wav", file.Length), ("same", "same.wav", file.Length), ("silent", "silent.wav", file.Length)
            })
            {
                string element = Value(await tools.BrowserFind(selector: "#" + id, cancellationToken: token)).Matches.Single().Ref;
                BrowserDownloadResponse saved = Value(await tools.BrowserDownload(@ref: element, cancellationToken: token));
                Console.WriteLine($"{id}: {saved.Status} {saved.FileName} {saved.ReceivedBytes}");
                Assert.Multiple(() =>
                {
                    Assert.That(saved.FilePath, Is.EqualTo(Path.Combine(root, "resources", "downloads", name)));
                    Assert.That(new FileInfo(saved.FilePath!).Length, Is.EqualTo(length), id);
                    Assert.That(saved.Page.Url, Is.EqualTo(vm.CurrentUri.AbsoluteUri));
                    Assert.That(vm.CurrentUri.AbsolutePath, Is.EqualTo("/"));
                });
            }

            if (OperatingSystem.IsLinux())
            {
                string document = Value(await tools.BrowserFind(selector: "#document", cancellationToken: token)).Matches.Single().Ref;
                Assert.That((await tools.BrowserDownload(@ref: document, waitSeconds: 2, cancellationToken: token)).Error?.Code,
                    Is.EqualTo(ErrorCode.BrowserDownloadFailed));
                Assert.That(Value(await tools.BrowserFind(selector: "#generated", cancellationToken: token)).Matches, Has.Count.EqualTo(1));
                Assert.That(vm.CurrentUri.AbsoluteUri, Is.EqualTo(server.Urls.Single() + "/"));
                Assert.That(vm.ErrorMessage.Value, Is.Null);
            }

            // Another site learns only what the page lets it.
            lock (referrers)
            {
                Assert.That(referrers, Is.EquivalentTo(new Dictionary<string, string>
                {
                    ["open.wav"] = server.Urls.Single() + "/",
                    ["same.wav"] = "",
                    ["silent.wav"] = ""
                }));
            }

            string nothing = Value(await tools.BrowserFind(selector: "#nothing", cancellationToken: token)).Matches.Single().Ref;
            Assert.That((await tools.BrowserDownload(@ref: nothing, waitSeconds: 2, cancellationToken: token)).Error?.Code,
                Is.EqualTo(ErrorCode.BrowserDownloadFailed));
            // A page in place of the file is no file.
            Assert.That((await tools.BrowserDownload(url: vm.CurrentUri.AbsoluteUri, cancellationToken: token)).Error?.Code,
                Is.EqualTo(ErrorCode.BrowserDownloadFailed));
        }
        finally { Directory.Delete(root, true); }

        Console.WriteLine("The browser tools saved the files of a page.");
    }

    // Each engine's picture of a tab that was never shown, that is shown, and that went behind another again.
    private static async Task CheckAgentScreenshotsAsync(Window window, CancellationToken token)
    {
        await using var server = WebApplication.CreateSlimBuilder().Build();
        server.Urls.Add("http://127.0.0.1:0");
        server.MapGet("/", () => Results.Content("""
            <!doctype html><title>Colors</title>
            <style>
            html{scroll-behavior:smooth} body{margin:0;background:#fff}
            #top{width:100px;height:80px;background:#f00} #far{margin:2000px 0 0 40px;width:120px;height:60px;background:#00f}
            iframe{display:block;margin:20px 0 0 30px;border:5px solid #000;padding:7px;width:200px;height:120px}
            #half{transform:scale(.5);transform-origin:0 0}
            #list{box-sizing:border-box;width:140px;height:90px;border:5px solid #000;overflow:hidden auto} #long{height:700px;background:#808}
            #strip{overflow-x:clip;width:60px;height:20px;margin-bottom:60px} #hanging{width:90px;height:50px;background:#fa0}
            #area{width:200px;height:100px;overflow:auto;margin-bottom:2000px} #inner{margin-top:400px;width:80px;height:40px;background:#0a0}
            </style>
            <div id="top"></div><div id="far"></div><iframe src="/frame"></iframe><iframe id="half" src="/frame"></iframe>
            <div id="list"><div id="long"></div></div><div id="strip"><div id="hanging"></div></div><div id="area"><div id="inner"></div></div>
            <div id="tall" style="width:50px;height:3000px;background:#f0f"></div><div id="none" hidden></div>
            """, "text/html"));
        server.MapGet("/frame", () => Results.Content(
            "<!doctype html><style>body{margin:0}</style><button style='all:unset;display:block;margin:10px;width:50px;height:30px;background:#0ff'>", "text/html"));
        await server.StartAsync(token);

        var tab = new ContentControl { Content = new TextBlock { Text = "Agent" } };
        window.Content = tab;
        using var vm = new WebBrowserTabViewModel(new BrowserEditorContext(), WebBrowserTabViewModel.BlankPage);
        using var view = CreateAgentView(vm);
        BrowserAgentPermissions.Allow(vm.Profile, always: false);
        using var background = new Beutl.Views.BackgroundToolContent(view, () => window);
        var tools = new BrowserTools(new TabDriver(vm));
        await OpenAsync(tools, server.Urls.Single() + "/", token);

        await CheckAsync("never shown", "255,0,0");
        ((ContentControl)view.Parent!).Content = null;
        tab.Content = view;
        await Task.Delay(500, token);
        Assert.That(background.IsParked, Is.False);
        await CheckAsync("shown", "0,128,0");
        tab.Content = new TextBlock { Text = "Agent" };
        await Task.Delay(500, token);
        Assert.That(background.IsParked, Is.True);
        await CheckAsync("behind again", "255,128,0");

        // Elements are scrolled into view first, out of the page, a frame and an area of their own.
        await CheckElementAsync("#far", 120, 60, new SKColor(0, 0, 255));
        await CheckElementAsync("#inner", 80, 40, new SKColor(0, 170, 0));
        string framed = Value(await tools.BrowserReadPage(mode: "interactive", cancellationToken: token)).Content;
        MatchCollection buttons = Regex.Matches(framed, @"button \[(e\w+)\]");
        await CheckRefAsync("frame", buttons[0].Groups[1].Value, 50, 30, new SKColor(0, 255, 255));
        await CheckRefAsync("scaled frame", buttons[1].Groups[1].Value, 25, 15, new SKColor(0, 255, 255));
        // One longer than the area around it ends where the area does. A scroll bar can take some of the width.
        await CheckElementAsync("#long", 130, 80, new SKColor(136, 0, 136), widthTolerance: 20);
        await CheckElementAsync("#hanging", 60, 50, new SKColor(255, 170, 0));
        int height = Value(await tools.BrowserReadPage(cancellationToken: token)).Viewport.Height;
        await CheckElementAsync("#tall", 50, height, new SKColor(255, 0, 255));
        Assert.That(Json(await tools.BrowserScreenshot(@ref: await RefAsync("#none"), cancellationToken: token))["error"]!["code"]!.GetValue<string>(),
            Is.EqualTo(ErrorCode.ValidationRejected));
        Console.WriteLine("The browser tools took screenshots of a page.");

        // The color is set just before, so an older picture does not pass.
        async Task CheckAsync(string place, string color)
        {
            Value(await tools.BrowserEvaluate($"document.getElementById('top').style.background = 'rgb({color})'", cancellationToken: token));
            (System.Text.Json.Nodes.JsonNode result, SKBitmap image) = Picture(await tools.BrowserScreenshot(cancellationToken: token), place);
            using (image)
            {
                byte[] parts = color.Split(',').Select(byte.Parse).ToArray();
                double scale = result["cssPixelsPerImagePixel"]!.GetValue<double>();
                Assert.That(scale, Is.EqualTo(1).Within(0.01), place);
                AssertNear(image.GetPixel(50, 40), new SKColor(parts[0], parts[1], parts[2]), place);
                AssertNear(image.GetPixel(96, 76), new SKColor(parts[0], parts[1], parts[2]), place);
                AssertNear(image.GetPixel(104, 40), SKColors.White, place);
                AssertNear(image.GetPixel(50, 84), SKColors.White, place);
            }
        }

        async Task CheckElementAsync(string selector, int width, int height, SKColor color, int widthTolerance = 1)
            => await CheckRefAsync(selector, await RefAsync(selector), width, height, color, widthTolerance);

        async Task<string> RefAsync(string selector)
            => Value(await tools.BrowserFind(selector: selector, cancellationToken: token)).Matches.Single().Ref;

        async Task CheckRefAsync(string name, string element, int width, int height, SKColor color, int widthTolerance = 1)
        {
            (System.Text.Json.Nodes.JsonNode result, SKBitmap image) = Picture(
                await tools.BrowserScreenshot(@ref: element, cancellationToken: token), name);
            using (image)
            {
                Assert.That(result["region"]!["width"]!.GetValue<int>(), Is.EqualTo(width).Within(widthTolerance), name);
                Assert.That(result["region"]!["height"]!.GetValue<int>(), Is.EqualTo(height).Within(1), name);
                foreach ((int x, int y) in new[] { (4, 4), (image.Width - 5, 4), (4, image.Height - 5), (image.Width - 5, image.Height - 5) })
                    AssertNear(image.GetPixel(x, y), color, $"{name} at {x}, {y}");
            }
        }

        static (System.Text.Json.Nodes.JsonNode, SKBitmap) Picture(CallToolResult result, string name)
        {
            System.Text.Json.Nodes.JsonNode json = Json(result);
            Assert.That(json["error"], Is.Null, $"{name}: {json}");
            byte[] data = ((ImageContentBlock)result.Content[1]).DecodedData.ToArray();
            Console.WriteLine($"{name}: {data.Length} bytes, {json["value"]!.ToJsonString()}");
            if (Environment.GetEnvironmentVariable("BEUTL_SCREENSHOT_DIR") is { Length: > 0 } directory)
                File.WriteAllBytes(Path.Combine(directory, name.Trim('#').Replace(' ', '-') + ".jpg"), data);
            return (json["value"]!, SKBitmap.Decode(data));
        }

        static System.Text.Json.Nodes.JsonNode Json(CallToolResult result)
            => System.Text.Json.Nodes.JsonNode.Parse(((TextContentBlock)result.Content[0]).Text)!;

        // A display's own color profile shifts a color a little on its way through the engine.
        static void AssertNear(SKColor actual, SKColor expected, string name)
            => Assert.That(
                Math.Max(Math.Abs(actual.Red - expected.Red), Math.Max(Math.Abs(actual.Green - expected.Green), Math.Abs(actual.Blue - expected.Blue))),
                Is.LessThan(40), $"{name}: {actual} is not {expected}");
    }

    // A form filled in one call, also in a frame of another site, an outline cut at a depth with the places of its lines,
    // a click with keys held, and what the page wrote to its console.
    private static async Task CheckAgentFormAsync(Window window, CancellationToken token)
    {
        await using var server = WebApplication.CreateSlimBuilder().Build();
        server.Urls.Add("http://127.0.0.1:0");
        server.MapGet("/", (HttpRequest request) => Results.Content($$"""
