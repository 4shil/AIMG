using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using Beutl.Agents;
using Beutl.Animation;
using Beutl.Editor.Components.AgentTab.GenerativeUi;
using Beutl.Editor.Components.GraphEditorTab.ViewModels;
using Beutl.ProjectSystem;
using Beutl.Services;
using FluentIcons.Common;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Beutl.Editor.Components.AgentTab.ViewModels;

internal sealed partial class AgentTabViewModel
{
    private static readonly AgentThreadTimeline s_emptyTranscript = new();
    private readonly ObservableCollection<AgentTimelineItemViewModel> _timeline = [];
    private readonly Dictionary<AgentTurnStatsItem, AgentTurnWorkItem> _workSections = [];
    private readonly HashSet<(Guid ThreadId, Guid TurnId, int Segment)> _expandedWork = [];
    private readonly AgentLiveStatusItem _liveStatus = new();
    // Whether a row in sight said what the agent does once the transcript had applied its last entry.
    private bool _activityShownByRow;
    public ObservableCollection<AgentTimelineItemViewModel> DisplayTimeline { get; } = [];
    private AgentThreadTimeline Transcript => _controller?.Transcript ?? s_emptyTranscript;

    public AgentBackgroundWorkGroup BackgroundCommands => Transcript.BackgroundCommands;
    public AgentBackgroundWorkGroup Subagents => Transcript.Subagents;
    public bool HasSubagents => Transcript.HasSubagents;
    public bool HasBackgroundWork => Transcript.HasBackgroundWork;
    public string BackgroundWorkCount => Transcript.BackgroundWorkCount;
    public bool IsCompacting => Transcript.IsCompacting;
    // Whether the agent works: it compacts, or it runs and has not ended its turn yet, which the run follows a moment later.
    public bool ShowLiveStatus => IsCompacting || (IsRunning && _controller?.HasTurnEnded != true);
    public bool CanActOnMessages => CanManage && _controller?.CanConfigure == true;
    public AgentPermissionItem? ActivePermission => _controller?.ActivePermission;
    private int ActivePermissionIndex => _controller?.ActivePermissionIndex ?? 0;
    public IReadOnlyList<AgentPermissionItem> PendingPermissions => _controller is { } controller ? controller.PendingPermissions : [];
    public bool HasActivePermission => ActivePermission is not null;
    public bool HasMultiplePermissions => PendingPermissions.Count > 1;
    public string PermissionQueuePosition => string.Format(CultureInfo.CurrentCulture, AgentStrings.ApprovalQueuePosition,
        ActivePermissionIndex + 1, PendingPermissions.Count);
    public bool CanShowPreviousPermission => ActivePermissionIndex > 0;
    public bool CanShowNextPermission => ActivePermissionIndex + 1 < PendingPermissions.Count;
    public AgentQuestionItem? ActiveQuestion => _controller?.ActiveQuestion;
    public bool HasActiveQuestion => ActiveQuestion is not null;
    public bool ShowQuestionCard => !HasActivePermission && HasActiveQuestion;
    public bool ShowComposer => !HasActivePermission && !HasActiveQuestion;

    // What the bottom of the tab shows: a question of the agent's, or the composer.
    public object DeckSubject => (object?)ActivePermission ?? ActiveQuestion ?? (object)this;

    public IReadOnlyList<AgentQueuedMessage> QueuedMessages => _controller is { } controller ? controller.QueuedMessages : [];
    public bool HasQueuedMessages => QueuedMessages.Count > 0;
    public bool CanManageQueue => CanManage && _controller?.CanManageQueue == true;
    public bool CanReorderQueuedMessages => CanManageQueue && QueuedMessages.Count > 1;
    public bool CanPromoteQueuedMessage => CanManageQueue && _controller?.IsStopping == false;
    public bool CanEditQueuedMessage => CanManageQueue && ShowComposer && string.IsNullOrWhiteSpace(Prompt) && _attachments.Count == 0 && !HasNotes;
    public string PromoteQueuedMessageLabel => IsRunning ? AgentStrings.SteerNow : AgentStrings.SendQueuedMessage;

    public void PreviousPermission() => _controller?.NavigatePermission(-1);
    public void NextPermission() => _controller?.NavigatePermission(1);
    public Task PromoteQueuedMessageAsync(AgentQueuedMessage message)
        => CanPromoteQueuedMessage && QueuedMessages.Contains(message) ? _controller!.SteerAsync(message) : Task.CompletedTask;
    public void MoveQueuedMessage(AgentQueuedMessage message, int direction)
    {
        if (CanManageQueue)
            _controller!.MoveQueuedMessage(message, direction);
    }

    public void RemoveQueuedMessage(AgentQueuedMessage message)
    {
        if (CanManageQueue)
            _controller!.RemoveQueuedMessage(message);
    }

    public Task EditQueuedMessageAsync(AgentQueuedMessage message)
    {
        if (!CanEditQueuedMessage || _controller is not { } controller)
            return Task.CompletedTask;
        return ManageAsync(async ct =>
        {
            if (!controller.RemoveQueuedMessage(message))
                return;
            await ApplyComposerDraftAsync(AgentReviewNoteItem.PromptOf(message.Text, message.Notes), message.Mentions,
                message.IncludeSceneContext, message.Attachments, message.Notes, ct);
        });
    }

    // What to ask before going on from a message without the turns after it, or null when they left nothing in a scene.
    internal AgentGoBackMenu? AskToEditFrom(AgentUserItem item)
        => CanActOnMessages && FindEditsFrom(item) is { } edits
            ? new(edits, AgentStrings.EditFromHereRevertingScene, AgentStrings.EditFromHereKeepingScene, Icon.Edit, tellsCount: true,
                revertsScene => EditFromMessageAsync(item, revertsScene)) : null;

    internal AgentGoBackMenu? AskToRetry(AgentAssistantItem item)
        => CanActOnMessages && FindEditsFrom(item) is { } edits
            ? new(edits, AgentStrings.RetryTurnRevertingScene, AgentStrings.RetryTurnKeepingScene, Icon.ArrowSync, tellsCount: edits.TurnCount > 1,
                revertsScene => RetryMessageAsync(item, revertsScene)) : null;

    // The scene edits of the turns that leave the conversation when it goes back to before a message, or to right after its turn.
    private AgentTurnEdits? FindEditsFrom(AgentMessageItem item, bool includeTurn = false)
    {
        var turns = TurnsFrom(item, includeTurn);
        return turns.Length > 0 ? _host.FindTurnEdits(_editor, turns) : null;
    }

    private AgentTurnHistoryRecorded[] TurnsFrom(AgentMessageItem item, bool includeTurn)
    {
        var staying = _timeline.TakeWhile(entry => entry.TurnId != item.TurnId).Select(entry => entry.TurnId).ToHashSet();
        if (includeTurn)
            staying.Add(item.TurnId);
        return [.. _timeline.OfType<AgentHistoryItem>().Where(row => !staying.Contains(row.TurnId)).Select(row => row.Entry)];
    }

    // Undoes the edits of the turns that leave the conversation. Otherwise the agent is told of the ones that stay.
    private async Task<(bool GoesOn, IReadOnlyList<string>? KeptEdits)> LeaveTurnsAsync(
        AgentMessageItem item, bool includeTurn, bool revertsScene, CancellationToken cancellationToken)
    {
        if (!revertsScene)
            return (true, FindEditsFrom(item, includeTurn)?.Changes);
        var revert = await _host.RevertTurnsAsync(
            _editor, TurnsFrom(item, includeTurn).Select(turn => turn.TurnId).OfType<Guid>().ToHashSet(), cancellationToken);
        if (revert.Result != AgentTurnRevertResult.Reverted)
            _editor.GetService<INotificationService>()?.ShowWarning(AgentStrings.Title, DescribeRevert(revert));
        return (revert.Result == AgentTurnRevertResult.Reverted, null);
    }

    public Task ForkFromMessageAsync(AgentMessageItem item)
        => ChangeConversationAsync(item, includeTurn: true, revertsScene: false);

    public Task EditFromMessageAsync(AgentUserItem item, bool revertsScene = false)
        => ChangeConversationAsync(item, includeTurn: false, revertsScene);

    private Task ChangeConversationAsync(AgentMessageItem item, bool includeTurn, bool revertsScene)
    {
        if (!CanActOnMessages || item is AgentAssistantItem { IsFinalTurnResponse: false }
            || item.TurnId is not Guid turnId || !_timeline.Contains(item)
            || _controller is not { } controller || _selectedThread is not { } source)
            return Task.CompletedTask;
        return ManageAsync(async ct =>
        {
            var (goesOn, keptEdits) = await LeaveTurnsAsync(item, includeTurn, revertsScene, ct);
            if (!goesOn)
                return;
            var fork = await controller.ForkThreadAsync(turnId, AgentThreadTitleGenerator.ForkTitle(source.Title), includeTurn, ct, keptEdits);
            if (fork is null)
                return;
            await LoadThreadAsync(fork, ct);
            if (!includeTurn && item is AgentUserItem user)
            {
                var files = (user.Entry.Attachments ?? [])
                    .Select(attachment => new AgentAttachedFile(
                        attachment.Path, attachment.MediaType, attachment.Label, attachment.Detail));
                await ApplyComposerDraftAsync(AgentReviewNoteItem.PromptOf(user.Text, user.Entry.Notes), user.Entry.Mentions,
                    user.Entry.IncludeSceneContext ?? true, files, user.Entry.Notes, ct);
                await SaveDraftAsync();
            }
        });
    }

    public Task RetryMessageAsync(AgentAssistantItem item, bool revertsScene = false)
    {
        if (!CanActOnMessages || !item.IsFinalTurnResponse || item.TurnId is not Guid turnId || !_timeline.Contains(item)
            || _controller is not { } controller || _selectedThread is not { } source || SelectedProvider is not { } provider)
            return Task.CompletedTask;
        var turnUsers = _timeline.OfType<AgentUserItem>().Where(user => user.TurnId == turnId).ToArray();
        if (turnUsers.Length == 0)
            return Task.CompletedTask;
        return ManageAsync(async ct =>
        {
            var (goesOn, keptEdits) = await LeaveTurnsAsync(item, includeTurn: false, revertsScene, ct);
            if (!goesOn)
                return;
            var retry = BuildRetryMessage(provider.Descriptor, turnUsers);
            if (_timeline.OfType<AgentUserItem>().Last().TurnId == turnId)
            {
                await controller.RewindTurnAsync(turnId, ct, retry, keptEdits);
            }
            else if (await controller.ForkThreadAsync(turnId, AgentThreadTitleGenerator.ForkTitle(source.Title), includeTurn: false, ct, keptEdits)
                is { } fork)
            {
                await LoadThreadAsync(fork, ct);
                _ = _controller?.SubmitAsync(retry);
            }
        });
    }

    private AgentQueuedMessage BuildRetryMessage(AgentProviderDescriptor provider, AgentUserItem[] turnUsers)
    {
        if (turnUsers.Length == 1)
        {
            var entry = turnUsers[0].Entry;
            return new AgentQueuedMessage(_editor, provider, entry.Text, entry.IncludeSceneContext ?? true,
                entry.Attachments ?? [], GetInvokedProviderSkills(entry.Text), entry.Mentions, entry.Notes);
        }

        string text = string.Join("\n\n", turnUsers
            .Select(user => user.Entry.Text)
            .Where(value => !string.IsNullOrWhiteSpace(value)));
        if (string.IsNullOrEmpty(text))
            text = turnUsers[0].Entry.Text;

        bool includeSceneContext = turnUsers.Any(user => user.Entry.IncludeSceneContext ?? true);
        AgentUserAttachment[] attachments = [.. turnUsers.SelectMany(user => user.Entry.Attachments ?? [])
            .DistinctBy(attachment => attachment.Path, s_pathComparer)];
        AgentContextMention[] mentions = [.. turnUsers.SelectMany(user => user.Entry.Mentions ?? []).Distinct()];
        AgentReviewNote[] notes = [.. turnUsers.SelectMany(user => user.Entry.Notes ?? [])];

        return new AgentQueuedMessage(_editor, provider, text, includeSceneContext,
            attachments, GetInvokedProviderSkills(text), mentions.Length > 0 ? mentions : null, notes.Length > 0 ? notes : null);
    }

    internal async Task OpenMarkdownLinkAsync(AgentMarkdownLink link)
    {
        if (_disposed) return;
        var ct = _lifetime.Token;
        try
        {
            if (!await _host.TryOpenMarkdownLinkAsync(_editor, _projectPath, link, ct) && !ct.IsCancellationRequested)
                _editor.GetService<INotificationService>()?.ShowWarning(AgentStrings.Title, AgentStrings.LinkUnavailable);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
        }
    }

    internal Task ExecuteSurfaceActionAsync(AgentUiAction action) => ExecuteSurfaceActionAsync(action, accepted: null);

    // Applies an option of an optionGallery card: runs its action and, once the action is accepted, marks the option as
    // chosen. Both promoted and inline cards keep the choice in the thread.
    // Returns once the option is marked or refused, not when a turn its prompt started ends.
    internal Task<bool> ApplySurfaceOptionAsync(
        AgentTimelineItemViewModel? item, AgentUiSurfaceChoices choices, AgentUiOption option, AgentUiAction action)
        => RunMarkedSurfaceActionAsync(action, async () =>
        {
            if (_controller is { } controller)
            {
                if (item is AgentSurfaceItem card && _timeline.Contains(card))
                {
                    await controller.RecordSurfaceChoiceAsync(card.TurnId, card.ToolCallId, card.Surface.SurfaceId,
                        option.Id, _lifetime.Token);
                    return;
                }
                if (item is AgentToolItem { RichSurface: { } surface } tool && controller.Transcript.ContainsTool(tool))
                {
                    await controller.RecordSurfaceChoiceAsync(tool.TurnId, tool.ToolCallId, surface.SurfaceId,
                        option.Id, _lifetime.Token);
                    return;
                }
            }
            choices.Choose(option.Id);
        });

    // Submits or skips the form of a card: sends prompt as the user's next message, refused like any sendPrompt action
    // while the composer holds a draft, and once it is accepted keeps result, in the thread for a promoted card.
    internal Task<bool> CompleteSurfaceFormAsync(
        AgentSurfaceItem? item, AgentUiSurfaceChoices choices, AgentUiFormResult result, string label, string prompt)
        => RunMarkedSurfaceActionAsync(new AgentUiPromptAction(label, prompt), async () =>
        {
            if (item is not null && _controller is { } controller && _timeline.Contains(item))
                await controller.RecordSurfaceFormAsync(item, result, _lifetime.Token);
            else
                choices.CompleteForm(result);
        });

    // Runs action and, once it is accepted, mark. Returns once mark ran or the action was refused, not when a turn its
    // prompt started ends.
    private async Task<bool> RunMarkedSurfaceActionAsync(AgentUiAction action, Func<Task> mark)
    {
        var marked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task<bool> run = ExecuteSurfaceActionAsync(action, async () =>
        {
            await mark();
            marked.TrySetResult();
        });
        if (await Task.WhenAny(marked.Task, run) == run)
            return await run;

        _ = ObserveAsync(run);
        return true;

        static async Task ObserveAsync(Task task)
        {
            try
            {
                await task;
            }
            catch (Exception ex) when (!Beutl.Utilities.ExceptionHelpers.ContainsFatalFailure(ex))
            {
                s_logger.LogWarning(ex, "Could not run the action of an agent Generative UI card.");
            }
        }
    }

    // Returns false when the action was refused. accepted runs after the checks pass and before the action itself, so a
    // prompt that starts a turn does not hold back what accepted records.
    private async Task<bool> ExecuteSurfaceActionAsync(AgentUiAction action, Func<Task>? accepted)
    {
        if (_disposed) return false;
        switch (action)
        {
            case AgentUiNavigateAction navigate:
                if (!AgentUiSurfaceValidator.IsSafeNavigationUri(navigate.Uri)
                    || !Uri.TryCreate(navigate.Uri, UriKind.Absolute, out Uri? uri)
                    || AgentMarkdownLink.Parse(uri) is not { } link)
                {
                    _editor.GetService<INotificationService>()?.ShowWarning(AgentStrings.Title, AgentStrings.LinkUnavailable);
                    return false;
                }
                if (accepted is not null)
                    await accepted();
                await OpenMarkdownLinkAsync(link);
                return true;

            case AgentUiPromptAction prompt:
                if (!CanManage || string.IsNullOrWhiteSpace(prompt.Prompt))
                {
                    _editor.GetService<INotificationService>()?.ShowWarning(AgentStrings.Title, AgentStrings.SurfaceActionUnavailable);
                    return false;
                }
                // Never overwrite something the user is composing; they decide what happens to it.
                if (!string.IsNullOrWhiteSpace(Prompt) || _attachments.Count > 0 || HasNotes || AwaitsNotes)
                {
                    _editor.GetService<INotificationService>()?.ShowWarning(AgentStrings.Title, AgentStrings.SurfaceActionDraftInUse);
                    return false;
                }
                // The composer takes the prompt and the send reads it before anything awaits, so nothing typed while the
                // choice or form state is saved is overwritten or sent instead, and a card is only marked once its prompt
                // is on its way. A prompt that cannot be sent now stays in the composer and marks nothing.
                Prompt = prompt.Prompt;
                if (!CanSend)
                    return false;
                Task send = SendAsync();
                if (accepted is not null)
                    await accepted();
                await send;
                return true;

            default:
                return false;
        }
    }

    // Fires after each change to this tab's scene history, so a card can retry targets it could not find, for example after
    // the undo of a deletion it never saw. Null when the editor has no history.
    internal IObservable<System.Reactive.Unit>? SceneHistoryChanged
        => _editor.GetService(typeof(HistoryManager)) is HistoryManager history
            ? System.Reactive.Linq.Observable.Select(history.StateChanged, _ => System.Reactive.Unit.Default)
            : null;

    // The element that holds a target's object now, so that a card can look for what the object misses within it.
    internal string? FindElementId(IAgentUiObjectTarget target) => FindLiveObject(target)?.Element?.Id.Value.ToString();
