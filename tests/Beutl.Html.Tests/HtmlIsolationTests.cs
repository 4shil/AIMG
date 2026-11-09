using System.Diagnostics;
using System.Net;
using System.Runtime.InteropServices;

namespace Beutl.Html.Tests;

/// <summary>What a page cannot reach: the network, and the files outside its folder.</summary>
[TestFixture]
[NonParallelizable]
public class HtmlIsolationTests
{
    private HtmlWorkerProcess _process = null!;
    private HtmlWorkerClient _client = null!;
    private string _work = null!;

    [OneTimeSetUp]
    public void StartWorker()
    {
        CefTestEnvironment.RequireRenderer();
        _process = new HtmlWorkerProcess(() => CefTestEnvironment.Root, AppContext.BaseDirectory);
        _client = new HtmlWorkerClient(_process);
        _work = Path.Combine(Path.GetTempPath(), "bt-iso-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(_work);
    }

    [OneTimeTearDown]
    public void StopWorker()
    {
        _process?.Dispose();
        if (_work is not null && Directory.Exists(_work))
        {
            Directory.Delete(_work, recursive: true);
        }
    }

    private Task<HtmlPage> Open(string folder)
        => _client.OpenPageAsync(new HtmlPageOptions
        {
            RootDirectory = folder,
            Width = 320,
            Height = 180,
            ReadyTimeout = TimeSpan.FromSeconds(20),
            FrameTimeout = TimeSpan.FromSeconds(20),
        });

    // Every way a page can reach out, each settling to "reached" or "blocked"; the box is green when nothing got through.
    private static string NetworkPage(string target)
        => NetworkPageFor("'" + target + "'");

    // The target is a JavaScript expression: a quoted address, or location.origin for the page's own.
    private static string NetworkPageFor(string targetExpression)
        => """
           <!doctype html><html><head><meta charset="utf-8"><style>html,body{margin:0;background:transparent}#box{width:100px;height:100px;background:rgb(255,255,0)}</style></head>
           <body><div id="box"></div><script>
           var target = __TARGET__;
           var attempts = [];
           function attempt(run) { attempts.push(new Promise(function (resolve) { try { run(function (reached) { resolve(reached); }); } catch (e) { resolve(false); } setTimeout(function () { resolve(false); }, 2500); })); }
           attempt(function (done) { fetch(target + '/fetch').then(function () { done(true); }, function () { done(false); }); });
           attempt(function (done) { fetch(target + '/fetch-cors', { mode: 'no-cors' }).then(function () { done(true); }, function () { done(false); }); });
           attempt(function (done) { var x = new XMLHttpRequest(); x.open('GET', target + '/xhr'); x.onload = function () { done(true); }; x.onerror = function () { done(false); }; x.send(); });
           attempt(function (done) { var i = new Image(); i.onload = function () { done(true); }; i.onerror = function () { done(false); }; i.src = target + '/img.png'; });
           attempt(function (done) { var s = document.createElement('script'); s.onload = function () { done(true); }; s.onerror = function () { done(false); }; s.src = target + '/script.js'; document.head.appendChild(s); });
           attempt(function (done) { var l = document.createElement('link'); l.rel = 'stylesheet'; l.onload = function () { done(true); }; l.onerror = function () { done(false); }; l.href = target + '/style.css'; document.head.appendChild(l); });
           // A frame fires load whether it arrived or an error page did, so it only tries; the server's count tells the rest.
           attempt(function (done) { var f = document.createElement('iframe'); f.onload = function () { done(false); }; f.onerror = function () { done(false); }; f.src = target + '/frame.html'; document.body.appendChild(f); });
           attempt(function (done) { var w = new WebSocket(target.replace('http', 'ws') + '/ws'); w.onopen = function () { done(true); }; w.onerror = function () { done(false); }; w.onclose = function () { done(false); }; });
           attempt(function (done) { var e = new EventSource(target + '/events'); e.onopen = function () { done(true); }; e.onerror = function () { done(false); }; });
           attempt(function (done) { done(navigator.sendBeacon(target + '/beacon', 'x') && false); });
           document.documentElement.style.setProperty('--x', '1');
           window.__hf = {
             duration: 1,
             seek: function (t) {
               return Promise.all(attempts).then(function (results) {
                 var reached = results.some(function (r) { return r; });
                 document.getElementById('box').style.background = reached ? 'rgb(255,0,0)' : 'rgb(0,255,0)';
                 window.__results = results;
               });
             }
           };
           </script></body></html>
           """.Replace("__TARGET__", targetExpression, StringComparison.Ordinal);

    private async Task<(bool Reached, int Requests)> RunNetworkPage(Func<int, string> target)
    {
        int port = GetFreePort();
        int requests = 0;
        using var listener = new HttpListener();
        listener.Prefixes.Add($"http://127.0.0.1:{port}/");
        listener.Start();
        _ = Task.Run(async () =>
        {
            while (listener.IsListening)
            {
                HttpListenerContext context;
                try
                {
                    context = await listener.GetContextAsync();
                }
                catch (Exception ex) when (ex is HttpListenerException or ObjectDisposedException)
                {
                    return;
                }

                Interlocked.Increment(ref requests);
                context.Response.StatusCode = 200;
                context.Response.AddHeader("Access-Control-Allow-Origin", "*");
                context.Response.Close();
            }
        });

        string folder = Path.Combine(_work, "net-" + Guid.NewGuid().ToString("N")[..6]);
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, "index.html"), NetworkPage(target(port)));
        await using HtmlPage page = await Open(folder);
        using HtmlPageFrame frame = await page.RenderAsync(0);
        await Task.Delay(300);
        (byte b, byte g, byte r, byte a) = FrameAssert.Pixel(frame, 50, 50);
        Assert.That(a, Is.EqualTo(255), "the box is drawn");
        return (r == 255 && g == 0, Volatile.Read(ref requests));
    }

    [Test]
    public async Task A_page_cannot_reach_a_server_on_the_machine_and_the_server_sees_nothing()
    {
        (bool reached, int requests) = await RunNetworkPage(port => $"http://127.0.0.1:{port}");

        Assert.That(requests, Is.EqualTo(0), "the listener received a request");
        Assert.That(reached, Is.False, "the page got an answer");
    }

    [Test]
    public async Task The_same_page_does_reach_what_belongs_to_it_which_is_how_the_test_can_tell()
    {
        // The positive control of the test above: the page is able to tell that it got through, as it does for its own
        // origin, so a green box means that nothing reached the server and not that the page could not look.
        string folder = Path.Combine(_work, "own");
        Directory.CreateDirectory(folder);
        foreach (string name in new[] { "fetch", "fetch-cors", "xhr", "img.png", "script.js", "style.css", "frame.html", "events" })
        {
            File.WriteAllText(Path.Combine(folder, name), name == "frame.html" ? "<html></html>" : "x");
        }

        File.WriteAllText(Path.Combine(folder, "index.html"), NetworkPageFor("location.origin"));
        await using HtmlPage page = await Open(folder);
        using HtmlPageFrame frame = await page.RenderAsync(0);

        (byte b, byte g, byte r, byte a) = FrameAssert.Pixel(frame, 50, 50);
        Assert.That((r, g, a), Is.EqualTo(((byte)255, (byte)0, (byte)255)), "the page reaches its own files");
    }

    [Test]
    public async Task Other_hosts_and_local_files_are_just_as_unreachable()
    {
        // The last two have the shape of a page's origin, and are not the origin of any page that is open.
        foreach (string target in new[]
                 {
                     "https://example.com", "http://localhost:9", "file:///etc", "https://html-clip.invalid.example.com", "ftp://127.0.0.1:21",
                     "https://html-clip.invalid", "https://hc-00000000000000000000000000000000.invalid",
                 })
        {
            string folder = Path.Combine(_work, "other-" + Guid.NewGuid().ToString("N")[..6]);
            Directory.CreateDirectory(folder);
            File.WriteAllText(Path.Combine(folder, "index.html"), NetworkPage(target));
            await using HtmlPage page = await Open(folder);
            using HtmlPageFrame frame = await page.RenderAsync(0);

            FrameAssert.AssertPixel(frame, 50, 50, 0, 255, 0, 255);
        }
    }

    [Test]
    public async Task Pages_share_no_storage_with_each_other_nor_with_the_next_time_they_are_opened()
    {
        // Each page looks for what an earlier one left, and then leaves its own. Green: it found nothing.
        string folder = Path.Combine(_work, "storage");
        Directory.CreateDirectory(folder);
        File.WriteAllText(
            Path.Combine(folder, "index.html"),
            """
            <!doctype html><html><head><meta charset="utf-8"><style>html,body{margin:0;background:transparent}#box{width:100px;height:100px;background:rgb(255,0,0)}</style></head>
            <body><div id="box"></div><script>
            var done = (async function () {
              var found = [];
              if (localStorage.getItem('k') !== null) found.push('localStorage');
              if (document.cookie.indexOf('c=1') >= 0) found.push('cookie');
              try { var dbs = await indexedDB.databases(); if (dbs.some(function (d) { return d.name === 'db'; })) found.push('indexedDB'); } catch (e) { }
              localStorage.setItem('k', 'v');
              document.cookie = 'c=1; path=/';
              await new Promise(function (resolve) { var r = indexedDB.open('db'); r.onsuccess = resolve; r.onerror = resolve; });
              document.getElementById('box').style.background = found.length === 0 ? 'rgb(0,255,0)' : 'rgb(255,0,0)';
            })();
            window.__hf = { duration: 1, seek: function (t) { return done; } };
            </script></body></html>
            """);

        await using HtmlPage first = await Open(folder);
        using HtmlPageFrame firstFrame = await first.RenderAsync(0);
        FrameAssert.AssertPixel(firstFrame, 50, 50, 0, 255, 0, 255);

        // The first page is still open, and another opens beside it.
        await using HtmlPage second = await Open(folder);
        using HtmlPageFrame secondFrame = await second.RenderAsync(0);
        FrameAssert.AssertPixel(secondFrame, 50, 50, 0, 255, 0, 255);

        await first.DisposeAsync();

        // The same folder, opened again: the page is new, and what the earlier one kept is not there.
        await using HtmlPage third = await Open(folder);
        using HtmlPageFrame thirdFrame = await third.RenderAsync(0);
        FrameAssert.AssertPixel(thirdFrame, 50, 50, 0, 255, 0, 255);
    }

    [Test]
    public async Task A_page_cannot_read_a_file_outside_its_folder_not_even_through_a_link()
    {
        string folder = Path.Combine(_work, "files", "site");
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(_work, "files", "secret.txt"), "secret");
        File.WriteAllText(Path.Combine(folder, "inside.txt"), "ok");
        bool links = !OperatingSystem.IsWindows();
        if (links)
        {
            File.CreateSymbolicLink(Path.Combine(folder, "link.txt"), Path.Combine(_work, "files", "secret.txt"));
        }

        File.WriteAllText(
            Path.Combine(folder, "index.html"),
            """
            <!doctype html><html><head><meta charset="utf-8"><style>html,body{margin:0;background:transparent}div{width:60px;height:60px;display:inline-block}</style></head>
            <body><div id="a"></div><div id="b"></div><div id="c"></div><div id="d"></div><script>
            var results = {};
            function status(id, url) { return fetch(url).then(function (r) { return r.status; }, function () { return -1; }); }
            var jobs = [status('a', 'inside.txt'), status('b', '../secret.txt'), status('c', 'link.txt'), status('d', 'file:///etc/hosts')];
            window.__hf = { duration: 1, seek: function (t) { return Promise.all(jobs).then(function (codes) {
              function paint(id, ok) { document.getElementById(id).style.background = ok ? 'rgb(0,255,0)' : 'rgb(255,0,0)'; }
              paint('a', codes[0] === 200);
              paint('b', codes[1] !== 200);
              paint('c', codes[2] !== 200);
              paint('d', codes[3] !== 200);
            }); } };
            </script></body></html>
            """);

        await using HtmlPage page = await Open(folder);
        using HtmlPageFrame frame = await page.RenderAsync(0);

        FrameAssert.AssertPixel(frame, 30, 30, 0, 255, 0, 255);    // inside.txt was read
        FrameAssert.AssertPixel(frame, 90, 30, 0, 255, 0, 255);    // ../secret.txt was not
        FrameAssert.AssertPixel(frame, 150, 30, 0, 255, 0, 255);   // a link out of the folder was not followed
        FrameAssert.AssertPixel(frame, 210, 30, 0, 255, 0, 255);   // file: URLs were not
    }

    // The ways to open a socket that no request filter and no name lookup stands in front of: peer connections name their
    // servers by address in the page's own script, and a hint to connect early is not a request at all.
    private const string IceServersScript = """
        var servers = [
          { urls: 'turn:127.0.0.1:__PORT__?transport=tcp', username: 'u', credential: 'c' },
          { urls: 'turn:127.0.0.1:__PORT__?transport=udp', username: 'u', credential: 'c' },
          { urls: 'stun:127.0.0.1:__PORT__' }
        ];
        function connectPeer(scope) {
          var Peer = scope.RTCPeerConnection || scope.webkitRTCPeerConnection;
          if (!Peer) return;
          var pc = new Peer({ iceServers: servers, iceTransportPolicy: 'all' });
          pc.createDataChannel('x');
          pc.createOffer().then(function (o) { return pc.setLocalDescription(o); }).catch(function () {});
        }
        """;

    private const string WorkerReport = "postMessage([typeof self.RTCPeerConnection, typeof self.webkitRTCPeerConnection].join());";
