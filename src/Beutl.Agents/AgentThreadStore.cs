namespace Beutl.Agents;

public sealed partial class AgentThreadStore(string? beutlHome = null)
{
    // Of the thread index, transcripts and drafts: version 1 is their first released form, and a change raises it.
    internal const int FormatVersion = 1;

    private readonly string _root = Path.Combine(
        Path.GetFullPath(beutlHome ?? Environment.GetEnvironmentVariable("AIMG_HOME")
            ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".aimg")),
        "agent-threads");

    internal string BeutlHome => Path.GetDirectoryName(_root)!;

    // A project's thread index changed: a thread was added, removed, renamed, read or had new activity. Raised after
    // the change is saved, with the project path the caller passed. Handlers run on the writer's thread and must not
    // throw.
    public event Action<string>? ThreadsChanged;

    public Task<IReadOnlyList<AgentThreadMetadata>> ListAsync(string projectPath, CancellationToken cancellationToken = default)
        => WithIndexLockAsync<IReadOnlyList<AgentThreadMetadata>>(projectPath, (_, threads) =>
            Task.FromResult<IReadOnlyList<AgentThreadMetadata>>(
                threads.OrderByDescending(thread => thread.IsPinned).ThenByDescending(thread => thread.UpdatedAt).ToArray()),
            cancellationToken, changes: false);

    public Task<AgentThreadMetadata?> GetAsync(string projectPath, Guid id, CancellationToken cancellationToken = default)
        => WithIndexLockAsync(projectPath, (_, threads) => Task.FromResult(threads.Find(thread => thread.Id == id)),
            cancellationToken, changes: false);

    public Task<AgentThreadMetadata> CreateAsync(
        string projectPath, string providerId, string title, AgentPermissionMode mode, string? model = null,
        CancellationToken cancellationToken = default, string? reasoningEffort = null, bool hasPlaceholderTitle = false,
        bool hasAutomaticTitle = false)
        => WithIndexLockAsync(projectPath, async (directory, threads) =>
        {
            var now = DateTimeOffset.UtcNow;
            var thread = new AgentThreadMetadata(Guid.NewGuid(), providerId, title, now, now, mode, model,
                ReasoningEffort: reasoningEffort, HasPlaceholderTitle: hasPlaceholderTitle, HasAutomaticTitle: hasAutomaticTitle);
            threads.Add(thread);
            await WriteIndexAsync(directory, threads, cancellationToken).ConfigureAwait(false);
            return thread;
        }, cancellationToken);

    public Task<AgentThreadMetadata> RenameAsync(
        string projectPath, Guid id, string title, CancellationToken cancellationToken = default, bool isAutomatic = false)
        => UpdateAsync(projectPath, id, thread => thread with { Title = title, HasPlaceholderTitle = false, HasAutomaticTitle = isAutomatic },
            cancellationToken);

    // Takes over what the agent calls its session, unless the thread has a name that is not automatic.
    internal Task<AgentThreadMetadata> TakeSessionTitleAsync(string projectPath, Guid id, string title)
        => UpdateAsync(projectPath, id, thread => thread.HasAutomaticTitle || thread.HasPlaceholderTitle
            ? thread with { Title = title, HasPlaceholderTitle = false, HasAutomaticTitle = true } : thread, CancellationToken.None, touch: false);

    // Gives the thread a title that was made for it, unless the user has named it since it had the previous one.
    internal Task<AgentThreadMetadata> ReplaceTitleAsync(
        string projectPath, Guid id, string previous, string title, CancellationToken cancellationToken)
        => UpdateAsync(projectPath, id, thread => thread.Title == previous || thread.HasAutomaticTitle
            ? thread with { Title = title, HasPlaceholderTitle = false, HasAutomaticTitle = false } : thread, cancellationToken, touch: false);

    public Task<AgentThreadMetadata> SetPermissionModeAsync(
        string projectPath, Guid id, AgentPermissionMode mode, CancellationToken cancellationToken = default)
        => UpdateAsync(projectPath, id, thread => thread with { PermissionMode = mode }, cancellationToken);

    public Task<AgentThreadMetadata> SetPinnedAsync(
        string projectPath, Guid id, bool pinned, CancellationToken cancellationToken = default)
        => UpdateAsync(projectPath, id, thread => thread with { IsPinned = pinned }, cancellationToken, touch: false);

    public Task<AgentThreadMetadata> SetArchivedAsync(
        string projectPath, Guid id, bool archived, CancellationToken cancellationToken = default)
        => UpdateAsync(projectPath, id, thread => thread with { IsArchived = archived }, cancellationToken, touch: false);

    public Task<AgentThreadMetadata> MarkReadAsync(
        string projectPath, Guid id, CancellationToken cancellationToken = default, DateTimeOffset? observedThrough = null)
        => UpdateAsync(projectPath, id, thread =>
        {
            var observed = observedThrough ?? LaterOf(DateTimeOffset.UtcNow, thread.LastActivityAt ?? DateTimeOffset.MinValue);
            return thread.LastReadAt >= observed ? thread : thread with { LastReadAt = observed };
        }, cancellationToken, touch: false);

    internal async Task<(AgentThreadMetadata Thread, AgentThreadModelChanged? Change)> SetModelAsync(
        string projectPath, Guid id, string? model, string? effort, CancellationToken cancellationToken)
    {
        var (thread, change) = await SetProviderOrModelAsync(projectPath, id, providerId: null, model, effort, cancellationToken)
            .ConfigureAwait(false);
        return (thread, (AgentThreadModelChanged?)change);
    }

    public Task<(AgentThreadMetadata Thread, AgentTimelineEvent? Change)> SetProviderAsync(
        string projectPath, Guid id, string providerId, string? model, string? effort, CancellationToken cancellationToken = default)
        => SetProviderOrModelAsync(projectPath, id, providerId, model, effort, cancellationToken);

    private Task<(AgentThreadMetadata Thread, AgentTimelineEvent? Change)> SetProviderOrModelAsync(
        string projectPath, Guid id, string? providerId, string? model, string? effort, CancellationToken cancellationToken)
        => WithIndexLockAsync<(AgentThreadMetadata, AgentTimelineEvent?)>(projectPath, async (directory, threads) =>
        {
            int index = FindThread(threads, id);
            var previous = threads[index];
            string effectiveProviderId = providerId ?? previous.ProviderId;
            bool providerChanged = previous.ProviderId != effectiveProviderId;
            if (!providerChanged && previous.Model == model && previous.ReasoningEffort == effort)
                return (previous, null);

            var now = DateTimeOffset.UtcNow;
            var thread = previous with { ProviderId = effectiveProviderId, Model = model, ReasoningEffort = effort, UpdatedAt = now };
            AgentTimelineEvent change;
            if (providerChanged)
            {
                thread = thread with { ExternalSessionId = null, ForkFrom = null, RestorePreviousMessages = true, HasAutomaticTitle = false };
                change = new AgentThreadProviderChanged(id, null, now, previous.ProviderId, effectiveProviderId);
            }
            else
            {
                change = new AgentThreadModelChanged(id, null, now, effectiveProviderId, previous.Model, model, previous.ReasoningEffort, effort);
            }
            await SaveWithMarkerAsync(directory, threads, index, thread, change, cancellationToken).ConfigureAwait(false);
            return (thread, change);
        }, cancellationToken);

    internal Task<AgentThreadMetadata> ResetContextAsync(
        string projectPath, AgentTimelineEvent marker, bool restorePreviousMessages, CancellationToken cancellationToken)
        => WithIndexLockAsync(projectPath, async (directory, threads) =>
        {
            int index = FindThread(threads, marker.ThreadId);
            var thread = threads[index] with
            {
                ExternalSessionId = null,
                ForkFrom = null,
                RestorePreviousMessages = restorePreviousMessages,
                KeptEdits = marker is AgentContextCleared ? null : threads[index].KeptEdits,
                HasAutomaticTitle = false,
                UpdatedAt = LaterOf(threads[index].UpdatedAt, marker.Timestamp)
            };
            await SaveWithMarkerAsync(directory, threads, index, thread, marker, cancellationToken).ConfigureAwait(false);
            return thread;
        }, cancellationToken);

    private static async Task SaveWithMarkerAsync(string directory, List<AgentThreadMetadata> threads, int index,
        AgentThreadMetadata thread, AgentTimelineEvent marker, CancellationToken cancellationToken)
    {
        var previous = threads[index];
        threads[index] = thread;
        await WriteIndexAsync(directory, threads, cancellationToken).ConfigureAwait(false);
        try
        {
            await AppendTimelineFileAsync(directory, marker, CancellationToken.None).ConfigureAwait(false);
        }
        catch
        {
            threads[index] = previous;
            await WriteIndexAsync(directory, threads, CancellationToken.None).ConfigureAwait(false);
            throw;
        }
    }

    // keptEdits is what the turns that are left out edited, as far as the scene still holds it.
    public Task<AgentThreadMetadata> ForkThreadAsync(
        string projectPath, Guid id, Guid? turnId, string title, bool includeTurn = true, CancellationToken cancellationToken = default,
        IReadOnlyList<string>? keptEdits = null)
        => WithIndexLockAsync(projectPath, async (directory, threads) =>
        {
            var source = threads[FindThread(threads, id)];
            var (entries, removed) = await CutTimelineAsync(directory, id, turnId, includeTurn, cancellationToken).ConfigureAwait(false);
            var now = DateTimeOffset.UtcNow;
            var fork = GoBack(source, entries, removed, keptEdits) with
            {
                Id = Guid.NewGuid(),
                Title = title,
                HasPlaceholderTitle = false,
                HasAutomaticTitle = false,
                CreatedAt = now,
                UpdatedAt = now,
                IsPinned = false,
                IsArchived = false,
                LastReadAt = null,
                LastActivityAt = null
            };

            string path = TimelinePath(directory, fork.Id);
            try
            {
                await WriteTimelineAsync(path, entries.Select(entry => ReassignThread(entry, fork.Id)), cancellationToken)
                    .ConfigureAwait(false);
                threads.Add(fork);
                await WriteIndexAsync(directory, threads, cancellationToken).ConfigureAwait(false);
                return fork;
            }
            catch
            {
                File.Delete(path);
                throw;
            }
        }, cancellationToken);

    public Task<(AgentThreadMetadata Thread, IReadOnlyList<AgentTimelineEvent> Timeline)> RewindTurnAsync(
        string projectPath, Guid id, Guid turnId, CancellationToken cancellationToken = default, IReadOnlyList<string>? keptEdits = null)
        => WithIndexLockAsync<(AgentThreadMetadata, IReadOnlyList<AgentTimelineEvent>)>(projectPath, async (directory, threads) =>
        {
            int index = FindThread(threads, id);
            var (entries, removed) = await CutTimelineAsync(directory, id, turnId, includeTurn: false, cancellationToken)
                .ConfigureAwait(false);
            var thread = GoBack(threads[index], entries, removed, keptEdits) with { UpdatedAt = DateTimeOffset.UtcNow };
            string path = TimelinePath(directory, id);
            string pending = path + ".rewinding";
            try
            {
                await WriteTimelineAsync(pending, entries, cancellationToken).ConfigureAwait(false);
                threads[index] = thread;
                // A crash between these moves can leave the old transcript, but never
                // a shortened transcript that still resumes the old provider session.
                await WriteIndexAsync(directory, threads, cancellationToken).ConfigureAwait(false);
                File.Move(pending, path, overwrite: true);
                return (thread, entries);
            }
            finally
            {
                File.Delete(pending);
