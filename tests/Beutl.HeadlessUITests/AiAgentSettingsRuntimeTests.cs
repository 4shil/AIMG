using Avalonia.Controls;
using Avalonia.Headless.NUnit;
using Avalonia.Styling;
using Avalonia.VisualTree;
using Beutl.AgentHost;
using Beutl.Agents;
using Beutl.Configuration;
using Beutl.Controls;
using Beutl.Editor.Components.AgentTab.ViewModels;
using Beutl.Editor.Components.AgentTab.Views;
using Beutl.Language;
using Beutl.Pages.SettingsPages;
using Beutl.Testing.Headless;
using Beutl.ViewModels.SettingsPages;
using FluentAvalonia.UI.Controls;

namespace Beutl.HeadlessUITests;

[TestFixture]
public sealed class AiAgentSettingsRuntimeTests
{
    [AvaloniaTest]
    public async Task Runtime_defaults_bind_to_settings_and_restore_when_reopened()
    {
        var config = new AiAgentConfig
        {
            ClaudeCodeExecutablePath = { Value = Path.Combine(BeutlHomeIsolation.CurrentHome!, "missing-claude") },
            CodexExecutablePath = { Value = Environment.ProcessPath! }
        };
        using var viewModel = new AiAgentSettingsPageViewModel(config);
        var settings = viewModel.RuntimeSettings;
        settings.NewProvider.Name.Value = "Editing agent";
        settings.NewProvider.Command.Value = "acp-edit";
        settings.NewProvider.Arguments.Value = "serve\n--stdio";
        settings.AddProvider.Execute();
        await settings.PendingProbe;

        var page = new AiAgentSettingsPage { DataContext = viewModel };
        var window = new Window { Content = page, Width = 780, Height = 860, RequestedThemeVariant = ThemeVariant.Dark };
        try
        {
            window.Show();
            HeadlessTestHelpers.Render(3);
            var permission = page.FindControl<ComboBox>("RuntimeDefaultPermission")!;
            var sendKey = page.FindControl<ComboBox>("RuntimeComposerSendKey")!;
            var sendAction = page.FindControl<ComboBox>("RuntimeSendAction")!;
            Assert.That(permission.ItemCount, Is.EqualTo(4));
            Assert.That(((AgentComposerSendKeyOption)sendKey.SelectedItem!).Key, Is.EqualTo(AgentComposerSendKey.Enter));
            Assert.That(sendKey.ItemCount, Is.EqualTo(2));
            Assert.That(((AgentRuntimeSendOption)sendAction.SelectedItem!).Steer, Is.False);
            permission.SelectedItem = settings.PermissionChoices.Single(option => option.Mode == AgentPermissionMode.Supervised);
            sendKey.SelectedItem = settings.ComposerSendKeys.Single(option => option.Key == AgentComposerSendKey.CtrlEnter);
            sendAction.SelectedItem = settings.SendActions.Single(option => option.Steer);
            Assert.That(config.SuggestNextMessage.Value, Is.False, "It takes a little of the user's plan.");
            page.FindControl<ToggleSwitch>("SuggestNextMessage")!.IsChecked = true;
            HeadlessTestHelpers.Render(3);

            Assert.Multiple(() =>
            {
                Assert.That(config.DefaultPermissionMode.Value, Is.EqualTo(nameof(AgentPermissionMode.Supervised)));
                Assert.That(config.ComposerSendKey.Value, Is.EqualTo(AgentComposerSendKey.CtrlEnter));
                Assert.That(config.SteerOnSend.Value, Is.True);
                Assert.That(config.SuggestNextMessage.Value, Is.True);
                // The rows say what the choice does.
                object?[] descriptions =
                    [.. page.GetVisualDescendants().OfType<OptionsDisplayItem>().Select(row => row.Description)];
                Assert.That(descriptions, Does.Contain(((AgentPermissionChoiceItem)permission.SelectedItem!).Description));
                Assert.That(descriptions, Does.Contain(SettingsStrings.AiAgents_SendKey_CommandDescription));
                Assert.That(descriptions, Does.Contain(SettingsStrings.AiAgents_SendWhileRunning_Steer));
            });
            AgentProviderRow codex = settings.ProviderRows.Single(row => row.Id == "codex");
            AgentProviderRow custom = settings.ProviderRows.Single(row => row.Id == "editing-agent");
            Assert.Multiple(() =>
            {
                // The badge says the state; the line under it says where the CLI is, or what would be run.
                Assert.That(codex.IsAvailable, Is.True);
                Assert.That(codex.Detail, Does.EndWith(Environment.ProcessPath));
                Assert.That(custom.StateLabel, Is.EqualTo(SettingsStrings.AiAgents_RuntimeStateNotInstalled));
                Assert.That(custom.Detail, Is.EqualTo("acp-edit serve --stdio"));
                Assert.That(custom.HasInstallCommand, Is.False);
            });
            HeadlessCapture.SaveIfRequested(page, "ai-agent-settings", "runtime");
            page.FindControl<ItemsControl>("RuntimeProviderList")!.BringIntoView();
            HeadlessTestHelpers.Render(3);
            HeadlessCapture.SaveIfRequested(page, "ai-agent-settings", "providers");
            var addProvider = page.FindControl<OptionsDisplayItem>("RuntimeAddProvider")!;
            addProvider.ContentTransition = null;
            addProvider.IsExpanded = true;
            HeadlessTestHelpers.Render(3);
            page.FindControl<StackPanel>("RuntimeAddByCommand")!.BringIntoView();
            HeadlessTestHelpers.Render(3);
            HeadlessCapture.SaveIfRequested(page, "ai-agent-settings", "custom-provider-form");

            // The defaults go with the provider they were of.
            config.DefaultRuntimeProviderId.Value = "editing-agent";
            config.DefaultModel.Value = "example-model";
            config.DefaultReasoningEffort.Value = "high";
            ClickRowMenuItem(page, "editing-agent", SettingsStrings.AiAgents_RuntimeRemove);
            Assert.That(settings.CustomProviders.Value, Is.Empty);
            Assert.That((config.DefaultRuntimeProviderId.Value, config.DefaultModel.Value, config.DefaultReasoningEffort.Value),
                Is.EqualTo(("", "", "")));
        }
        finally
        {
            window.Close();
        }

        config.DefaultRuntimeProviderId.Value = "codex";
        config.DefaultModel.Value = "example-model";
        using var restored = new AiAgentSettingsPageViewModel(config);
        Assert.Multiple(() =>
        {
            Assert.That(restored.RuntimeSettings.DefaultModel.Brand, Is.EqualTo(AgentProviderBrand.Codex));
            Assert.That(restored.RuntimeSettings.DefaultModel.Label, Is.EqualTo("example-model"));
            Assert.That(restored.RuntimeSettings.DefaultPermission.Value!.Mode, Is.EqualTo(AgentPermissionMode.Supervised));
            Assert.That(restored.RuntimeSettings.ComposerSendKey.Value!.Key, Is.EqualTo(AgentComposerSendKey.CtrlEnter));
            Assert.That(restored.RuntimeSettings.SendAction.Value!.Steer, Is.True);
        });
        config.ComposerSendKey.Value = AgentComposerSendKey.Enter;
        Assert.That(restored.RuntimeSettings.ComposerSendKey.Value!.Key, Is.EqualTo(AgentComposerSendKey.Enter));
    }

    [AvaloniaTest]
    public async Task Overrides_reprobe_on_edit_and_on_request()
    {
        var config = new AiAgentConfig();
        using var viewModel = new AiAgentSettingsPageViewModel(config);
        var settings = viewModel.RuntimeSettings;
        string path = Path.Combine(BeutlHomeIsolation.CurrentHome!, $"new-agent-{Guid.NewGuid():N}.exe");
        settings.ClaudeCodeExecutablePath.Value = path;
        settings.CodexExecutablePath.Value = Environment.ProcessPath!;
        await settings.PendingProbe;
        Assert.Multiple(() =>
        {
            Assert.That(config.ClaudeCodeExecutablePath.Value, Is.EqualTo(path));
            Assert.That(config.CodexExecutablePath.Value, Is.EqualTo(Environment.ProcessPath));
            Assert.That(settings.ClaudeCodeStatus.Value, Is.EqualTo(SettingsStrings.AiAgents_RuntimeNotFound));
            Assert.That(settings.CodexStatus.Value, Does.Contain(Environment.ProcessPath));
        });

        File.WriteAllText(path, "");
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserExecute);
        settings.RecheckProviders.Execute();
        await settings.PendingProbe;
        Assert.That(settings.ClaudeCodeStatus.Value, Is.EqualTo(string.Format(SettingsStrings.AiAgents_RuntimeAvailable, path)));
    }

    // Recheck probes the version again, which a runtime missing from the old PATH may have failed (#4941).
    [AvaloniaTest]
    [Platform(Exclude = "Win")]
    public async Task Recheck_probes_a_failed_version_again()
    {
        var config = new AiAgentConfig();
        using var viewModel = new AiAgentSettingsPageViewModel(config);
        var settings = viewModel.RuntimeSettings;
        string runtime = Path.Combine(BeutlHomeIsolation.CurrentHome!, $"runtime-{Guid.NewGuid():N}");
        string path = Path.Combine(BeutlHomeIsolation.CurrentHome!, $"versioned-agent-{Guid.NewGuid():N}");
        File.WriteAllText(path, $"#!/bin/sh\n[ -f '{runtime}' ] || exit 1\nprintf '%s\\n' '2.1.355 (Claude Code)'\n");
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        settings.ClaudeCodeExecutablePath.Value = path;
        await settings.PendingProbe;
        string failed = settings.ClaudeCodeStatus.Value;

        File.WriteAllText(runtime, "");
        settings.RecheckProviders.Execute();
        await settings.PendingProbe;

        Assert.Multiple(() =>
        {
            Assert.That(failed, Is.EqualTo(string.Format(SettingsStrings.AiAgents_RuntimeAvailable, path)));
            Assert.That(settings.ClaudeCodeStatus.Value,
                Is.EqualTo(string.Format(SettingsStrings.AiAgents_RuntimeAvailableVersion, "2.1.355", path)));
        });
    }

    [AvaloniaTest]
    public async Task A_provider_preset_adds_an_acp_provider_in_one_click()
    {
        var config = new AiAgentConfig();
        using var viewModel = new AiAgentSettingsPageViewModel(config);
        var settings = viewModel.RuntimeSettings;
        AgentProviderPresetItem gemini = settings.ProviderPresets.Value.Single(item => item.Id == "gemini-cli");
        Assert.Multiple(() =>
        {
            Assert.That(gemini.DisplayName, Is.EqualTo("Gemini CLI"));
            Assert.That(gemini.CommandLine, Is.EqualTo("gemini --acp"));
            Assert.That(gemini.InstallCommand, Is.EqualTo("npm install -g @google/gemini-cli"));
            Assert.That(gemini.Brand, Is.EqualTo(AgentProviderBrand.Gemini));
        });

        settings.AddProviderPreset(gemini.Id);
        await settings.PendingProbe;
        var saved = AgentRuntimeConfiguration.ReadCustomProviders(config.CustomRuntimeProvidersJson.Value);
        Assert.Multiple(() =>
        {
            Assert.That(saved, Has.Length.EqualTo(1));
            Assert.That(saved[0]!.Id, Is.EqualTo("gemini-cli"));
            Assert.That(saved[0]!.Command, Is.EqualTo("gemini"));
            Assert.That(saved[0]!.Arguments, Is.EqualTo(new[] { "--acp" }));
            Assert.That(settings.ProviderPresets.Value.Any(item => item.Id == "gemini-cli"), Is.False);
            Assert.That(settings.CustomProviders.Value.Single().Brand, Is.EqualTo(AgentProviderBrand.Gemini));
            Assert.That(settings.ProviderRows.Any(row => row.Kind == AgentProviderRowKind.Custom && row.Id == "gemini-cli"),
                Is.True);
            Assert.That(settings.ProviderRows.Take(2).Select(row => row.Id), Is.EqualTo(new[] { "claude", "codex" }));
        });
    }

    [AvaloniaTest]
    public async Task A_preset_is_added_from_its_button_on_the_settings_page()
    {
        var config = new AiAgentConfig();
        using var viewModel = new AiAgentSettingsPageViewModel(config);
        var settings = viewModel.RuntimeSettings;
        await settings.PendingProbe;
        Assert.Multiple(() =>
        {
            // The list has what this PC can use; a preset whose CLI is not found waits under adding a provider.
            Assert.That(settings.ProviderRows.Where(row => row.IsPreset).All(row => row.IsAvailable), Is.True);
            Assert.That(settings.InstallableProviderRows.All(row => row.IsPreset && !row.IsAvailable), Is.True);
            Assert.That(settings.ProviderRows.Concat(settings.InstallableProviderRows).Count(row => row.IsPreset),
                Is.EqualTo(AgentProviderPresets.All.Count));
        });

        var page = new AiAgentSettingsPage { DataContext = viewModel };
        var window = new Window { Content = page, Width = 780, Height = 860, RequestedThemeVariant = ThemeVariant.Dark };
        try
        {
            window.Show();
            HeadlessTestHelpers.Render(3);
            var addProvider = page.FindControl<OptionsDisplayItem>("RuntimeAddProvider")!;
            addProvider.ContentTransition = null;
            addProvider.IsExpanded = true;
            HeadlessTestHelpers.Render(3);
            page.FindControl<ItemsControl>("RuntimeProviderList")!.BringIntoView();
            HeadlessTestHelpers.Render(3);
            HeadlessCapture.SaveIfRequested(page, "ai-agent-settings", "provider-presets");

            // Gemini CLI is in either list, by whether this PC has it.
            Button add = page.GetVisualDescendants().OfType<Button>()
                .First(button => Equals(button.Content, SettingsStrings.AiAgents_RuntimeProviderAdd)
                                 && button.DataContext is AgentProviderRow { Kind: AgentProviderRowKind.Preset, Id: "gemini-cli" });
            add.BringIntoView();
            HeadlessTestHelpers.Render(3);

            HeadlessTestHelpers.Click(add);
            await viewModel.RuntimeSettings.PendingProbe;
            var saved = AgentRuntimeConfiguration.ReadCustomProviders(config.CustomRuntimeProvidersJson.Value);
            Assert.Multiple(() =>
            {
                Assert.That(saved.Single()!.Id, Is.EqualTo("gemini-cli"));
                Assert.That(saved.Single()!.Command, Is.EqualTo("gemini"));
                Assert.That(saved.Single()!.Arguments, Is.EqualTo(new[] { "--acp" }));
                Assert.That(viewModel.RuntimeSettings.ProviderPresets.Value.Any(item => item.Id == "gemini-cli"), Is.False);
            });

            HeadlessTestHelpers.Render(3);
            page.GetVisualDescendants().OfType<Button>()
                .First(button => button.DataContext is AgentProviderRow { Kind: AgentProviderRowKind.Preset, Id: "mistral-vibe" })
                .BringIntoView();
            HeadlessTestHelpers.Render(3);
            HeadlessCapture.SaveIfRequested(page, "ai-agent-settings", "provider-presets-all");
            page.FindControl<StackPanel>("RuntimeAddByCommand")!.BringIntoView();
            HeadlessTestHelpers.Render(3);
            HeadlessCapture.SaveIfRequested(page, "ai-agent-settings", "add-by-command");
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaTest]
    public async Task A_builtin_executable_override_shows_in_its_row_and_resets_from_the_menu()
    {
        string missing = Path.Combine(BeutlHomeIsolation.CurrentHome!, "claude-custom");
        var config = new AiAgentConfig { ClaudeCodeExecutablePath = { Value = missing } };
        using var viewModel = new AiAgentSettingsPageViewModel(config);
        var settings = viewModel.RuntimeSettings;
        await settings.PendingProbe;
        var page = new AiAgentSettingsPage { DataContext = viewModel };
        var window = new Window { Content = page, Width = 780, Height = 860, RequestedThemeVariant = ThemeVariant.Dark };
        try
        {
            window.Show();
            HeadlessTestHelpers.Render(3);
            AgentProviderRow claude = settings.ProviderRows.Single(row => row.Id == "claude");
            Assert.Multiple(() =>
            {
                // A path the user chose that is not there is reported as missing, not as something to install.
                Assert.That(claude.StateLabel, Is.EqualTo(SettingsStrings.AiAgents_RuntimeNotFound));
                Assert.That(claude.Detail, Is.EqualTo(missing));
                Assert.That(claude.HasInstallCommand, Is.False);
            });

            FAMenuFlyout menu = OpenRowMenu(page, "claude");
            HeadlessCapture.SaveIfRequested(window, "ai-agent-settings", "provider-menu");
            Assert.That(VisibleItems(menu), Is.EqualTo(new[]
            {
                SettingsStrings.AiAgents_RuntimeChooseExecutable, SettingsStrings.AiAgents_RuntimeUseDetectedExecutable
            }));
            ClickMenuItem(menu, SettingsStrings.AiAgents_RuntimeUseDetectedExecutable);
            await settings.PendingProbe;
            HeadlessTestHelpers.Render(3);

            Assert.Multiple(() =>
            {
                Assert.That(config.ClaudeCodeExecutablePath.Value, Is.Empty);
                Assert.That(claude.HasExecutableOverride, Is.False);
                Assert.That(claude.StateLabel, Is.Not.EqualTo(SettingsStrings.AiAgents_RuntimeNotFound));
            });
            menu = OpenRowMenu(page, "claude");
            Assert.That(VisibleItems(menu), Is.EqualTo(new[] { SettingsStrings.AiAgents_RuntimeChooseExecutable }));
            menu.Hide();
        }
        finally
        {
            window.Close();
        }
    }

