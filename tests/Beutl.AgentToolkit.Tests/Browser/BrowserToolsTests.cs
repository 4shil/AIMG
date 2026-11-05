using System.Text.Json;
using System.Text.Json.Nodes;
using Beutl.AgentToolkit.Browser;
using Beutl.AgentToolkit.Common;
using ModelContextProtocol.Protocol;
using SkiaSharp;

namespace Beutl.AgentToolkit.Tests.Browser;

// The tool layer against a page that answers from a script: what each tool asks the driver for, what it sends
// the page and how it reads the answer. The page script itself runs in the real engines of the headless UI tests.
[TestFixture]
public sealed class BrowserToolsTests
{
    private const string PageJson =
        """{"url":"https://example.com/a","title":"A","readyState":"complete","scrollX":0,"scrollY":40,"viewportWidth":800,"viewportHeight":600,"pageWidth":800,"pageHeight":2000}""";

    // What the page script answers: the page it ran in, and the members of the operation.
    private static string Reply(string members)
    {
        JsonObject reply = JsonNode.Parse(members)!.AsObject();
        reply["page"] = JsonNode.Parse(PageJson);
        return reply.ToJsonString();
    }

    [Test]
    public async Task Read_page_sends_its_options_and_the_allowed_site_and_reads_an_answer_quoted_by_the_engine()
    {
        var driver = new FakeDriver();
        // WebView2 hands a script's string back as a JSON string literal.
        driver.Answer = _ => JsonSerializer.Serialize(
            Reply("""{"content":"link \"Home\" [e1]","cursor":3,"nextCursor":9,"totalLines":20,"truncated":false}"""));

        ToolResult<BrowserReadPageResponse> result = await new BrowserTools(driver)
            .BrowserReadPage(mode: "interactive", @ref: " e4 ", viewportOnly: true, cursor: 3, maxChars: 100);

        Assert.That(result.IsSuccess, Is.True, result.Error?.Message);
        (string operation, JsonObject arguments, string? host) = driver.Calls.Single();
        Assert.Multiple(() =>
        {
            Assert.That(driver.Requests.Single(), Is.EqualTo((null as string, new BrowserPageRequest(BrowserAccess.Read))));
            Assert.That(operation, Is.EqualTo("readPage"));
            Assert.That(arguments["mode"]!.GetValue<string>(), Is.EqualTo("interactive"));
            Assert.That(arguments["ref"]!.GetValue<string>(), Is.EqualTo("e4"));
            Assert.That(arguments["viewportOnly"]!.GetValue<bool>(), Is.True);
            Assert.That(arguments["cursor"]!.GetValue<int>(), Is.EqualTo(3));
            // A part is never smaller than a page of an outline is useful at.
            Assert.That(arguments["maxChars"]!.GetValue<int>(), Is.EqualTo(1000));
            Assert.That(host, Is.EqualTo("allowed.example"));
            Assert.That(result.Value!.Content, Is.EqualTo("link \"Home\" [e1]"));
            Assert.That(result.Value.NextCursor, Is.EqualTo(9));
            Assert.That(result.Value.Viewport, Is.EqualTo(new BrowserViewport(0, 40, 800, 600, 800, 2000)));
            // The page's own address is newer than the tab's after a same-page navigation.
            Assert.That(result.Value.Page, Is.EqualTo(new BrowserPageState("tab1", "https://example.com/a", "A", false)));
            Assert.That(result.Value.Notice, Is.EqualTo(BrowserTools.UntrustedNotice));
            Assert.That(driver.Released, Is.EqualTo(1));
        });
    }

    [Test]
    public async Task Tools_reject_arguments_before_they_take_a_tab()
    {
        var driver = new FakeDriver();
        var tools = new BrowserTools(driver);

        ToolError?[] errors =
        [
            (await tools.BrowserReadPage(mode: "html")).Error,
            (await tools.BrowserReadPage(depth: -1)).Error,
            (await tools.BrowserFind()).Error,
            (await tools.BrowserFillForm([])).Error,
            (await tools.BrowserFillForm([new BrowserFormField { Ref = " ", Text = "a" }])).Error,
            (await tools.BrowserFillForm([new BrowserFormField { Ref = "e1" }])).Error,
            (await tools.BrowserFillForm([new BrowserFormField { Ref = "e1", Text = "a", Checked = true }])).Error,
            (await tools.BrowserConsoleMessages(level: "fatal")).Error,
            (await tools.BrowserFind(query: "a", selector: "b")).Error,
            (await tools.BrowserNetworkRequests(type: "video")).Error,
            (await tools.BrowserClick()).Error,
            (await tools.BrowserClick(@ref: "e1", x: 1, y: 2)).Error,
            (await tools.BrowserClick(x: 1)).Error,
            (await tools.BrowserClick(@ref: "e1", button: "middle")).Error,
            (await tools.BrowserHover()).Error,
            (await tools.BrowserUploadFile(" ", ["/a.png"])).Error,
            (await tools.BrowserUploadFile("e1", [])).Error,
            (await tools.BrowserUploadFile("e1", ["a.png"])).Error,
            (await tools.BrowserWaitFor(text: "x", seconds: double.NaN)).Error,
            (await tools.BrowserScroll()).Error,
            (await tools.BrowserScroll(direction: "down", to: "top")).Error,
            (await tools.BrowserPressKey("")).Error,
            (await tools.BrowserEvaluate(" ")).Error,
            (await tools.BrowserNavigate()).Error,
            (await tools.BrowserNavigate(url: "https://example.com/", action: "back")).Error,
            (await tools.BrowserNavigate(action: "sideways")).Error,
            (await tools.BrowserNavigate(url: "file:///etc/passwd")).Error,
            (await tools.BrowserNavigate(url: "javascript:alert(1)")).Error,
            (await tools.BrowserNavigate(url: "example.com")).Error,
            (await tools.OpenBrowserTab("beutl://scene/1")).Error,
            (await tools.CloseBrowserTab(" ")).Error
        ];

        Assert.Multiple(() =>
        {
            Assert.That(errors.Select(error => error?.Code), Is.All.EqualTo(ErrorCode.ValidationRejected));
            Assert.That(driver.Requests, Is.Empty);
            Assert.That(driver.Opened, Is.Empty);
            Assert.That(driver.Closed, Is.Empty);
        });
    }

    [Test]
    public async Task Navigating_asks_for_the_destination_and_does_not_wait_for_the_page_it_leaves()
    {
        var driver = new FakeDriver();
        var tools = new BrowserTools(driver);

        ToolResult<BrowserNavigateResponse> opened = await tools.BrowserNavigate(url: " https://media.example/sounds ", tabId: "tab1");
        ToolResult<BrowserNavigateResponse> back = await tools.BrowserNavigate(action: "Back");

        Assert.Multiple(() =>
        {
            Assert.That(opened.IsSuccess, Is.True, opened.Error?.Message);
            Assert.That(back.IsSuccess, Is.True, back.Error?.Message);
            Assert.That(driver.Requests, Is.EqualTo(new (string?, BrowserPageRequest)[]
            {
                ("tab1", new BrowserPageRequest(BrowserAccess.Read, new Uri("https://media.example/sounds"), WaitForLoad: false)),
                (null, new BrowserPageRequest(BrowserAccess.Read, null, WaitForLoad: false))
            }));
            Assert.That(driver.Navigations, Is.EqualTo(new (BrowserNavigation, Uri?)[]
            {
                (BrowserNavigation.Url, new Uri("https://media.example/sounds")), (BrowserNavigation.Back, null)
            }));
            Assert.That(driver.Settled, Is.EqualTo(2));
            Assert.That(driver.Calls, Is.Empty);
        });
    }

    [Test]
    public async Task A_click_acts_on_the_site_and_reports_the_tabs_it_opened()
    {
        var driver = new FakeDriver();
        driver.Answer = _ =>
        {
            driver.Tabs.Add(new BrowserTabInfo("tab2", "https://example.com/new", null, true, true));
            return Reply("""{"element":"link \"Open\" [e2]","obscuredBy":"dialog \"Cookies\" [e9]"}""");
        };

        ToolResult<BrowserClickResponse> result = await new BrowserTools(driver).BrowserClick(@ref: "e2", doubleClick: true);

        Assert.That(result.IsSuccess, Is.True, result.Error?.Message);
        (string operation, JsonObject arguments, _) = driver.Calls.Single();
        Assert.Multiple(() =>
        {
            Assert.That(driver.Requests.Single().Request, Is.EqualTo(new BrowserPageRequest(BrowserAccess.Act)));
            Assert.That(operation, Is.EqualTo("click"));
            Assert.That(arguments.ToJsonString(), Is.EqualTo("""{"ref":"e2","button":"left","doubleClick":true}"""));
            Assert.That(result.Value!.ObscuredBy, Is.EqualTo("dialog \"Cookies\" [e9]"));
            Assert.That(result.Value.OpenedTabs!.Select(tab => tab.TabId), Is.EqualTo(new[] { "tab2" }));
            Assert.That(driver.Settled, Is.EqualTo(1));
        });
    }

    [Test]
    public async Task Click_names_the_file_the_tab_then_asks_about()
    {
        var driver = new FakeDriver { Answer = _ => Reply("""{"element":"button \"Download\" [e2]"}""") };
        driver.OfferedDownload = "rain.mp3";

        ToolResult<BrowserClickResponse> result = await new BrowserTools(driver).BrowserClick(@ref: "e2");

        Assert.That(result.Value?.OfferedDownload, Is.EqualTo("rain.mp3"), result.Error?.Message);
        Assert.That(driver.StartedDownloads, Is.Empty);
    }

    [Test]
    public async Task A_screenshot_has_the_pages_own_pixels_unless_an_element_is_asked_for()
    {
        var driver = new FakeDriver { Capture = Picture(1600, 1200, new SKRectI(200, 400, 600, 600)) };
        driver.Answer = operation => operation == "info" ? Reply("{}") : Reply("""{"rect":{"x":0,"y":0,"width":800,"height":600}}""");
        var tools = new BrowserTools(driver);

        // The engine draws two pixels for each of the page's; the image has one, so its points are the viewport's.
        (JsonNode page, SKBitmap whole) = Screenshot(await tools.BrowserScreenshot());
        using (whole)
        {
            Assert.Multiple(() =>
            {
                Assert.That((whole.Width, whole.Height), Is.EqualTo((800, 600)));
                Assert.That(page["cssPixelsPerImagePixel"]!.GetValue<double>(), Is.EqualTo(1));
                Assert.That(page["notice"]!.GetValue<string>(), Is.EqualTo(BrowserTools.UntrustedNotice));
                AssertColor(whole.GetPixel(110, 210), SKColors.Red);
                AssertColor(whole.GetPixel(90, 210), SKColors.White);
                Assert.That(driver.Requests.Single(), Is.EqualTo((null as string, new BrowserPageRequest(BrowserAccess.Read))));
                // The site is checked again once the picture is taken.
                Assert.That(driver.Events, Is.EqualTo(new[] { "captureTarget", "capture", "info" }));
                Assert.That(driver.Released, Is.EqualTo(1));
            });
        }

        // A smaller limit makes the points count for more.
        (page, SKBitmap small) = Screenshot(await tools.BrowserScreenshot(maxSize: 400));
        using (small)
        {
            Assert.That((small.Width, small.Height), Is.EqualTo((400, 300)));
            Assert.That(page["cssPixelsPerImagePixel"]!.GetValue<double>(), Is.EqualTo(2));
        }

        // An element keeps what the engine drew, and nothing around it.
        driver.Answer = operation => operation == "info"
            ? Reply("{}")
            : Reply("""{"element":"image \"Rain\" [e4]","rect":{"x":100,"y":200,"width":200,"height":100}}""");
        (page, SKBitmap element) = Screenshot(await tools.BrowserScreenshot(@ref: " e4 "));
        using (element)
        {
            Assert.Multiple(() =>
            {
                Assert.That(driver.Calls[^2].Arguments["ref"]!.GetValue<string>(), Is.EqualTo("e4"));
                Assert.That((element.Width, element.Height), Is.EqualTo((400, 200)));
                Assert.That(page["cssPixelsPerImagePixel"]!.GetValue<double>(), Is.EqualTo(0.5));
                Assert.That(page["region"]!["x"]!.GetValue<int>(), Is.EqualTo(100));
                Assert.That(page["element"]!.GetValue<string>(), Does.StartWith("image"));
                AssertColor(element.GetPixel(3, 3), SKColors.Red);
                AssertColor(element.GetPixel(396, 196), SKColors.Red);
            });
        }
    }

    [Test]
    public async Task A_screenshot_is_of_the_site_of_the_call_only()
    {
        var driver = new FakeDriver { Capture = Picture(800, 600, default) };
        driver.Answer = operation => operation == "info"
            ? """{"error":{"code":"page_changed","message":"The tab now shows other.example."}}"""
            : Reply("""{"rect":{"x":0,"y":0,"width":800,"height":600}}""");
        CallToolResult moved = await new BrowserTools(driver).BrowserScreenshot();
        driver.Host = "";
        CallToolResult blank = await new BrowserTools(driver).BrowserScreenshot();

        Assert.Multiple(() =>
        {
            Assert.That(moved.Content, Has.Count.EqualTo(1));
            Assert.That(Json(moved)["error"]!["code"]!.GetValue<string>(), Is.EqualTo(ErrorCode.BrowserPageChanged));
            Assert.That(Json(blank)["error"]!["code"]!.GetValue<string>(), Is.EqualTo(ErrorCode.BrowserUnavailable));
            Assert.That(driver.Events.Count(step => step == "capture"), Is.EqualTo(1));
        });
    }

    [Test]
    public async Task A_screenshot_waits_for_a_page_that_is_scrolling()
    {
        var driver = new FakeDriver { Capture = Picture(800, 600, default) };
        int looks = 0;
        int movesUntil = 3;
        driver.Answer = _ => Reply("""{"rect":{"x":0,"y":0,"width":800,"height":600}}""")
            .Replace("\"scrollY\":40", "\"scrollY\":" + Math.Min(looks++, movesUntil));

        (JsonNode value, SKBitmap image) = Screenshot(await new BrowserTools(driver).BrowserScreenshot());
        image.Dispose();
        Assert.Multiple(() =>
        {
            Assert.That(value["viewport"]!["scrollY"]!.GetValue<int>(), Is.EqualTo(3));
            Assert.That(driver.Events.Count(step => step == "capture"), Is.EqualTo(3));
        });

        movesUntil = int.MaxValue;
        Assert.That(Json(await new BrowserTools(driver).BrowserScreenshot())["error"]!["code"]!.GetValue<string>(),
            Is.EqualTo(ErrorCode.BrowserPageChanged));
    }

    private static JsonNode Json(CallToolResult result) => JsonNode.Parse(((TextContentBlock)result.Content[0]).Text)!;

    private static (JsonNode Value, SKBitmap Image) Screenshot(CallToolResult result)
    {
        JsonNode json = Json(result);
        Assert.That(json["error"], Is.Null, json.ToJsonString());
        var image = (ImageContentBlock)result.Content[1];
        Assert.That(image.MimeType, Is.EqualTo("image/jpeg"));
        SKBitmap bitmap = SKBitmap.Decode(image.DecodedData.ToArray());
        Assert.That(json["value"]!["imageWidth"]!.GetValue<int>(), Is.EqualTo(bitmap.Width));
        Assert.That(json["value"]!["imageHeight"]!.GetValue<int>(), Is.EqualTo(bitmap.Height));
        return (json["value"]!, bitmap);
    }

    private static byte[] Picture(int width, int height, SKRectI red)
    {
        using var bitmap = new SKBitmap(width, height);
        bitmap.Erase(SKColors.White);
        bitmap.Erase(SKColors.Red, red);
        using SKData data = bitmap.Encode(SKEncodedImageFormat.Png, 100);
        return data.ToArray();
    }

    private static void AssertColor(SKColor actual, SKColor expected)
        => Assert.That(
            Math.Abs(actual.Red - expected.Red) + Math.Abs(actual.Green - expected.Green) + Math.Abs(actual.Blue - expected.Blue),
            Is.LessThan(24), $"{actual} is not {expected}");

    [Test]
    public async Task A_file_that_is_still_loading_is_waited_for()
    {
        var driver = new FakeDriver();
        int looks = 0;
        driver.Answer = _ => ++looks < 3
            ? Reply("""{"total":0,"requests":[]}""")
            : Reply("""{"total":1,"requests":[{"url":"https://cdn.example/a.mp3","type":"media","status":null,"bytes":null,"count":1,"secondsAgo":0,"element":null}]}""");

        BrowserNetworkRequestsResponse found = (await new BrowserTools(driver).BrowserNetworkRequests(type: "media")).Value!;
        Assert.That(found.Requests.Single().Url, Is.EqualTo("https://cdn.example/a.mp3"));
        Assert.That(looks, Is.EqualTo(3));

        // A page that has loaded nothing at all is told at once.
        looks = 0;
        Assert.That((await new BrowserTools(driver).BrowserNetworkRequests()).Value!.Total, Is.Zero);
        Assert.That(looks, Is.EqualTo(1));
    }

    [Test]
    public async Task Requests_are_listed_with_what_the_engine_tells_of_them()
    {
        var driver = new FakeDriver();
        driver.Answer = _ => Reply("""
            {"total":9,"requests":[
              {"url":"https://cdn.example/a.mp4?sig=1","type":"media","status":206,"bytes":5000000000,"count":4,"secondsAgo":1.5,"element":"video [e1]"},
              {"url":"https://cdn.example/b.mp3","type":"media","status":null,"bytes":null,"count":0,"secondsAgo":8,"element":null}]}
            """);

        ToolResult<BrowserNetworkRequestsResponse> result = await new BrowserTools(driver)
            .BrowserNetworkRequests(type: " Media ", query: " cdn ", limit: 1000);

        Assert.That(result.IsSuccess, Is.True, result.Error?.Message);
        (string operation, JsonObject arguments, _) = driver.Calls.Single();
        Assert.Multiple(() =>
        {
            Assert.That(driver.Requests.Single().Request, Is.EqualTo(new BrowserPageRequest(BrowserAccess.Read)));
            Assert.That(operation, Is.EqualTo("requests"));
            Assert.That(arguments["type"]!.GetValue<string>(), Is.EqualTo("media"));
            Assert.That(arguments["query"]!.GetValue<string>(), Is.EqualTo("cdn"));
            Assert.That(arguments["limit"]!.GetValue<int>(), Is.EqualTo(200));
            Assert.That(result.Value!.Requests, Is.EqualTo(new[]
            {
                new BrowserRequest("https://cdn.example/a.mp4?sig=1", "media", 206, 5_000_000_000, 4, 1.5, "video [e1]"),
                new BrowserRequest("https://cdn.example/b.mp3", "media", null, null, 0, 8, null)
            }));
            Assert.That(result.Value.Total, Is.EqualTo(9));
            Assert.That(result.Value.Notice, Is.EqualTo(BrowserTools.UntrustedNotice));
        });
    }

    [Test]
    public async Task An_operation_goes_on_in_the_frame_the_page_names()
    {
        var driver = new FakeDriver();
        var gone = new FakeFrame(1, "1", "gone.example") { Answers = false };
        var player = new FakeFrame(3, "1", "player.example") { Answer = _ => Reply("""{"element":"button [f3e1abc]","obscuredBy":null}""") };
        driver.Frames.AddRange([gone, new FakeFrame(2, "0", "ads.example"), player]);
        // What the page answers for a point in its second frame.
        driver.Answer = _ => """{"frame":{"path":[1],"x":12.5,"y":40}}""";

        ToolResult<BrowserClickResponse> clicked = await new BrowserTools(driver).BrowserClick(x: 60, y: 90);

        Assert.Multiple(() =>
        {
            // The answer chosen for a dialog of this click is not left for one of the page's own.
            Assert.That(driver.Events, Is.EqualTo(new[] { "click", "forgetAnswer" }));
            Assert.That(clicked.IsSuccess, Is.True, clicked.Error?.Message);
            Assert.That(clicked.Value!.Element, Is.EqualTo("button [f3e1abc]"));
            string call = player.Calls.Single();
            // It is bound to the site of the frame, and its point is the frame's own.
            Assert.That(call, Does.StartWith("\"click\"").And.EndWith(",null,\"player.example\")"));
            Assert.That(call, Does.Contain("\"x\":12.5").And.Contain("\"y\":40").And.Contain("\"frameId\":3"));
        });

        // A ref of a frame names the frame that has it, and the page is not asked.
        driver.Calls.Clear();
        player.Answer = _ => Reply("""{"content":"text","cursor":0,"nextCursor":null,"totalLines":1,"truncated":false}""");
        BrowserReadPageResponse read = (await new BrowserTools(driver).BrowserReadPage(@ref: "f3e7abc")).Value!;
        ToolResult<BrowserReadPageResponse> stale = await new BrowserTools(driver).BrowserReadPage(@ref: "f4e7abc");
        Assert.Multiple(() =>
        {
            Assert.That(driver.Calls, Is.Empty);
            Assert.That(read.Frame, Is.EqualTo("https://player.example/frame"));
            // The page is the one around it.
            Assert.That(read.Page.Url, Is.EqualTo("https://example.com/"));
            Assert.That(stale.Error?.Code, Is.EqualTo(ErrorCode.StaleHandle));
        });

        // What is done to an element of the page stays in the page, whatever the page answers.
        player.Calls.Clear();
        Assert.That((await new BrowserTools(driver).BrowserClick(@ref: "e1abc")).Error?.Code, Is.EqualTo(ErrorCode.BrowserScriptFailed));
        Assert.That((await new BrowserTools(driver).BrowserType("rain", @ref: "e1abc")).Error?.Code, Is.EqualTo(ErrorCode.BrowserScriptFailed));
        Assert.That(player.Calls, Is.Empty);

        // A frame hands on to the frames inside it, and not to the one beside it.
        player.Answer = _ => """{"frame":{"path":[0],"x":1,"y":1}}""";
        Assert.That((await new BrowserTools(driver).BrowserClick(x: 60, y: 90)).Error?.Code, Is.EqualTo(ErrorCode.BrowserScriptFailed));

        driver.Frames.Remove(player);
        Assert.That((await new BrowserTools(driver).BrowserReadPage(@ref: "e2")).Error?.Code, Is.EqualTo(ErrorCode.BrowserUnavailable));
    }

    [Test]
    public async Task A_file_found_in_a_frame_is_requested_as_from_there()
    {
        var driver = new FakeDriver();
        driver.Answer = _ => """{"frame":{"path":[0],"x":null,"y":null}}""";
        driver.Frames.Add(new FakeFrame(1, "0", "player.example") { Answer = _ => Reply("""{"referrer":"document"}""") });
        driver.Downloads.Enqueue(new BrowserDownload(BrowserDownloadState.Completed, "a.mp4", "/p/a.mp4"));

        Assert.That((await new BrowserTools(driver).BrowserDownload(url: "https://cdn.example/a.mp4", @ref: "e2")).Error, Is.Null);
        Assert.That(driver.StartedDownloads.Single(), Is.EqualTo(new BrowserDownloadRequest(
            new Uri("https://cdn.example/a.mp4"), null, BrowserReferrer.Origin, new Uri("https://player.example/frame"))));
    }

    [Test]
    public async Task Click_and_outline_options_reach_the_page_only_when_given()
    {
        var driver = new FakeDriver { Answer = _ => Reply("""{"element":"option [e1]","content":"","cursor":0,"nextCursor":null,"totalLines":0,"truncated":false}""") };
        var tools = new BrowserTools(driver);

        await tools.BrowserClick(@ref: "e1");
        await tools.BrowserClick(@ref: "e1", modifiers: ["ControlOrMeta", "Shift"]);
        await tools.BrowserReadPage();
        await tools.BrowserReadPage(depth: 0, boxes: true);

        Assert.Multiple(() =>
        {
            Assert.That(driver.Calls[0].Arguments.ContainsKey("modifiers"), Is.False);
            Assert.That(driver.Calls[1].Arguments["modifiers"]!.ToJsonString(), Is.EqualTo("""["ControlOrMeta","Shift"]"""));
            Assert.That(driver.Calls[2].Arguments.ContainsKey("depth") || driver.Calls[2].Arguments.ContainsKey("boxes"), Is.False);
            Assert.That(driver.Calls[3].Arguments["depth"]!.GetValue<int>(), Is.Zero);
            Assert.That(driver.Calls[3].Arguments["boxes"]!.GetValue<bool>(), Is.True);
        });
    }

    [Test]
    public async Task A_form_is_filled_as_one_action_around_a_field_that_fails()
    {
        var driver = new FakeDriver();
        driver.AnswerScript = (_, arguments, _) => arguments["ref"]?.GetValue<string>() switch
        {
            null => "{}",
            "e1" => """{"error":{"code":"sensitive_field","message":"This field takes a password."}}""",
            "e4" => """{"error":{"code":"stale_ref","message":"Element e4 is no longer on the page."}}""",
            var name => Reply($$"""{"element":"field [{{name}}]","value":"v","dialogs":[{"type":"alert","message":"{{name}}","accepted":true}]}""")
        };

        ToolResult<BrowserFillFormResponse> result = await new BrowserTools(driver).BrowserFillForm(
        [
            new BrowserFormField { Ref = "e1", Text = "secret" },
            new BrowserFormField { Ref = " e2 ", Options = ["Rain", "Wind"] },
            new BrowserFormField { Ref = "e3", Checked = false },
            new BrowserFormField { Ref = "e4", Text = "" }
        ]);

        Assert.That(result.IsSuccess, Is.True, result.Error?.Message);
        Assert.Multiple(() =>
        {
            Assert.That(driver.Requests.Single().Request, Is.EqualTo(new BrowserPageRequest(BrowserAccess.Act)));
            // The action begins before the first field, which can fail.
            Assert.That(driver.Calls[0].Operation, Is.EqualTo("beginAction"));
            Assert.That(driver.Calls.Skip(1).Select(call => call.Arguments.ToJsonString()), Is.EqualTo(new[]
            {
                """{"ref":"e1","sameAction":true,"text":"secret"}""",
                """{"ref":"e2","sameAction":true,"options":["Rain","Wind"]}""",
                """{"ref":"e3","sameAction":true,"checked":false}""",
                """{"ref":"e4","sameAction":true,"text":""}"""
            }));
            Assert.That(result.Value!.Fields, Is.EqualTo(new[]
            {
                new BrowserFilledField("e1", null, null, "This field takes a password."),
                new BrowserFilledField("e2", "field [e2]", "v", null),
                new BrowserFilledField("e3", "field [e3]", "v", null),
                new BrowserFilledField("e4", null, null, "Element e4 is no longer on the page.")
            }));
            Assert.That(result.Value.Failed, Is.EqualTo(2));
            Assert.That(result.Value.Dialogs!.Select(dialog => dialog.Message), Is.EqualTo(new[] { "e2", "e3" }));
            Assert.That(driver.Settled, Is.EqualTo(1));
        });

        // A page on another site ends the call.
        driver.AnswerScript = (_, _, _) => """{"error":{"code":"page_changed","message":"The tab now shows other.example."}}""";
        Assert.That((await new BrowserTools(driver).BrowserFillForm([new BrowserFormField { Ref = "e1", Text = "a" }])).Error?.Code,
            Is.EqualTo(ErrorCode.BrowserPageChanged));
    }

    [Test]
    public async Task Console_messages_are_asked_for_by_their_weight()
    {
        var driver = new FakeDriver
        {
            Answer = _ => Reply("""{"total":3,"messages":[{"level":"error","text":"boom","source":"https://a.example/a.js:3","secondsAgo":1.5},{"level":"warning","text":"old","source":null,"secondsAgo":9}]}""")
        };

        BrowserConsoleMessagesResponse result = (await new BrowserTools(driver).BrowserConsoleMessages(level: "Warning", query: " o ", limit: 500)).Value!;

        Assert.Multiple(() =>
        {
            Assert.That(driver.Calls.Single().Arguments.ToJsonString(), Is.EqualTo("""{"rank":1,"limit":200,"maxChars":20000,"query":"o"}"""));
            Assert.That(result.Messages, Is.EqualTo(new[]
            {
                new BrowserConsoleMessage("error", "boom", "https://a.example/a.js:3", 1.5), new BrowserConsoleMessage("warning", "old", null, 9)
            }));
            Assert.That(result.Total, Is.EqualTo(3));
            Assert.That(result.Notice, Is.EqualTo(BrowserTools.UntrustedNotice));
        });
    }

    [Test]
    public async Task Files_go_to_the_page_in_parts_once_the_user_has_let_them()
    {
        string path = Path.GetFullPath("/videos/clip.mp4");
        byte[] content = new byte[2 * 1024 * 1024 + 5];
        new Random(1).NextBytes(content);
        var driver = new FakeDriver { Uploads = [new BrowserUpload("clip.mp4", new MemoryStream(content)), new BrowserUpload("empty.bin", new MemoryStream())] };
        driver.Answer = _ => Reply("""{"element":"filechooser [e3]"}""");

        ToolResult<BrowserUploadResponse> result = await new BrowserTools(driver).BrowserUploadFile(" e3 ", [path, path]);

        Assert.That(result.IsSuccess, Is.True, result.Error?.Message);
        Assert.Multiple(() =>
        {
            Assert.That(driver.Requests.Single().Request, Is.EqualTo(new BrowserPageRequest(BrowserAccess.Act)));
            // The page is asked whether it takes them before the user is asked whether they may go.
            Assert.That(driver.Events, Is.EqualTo(new[]
            {
                "uploadTarget", "open allowed.example", "uploadPart", "uploadPart", "uploadPart", "uploadPart", "uploadEnd"
            }));
            JsonObject first = driver.Calls[1].Arguments;
            Assert.That(first["files"]!.ToJsonString(), Is.EqualTo("""[{"name":"clip.mp4","type":"video/mp4"},{"name":"empty.bin","type":""}]"""));
            Assert.That(
                driver.Calls.Skip(2).Take(3).SelectMany(call => Convert.FromBase64String(call.Arguments["data"]!.GetValue<string>())),
                Is.EqualTo(content));
            Assert.That(driver.Calls.Skip(1).Select(call => call.Arguments["run"]!.GetValue<string>()).Distinct().Count(), Is.EqualTo(1));
            Assert.That(result.Value!.Files, Is.EqualTo(new[]
            {
                new BrowserUploadedFile("clip.mp4", content.Length), new BrowserUploadedFile("empty.bin", 0)
            }));
            Assert.That(driver.Uploads[0].Content.CanRead, Is.False);
        });
    }

    [Test]
    public async Task A_file_does_not_follow_a_frame_to_another_site()
    {
