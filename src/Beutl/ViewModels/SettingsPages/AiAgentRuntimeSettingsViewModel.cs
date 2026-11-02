using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Reactive.Disposables;
using System.Reactive.Linq;
using System.Text.Json;
using Avalonia.Threading;
using Beutl.AgentHost;
using Beutl.Agents;
using Beutl.AgentToolkit.Installation;
using Beutl.Configuration;
using Beutl.Editor.Components.AgentTab.ViewModels;
using Beutl.Language;
using Beutl.Logging;
using Microsoft.Extensions.Logging;
using Reactive.Bindings;

namespace Beutl.ViewModels.SettingsPages;

public sealed class AiAgentRuntimeSettingsViewModel : IDisposable
{
    private static readonly ILogger s_logger = Log.CreateLogger<AiAgentRuntimeSettingsViewModel>();
    private readonly AiAgentConfig _config;
    private readonly CompositeDisposable _disposables = [];
    private readonly SerialDisposable _probe = new();
    private readonly Action? _refreshAgentProviders;
    private readonly bool _probesProviders;
    private bool _hasProbed;
    private IReadOnlyDictionary<string, AgentProviderStatus> _providerStatuses = new Dictionary<string, AgentProviderStatus>();
    private IReadOnlySet<string> _availableProviders = new HashSet<string>();
    private IReadOnlySet<string> _signedOutProviders = new HashSet<string>();
    private IReadOnlyList<AgentProviderDescriptor> _providers = [];
    private IReadOnlyList<AgentProviderPreset> _availablePresets = [];

    // probesProviders is false for the settings of another environment (#5192), whose CLIs are not this PC's: nothing
    // is looked for or started here, and the open Agent tabs are left alone. runtime has the models of the providers.
    internal AiAgentRuntimeSettingsViewModel(
        AiAgentConfig config, Action? refreshAgentProviders = null, bool probesProviders = true,
        AgentRuntimeManager? runtime = null)
    {
        _config = config;
        _refreshAgentProviders = probesProviders ? refreshAgentProviders : null;
        _probesProviders = probesProviders;
        _probe.DisposeWith(_disposables);
        DefaultModel = new AgentDefaultModelViewModel(config, probesProviders ? runtime : null).DisposeWith(_disposables);
        ClaudeCodeExecutablePath = BindText(config.ClaudeCodeExecutablePath);
        CodexExecutablePath = BindText(config.CodexExecutablePath);
        DefaultPermission = BindChoice(ReadDefaultPermission(), value => config.DefaultPermissionMode.Value = value.Mode.ToString());
        SendAction = BindChoice(ReadSendAction(), value => config.SteerOnSend.Value = value.Steer);
        ComposerSendKey = BindChoice(ReadComposerSendKey(), value => config.ComposerSendKey.Value = value.Key);
        ClaudeCodeStatus = new ReactivePropertySlim<string>().DisposeWith(_disposables);
        CodexStatus = new ReactivePropertySlim<string>().DisposeWith(_disposables);
        CustomProviders = new ReactivePropertySlim<IReadOnlyList<AgentCustomProviderItem>>([]).DisposeWith(_disposables);
        ProviderPresets = new ReactivePropertySlim<IReadOnlyList<AgentProviderPresetItem>>([]).DisposeWith(_disposables);
        ProviderRows = [];
        InstallableProviderRows = [];
        FoundAgents = new ReactivePropertySlim<IReadOnlySet<string>>(new HashSet<string>()).DisposeWith(_disposables);
        CustomProvidersError = new ReactivePropertySlim<string>("").DisposeWith(_disposables);
        NewProvider = new AgentProviderForm();
        AddProvider = new ReactiveCommand().WithSubscribe(AddCustomProvider).DisposeWith(_disposables);
        RecheckProviders = new ReactiveCommand().WithSubscribe(Recheck).DisposeWith(_disposables);
        IsProbing = new ReactivePropertySlim<bool>().DisposeWith(_disposables);

        ReloadProviders();
        config.PropertyChanged += OnConfigPropertyChanged;
        Disposable.Create(() => config.PropertyChanged -= OnConfigPropertyChanged).DisposeWith(_disposables);
    }

    // Finds the CLIs of the providers, and has read the login shell's PATH once it has looked for one.
    internal AgentBinaryLocator Locator { get; } = new();
    internal IReadOnlyList<AgentPermissionChoiceItem> PermissionChoices { get; } = AgentPermissionChoiceItem.CreateAll();
    internal ReactivePropertySlim<AgentPermissionChoiceItem?> DefaultPermission { get; }
    // The provider, the model and the reasoning effort of new threads.
    internal AgentDefaultModelViewModel DefaultModel { get; }
    public IReadOnlyList<AgentRuntimeSendOption> SendActions { get; } =
    [
        new(false, AgentStrings.QueueMessage, SettingsStrings.AiAgents_SendWhileRunning_Queue),
        new(true, AgentStrings.SteerNow, SettingsStrings.AiAgents_SendWhileRunning_Steer)
    ];
    public ReactivePropertySlim<AgentRuntimeSendOption?> SendAction { get; }
    public IReadOnlyList<AgentComposerSendKeyOption> ComposerSendKeys { get; } =
    [
        new(AgentComposerSendKey.Enter, SettingsStrings.AiAgents_RuntimeComposerSendKeyEnter,
            SettingsStrings.AiAgents_SendKey_EnterDescription),
        new(AgentComposerSendKey.CtrlEnter, OperatingSystem.IsMacOS()
            ? SettingsStrings.AiAgents_RuntimeComposerSendKeyCommandEnter
            : SettingsStrings.AiAgents_RuntimeComposerSendKeyCtrlEnter,
            SettingsStrings.AiAgents_SendKey_CommandDescription)
    ];
    public ReactivePropertySlim<AgentComposerSendKeyOption?> ComposerSendKey { get; }
    public IProperty<bool> SuggestNextMessage => _config.SuggestNextMessage;
    public IProperty<bool> EnableNotifications => _config.EnableNotifications;
    public IProperty<bool> EnableNotificationSound => _config.EnableNotificationSound;
    public ReactivePropertySlim<string> ClaudeCodeExecutablePath { get; }
    public ReactivePropertySlim<string> CodexExecutablePath { get; }
    public ReactivePropertySlim<string> ClaudeCodeStatus { get; }
    public ReactivePropertySlim<string> CodexStatus { get; }
    public ReactivePropertySlim<IReadOnlyList<AgentCustomProviderItem>> CustomProviders { get; }
    public ReactivePropertySlim<IReadOnlyList<AgentProviderPresetItem>> ProviderPresets { get; }
    // The providers this PC can use or the user added; the presets whose CLI is not found yet are in
    // InstallableProviderRows, which the page keeps under adding a provider.
    public ObservableCollection<AgentProviderRow> ProviderRows { get; }
    public ObservableCollection<AgentProviderRow> InstallableProviderRows { get; }
    // The agents whose CLI is on this PC, by the ID of their provider or preset, whatever ID the user's own provider has.
    public ReactivePropertySlim<IReadOnlySet<string>> FoundAgents { get; }
    public ReactivePropertySlim<string> CustomProvidersError { get; }
    public AgentProviderForm NewProvider { get; }
    public ReactiveCommand AddProvider { get; }
    public ReactiveCommand RecheckProviders { get; }
    public ReactivePropertySlim<bool> IsProbing { get; }
    internal Task PendingProbe { get; private set; } = Task.CompletedTask;

    private ReactivePropertySlim<string> BindText(IProperty<string> setting)
    {
        var input = new ReactivePropertySlim<string>(setting.Value ?? "").DisposeWith(_disposables);
        input.Skip(1).Subscribe(value => setting.Value = value ?? "").DisposeWith(_disposables);
        setting.GetObservable().Skip(1).Subscribe(value => input.Value = value ?? "").DisposeWith(_disposables);
        return input;
    }

    private ReactivePropertySlim<TOption?> BindChoice<TOption>(TOption initial, Action<TOption> write)
        where TOption : class
    {
        var choice = new ReactivePropertySlim<TOption?>(initial).DisposeWith(_disposables);
        choice.Skip(1).OfType<TOption>().Subscribe(write).DisposeWith(_disposables);
        return choice;
    }

    private void OnConfigPropertyChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (!Dispatcher.UIThread.CheckAccess())
        {
            Dispatcher.UIThread.Post(() => OnConfigPropertyChanged(sender, args));
            return;
        }
        if (_disposables.IsDisposed)
            return;

        switch (args.PropertyName)
        {
            case nameof(AiAgentConfig.DefaultPermissionMode):
                DefaultPermission.Value = ReadDefaultPermission();
                break;
            case nameof(AiAgentConfig.SteerOnSend):
                SendAction.Value = ReadSendAction();
                break;
            case nameof(AiAgentConfig.ComposerSendKey):
                ComposerSendKey.Value = ReadComposerSendKey();
                break;
            case nameof(AiAgentConfig.ClaudeCodeExecutablePath):
            case nameof(AiAgentConfig.CodexExecutablePath):
            case nameof(AiAgentConfig.CustomRuntimeProvidersJson):
                ReloadProviders();
                break;
        }
    }

    // Recheck reads the login shell's PATH again, for a CLI installed since this page probed.
    private void Recheck()
    {
        if (!_probesProviders)
            return;

        Locator.RefreshSearchPath();
        ReloadProviders();
        _refreshAgentProviders?.Invoke();
    }

    private AgentPermissionChoiceItem ReadDefaultPermission()
    {
        var mode = AgentRuntimeConfiguration.ParsePermissionMode(_config.DefaultPermissionMode.Value);
        return PermissionChoices.First(option => option.Mode == mode);
    }

    private AgentRuntimeSendOption ReadSendAction() => SendActions.First(option => option.Steer == _config.SteerOnSend.Value);

    private AgentComposerSendKeyOption ReadComposerSendKey() =>
        ComposerSendKeys.FirstOrDefault(option => option.Key == _config.ComposerSendKey.Value) ?? ComposerSendKeys[0];

    private bool TryReadCustomProviders(out IReadOnlyList<AgentCustomProviderConfig?> providers)
    {
        try
        {
            providers = AgentRuntimeConfiguration.ReadCustomProviders(_config.CustomRuntimeProvidersJson.Value);
            CustomProvidersError.Value = "";
            return true;
        }
        catch (JsonException)
        {
            providers = [];
            CustomProvidersError.Value = SettingsStrings.AiAgents_RuntimeInvalidProviders;
            return false;
        }
    }

    private void ReloadProviders()
    {
        TryReadCustomProviders(out var customProviders);
        _providers = AgentRuntimeConfiguration.GetProviders(_config, customProviders);
        // A provider added by hand still hides its preset when its command is the preset's.
        _availablePresets = AgentProviderPresets.Unconfigured(_providers.Skip(2));

        ApplyProviderLists();
        if (!_hasProbed)
        {
            _ = DefaultModel.SetProvidersAsync(
                [.. _providers.Select(provider => new AgentProviderChoice(provider, false, null, null))], isProbed: false);
        }

        if (_probesProviders)
        {
            PendingProbe = ProbeProvidersAsync(
                [.. _providers, .. _availablePresets.Select(preset => preset.ToDescriptor())]);
        }
    }

    private async Task ProbeProvidersAsync(IReadOnlyList<AgentProviderDescriptor> providers)
    {
        var cancellation = new CancellationDisposable();
        var ct = cancellation.Token;
        _probe.Disposable = cancellation;
        // A probe again keeps what the last one found until it has news, so the rows neither blink nor change height.
        var checking = new AgentProviderStatus(AgentProviderState.Checking, SettingsStrings.AiAgents_RuntimeChecking);
        SetProviderStatuses(providers, provider => _providerStatuses.GetValueOrDefault(provider.Id) ?? checking);
        IsProbing.Value = true;
        try
        {
            var probes = await Task.Run(() => Task.WhenAll(providers.Select(provider => Locator.ProbeAsync(provider, ct))), ct);
            if (ct.IsCancellationRequested)
                return;

            SetProviderStatuses(probes);
            // The CLIs are started again for this, so the rows do not wait for it, and keep the last answer until then.
            var signedOut = await Task.Run(() => FindSignedOutAsync(probes, ct), ct);
            if (!ct.IsCancellationRequested && !signedOut.SetEquals(_signedOutProviders))
            {
                _signedOutProviders = signedOut;
                SetProviderStatuses(probes);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            if (ct.IsCancellationRequested)
                return;
            s_logger.LogWarning(ex, "Could not locate agent runtime executables.");
            var failed = new AgentProviderStatus(AgentProviderState.Failed, SettingsStrings.AiAgents_RuntimeProbeFailed);
            SetProviderStatuses(providers, _ => failed);
        }
        finally
        {
            if (!ct.IsCancellationRequested)
                IsProbing.Value = false;
        }
    }

    // Only the built-in CLIs say whether they are signed in. One too old to run is updated first.
    private async Task<IReadOnlySet<string>> FindSignedOutAsync(IEnumerable<AgentProviderProbeResult> probes, CancellationToken ct)
    {
        (string Id, bool? IsSignedIn)[] answers = await Task.WhenAll(probes
            .Where(probe => probe is { IsAvailable: true, IsOutdated: false })
            .Select(async probe => (probe.Provider.Id, await Locator.CheckAuthenticationAsync(probe, ct).ConfigureAwait(false))));
        return answers.Where(answer => answer.IsSignedIn == false).Select(answer => answer.Id).ToHashSet(StringComparer.Ordinal);
    }

    private void SetProviderStatuses(IReadOnlyList<AgentProviderProbeResult> probes)
    {
        _hasProbed = true;
        _providerStatuses = probes.ToDictionary(probe => probe.Provider.Id, ReadProbeStatus, StringComparer.Ordinal);
        _availableProviders = probes.Where(probe => probe.ExecutablePath is not null)
            .Select(probe => probe.Provider.Id)
            .ToHashSet(StringComparer.Ordinal);
        ApplyProviderLists();
        FoundAgents.Value = probes.Where(probe => probe.ExecutablePath is not null)
            .Select(probe => AgentProviderPresets.FindForProvider(probe.Provider)?.Id ?? probe.Provider.Id)
            .ToHashSet(StringComparer.Ordinal);
        Dictionary<string, AgentProviderProbeResult> byId = probes.ToDictionary(probe => probe.Provider.Id, StringComparer.Ordinal);
        _ = DefaultModel.SetProvidersAsync(
            [
                .. _providers.Where(provider => byId.ContainsKey(provider.Id)).Select(provider => new AgentProviderChoice(
                    provider, byId[provider.Id].IsAvailable, byId[provider.Id].CliVersion,
                    AgentDiagnosticClassifier.FromProbe(byId[provider.Id])))
            ],
            isProbed: true);
    }

    private void SetProviderStatuses(
        IEnumerable<AgentProviderDescriptor> providers, Func<AgentProviderDescriptor, AgentProviderStatus> status)
    {
        _providerStatuses = providers.ToDictionary(provider => provider.Id, status, StringComparer.Ordinal);
        ApplyProviderLists();
    }

    // The row shows the state as a badge, so its detail line keeps only what the badge does not say. A state the user
    // ends in a terminal comes with the command for it.
    private AgentProviderStatus ReadProbeStatus(AgentProviderProbeResult probe)
    {
        string text = FormatProbeStatus(probe);
        if (probe.ExecutablePath is not { } path)
            return new(AgentProviderState.NotFound, text);
        if (probe.IsOutdated)
        {
            return new(AgentProviderState.Outdated, text,
                string.Format(SettingsStrings.AiAgents_RuntimeOutdatedDetail, probe.CliVersion, probe.MinimumVersion, path),
                AgentDiagnosticClassifier.FromProbe(probe)?.Command);
        }

        string detail = probe.CliVersion is { } version
            ? string.Format(SettingsStrings.AiAgents_RuntimeAvailableVersion, version, path)
            : path;
        return _signedOutProviders.Contains(probe.Provider.Id)
            ? new(AgentProviderState.SignInRequired, text, detail,
                AgentDiagnosticClassifier.FromFailure("", probe.Provider, AgentDiagnosticKind.AuthRequired).Command)
            : new(AgentProviderState.Installed, text, detail);
    }

    private static string FormatProbeStatus(AgentProviderProbeResult probe)
    {
        if (probe.ExecutablePath is not { } path)
            return SettingsStrings.AiAgents_RuntimeNotFound;
        if (probe.IsOutdated)
            return string.Format(SettingsStrings.AiAgents_RuntimeOutdated, probe.CliVersion, probe.MinimumVersion, path);
        return probe.CliVersion is { } version
            ? string.Format(SettingsStrings.AiAgents_RuntimeAvailableVersion, version, path)
            : string.Format(SettingsStrings.AiAgents_RuntimeAvailable, path);
    }

    private void ApplyProviderLists()
    {
        ClaudeCodeStatus.Value = Status(AgentProviderDescriptor.ClaudeCode.Id);
        CodexStatus.Value = Status(AgentProviderDescriptor.Codex.Id);
        CustomProviders.Value = _providers.Skip(2).Select(provider =>
            new AgentCustomProviderItem(provider.Id, provider.DisplayName, provider.Command,
                provider.Arguments is { Count: > 0 } arguments ? string.Join(Environment.NewLine, arguments) : "",
                Status(provider.Id), provider.Brand))
            .ToArray();
        ProviderPresets.Value = _availablePresets
