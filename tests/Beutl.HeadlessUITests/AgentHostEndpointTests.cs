using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Reflection;
using Avalonia.Headless.NUnit;
using Beutl.AgentHost;
using Beutl.AgentToolkit.Common;
using Beutl.AgentToolkit.Live;
using Beutl.AgentToolkit.Sessions;
using Beutl.AgentToolkit.Workspace;
using Beutl.Api.Services;
using Beutl.Configuration;
using Beutl.ProjectSystem;
using Beutl.Services;
using Beutl.ViewModels;
using Microsoft.AspNetCore.Server.Kestrel.Transport.Sockets;
using ModelContextProtocol.Client;
using ModelContextProtocol.Extensions.Skills;
using ModelContextProtocol.Protocol;
using static Beutl.HeadlessUITests.AgentHostTestHelpers;

namespace Beutl.HeadlessUITests;

public sealed class AgentHostEndpointTests
{
    [AvaloniaTest]
    public async Task Live_session_rejects_mutations_while_the_editor_is_disabled()
    {
        try
        {
            (_, _, EditViewModel editor) = await TestShell.OpenNewSceneAsync("agent-live-disabled-editor");
            var binding = new EditViewModelLiveBinding(editor);
            LiveEditingSession session = LiveEditingSession.Create(binding, TestShell.FontManager);
            int invocations = 0;

            Assert.That(session.ProbeIsAlive(), Is.True);

            editor.IsEnabled.Value = false;
            try
            {
                Assert.Multiple(() =>
                {
                    Assert.That(binding.IsAlive, Is.False);
                    Assert.That(session.ProbeIsAlive(), Is.False);
                    Assert.Throws<SessionUnavailableException>(
                        () => session.Invoke(() => invocations++));
                    Assert.That(invocations, Is.Zero);
                });
            }
            finally
            {
                editor.IsEnabled.Value = true;
            }

            session.Invoke(() => invocations++);

            Assert.Multiple(() =>
            {
                Assert.That(binding.IsAlive, Is.True);
                Assert.That(session.ProbeIsAlive(), Is.True);
                Assert.That(invocations, Is.EqualTo(1));
            });
        }
        finally
        {
            await TestReset.ResetShellAsync();
        }
    }

    [AvaloniaTest]
    public async Task Add_scene_rejects_a_disabled_live_editor_without_mutating_the_project()
    {
        try
        {
            (Project project, _, EditViewModel editor) =
                await TestShell.OpenNewSceneAsync("agent-add-scene-disabled-editor");
            string location = Path.GetDirectoryName(project.Uri!.LocalPath)!;
            LiveEditingSession session = LiveEditingSession.Create(new EditViewModelLiveBinding(editor), TestShell.FontManager);
            var gateway = new EditorProjectSessionGateway(TestShell.Project, TestShell.Editor);
            Dictionary<string, string> filesBefore = SnapshotFiles(location);

            editor.IsEnabled.Value = false;
            try
            {
                SessionUnavailableException? rejection = null;
                try
                {
                    await gateway.AddSceneAsync(session, new SceneCreateOptions(
                        320,
                        180,
                        TimeSpan.Zero,
                        TimeSpan.FromSeconds(2),
                        "blocked-scene"));
                    Assert.Fail("Expected a SessionUnavailableException.");
                }
                catch (SessionUnavailableException ex)
                {
                    rejection = ex;
                }

                Assert.Multiple(() =>
                {
                    Assert.That(rejection, Is.Not.Null);
                    Assert.That(project.Items.OfType<Scene>().Count(), Is.EqualTo(1));
                    Assert.That(SnapshotFiles(location), Is.EqualTo(filesBefore));
                });
            }
            finally
            {
                editor.IsEnabled.Value = true;
            }

            ProjectSceneResult added = await gateway.AddSceneAsync(session, new SceneCreateOptions(
                320,
                180,
                TimeSpan.Zero,
                TimeSpan.FromSeconds(2),
                "added-scene"));

            Assert.Multiple(() =>
            {
                Assert.That(project.Items.OfType<Scene>().Count(), Is.EqualTo(2));
                Assert.That(project.Items, Does.Contain(added.Scene));
                Assert.That(File.Exists(added.Scene.Uri!.LocalPath), Is.True);
            });
        }
        finally
        {
            await TestReset.ResetShellAsync();
        }
    }

    private static Dictionary<string, string> SnapshotFiles(string root)
    {
        return Directory.GetFiles(root, "*", SearchOption.AllDirectories)
            .OrderBy(path => path, StringComparer.Ordinal)
            .ToDictionary(
                path => Path.GetRelativePath(root, path),
                path => Convert.ToBase64String(File.ReadAllBytes(path)),
                StringComparer.Ordinal);
    }

    [AvaloniaTest]
    public async Task Live_session_reports_unavailable_as_soon_as_editor_disposal_starts()
    {
        try
        {
            (_, _, EditViewModel editor) = await TestShell.OpenNewSceneAsync("agent-live-disposed-editor-state");
            var binding = new EditViewModelLiveBinding(editor);
            LiveEditingSession session = LiveEditingSession.Create(binding, TestShell.FontManager);

            FieldInfo disposed = typeof(EditViewModel).GetField(
                "_disposed",
                BindingFlags.Instance | BindingFlags.NonPublic)!;
            disposed.SetValue(editor, true);

            Assert.Multiple(() =>
            {
                Assert.That(editor.Scene, Is.Not.Null);
                Assert.That(binding.IsAlive, Is.False);
                Assert.That(session.ProbeIsAlive(), Is.False);
                Assert.Throws<SessionUnavailableException>(() => session.Invoke(static () => { }));
            });
        }
        finally
        {
            await TestReset.ResetShellAsync();
        }
    }

    [AvaloniaTest]
    public async Task Live_binding_reports_unavailable_when_its_scene_is_cleared()
    {
        try
        {
            (_, Scene scene, EditViewModel editor) = await TestShell.OpenNewSceneAsync("agent-live-cleared-scene");
            var binding = new EditViewModelLiveBinding(editor);
            FieldInfo sceneField = typeof(EditViewModel).GetField(
                "<Scene>k__BackingField",
                BindingFlags.Instance | BindingFlags.NonPublic)!;

            sceneField.SetValue(editor, null);
            try
            {
                Assert.That(binding.IsAlive, Is.False);
            }
            finally
            {
                sceneField.SetValue(editor, scene);
            }
        }
        finally
        {
            await TestReset.ResetShellAsync();
        }
    }

    [AvaloniaTest]
    public async Task StopAsync_detaches_a_published_host_while_startup_completion_is_pending()
    {
        await TestReset.ResetShellAsync();
        await using var endpoint = new AgentHostEndpoint(
            new ProjectService(TestShell.Configuration.ViewConfig, TestShell.FontManager, TestShell.Notifications, TestShell.Sessions), new EditorService(new ExtensionProvider(TestShell.Configuration.ExtensionConfig), TestShell.MainViewModel.AppServices, TestShell.Sessions),
            AvailablePort(), "test-token");
        await endpoint.StartAsync();
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        typeof(AgentHostEndpoint).GetField("_startupTask",
                System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
            .SetValue(endpoint, completion.Task);
        try
        {
            _ = endpoint.StopAsync();
            Assert.That(endpoint.IsRunning, Is.False);
            Assert.That(endpoint.EndpointUri, Is.Null);
        }
        finally
        {
            completion.TrySetResult();
            await endpoint.StopAsync();
        }
    }

    [AvaloniaTest]
    public async Task Direct_startup_callback_cannot_hold_the_lifecycle_lock_past_stop_timeout()
    {
        await TestReset.ResetShellAsync();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim();
        await using var endpoint = new AgentHostEndpoint(
            new ProjectService(TestShell.Configuration.ViewConfig, TestShell.FontManager, TestShell.Notifications, TestShell.Sessions), new EditorService(new ExtensionProvider(TestShell.Configuration.ExtensionConfig), TestShell.MainViewModel.AppServices, TestShell.Sessions),
            AvailablePort(), "test-token", _ =>
            {
                entered.TrySetResult();
                release.Wait();
                return Task.CompletedTask;
            });
        Task startup = Task.Run(() => endpoint.StartAsync());
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await Task.Run(() => endpoint.StopAsync()).WaitAsync(TimeSpan.FromSeconds(4));
            Assert.That(endpoint.IsRunning, Is.False);
        }
        finally
        {
            release.Set();
            try { await startup.WaitAsync(TimeSpan.FromSeconds(5)); }
            catch (OperationCanceledException) { }
        }
    }

    [AvaloniaTest]
    public async Task Endpoint_binds_default_loopback_port_accepts_only_its_bearer_token_and_stops_cleanly()
    {
        await TestReset.ResetShellAsync();
        static AgentHostEndpoint Create() => new(new ProjectService(TestShell.Configuration.ViewConfig, TestShell.FontManager, TestShell.Notifications, TestShell.Sessions), new EditorService(new ExtensionProvider(TestShell.Configuration.ExtensionConfig), TestShell.MainViewModel.AppServices, TestShell.Sessions));

        AgentHostEndpoint endpoint = Create();
        try
        {
            await endpoint.StartAsync();
            // Another test process on this machine can hold the default port for a moment, and the endpoint then takes the next one.
            var waited = Stopwatch.StartNew();
            while (endpoint.EndpointUri!.Port != AgentHostEndpoint.DefaultPort)
            {
                await endpoint.StopAsync();
                if (waited.Elapsed > TimeSpan.FromSeconds(10))
                    Assert.Inconclusive($"Default port {AgentHostEndpoint.DefaultPort} is already in use.");
                await Task.Delay(100);
                endpoint = Create();
                await endpoint.StartAsync();
            }

            Assert.Multiple(() =>
            {
                Assert.That(endpoint.IsRunning, Is.True);
                Assert.That(endpoint.EndpointUri, Is.Not.Null);
                Assert.That(endpoint.EndpointUri!.Host, Is.EqualTo("127.0.0.1"));
                Assert.That(endpoint.EndpointUri.AbsolutePath, Is.EqualTo("/mcp"));
                Assert.That(endpoint.EndpointUri.Port, Is.EqualTo(AgentHostEndpoint.DefaultPort));
                Assert.That(endpoint.Token, Has.Length.EqualTo(32));
            });

            using var client = new HttpClient();
            using HttpResponseMessage rejected = await client.GetAsync(endpoint.EndpointUri);
            Assert.That((int)rejected.StatusCode, Is.EqualTo(401));

            // A token in the query string does not authenticate.
            using HttpResponseMessage queryRejected = await client.GetAsync(
                new Uri(endpoint.EndpointUri + "?token=" + endpoint.Token));
            Assert.That((int)queryRejected.StatusCode, Is.EqualTo(401));

            using HttpRequestMessage request = new(HttpMethod.Get, endpoint.EndpointUri);
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", endpoint.Token);
            using HttpResponseMessage accepted = await client.SendAsync(request);
            Assert.That((int)accepted.StatusCode, Is.Not.EqualTo(401));
        }
        finally
        {
            await endpoint.StopAsync();
        }

        Assert.Multiple(() =>
        {
            Assert.That(endpoint.IsRunning, Is.False);
            Assert.That(endpoint.EndpointUri, Is.Null);
        });
    }

    [AvaloniaTest]
    public async Task Independent_configurations_share_the_persisted_profile_token()
    {
        await TestReset.ResetShellAsync();
        string directory = Directory.CreateTempSubdirectory("endpoint-token-").FullName;
        var firstConfig = new AiAgentConfig();
        var secondConfig = new AiAgentConfig { LiveMcpToken = { Value = "old-snapshot-token" } };
        try
        {
            await using var first = new AgentHostEndpoint(new ProjectService(TestShell.Configuration.ViewConfig, TestShell.FontManager, TestShell.Notifications, TestShell.Sessions), new EditorService(new ExtensionProvider(TestShell.Configuration.ExtensionConfig), TestShell.MainViewModel.AppServices, TestShell.Sessions), firstConfig, directory);
            await using var second = new AgentHostEndpoint(new ProjectService(TestShell.Configuration.ViewConfig, TestShell.FontManager, TestShell.Notifications, TestShell.Sessions), new EditorService(new ExtensionProvider(TestShell.Configuration.ExtensionConfig), TestShell.MainViewModel.AppServices, TestShell.Sessions), secondConfig, directory);
            string firstInstanceId = first.InstanceId;
            await first.StartAsync();
            await second.StartAsync();
            Assert.Multiple(() =>
            {
                Assert.That(first.InstanceId, Is.EqualTo(firstInstanceId));
                Assert.That(first.Token, Does.Match("^[0-9A-F]{32}$"));
                Assert.That(firstConfig.LiveMcpToken.Value, Is.Empty);
                Assert.That(secondConfig.LiveMcpToken.Value, Is.Empty);
                Assert.That(second.Token, Is.EqualTo(first.Token));
                Assert.That(LiveMcpTokenStore.GetOrCreate(directory), Is.EqualTo(first.Token));
            });
            using var http = new HttpClient();
            using (HttpResponseMessage rejected = await http.GetAsync(new Uri(first.EndpointUri!, "/agent-host")))
                Assert.That(rejected.StatusCode, Is.EqualTo(HttpStatusCode.Unauthorized));
            http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", first.Token);
            foreach (AgentHostEndpoint endpoint in new[] { first, second })
            {
                AgentHostInstanceInfo? info = await http.GetFromJsonAsync<AgentHostInstanceInfo>(new Uri(endpoint.EndpointUri!, "/agent-host"));
                Assert.That(info?.InstanceId, Is.EqualTo(endpoint.InstanceId));
            }
        }
        finally { Directory.Delete(directory, true); }
    }

    [AvaloniaTest]
    [TestCase("live-mcp-token.json")]
    [TestCase("settings.json")]
    public async Task Invalid_credentials_fail_background_start_without_blocking_editor_construction(string fileName)
    {
        await TestReset.ResetShellAsync();
        string directory = Directory.CreateTempSubdirectory("endpoint-invalid-token-").FullName;
        string invalidPath = Path.Combine(directory, fileName);
        File.WriteAllText(invalidPath, "{");
        var config = new AiAgentConfig { LiveMcpToken = { Value = "pending-migration-token" } };
        try
        {
            await using var endpoint = new AgentHostEndpoint(new ProjectService(TestShell.Configuration.ViewConfig, TestShell.FontManager, TestShell.Notifications, TestShell.Sessions), new EditorService(new ExtensionProvider(TestShell.Configuration.ExtensionConfig), TestShell.MainViewModel.AppServices, TestShell.Sessions), config, directory);
            Assert.That(File.Exists(Path.Combine(directory, "live-mcp-token.lock")), Is.False,
                "Editor construction must not acquire the token store or wait for its lock.");
            endpoint.StartInBackground();
            await Assert.ThrowsAsync<InvalidDataException>(async () => await endpoint.StartAsync());
            Assert.Multiple(() =>
            {
                Assert.That(endpoint.IsRunning, Is.False);
                Assert.That(endpoint.EndpointUri, Is.Null);
                Assert.That(endpoint.Token, Is.Empty);
                Assert.That(config.LiveMcpToken.Value, Is.EqualTo("pending-migration-token"));
                Assert.That(File.ReadAllText(invalidPath), Is.EqualTo("{"));
            });
            if (fileName == "settings.json")
                Assert.That(File.Exists(Path.Combine(directory, LiveMcpTokenStore.FileName)), Is.False);
        }
        finally { Directory.Delete(directory, true); }
    }

    [AvaloniaTest]
    public async Task Endpoint_increments_port_when_preferred_port_is_in_use()
    {
        await TestReset.ResetShellAsync();
        using TcpListener occupiedPort = ReserveLoopbackPortWithAvailableSuccessor();
        int preferredPort = ((IPEndPoint)occupiedPort.LocalEndpoint).Port;
        var endpoint = new AgentHostEndpoint(
            new ProjectService(TestShell.Configuration.ViewConfig, TestShell.FontManager, TestShell.Notifications, TestShell.Sessions),
            new EditorService(new ExtensionProvider(TestShell.Configuration.ExtensionConfig), TestShell.MainViewModel.AppServices, TestShell.Sessions),
            preferredPort,
            "test-token");

        try
        {
            await endpoint.StartAsync();
