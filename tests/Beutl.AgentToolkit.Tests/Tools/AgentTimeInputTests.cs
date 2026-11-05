using System.Text.Json;
using System.Text.Json.Nodes;
using Beutl.AgentToolkit.Common;
using Beutl.AgentToolkit.Documents;
using Beutl.AgentToolkit.Reconciliation;
using Beutl.AgentToolkit.Sessions;
using Beutl.AgentToolkit.Tests.Helpers;
using Beutl.AgentToolkit.Tools;
using Beutl.Animation;
using Beutl.Engine;
using Beutl.Graphics.Shapes;
using Beutl.ProjectSystem;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

namespace Beutl.AgentToolkit.Tests.Tools;

// A time an agent writes is a number of seconds, as a JSON number or as text ("8", "0.5"), or a TimeSpan string
// ("00:00:08"). A bare number used to read as days, or as flicks from JSON, wherever the TimeSpan parsers got it.
public sealed class AgentTimeInputTests
{
    // --- Tool parameters: create_project and add_scene ---

    [TestCase("8", "00:00:08")]
    [TestCase("0.5", "00:00:00.5000000")]
    [TestCase("1.25", "00:00:01.2500000")]
    [TestCase("00:00:08", "00:00:08")]
    [TestCase("00:00:01.500", "00:00:01.5000000")]
    // hh:mm, as TimeSpan reads it.
    [TestCase("0:08", "00:08:00")]
    public async Task Create_project_reads_the_duration_as_seconds_or_as_a_time_span(string duration, string expected)
    {
        string root = TestWorkspace.CreateDirectory();
        using var source = new FileSessionSource(TestFonts.Manager);
        SessionTools tools = TestSessions.CreateSessionTools(source, new AgentSessionManager());

        ToolResult<CreateProjectResponse> created = await tools.CreateProject(
            Path.Combine(root, "time.bep"), width: 320, height: 180, frameRate: 30, duration: duration);

        Assert.That(created.IsSuccess, Is.True, created.Error?.Message);
        Assert.That(created.Value!.Summary.Scenes.Single().Duration, Is.EqualTo(expected));
    }

    [TestCase("8s")]
    [TestCase("abc")]
    [TestCase("NaN")]
    [TestCase("Infinity")]
    [TestCase("1e400")]
    [TestCase("1e20")]
    [TestCase("")]
    public async Task Create_project_names_both_forms_for_a_duration_that_is_neither(string duration)
    {
        string root = TestWorkspace.CreateDirectory();
        using var source = new FileSessionSource(TestFonts.Manager);
        SessionTools tools = TestSessions.CreateSessionTools(source, new AgentSessionManager());

        ToolResult<CreateProjectResponse> result = await tools.CreateProject(
            Path.Combine(root, "time.bep"), width: 320, height: 180, frameRate: 30, duration: duration);

        Assert.Multiple(() =>
        {
            Assert.That(result.IsSuccess, Is.False);
            Assert.That(result.Error!.Code, Is.EqualTo(ErrorCode.ValidationRejected));
            Assert.That(result.Error.Target, Is.EqualTo("duration"));
            // The accepted forms: seconds, and a TimeSpan string.
            Assert.That(result.Error.Message, Does.Contain("seconds").And.Contain("00:00:08"));
        });
    }

    [TestCase("0")]
    [TestCase("-3")]
    [TestCase("-0.5")]
    public async Task Create_project_still_requires_a_positive_duration_of_bare_seconds(string duration)
    {
        string root = TestWorkspace.CreateDirectory();
        using var source = new FileSessionSource(TestFonts.Manager);
        SessionTools tools = TestSessions.CreateSessionTools(source, new AgentSessionManager());

        ToolResult<CreateProjectResponse> result = await tools.CreateProject(
            Path.Combine(root, "time.bep"), width: 320, height: 180, frameRate: 30, duration: duration);

        Assert.Multiple(() =>
        {
            Assert.That(result.IsSuccess, Is.False);
            Assert.That(result.Error!.Code, Is.EqualTo(ErrorCode.ValidationRejected));
            Assert.That(result.Error.Target, Is.EqualTo("duration"));
        });
    }

    [TestCase("2", "3.5", "00:00:02", "00:00:03.5000000")]
    [TestCase("0", "10", "00:00:00", "00:00:10")]
    [TestCase("00:00:02", "00:00:03", "00:00:02", "00:00:03")]
    public async Task Add_scene_reads_the_start_and_the_duration_as_seconds_or_as_a_time_span(
        string start, string duration, string expectedStart, string expectedDuration)
    {
        string root = TestWorkspace.CreateDirectory();
        using var source = new FileSessionSource(TestFonts.Manager);
        SessionTools tools = TestSessions.CreateSessionTools(source, new AgentSessionManager());
        ToolResult<CreateProjectResponse> created = await tools.CreateProject(
            Path.Combine(root, "time.bep"), width: 320, height: 180, frameRate: 30, duration: "10");
        Assert.That(created.IsSuccess, Is.True, created.Error?.Message);

        ToolResult<AddSceneResponse> added = await tools.AddScene(
            created.Value!.Session, width: 320, height: 180, start: start, duration: duration, name: "second");

        Assert.That(added.IsSuccess, Is.True, added.Error?.Message);
        SceneSummary scene = added.Value!.Summary.Scenes.Single(item => item.Name == "second");
        Assert.Multiple(() =>
        {
            Assert.That(scene.Start, Is.EqualTo(expectedStart));
            Assert.That(scene.Duration, Is.EqualTo(expectedDuration));
        });
    }

    [TestCase("start", "8s")]
    [TestCase("duration", "abc")]
    public async Task Add_scene_names_both_forms_for_a_time_that_is_neither(string field, string text)
    {
        string root = TestWorkspace.CreateDirectory();
        using var source = new FileSessionSource(TestFonts.Manager);
        SessionTools tools = TestSessions.CreateSessionTools(source, new AgentSessionManager());
        ToolResult<CreateProjectResponse> created = await tools.CreateProject(
            Path.Combine(root, "time.bep"), width: 320, height: 180, frameRate: 30, duration: "10");
        Assert.That(created.IsSuccess, Is.True, created.Error?.Message);

        ToolResult<AddSceneResponse> added = await tools.AddScene(
            created.Value!.Session,
            width: 320,
            height: 180,
            start: field == "start" ? text : "0",
            duration: field == "duration" ? text : "2");

        Assert.Multiple(() =>
        {
            Assert.That(added.IsSuccess, Is.False);
            Assert.That(added.Error!.Code, Is.EqualTo(ErrorCode.ValidationRejected));
            Assert.That(added.Error.Target, Is.EqualTo(field));
            Assert.That(added.Error.Message, Does.Contain("seconds").And.Contain("00:00:08"));
        });
    }

    // The parameters carry a description that names the form, so an agent need not guess it.
    [Test]
    public async Task The_tool_schema_names_the_time_form_on_each_time_parameter()
    {
        await using InProcessAgentToolkitServer server =
            await InProcessAgentToolkitServer.StartAsync(TestWorkspace.CreateDirectory());

        IList<McpClientTool> tools = await server.Client.ListToolsAsync();

        var described = new List<string>();
        foreach ((string tool, string parameter) in new[]
                 {
                     ("create_project", "duration"), ("add_scene", "start"), ("add_scene", "duration")
                 })
        {
            JsonElement property = tools.Single(item => item.Name == tool)
                .JsonSchema.GetProperty("properties").GetProperty(parameter);
            string description = property.TryGetProperty("description", out JsonElement text)
                ? text.GetString() ?? string.Empty
                : string.Empty;
            if (!description.Contains("seconds", StringComparison.Ordinal)
                || !description.Contains("00:00:08", StringComparison.Ordinal)
                || !description.Contains("0:08", StringComparison.Ordinal))
            {
                described.Add($"{tool}.{parameter}: {description}");
            }
        }

        Assert.That(described, Is.Empty, "Parameters whose description does not name the accepted time forms.");
    }

    // The Issue's three steps, over the MCP binding of the stdio host.
    [Test]
    public async Task A_stdio_session_reads_bare_numbers_as_seconds_in_every_place_the_issue_names()
    {
        string workspace = TestWorkspace.CreateDirectory();
        await using InProcessAgentToolkitServer server =
            await InProcessAgentToolkitServer.StartAsync(TestWorkspace.CreateDirectory());
        McpClient client = server.Client;

        // 1. An 8-second project from "8".
        CallToolResult first = await client.CallToolAsync("create_project", new Dictionary<string, object?>
        {
            ["path"] = Path.Combine(workspace, "eight.bep"),
            ["width"] = 320,
            ["height"] = 180,
            ["frameRate"] = 30,
            ["duration"] = "8"
        });
        ToolResult<CreateProjectResponse> firstResult = ToolResultReader.Read<CreateProjectResponse>(first);
        Assert.That(firstResult.IsSuccess, Is.True, firstResult.Error?.Message);
        Assert.That(firstResult.Value!.Summary.Scenes.Single().Duration, Is.EqualTo("00:00:08"));

        // 2. An Element at 2 s lasting 1 s, in a 10-second scene.
        CallToolResult second = await client.CallToolAsync("create_project", new Dictionary<string, object?>
        {
            ["path"] = Path.Combine(workspace, "ten.bep"),
            ["width"] = 320,
            ["height"] = 180,
            ["frameRate"] = 30,
            ["duration"] = "00:00:10"
        });
        Assert.That(ToolResultReader.Read<CreateProjectResponse>(second).IsSuccess, Is.True);
        JsonObject patch = new()
        {
            ["Elements"] = new JsonArray(new JsonObject
            {
                ["$type"] = IdentityHelper.WriteDiscriminator(typeof(Element)),
                [nameof(Element.Start)] = "2",
                [nameof(Element.Length)] = "1",
                [nameof(Element.Objects)] = new JsonArray(new JsonObject
                {
                    ["$type"] = IdentityHelper.WriteDiscriminator(typeof(RectShape)),
                    ["Animations"] = new JsonObject
                    {
                        // 3. A keyframe at 1 s, written as "1".
                        [nameof(RectShape.Width)] = new JsonObject
                        {
                            [KeyFrameShorthand.PropertyName] = new JsonArray(new JsonArray(0, 100), new JsonArray("1", 200))
                        }
                    }
                })
            })
        };
        CallToolResult applied = await client.CallToolAsync("apply_edit", new Dictionary<string, object?>
        {
            ["patch"] = patch,
            ["schemaVersion"] = SchemaVersion.Current
        });
        ToolResult<ApplyEditResponse> appliedResult = ToolResultReader.Read<ApplyEditResponse>(applied);
        Assert.That(appliedResult.IsSuccess, Is.True, appliedResult.Error?.Message);

        CallToolResult summary = await client.CallToolAsync("read_document_summary", new Dictionary<string, object?>());
        ToolResult<DocumentSummaryResponse> summaryResult = ToolResultReader.Read<DocumentSummaryResponse>(summary);
        Assert.That(summaryResult.IsSuccess, Is.True, summaryResult.Error?.Message);
        ElementSummary element = summaryResult.Value!.Elements.Single();

        CallToolResult document = await client.CallToolAsync("read_document", new Dictionary<string, object?>());
        JsonObject root = ToolResultReader.Read<ReadDocumentResponse>(document).Value!.Document!;
        JsonArray keyFrames = root["Elements"]![0]!["Objects"]![0]!["Animations"]![nameof(RectShape.Width)]!["KeyFrames"]!
            .AsArray();

        Assert.Multiple(() =>
        {
            Assert.That(element.Start, Is.EqualTo("00:00:02"));
            Assert.That(element.Length, Is.EqualTo("00:00:01"));
            Assert.That(keyFrames.Select(keyFrame => keyFrame!["KeyTime"]!.GetValue<string>()),
                Is.EqualTo(new[] { "00:00:00", "00:00:01" }));
        });
    }

    // --- Document fields read by apply_edit ---

    [TestCase("2", "1", 2.0, 1.0)]
    [TestCase(2, 1, 2.0, 1.0)]
    [TestCase(0.5, 1.5, 0.5, 1.5)]
    [TestCase("0.5", "1.25", 0.5, 1.25)]
    [TestCase("00:00:02", "00:00:01", 2.0, 1.0)]
    [TestCase("00:00:02", 1, 2.0, 1.0)]
    [TestCase(2, "00:00:01", 2.0, 1.0)]
    [TestCase("2", 1, 2.0, 1.0)]
    // hh:mm, as TimeSpan reads it.
    [TestCase("0:08", "1", 480.0, 1.0)]
    public void An_inserted_Element_reads_Start_and_Length_as_seconds_or_as_a_time_span(
        object start, object length, double expectedStart, double expectedLength)
    {
        Scene scene = TestWorkspace.CreateScene();
        using var session = new AgentToolkitTestSession(scene);

        ToolResult<ApplyEditResponse> apply = session.CreateEditTools().ApplyEdit(
            patch: InsertRect(Json(start), Json(length)),
            schemaVersion: SchemaVersion.Current);

        Assert.That(apply.IsSuccess, Is.True, apply.Error?.Message);
        Element element = scene.Children.Single();
        Assert.Multiple(() =>
        {
            Assert.That(element.Start.Value, Is.EqualTo(MediaTime.FromSeconds(expectedStart)));
            Assert.That(element.Length.Value, Is.EqualTo(MediaTime.FromSeconds(expectedLength)));
        });
    }

    // Half a frame at 30 fps twice ends on frame 1, whether the start and the length are numbers, texts or one of each, as
    // the end of two TimeSpan strings does.
    [TestCase(0.0166667, 0.0166667)]
    [TestCase("0.0166667", "0.0166667")]
    [TestCase(0.0166667, "0.0166667")]
    [TestCase("0.0166667", 0.0166667)]
    public void An_inserted_Element_ends_on_the_same_frame_whether_its_times_are_numbers_or_texts(object start, object length)
    {
        var rate = new Rational(30, 1);
        Scene scene = TestWorkspace.CreateScene();
        scene.FrameRate.Value = rate;
        using var session = new AgentToolkitTestSession(scene);

        ToolResult<ApplyEditResponse> apply = session.CreateEditTools().ApplyEdit(
            patch: InsertRect(Json(start), Json(length)),
            schemaVersion: SchemaVersion.Current);

        Assert.That(apply.IsSuccess, Is.True, apply.Error?.Message);
        Element element = scene.Children.Single();
        Assert.That(element.Start.Value + element.Length.Value, Is.EqualTo(MediaTime.FromFrames(1, rate)));
    }

    [TestCase(5)]
    [TestCase("5")]
    [TestCase("00:00:05")]
    public void An_existing_Element_takes_a_new_Length_as_seconds_or_as_a_time_span(object length)
    {
        Scene scene = TestWorkspace.CreateScene();
        Element element = TestWorkspace.AddElement(scene, MediaTime.FromSeconds(1), MediaTime.FromSeconds(2));
        using var session = new AgentToolkitTestSession(scene);

        ToolResult<ApplyEditResponse> apply = session.CreateEditTools().ApplyEdit(
            patch: new JsonObject
            {
                ["Elements"] = new JsonArray(new JsonObject
                {
                    [nameof(CoreObject.Id)] = element.Id.Value.ToString(),
                    [nameof(Element.Length)] = Json(length)
                })
            },
            schemaVersion: SchemaVersion.Current);

        Assert.That(apply.IsSuccess, Is.True, apply.Error?.Message);
        Assert.Multiple(() =>
        {
            Assert.That(element.Start.Value, Is.EqualTo(MediaTime.FromSeconds(1)));
            Assert.That(element.Length.Value, Is.EqualTo(MediaTime.FromSeconds(5)));
        });
    }

    [TestCase(12)]
    [TestCase("12")]
    [TestCase("00:00:12")]
    public void The_scene_takes_a_new_Duration_as_seconds_or_as_a_time_span(object duration)
    {
