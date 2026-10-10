using Beutl.Language;
using Microsoft.Extensions.Logging;

namespace Beutl.Agents;

public sealed partial class AgentRuntimeManager
{
    public Task<AgentThreadMetadata> CompactContextAsync(
        string projectPath, Guid threadId, AgentProviderDescriptor provider, IReadOnlyList<McpServerSpec> mcpServers,
        AgentTurnCallbacks callbacks, CancellationToken cancellationToken = default)
        => RunWithSessionGateAsync(projectPath, threadId, failIfBusy: true, async (session, linked) =>
        {
            await FlushTimelineAsync().ConfigureAwait(false);
            var thread = await GetThreadForProviderAsync(projectPath, threadId, provider, linked.Token).ConfigureAwait(false);

            var turn = new ActiveTurn(Guid.NewGuid(), thread.PermissionMode, linked, callbacks, thread.Model);
            session.Active = turn;
            RaiseThreadActivityChanged(session.ProjectPath, threadId);
            var started = new AgentCompactionStarted(threadId, turn.Id, DateTimeOffset.UtcNow);
            await StoreAndPublishAsync(() => StoreAsync(_store.AppendAsync(projectPath, started, linked.Token)), started, turn)
                .ConfigureAwait(false);
            try
            {
                var result = new AgentCompactionResult(AgentCompactionStatus.Unsupported);
                if ((thread.ForkFrom is not null || (thread.ExternalSessionId is not null && !thread.RestorePreviousMessages))
                    && provider.Kind != AgentProviderKind.Acp)
                {
                    var probe = await ProbeProviderAsync(provider, linked.Token).ConfigureAwait(false);
                    if (probe.ExecutablePath is { } executable)
                    {
                        try
                        {
                            await OpenSessionAsync(session, thread, probe, executable, mcpServers, linked.Token).ConfigureAwait(false);
                            result = await _bridge.CompactContextAsync(threadId, turn.Id, linked.Token).ConfigureAwait(false);
                            await FlushTimelineAsync().ConfigureAwait(false);
                            if (result.Status == AgentCompactionStatus.Failed
                                && AgentDiagnosticClassifier.IsMissingProviderSession(result.Error))
                            {
                                result = new AgentCompactionResult(AgentCompactionStatus.Unsupported);
                            }
                        }
                        catch (Exception ex) when (!linked.IsCancellationRequested && AgentDiagnosticClassifier.IsMissingProviderSession(ex.Message))
                        {
                            result = new AgentCompactionResult(AgentCompactionStatus.Unsupported);
                        }
                    }
                }

                linked.Token.ThrowIfCancellationRequested();
                if (turn.PersistenceError is { } error)
                    throw new IOException("Could not save the agent timeline.", error);
                if (result.Status is AgentCompactionStatus.Failed or AgentCompactionStatus.Cancelled)
                    throw new InvalidOperationException(result.Error ?? AgentStrings.CompactionFailed);

                bool useHandoff = result.Status == AgentCompactionStatus.Unsupported;
                var completed = new AgentCompactionCompleted(threadId, turn.Id, DateTimeOffset.UtcNow, useHandoff,
                    ContextUsage: turn.ContextUsage);
                if (useHandoff)
                {
                    await CloseIdleSessionAsync(session, threadId, linked.Token).ConfigureAwait(false);
                    thread = await StoreAndPublishAsync(() => _store.ResetContextAsync(projectPath, completed, true, linked.Token),
                        completed, turn).ConfigureAwait(false);
                }
                else
                {
                    await StoreAndPublishAsync(() => StoreAsync(_store.AppendAsync(projectPath, completed, linked.Token)), completed, turn)
                        .ConfigureAwait(false);
                }
                return thread;
            }
            catch
            {
                await FlushTimelineAsync().ConfigureAwait(false);
                EnqueueEvent(new AgentCompactionCompleted(threadId, turn.Id, DateTimeOffset.UtcNow, Succeeded: false));
                await FlushTimelineAsync().ConfigureAwait(false);
                throw;
            }
        }, cancellationToken);

    public Task<AgentTurnSummary> RunTurnAsync(
        string projectPath, AgentProviderDescriptor provider, AgentTurnRequest request,
        IReadOnlyList<McpServerSpec> mcpServers, AgentTurnCallbacks callbacks,
        CancellationToken cancellationToken = default)
    {
        Guid threadId = request.ThreadId;
        // The agent has gone on already, so its turn waits for what holds the session, such as a change of the model.
        return RunWithSessionGateAsync(projectPath, threadId, failIfBusy: !request.IsContinuation, async (session, linked) =>
        {
            var thread = await GetThreadForProviderAsync(projectPath, threadId, provider, linked.Token).ConfigureAwait(false);
            var turn = new ActiveTurn(request.TurnId, thread.PermissionMode, linked, callbacks, thread.Model);
            session.Active = turn;
            RaiseThreadActivityChanged(session.ProjectPath, threadId);
            try
            {
                if (request.IsContinuation)
                    return await ContinueTurnAsync(session, turn, request, linked).ConfigureAwait(false);

                var probe = await ProbeProviderAsync(provider, linked.Token).ConfigureAwait(false);
                if (probe.ExecutablePath is not { } executable)
                    throw new FileNotFoundException(probe.Error);

                bool retried = false;
                while (true)
                {
                    turn.SuppressMissingSessionFailure = !retried && (thread.ExternalSessionId is not null || thread.ForkFrom is not null);
                    turn.SuppressedMissingSessionError = null;

                    AgentTurnSummary result;
                    try
                    {
                        var sessionInfo = await OpenSessionAsync(session, thread, probe, executable, mcpServers, linked.Token).ConfigureAwait(false);
                        var turnRequest = retried ? MergeAcceptedSteers(request, turn) : request;
                        if (thread.ForkFrom is null
                            && (thread.RestorePreviousMessages || (sessionInfo.IsNewSession && sessionInfo.ExternalSessionId is null)))
                        {
                            turnRequest = turnRequest with
                            {
                                PreviousMessages = await ReadPreviousMessagesAsync(projectPath, threadId, linked.Token, excludeTurnId: turn.Id)
                                    .ConfigureAwait(false)
                            };
                        }
                        // A session that starts from the excerpt has been told of none.
                        string[] keptEdits = [.. (thread.KeptEdits ?? [])
                            .Where(edits => edits.ToldInTurnId is null || turnRequest.PreviousMessages is not null)
                            .SelectMany(edits => edits.Changes)];
                        if (keptEdits.Length > 0)
                            turnRequest = turnRequest with { KeptEdits = keptEdits };
                        result = await _bridge.RunTurnAsync(turnRequest, linked.Token).ConfigureAwait(false);
                        await FlushTimelineAsync().ConfigureAwait(false);
                    }
                    catch (Exception ex) when (!linked.IsCancellationRequested && turn.CanRecoverMissingSession(ex.Message))
                    {
                        thread = await RecoverMissingSessionAsync(session, projectPath, threadId, turn, linked.Token).ConfigureAwait(false);
                        retried = true;
                        continue;
                    }

                    if (result.Status == AgentTurnStatus.Failed)
                    {
                        if (!linked.IsCancellationRequested
                            && turn.CanRecoverMissingSession(result.Error ?? turn.SuppressedMissingSessionError))
                        {
                            thread = await RecoverMissingSessionAsync(session, projectPath, threadId, turn, linked.Token).ConfigureAwait(false);
                            retried = true;
                            continue;
                        }

                        if (!turn.TerminalEventReceived && turn.SuppressedMissingSessionError is { } suppressedError)
                        {
                            turn.SuppressMissingSessionFailure = false;
                            EnqueueEvent(new AgentTurnFailed(threadId, turn.Id, DateTimeOffset.UtcNow, suppressedError));
                            await FlushTimelineAsync().ConfigureAwait(false);
                        }
                    }

                    if (turn.PersistenceError is { } error)
                        throw new IOException("Could not save the agent timeline.", error);
                    return result;
                }
            }
            catch (Exception ex)
            {
                await FlushTimelineAsync().ConfigureAwait(false);
                if (!turn.TerminalEventReceived)
                {
                    var now = DateTimeOffset.UtcNow;
                    EnqueueEvent(linked.IsCancellationRequested
                        ? new AgentTurnCancelled(threadId, turn.Id, now)
                        : new AgentTurnFailed(threadId, turn.Id, now, ex.Message));
                    await FlushTimelineAsync().ConfigureAwait(false);
                }
                throw;
            }
        }, cancellationToken);
    }

    // Only the open session has what the agent does by itself, and nothing is left of it once that session has closed.
    private async Task<AgentTurnSummary> ContinueTurnAsync(
        Session session, ActiveTurn turn, AgentTurnRequest request, CancellationTokenSource linked)
    {
        AgentTurnSummary result;
        try
        {
            result = await _bridge.RunTurnAsync(request, linked.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (!linked.IsCancellationRequested)
        {
            await FlushTimelineAsync().ConfigureAwait(false);
            if (turn.TurnStartedRecorded)
                throw;
            _logger.LogDebug(ex, "Agent thread {ThreadId} had nothing to go on with.", request.ThreadId);
            ForgetBackgroundWork(session, request.ThreadId);
            await FlushTimelineAsync().ConfigureAwait(false);
            return new AgentTurnSummary(turn.Id, AgentTurnStatus.Completed);
        }
        await FlushTimelineAsync().ConfigureAwait(false);
        if (turn.PersistenceError is { } error)
            throw new IOException("Could not save the agent timeline.", error);
        return result;
    }

    private async Task<AgentSessionInfo> OpenSessionAsync(Session session, AgentThreadMetadata thread, AgentProviderProbeResult probe,
        string executable, IReadOnlyList<McpServerSpec> mcpServers, CancellationToken cancellationToken)
    {
        session.ProviderId = probe.Provider.Id;
        string folder = GetWorkingDirectory(session.ProjectPath);
        // An open session gives way to another one for these, but not while it has commands in the background, which end with it.
        if (session.BackgroundWork is not { HasWork: true })
        {
            session.PredictsNextMessage = PredictsNextMessages;
            // Agents read them only as a session starts. Some ACP agents cannot take one up again, and then have no ID for it.
            string instructions = AgentProjectInstructions.GetVersion(folder);
            if (session.ProviderOpen && session.InstructionsVersion != instructions && thread.ExternalSessionId is not null)
                await CloseIdleSessionAsync(session, thread.Id, cancellationToken).ConfigureAwait(false);
            session.InstructionsVersion = instructions;
        }
        bool predicts = session.PredictsNextMessage && probe.Provider.Kind == AgentProviderKind.ClaudeCode;
        var info = await _bridge.OpenSessionAsync(new AgentSessionOpenRequest(
            thread.Id, probe.Provider.Kind, executable, folder, thread.PermissionMode,
            mcpServers, probe.Provider.Arguments, GetEnvironment(probe), probe.Provider.PermissionModes, thread.Model,
            thread.ExternalSessionId, thread.ReasoningEffort, thread.ForkFrom, predicts), cancellationToken).ConfigureAwait(false);
        session.ProviderOpen = true;
        if (info.IsNewSession)
            ForgetBackgroundWork(session, thread.Id);
        Volatile.Write(ref session.LastUsed, Interlocked.Increment(ref _lastUsedSequence));
        await CloseLeastRecentlyUsedSessionsAsync(cancellationToken, session).ConfigureAwait(false);
        return info;
    }

    private async Task TrimIdleSessionsAsync(Guid threadId)
    {
        if (!TryBeginTrim(out var cancellationToken))
            return;
        try
        {
            await CloseLeastRecentlyUsedSessionsAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Could not trim the idle agent sessions after thread {ThreadId} finished.", threadId);
        }
        finally
        {
            EndTrim();
        }
    }

    private async Task CloseLeastRecentlyUsedSessionsAsync(CancellationToken cancellationToken, Session? openingSession = null)
    {
        var idle = _sessions.ToArray()
            .Where(pair => pair.Value is { ProviderOpen: true } session
                && ((session.Active is null && session.BackgroundWork is not { HasWork: true })
                    || ReferenceEquals(session, openingSession)))
            .OrderByDescending(pair => ReferenceEquals(pair.Value, openingSession))
            .ThenByDescending(pair => Volatile.Read(ref pair.Value.LastUsed))
            .Skip(MaxIdleProviderSessions)
            .ToArray();
        foreach (var (threadId, session) in idle)
            await TryCloseIdleSessionAsync(threadId, session, withWork: false, cancellationToken).ConfigureAwait(false);
    }

    // Closes the provider sessions of a project's threads that run no turn, with the commands in their background. Each has
    // a process that works in the project's folder, which Windows keeps from being renamed or deleted meanwhile. A later
    // turn resumes the session.
    public Task CloseSessionsAsync(string projectPath, CancellationToken cancellationToken = default)
    {
        string path = Path.TrimEndingDirectorySeparator(Path.GetFullPath(projectPath));
        return Task.WhenAll(_sessions.ToArray().Where(pair => IsSamePath(pair.Value.ProjectPath, path))
            .Select(pair => TryCloseIdleSessionAsync(pair.Key, pair.Value, withWork: true, cancellationToken)));
    }

    // Closes one thread's session so, once its running turn has ended.
    public async Task CloseSessionAsync(string projectPath, Guid threadId, CancellationToken cancellationToken = default)
    {
        string path = Path.TrimEndingDirectorySeparator(Path.GetFullPath(projectPath));
        // The thread may already go on where its project moved to.
        if (!_sessions.TryGetValue(threadId, out var session) || !IsSamePath(session.ProjectPath, path))
            return;
        if (session.Active is { } turn)
            await turn.Completed.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
        await TryCloseIdleSessionAsync(threadId, session, withWork: true, cancellationToken).ConfigureAwait(false);
    }

    private async Task TryCloseIdleSessionAsync(Guid threadId, Session session, bool withWork, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        TaskCompletionSource closing;
        while (true)
        {
            lock (session.Sync)
            {
                if (session is not { ProviderOpen: true, Active: null } || (!withWork && session.BackgroundWork is { HasWork: true }))
                    return;
