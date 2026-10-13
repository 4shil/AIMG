using System.Collections.Concurrent;
using System.Collections.ObjectModel;
using System.Text;
using Avalonia.Threading;
using Beutl.Agents;
using Beutl.Editor.Components.AgentTab.ViewModels;
using Beutl.Logging;
using FluentAvalonia.UI.Controls;
using Microsoft.Extensions.Logging;

namespace Beutl.Editor.Components.AgentTab;

// The project owns this state. Dispatcher affinity serializes changes for all subscribers.
internal sealed partial class AgentThreadController : AgentBindable
{
    private static readonly ILogger s_logger = Log.CreateLogger<AgentThreadController>();
    private readonly IAgentWorkspaceHost _host;
    private readonly AgentProjectThreadSessions _project;
    private readonly ObservableCollection<AgentQueuedMessage> _queue = [];
    // An event without a turn is about what goes on in the background.
    private readonly ConcurrentQueue<(ActiveTurn? Turn, AgentTimelineEvent Entry)> _pendingTimeline = new();
    private readonly AgentThreadTimeline _transcript;
    // Runs while a message waits for its time (AgentQueuedMessage.SendAt). It looks at the clock now and then, as a timer set
    // for that time would stand still while the computer sleeps.
    private readonly DispatcherTimer _schedule = new(DispatcherPriority.Background, Dispatcher.UIThread) { Interval = TimeSpan.FromSeconds(5) };
    private int _drainScheduled;
    private bool _loadingTimeline;
    private bool _restoringTranscript;
    private readonly List<AgentUiSurfaceStateChanged> _pendingSurfaceStates = [];
    private readonly List<AgentTimelineEvent> _pendingBackgroundEvents = [];
    private readonly List<TaskCompletionSource<bool>> _transcriptWaiters = [];
    private Task? _loading;
    private Task? _run;
    private ActiveTurn? _active;
    // What the last message ran with, which the agent goes on with by itself after a command in the background.
    private (AgentProviderDescriptor Provider, object? Scene)? _lastRun;
    private bool _configuring;
    private bool _closed;
    private string _title = AgentStrings.Title;

    public AgentThreadController(IAgentWorkspaceHost host, AgentProjectThreadSessions project, Guid threadId)
    {
        _host = host;
        _project = project;
        _transcript = new AgentThreadTimeline(StopBackgroundTaskAsync, AgentRuntimeManager.GetWorkingDirectory(project.ProjectPath));
        ThreadId = threadId;
        QueuedMessages = new(_queue);
        PendingPermissions = new(_permissions);
        host.Runtime.BackgroundEventReceived += OnBackgroundEvent;
        host.Runtime.ThreadNamed += OnThreadNamed;
        _schedule.Tick += (_, _) => SendScheduled();
    }

    public Guid ThreadId { get; }
    public AgentThreadTimeline Transcript => _transcript;
    public ReadOnlyObservableCollection<AgentTimelineItemViewModel> Timeline => _transcript.Items;
    public ReadOnlyObservableCollection<AgentQueuedMessage> QueuedMessages { get; }
    public IReadOnlyList<string> PromptHistory { get; private set; } = [];
    public Guid? ActiveTurnId => _active?.Id;
    public bool IsRunning => _active is not null;
    public bool IsSteering => _active?.Steering is not null;
    public bool IsStopping => _active?.StopRequested == true;

    // The provider has ended the turn, which the run follows a moment later.
    public bool HasTurnEnded => _active?.Ended == true;
    public bool CanConfigure => !_closed && !_configuring && !IsRunning;
    public bool CanSubmit => !_closed && !_configuring && !_project.Lifetime.IsCancellationRequested;
    public bool CanManageQueue => CanSubmit && !IsSteering;
    public bool HasScheduledMessages => _queue.Any(message => message.SendAt is not null);
    public bool HasBackgroundWork => _host.Runtime.GetBackgroundWork(ThreadId) is not null;
    public string? PredictedMessage => _host.Runtime.GetPredictedMessage(ThreadId);
    public bool IsIdle => _active is null && _run is not { IsCompleted: false } && _queue.Count == 0 && !_configuring && !NeedsAttention
        && !HasBackgroundWork;
    public AgentDiagnostic? Diagnostic { get; private set => Set(ref field, value); }
    // The message that went back to the queue because Node.js, which every agent needs, could not be downloaded.
    public AgentQueuedMessage? MessageWithoutNode { get; private set; }
    public void UpdateTitle(string title) => _title = title;

    private void OnThreadNamed(string projectPath, AgentThreadMetadata thread)
    {
        if (thread.Id != ThreadId)
            return;
        Dispatcher.UIThread.Post(() =>
        {
            if (!_closed)
                _project.PublishMetadata(thread);
        });
    }

    public Task LoadAsync(AgentThreadMetadata thread, CancellationToken cancellationToken)
    {
        if (_loading is null || _loading.IsCanceled || _loading.IsFaulted)
            _loading = LoadCoreAsync(thread);
        return _loading.WaitAsync(cancellationToken);
    }

    private async Task LoadCoreAsync(AgentThreadMetadata thread)
    {
        _loadingTimeline = true;
        try
        {
            UpdateTitle(thread.Title);
            var entries = await _host.Runtime.LoadTimelineAsync(_project.ProjectPath, ThreadId, _project.Lifetime);
            var draft = await _project.LoadDraftAsync(ThreadId, _project.Lifetime);
            _project.Lifetime.ThrowIfCancellationRequested();
            PromptHistory = draft.History;
            if (PromptHistory.Count == 0 && ExtractPromptHistory(entries) is { Count: > 0 } history)
            {
                // A fork has no saved prompt history yet; take it from the copied transcript.
                PromptHistory = history;
                _project.SeedHistory(ThreadId, history);
            }
            IReadOnlyList<AgentTimelineEvent> merged = await Task.Run(
                () => AgentThreadTimeline.MergeAdjacentDeltas(entries), _project.Lifetime);
            _project.Lifetime.ThrowIfCancellationRequested();
            // What goes on now is taken from the runtime, and would be undone by an earlier state that came meanwhile.
            _pendingBackgroundEvents.RemoveAll(static entry => entry is AgentBackgroundWorkChanged);
            _transcript.RestorePrepared(entries, merged, _host.Runtime.GetBackgroundWork(ThreadId));
            if (thread is { RestorePreviousMessages: true, ExternalSessionId: null, ForkFrom: null })
                _transcript.ResetContextUsage();
        }
        finally
        {
            _loadingTimeline = false;
            FlushPendingSurfaceStates();
            FlushPendingBackgroundEvents();
            CompleteTranscriptWaiters();
        }
    }

    private static List<string> ExtractPromptHistory(IReadOnlyList<AgentTimelineEvent> entries)
    {
        var history = new List<string>();
        for (int i = entries.Count - 1; i >= 0 && history.Count < AgentDraftStore.HistoryLimit; i--)
        {
            if (entries[i] is AgentUserMessage user && AgentReviewNoteItem.PromptOf(user.Text, user.Notes) is { } prompt
                && (history.Count == 0 || history[^1] != prompt))
                history.Add(prompt);
        }
        history.Reverse();
        return history;
    }

    public bool TryBeginConfiguration()
    {
        if (!CanConfigure)
            return false;
        _configuring = true;
        PublishState();
        return true;
    }

    public void EndConfiguration()
    {
        _configuring = false;
        PublishState();
        ContinueIfWaiting();
    }

    public async Task<AgentThreadMetadata> SetModelAsync(string? model, string? effort, CancellationToken cancellationToken)
    {
        var (thread, change) = await _host.Runtime.SetModelAsync(_project.ProjectPath, ThreadId, model, effort, cancellationToken);
        if (change is not null)
            _transcript.ApplyEntry(change);
        return thread;
    }

    public async Task<AgentThreadMetadata> SetProviderAsync(
        AgentProviderDescriptor provider, string? model, CancellationToken cancellationToken)
    {
        var (thread, change) = await _host.Runtime.SetProviderAsync(_project.ProjectPath, ThreadId, provider.Id, model, null, cancellationToken);
        if (change is not null)
            _transcript.ApplyEntry(change);
        foreach (var message in _queue)
            message.SetProvider(provider);
        return thread;
    }

    // Keeps the option applied on a card in the thread, so that reopening the thread still shows it. A write failure only
    // loses the persisted copy; the card shows the choice either way.
    public Task RecordSurfaceChoiceAsync(Guid? surfaceTurnId, string toolCallId, string surfaceId, string optionId,
        CancellationToken cancellationToken)
        => RecordSurfaceStateAsync(new AgentUiSurfaceStateChanged(ThreadId, null, DateTimeOffset.UtcNow, surfaceTurnId,
            toolCallId, surfaceId, optionId), cancellationToken);

    // Keeps how the user finished a card's form, with its answers, so that reopening the thread shows them read-only.
    public Task RecordSurfaceFormAsync(AgentSurfaceItem item, AgentUiFormResult result, CancellationToken cancellationToken)
        => RecordSurfaceStateAsync(new AgentUiSurfaceStateChanged(ThreadId, null, DateTimeOffset.UtcNow, item.TurnId,
            item.ToolCallId, item.Surface.SurfaceId, null)
        {
            FormValues = result.Skipped ? null : result.Values,
            FormSkipped = result.Skipped
        }, cancellationToken);

    // Applies a card response recorded by a phone to the open thread, so its cards show the choice or answers now.
    // While the thread loads, the response waits so restoring the stored timeline does not drop it.
    public void ApplySurfaceState(AgentUiSurfaceStateChanged entry)
    {
        Dispatcher.UIThread.VerifyAccess();
        if (_loadingTimeline || _restoringTranscript)
        {
            _pendingSurfaceStates.Add(entry);
            return;
        }
        _transcript.ApplyEntry(entry);
    }

    // Completes once the transcript is loaded and any rewind restoration has finished, so a phone response can be
    // applied and stored after the truncation instead of being buffered only in memory.
    public Task WaitForTranscriptAsync(CancellationToken cancellationToken)
    {
        Dispatcher.UIThread.VerifyAccess();
        if (!_loadingTimeline && !_restoringTranscript)
            return Task.CompletedTask;
        var waiter = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        _transcriptWaiters.Add(waiter);
        return waiter.Task.WaitAsync(cancellationToken);
    }

    private void CompleteTranscriptWaiters()
    {
        if (_transcriptWaiters.Count == 0)
            return;
        TaskCompletionSource<bool>[] waiters = [.. _transcriptWaiters];
        _transcriptWaiters.Clear();
        foreach (TaskCompletionSource<bool> waiter in waiters)
            waiter.TrySetResult(true);
    }

    // A card response that arrived while the transcript was loaded or restored is applied on top of it.
    private void FlushPendingSurfaceStates()
    {
        if (_pendingSurfaceStates.Count == 0)
            return;
        AgentUiSurfaceStateChanged[] pending = [.. _pendingSurfaceStates];
        _pendingSurfaceStates.Clear();
        foreach (AgentUiSurfaceStateChanged pendingState in pending)
            _transcript.ApplyEntry(pendingState);
    }

    private async Task RecordSurfaceStateAsync(AgentUiSurfaceStateChanged entry, CancellationToken cancellationToken)
    {
        try
        {
            await _host.Runtime.RecordUiSurfaceStateAsync(_project.ProjectPath, entry, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException && !Beutl.Utilities.ExceptionHelpers.ContainsFatalFailure(ex))
        {
            s_logger.LogWarning(ex, "Could not save the state of an agent Generative UI card.");
        }
        _transcript.ApplyEntry(entry);
    }

    public async Task<AgentThreadMetadata> ClearContextAsync(CancellationToken cancellationToken)
    {
        var (thread, marker) = await _host.Runtime.ClearContextAsync(_project.ProjectPath, ThreadId, cancellationToken);
        _transcript.ApplyEntry(marker);
        return thread;
    }

    public async Task<AgentThreadMetadata> CompactContextAsync(AgentProviderDescriptor provider, CancellationToken cancellationToken)
    {
        var callbacks = CreateCallbacks(
            entry => Dispatcher.UIThread.Post(() => _transcript.ApplyEntry(entry), DispatcherPriority.Normal));
        try
        {
            return await _host.CompactContextAsync(_project.ProjectPath, ThreadId, provider, callbacks, cancellationToken);
        }
        finally
        {
            await Dispatcher.UIThread.InvokeAsync(static () => { }, DispatcherPriority.Normal);
        }
    }

    // keptEdits is what the turns that are left out edited, as far as the scene still holds it.
    public async Task<AgentThreadMetadata?> ForkThreadAsync(
        Guid? turnId, string title, bool includeTurn, CancellationToken cancellationToken, IReadOnlyList<string>? keptEdits = null)
    {
        if (!TryBeginConfiguration())
            return null;

        try
        {
            var thread = await _host.Runtime.ForkThreadAsync(
                _project.ProjectPath, ThreadId, turnId, title, includeTurn, cancellationToken, keptEdits);
            _project.PublishMetadata(thread);
            return thread;
        }
        finally
        {
            EndConfiguration();
        }
    }

    public async Task RewindTurnAsync(
        Guid turnId, CancellationToken cancellationToken, AgentQueuedMessage? retry = null, IReadOnlyList<string>? keptEdits = null)
    {
        if (!TryBeginConfiguration())
            return;

        _restoringTranscript = true;
        try
        {
            var (thread, entries) = await _host.Runtime.RewindTurnAsync(
                _project.ProjectPath, ThreadId, turnId, cancellationToken, keptEdits);
            // What the agent did by itself after the turn goes with it.
            foreach (Guid removed in Timeline.Select(item => item.TurnId).OfType<Guid>()
                .Except(entries.Select(entry => entry.TurnId).OfType<Guid>()))
                _host.ForgetTurn(removed);
            // It tells what became of the turn that has left.
            Diagnostic = null;
            // The rewind is already on disk. Use the project's lifetime from here, so closing the tab that asked for
            // the rewind cannot leave another tab's shared transcript showing the messages that were removed.
            IReadOnlyList<AgentTimelineEvent> merged = await Task.Run(
                () => AgentThreadTimeline.MergeAdjacentDeltas(entries), _project.Lifetime);
            _project.Lifetime.ThrowIfCancellationRequested();
            _transcript.RestorePrepared(entries, merged);
            if (thread.ForkFrom is null)
                _transcript.ResetContextUsage();
            _project.PublishMetadata(thread);
        }
        finally
        {
            _restoringTranscript = false;
            FlushPendingSurfaceStates();
            FlushPendingBackgroundEvents();
            EndConfiguration();
            CompleteTranscriptWaiters();
        }

        if (retry is not null && !cancellationToken.IsCancellationRequested)
            _ = SubmitAsync(retry);
    }

    public Task SubmitAsync(AgentQueuedMessage message)
    {
        if (!CanSubmit)
            return Task.CompletedTask;
        if (!IsRunning && !message.IsKeptForLater)
            return _run = RunQueueAsync(message);

        _queue.Add(message);
        UpdateQueue();
        return Task.CompletedTask;
    }

    // Sends the first message whose time has come. While a turn runs, the queue goes on with it afterwards.
    internal void SendScheduled()
    {
        if (CanSubmit && !IsRunning && _queue.FirstOrDefault(message => message is { SendAt: not null, IsKeptForLater: false }) is { } due)
            _run = RunQueueAsync(due);
    }

    // The messages stay in the queue, for the user to send.
    public void CancelSchedule()
    {
        foreach (var message in _queue)
            message.SendAt = null;
        UpdateQueue();
    }

    public bool RemoveQueuedMessage(AgentQueuedMessage message)
    {
        if (!CanManageQueue || !_queue.Remove(message))
            return false;
        UpdateQueue();
        return true;
    }

    public void MoveQueuedMessage(AgentQueuedMessage message, int offset)
    {
        int index = _queue.IndexOf(message);
        int next = index + offset;
        if (!CanManageQueue || index < 0 || next < 0 || next >= _queue.Count)
            return;
        _queue.Move(index, next);
        UpdateQueue();
    }

    internal void ResolveQueuedEditors()
    {
        foreach (var message in _queue)
            message.Editor = _project.ResolveEditor(message);
    }

    public async Task SteerAsync(AgentQueuedMessage message)
    {
        if (!CanManageQueue || IsStopping)
            return;
