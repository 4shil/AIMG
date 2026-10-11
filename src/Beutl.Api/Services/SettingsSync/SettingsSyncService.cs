using System.Globalization;
using System.Reactive.Linq;
using Avalonia.Threading;
using Beutl.Configuration;
using Beutl.Logging;
using Microsoft.Extensions.Logging;
using Reactive.Bindings;

namespace Beutl.Api.Services.SettingsSync;

// Syncs settings.json, the keyboard shortcuts and the documents it is given (#5087) between the environments of the
// signed-in account (#5086).
//
// An edit made here goes into an outbox in the home. A cycle takes sync.lock, reads each document, writes the outbox over
// it, uploads it when that changed it and applies here what differs. Everything not in the outbox follows the cloud, so a
// process with stale values, such as a second Beutl on the same home, catches up on its next cycle instead of pushing
// them.
//
// A full cycle reads every document. It runs at startup, on SyncNowAsync, when sync is turned on and when the account
// signs in again. A light cycle (#5189) first asks the server for the documents' revisions, and leaves alone each
// document whose revision is the one this process last applied and that the outbox has nothing for. It runs about two
// seconds after an edit, when the main window becomes active and ten minutes after the last cycle ended.
internal sealed partial class SettingsSyncService : IDisposable
{
    internal static readonly TimeSpan DebounceDelay = TimeSpan.FromSeconds(2);

    // The main window becoming active starts a cycle only when the last one ended longer ago than this.
    internal static readonly TimeSpan ActivationFloor = TimeSpan.FromSeconds(30);

    // A cycle starts this long after the last one ended, for as long as Beutl runs.
    internal static readonly TimeSpan PeriodicInterval = TimeSpan.FromMinutes(10);

    // A write that conflicts with another environment's is retried from the read this many times.
    internal const int MaxConflictRetries = 3;

    private readonly ILogger _logger = Log.CreateLogger<SettingsSyncService>();
    private readonly SettingsSyncLocalStore _store;
    private readonly GlobalConfiguration _configuration;
    private readonly SettingsSyncSettingsDocument _settings;
    // The documents a user turns on and off, in the order a cycle syncs them.
    private readonly SettingsSyncDocument[] _documents;
    private readonly Func<Action, Task> _runOnUiThread;
    private readonly TimeProvider _time;
    private readonly string _clientVersion;
    private readonly SettingsSyncEnvironmentFile _environment;
    private readonly ReactivePropertySlim<SettingsSyncStatus> _status = new(SettingsSyncStatus.Off);
    private readonly CancellationTokenSource _lifetime = new();
    // One cycle or operation at a time in this process; sync.lock does the same between processes.
    private readonly SemaphoreSlim _cycleGate = new(1, 1);
    private readonly object _gate = new();
    private readonly object _statusGate = new();
    private readonly IDisposable _accountSubscription;
    // The revision of each document this process last applied here, and of "environments" the one it last wrote to the
    // cache. Kept in memory and not taken from state.json, which every Beutl on the home shares: a second process must
    // still apply a revision the first one fetched. Guarded by _gate.
    private readonly Dictionary<string, long> _appliedRevisions = new(StringComparer.Ordinal);
    // Fires PeriodicInterval after a cycle ended. Every cycle's end arms it again, so cycles never pile up.
    private readonly ITimer _periodicTimer;
    private SettingsSyncAccount? _account;
    private TaskCompletionSource? _queuedCycle;
    // Whether the waiting cycle is a full one. A full request that joins a waiting light cycle makes it full.
    private bool _queuedCycleIsFull;
    // When the last cycle ended, as a timestamp of _time. Null until the first one has, which is the startup's.
    private long? _lastCycleEnded;
    private ITimer? _debounceTimer;
    private Task _triggeredSync = Task.CompletedTask;
    private bool _started;
    private bool _syncing;
    // Whether this process has written its environment's lastSyncAt, which it does once at startup and then hourly.
    private bool _environmentTouched;
    private bool _disposed;
    private volatile SettingsSyncEditScope _editScope;

    internal SettingsSyncService(
        SettingsSyncLocalStore store,
        GlobalConfiguration configuration,
        ContextCommandManager? commands,
        IObservable<SettingsSyncAccount?> accounts,
        Func<Action, Task> runOnUiThread,
        TimeProvider timeProvider,
        SettingsSyncEnvironmentIdentity identity,
        string clientVersion,
        IReadOnlyList<SettingsSyncDocument>? additionalDocuments = null,
        ISettingsSyncPackageSource? packages = null)
    {
        _store = store;
        _configuration = configuration;
        _runOnUiThread = runOnUiThread;
        _time = timeProvider;
        _clientVersion = clientVersion;
        _packages = packages;
        // Before anything is recorded: a new environment drops the outbox it inherits.
        _environment = SettingsSyncEnvironmentIdentity.LoadOrCreate(store, identity);
        _settings = new SettingsSyncSettingsDocument(configuration);
        List<SettingsSyncDocument> documents = [_settings];
        if (commands is not null)
            documents.Add(new SettingsSyncKeymapDocument(commands, _environment.Os));

        // Those of other assemblies, such as the prompt library's (#5087), sync after this assembly's.
        documents.AddRange(additionalDocuments ?? []);
        CheckPartPrefixes(documents);
        _documents = [.. documents];
        foreach (SettingsSyncDocument document in _documents)
        {
            document.LocalChanged += OnLocalChanged;
            if (document is SettingsSyncCompositeDocument composite)
                composite.LocalChangeSuspected += OnLocalChangeSuspected;

            document.LocalSourceAdded += OnLocalSourceAdded;
        }

        // Not armed until a cycle has ended.
        _periodicTimer = _time.CreateTimer(
            _ => Trigger(full: false), null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        PublishStatus();
        _accountSubscription = accounts.Subscribe(OnAccountChanged);
    }

    // Raised on the UI thread when a sync changed the UI language, which applies after a restart.
    public event EventHandler<CultureInfo>? UICultureChangedBySync;

    public IReadOnlyReactiveProperty<SettingsSyncStatus> Status => _status;

    public string EnvironmentId => _environment.Id;

    public string EnvironmentName
    {
        get
        {
            lock (_gate)
                return _environment.Name;
        }
    }

    // The documents a user can turn on and off.
    public IReadOnlyList<string> Documents => [.. _documents.Select(document => document.Name)];

    // How an edit of a Shared key is recorded; the Settings dialog sets it from its scope selector (#5089).
    public SettingsSyncEditScope EditScope
    {
        get => _editScope;
        set => _editScope = value;
    }

    // The cycle the last trigger started (an edit's window closing, a sign-in, the main window becoming active, or the
    // timer), for tests that advance a fake clock, sign in or activate.
    internal Task LastTriggeredSync
    {
        get
        {
            lock (_gate)
                return _triggeredSync;
        }
    }

    // The app's service: the signed-in account's documents on the server, this machine's home and the UI thread. Null when
    // the home's sync files cannot be used, which leaves sync unavailable for the session. The additional documents are
    // the service's from here on: it disposes them, also when it could not be created.
    internal static SettingsSyncService? Create(
        BeutlApiApplication app, GlobalConfiguration configuration, ContextCommandManager commands, string homeDirectory,
        IReadOnlyList<SettingsSyncDocument>? additionalDocuments = null)
    {
        try
        {
            string version = BeutlApplication.Version;
            string deviceName = NativeOAuthClient.DeviceName(Environment.MachineName);
            IObservable<SettingsSyncAccount?> accounts = app.AuthenticatedUser.Select(user => user is null
                ? null
                : new SettingsSyncAccount(user.Profile.Id, new ApiSettingsSyncServer(app, user, deviceName, version)));
            return new SettingsSyncService(
                new SettingsSyncLocalStore(homeDirectory, BeutlApiApplication.SettingsSyncServerKey),
                configuration,
                commands,
                accounts,
                RunOnUiThread,
                TimeProvider.System,
                SettingsSyncEnvironmentIdentity.ForThisMachine(homeDirectory),
                version,
                additionalDocuments,
                new ApiSettingsSyncPackageSource(app));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Log.CreateLogger<SettingsSyncService>().LogError(
                ex, "Settings sync is unavailable, because its files in the home could not be used.");
            foreach (SettingsSyncDocument document in additionalDocuments ?? [])
                document.Dispose();

            return null;
        }
    }

    private static Task RunOnUiThread(Action action)
    {
        if (Dispatcher.UIThread.CheckAccess())
        {
            action();
            return Task.CompletedTask;
        }

        return Dispatcher.UIThread.InvokeAsync(action).GetTask();
    }

    // Called once the startup's sign-in has finished. Until then a sign-in is the startup's own, which this cycle covers.
    public void Start()
    {
        lock (_gate)
        {
            if (_started || _disposed)
                return;

            _started = true;
        }

        _ = SyncNowAsync();
    }

    // Runs a full cycle after the one running, if any; requests made while one waits share it. It completes when the
    // cycle has, and never throws: errors go to Status.
    public Task SyncNowAsync() => QueueCycle(full: true);

    // The main window became active (#5189): a light cycle fetches what other environments changed, unless a cycle is
    // waiting or running or the last one ended within ActivationFloor. Called on the UI thread, so this touches neither
    // the home's files nor the network: the cycle starts on the thread pool.
    public void OnMainWindowActivated()
    {
        lock (_gate)
        {
            if (_disposed || _queuedCycle is not null || _cycleGate.CurrentCount == 0
                || _lastCycleEnded is not { } ended || _time.GetElapsedTime(ended) <= ActivationFloor)
            {
                return;
            }
        }

        Trigger(full: false, onThreadPool: true);
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed)
                return;

            _disposed = true;
            _debounceTimer?.Dispose();
            _debounceTimer = null;
            _periodicTimer.Dispose();
        }

        // A running cycle is canceled rather than waited for: it may be waiting for the UI thread that disposes this.
        _lifetime.Cancel();
        _accountSubscription.Dispose();
        foreach (SettingsSyncDocument document in _documents)
        {
            document.LocalChanged -= OnLocalChanged;
            if (document is SettingsSyncCompositeDocument composite)
                composite.LocalChangeSuspected -= OnLocalChangeSuspected;

            document.LocalSourceAdded -= OnLocalSourceAdded;
            document.Dispose();
        }
    }

    // Queues a cycle after the one running, if any. Requests made while one waits share it, and it is a full one when
    // any of them asked for one. onThreadPool starts it there, for a caller that must not wait for the home's files.
    private Task QueueCycle(bool full, bool onThreadPool = false)
    {
        TaskCompletionSource queued;
        lock (_gate)
        {
            if (_disposed)
                return Task.CompletedTask;

            if (_queuedCycle is { } waiting)
            {
                _queuedCycleIsFull |= full;
                return waiting.Task;
            }

            queued = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _queuedCycle = queued;
            _queuedCycleIsFull = full;
        }

        _ = onThreadPool ? Task.Run(() => RunQueuedCycleAsync(queued)) : RunQueuedCycleAsync(queued);
        return queued.Task;
    }

    private async Task RunQueuedCycleAsync(TaskCompletionSource queued)
    {
        try
        {
            await _cycleGate.WaitAsync(_lifetime.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            ClearQueued(queued);
            queued.TrySetResult();
            return;
        }

        // From here, a new request queues the next cycle.
        bool full = ClearQueued(queued);
        try
        {
            await RunCycleAsync(full, _lifetime.Token).ConfigureAwait(false);
            // After the cycle released sync.lock, so that another process on the home is not kept waiting.
            await SuggestPackagesAsync(Volatile.Read(ref _account), _lifetime.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "A settings sync cycle failed.");
        }
        finally
        {
            // Before the gate opens, so that an activation never finds neither a running cycle nor one that just ended.
            OnCycleEnded();
            _cycleGate.Release();
            queued.TrySetResult();
        }
    }

    // Takes the cycle off the queue, and tells whether it is a full one.
    private bool ClearQueued(TaskCompletionSource queued)
    {
