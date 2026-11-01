using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Beutl.Agents;
using Beutl.Logging;
using Beutl.RemoteControl;
using Microsoft.Extensions.Logging;
using SkiaSharp;

namespace Beutl.Services;

// What the project list is made of. The app's implementation reads the recent list, the loaded projects, the agent
// runtime and the thumbnails; tests give their own.
internal interface IRemoteProjectSources
{
    // The recent project files, most recent first.
    Task<IReadOnlyList<string>> GetRecentProjectsAsync();

    // The project files loaded now, in any window, shown or in the background.
    Task<IReadOnlyList<string>> GetOpenProjectsAsync();

    IReadOnlyList<AgentThreadActivity> GetActiveThreads();

    Task<IReadOnlyList<AgentThreadMetadata>> ListThreadsAsync(string projectFile, CancellationToken cancellationToken);

    string GetThumbnailPath(string projectFile);

    // Raised when any of the above may have changed; the argument names the project file when only one is affected.
    event Action<string?>? Changed;
}

// The project list a phone opens on (#5525): the recent projects with what the list shows, without loading them, and
// what changed since. One catalog serves every phone.
internal sealed class RemoteProjectCatalog : IDisposable
{
    // As many as the start screen shows.
    internal const int MaxProjects = 100;

    // The largest picture projects/thumbnail sends, base64 included, with room for the rest of the message.
    internal const int MaxThumbnailBase64Bytes = RemoteProtocol.MaxMessageBytes - 4 * 1024;

    private static readonly ILogger s_logger = Log.CreateLogger<RemoteProjectCatalog>();
    private readonly IRemoteProjectSources _sources;
    private readonly TimeSpan _settle;
    private readonly SemaphoreSlim _build = new(1, 1);
    private readonly Dictionary<string, FileDetails> _files = new(PathComparer);
    private readonly Dictionary<string, (int Threads, int Unread)> _threads = new(PathComparer);
    private readonly object _gate = new();
    private readonly CancellationTokenSource _lifetime = new();
    // Which project file holds each project-file ID, so a copy's ID does not move to the other when the order changes.
    private readonly Dictionary<string, string> _owners = new(StringComparer.Ordinal);
    private IReadOnlyList<RemoteProject>? _published;
    private bool _refreshQueued;
    // Counts the changes, so a list or a count read across one is not taken as current.
    private long _changes;

    public RemoteProjectCatalog(IRemoteProjectSources sources, TimeSpan? settle = null)
    {
        _sources = sources;
        _settle = settle ?? TimeSpan.FromMilliseconds(200);
        _sources.Changed += OnSourcesChanged;
    }

    private static StringComparer PathComparer => OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    // What changed since the list was last sent, coalesced over a short wait so a burst of events sends one message.
    public event Action<RemoteProjectsChanged>? Changed;

    public async Task<RemoteProjectList> ListAsync(CancellationToken cancellationToken)
    {
        long changes;
        lock (_gate) changes = _changes;
        IReadOnlyList<RemoteProject> projects = await BuildAsync(cancellationToken).ConfigureAwait(false);
        // Only the first list sets the baseline: later changes are measured from what every phone has been told, so a
        // second phone listing in the middle of a change cannot hide it from the first.
        bool refresh = false;
        lock (_gate)
        {
            if (_published is null)
            {
                _published = projects;
                // A change while the first list was read is sent once it is the baseline.
                refresh = _changes != changes && !_refreshQueued;
                _refreshQueued |= refresh;
            }
        }
        if (refresh)
            _ = RefreshAsync();
        return new RemoteProjectList(projects);
    }

    public async Task<RemoteThumbnail> GetThumbnailAsync(RemoteThumbnailParams parameters, CancellationToken cancellationToken)
    {
        if (parameters.MaxSize <= 0)
            throw new RemoteRpcException(RemoteErrorCodes.InvalidParams, "maxSize must be positive.");
        string file = await GetFileAsync(parameters.Id, cancellationToken).ConfigureAwait(false);
        string path = _sources.GetThumbnailPath(file);
        if (ThumbnailVersion(path) is not { } version)
            throw new RemoteRpcException(RemoteErrorCodes.ThumbnailNotFound, "The project has no thumbnail.");
        if (parameters.Version == version)
            return new RemoteThumbnail(version, 0, 0);

        return await Task.Run(() => EncodeThumbnail(path, version, parameters.MaxSize), cancellationToken).ConfigureAwait(false)
            ?? throw new RemoteRpcException(RemoteErrorCodes.ThumbnailNotFound, "The project's thumbnail cannot be read.");
    }

    // The project file of a listed project; throws ProjectNotFound when the ID is not in the list. IDs are the list's, so
    // a copy of a project finds its own file.
    internal async Task<string> GetFileAsync(string id, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        await _build.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            IReadOnlyList<string> recent = await _sources.GetRecentProjectsAsync()
                .WaitAsync(cancellationToken).ConfigureAwait(false);
            // Only each file's own ID is needed. Describing the project, counting its threads and stating its thumbnail is
            // the list's work, and a scrub asks for the file on every seek.
            var assigned = await AssignIdsAsync<string>(recent,
                (file, ct) => new ValueTask<(string, string)>(Task.Run(() => (ReadId(file), file), ct)),
                cancellationToken).ConfigureAwait(false);
            return assigned.FirstOrDefault(entry => entry.Id == id).File
                   ?? throw new RemoteRpcException(RemoteErrorCodes.ProjectNotFound, "The project is not in the list.");
        }
        finally
        {
            _build.Release();
        }
    }

    internal static Guid ParseThreadId(string threadId)
        => Guid.TryParse(threadId, out Guid id) ? id
            : throw new RemoteRpcException(RemoteErrorCodes.InvalidParams, "threadId is not a thread ID.");

    // The thread of a listed project; throws ThreadNotFound when the project does not have it.
    internal async Task<(string File, AgentThreadMetadata Thread)> FindThreadAsync(string projectId, string threadId,
        CancellationToken cancellationToken)
    {
        Guid id = ParseThreadId(threadId);
        string file = await GetFileAsync(projectId, cancellationToken).ConfigureAwait(false);
        IReadOnlyList<AgentThreadMetadata> threads = await _sources.ListThreadsAsync(file, cancellationToken).ConfigureAwait(false);
        return (file, threads.FirstOrDefault(thread => thread.Id == id)
            ?? throw new RemoteRpcException(RemoteErrorCodes.ThreadNotFound, "The thread is not in the project."));
    }

    private void OnSourcesChanged(string? projectFile)
    {
        lock (_gate)
        {
            _changes++;
            if (projectFile is not null)
            {
                string file = Normalize(projectFile);
                _threads.Remove(file);
                // Copies with the same project-file ID share their threads.
                if (_files.TryGetValue(file, out FileDetails? changed))
                {
                    foreach (var (other, details) in _files)
                    {
                        if (details.Id == changed.Id)
                            _threads.Remove(other);
                    }
                }
            }
            else
            {
                _threads.Clear();
            }

            // Nothing was sent yet, so there is nothing to tell a phone it changed.
            if (_published is null || _refreshQueued)
                return;
            _refreshQueued = true;
        }
        _ = RefreshAsync();
    }

    private async Task RefreshAsync()
    {
        try
        {
            await Task.Delay(_settle, _lifetime.Token).ConfigureAwait(false);
            lock (_gate) _refreshQueued = false;
            IReadOnlyList<RemoteProject> projects = await BuildAsync(_lifetime.Token).ConfigureAwait(false);
            RemoteProjectsChanged? change;
            lock (_gate)
            {
                change = Compare(_published ?? [], projects);
                _published = projects;
            }
            if (change is not null)
                Changed?.Invoke(change);
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested)
        {
            // Disposed: no phone is told about it.
        }
        catch (Exception ex)
        {
            s_logger.LogWarning(ex, "Could not refresh the remote project list.");
        }
    }

    internal static RemoteProjectsChanged? Compare(IReadOnlyList<RemoteProject> before, IReadOnlyList<RemoteProject> after)
    {
        var old = before.ToDictionary(project => project.Id);
        var changed = after.Where(project => !old.TryGetValue(project.Id, out var previous) || previous != project).ToArray();
        var ids = after.Select(project => project.Id).ToHashSet();
        var removed = before.Where(project => !ids.Contains(project.Id)).Select(project => project.Id).ToArray();
        bool reordered = !before.Select(project => project.Id).SequenceEqual(after.Select(project => project.Id));
        return changed.Length == 0 && removed.Length == 0 && !reordered
            ? null
            : new RemoteProjectsChanged(changed, removed, [.. after.Select(project => project.Id)]);
    }

    private async Task<IReadOnlyList<RemoteProject>> BuildAsync(CancellationToken cancellationToken)
    {
        await _build.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            IReadOnlyList<string> recent = await _sources.GetRecentProjectsAsync()
                .WaitAsync(cancellationToken).ConfigureAwait(false);
            var (open, activity) = await GetStatesAsync().WaitAsync(cancellationToken).ConfigureAwait(false);
            var assigned = await AssignIdsAsync<RemoteProject>(recent,
                async (file, ct) =>
                {
                    RemoteProject described = await DescribeAsync(file, open, activity, ct).ConfigureAwait(false);
                    return (described.Id, described);
                }, cancellationToken).ConfigureAwait(false);
            return [.. assigned.Select(entry => entry.Entry with { Id = entry.Id })];
        }
        finally
        {
            _build.Release();
        }
    }

    // Gives the recent files their list IDs in list order, so a copy's ID does not move to the other when the order
    // changes. read gives each file's own ID and what the caller keeps of it; both paths go through this loop so
    // _owners ends up the same whichever one ran last. Called with _build held, after the sources were read.
    private async Task<IReadOnlyList<(string File, string Id, T Entry)>> AssignIdsAsync<T>(
        IReadOnlyList<string> recent,
        Func<string, CancellationToken, ValueTask<(string OwnId, T Entry)>> read,
        CancellationToken cancellationToken)
    {
        string[] files = [.. recent.Select(Normalize).Distinct(PathComparer).Take(MaxProjects)];
        var listed = files.ToHashSet(PathComparer);
        var ids = new HashSet<string>(StringComparer.Ordinal);
        var assigned = new List<(string, string, T)>(files.Length);
        foreach (string file in files)
        {
            cancellationToken.ThrowIfCancellationRequested();
            (string ownId, T entry) = await read(file, cancellationToken).ConfigureAwait(false);
            // A copy of a project keeps its ID; the one that did not have it first is told apart by its path. An
            // owner whose file is gone (the project was moved) no longer holds the ID.
            bool taken = _owners.TryGetValue(ownId, out string? owner) && !PathComparer.Equals(owner, file)
                         && listed.Contains(owner) && File.Exists(owner);
            string id = !taken && ids.Add(ownId) ? ownId : PathId(file);
            if (id == ownId)
                _owners[id] = file;
            ids.Add(id);
            assigned.Add((file, id, entry));
        }
        return assigned;
    }

    // The entry of one project as the list shows it now, with the list's ID.
    internal async Task<RemoteProject> DescribeAsync(string file, CancellationToken cancellationToken)
    {
        string path = Normalize(file);
        if ((await BuildAsync(cancellationToken).ConfigureAwait(false)).FirstOrDefault(project => PathComparer.Equals(project.Path, path)) is { } listed)
            return listed;
        var (open, activity) = await GetStatesAsync().ConfigureAwait(false);
        return await DescribeAsync(path, open, activity, cancellationToken).ConfigureAwait(false);
    }

    private async Task<(HashSet<string> Open, Dictionary<string, RemoteAgentState> Activity)> GetStatesAsync()
    {
        var open = (await _sources.GetOpenProjectsAsync().ConfigureAwait(false)).Select(Normalize).ToHashSet(PathComparer);
        var activity = _sources.GetActiveThreads()
            .GroupBy(thread => Normalize(thread.ProjectPath), PathComparer)
            .ToDictionary(group => group.Key, group => StateOf(group), PathComparer);
        return (open, activity);
    }

    private static RemoteAgentState StateOf(IEnumerable<AgentThreadActivity> threads)
        => threads.Any(thread => thread.IsWaitingForUser) ? RemoteAgentState.NeedsApproval : RemoteAgentState.Working;

    private async Task<RemoteProject> DescribeAsync(string file, HashSet<string> open,
        Dictionary<string, RemoteAgentState> activity, CancellationToken cancellationToken)
    {
        FileDetails details = await Task.Run(() => ReadFile(file), cancellationToken).ConfigureAwait(false);
        (int threads, int unread) = details.IsMissing ? (0, 0) : await CountThreadsAsync(file, cancellationToken).ConfigureAwait(false);
        string thumbnail = _sources.GetThumbnailPath(file);
        string? version = details.IsMissing ? null : ThumbnailVersion(thumbnail);
        return new RemoteProject(
            details.Id,
            Path.GetFileNameWithoutExtension(file),
            file,
            details.IsMissing,
            threads,
            unread,
            activity.GetValueOrDefault(file, RemoteAgentState.Idle),
            open.Contains(file),
            details.IsMissing ? null : LastEdited(file, thumbnail),
            details.Scene,
            version);
    }

    // A project's agent threads, pinned first, then the most recently changed, with what each one's agent does now.
    internal async Task<RemoteThreadList> ListThreadsAsync(string file, CancellationToken cancellationToken,
        int limit, bool boundBytes, string? after = null, bool includeArchived = true)
    {
        IReadOnlyList<AgentThreadMetadata> threads = await _sources.ListThreadsAsync(file, cancellationToken).ConfigureAwait(false);
        int start = 0;
