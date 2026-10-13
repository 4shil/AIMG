using System.Collections.ObjectModel;
using System.Text.Json;
using System.Text.Json.Nodes;
using Avalonia.Threading;
using Beutl.Agents;
using Beutl.Logging;
using Beutl.ProjectSystem;
using FluentIcons.Common;
using Microsoft.Extensions.Logging;
using Reactive.Bindings;

namespace Beutl.Editor.Components.AgentTab.ViewModels;

internal sealed partial class AgentTabViewModel : AgentBindable, IToolContext
{
    private static readonly ILogger s_logger = Log.CreateLogger<AgentTabViewModel>();
    private readonly IAgentWorkspaceHost _host;
    private readonly IEditorContext _editor;
    private readonly string _projectPath;
    private readonly AgentProjectThreadSessions _sessions;
    private readonly CancellationTokenSource _lifetime = new();
    private readonly CompositeDisposable _subscriptions = [];
    private readonly ObservableCollection<AgentThreadMetadata> _threads = [];
    private readonly ObservableCollection<AgentAttachment> _attachments = [];
    private string? _sceneName;
    private AgentProviderChoice[] _detectedProviders = [];
    private AgentThreadMetadata? _selectedThread;
    private AgentPermissionChoiceItem _permissionMode;
    private Guid? _restoredThreadId;
    private bool _restoreNewThread;
    private string? _restoredNewThreadDraftKey;
    private string? _newThreadDraftKey;
    private Task? _initialization;
    private AgentThreadController? _controller;
    private TaskCompletionSource? _managementCompletion;
    private bool _disposed;

    public AgentTabViewModel(IAgentWorkspaceHost host, IEditorContext editor, string projectPath)
    {
        _host = host;
        _editor = editor;
        _sessions = host.ThreadSessions.ForProject(projectPath);
        _sessions.AttachEditor(editor);
        _projectPath = _sessions.ProjectPath;
        _permissionMode = PermissionModes.First(item => item.Mode == host.DefaultPermissionMode);
        var scene = editor.Object as Scene;
        _sceneName = scene?.Name.Value;
        scene?.Name.GetObservable().Subscribe(name => Post(() =>
        {
            _sceneName = name;
            Notify(nameof(SceneContextTooltip));
        })).DisposeWith(_subscriptions);
        Threads = new ReadOnlyObservableCollection<AgentThreadMetadata>(_threads);
        Attachments = new ReadOnlyObservableCollection<AgentAttachment>(_attachments);
        Notes = new ReadOnlyObservableCollection<AgentReviewNoteItem>(_notes);
        Timeline = new ReadOnlyObservableCollection<AgentTimelineItemViewModel>(_timeline);
        _sessions.StateChanged += OnThreadStateChanged;
        _sessions.MetadataChanged += OnThreadMetadataChanged;
        _sessions.ActivityChanged += OnThreadActivityChanged;
        _sessions.ActivityNotified += OnActivityNotified;
        _sessions.DraftChanged += OnDraftChanged;
        _sessions.FlushingDrafts += FlushDraft;
        _draftTimer.Tick += OnDraftTimerTick;
        _providerProbe.DisposeWith(_subscriptions);
        host.RuntimeSettingsChanged += OnRuntimeSettingsChanged;
        host.Runtime.ComposerSuggestionsChanged += OnComposerSuggestionsChanged;
        host.Runtime.UsageLimitsChanged += OnUsageLimitsChanged;
        host.ThreadSessions.UsageNoticeClosed += UpdateUsage;
        host.Runtime.NodeStatusChanged += OnNodeStatusChanged;
        _usageTimer.Tick += (_, _) => UpdateUsage();
        Disposable.Create(() => host.RuntimeSettingsChanged -= OnRuntimeSettingsChanged).DisposeWith(_subscriptions);
        Disposable.Create(() => host.Runtime.ComposerSuggestionsChanged -= OnComposerSuggestionsChanged).DisposeWith(_subscriptions);
        Disposable.Create(() => host.Runtime.UsageLimitsChanged -= OnUsageLimitsChanged).DisposeWith(_subscriptions);
        Disposable.Create(() => host.ThreadSessions.UsageNoticeClosed -= UpdateUsage).DisposeWith(_subscriptions);
        Disposable.Create(() => host.Runtime.NodeStatusChanged -= OnNodeStatusChanged).DisposeWith(_subscriptions);
        UpdateNodeNotice();
        host.FollowLiveMcpEdits.GetObservable().Subscribe(_ => Post(() => Notify(nameof(FollowLiveMcpEdits)))).DisposeWith(_subscriptions);
        IsSelected.Subscribe(OnTabSelectionChanged).DisposeWith(_subscriptions);
        IsSelected.Skip(1).Subscribe(_ => UpdateReviewSession()).DisposeWith(_subscriptions);
        host.TurnHistoryChanged += OnTurnHistoryChanged;
        Disposable.Create(() => host.TurnHistoryChanged -= OnTurnHistoryChanged).DisposeWith(_subscriptions);
        host.RunningOutputs.Subscribe(_ => Post(UpdateExports)).DisposeWith(_subscriptions);
    }

    public ToolTabExtension Extension => AgentTabExtension.Instance;
    public IReactiveProperty<bool> IsSelected { get; } = new ReactivePropertySlim<bool>();
    public IReadOnlyReactiveProperty<string> Header => _header;
    public ReadOnlyObservableCollection<AgentThreadMetadata> Threads { get; }
    public ReadOnlyObservableCollection<AgentTimelineItemViewModel> Timeline { get; }
    public ReadOnlyObservableCollection<AgentAttachment> Attachments { get; }
    public string SceneContextTooltip => string.IsNullOrWhiteSpace(_sceneName)
        ? AgentStrings.SceneContextTooltip
        : $"{_sceneName} · {AgentStrings.SceneContextTooltip}";

    public IReadOnlyList<AgentPermissionChoiceItem> PermissionModes { get; } = AgentPermissionChoiceItem.CreateAll();

    public IReadOnlyList<AgentStarterPrompt> StarterPrompts { get; } =
    [
        new(AgentStrings.StarterReviewFrame, AgentStrings.StarterReviewFramePrompt, Icon.Image),
        new(AgentStrings.StarterSuggestCuts, AgentStrings.StarterSuggestCutsPrompt, Icon.Cut),
        new(AgentStrings.StarterRefineTitle, AgentStrings.StarterRefineTitlePrompt, Icon.TextEditStyle)
    ];

    public AgentThreadMetadata? SelectedThread => _selectedThread;
    public Guid? SelectedThreadId => _selectedThread?.Id;
    public string ThreadTitle => _selectedThread?.Title ?? AgentStrings.NewThread;

    public IReadOnlyList<AgentProviderChoice> Providers
    {
        get;
        private set => Set(ref field, value);
    } = [];

    public AgentProviderChoice? SelectedProvider
    {
        get;
        private set
        {
            if (!Set(ref field, value))
                return;
            Notify(
                nameof(CanSend),
                nameof(CanRegenerateTitle),
                nameof(ProviderName),
                nameof(ProviderStatusLabel),
                nameof(ModelPickerTooltip));
            UpdateDiagnostic();
            ResetComposerSuggestions();
            UpdateUsage();
            if (HasPromptContent)
                _ = RequestUsageLimitsAsync();
        }
    }

    // The presets the model picker still offers to set up, with their brand marks.
    public IReadOnlyList<AgentProviderPreset> SetupProviders
    {
        get;
        private set
        {
            if (Set(ref field, value))
                Notify(nameof(HasSetupProviders));
        }
    } = [];

    public bool HasSetupProviders => SetupProviders.Count > 0;

    public string ProviderName => SelectedProvider?.Name ?? AgentStrings.Provider;
    public string ProviderStatusLabel => SelectedProvider is { } provider
        ? $"{provider.Name} · {provider.Availability}" : AgentStrings.NoProvider;

    public AgentPermissionChoiceItem SelectedPermissionMode => _permissionMode;

    public bool FollowLiveMcpEdits
    {
        get => _host.FollowLiveMcpEdits.Value;
        set => _host.FollowLiveMcpEdits.Value = value;
    }

    internal AgentThreadController? Controller => _controller;
    public bool IsRunning => _controller?.IsRunning == true;
    public bool ShowEmptyState => !IsRunning && _timeline.Count == 0;
    public bool CanManage => !_disposed && _managementCompletion is null && !_sessions.Lifetime.IsCancellationRequested;
    public bool CanManageSelected => CanManage && _selectedThread is not null;
    public bool CanDeleteSelected => CanManageSelected && _controller?.CanConfigure == true;
    public bool CanConfigure => CanManage && (_controller?.CanConfigure ?? true);
    public bool CanChooseModel => CanConfigure && SelectedProvider is not null;

    public Task InitializeAsync() => _initialization ??= ManageAsync(async ct =>
    {
        var probe = RefreshProvidersAsync();
        var list = _host.Runtime.ListThreadsAsync(_projectPath, ct);
        await Task.WhenAll(probe, list);

        var threads = await list;
        var thread = _restoreNewThread ? null
            : threads.FirstOrDefault(thread => thread.Id == _restoredThreadId) ?? threads.FirstOrDefault(thread => !thread.IsArchived);
        ReplaceThreads(threads);
        await LoadThreadAsync(thread, ct);
    });

    private void ReplaceThreads(IReadOnlyList<AgentThreadMetadata> threads)
    {
        _threads.Clear();
        foreach (var thread in threads)
            _threads.Add(thread);
        UpdateThreadRows();
        StartThreadBodySearch();
    }

    public async Task RefreshThreadsAsync()
    {
        if (!CanManage)
            return;
        var ct = _lifetime.Token;
        var previous = _threads.ToArray();
        try
        {
            var threads = await _host.Runtime.ListThreadsAsync(_projectPath, ct);
            if (!CanManage || !_threads.SequenceEqual(previous) || previous.SequenceEqual(threads))
                return;

            var current = threads.FirstOrDefault(thread => thread.Id == _selectedThread?.Id);
            ReplaceThreads(threads);
            if (current?.Id == _selectedThread?.Id)
                ApplyThread(current, preserveDraft: true);
            else
                await ManageAsync(token => LoadThreadAsync(current, token));
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            ReportError(ex);
        }
    }

    public Task NewThreadAsync() => ManageAsync(async ct =>
    {
        await LoadThreadAsync(null, ct);
        ReplaceThreads(await _host.Runtime.ListThreadsAsync(_projectPath, ct));
    });

    internal Task SelectThreadAsync(AgentThreadMetadata thread)
        => ManageAsync(ct => LoadThreadAsync(_threads.FirstOrDefault(item => item.Id == thread.Id) ?? thread, ct, markRead: true));

    private async Task LoadThreadAsync(AgentThreadMetadata? thread, CancellationToken ct, bool sendingDraft = false, bool markRead = false)
    {
        if (_draftLoaded && thread?.Id == _selectedThread?.Id)
        {
            ApplyThread(thread, preserveDraft: true);
            if (thread is not null && (IsInSight || markRead))
                await _sessions.MarkReadAsync(_host.Runtime, thread.Id, ct);
            return;
        }

        if (!sendingDraft)
            await SaveDraftAsync();
        string? claimedNewThreadDraftKey = null;
        string targetDraftKey;
        if (thread is not null)
        {
            targetDraftKey = AgentDraftStore.Key(thread.Id);
        }
        else if (_newThreadDraftKey is not null)
        {
            targetDraftKey = _newThreadDraftKey;
        }
        else
        {
            claimedNewThreadDraftKey = _sessions.ClaimNewThreadDraftKey(this, _restoredNewThreadDraftKey);
            targetDraftKey = claimedNewThreadDraftKey;
        }

        AgentThreadController? controller;
        AgentDraftEntry draft;
        try
        {
            controller = thread is null ? null : _sessions.GetOrCreate(_host, thread.Id);
            if (controller is not null)
                await controller.LoadAsync(thread!, ct);
            draft = await _sessions.LoadDraftByKeyAsync(targetDraftKey, ct);
            ct.ThrowIfCancellationRequested();
            if (controller is not null && _sessions.Find(controller.ThreadId) != controller)
                return;
        }
        catch
        {
            if (claimedNewThreadDraftKey is not null)
                _sessions.ReleaseNewThreadDraftKey(claimedNewThreadDraftKey, this);
            throw;
        }

        if (sendingDraft && _newThreadDraftKey is not null)
            await _sessions.SaveDraftByKeyAsync(_newThreadDraftKey, null, this);

        if (claimedNewThreadDraftKey is not null)
        {
            _newThreadDraftKey = claimedNewThreadDraftKey;
            _restoredNewThreadDraftKey = null;
        }

        AttachController(controller);
        ApplyThread(thread is null ? null : _threads.FirstOrDefault(item => item.Id == thread.Id) ?? thread);
        if (Transcript.LimitedTurnId is not null)
            _ = RequestUsageLimitsAsync();
        await RestoreDraftAsync(draft.Draft, ct);
        if (thread is not null && (IsInSight || markRead))
