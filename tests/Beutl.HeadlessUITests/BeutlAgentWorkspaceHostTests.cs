using System.ComponentModel;
using System.Text.Json.Nodes;
using Avalonia.Headless.NUnit;
using Beutl.AgentHost;
using Beutl.Agents;
using Beutl.AgentToolkit.Installation;
using Beutl.AgentToolkit.Live;
using Beutl.AgentToolkit.Sessions;
using Beutl.Configuration;
using Beutl.Editor.Components.AgentTab;
using Beutl.Editor.Services;
using Beutl.Language;
using Beutl.ProjectSystem;
using Beutl.Testing.Headless;
using Beutl.ViewModels;
using Beutl.ViewModels.SettingsPages;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol.Client;

namespace Beutl.HeadlessUITests;

[TestFixture]
[NonParallelizable]
public sealed class BeutlAgentWorkspaceHostTests
{
    [AvaloniaTest]
    public async Task RuntimeSettingsChangedCarriesTheTabsSettingsAndTheSettingsPagesRecheck()
    {
        string home = BeutlHomeIsolation.CurrentHome!;
        var config = new AiAgentConfig();
        await using var endpoint = new AgentHostEndpoint(TestShell.Project, TestShell.Editor,
            AgentHostTestHelpers.AvailablePort(), "runtime-settings-token",
            registryDirectory: Path.Combine(home, "runtime-settings-endpoint"));
        await using var runtime = new AgentRuntimeManager(new AgentTabTestBridge(), new AgentThreadStore(home));
        var workspace = new BeutlAgentWorkspaceHost(runtime, endpoint, config, home);
        var changes = new List<string?>();
        EventHandler<PropertyChangedEventArgs> record = (_, args) => changes.Add(args.PropertyName);
        workspace.RuntimeSettingsChanged += record;
        using var settings = new AiAgentSettingsPageViewModel(config, workspace.RefreshProviders);

        config.EnableNotifications.Value = false;
        config.SuggestNextMessage.Value = true;
        config.FollowLiveMcpEdits.Value = true;
        settings.RuntimeSettings.RecheckProviders.Execute();
        await settings.RuntimeSettings.PendingProbe;
        workspace.RuntimeSettingsChanged -= record;
        config.EnableNotificationSound.Value = false;

        Assert.That(changes, Is.EqualTo(new string?[] { nameof(AiAgentConfig.EnableNotifications), nameof(AiAgentConfig.SuggestNextMessage), null }));
    }

    [AvaloniaTest]
    public async Task ATabOfAProjectTakesTheThreadsOfItsSceneEditedAlone()
    {
        await TestReset.ResetShellAsync();
        string home = TestShell.NewWorkspace($"agent-lone-scene-{Guid.NewGuid():N}");
        var config = new AiAgentConfig { StdioCommand = { Value = "test-mcp" } };
        try
        {
            EditViewModel editor = await TestShell.OpenNewSceneEditorAsync("agent-lone-scene");
            string scene = editor.Scene.Uri!.LocalPath;
            string project = TestShell.Project.CurrentProject.Value!.Uri!.LocalPath;
            await using var endpoint = new AgentHostEndpoint(TestShell.Project, TestShell.Editor,
                AgentHostTestHelpers.AvailablePort(), "lone-scene-token",
                registryDirectory: Path.Combine(home, "lone-scene-endpoint"));
            await using var runtime = new AgentRuntimeManager(new AgentTabTestBridge(), new AgentThreadStore(home));
            var workspace = new BeutlAgentWorkspaceHost(runtime, endpoint, config, home);
            // What a tab of the scene opened with no project keeps it under.
            var thread = await runtime.CreateThreadAsync(scene, workspace.GetProviders()[1], "Alone", AgentPermissionMode.Auto);
            Assert.That(await runtime.ListThreadsAsync(project), Is.Empty);

            using var tab = workspace.CreateWorkspace(editor)!;

            Assert.That((await runtime.ListThreadsAsync(project)).Select(item => item.Id), Is.EqualTo(new[] { thread.Id }));
        }
        finally
        {
            await TestReset.ResetShellAsync();
        }
    }

    [AvaloniaTest]
    public async Task OpenTabsRefreshProvidersAndApplyDefaultsToNewThreads()
    {
        var (project, _, editor) = await TestShell.OpenNewSceneAsync("Agent Settings", 720, 480, 24,
            duration: MediaTime.FromSeconds(6));
        string home = BeutlHomeIsolation.CurrentHome!;
        string missingCommand = Path.Combine(home, "missing-agent-executable");
        var config = new AiAgentConfig
        {
            ClaudeCodeExecutablePath = { Value = missingCommand },
            CodexExecutablePath = { Value = missingCommand },
            DefaultRuntimeProviderId = { Value = "codex" },
            StdioCommand = { Value = "test-mcp" }
        };
        await using var endpoint = new AgentHostEndpoint(TestShell.Project, TestShell.Editor,
            AgentHostTestHelpers.AvailablePort(), "stage3-test-token",
            registryDirectory: Path.Combine(home, "stage3-endpoint"));
        var bridge = new AgentTabTestBridge();
        await using var runtime = new AgentRuntimeManager(bridge, new AgentThreadStore(home));
        var workspace = new BeutlAgentWorkspaceHost(runtime, endpoint, config, home);
        using var settings = new AiAgentSettingsPageViewModel(config);
        using var left = workspace.CreateWorkspace(editor)!;
        using var right = workspace.CreateWorkspace(editor)!;
        await Task.WhenAll(left.InitializeAsync(), right.InitializeAsync());
        Assert.That(left.SelectedProvider?.IsAvailable == true, Is.False);

        settings.RuntimeSettings.CodexExecutablePath.Value = Environment.ProcessPath!;
        await HeadlessTestHelpers.WaitUntilAsync(
            () => left.SelectedProvider?.IsAvailable == true && right.SelectedProvider?.IsAvailable == true);

        var lockedThread = await runtime.CreateThreadAsync(project.Uri!.LocalPath, workspace.GetProviders()[1],
            "Existing conversation", AgentPermissionMode.Supervised, "previous-model");
        await left.SelectThreadAsync(lockedThread);
        settings.RuntimeSettings.NewProvider.Name.Value = "Local ACP";
        settings.RuntimeSettings.NewProvider.Command.Value = Environment.ProcessPath!;
        settings.RuntimeSettings.AddProvider.Execute();
        config.DefaultRuntimeProviderId.Value = "local-acp";
        settings.RuntimeSettings.DefaultPermission.Value = settings.RuntimeSettings.PermissionChoices.Single(p => p.Mode == AgentPermissionMode.AutoAcceptEdits);
        config.DefaultModel.Value = "new-model";
        await HeadlessTestHelpers.WaitUntilAsync(() => left.Providers.Any(p => p.Descriptor.Id == "local-acp" && p.IsAvailable)
            && right.SelectedProvider?.Descriptor.Id == "local-acp" && right.SelectedPermissionMode.Mode == AgentPermissionMode.AutoAcceptEdits);

        Assert.Multiple(() =>
        {
            Assert.That(left.SelectedProvider!.Descriptor.Id, Is.EqualTo("codex"));
            Assert.That(left.SelectedPermissionMode.Mode, Is.EqualTo(AgentPermissionMode.Supervised));
            Assert.That(left.SelectedThread!.Model, Is.EqualTo("previous-model"));
            Assert.That(right.SelectedThread, Is.Null);
        });
        const string prompt = "$beutl-agent-look-effect-chain Check the current scene";
        AgentTurnRequest? sent = null;
        bridge.Script = (request, _) =>
        {
            sent = request;
            return Task.CompletedTask;
        };
        right.Prompt = prompt;
        await right.SendAsync();
        Assert.That(bridge.OpenedSession!.Model, Is.EqualTo("new-model"));
        Assert.That(workspace.BundledSkills.Any(skill => skill.Name == "beutl-agent-look-effect-chain"
            && skill.Kind == AgentComposerSuggestionKind.Skill && !string.IsNullOrWhiteSpace(skill.Description)), Is.True);
        Assert.That(sent!.Text, Is.EqualTo(prompt));
        Assert.That(sent.BundledSkills!.Single().Name, Is.EqualTo("beutl-agent-look-effect-chain"));
        Assert.That(sent.BundledSkills!.Single().Instructions, Does.Contain("# Beutl"));

        settings.RuntimeSettings.RemoveProvider("local-acp");
        await HeadlessTestHelpers.WaitUntilAsync(() => left.Providers.All(p => p.Descriptor.Id != "local-acp")
            && right.SelectedProvider is { IsAvailable: false, Descriptor.Id: "local-acp" });
        Assert.That(right.SelectedThread!.ProviderId, Is.EqualTo("local-acp"));
    }

    // Off by default. While the setting is on, the tab offers and resolves the film-craft skill and tells the MCP server it
    // starts to serve the skill's references; a change applies to the next suggestion and the next turn.
    [AvaloniaTest]
    public async Task OffersAndServesTheFilmCraftSkillOnlyWhileItsSettingIsOn()
    {
        var (project, _, editor) = await TestShell.OpenNewSceneAsync("Film Craft", 720, 480, 24,
            duration: MediaTime.FromSeconds(6));
        string home = BeutlHomeIsolation.CurrentHome!;
        var config = new AiAgentConfig
        {
            StdioCommand = { Value = "custom-mcp" },
            CodexExecutablePath = { Value = Environment.ProcessPath! },
        };
        await using var endpoint = new AgentHostEndpoint(TestShell.Project, TestShell.Editor,
            AgentHostTestHelpers.AvailablePort(), "film-craft-token",
            registryDirectory: Path.Combine(home, "film-craft-endpoint"));
        var bridge = new AgentTabTestBridge();
        await using var runtime = new AgentRuntimeManager(bridge, new AgentThreadStore(home));
        var workspace = new BeutlAgentWorkspaceHost(runtime, endpoint, config, home);
        AgentProviderDescriptor provider = workspace.GetProviders().Single(provider => provider.Id == "codex");
        string projectPath = project.Uri!.LocalPath;
        var thread = await runtime.CreateThreadAsync(projectPath, provider, "Film craft", workspace.DefaultPermissionMode);
        var callbacks = new AgentTurnCallbacks(_ => { }, (_, _) => Task.FromResult(AgentPermissionDecision.RejectOnce),
            (_, _) => Task.FromResult<IReadOnlyDictionary<string, string[]>>(new Dictionary<string, string[]>()));
        AgentTurnRequest? sent = null;
        bridge.Script = (request, _) =>
        {
            sent = request;
            return Task.CompletedTask;
        };

        async Task<(IReadOnlyList<AgentSkillInstruction> Skills, IReadOnlyDictionary<string, string> Environment)> SendAsync()
        {
            await workspace.RunTurnAsync(editor, projectPath, provider,
                new AgentTurnRequest(thread.Id, Guid.NewGuid(),
                    "$beutl-agent-film-craft $beutl-agent-timeline-from-shotlist Make a launch film"),
                callbacks, CancellationToken.None);
            var server = (StdioMcpServerSpec)bridge.OpenedSession!.McpServers.Single();
            return (sent!.BundledSkills!, server.Env!);
        }

        string[] offeredByDefault = [.. workspace.BundledSkills.Select(skill => skill.Name)];
        var byDefault = await SendAsync();
        config.EnableFilmCraftSkill.Value = true;
        AgentComposerSuggestion? offered = workspace.BundledSkills.SingleOrDefault(skill => skill.Name == "beutl-agent-film-craft");
        var turnedOn = await SendAsync();

        Assert.Multiple(() =>
        {
            Assert.That(offeredByDefault, Does.Contain("beutl-agent-timeline-from-shotlist").And.Not.Contain("beutl-agent-film-craft"));
            Assert.That(byDefault.Skills.Select(skill => skill.Name), Is.EqualTo(new[] { "beutl-agent-timeline-from-shotlist" }));
            Assert.That(byDefault.Environment.ContainsKey(AgentToolkitOptionalGroups.EnvironmentVariable), Is.False);

            Assert.That(offered?.Kind, Is.EqualTo(AgentComposerSuggestionKind.Skill));
            Assert.That(offered?.Description, Does.Contain("HyperFrames"));
            Assert.That(turnedOn.Skills.Select(skill => skill.Name),
                Is.EquivalentTo(new[] { "beutl-agent-film-craft", "beutl-agent-timeline-from-shotlist" }));
            // The instructions name the references, which the server the tab starts serves as skill:// resources.
            Assert.That(turnedOn.Skills.Single(skill => skill.Name == "beutl-agent-film-craft").Instructions,
                Does.Contain("references/story.md").And.Contain("skill://beutl/beutl-agent-film-craft/"));
            Assert.That(turnedOn.Environment[AgentToolkitOptionalGroups.EnvironmentVariable],
                Is.EqualTo(AgentToolkitOptionalGroups.FilmCraft));
        });
    }

    [AvaloniaTest]
    public async Task InjectsEditorContextAndRecordsOnlyTheAttributedLiveMcpEdit()
    {
        var (project, scene, editor) = await TestShell.OpenNewSceneAsync("Agent Context", 720, 480, 24,
            duration: MediaTime.FromSeconds(6));
        string originalSceneName = scene.Name.Value;
        var element = new Element { Name = { Value = "Selected title" }, Length = { Value = MediaTime.FromSeconds(2) } };
        scene.Children.Add(element);
        editor.HistoryManager.Commit("Set up the scene");
        editor.GetRequiredService<IEditorClock>().Seek(MediaTime.FromSeconds(1.5));
        editor.GetRequiredService<IEditorSelection>().SelectedElements.Add(element);

        string home = BeutlHomeIsolation.CurrentHome!;
        var config = new AiAgentConfig
        {
            StdioCommand = { Value = "custom-mcp" },
            StdioArguments = { Value = "--option\r\nvalue with spaces" },
            CodexExecutablePath = { Value = Environment.ProcessPath! },
            CustomRuntimeProvidersJson = { Value = """[{"id":"custom","displayName":"Custom","command":"acp","arguments":["serve"]}]""" }
        };
        await using var endpoint = new AgentHostEndpoint(TestShell.Project, TestShell.Editor,
            AgentHostTestHelpers.AvailablePort(), "stage2-test-token",
            registryDirectory: Path.Combine(home, "stage2-endpoint"));
        var bridge = new AgentTabTestBridge();
        await using var runtime = new AgentRuntimeManager(bridge, new AgentThreadStore(home));
        var workspace = new BeutlAgentWorkspaceHost(runtime, endpoint, config, home);
        var providers = workspace.GetProviders();
        Assert.That(providers.Select(provider => provider.Id), Is.EqualTo(new[] { "claude", "codex", "custom" }));
        var provider = providers[1];
        string projectPath = project.Uri!.LocalPath;
        var thread = await runtime.CreateThreadAsync(projectPath, provider, "Live test", workspace.DefaultPermissionMode);
        string framePath = Path.Combine(home, "frame.png");
        var attachments = new[] { new AgentAttachedFile(framePath, "image/png", "frame.png") };
        AgentUserAttachment[] userAttachments = [new(framePath, "frame.png", "image/png", null, true)];
        var callbacks = new AgentTurnCallbacks(_ => { }, (_, _) => Task.FromResult(AgentPermissionDecision.RejectOnce),
            (_, _) => Task.FromResult<IReadOnlyDictionary<string, string[]>>(new Dictionary<string, string[]>()));
        AgentContextSnapshot? observedContext = null;

        bridge.Script = async (request, ct) =>
        {
            observedContext = request.Context;
            var mcp = (StdioMcpServerSpec)bridge.OpenedSession!.McpServers.Single();
            await endpoint.StartAsync(ct);
            await using var client = await McpClient.CreateAsync(new HttpClientTransport(new HttpClientTransportOptions
            {
                Endpoint = endpoint.EndpointUri!,
                TransportMode = HttpTransportMode.StreamableHttp,
                AdditionalHeaders = new Dictionary<string, string>
                {
                    ["Authorization"] = "Bearer " + endpoint.Token,
                    [AgentHostPeerClient.AgentThreadHeader] = mcp.Env![AgentHostPeerClient.AgentThreadEnvironmentVariable]
                }
