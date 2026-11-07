using System.IO.Pipelines;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using Avalonia.Headless.NUnit;
using Avalonia.Threading;
using Beutl.AgentHost;
using Beutl.AgentToolkit;
using Beutl.AgentToolkit.Common;
using Beutl.AgentToolkit.Extensions;
using Beutl.AgentToolkit.Live;
using Beutl.Api.Services;
using Beutl.Extensibility;
using Beutl.Media;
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

[TestFixture, NonParallelizable]
public sealed class ExtensionMcpToolTests
{
    private const string Token = "extension-tool-token";

    [AvaloniaTest]
    public async Task Extension_tool_is_listed_and_runs_on_the_ui_thread_with_the_selected_editor()
    {
        await TestReset.ResetShellAsync();
        string directory = CreateDirectory("beutl-extension-mcp-tests-");
        // The shared provider carries the scene editor extension that opening a tab needs.
        ExtensionProvider provider = TestShell.Extensions;
        var editor = new EditorService(provider, TestShell.MainViewModel.AppServices, TestShell.Sessions);
        Scene scene = OpenScene(editor, directory, "extension-scene");
        bool? ranOnUIThread = null;
        object? editedObject = null;
        provider.AddExtensions(-45001, [Packaged("Test.Echo", new ToolExtension(
            [
                new McpToolDefinition("echo", "Echoes a message.", Schema(
                    """{"type":"object","properties":{"message":{"type":"string"}},"required":["message"]}"""))
                {
                    Title = "Echo",
                    ReadOnlyHint = true
                }
            ],
            call =>
            {
                ranOnUIThread = Dispatcher.UIThread.CheckAccess();
                editedObject = call.EditorContext?.Object;
                var value = new JsonObject
                {
                    ["tool"] = call.Name,
                    ["echo"] = call.Arguments.GetProperty("message").GetString()
                };
                return new(McpToolResult.Json(JsonSerializer.SerializeToElement(value)));
            }))]);
        await using AgentHostEndpoint host = CreateHost(editor, directory, Token);
        try
        {
            await host.StartAsync();
            await using McpClient client = await ConnectAsync(host);

            IList<McpClientTool> listed = await client.ListToolsAsync();
            McpClientTool tool = listed.Single(tool => tool.Name == "Test.Echo.echo");
            CallToolResult result = await client.CallToolAsync(
                "Test.Echo.echo", new Dictionary<string, object?> { ["message"] = "hello" });
            CallToolResult routed = await client.CallToolAsync(
                "Test.Echo.echo", new Dictionary<string, object?> { ["message"] = "routed", ["instanceId"] = host.InstanceId });
            CallToolResult rejected = await client.CallToolAsync(
                "Test.Echo.echo", new Dictionary<string, object?> { ["message"] = "hello", ["unknown"] = 1 });

            Assert.Multiple(() =>
            {
                Assert.That(tool.Description, Is.EqualTo("Echoes a message."));
                Assert.That(tool.ProtocolTool.Title, Is.EqualTo("Echo"));
                Assert.That(tool.ProtocolTool.Annotations?.ReadOnlyHint, Is.True);
                Assert.That(tool.ProtocolTool.Annotations?.DestructiveHint, Is.Null);
                Assert.That(tool.JsonSchema.GetProperty("properties").TryGetProperty("instanceId", out _), Is.True);
                Assert.That(result.IsError, Is.False);
                Assert.That(result.StructuredContent?.GetProperty("echo").GetString(), Is.EqualTo("hello"));
                // The extension is called by the name it declared; the agent calls it with the prefix of its package.
                Assert.That(result.StructuredContent?.GetProperty("tool").GetString(), Is.EqualTo("echo"));
                Assert.That(listed.Select(item => item.Name), Does.Not.Contain("echo"));
                Assert.That(Text(result), Does.Contain("\"echo\":\"hello\""));
                Assert.That(routed.StructuredContent?.GetProperty("echo").GetString(), Is.EqualTo("routed"));
                Assert.That(ErrorCodeOf(rejected), Is.EqualTo(ErrorCode.ValidationRejected));
                Assert.That(ranOnUIThread, Is.True);
                Assert.That(editedObject, Is.SameAs(scene));
            });
        }
        finally
        {
            await host.StopAsync();
            await provider.RemoveExtensions(-45001).DrainAsync();
            await editor.CloseTabItem(editor.SelectedTabItem.Value!, saveChanges: false);
            Directory.Delete(directory, true);
        }
    }

    // An Agent tab thread's call gets the editor of the thread's own tab, though its project is kept in the background, and
    // another client's call the tab the user selected (#5489).
    [AvaloniaTest]
    public async Task Extension_tool_called_by_an_agent_thread_gets_the_threads_own_editor()
    {
        await TestReset.ResetShellAsync();
        string directory = CreateDirectory("beutl-extension-mcp-tests-");
        ExtensionProvider provider = TestShell.Extensions;
        Project own = (await TestShell.Project.CreateProject(640, 360, new Rational(30), 44100, "Own", directory))!;
        Scene ownScene = own.Items.OfType<Scene>().Single();
        TestShell.Editor.ActivateTabItem(ownScene);
        HeadlessTestHelpers.Settle();
        var ownEditor = (Beutl.ViewModels.EditViewModel)TestShell.Editor.SelectedTabItem.Value!.Context.Value;
        Project shown = (await TestShell.Project.CreateProject(640, 360, new Rational(30), 44100, "Shown", directory))!;
        Scene shownScene = shown.Items.OfType<Scene>().Single();
        TestShell.Editor.ActivateTabItem(shownScene);
        HeadlessTestHelpers.Settle();
        var objects = new List<object?>();
        provider.AddExtensions(-45003, [Packaged("Test.Where", new ToolExtension(
            [new McpToolDefinition("where", "Names the edited object.", Schema("{\"type\":\"object\",\"properties\":{}}"))],
            call =>
            {
                objects.Add(call.EditorContext?.Object);
                return new(McpToolResult.Json(JsonSerializer.SerializeToElement(new JsonObject())));
            }))]);
        await using var host = new AgentHostEndpoint(
            TestShell.Project, TestShell.Editor, new Beutl.Configuration.AiAgentConfig());
        try
        {
            await host.StartAsync();
            Guid thread = Guid.NewGuid();
            Assert.That(host.TurnHistory.TryBegin(
                thread, Guid.NewGuid(), ownEditor.HistoryManager, own.Uri!.LocalPath, ownEditor), Is.Not.Null);
            await using McpClient threadClient = await ConnectAsync(host, thread);
            await using McpClient otherClient = await ConnectAsync(host);

            await threadClient.CallToolAsync("Test.Where.where");
            await otherClient.CallToolAsync("Test.Where.where");

            Assert.That(objects, Is.EqualTo(new object?[] { ownScene, shownScene }));
        }
        finally
        {
            await host.StopAsync();
            await provider.RemoveExtensions(-45003).DrainAsync();
            await TestReset.ResetShellAsync();
            Directory.Delete(directory, true);
        }
    }

    [AvaloniaTest]
    public async Task Extension_tools_follow_package_registration_without_restarting_the_endpoint()
    {
        await TestReset.ResetShellAsync();
        string directory = CreateDirectory("beutl-extension-mcp-tests-");
        var provider = new ExtensionProvider(TestShell.Configuration.ExtensionConfig);
        await using AgentHostEndpoint host = CreateHost(new EditorService(provider, TestShell.MainViewModel.AppServices, TestShell.Sessions), directory, Token);
        try
        {
            await host.StartAsync();
            await using McpClient client = await ConnectAsync(host);
            Assert.That((await client.ListToolsAsync()).Select(tool => tool.Name), Does.Not.Contain("Test.Dynamic.dynamic"));
            // The installed server learns about tool changes from the registry's tools version.
            var registry = new AgentHostInstanceRegistry(directory);
            Assert.That(registry.Read().Single().ToolsVersion, Is.EqualTo(0));

            provider.AddExtensions(-45002, [Packaged("Test.Dynamic", new ToolExtension(
                [new McpToolDefinition("dynamic", "Appears at runtime.")],
                _ => new(McpToolResult.Text("dynamic"))))]);
            IList<McpClientTool> added = await client.ListToolsAsync();
            CallToolResult result = await client.CallToolAsync("Test.Dynamic.dynamic");
            Assert.Multiple(() =>
            {
                Assert.That(added.Select(tool => tool.Name), Does.Contain("Test.Dynamic.dynamic"));
                Assert.That(Text(result), Is.EqualTo("dynamic"));
                Assert.That(registry.Read().Single().ToolsVersion, Is.EqualTo(1));
            });

            await provider.RemoveExtensions(-45002).DrainAsync();
            IList<McpClientTool> removed = await client.ListToolsAsync();
            CallToolResult stale = await client.CallToolAsync("Test.Dynamic.dynamic");
            Assert.Multiple(() =>
            {
                Assert.That(removed.Select(tool => tool.Name), Does.Not.Contain("Test.Dynamic.dynamic"));
                Assert.That(stale.IsError, Is.True);
                Assert.That(ErrorCodeOf(stale), Is.EqualTo(ErrorCode.ExtensionToolUnavailable));
                Assert.That(registry.Read().Single().ToolsVersion, Is.EqualTo(2));
            });
        }
        finally
        {
            await host.StopAsync();
            Directory.Delete(directory, true);
        }
    }

    [AvaloniaTest]
    public async Task Package_removal_waits_for_a_running_extension_tool_call()
    {
        await TestReset.ResetShellAsync();
        string directory = CreateDirectory("beutl-extension-mcp-tests-");
        var provider = new ExtensionProvider(TestShell.Configuration.ExtensionConfig);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        provider.AddExtensions(-45003, [Packaged("Test.Slow", new ToolExtension(
            [new McpToolDefinition("slow", "Waits until released.")],
            async _ =>
            {
                entered.TrySetResult();
                await release.Task;
                return McpToolResult.Text("finished");
            }))]);
        await using AgentHostEndpoint host = CreateHost(new EditorService(provider, TestShell.MainViewModel.AppServices, TestShell.Sessions), directory, Token);
        try
        {
            await host.StartAsync();
            await using McpClient client = await ConnectAsync(host);
            Task<CallToolResult> call = client.CallToolAsync("Test.Slow.slow").AsTask();
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));

            Task drain = provider.RemoveExtensions(-45003).DrainAsync().AsTask();
            await Task.Delay(100);
            Assert.That(drain.IsCompleted, Is.False);

            release.TrySetResult();
            Assert.That(Text(await call.WaitAsync(TimeSpan.FromSeconds(10))), Is.EqualTo("finished"));
            await drain.WaitAsync(TimeSpan.FromSeconds(10));
        }
        finally
        {
            release.TrySetResult();
            await host.StopAsync();
            Directory.Delete(directory, true);
        }
    }

    [AvaloniaTest]
    public async Task Built_in_tools_keep_closed_argument_schemas()
    {
        await TestReset.ResetShellAsync();
        string directory = CreateDirectory("beutl-extension-mcp-tests-");
        await using AgentHostEndpoint host = CreateHost(new EditorService(new ExtensionProvider(TestShell.Configuration.ExtensionConfig), TestShell.MainViewModel.AppServices, TestShell.Sessions), directory, Token);
        try
        {
            await host.StartAsync();
            await using McpClient client = await ConnectAsync(host);
            IList<McpClientTool> tools = await client.ListToolsAsync();

            Assert.Multiple(() =>
            {
                Assert.That(tools, Is.Not.Empty);
                foreach (McpClientTool tool in tools)
                {
                    foreach (string keyword in new[] { "patternProperties", "allOf", "anyOf", "oneOf", "if", "then", "else", "dependentSchemas", "$ref", "$dynamicRef" })
                        Assert.That(tool.JsonSchema.TryGetProperty(keyword, out _), Is.False, $"{tool.Name}: {keyword}");
                    if (tool.JsonSchema.TryGetProperty("additionalProperties", out JsonElement additional))
                        Assert.That(additional.ValueKind, Is.EqualTo(JsonValueKind.False), tool.Name);
                }
            });
        }
        finally
        {
            await host.StopAsync();
            Directory.Delete(directory, true);
        }
    }

    [AvaloniaTest]
    public async Task An_extension_whose_tool_list_throws_does_not_hide_other_tools()
    {
        await TestReset.ResetShellAsync();
        string directory = CreateDirectory("beutl-extension-mcp-tests-");
        var provider = new ExtensionProvider(TestShell.Configuration.ExtensionConfig);
        provider.AddExtensions(-45008, [new ToolExtension(new ThrowingToolList(), _ => new(McpToolResult.Text("never")))]);
        provider.AddExtensions(-45009, [Packaged("Test.Healthy", new ToolExtension(
            [new McpToolDefinition("healthy", "Still listed.")],
            _ => new(McpToolResult.Text("healthy"))))]);
        await using AgentHostEndpoint host = CreateHost(new EditorService(provider, TestShell.MainViewModel.AppServices, TestShell.Sessions), directory, Token);
        try
        {
            await host.StartAsync();
            await using McpClient client = await ConnectAsync(host);

            Assert.That((await client.ListToolsAsync()).Select(tool => tool.Name), Does.Contain("Test.Healthy.healthy"));
        }
        finally
        {
            await host.StopAsync();
            Directory.Delete(directory, true);
        }
    }

    // A tool is listed under the prefix of its package, so a built-in tool, and a tool of another package, keep their names.
    // Only tools of one package can still share a name, and the one registered first keeps it.
    [AvaloniaTest]
    public async Task Tools_of_other_packages_and_built_in_tools_do_not_collide_and_reserved_ones_are_skipped()
    {
        await TestReset.ResetShellAsync();
        string directory = CreateDirectory("beutl-extension-mcp-tests-");
        var provider = new ExtensionProvider(TestShell.Configuration.ExtensionConfig);
        provider.AddExtensions(-45004, [Packaged("Test.Shared", new ToolExtension(
            [
