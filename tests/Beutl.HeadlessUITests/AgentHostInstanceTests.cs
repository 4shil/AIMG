using System.Diagnostics;
using System.IO.Pipes;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.Json.Nodes;
using Avalonia.Headless.NUnit;
using Beutl.AgentHost;
using Beutl.AgentToolkit;
using Beutl.AgentToolkit.Installation;
using Beutl.AgentToolkit.Live;
using Beutl.ProjectSystem;
using Beutl.Services;
using Beutl.Testing.Headless;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using static Beutl.HeadlessUITests.AgentHostTestHelpers;

namespace Beutl.HeadlessUITests;

[TestFixture]
public sealed class AgentHostInstanceTests
{
    [AvaloniaTest]
    public async Task A_single_connection_controls_separate_processes_and_detects_a_crashed_target()
    {
        await TestReset.ResetShellAsync();
        string directory = CreateDirectory("beutl-instance-tests-");
        try
        {
            int preferredPort = AvailablePort();
            await using Worker first = await Worker.StartAsync(directory, "process-first", preferredPort);
            await using Worker second = await Worker.StartAsync(directory, "process-second", preferredPort);
            Assert.That(first.Process.Id, Is.Not.EqualTo(second.Process.Id));
            await using McpClient client = await ConnectAsync(first.EndpointUri, AgentHostInstanceTestWorker.Token);
            JsonArray instances = Payload(await client.CallToolAsync("list_instances"))["value"]!["instances"]!.AsArray();
            Assert.Multiple(() =>
            {
                Assert.That(instances.Select(info => info!["processId"]!.GetValue<int>()),
                    Is.EquivalentTo(new[] { first.Process.Id, second.Process.Id }));
                Assert.That(instances.Select(info => info!["projectName"]!.GetValue<string>()),
                    Is.EquivalentTo(new[] { "process-first", "process-second" }));
            });
            var firstTarget = new Dictionary<string, object?> { ["instanceId"] = first.InstanceId, ["sceneId"] = first.SceneId };
            var secondTarget = new Dictionary<string, object?> { ["instanceId"] = second.InstanceId, ["sceneId"] = second.SceneId };
            var edit = new Dictionary<string, object?>(secondTarget)
            {
                ["schemaVersion"] = "1",
                ["patch"] = new JsonObject { ["Id"] = second.SceneId, ["Name"] = "remote-process-edited" }
            };
            Success(await client.CallToolAsync("apply_edit", edit));
            JsonObject firstDocument = Payload(await client.CallToolAsync("read_document", firstTarget));
            JsonObject secondDocument = Payload(await client.CallToolAsync("read_document", secondTarget));
            Assert.Multiple(() =>
            {
                Assert.That(firstDocument["value"]!["document"]!["Name"]!.GetValue<string>(), Is.Not.EqualTo("remote-process-edited"));
                Assert.That(secondDocument["value"]!["document"]!["Name"]!.GetValue<string>(), Is.EqualTo("remote-process-edited"));
            });
            second.Process.Kill(entireProcessTree: true);
            await second.Process.WaitForExitAsync();
            AssertError(await client.CallToolAsync("apply_edit", edit), "instance_unavailable");
            JsonArray survivors = Payload(await client.CallToolAsync("list_instances"))["value"]!["instances"]!.AsArray();
            Assert.That(survivors.Select(info => info!["instanceId"]!.GetValue<string>()), Is.EqualTo(new[] { first.InstanceId }));
        }
        finally { Directory.Delete(directory, true); }
    }

    [AvaloniaTest]
    [TestCase(false)]
    [TestCase(true)]
    public async Task Agent_server_routes_explicit_instances_and_keeps_headless_calls_local(bool crash)
    {
        await TestReset.ResetShellAsync();
        string directory = CreateDirectory("beutl-instance-tests-");
        try
        {
            int preferredPort = AvailablePort();
            await using Worker first = await Worker.StartAsync(directory, "first", preferredPort);
            await using Worker second = await Worker.StartAsync(directory, "second", preferredPort);
            await using AgentServerHarness server = await AgentServerHarness.StartAsync(directory);
            McpClient client = server.Client;

            var tools = await client.ListToolsAsync();
            McpClientTool applyEdit = tools.Single(tool => tool.Name == "apply_edit");
            McpClientTool listScenes = tools.Single(tool => tool.Name == "list_scenes");
            string?[] applyRequired = applyEdit.JsonSchema.TryGetProperty("required", out JsonElement required)
                ? required.EnumerateArray().Select(item => item.GetString()).ToArray()
                : [];
            Assert.Multiple(() =>
            {
                Assert.That(tools.Count(tool => tool.Name == "list_instances"), Is.EqualTo(1));
                Assert.That(applyEdit.JsonSchema.GetProperty("properties").TryGetProperty("instanceId", out _), Is.True);
                Assert.That(applyRequired, Does.Not.Contain("session"));
                // Editor-only tools are described from a running editor and always need an instance.
                Assert.That(listScenes.JsonSchema.GetProperty("required").EnumerateArray().Select(item => item.GetString()),
                    Does.Contain("instanceId"));
            });

            JsonObject discovery = Payload(await client.CallToolAsync("list_instances"));
            Assert.Multiple(() =>
            {
                Assert.That(discovery["value"]!["connectedInstanceId"], Is.Null);
                Assert.That(discovery["value"]!["instances"]!.AsArray().Select(info => info!["instanceId"]!.GetValue<string>()),
                    Is.EquivalentTo(new[] { first.InstanceId, second.InstanceId }));
            });

            // Without instanceId the server works headlessly; with it, inside the named editor.
            JsonObject status = Payload(await client.CallToolAsync("read_operation_status"));
            Assert.That(status["value"]!["hasActiveSession"]!.GetValue<bool>(), Is.False);
            AssertError(await client.CallToolAsync("list_scenes"), "validation_rejected");
            JsonObject scenes = Payload(await client.CallToolAsync("list_scenes",
                new Dictionary<string, object?> { ["instanceId"] = first.InstanceId }));
            Assert.That(scenes["value"]!["scenes"]!.AsArray().Single()!["sceneId"]!.GetValue<string>(), Is.EqualTo(first.SceneId));
            var edit = new Dictionary<string, object?>
            {
                ["instanceId"] = second.InstanceId,
                ["sceneId"] = second.SceneId,
                ["schemaVersion"] = "1",
                ["patch"] = new JsonObject { ["Id"] = second.SceneId, ["Name"] = "edited-through-agent-server" }
            };
            Success(await client.CallToolAsync("apply_edit", edit));

            if (crash)
                first.Process.Kill(entireProcessTree: true);
            else
            {
                await first.Process.StandardInput.WriteLineAsync("stop");
                await first.Process.StandardInput.FlushAsync();
            }
            await first.Process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(15));

            // The agent keeps its session: the survivor stays reachable by its instanceId, while the
            // exited instance stays an error rather than reaching another process or the headless editor.
            discovery = Payload(await client.CallToolAsync("list_instances"));
            Assert.That(discovery["value"]!["instances"]!.AsArray().Select(info => info!["instanceId"]!.GetValue<string>()),
                Is.EqualTo(new[] { second.InstanceId }));
            edit["instanceId"] = first.InstanceId;
            AssertError(await client.CallToolAsync("apply_edit", edit), "instance_unavailable");
            AssertError(await client.CallToolAsync("list_scenes",
                new Dictionary<string, object?> { ["instanceId"] = first.InstanceId }), "instance_unavailable");
            JsonObject document = Payload(await client.CallToolAsync("read_document",
                new Dictionary<string, object?> { ["instanceId"] = second.InstanceId, ["sceneId"] = second.SceneId }));
            Assert.That(document["value"]!["document"]!["Name"]!.GetValue<string>(), Is.EqualTo("edited-through-agent-server"));
            Assert.That((await client.ListToolsAsync()).Select(tool => tool.Name), Does.Contain("list_scenes"));
        }
        finally { Directory.Delete(directory, true); }
    }

    [AvaloniaTest]
    public async Task Agent_server_announces_live_tools_as_editors_start_and_exit()
    {
        await TestReset.ResetShellAsync();
        string directory = CreateDirectory("beutl-instance-tests-");
        try
        {
            await using AgentServerHarness server = await AgentServerHarness.StartAsync(directory, TimeSpan.FromSeconds(0.1));
            using var changes = new SemaphoreSlim(0);
            await using IAsyncDisposable subscription = server.Client.RegisterNotificationHandler(
                NotificationMethods.ToolListChangedNotification, (_, _) =>
                {
                    changes.Release();
                    return default;
                });
            Assert.That((await server.Client.ListToolsAsync()).Select(tool => tool.Name), Does.Not.Contain("list_scenes"));
            AssertError(await server.Client.CallToolAsync("list_scenes"), "validation_rejected");
            // Headless work needs no editor at all.
            Success(await server.Client.CallToolAsync("read_operation_status"));

            Worker worker = await Worker.StartAsync(directory, "appearing", AvailablePort());
            try
            {
                Assert.That(await changes.WaitAsync(TimeSpan.FromSeconds(10)), Is.True, "A starting editor must announce its tools.");
                // A list leaves out an editor that is too busy to answer, as a starting one can be. The next list asks it again.
                var listing = Stopwatch.StartNew();
                while ((await server.Client.ListToolsAsync()).All(tool => tool.Name != "list_scenes"))
                    Assert.That(listing.Elapsed, Is.LessThan(TimeSpan.FromSeconds(30)), "The tools of the editor are not listed.");
                JsonObject scenes = Payload(await server.Client.CallToolAsync("list_scenes",
                    new Dictionary<string, object?> { ["instanceId"] = worker.InstanceId }));
                Assert.That(scenes["value"]!["scenes"]!.AsArray().Single()!["sceneId"]!.GetValue<string>(), Is.EqualTo(worker.SceneId));
            }
            finally { await worker.DisposeAsync(); }

            Assert.That(await changes.WaitAsync(TimeSpan.FromSeconds(10)), Is.True, "An exiting editor must announce the removed tools.");
            Assert.That((await server.Client.ListToolsAsync()).Select(tool => tool.Name), Does.Not.Contain("list_scenes"));
            AssertError(await server.Client.CallToolAsync("list_scenes",
                new Dictionary<string, object?> { ["instanceId"] = worker.InstanceId }), "instance_unavailable");
        }
        finally { Directory.Delete(directory, true); }
    }

    // An agent reads skills from the server it is connected to, and an editor's host serves no optional skill. So
    // get_started recommends the skills of the agent's server, also when the call names an instance and runs there.
    [AvaloniaTest]
    [TestCase(true)]
    [TestCase(false)]
    public async Task Get_started_recommends_the_skills_of_the_agent_server_also_when_an_editor_answers(bool filmCraft)
    {
        await TestReset.ResetShellAsync();
        string directory = CreateDirectory("beutl-instance-tests-");
        await using AgentHostEndpoint host = CreateHost(
            new EditorService(TestShell.Extensions, TestShell.MainViewModel.AppServices, TestShell.Sessions), directory, AgentHostInstanceTestWorker.Token);
        try
        {
            await host.StartAsync();
            IReadOnlySet<string> groups = filmCraft
                ? AgentToolkitOptionalGroups.Parse(AgentToolkitOptionalGroups.FilmCraft)
                : AgentToolkitOptionalGroups.None;
            await using AgentServerHarness server = await AgentServerHarness.StartAsync(directory, optionalSkillGroups: groups);

            JsonArray headless = Success(await server.Client.CallToolAsync("get_started"))["recommendedSkills"]!.AsArray();
            JsonArray live = Success(await server.Client.CallToolAsync("get_started",
                new Dictionary<string, object?> { ["instanceId"] = host.InstanceId }))["recommendedSkills"]!.AsArray();

            Assert.Multiple(() =>
            {
                Assert.That(Names(headless).Contains("beutl-agent-film-craft"), Is.EqualTo(filmCraft));
                Assert.That(Names(live), Is.EqualTo(Names(headless)));
                Assert.That(JsonNode.DeepEquals(live, headless), Is.True, live.ToJsonString());
            });
        }
        finally
        {
            await host.StopAsync();
            Directory.Delete(directory, true);
        }

        static string[] Names(JsonArray skills) => [.. skills.Select(skill => skill!["name"]!.GetValue<string>())];
    }

    [AvaloniaTest]
    public async Task One_connection_discovers_and_edits_two_hosts_without_shared_selection()
    {
        await TestReset.ResetShellAsync();
        string directory = CreateDirectory("beutl-instance-tests-");
        var firstEditor = new EditorService(TestShell.Extensions, TestShell.MainViewModel.AppServices, TestShell.Sessions);
        var secondEditor = new EditorService(TestShell.Extensions, TestShell.MainViewModel.AppServices, TestShell.Sessions);
        Scene firstScene = OpenScene(firstEditor, directory, "first");
        Scene secondScene = OpenScene(secondEditor, directory, "second");
        int preferredPort = AvailablePort();
        await using var first = CreateHost(firstEditor, directory, AgentHostInstanceTestWorker.Token, preferredPort);
        await using var second = CreateHost(secondEditor, directory, AgentHostInstanceTestWorker.Token, preferredPort);
        try
        {
            await first.StartAsync();
            await second.StartAsync();
            await using McpClient client = await ConnectAsync(first);
            await using McpClient otherClient = await ConnectAsync(first);
            var tools = await client.ListToolsAsync();
            Assert.Multiple(() =>
            {
                Assert.That(tools.Select(tool => tool.Name), Does.Contain("list_instances"));
                foreach (var tool in tools.Where(tool => tool.Name != "list_instances"))
                {
                    Assert.That(tool.JsonSchema.GetProperty("properties").TryGetProperty("instanceId", out _), Is.True, tool.Name);
                    if (tool.JsonSchema.TryGetProperty("required", out JsonElement required))
                        Assert.That(required.EnumerateArray().Select(item => item.GetString()), Does.Not.Contain("instanceId"), tool.Name);
                }
            });

            JsonObject discovery = Payload(await client.CallToolAsync("list_instances"));
            JsonArray instances = discovery["value"]!["instances"]!.AsArray();
            Assert.Multiple(() =>
            {
                Assert.That(discovery["value"]!["connectedInstanceId"]!.GetValue<string>(), Is.EqualTo(first.InstanceId));
                Assert.That(instances.Select(info => info!["instanceId"]!.GetValue<string>()),
                    Is.EquivalentTo(new[] { first.InstanceId, second.InstanceId }));
                Assert.That(instances.Single(info => info!["instanceId"]!.GetValue<string>() == second.InstanceId)!["sceneName"]!.GetValue<string>(), Is.EqualTo("second"));
            });

            Success(await client.CallToolAsync("list_scenes", Target(first)));
            Success(await client.CallToolAsync("list_scenes", Target(second)));
            await Task.WhenAll(
                RenameAsync(client, second, secondScene, "second-edited"),
                RenameAsync(otherClient, first, firstScene, "first-edited"));
            Assert.Multiple(() =>
            {
                Assert.That(firstScene.Name.Value, Is.EqualTo("first-edited"));
                Assert.That(secondScene.Name.Value, Is.EqualTo("second-edited"));
            });

            Success(await client.CallToolAsync("undo", Target(second, secondScene)));
            Assert.Multiple(() =>
            {
                Assert.That(firstScene.Name.Value, Is.EqualTo("first-edited"));
                Assert.That(secondScene.Name.Value, Is.EqualTo("second"));
            });
            Success(await client.CallToolAsync("redo", Target(second, secondScene)));
            JsonObject remote = Payload(await client.CallToolAsync("read_document_summary", Target(second, secondScene)));
            JsonObject local = Payload(await client.CallToolAsync("read_document_summary", Target(first, firstScene)));
            Assert.Multiple(() =>
            {
                Assert.That(remote["value"]!["rootId"]!.GetValue<string>(), Is.EqualTo(secondScene.Id.Value.ToString()));
                Assert.That(local["value"]!["rootId"]!.GetValue<string>(), Is.EqualTo(firstScene.Id.Value.ToString()));
            });
        }
        finally
        {
            await second.StopAsync();
            await first.StopAsync();
            await firstEditor.CloseTabItem(firstEditor.SelectedTabItem.Value!, saveChanges: false);
            await secondEditor.CloseTabItem(secondEditor.SelectedTabItem.Value!, saveChanges: false);
            Directory.Delete(directory, true);
        }

    }

    [AvaloniaTest]
    public async Task Stopped_instance_and_reused_port_never_redirect_an_edit_to_a_replacement()
    {
        await TestReset.ResetShellAsync();
        string directory = CreateDirectory("beutl-instance-tests-");
        var editor = new EditorService(TestShell.Extensions, TestShell.MainViewModel.AppServices, TestShell.Sessions);
        Scene scene = OpenScene(editor, directory, "replacement");
        await using var first = CreateHost(new EditorService(TestShell.Extensions, TestShell.MainViewModel.AppServices, TestShell.Sessions), directory, AgentHostInstanceTestWorker.Token);
        await using var second = CreateHost(new EditorService(TestShell.Extensions, TestShell.MainViewModel.AppServices, TestShell.Sessions), directory, AgentHostInstanceTestWorker.Token);
        try
        {
            await first.StartAsync();
            await second.StartAsync();
            await using McpClient client = await ConnectAsync(first);
            string registrationPath = Path.Combine(directory, second.InstanceId + ".json");
            string staleRegistration = File.ReadAllText(registrationPath);
            int port = second.EndpointUri!.Port;
            await second.StopAsync();
            Assert.That(File.Exists(registrationPath), Is.False);
            AssertError(await client.CallToolAsync("list_scenes", Target(second)), "instance_unavailable");

            await using var replacement = CreateHost(editor, directory, AgentHostInstanceTestWorker.Token, port);
            await replacement.StartAsync();
            Assert.That(replacement.EndpointUri!.Port, Is.EqualTo(port));
            File.WriteAllText(registrationPath, staleRegistration); // Simulate a crashed host's leftover entry.
            Success(await client.CallToolAsync("list_scenes", Target(replacement)));
            var arguments = Target(second, scene);
            arguments["patch"] = new JsonObject { ["Id"] = scene.Id.Value.ToString(), ["Name"] = "wrong-instance" };
            arguments["schemaVersion"] = "1";
            AssertError(await client.CallToolAsync("apply_edit", arguments), "instance_unavailable");
            Assert.That(scene.Name.Value, Is.EqualTo("replacement"));
            Assert.That(File.Exists(registrationPath), Is.False);
            JsonArray instances = Payload(await client.CallToolAsync("list_instances"))["value"]!["instances"]!.AsArray();
            Assert.That(instances.Select(info => info!["instanceId"]!.GetValue<string>()),
                Is.EquivalentTo(new[] { first.InstanceId, replacement.InstanceId }));
            await replacement.StopAsync();
        }
