using Avalonia.Threading;
using Beutl.Configuration;
using Beutl.Editor;
using Beutl.Editor.Components.FileBrowserTab.Services;
using Beutl.Logging;
using Beutl.Media.Decoding;
using Beutl.Media.Proxy;
using Beutl.ProjectSystem;
using Microsoft.Extensions.Logging;

namespace Beutl.Services;

internal sealed class ProxyMediaServices : IAsyncDisposable
{
    private readonly INotificationService _notifications;
    private readonly DecoderRegistry _decoders;

    // Host free-disk headroom kept on the store drive, independent of MaxTotalBytes.
    private const long DefaultMinFreeDiskBytes = 2L * 1024 * 1024 * 1024;

    // Per-swap jump in the resolver version base. Far larger than the per-source bumps a single store
    // issues in a session, so a reader's cached version can never coincide across a store-root swap.
    private const long ResolverVersionOffsetStep = 1L << 40;

    private const string NotificationTitle = "Proxy media";

    private static readonly ILogger s_logger = Log.CreateLogger<ProxyMediaServices>();
    private static readonly IReadOnlySet<string> s_noOpenProjectSources = new HashSet<string>();

    // Set once shutdown starts. Only then must source collection skip the UI-thread marshal: app exit
    // awaits the queue drain while the drain-path sweep would await the UI thread -> deadlock. During
    // normal generation the UI thread is not blocked on the drain, so marshaling is safe (and keeps a
    // consistent snapshot), so this stays false there.
    private volatile bool _disposing;

    private bool _disposed;
    private int _diskPressureSweepActive;
    private IDisposable? _configSubscription;
    // Tracks the disposal of queues replaced by a store-root change so shutdown can await them; each new
    // change chains onto the previous so DisposeAsync awaiting the latest awaits them all.
    private Task _replacedQueueDisposal = Task.CompletedTask;
    // The live config, so a rejected store-root rebuild can revert the persisted path to the last-good one.
    private ProxyStoreConfig? _config;
    // Monotonically increasing base for each rebuilt resolver's source versions, so a store-root swap
    // makes every open reader observe a version bump and reopen against the new store.
    private long _resolverVersionOffset;

    public ProxyMediaServices(GlobalConfiguration configuration, INotificationService notifications, DecoderRegistry decoders)
    {
        _notifications = notifications;
        _decoders = decoders;
        ArgumentNullException.ThrowIfNull(configuration);
        ProxyStoreConfig config = configuration.ProxyStoreConfig;
        _config = config;
        (ProxyStore store, ProxyResolver resolver, ProxyJobQueue queue, ProxyEvictionService evictionService) =
            BuildServicesWithFallback(config);
        Store = store;
        Resolver = resolver;
        Queue = queue;
        EvictionService = evictionService;
        StoreFacade = new StableProxyStoreFacade(store);
        ResolverFacade = new StableProxyResolverFacade(resolver);
        QueueFacade = new StableProxyQueueFacade(queue);
        CapInfoFacade = new StableProxyCapInfoFacade(evictionService);
        Queue.JobChanged += OnJobChanged;
        // A proxy extension registers its generator factory after this queue is built and unregisters it
        // on unload; drop the queue's cached generator on either so it re-resolves and never keeps
        // rooting or invoking an unloaded extension's generator.
        ProxyGeneratorRegistry.Changed += OnGeneratorRegistryChanged;
        _decoders.ProxyResolver = resolver;

        // A store-root change rebuilds the pipeline; a cap change only retargets eviction, as a rebuild
        // would cancel in-flight generation. Both apply synchronously on the UI thread, so the service
        // fields are never torn, and Skip(1) drops the replay of the current value.
        _configSubscription = new CompositeDisposable(
            config.StoreRootPath.GetObservable().Skip(1)
                .Subscribe(_ => ReinitializeStore(config.StoreRootPath.Value, config.MaxTotalBytes.Value)),
            config.MaxTotalBytes.GetObservable().Skip(1)
                .Subscribe(_ => UpdateEvictionCap(config.MaxTotalBytes.Value)));

        _ = Task.Run(() => ReconcileAndSweepAsync(store, evictionService));
    }

    private void OnGeneratorRegistryChanged(object? sender, EventArgs e) => Queue.InvalidateGenerator();

    public ProxyStore Store { get; private set; }

    public ProxyResolver Resolver { get; private set; }

    public ProxyJobQueue Queue { get; private set; }

    public ProxyEvictionService EvictionService { get; private set; }

    // Swap-stable views handed to editor ViewModels; the backing service is rebuilt on a store-root /
    // cap change while the facade instance the ViewModel cached (and subscribed to) stays put.
    public StableProxyStoreFacade StoreFacade { get; }

    public StableProxyResolverFacade ResolverFacade { get; }

    public StableProxyQueueFacade QueueFacade { get; }

    public StableProxyCapInfoFacade CapInfoFacade { get; }

    private (ProxyStore Store, ProxyResolver Resolver, ProxyJobQueue Queue, ProxyEvictionService Eviction)
        BuildServices(string storeRootPath, long maxTotalBytes, long resolverVersionOffset)
    {
        var store = new ProxyStore(storeRootPath);
        var resolver = new ProxyResolver(store, resolverVersionOffset);
        ProxyJobQueue queue = null!;
        var eviction = new ProxyEvictionService(
            store,
            resolver,
            maxTotalBytes,
            result => _notifications.ShowInformation(
                NotificationTitle,
                $"Evicted {result.RemovedCount} proxy file(s), reclaimed {MediaFileInfo.FormatFileSize(result.ReclaimedBytes)}."),
            minFreeDiskBytes: DefaultMinFreeDiskBytes,
            openProjectSourceProvider: CollectOpenProjectSources,
            isGenerationActive: (source, preset, deinterlace) => queue.IsGenerating(source, preset, deinterlace));
        queue = new ProxyJobQueue(ResolveGeneratorFactory(store, eviction), store);
        return (store, resolver, queue, eviction);
    }

    // Case-insensitive on Windows/macOS, whose filesystems are, so a case-only difference is not a move.
    private static StringComparison StorePathComparison
        => OperatingSystem.IsWindows() || OperatingSystem.IsMacOS()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;

    private (ProxyStore Store, ProxyResolver Resolver, ProxyJobQueue Queue, ProxyEvictionService Eviction)
        BuildServicesWithFallback(ProxyStoreConfig config)
    {
        // Read once: the fallback below compares this value with the default.
        string storeRootPath = config.StoreRootPath.Value;
        try
        {
            return BuildServices(storeRootPath, config.MaxTotalBytes.Value, resolverVersionOffset: 0);
        }
        catch (Exception ex)
        {
            // A persisted store path can be unusable (an existing file, permission-denied). Fall back to
            // the default location so proxy services still initialize and the config subscriptions install
            // — the user can correct the path in Settings without a restart — and repair the persisted
            // value. If the default itself is the unusable path there is nothing better, so rethrow.
            if (string.Equals(storeRootPath, Path.GetFullPath(ProxyStoreConfig.DefaultStoreRootPath), StorePathComparison))
                throw;

            s_logger.LogWarning(ex, "Opening the proxy store at '{Path}' failed; falling back to the default location.", storeRootPath);
            _notifications.ShowWarning(
                NotificationTitle,
                "The proxy store location could not be opened. Using the default location instead.");
            config.StoreRootPath.Value = ProxyStoreConfig.DefaultStoreRootPath;
            return BuildServices(config.StoreRootPath.Value, config.MaxTotalBytes.Value, resolverVersionOffset: 0);
        }
    }

    // Resolved lazily: extensions register generators after this queue is built. The headroom wrapper
    // runs right before the encoder writes, so eviction can make room first, and it implements
    // IProxyGeneratorAvailability only when the generator does, because the queue type-tests for it.
    private Func<IProxyGenerator?> ResolveGeneratorFactory(ProxyStore store, ProxyEvictionService eviction)
    {
        return () =>
        {
            IProxyGeneratorFactory? factory = ProxyGeneratorRegistry.Enumerate().FirstOrDefault();
            if (factory is null)
                return null;

            IProxyGenerator generator = factory.Create(store, _decoders);
            return generator is IProxyGeneratorAvailability
                ? new AvailabilityAwareDiskHeadroomProxyGenerator(generator, eviction)
                : new DiskHeadroomProxyGenerator(generator, eviction);
        };
    }

    // A cap-only change retargets the live eviction threshold in place — no store/queue teardown, so
    // in-flight generation is untouched — then sweeps once so a lowered cap takes effect immediately.
    private void UpdateEvictionCap(long maxTotalBytes)
    {
        if (_disposed)
            return;

        EvictionService.MaxTotalBytes = maxTotalBytes;
        _ = Task.Run(() => SweepBestEffort(EvictionService));
    }

    private void ReinitializeStore(string storeRootPath, long maxTotalBytes)
    {
        if (_disposed)
            return;

        // The config observable can fire more than once for a single edit; a rebuild for the path the
        // live store already serves would needlessly dispose the queue (cancelling in-flight jobs) and
        // re-emit a Reset. Compare the resolved paths and skip a no-op, so a case-only difference is not
        // treated as a move.
        if (string.Equals(Store.StoreRootPath, Path.GetFullPath(storeRootPath), StorePathComparison))
        {
            UpdateEvictionCap(maxTotalBytes);
            return;
        }

        // Swap on this (the config setter's) thread so consumers reading the service's fields never
        // observe a torn mix. The old queue is drained off-thread: its drain path marshals
        // project-graph reads through the UI thread, so awaiting it here would deadlock like shutdown.
        // A strictly larger version offset makes every open reader (even one caching version 0 from the
        // old store's startup index) observe a bump and reopen against the new store.
        long versionOffset = Interlocked.Add(ref _resolverVersionOffset, ResolverVersionOffsetStep);
        ProxyStore newStore;
        ProxyResolver newResolver;
        ProxyJobQueue newQueue;
        ProxyEvictionService newEviction;
        try
        {
            (newStore, newResolver, newQueue, newEviction) = BuildServices(storeRootPath, maxTotalBytes, versionOffset);
        }
        catch (Exception ex)
        {
            // Building the store opens/creates its directory, which throws for a rejected path (an existing
            // file, a permission-denied location). Keep the live store on the old path and report the
            // rejection instead of letting the exception escape the config setter and tear nothing down.
            s_logger.LogWarning(ex, "Rebuilding the proxy store at '{Path}' failed; keeping the previous store.", storeRootPath);
            _notifications.ShowWarning(
                NotificationTitle,
                $"The proxy store location '{storeRootPath}' could not be opened. Keeping the previous location.");
            // Revert the persisted path to the last-good one so GlobalConfiguration's auto-save does not
            // write an unopenable store path to settings.json, which would fail proxy init on next launch.
            // The revert re-enters here with the current path and no-ops on the equality guard above.
            if (_config is { } config && !string.Equals(config.StoreRootPath.Value, Store.StoreRootPath, StorePathComparison))
                config.StoreRootPath.Value = Store.StoreRootPath;
            return;
        }

        ProxyJobQueue oldQueue = Queue;
        ProxyResolver oldResolver = Resolver;

        oldQueue.JobChanged -= OnJobChanged;
        Store = newStore;
        Resolver = newResolver;
        Queue = newQueue;
