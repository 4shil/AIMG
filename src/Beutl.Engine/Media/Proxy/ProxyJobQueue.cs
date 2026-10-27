using System.Runtime.ExceptionServices;
using System.Threading.Channels;

using Beutl.Logging;
using Beutl.Media.Decoding;

using Microsoft.Extensions.Logging;

namespace Beutl.Media.Proxy;

public sealed partial class ProxyJobQueue : IProxyJobQueue
{
    private static readonly ILogger s_logger = Log.CreateLogger("ProxyJobQueue");
    private static readonly TimeSpan s_defaultMinUnavailableBackoff = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan s_defaultMaxUnavailableBackoff = TimeSpan.FromSeconds(30);
    private readonly Func<IProxyGenerator?> _generatorProvider;
    private IProxyGenerator? _generator;
    private IProxyGeneratorAvailability? _generatorAvailability;
    private long _generatorVersion;
    private readonly IProxyStore? _store;
    private readonly Channel<WorkItem> _channel;
    private readonly CancellationTokenSource _disposeCts = new();
    private readonly Dictionary<(ProxyFingerprint Source, ProxyPreset Preset, VideoDeinterlaceOptions Deinterlace), WorkItem> _itemsByKey = [];
    private readonly List<WorkItem> _items = [];
    private readonly Lock _lock = new();
    private readonly Task _drainTask;
    private readonly TimeSpan _minUnavailableBackoff;
    private readonly TimeSpan _maxUnavailableBackoff;
    private TaskCompletionSource? _resumeAfterGeneratorUnavailable;
    private int _consecutiveUnavailable;
    private bool _disposed;

    public ProxyJobQueue(IProxyGenerator generator)
        : this(EagerProvider(generator), store: null)
    {
    }

    public ProxyJobQueue(IProxyGenerator generator, IProxyStore? store)
        : this(EagerProvider(generator), store, s_defaultMinUnavailableBackoff, s_defaultMaxUnavailableBackoff)
    {
    }

    internal ProxyJobQueue(
        IProxyGenerator generator,
        IProxyStore? store,
        TimeSpan minUnavailableBackoff,
        TimeSpan maxUnavailableBackoff)
        : this(
            EagerProvider(generator),
            store,
            minUnavailableBackoff,
            maxUnavailableBackoff)
    {
    }

    /// <summary>
    /// Constructs the queue with a generator resolved from <paramref name="generatorProvider"/> on first dispatch, so an
    /// extension can register it later; while the provider returns null, jobs stay queued and are re-probed.
    /// </summary>
    public ProxyJobQueue(Func<IProxyGenerator?> generatorProvider, IProxyStore? store)
        : this(generatorProvider, store, s_defaultMinUnavailableBackoff, s_defaultMaxUnavailableBackoff)
    {
    }

    internal ProxyJobQueue(
        Func<IProxyGenerator?> generatorProvider,
        IProxyStore? store,
        TimeSpan minUnavailableBackoff,
        TimeSpan maxUnavailableBackoff)
    {
        ArgumentNullException.ThrowIfNull(generatorProvider);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(minUnavailableBackoff, TimeSpan.Zero);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxUnavailableBackoff, minUnavailableBackoff);

        _generatorProvider = generatorProvider;
        _store = store;
        _minUnavailableBackoff = minUnavailableBackoff;
        _maxUnavailableBackoff = maxUnavailableBackoff;
        // Unbounded: each queued item needs exactly one wake permit, and the drain (single reader,
        // MaxConcurrency 1) consumes one per dispatch. Items already live in _items — deduplicated by
        // (source, preset) — so the channel is a pure wake signal, not the memory bound. A bounded
        // channel would instead deadlock a bulk enqueue: the single drain parks on generator
        // unavailability, the channel fills, and the sequential producer blocks forever on the write.
        _channel = Channel.CreateUnbounded<WorkItem>(new UnboundedChannelOptions
        {
            SingleReader = true,
            SingleWriter = false,
        });
        _drainTask = Task.Run(DrainAsync);
    }

    // Wraps a concrete generator as a provider for the eager constructors; a null generator throws at construction.
    private static Func<IProxyGenerator?> EagerProvider(IProxyGenerator generator)
    {
        ArgumentNullException.ThrowIfNull(generator);
        return () => generator;
    }

    // Resolves and caches the generator on first dispatch. The drain task is the only caller, but
    // InvalidateGenerator can run concurrently from the registry-changed callback, so the shared fields
    // are guarded by _lock. The availability subscription is taken out here so an extension-registered
    // generator that loads after the queue is constructed still drives the queue's resume/backoff.
    private IProxyGenerator? ResolveGenerator()
    {
        long version;
        lock (_lock)
        {
            if (_generator is { } cached)
                return cached;

            version = _generatorVersion;
        }

        // Resolve outside _lock: the provider enumerates ProxyGeneratorRegistry (its own lock) and may
        // run plugin code, so holding _lock here risks a lock-order deadlock against InvalidateGenerator.
        IProxyGenerator? generator = _generatorProvider();
        if (generator is null)
            return null;

        lock (_lock)
        {
            if (_generator is { } raced)
                return raced;

            if (_generatorVersion != version)
                // Invalidated while we were resolving: the generator we got may be the just-removed one.
                // Discard it (do not cache/subscribe) so the next dispatch re-resolves against the
                // current registry; the drain treats null as "no generator yet" and retries.
                return null;

            _generator = generator;
            _generatorAvailability = generator as IProxyGeneratorAvailability;
            if (_generatorAvailability != null)
                _generatorAvailability.AvailabilityChanged += OnGeneratorAvailabilityChanged;
            return generator;
        }
    }

    /// <summary>
    /// Drops the cached generator so the next dispatch re-resolves it, for example after its extension unloads.
    /// Idempotent and safe to call from any thread.
    /// </summary>
    public void InvalidateGenerator()
    {
        IProxyGeneratorAvailability? previous;
        lock (_lock)
        {
            _generatorVersion++;
            previous = _generatorAvailability;
            _generator = null;
            _generatorAvailability = null;
        }

        if (previous != null)
            previous.AvailabilityChanged -= OnGeneratorAvailabilityChanged;
    }

    public int MaxConcurrency => 1;

    public event EventHandler<ProxyJobChangedEventArgs>? JobChanged;

    // Synchronous despite the ValueTask that IProxyJobQueue requires: the item is registered under the lock and the
    // channel write is a non-blocking TryWrite.
    public ValueTask<ProxyJob> EnqueueAsync(
        ProxyFingerprint source,
        ProxyPreset preset,
        int priority = 0,
        CancellationToken cancellationToken = default,
        VideoDeinterlaceOptions deinterlace = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        var key = (source, preset, Deinterlace: deinterlace.Normalize());
        WorkItem? newItem = null;
        ProxyJob? existingJob = null;
        bool promoted = false;
        lock (_lock)
        {
            if (_itemsByKey.TryGetValue(key, out WorkItem? existing))
            {
                if (!IsTerminal(existing.Job.Status))
                {
                    existingJob = existing.Job;
                    if (priority > existingJob.Priority)
                    {
                        existingJob.Priority = priority;
                        promoted = true;
                    }
                }
                else
                {
                    // A terminal entry for this key stays parked in the map until its drain loop calls
                    // Remove; drop it now so the replacement can take the key without Add throwing on
                    // the duplicate. Remove's ReferenceEquals guard keeps that later call a no-op.
                    _itemsByKey.Remove(key);
                    _items.Remove(existing);
                }
            }

            if (existingJob == null)
            {
                var cts = CancellationTokenSource.CreateLinkedTokenSource(_disposeCts.Token);
                ProxyJob? job = null;
                var progress = new Progress<ProxyJobProgress>(value =>
                {
                    job!.LatestProgress = value;
                    OnJobChanged(job, ProxyJobChangeKind.Progressed);
                });
                job = new ProxyJob(
                    source,
                    preset,
                    progress,
                    cts.Token,
                    priority,
                    key.Deinterlace);

                newItem = new WorkItem(job, cts);
                _itemsByKey.Add(key, newItem);
                _items.Add(newItem);
            }
        }

        if (existingJob != null)
        {
            if (promoted)
            {
                OnJobChanged(existingJob, ProxyJobChangeKind.Enqueued);
            }
            return new ValueTask<ProxyJob>(existingJob);
        }

        WorkItem item = newItem!;
        if (cancellationToken.IsCancellationRequested || item.Token.IsCancellationRequested)
        {
            // Already canceled at enqueue (caller token or a Dispose/CancelAll that beat us here): do
            // not publish a job. Complete it first so a deduplicated caller holding this ProxyJob sees a
            // terminal transition instead of a permanent Queued.
            RetireCanceled(item);
            cancellationToken.ThrowIfCancellationRequested();
            throw new OperationCanceledException(item.Token);
        }

        // The item is already tracked in _items, so the channel entry is only the wake permit the drain
        // consumes to dispatch it. Publish before the write so a permit read cannot race an unpublished
        // item. TryWrite on the unbounded channel always succeeds and never blocks, so a bulk
        // GenerateAll cannot deadlock the caller even while the drain is parked on unavailability.
        lock (_lock)
        {
            item.Published = true;
        }

        _channel.Writer.TryWrite(item);
        OnJobChanged(item.Job, ProxyJobChangeKind.Enqueued);
        return new ValueTask<ProxyJob>(item.Job);
    }

    public IReadOnlyList<ProxyJob> Pending()
    {
        lock (_lock)
        {
            return _items
                .Select(static i => i.Job)
                .Where(static j => !IsTerminal(j.Status))
                .ToArray();
        }
    }

    // Allocation-free membership test for the eviction sweep, which queries it once per candidate: a
    // non-terminal job whose (source, preset, deinterlace) matches. Prefer this over Pending() there, which would
    // rebuild a filtered snapshot per candidate.
    public bool IsGenerating(ProxyFingerprint source, ProxyPreset preset, VideoDeinterlaceOptions deinterlace = default)
    {
        lock (_lock)
        {
            return _itemsByKey.TryGetValue((source, preset, deinterlace.Normalize()), out WorkItem? item)
                && !IsTerminal(item.Job.Status);
        }
    }

    public void Cancel(Guid jobId)
    {
        WorkItem? item;
        lock (_lock)
        {
            item = _items.FirstOrDefault(i => i.Job.JobId == jobId);
        }

        if (item != null)
            CancelItem(item);
    }

    public void CancelAll()
    {
        WorkItem[] snapshot;
        lock (_lock)
        {
            snapshot = [.. _items.Where(static i => !IsTerminal(i.Job.Status))];
        }

        foreach (WorkItem item in snapshot)
        {
            CancelItem(item);
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed)
            return;

        _disposed = true;
        CancelAll();
        _channel.Writer.TryComplete();
        _disposeCts.Cancel();

        try
        {
            await _drainTask.ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }

        // Unsubscribe only after the drain loop has ended. DrainAsync is the sole place that resolves a
        // generator and subscribes (under _lock), so reading _generatorAvailability before awaiting it
        // could miss a subscription taken between the read and the drain finishing, leaking a live
        // reference to this queue. Mirror InvalidateGenerator: read + null under _lock, unsubscribe
        // outside it.
        IProxyGeneratorAvailability? availability;
        lock (_lock)
        {
            availability = _generatorAvailability;
            _generatorAvailability = null;
        }

        if (availability != null)
            availability.AvailabilityChanged -= OnGeneratorAvailabilityChanged;

        _disposeCts.Dispose();
    }

    private async Task DrainAsync()
    {
        // Each channel entry is a permit to drive one job to a terminal state; the job is chosen by
        // priority (not by which entry was read), so a high-priority enqueue can jump a bulk run.
        await foreach (WorkItem permitItem in _channel.Reader.ReadAllAsync())
        {
            // The enqueuer publishes before writing the permit, so this is normally already set;
            // re-assert it idempotently so a permit read can never observe an unpublished item.
            lock (_lock)
            {
                permitItem.Published = true;
            }

            try
            {
                await ProcessOneAsync().ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                // Last-resort backstop: a fault escaping the per-job guards must not kill the
                // drain loop, or every later job would sit Queued forever with no diagnostics.
                s_logger.LogError(ex, "Proxy job dispatch faulted; continuing with the next queued job.");
            }
        }

        // An item published between DisposeAsync's CancelAll snapshot and Writer.TryComplete is
        // cancellation-requested, so TakeNextDispatchable never selects it and nothing else moves
        // it out of Queued; complete such leftovers so no job ends non-terminal.
        WorkItem[] leftovers;
        lock (_lock)
        {
            leftovers = [.. _items];
        }

        foreach (WorkItem item in leftovers)
        {
            RetireCanceled(item);
        }
    }

    // Drives one channel permit to a terminal state, then loops while a dispatchable item remains.
    // Generator unavailability parks the serial drain under its bounded wait.
    private async Task ProcessOneAsync()
    {
        while (true)
        {
            WorkItem? item = TakeNextDispatchable();
            if (item == null)
                return;

            if (!item.TryStart())
