using System.Reactive.Linq;
using System.Reactive.Subjects;
using Beutl.Agents;
using Beutl.Logging;
using Beutl.Services;
using Beutl.Utilities;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Beutl.Editor.Components.AgentTab;

internal sealed class AgentThreadSessionHub(string beutlHome, IAgentNotificationSoundPlayer? soundPlayer = null) : IAsyncDisposable
{
    // How the agent tab compares project and attachment paths: ignoring case on Windows only.
    internal static readonly StringComparer PathComparer =
        OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    private readonly FileStream? _attachmentLease = AgentAttachmentSweep.OpenLease(beutlHome);
    private readonly AgentDraftStore _drafts = new(beutlHome);
    private readonly CancellationTokenSource _lifetime = new();
    private readonly BehaviorSubject<int> _runningCount = new(0);
    private readonly Dictionary<string, AgentProjectThreadSessions> _projects = new(PathComparer);

    // The leases keeping busy the session of each project whose threads work, by project path.
    private readonly Dictionary<string, IDisposable> _projectActivities = new(PathComparer);

    // The notices on usage limits that the user has closed, by AgentUsageNotice.Key. A limit is the same in every tab.
    private readonly HashSet<string> _closedUsageNotices = new(StringComparer.Ordinal);

    public event Action? UsageNoticeClosed;

    public IObservable<int> RunningCount => _runningCount.DistinctUntilChanged();

    // Keeps the session of the project at a path busy until the returned lease is disposed, which happens once no
    // thread of that project runs or has a command in the background any more. Null leaves sessions alone.
    internal Func<string, IDisposable?>? BeginProjectActivity { get; set; }

    public AgentProjectThreadSessions ForProject(string projectPath)
    {
        ObjectDisposedException.ThrowIf(_lifetime.IsCancellationRequested, this);
        string path = Path.TrimEndingDirectorySeparator(Path.GetFullPath(projectPath));
        if (!_projects.TryGetValue(path, out var project))
            _projects.Add(path, project = new(path, _drafts, _lifetime.Token, soundPlayer, NotifyRunningChanged));
        return project;
    }

    public bool IsUsageNoticeClosed(string key) => _closedUsageNotices.Contains(key);

    public void CloseUsageNotice(string key)
    {
        if (_closedUsageNotices.Add(key))
            UsageNoticeClosed?.Invoke();
    }

    // Stops the running turns of each project that isLoaded no longer finds in the window, as one the user closed, moved to
    // another window or renamed, and leaves reason in their threads. Their queued messages stay for the next time. The
    // provider sessions of its threads end too, with the commands in their background.
    public void StopTurnsOfProjectsNotLoaded(Func<string, bool> isLoaded, string reason)
    {
        if (_lifetime.IsCancellationRequested)
            return;

        foreach ((string path, AgentProjectThreadSessions project) in _projects.ToArray())
        {
            if ((project.HasSessions || project.HasScheduledMessages) && !isLoaded(path))
                project.Leave(reason);
        }
    }

    private void NotifyRunningChanged()
    {
        if (_lifetime.IsCancellationRequested)
            return;
        UpdateProjectActivities();
        _runningCount.OnNext(_projects.Values.Sum(project => project.RunningCount));
    }

    private void UpdateProjectActivities()
    {
        foreach ((string path, AgentProjectThreadSessions project) in _projects)
        {
            bool working = project.HasWork;
            if (working && !_projectActivities.ContainsKey(path))
            {
                if (BeginProjectActivity?.Invoke(path) is { } activity)
                    _projectActivities.Add(path, activity);
            }
            else if (!working && _projectActivities.Remove(path, out IDisposable? ended))
            {
                ended.Dispose();
            }
        }
    }

    private void EndProjectActivities()
    {
        IDisposable[] activities = [.. _projectActivities.Values];
        _projectActivities.Clear();
        foreach (IDisposable activity in activities)
            activity.Dispose();
    }

    public async ValueTask DisposeAsync()
    {
        if (_lifetime.IsCancellationRequested)
            return;

        await _lifetime.CancelAsync();
        try
        {
            await Task.WhenAll(_projects.Values.Select(project => project.ShutdownAsync()));
        }
        finally
        {
            // The threads have stopped, or failed to; either way no session waits on them any more.
            _attachmentLease?.Dispose();
            EndProjectActivities();
        }

        if (_attachmentLease != null && !_projects.Values.Any(project => project.DraftWriteFailed))
            await Task.Run(() => AgentAttachmentSweep.Run(_attachmentLease.Name));

        _projects.Clear();
        _runningCount.OnNext(0);
        _runningCount.Dispose();
        _lifetime.Dispose();
    }
}

internal enum AgentThreadNotificationKind { Approval, Question, Completed, Failed }

internal sealed class AgentProjectThreadSessions(string path, AgentDraftStore drafts, CancellationToken lifetime,
    IAgentNotificationSoundPlayer? soundPlayer, Action? onRunningChanged = null)
{
    private static readonly ILogger s_logger = Log.CreateLogger<AgentProjectThreadSessions>();
    private readonly Dictionary<Guid, AgentThreadController> _controllers = [];
    // The threads that ran here, whose provider sessions may still be open: each has a process that works in the project's
    // folder.
    private readonly Dictionary<Guid, AgentRuntimeManager> _sessions = [];
    private readonly Dictionary<Guid, int> _viewers = [];
    // The tabs that show each controller. An idle controller that no tab shows is released, so its transcript can go.
    private readonly Dictionary<Guid, int> _shown = [];
    private readonly Dictionary<string, AgentDraft?> _liveDrafts = [];
    private readonly Dictionary<string, object> _draftSlotOwners = [];
    private readonly HashSet<Guid> _naming = [];
    // The editors of the project's open Agent tabs and their scenes, oldest first. Queued messages run in one of them.
    private readonly List<(IEditorContext Editor, object? Scene)> _editors = [];
    private Task _draftWrites = Task.CompletedTask;
    private Task _metadataWork = Task.CompletedTask;

    public string ProjectPath => path;
    public CancellationToken Lifetime => lifetime;
    public int RunningCount => _controllers.Values.Count(controller => controller.IsRunning);
    public bool HasWork => _controllers.Values.Any(controller => controller.IsRunning || controller.HasBackgroundWork);
    public event Action<Guid>? StateChanged;
    public event Action<Guid, AgentThreadMetadata?>? MetadataChanged;
    public event Action<Guid, DateTimeOffset?, DateTimeOffset?>? ActivityChanged;
    public event Action<Guid>? ActivityNotified;
    public event Action<string, AgentDraft?, object?>? DraftChanged;
    public event Action? FlushingDrafts;

    public AgentThreadController GetOrCreate(IAgentWorkspaceHost host, Guid threadId)
    {
        lifetime.ThrowIfCancellationRequested();
        if (!_controllers.TryGetValue(threadId, out var controller))
            _controllers.Add(threadId, controller = new(host, this, threadId));
        return controller;
    }

    public AgentThreadController? Find(Guid threadId) => _controllers.GetValueOrDefault(threadId);

    public bool HasSessions => _sessions.Count > 0;
    public bool HasScheduledMessages => _controllers.Values.Any(controller => controller.HasScheduledMessages);

    // Whether the project's sessions are closing, so no agent should go on in it by itself.
    public bool IsLeaving { get; private set; }

    public void TrackSession(AgentRuntimeManager runtime, Guid threadId) => _sessions[threadId] = runtime;

    public void Leave(string reason)
    {
        foreach (AgentThreadController controller in _controllers.Values.ToArray())
        {
            controller.CancelSchedule();
            if (controller.IsRunning)
                TrackMetadataWork(controller.StopAsync(reason));
        }
        IsLeaving = true;
        TrackMetadataWork(LeaveCoreAsync());
    }

    private async Task LeaveCoreAsync()
    {
        try
        {
            await CloseSessionsAsync();
        }
        finally
        {
            IsLeaving = false;
        }
    }

    // Each closes once its running turn has ended.
    private Task CloseSessionsAsync()
    {
        KeyValuePair<Guid, AgentRuntimeManager>[] sessions = [.. _sessions];
        _sessions.Clear();
        return Task.WhenAll(sessions.Select(session => session.Value.CloseSessionAsync(path, session.Key)));
    }

    public void AttachEditor(IEditorContext editor)
    {
        _editors.Add((editor, AgentQueuedMessage.SceneOf(editor)));
        ResolveQueuedEditors();
    }

    public void DetachEditor(IEditorContext editor)
    {
        int index = _editors.FindIndex(entry => ReferenceEquals(entry.Editor, editor));
        if (index >= 0)
            _editors.RemoveAt(index);
        ResolveQueuedEditors();
    }

    // The editor of the newest open Agent tab of the project, if any.
    public IEditorContext? NewestEditor => _editors.Count > 0 ? _editors[^1].Editor : null;

    // An open tab's editor of the scene (AgentQueuedMessage.SceneOf), or else of any.
    public IEditorContext? EditorOf(object? scene)
        => (scene is null ? null : _editors.FindLast(entry => Equals(entry.Scene, scene)).Editor) ?? NewestEditor;

    // A message keeps its editor while a tab shows it; otherwise it takes an open tab of its scene, then the newest open tab.
    public IEditorContext? ResolveEditor(AgentQueuedMessage message)
    {
        if (_editors.Exists(entry => ReferenceEquals(entry.Editor, message.Editor)))
            return message.Editor;
        return EditorOf(message.Scene) ?? message.Editor;
    }

    private void ResolveQueuedEditors()
    {
        foreach (var controller in _controllers.Values)
            controller.ResolveQueuedEditors();
    }

    public void PublishState(Guid threadId)
    {
        onRunningChanged?.Invoke();
        StateChanged?.Invoke(threadId);
    }

    public void PublishMetadata(AgentThreadMetadata thread)
    {
        Find(thread.Id)?.UpdateTitle(thread.Title);
        MetadataChanged?.Invoke(thread.Id, thread);
    }

    // Whether the thread is being given a new title.
    public bool IsNaming(Guid threadId) => _naming.Contains(threadId);

    public async Task RegenerateTitleAsync(AgentRuntimeManager runtime, Guid threadId, AgentProviderDescriptor provider)
    {
        if (!_naming.Add(threadId))
            return;
        StateChanged?.Invoke(threadId);
