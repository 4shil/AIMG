using System.Globalization;
using System.Text.Json.Nodes;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless.NUnit;
using Avalonia.Styling;
using Avalonia.VisualTree;
using Beutl.AgentToolkit.Installation;
using Beutl.Configuration;
using Beutl.Controls;
using Beutl.Language;
using Beutl.Pages.SettingsPages;
using Beutl.Testing.Headless;
using Beutl.ViewModels.SettingsPages;
using FluentAvalonia.UI.Controls;
using Tomlyn;
using Tomlyn.Model;

namespace Beutl.HeadlessUITests;

[TestFixture]
public sealed class AiAgentSettingsPageViewModelTests
{
    private static AgentChoiceItem Choice(AiAgentSettingsPageViewModel viewModel, string id)
    {
        return viewModel.AgentChoices.Single(a => a.Id == id);
    }

    // The row of what is installed for the form's agent in the project folder it names.
    private static ExternalAgentRow? InstalledRow(AiAgentSettingsPageViewModel viewModel) => viewModel.ExternalAgents
        .SingleOrDefault(row => row.Status is { } status && row.AgentId == viewModel.SelectedAgent.Value.Id
                                && AgentToolkitInstallationFinder.IsSamePath(status.Installation.Root, viewModel.ProjectRoot.Value));

    private static void OpenInstallForm(AiAgentSettingsPage page)
    {
        var form = page.FindControl<OptionsDisplayItem>("ExternalInstallTo")!;
        form.ContentTransition = null;
        form.IsExpanded = true;
        HeadlessTestHelpers.Render(3);
    }

    [AvaloniaTest]
    public void Empty_config_defaults_to_first_catalog_agent_and_global_scope()
    {
        using var viewModel = new AiAgentSettingsPageViewModel(new AiAgentConfig());

        string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        Assert.Multiple(() =>
        {
            Assert.That(viewModel.SelectedAgent.Value.Id, Is.EqualTo("claude-code"));
            Assert.That(viewModel.SelectedScope.Value.Scope, Is.EqualTo(AgentInstallScope.Global));
            Assert.That(viewModel.IsProjectFolderVisible.Value, Is.False);
            Assert.That(viewModel.CanInstallSubagents.Value, Is.True);
            // ~/.claude.json is app-managed, so global MCP goes through `claude mcp add`.
            Assert.That(viewModel.CanInstallMcp.Value, Is.True);
            Assert.That(
                viewModel.ResolvedSkillsPath.Value,
                Is.EqualTo(Path.Combine(home, ".claude", "skills")));
            Assert.That(viewModel.McpCommand.Value, Is.Not.Empty);
            // One MCP server serves live and headless editing; it is on by default.
            Assert.That(viewModel.InstallMcp.Value, Is.True);
            Assert.That(viewModel.CanInstallMcpServer.Value, Is.True);
            Assert.That(viewModel.IsMcpCommandMissing.Value, Is.False);
        });
    }

    [AvaloniaTest]
    public void Missing_launcher_command_disables_the_mcp_toggle()
    {
        using var viewModel = new AiAgentSettingsPageViewModel(new AiAgentConfig());

        viewModel.McpCommand.Value = "";

        Assert.Multiple(() =>
        {
            Assert.That(viewModel.CanInstallMcpServer.Value, Is.False);
            Assert.That(viewModel.IsMcpCommandMissing.Value, Is.True);
            Assert.That(viewModel.CanInstallMcp.Value, Is.True);
        });
    }

    [AvaloniaTest]
    public void Claude_code_project_scope_enables_mcp_at_the_repo_root()
    {
        using var viewModel = new AiAgentSettingsPageViewModel(new AiAgentConfig());

        viewModel.SelectedScope.Value = viewModel.ScopeChoices.Single(
            s => s.Scope == AgentInstallScope.Project);
        viewModel.ProjectRoot.Value = "/repo";

        Assert.Multiple(() =>
        {
            Assert.That(viewModel.CanInstallMcp.Value, Is.True);
            Assert.That(
                viewModel.ResolvedMcpConfigPath.Value,
                Is.EqualTo(Path.Combine("/repo", ".mcp.json")));
        });
    }

    [AvaloniaTest]
    public void Codex_uses_its_config_file_and_converts_subagents()
    {
        using var viewModel = new AiAgentSettingsPageViewModel(new AiAgentConfig());

        viewModel.SelectedAgent.Value = Choice(viewModel, "codex");

        Assert.Multiple(() =>
        {
            Assert.That(viewModel.CanInstallMcp.Value, Is.True);
            Assert.That(viewModel.ResolvedMcpConfigPath.Value, Does.EndWith("config.toml"));
            // The server is a launcher, so no running editor is needed to install it.
            Assert.That(viewModel.CanInstallMcpServer.Value, Is.True);
            Assert.That(viewModel.CanInstallSubagents.Value, Is.True);
            Assert.That(
                viewModel.ResolvedSubagentsPath.Value,
                Does.EndWith(Path.Combine(".codex", "agents")));
            Assert.That(
                viewModel.ResolvedSkillsPath.Value,
                Does.EndWith(Path.Combine(".agents", "skills")));
        });
    }

    [AvaloniaTest]
    [NonParallelizable]
    [TestCase(AgentInstallScope.Global)]
    [TestCase(AgentInstallScope.Project)]
    public async Task Switching_to_codex_ignores_other_agents_mcp_overrides(AgentInstallScope scope)
    {
        string root = Path.Combine(BeutlHomeIsolation.CurrentHome!, "codex-overrides-" + Guid.NewGuid().ToString("N"));
        string codexHome = Path.Combine(root, "global-codex-home");
        string? previousHome = Environment.GetEnvironmentVariable("CODEX_HOME");
        Environment.SetEnvironmentVariable("CODEX_HOME", codexHome);
        try
        {
            var config = new AiAgentConfig
            {
                AgentId = { Value = AiAgentSettingsPageViewModel.CustomAgentId },
                InstallScope = { Value = scope.ToString() },
                ProjectRoot = { Value = root },
                McpConfigFileName = { Value = "other-mcp.json" },
                McpServersPropertyName = { Value = "mcpServers" },
                InstallSkills = { Value = false },
                InstallSubagents = { Value = false },
                InstallMcp = { Value = true },
                StdioCommand = { Value = "beutl-mcp" },
            };
            using var viewModel = new AiAgentSettingsPageViewModel(config);
            viewModel.SelectedAgent.Value = Choice(viewModel, "codex");
            string expected = scope == AgentInstallScope.Global ? Path.Combine(codexHome, "config.toml")
                : Path.Combine(root, ".codex", "config.toml");
            // Check the destination before allowing the global install to write anything.
            Assert.That(viewModel.ResolvedMcpConfigPath.Value, Is.EqualTo(expected));

            await viewModel.InstallAsync();

            Assert.That(File.Exists(expected), Is.True, viewModel.Status.Value);
            TomlTable saved = TomlSerializer.Deserialize<TomlTable>(await File.ReadAllTextAsync(expected))!;
            Assert.That(saved.Keys, Is.EqualTo(new[] { "mcp_servers" }));
            Assert.That(((TomlTable)saved["mcp_servers"]).ContainsKey("beutl-agent"), Is.True);

            viewModel.SelectedAgent.Value = Choice(viewModel, AiAgentSettingsPageViewModel.CustomAgentId);
            Assert.That(viewModel.ResolvedMcpConfigPath.Value, Is.EqualTo(Path.Combine(root, "other-mcp.json")));
            Assert.That(config.McpConfigFileName.Value, Is.EqualTo("other-mcp.json"));
            Assert.That(config.McpServersPropertyName.Value, Is.EqualTo("mcpServers"));
        }
        finally
        {
            Environment.SetEnvironmentVariable("CODEX_HOME", previousHome);
        }
    }

    [AvaloniaTest]
    [NonParallelizable]
    public async Task Relative_codex_home_blocks_global_mcp_installation_but_not_project_scope()
    {
        string? previousHome = Environment.GetEnvironmentVariable("CODEX_HOME");
        string relativeHome = "codex-relative-" + Guid.NewGuid().ToString("N");
        Environment.SetEnvironmentVariable("CODEX_HOME", relativeHome);
        try
        {
            var config = new AiAgentConfig
            {
                AgentId = { Value = "codex" },
                InstallScope = { Value = nameof(AgentInstallScope.Global) },
                ProjectRoot = { Value = Path.Combine(BeutlHomeIsolation.CurrentHome!, relativeHome) },
                InstallSkills = { Value = false },
                InstallSubagents = { Value = false },
                InstallMcp = { Value = true },
                StdioCommand = { Value = "beutl-mcp" },
            };
            using var viewModel = new AiAgentSettingsPageViewModel(config);
            Assert.Multiple(() =>
            {
                Assert.That(viewModel.CanInstallMcp.Value, Is.False);
                Assert.That(viewModel.ResolvedMcpConfigPath.Value, Does.Contain("CODEX_HOME"));
            });

            await viewModel.InstallAsync();

            Assert.That(viewModel.Status.Value, Does.Contain("CODEX_HOME"));
            Assert.That(viewModel.McpUnavailableMessage.Value, Is.EqualTo(viewModel.Status.Value));
            Assert.That(viewModel.InstalledFiles, Is.Empty);
            Assert.That(Directory.Exists(relativeHome), Is.False);

            var page = new AiAgentSettingsPage { DataContext = viewModel };
            var window = new Window { Content = page, Width = 800, Height = 1000 };
            try
            {
                window.Show();
                HeadlessTestHelpers.Render();
                OpenInstallForm(page);
                var warning = page.FindControl<TextBlock>("InstallMcpUnavailable")!;
                Assert.That(warning.IsEffectivelyVisible, Is.True);
                Assert.That(warning.Text, Is.EqualTo(viewModel.McpUnavailableMessage.Value));
            }
            finally
            {
                window.Close();
            }

            viewModel.SelectedScope.Value = viewModel.ScopeChoices.Single(s => s.Scope == AgentInstallScope.Project);
            Assert.That(viewModel.CanInstallMcp.Value, Is.True);
            Assert.That(viewModel.ResolvedMcpConfigPath.Value, Is.EqualTo(Path.Combine(config.ProjectRoot.Value, ".codex", "config.toml")));
        }
        finally
        {
            Environment.SetEnvironmentVariable("CODEX_HOME", previousHome);
        }
    }

    [AvaloniaTest]
    [NonParallelizable]
    [TestCase(true, false)]
    [TestCase(false, true)]
    public async Task Relative_codex_home_does_not_block_selected_assets(bool installSkills, bool installSubagents)
    {
        string temporaryDirectory = ".beutl-codex-review-test-" + Guid.NewGuid().ToString("N");
        string assetRoot = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), temporaryDirectory);
        string? previousHome = Environment.GetEnvironmentVariable("CODEX_HOME");
        Environment.SetEnvironmentVariable("CODEX_HOME", "relative-codex-home");
        try
        {
            var config = new AiAgentConfig
            {
                AgentId = { Value = "codex" },
                InstallScope = { Value = nameof(AgentInstallScope.Global) },
                SkillsDirectory = { Value = Path.Combine(temporaryDirectory, "skills") },
                SubagentsDirectory = { Value = Path.Combine(temporaryDirectory, "agents") },
                InstallSkills = { Value = installSkills },
                InstallSubagents = { Value = installSubagents },
                InstallMcp = { Value = true },
            };
            using var viewModel = new AiAgentSettingsPageViewModel(config);
            Assert.That(viewModel.CanInstallMcp.Value, Is.False);

            await viewModel.InstallAsync();

            Assert.That(viewModel.InstalledFiles, Is.Not.Empty, viewModel.Status.Value);
            Assert.That(Directory.EnumerateFiles(assetRoot, "*", SearchOption.AllDirectories), Is.Not.Empty);
            Assert.That(viewModel.InstalledFiles.Any(file => file.EndsWith("config.toml", StringComparison.Ordinal)), Is.False);
            Assert.That(viewModel.Status.Value, Does.StartWith(string.Format(SettingsStrings.AiAgents_InstallCompleted, viewModel.InstalledFiles.Count)));
            Assert.That(viewModel.Status.Value, Does.Contain(viewModel.McpUnavailableMessage.Value));
        }
        finally
        {
            Environment.SetEnvironmentVariable("CODEX_HOME", previousHome);
            if (Directory.Exists(assetRoot))
                Directory.Delete(assetRoot, recursive: true);
        }
    }

    [AvaloniaTest]
    [TestCase(AgentInstallScope.Global)]
    [TestCase(AgentInstallScope.Project)]
    public void Codex_mcp_is_available_in_both_scopes(AgentInstallScope scope)
    {
        var config = new AiAgentConfig { AgentId = { Value = "codex" }, InstallScope = { Value = scope.ToString() }, ProjectRoot = { Value = "/repo" } };
        using var viewModel = new AiAgentSettingsPageViewModel(config);

        string root = scope == AgentInstallScope.Project
            ? Path.Combine("/repo", ".codex")
            : Environment.GetEnvironmentVariable("CODEX_HOME") is { Length: > 0 } codexHome
                ? Path.GetFullPath(codexHome)
                : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".codex");
        Assert.Multiple(() =>
        {
            Assert.That(viewModel.CanInstallMcpServer.Value, Is.True);
            Assert.That(viewModel.InstallMcp.Value, Is.True);
            Assert.That(viewModel.ResolvedMcpConfigPath.Value, Is.EqualTo(Path.Combine(root, "config.toml")));
        });
    }

    [AvaloniaTest]
    public void Cli_preview_shows_the_single_server_registration()
    {
        using var viewModel = new AiAgentSettingsPageViewModel(new AiAgentConfig());

        // Claude Code's user scope registers through its CLI: one entry, profile bound, no token.
        Assert.That(viewModel.ResolvedMcpConfigPath.Value, Does.Contain("beutl-agent").And.Contain("AIMG_HOME=")
            .And.Not.Contain("beutl-live").And.Not.Contain("Bearer"));
        Assert.That(viewModel.McpDestination.Value,
            Is.EqualTo(string.Format(SettingsStrings.AiAgents_McpThroughCli, "claude mcp add")));
        viewModel.InstallMcp.Value = false;
        Assert.That(viewModel.ResolvedMcpConfigPath.Value, Does.Not.Contain("mcp add"));
        viewModel.InstallMcp.Value = true;
        Assert.That(viewModel.ResolvedMcpConfigPath.Value, Does.Contain("mcp add")
            .And.Not.Contain(AgentToolkitOptionalGroups.EnvironmentVariable));

        // The server reads no settings, so the registration names the optional skills it is to serve.
        viewModel.EnableFilmCraftSkill.Value = true;
        Assert.That(viewModel.ResolvedMcpConfigPath.Value,
            Does.Contain($"{AgentToolkitOptionalGroups.EnvironmentVariable}={AgentToolkitOptionalGroups.FilmCraft}"));
    }

    [AvaloniaTest]
    public async Task Codex_settings_install_the_mcp_server_and_display_the_actual_config_path()
    {
        string root = Path.Combine(BeutlHomeIsolation.CurrentHome!, "codex-install-" + Guid.NewGuid().ToString("N"));
        var config = new AiAgentConfig
        {
            AgentId = { Value = "codex" },
            InstallScope = { Value = nameof(AgentInstallScope.Project) },
            ProjectRoot = { Value = root },
            McpConfigFileName = { Value = "legacy-mcp.json" },
            McpServersPropertyName = { Value = "mcpServers" },
            InstallSkills = { Value = false },
            InstallSubagents = { Value = false },
        };
        CultureInfo previousCulture = CultureInfo.CurrentUICulture;
        CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo("ja-JP");
        using var viewModel = new AiAgentSettingsPageViewModel(config);
        var page = new AiAgentSettingsPage { DataContext = viewModel };
        var window = new Window
        {
            Content = page,
            Width = 480,
            Height = 1000,
            RequestedThemeVariant = ThemeVariant.Dark,
        };
        try
        {
            window.Show();
            HeadlessTestHelpers.Render();
            OpenInstallForm(page);
            page.FindControl<ToggleButton>("InstallAdvanced")!.IsChecked = true;
            HeadlessTestHelpers.Render(3);

            // Codex reads one file and one table, so neither is offered to change.
            TextBox[] overrides = [page.FindControl<TextBox>("InstallMcpConfigFile")!, page.FindControl<TextBox>("InstallMcpProperty")!];
            var mcp = page.FindControl<CheckBox>("InstallMcpBox")!;
            Button install = page.FindControl<Button>("InstallButton")!;
            Assert.Multiple(() =>
            {
                Assert.That(overrides.Any(box => box.IsEffectivelyVisible), Is.False);
                Assert.That(mcp.IsEffectivelyVisible, Is.True);
                Assert.That(mcp.IsChecked, Is.True);
                Assert.That(install.IsEffectivelyVisible, Is.True);
                Assert.That(InstalledRow(viewModel), Is.Null);
            });
            page.GetVisualDescendants().OfType<ScrollViewer>().First().ScrollToEnd();
            HeadlessTestHelpers.Render();
            HeadlessCapture.SaveIfRequested(page, nameof(AiAgentSettingsPageViewModelTests), "install-ja");

            await viewModel.InstallAsync();
            page.FindControl<ToggleButton>("InstalledFilesToggle")!.IsChecked = true;
            HeadlessTestHelpers.Render(3);

            string path = viewModel.ResolvedMcpConfigPath.Value;
            Assert.That(path, Is.EqualTo(Path.Combine(root, ".codex", "config.toml")));
            Assert.That(File.Exists(path), Is.True, viewModel.Status.Value);
            string toml = await File.ReadAllTextAsync(path);
            var servers = (TomlTable)TomlSerializer.Deserialize<TomlTable>(toml)!["mcp_servers"];
            var server = (TomlTable)servers["beutl-agent"];
            ExternalAgentRow row = InstalledRow(viewModel)!;
            Assert.Multiple(() =>
            {
                Assert.That(servers.Keys, Is.EqualTo(new[] { "beutl-agent" }));
                Assert.That(server["command"], Is.EqualTo(viewModel.McpCommand.Value));
                Assert.That(((TomlTable)server["env"])["AIMG_HOME"], Is.EqualTo(BeutlEnvironment.GetHomeDirectoryPath()));
                Assert.That(((TomlTable)server["env"]).Keys, Is.EqualTo(new[] { "AIMG_HOME" }));
                Assert.That(server.ContainsKey("url"), Is.False);
                Assert.That(toml, Does.Not.Contain("Bearer").And.Not.Contain("127.0.0.1"));
                Assert.That(viewModel.InstalledFiles, Has.Count.EqualTo(1));
                Assert.That(page.GetVisualDescendants().OfType<SelectableTextBlock>()
                    .Any(block => block.IsEffectivelyVisible && block.Text == HomePathDisplay.Shorten(viewModel.InstalledFiles[0])), Is.True);
                // The row says where, what and that it is current, and its menu has the rest.
                Assert.That(row.Name, Is.EqualTo("Codex"));
                Assert.That(row.Detail, Is.EqualTo($"{HomePathDisplay.Shorten(root)} · {SettingsStrings.AiAgents_Mcp}"));
                Assert.That(row.StateLabel, Is.EqualTo(SettingsStrings.AiAgents_ExternalUpToDate));
            });

            await File.AppendAllTextAsync(path, "\n# keep this\n[mcp_servers.other]\ncommand = 'other'\n");
            viewModel.McpCommand.Value = "";
            Button more = page.GetVisualDescendants().OfType<Button>()
                .Single(button => button.Flyout is FAMenuFlyout && button.DataContext == row);
            more.BringIntoView();
            HeadlessTestHelpers.Render(3);
            // The row was just added, and is still moving to its place.
            more.Flyout!.ShowAt(more);
            HeadlessTestHelpers.Render(3);
            FAMenuFlyoutItem[] items =
                [.. ((FAMenuFlyout)more.Flyout!).Items.OfType<FAMenuFlyoutItem>().Where(item => item.IsVisible)];
            Assert.That(items.Select(item => item.Text), Is.EqualTo(new[]
            {
                SettingsStrings.AiAgents_Reinstall, Strings.OpenFolder, SettingsStrings.AiAgents_ExternalUninstall
            }));
            HeadlessCapture.SaveIfRequested(window, nameof(AiAgentSettingsPageViewModelTests), "uninstall-ja");
            HeadlessTestHelpers.Click(items[2], move: true, ticks: 3);
            await HeadlessTestHelpers.WaitUntilAsync(() => window.GetVisualDescendants().OfType<FAContentDialog>().Any());
            HeadlessTestHelpers.Render(4);
            var dialog = window.GetVisualDescendants().OfType<FAContentDialog>().Single();
            CheckBox choice = dialog.GetVisualDescendants().OfType<CheckBox>().Single();
            choice.IsChecked = false;
            Assert.That(dialog.IsPrimaryButtonEnabled, Is.False);
            choice.IsChecked = true;
            Assert.That(dialog.IsPrimaryButtonEnabled, Is.True);
            if (HeadlessCapture.IsRequested)
            {
                await Task.Delay(350);
                HeadlessTestHelpers.Render(4);
                HeadlessCapture.SaveIfRequested(page, nameof(AiAgentSettingsPageViewModelTests), "confirm-ja");
            }

            dialog.Hide(FAContentDialogResult.Primary);
            await HeadlessTestHelpers.WaitUntilAsync(() => InstalledRow(viewModel) is null, TimeSpan.FromSeconds(5));
            HeadlessTestHelpers.Render();
            Assert.That(File.ReadAllText(path), Does.Contain("# keep this").And.Contain("command = 'other'")
                .And.Not.Contain("beutl-agent"), viewModel.ExternalAgentsStatus.Value);

            viewModel.SelectedAgent.Value = Choice(viewModel, AiAgentSettingsPageViewModel.CustomAgentId);
            HeadlessTestHelpers.Render();
            Assert.That(overrides.All(box => box.IsEffectivelyVisible), Is.True);
        }
        finally
        {
            window.Close();
            CultureInfo.CurrentUICulture = previousCulture;
        }
    }

    [AvaloniaTest]
    public void Agent_without_mcp_support_disables_mcp()
    {
        using var viewModel = new AiAgentSettingsPageViewModel(new AiAgentConfig());

        viewModel.SelectedAgent.Value = Choice(viewModel, "goose");

        Assert.Multiple(() =>
        {
            Assert.That(viewModel.CanInstallMcp.Value, Is.False);
            Assert.That(viewModel.CanInstallMcpServer.Value, Is.False);
            Assert.That(viewModel.CanInstallSubagents.Value, Is.False);
            Assert.That(
                viewModel.ResolvedMcpConfigPath.Value,
                Is.EqualTo(Beutl.Language.SettingsStrings.AiAgents_NotSupported));
        });
    }

    [AvaloniaTest]
    public void Scope_change_switches_between_home_and_project_paths()
    {
        var config = new AiAgentConfig();
        using var viewModel = new AiAgentSettingsPageViewModel(config);
        viewModel.SelectedAgent.Value = Choice(viewModel, "codex");
        viewModel.ProjectRoot.Value = "/repo";

        viewModel.SelectedScope.Value = viewModel.ScopeChoices.Single(
            s => s.Scope == AgentInstallScope.Project);

        Assert.Multiple(() =>
        {
            Assert.That(viewModel.IsProjectFolderVisible.Value, Is.True);
            Assert.That(
                viewModel.ResolvedSkillsPath.Value,
                Is.EqualTo(Path.Combine("/repo", ".agents", "skills")));
        });
    }

    [AvaloniaTest]
    public void Custom_agent_uses_manual_paths_and_hides_scope()
    {
        using var viewModel = new AiAgentSettingsPageViewModel(new AiAgentConfig());

        viewModel.SelectedAgent.Value = Choice(viewModel, AiAgentSettingsPageViewModel.CustomAgentId);
        viewModel.ProjectRoot.Value = "/anywhere";
        viewModel.SkillsDirectory.Value = "my-skills";

        Assert.Multiple(() =>
        {
            Assert.That(viewModel.IsScopeSelectable.Value, Is.False);
            Assert.That(viewModel.IsProjectFolderVisible.Value, Is.True);
            Assert.That(viewModel.CanInstallSubagents.Value, Is.True);
            Assert.That(viewModel.CanInstallMcp.Value, Is.True);
            Assert.That(
                viewModel.ResolvedSkillsPath.Value,
                Is.EqualTo(Path.Combine("/anywhere", "my-skills")));
        });
    }

    private static Task<AgentToolkitDestinations?> ConfirmAll(AgentToolkitDestinations destinations)
        => Task.FromResult<AgentToolkitDestinations?>(destinations);

    [AvaloniaTest]
    public async Task Uninstall_only_removes_selected_recorded_files_and_preserves_edits()
    {
        File.Delete(AgentToolkitInstallManifestStore.GetDefaultPath());
        string root = Path.Combine(BeutlHomeIsolation.CurrentHome!, Guid.NewGuid().ToString("N"));
        using var vm = new AiAgentSettingsPageViewModel(new AiAgentConfig());
        vm.SelectedAgent.Value = Choice(vm, AiAgentSettingsPageViewModel.CustomAgentId);
        vm.ProjectRoot.Value = root;
        vm.McpCommand.Value = "beutl-mcp";
        vm.McpServersPropertyName.Value = "amp.mcpServers";
        await vm.InstallAsync();

        string path = AgentToolkitInstallManifestStore.GetDefaultPath();
        var manifest = AgentToolkitInstallManifestStore.Load(path)!;
        string skills = FilePathComparison.ResolveCanonicalPath(vm.ResolvedSkillsPath.Value);
        string edited = manifest.Files.First(f => f.Path.StartsWith(skills, StringComparison.Ordinal)).Path;
        File.AppendAllText(edited, "user edit");
        string custom = Path.Combine(skills, "custom.md");
        File.WriteAllText(custom, "mine");
        string config = vm.ResolvedMcpConfigPath.Value;
        File.WriteAllText(config, """{"amp":{"mcpServers":{"beutl-agent":{},"beutl-live":{},"other":{}}}}""");

        ExternalAgentRow row = InstalledRow(vm)!;
        await vm.UninstallAsync(row, _ => Task.FromResult<AgentToolkitDestinations?>(null));
        Assert.That(manifest.Files.All(f => File.Exists(f.Path)), Is.True);
        vm.McpServersPropertyName.Value = "changed";
        await vm.UninstallAsync(row, d => ConfirmAll(d with { Skills = null, Subagents = null }));
        Assert.That(manifest.Files.All(f => File.Exists(f.Path)), Is.True);
        Assert.That(JsonNode.Parse(File.ReadAllText(config))!["amp"]!["mcpServers"]!.AsObject().Select(p => p.Key),
            Is.EqualTo(new[] { "other" }), row.Message);

        // The row stays for what is left.
        Assert.That(InstalledRow(vm), Is.SameAs(row));
        Assert.That(row.Status!.HasMcp, Is.False);
        await vm.UninstallAsync(row, ConfirmAll);
        Assert.That(File.ReadAllText(edited), Does.EndWith("user edit"));
        Assert.That(File.ReadAllText(custom), Is.EqualTo("mine"));
        Assert.That(manifest.Files.Where(f => File.Exists(f.Path)).Select(f => f.Path), Is.EqualTo(new[] { edited }));
        Assert.That(InstalledRow(vm), Is.Null);
        Assert.That(vm.ExternalAgentsStatus.Value, Does.Contain(edited));
        Assert.That(File.Exists(path), Is.False);
    }

    private static AiAgentSettingsPageViewModel SkillsOnly()
    {
        var vm = new AiAgentSettingsPageViewModel(new AiAgentConfig());
        vm.SelectedAgent.Value = Choice(vm, AiAgentSettingsPageViewModel.CustomAgentId);
        vm.ProjectRoot.Value = Path.Combine(BeutlHomeIsolation.CurrentHome!, Guid.NewGuid().ToString("N"));
