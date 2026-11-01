using System.Text.Json;
using Avalonia.Threading;
using Beutl.Audio;
using Beutl.Graphics;
using Beutl.Graphics.Shapes;
using Beutl.Logging;
using Beutl.Media;
using Beutl.ProjectSystem;
using Beutl.RemoteControl;
using Microsoft.Extensions.Logging;

namespace Beutl.Services;

// The timeline overview of the phone's preview screen (#5550): each session's view of one scene of each project it
// subscribed to, sent again when it changes. A subscription ends when the phone unsubscribes or closes the project,
// when its session ends, and when the project is no longer loaded.
internal sealed class RemoteTimelines : IAsyncDisposable
{
    private readonly IRemoteSceneSource _scenes;
    private readonly RemoteProjectCatalog _catalog;
    // The scene a session plays in a project, which the timeline shows unless the phone names another.
    private readonly Func<RemoteSession, string, string?> _playedScene;
    private readonly TimeSpan _settle;
    private readonly RemoteSessionProjects<RemoteTimelineWatch> _projects;

    public RemoteTimelines(IRemoteSceneSource scenes, RemoteProjectCatalog catalog, Func<RemoteSession, string, string?> playedScene,
        TimeSpan? settle = null)
    {
        _scenes = scenes;
        _catalog = catalog;
        _playedScene = playedScene;
        _settle = settle ?? TimeSpan.FromMilliseconds(250);
        _projects = new RemoteSessionProjects<RemoteTimelineWatch>(watch => watch.DisposeAsync());
        _scenes.ProjectUnloaded += OnProjectUnloaded;
    }

    // The subscriptions now, for tests.
    internal IReadOnlyList<RemoteTimelineWatch> Active
    {
        get => _projects.Active;
    }

    public void Register(RemoteMethods methods)
    {
        const string capability = RemoteTimelineMethods.Capability;
        methods.Add<RemoteTimelineParams, RemoteTimelineOverview>(capability, RemoteTimelineMethods.Subscribe, SubscribeAsync);
        methods.Add<RemoteTimelineParams, object?>(capability, RemoteTimelineMethods.Unsubscribe,
            async (session, parameters, _) =>
            {
                await EndAsync(session, parameters.ProjectId).ConfigureAwait(false);
                return null;
            });
    }

    // The phone left the project (projects/close).
    public Task CloseProjectAsync(RemoteSession session, string projectId) => EndAsync(session, projectId);

    private async Task EndAsync(RemoteSession session, string projectId)
    {
        RemoteTimelineWatch? watch = _projects.Close(session, projectId);
        if (watch is not null) await watch.DisposeAsync().ConfigureAwait(false);
    }

    private async Task<RemoteTimelineOverview> SubscribeAsync(RemoteSession session, RemoteTimelineParams parameters,
        CancellationToken cancellationToken)
    {
        string projectId = parameters.ProjectId;
        long closes = _projects.CloseCount(session, projectId);
        string file = await _catalog.GetFileAsync(projectId, cancellationToken).ConfigureAwait(false);
        _projects.TryGet(session, projectId, out RemoteTimelineWatch? existing);
        string? scenePath = parameters.Scene ?? _playedScene(session, projectId);
        var found = await _scenes.FindSceneAsync(file, scenePath, cancellationToken).ConfigureAwait(false);
        if (found is null)
        {
            await EndAsync(session, projectId).ConfigureAwait(false);
            throw new RemoteRpcException(RemoteErrorCodes.ProjectNotOpen, "The project is not loaded. Open it with projects/open first.");
        }

        if (existing is null || !ReferenceEquals(existing.Scene, found.Scene))
        {
            var created = new RemoteTimelineWatch(projectId, found.Scene, found.Path, _settle,
                overview => session.NotifyAs(RemoteTimelineMethods.Changed, overview));
            await created.StartAsync().ConfigureAwait(false);
            RemoteSessionInsertOutcome outcome = _projects.AddOrReplace(session, projectId, closes, created,
                out RemoteTimelineWatch? replaced);
            if (replaced is not null) await replaced.DisposeAsync().ConfigureAwait(false);
            if (outcome != RemoteSessionInsertOutcome.Added)
            {
                await created.DisposeAsync().ConfigureAwait(false);
                if (outcome == RemoteSessionInsertOutcome.ClosedOrDisposed) throw new RemoteSessionClosedException("The session ended.");
                throw new RemoteRpcException(RemoteErrorCodes.ProjectNotOpen, "The phone closed the project meanwhile.");
            }
            _projects.Track(session);
            try
            {
                return await created.CurrentAsync(cancellationToken).ConfigureAwait(false);
            }
            catch
            {
                // The first overview failed (the phone cancelled, say): drop this watch unless another request has
                // already replaced it, so no watch stays attached that never sends.
                bool removed = _projects.TryRemoveIfSame(session, projectId, created);
                if (removed) await created.DisposeAsync().ConfigureAwait(false);
                throw;
            }
        }
        return await existing.CurrentAsync(cancellationToken).ConfigureAwait(false);
    }

    // The desktop closed the project, so the scenes the phones watch are going away.
    private void OnProjectUnloaded(Project project)
    {
        var scenes = project.Items.OfType<Scene>().ToHashSet();
        foreach (var watch in _projects.RemoveWhere(watch => scenes.Contains(watch.Scene)))
            _ = watch.DisposeAsync().AsTask();
    }

    public async ValueTask DisposeAsync()
    {
        _scenes.ProjectUnloaded -= OnProjectUnloaded;
        foreach (var watch in _projects.DisposeAll())
            await watch.DisposeAsync().ConfigureAwait(false);
    }
}

// One phone's view of a scene's timeline. An edit only marks it out of date: the overview is read again at most once
// per settle time while edits go on, and sent only when it differs from what the phone has. Reading it takes the
// scene's elements once, on the UI thread; sorting and sizing them happens off it.
internal sealed class RemoteTimelineWatch : IAsyncDisposable
{
    // The longest element name sent.
    internal const int MaxNameLength = 200;

    // The largest overview, with room for the JSON-RPC message around it.
    internal const int MaxOverviewBytes = RemoteProtocol.MaxMessageBytes - 4 * 1024;

    private static readonly ILogger s_logger = Log.CreateLogger<RemoteTimelineWatch>();
    private readonly TimeSpan _settle;
    private readonly Action<RemoteTimelineOverview> _changed;
    private readonly object _gate = new();
    private readonly SemaphoreSlim _build = new(1, 1);
    private readonly CancellationTokenSource _stop = new();
    private bool _attached;
    private bool _started;
    private bool _queued;
    private bool _disposed;
    // Counts the edits, so one made while the first overview was read is not lost.
    private long _changes;
    private byte[] _sent = [];
    private int _builds;

    internal RemoteTimelineWatch(string projectId, Scene scene, string scenePath, TimeSpan settle,
        Action<RemoteTimelineOverview> changed)
    {
        ProjectId = projectId;
        Scene = scene;
        ScenePath = scenePath;
        _settle = settle;
        _changed = changed;
    }

    internal string ProjectId { get; }

    internal Scene Scene { get; }

    internal string ScenePath { get; }

    // How many times the overview was read, for tests.
    internal int Builds => Volatile.Read(ref _builds);

    internal Task StartAsync() => OnUIThreadAsync(Attach);

    // The overview now, which later notifications are compared with.
    internal async Task<RemoteTimelineOverview> CurrentAsync(CancellationToken cancellationToken)
    {
        await _build.WaitAsync(cancellationToken).ConfigureAwait(false);
        RemoteTimelineOverview overview;
        bool refresh;
        try
        {
            long changes;
            lock (_gate) changes = _changes;
            (overview, byte[] bytes) = await BuildAsync(cancellationToken).ConfigureAwait(false);
            lock (_gate)
            {
                _sent = bytes;
                _started = true;
                refresh = _changes != changes && !_queued && !_disposed;
                _queued |= refresh;
            }
        }
        finally { _build.Release(); }
        if (refresh) _ = FlushAsync();
        return overview;
    }

    private void Attach()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _attached = true;
        }
        Scene.Edited += OnSceneEdited;
        Scene.Start.ValueChanged += OnSceneTimeChanged;
        Scene.Duration.ValueChanged += OnSceneTimeChanged;
        Scene.FrameRate.ValueChanged += OnFrameRateChanged;
        // Names and colors are the editor's alone, so changing them raises no Edited.
        Scene.Children.Attached += OnElementAttached;
        Scene.Children.Detached += OnElementDetached;
        foreach (Element element in Scene.Children) Watch(element);
        Scene.Layers.Attached += OnLayerAttached;
        Scene.Layers.Detached += OnLayerDetached;
        foreach (TimelineLayer layer in Scene.Layers) layer.Name.ValueChanged += OnNameChanged;
    }

    private void Detach()
    {
        lock (_gate)
        {
            if (!_attached) return;
            _attached = false;
        }
        Scene.Edited -= OnSceneEdited;
        Scene.Start.ValueChanged -= OnSceneTimeChanged;
        Scene.Duration.ValueChanged -= OnSceneTimeChanged;
        Scene.FrameRate.ValueChanged -= OnFrameRateChanged;
        Scene.Children.Attached -= OnElementAttached;
        Scene.Children.Detached -= OnElementDetached;
        foreach (Element element in Scene.Children) Unwatch(element);
