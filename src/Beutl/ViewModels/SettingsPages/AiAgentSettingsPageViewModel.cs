using System.Collections.ObjectModel;
using System.Reactive.Disposables;
using System.Reactive.Linq;
using Beutl.Agents;
using Beutl.AgentToolkit.Installation;
using Beutl.Configuration;
using Beutl.Language;
using Reactive.Bindings;

namespace Beutl.ViewModels.SettingsPages;

public sealed partial class AiAgentSettingsPageViewModel : IDisposable
{
    public const string CustomAgentId = AgentToolkitTarget.CustomAgentId;

    private readonly AiAgentConfig _config;
    private readonly CompositeDisposable _disposables = [];

    // refreshAgentProviders has the open Agent tabs probe their providers again when the page rechecks its own.
    public AiAgentSettingsPageViewModel(AiAgentConfig config, Action? refreshAgentProviders = null)
        : this(config, refreshAgentProviders, probesProviders: true)
    {
    }

    // probesProviders is false for the settings of another environment (#5192): its providers are not this PC's CLIs,
    // so none is probed here. The Settings dialog hides what the page has for installing and for this PC's providers.
    internal AiAgentSettingsPageViewModel(
        AiAgentConfig config, Action? refreshAgentProviders, bool probesProviders, AgentRuntimeManager? runtime = null,
        AgentToolkitInstallationManager? installations = null)
    {
        _config = config;
        (string mcpCommand, string mcpArguments) = GetMcpServerText(config);

        AgentChoices =
        [
            .. AgentCatalog.Agents.Select(a => new AgentChoiceItem(a.Id, a.DisplayName, a)),
            new AgentChoiceItem(CustomAgentId, SettingsStrings.AiAgents_Agent_Custom, null),
        ];
        ScopeChoices =
        [
            new InstallScopeItem(AgentInstallScope.Global, SettingsStrings.AiAgents_Scope_Global,
                SettingsStrings.AiAgents_Scope_Global_Description),
            new InstallScopeItem(AgentInstallScope.Project, SettingsStrings.AiAgents_Scope_Project,
                SettingsStrings.AiAgents_Scope_Project_Description),
        ];

        AgentChoiceItem initialAgent = AgentChoices.FirstOrDefault(a => a.Id == _config.AgentId.Value)
                                       ?? AgentChoices[0];
        InstallScopeItem initialScope = ScopeChoices.FirstOrDefault(s => s.Scope.ToString() == _config.InstallScope.Value)
                                        ?? ScopeChoices[0];

        SelectedAgent = new ReactivePropertySlim<AgentChoiceItem>(initialAgent).DisposeWith(_disposables);
        SelectedScope = new ReactivePropertySlim<InstallScopeItem>(initialScope).DisposeWith(_disposables);
        ProjectRoot = new ReactivePropertySlim<string>(_config.ProjectRoot.Value).DisposeWith(_disposables);
        SkillsDirectory = new ReactivePropertySlim<string>(_config.SkillsDirectory.Value).DisposeWith(_disposables);
        SubagentsDirectory = new ReactivePropertySlim<string>(_config.SubagentsDirectory.Value).DisposeWith(_disposables);
        McpConfigFileName = new ReactivePropertySlim<string>(_config.McpConfigFileName.Value).DisposeWith(_disposables);
        McpServersPropertyName = new ReactivePropertySlim<string>(_config.McpServersPropertyName.Value).DisposeWith(_disposables);
        McpCommand = new ReactivePropertySlim<string>(mcpCommand).DisposeWith(_disposables);
        McpArguments = new ReactivePropertySlim<string>(mcpArguments).DisposeWith(_disposables);
        InstallSkills = new ReactivePropertySlim<bool>(_config.InstallSkills.Value).DisposeWith(_disposables);
        InstallSubagents = new ReactivePropertySlim<bool>(_config.InstallSubagents.Value).DisposeWith(_disposables);
        InstallMcp = new ReactivePropertySlim<bool>(_config.InstallMcp.Value).DisposeWith(_disposables);
        FollowLiveMcpEdits = new ReactivePropertySlim<bool>(_config.FollowLiveMcpEdits.Value).DisposeWith(_disposables);
        EnableFilmCraftSkill = new ReactivePropertySlim<bool>(_config.EnableFilmCraftSkill.Value).DisposeWith(_disposables);
        IsScopeSelectable = new ReactivePropertySlim<bool>().DisposeWith(_disposables);
        IsProjectFolderVisible = new ReactivePropertySlim<bool>().DisposeWith(_disposables);
        CanInstallSubagents = new ReactivePropertySlim<bool>().DisposeWith(_disposables);
        CanInstallMcp = new ReactivePropertySlim<bool>().DisposeWith(_disposables);
        CanInstallMcpServer = new ReactivePropertySlim<bool>().DisposeWith(_disposables);
        CanCustomizeMcpConfig = new ReactivePropertySlim<bool>().DisposeWith(_disposables);
        McpUnavailableMessage = new ReactivePropertySlim<string>().DisposeWith(_disposables);
        IsMcpCommandMissing = new ReactivePropertySlim<bool>().DisposeWith(_disposables);
        ResolvedSkillsPath = new ReactivePropertySlim<string>().DisposeWith(_disposables);
        ResolvedSubagentsPath = new ReactivePropertySlim<string>().DisposeWith(_disposables);
        ResolvedMcpConfigPath = new ReactivePropertySlim<string>().DisposeWith(_disposables);
        McpDestination = new ReactivePropertySlim<string>().DisposeWith(_disposables);
        Status = new ReactivePropertySlim<string>().DisposeWith(_disposables);
        ManualMcpSnippet = new ReactivePropertySlim<string>("").DisposeWith(_disposables);
        IsInstalling = new ReactivePropertySlim<bool>().DisposeWith(_disposables);
        HasInstalledFiles = new ReactivePropertySlim<bool>().DisposeWith(_disposables);

        RuntimeSettings = new AiAgentRuntimeSettingsViewModel(config, refreshAgentProviders, probesProviders, runtime)
            .DisposeWith(_disposables);
        _installations = installations
                         ?? ExternalAgentInstallations.Create(config, RuntimeSettings.Locator, command => RunMcpCli(command));

        RecomputeTargets();
        SubscribeRecompute();
        PersistOnChange();

        Install = new AsyncReactiveCommand()
            .WithSubscribe(InstallAsync)
            .DisposeWith(_disposables);
        ExternalAgentsStatus = new ReactivePropertySlim<string>("").DisposeWith(_disposables);
        HasSeveralUpdates = new ReactivePropertySlim<bool>().DisposeWith(_disposables);
        _listsExternalAgents = probesProviders;
        RuntimeSettings.FoundAgents.Subscribe(_ => ApplyExternalAgents()).DisposeWith(_disposables);
        _ = RefreshExternalAgentsAsync();
    }

    public AiAgentRuntimeSettingsViewModel RuntimeSettings { get; }

    public IReadOnlyList<AgentChoiceItem> AgentChoices { get; }

    public IReadOnlyList<InstallScopeItem> ScopeChoices { get; }

    public ReactivePropertySlim<AgentChoiceItem> SelectedAgent { get; }

    public ReactivePropertySlim<InstallScopeItem> SelectedScope { get; }

    public ReactivePropertySlim<string> ProjectRoot { get; }

    public ReactivePropertySlim<string> SkillsDirectory { get; }

    public ReactivePropertySlim<string> SubagentsDirectory { get; }

    public ReactivePropertySlim<string> McpConfigFileName { get; }

    public ReactivePropertySlim<string> McpServersPropertyName { get; }

    public ReactivePropertySlim<string> McpCommand { get; }

    public ReactivePropertySlim<string> McpArguments { get; }

    public ReactivePropertySlim<bool> InstallSkills { get; }

    public ReactivePropertySlim<bool> InstallSubagents { get; }

    public ReactivePropertySlim<bool> InstallMcp { get; }

    public ReactivePropertySlim<bool> FollowLiveMcpEdits { get; }

    // Offers the film-craft skill in the Agent tab, and has an install write it and name it to the MCP server.
    public ReactivePropertySlim<bool> EnableFilmCraftSkill { get; }

    public ReactivePropertySlim<bool> IsScopeSelectable { get; }

    public ReactivePropertySlim<bool> IsProjectFolderVisible { get; }

    public ReactivePropertySlim<bool> CanInstallSubagents { get; }

    // The agent's MCP registry can be written (config file) or registered (CLI).
    public ReactivePropertySlim<bool> CanInstallMcp { get; }

    // CanInstallMcp and the server binary was found (or a command was entered under Advanced).
    public ReactivePropertySlim<bool> CanInstallMcpServer { get; }

    public ReactivePropertySlim<bool> CanCustomizeMcpConfig { get; }

    public ReactivePropertySlim<string> McpUnavailableMessage { get; }

    public ReactivePropertySlim<bool> IsMcpCommandMissing { get; }

    public ReactivePropertySlim<string> ResolvedSkillsPath { get; }

    public ReactivePropertySlim<string> ResolvedSubagentsPath { get; }

    // The configuration file, or the command for an agent whose CLI registers the server.
    public ReactivePropertySlim<string> ResolvedMcpConfigPath { get; }

    // The same in a few words, where the command does not fit.
    public ReactivePropertySlim<string> McpDestination { get; }

    public ReactivePropertySlim<string> Status { get; }

    // The MCP entry to add by hand when the agent's JSON configuration has comments, which Beutl does not
    // rewrite; empty otherwise.
    public ReactivePropertySlim<string> ManualMcpSnippet { get; }

    public ReactivePropertySlim<bool> IsInstalling { get; }

    public ReactivePropertySlim<bool> HasInstalledFiles { get; }

    public ObservableCollection<string> InstalledFiles { get; } = [];

    public AsyncReactiveCommand Install { get; }

    private AgentToolkitTarget Resolve() => _installations.Resolve(
        SelectedAgent.Value.Id, SelectedScope.Value.Scope, ProjectRoot.Value,
        new AgentToolkitOverrides(SkillsDirectory.Value, SubagentsDirectory.Value, McpConfigFileName.Value, McpServersPropertyName.Value));

    // The optional skills the settings turn on (AgentToolkitOptionalGroups): an install writes them with the other
    // skills and names them to the MCP server.
    private IReadOnlySet<string> OptionalSkillGroups() => AgentToolkitOptionalGroups.FromConfig(_config);

    // Null when no server was found next to the app and no command was entered under Advanced.
    private AgentToolkitMcpServerCommand? McpServer => ParseMcpServer(McpCommand.Value, McpArguments.Value);

    // The same server, for an update that does not come from the page.
    internal static AgentToolkitMcpServerCommand? FindMcpServer(AiAgentConfig config)
    {
        (string command, string arguments) = GetMcpServerText(config);
        return ParseMcpServer(command, arguments);
    }

    // What was entered goes before the server found next to the app.
    private static (string Command, string Arguments) GetMcpServerText(AiAgentConfig config)
    {
