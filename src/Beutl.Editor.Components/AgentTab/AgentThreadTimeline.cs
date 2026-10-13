using System.Collections.ObjectModel;
using System.Text;
using Beutl.Agents;
using Beutl.Editor.Components.AgentTab.GenerativeUi;
using Beutl.Editor.Components.AgentTab.ViewModels;
using FluentAvalonia.UI.Controls;
using FluentIcons.Common;

namespace Beutl.Editor.Components.AgentTab;

internal sealed partial class AgentThreadTimeline : AgentBindable
{
    private readonly ObservableCollection<AgentTimelineItemViewModel> _timeline = [];
    private readonly Dictionary<(Guid? TurnId, string? ParentId, string? MessageId), AgentAssistantItem> _messages = new();
    private readonly List<AgentAssistantItem> _assistantItems = [];
    private readonly Dictionary<(Guid? TurnId, string ToolCallId), AgentToolItem> _tools = new();
    private readonly Dictionary<(Guid? TurnId, string ToolCallId), AgentSurfaceItem> _surfaces = new();
    private readonly Dictionary<(Guid? TurnId, string ToolCallId), List<AgentToolItem>> _waitingTools = new();
    private readonly Dictionary<Guid, AgentPlanItem> _plans = new();
    private readonly Dictionary<Guid, AgentTurnStatsItem> _turnHeaders = new();
    private readonly Dictionary<Guid, AgentAssistantItem> _replyCandidates = new();
    // The turns that no message began, so there is none to send again.
    private readonly HashSet<Guid> _unaskedTurns = [];
    private readonly Func<AgentToolItem, Task>? _stopWork;
    private readonly string? _projectDirectory;
    private Guid? _stopWorkTurn;
    private AgentUserItem? _sending;
    private int _applying;

    public AgentThreadTimeline(Func<AgentToolItem, Task>? stopWork = null, string? projectDirectory = null)
    {
        _stopWork = stopWork;
        _projectDirectory = projectDirectory;
        Items = new(_timeline);
    }

    public ReadOnlyObservableCollection<AgentTimelineItemViewModel> Items { get; }
    public event Action? TurnLayoutChanged;
    public AgentContextUsage? ContextUsage { get; private set => Set(ref field, value); }
    // The last turn, when a limit of the provider's plan stopped it.
    public Guid? LimitedTurnId { get; private set => Set(ref field, value); }

    public void ResetContextUsage(bool keepWindow = true)
    {
        ContextUsage = new AgentContextUsage(0, keepWindow ? ContextUsage?.ContextWindowTokens : null, 0, 0, 0);
    }

    public void AddInteraction(AgentInteractionItem item) => _timeline.Add(item);

    // Shows the message of a turn that is about to start. The provider echoes it once its session is open, which can take a
    // while, and the item then stands for what it echoes.
    public void ShowSending(AgentTurnRequest request)
    {
        _sending = new AgentUserItem(new AgentUserMessage(request.ThreadId, request.TurnId, DateTimeOffset.UtcNow, request.Text,
            request.Attachments, request.IncludeSceneContext, request.Mentions, request.Notes));
        _timeline.Add(_sending);
    }

    // Takes the message back whose turn did not start.
    public void TakeBackSending()
    {
        if (_sending is not { } sending)
            return;
        _sending = null;
        _timeline.Remove(sending);
        sending.Dispose();
    }

    public void SetStoppableTurn(Guid? turnId)
    {
        if (_stopWorkTurn == turnId)
            return;
        Guid? previous = _stopWorkTurn;
        _stopWorkTurn = turnId;
        foreach (var tool in _tools.Values)
        {
            if (tool.TurnId == previous || tool.TurnId == turnId)
                UpdateStopAction(tool);
        }
    }

    public bool ContainsTool(AgentToolItem tool)
        => _tools.TryGetValue((tool.TurnId, tool.ToolCallId), out var current) && ReferenceEquals(current, tool);

    public void Restore(IReadOnlyList<AgentTimelineEvent> entries)
        => RestorePrepared(entries, MergeAdjacentDeltas(entries));

    // Applies entries that were already merged. The merge only reads the recorded events, so a caller can run
    // MergeAdjacentDeltas off the UI thread and then build the timeline items here, on the thread that owns them.
    // The original entries give an interrupted turn its real last timestamp; the merged run keeps the first one so
    // that its item starts and replays from where it began.
    // work is what still goes on in the background, whose commands have no end in the entries yet.
    internal void RestorePrepared(IReadOnlyList<AgentTimelineEvent> entries, IReadOnlyList<AgentTimelineEvent> mergedEntries,
        AgentBackgroundWorkChanged? work = null)
    {
        Clear();
        SetInBackground(work?.Running);
        var permissions = new Dictionary<string, AgentPermissionRequest>(StringComparer.Ordinal);
        foreach (var entry in mergedEntries)
        {
            switch (entry)
            {
                case AgentPermissionRequested permission:
                    permissions[permission.Request.RequestId] = permission.Request;
                    ClearReplyCandidate(permission);
                    break;
                case AgentPermissionResolved resolution:
                    if (permissions.Remove(resolution.RequestId, out var request) && resolution.WasPresented != false)
                    {
                        var item = new AgentPermissionItem(request);
                        item.Respond(resolution.Decision);
                        _timeline.Add(item);
                    }
                    break;
                case AgentUserQuestionResolved { TurnId: { } turnId } question:
                    _timeline.Add(new AgentQuestionItem(turnId, question.Answered));
                    break;
                default:
                    ApplyEntry(entry);
                    break;
            }
        }
        if (_activityTurn is { } unfinished && entries.LastOrDefault(entry => entry.TurnId == unfinished) is { } last)
        {
            ClearReplyCandidate(last);
            FinishActivity(last);
            FinishTools(unfinished, AgentToolStatus.Cancelled);
            TurnLayoutChanged?.Invoke();
        }

        // A turn the app ended during before later turns ran has no terminal event either.
        foreach (AgentTimelineEvent end in entries
                     .Where(entry => entry.TurnId is { } id && _turnHeaders.TryGetValue(id, out var header) && header.IsRunning)
                     .GroupBy(entry => entry.TurnId).Select(turn => turn.Last()).ToArray())
            FinishActivity(end);
        Guid?[] interrupted = [.. _tools.Values.Where(tool => tool.IsInProgress && !IsInBackground(tool))
            .Select(tool => tool.TurnId).Distinct()];
        foreach (Guid? turnId in interrupted)
            FinishTools(turnId, AgentToolStatus.Cancelled);
        if (interrupted.Length > 0)
            TurnLayoutChanged?.Invoke();
    }

    // Joins each run of adjacent deltas that belong to one message, and leaves the rest as it is.
    internal static IReadOnlyList<AgentTimelineEvent> MergeAdjacentDeltas(IReadOnlyList<AgentTimelineEvent> entries)
    {
        List<AgentTimelineEvent>? merged = null;
        for (int i = 0; i < entries.Count; i++)
        {
            AgentTimelineEvent entry = entries[i];
            if (i + 1 >= entries.Count || !CanMerge(entry, entries[i + 1]))
            {
                merged?.Add(entry);
                continue;
            }

            if (merged is null)
            {
                merged = new List<AgentTimelineEvent>(entries.Count);
                for (int copy = 0; copy < i; copy++)
                    merged.Add(entries[copy]);
            }

            var text = new StringBuilder(DeltaText(entry));
            while (i + 1 < entries.Count && CanMerge(entry, entries[i + 1]))
                text.Append(DeltaText(entries[++i]));
            merged.Add(WithText(entry, text.ToString()));
        }
        return merged ?? entries;
    }

    // Also joins the deltas that arrive in one UI pass: see AgentThreadController.DrainPendingTimeline.
    internal static bool CanMerge(AgentTimelineEvent first, AgentTimelineEvent next) => (first, next) switch
    {
        (AgentReasoningDelta a, AgentReasoningDelta b) =>
            a.ThreadId == b.ThreadId && a.TurnId == b.TurnId && a.ParentToolCallId == b.ParentToolCallId,
        (AgentAssistantTextDelta a, AgentAssistantTextDelta b) =>
            a.ThreadId == b.ThreadId && a.TurnId == b.TurnId
            && a.MessageId == b.MessageId && a.ParentToolCallId == b.ParentToolCallId,
        _ => false
    };

    internal static string DeltaText(AgentTimelineEvent entry) => entry switch
    {
        AgentReasoningDelta reasoning => reasoning.Text,
        AgentAssistantTextDelta delta => delta.Text,
        _ => ""
    };

    internal static AgentTimelineEvent WithText(AgentTimelineEvent entry, string text) => entry switch
    {
        AgentReasoningDelta reasoning => reasoning with { Text = text },
        AgentAssistantTextDelta delta => delta with { Text = text },
        _ => entry
    };

    public void Clear()
    {
        _inBackground.Clear();
        ResetBackgroundWork(null);
        ClearActivity();
        foreach (var tool in _tools.Values)
            tool.Dispose();
        foreach (var user in _timeline.OfType<AgentUserItem>())
            user.Dispose();
        foreach (var assistant in _assistantItems)
            assistant.Dispose();
        _assistantItems.Clear();
        _tools.Clear();
        _surfaces.Clear();
        _waitingTools.Clear();
        _messages.Clear();
        _plans.Clear();
        _turnHeaders.Clear();
        _replyCandidates.Clear();
        _unaskedTurns.Clear();
        _inBackground.Clear();
        _sending = null;
        ContextUsage = null;
        LimitedTurnId = null;
        _timeline.Clear();
    }

    // Whether an entry is being applied. It changes the rows and the activity in steps, which agree on what the agent does
    // only once all are taken, and ActivityRow is then told to have changed.
    internal bool IsApplying => _applying > 0;

    public void ApplyEntry(AgentTimelineEvent entry)
    {
        _applying++;
        try
        {
            Apply(entry);
        }
        finally
        {
            _applying--;
        }

        if (_applying == 0)
            Notify(nameof(ActivityRow));
    }

    private void Apply(AgentTimelineEvent entry)
    {
        // Approval and question cards come from runtime callbacks. The persisted stream also includes automatically decided requests.
        switch (entry)
        {
            case AgentBackgroundWorkChanged work:
                ApplyBackgroundWork(work.Running);
                break;
            case AgentTurnStarted turnStarted:
                LimitedTurnId = null;
                ResetBackgroundWork(turnStarted.TurnId);
                StartActivity(turnStarted);
                if (turnStarted is { IsContinuation: true, TurnId: { } unasked })
                {
                    _unaskedTurns.Add(unasked);
                    _timeline.Add(new AgentTimelineDividerItem(unasked, AgentStrings.ContinuedAfterBackgroundWork, Icon.ArrowForward));
                    AddTurnHeader(unasked, turnStarted.Timestamp, segment: 0);
                }
                break;
            case AgentUserMessage user:
                ResetBackgroundWork(user.TurnId);
                StartActivity(user);
                int segment = 0;
                if (user.TurnId is { } steeredTurn && _turnHeaders.TryGetValue(steeredTurn, out var previous))
                {
                    FinishReasoning(user, null);
                    ClearReplyCandidate(user);
                    if (previous.IsRunning)
                        previous.Finish(user);
                    segment = previous.Segment + 1;
                }
                if (_sending is { } sending && sending.TurnId == user.TurnId && sending.Text == user.Text)
                    _sending = null;
                else
                    _timeline.Add(new AgentUserItem(user));
                if (user.TurnId is { } turnId)
                {
                    _unaskedTurns.Remove(turnId);
                    AddTurnHeader(turnId, segment == 0 ? _activityStartedAt : user.Timestamp, segment);
                }
                break;
            case AgentAssistantTextDelta text:
                RecordResponse(text, text.ParentToolCallId);
                var streaming = GetAssistantItem(text, text.ParentToolCallId, text.MessageId, out var streamParent);
                streaming.Append(text.Text);
                RecordReplyCandidate(text, streaming, streamParent);
                streamParent?.UpdateScopedActivity(text.Text);
