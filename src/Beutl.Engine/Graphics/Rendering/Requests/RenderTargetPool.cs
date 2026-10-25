using System.Diagnostics.CodeAnalysis;

using Beutl.Graphics.Backend;
using Beutl.Graphics.Shaders;
using Beutl.Media;

using SkiaSharp;

namespace Beutl.Graphics.Rendering.Requests;

/// <summary>
/// Renderer-lifetime owner for exact-size, linear-premultiplied RGBA16F intermediate targets.
/// </summary>
internal sealed partial class RenderTargetPool : IDisposable
{
    private static readonly object s_cpuContextIdentity = new();

    /// <summary>Every constructed, undisposed pool, so context teardown can reach what they retain.</summary>
    /// <remarks>Nothing enumerates the live renderers, so a pool is listed from construction to disposal.</remarks>
    private static readonly HashSet<RenderTargetPool> s_livePools = new(ReferenceEqualityComparer.Instance);

    /// <summary>
    /// The identity a target-less request on the engine's own allocator uses, and the shared context it was
    /// minted for.
    /// </summary>
    /// <remarks>
    /// Kept together so a replaced shared context gets a new identity, which makes <see cref="BeginSessionCore"/>
    /// evict the previous context's surfaces instead of drawing through a device that is gone.
    /// </remarks>
    private sealed class ImplicitContextBinding(IGraphicsContext? context)
    {
        public IGraphicsContext? Context { get; } = context;
    }

    private readonly IRenderTargetFactory? _factory;
    private readonly RenderTargetPoolOptions _options;
    private readonly Dictionary<PixelSize, LinkedList<TargetSlot>> _availableBuckets = [];
    private readonly LinkedList<TargetSlot> _availableLru = [];
    private readonly HashSet<TargetSlot> _ownedSlots = [];
    private readonly HashSet<RenderTarget> _knownTargets = new(ReferenceEqualityComparer.Instance);
    private readonly HashSet<SKSurface> _knownSurfaces = new(ReferenceEqualityComparer.Instance);
    private RenderTargetLeaseSession? _activeSession;
    private ImplicitContextBinding _implicitBinding = new(null);
    private object? _contextIdentity;
    private GRRecordingContext? _graphicsContext;
    private nint _contextHandle;
    private bool _hasContext;
    private long _requestEpoch;
    private long _contextGeneration;
    private long _ownedBytes;
    private long _retainedBytes;
    private long _creates;
    private long _reuses;
    private long _misses;
    private long _evictions;
    private int _leasedTargets;
    private int _peakLiveTargets;
    private long _peakLiveBytes;
    private bool _disposed;

    public RenderTargetPool(
        IRenderTargetFactory? factory,
        RenderTargetPoolOptions? options = null)
    {
        options ??= new RenderTargetPoolOptions();
        if (options.MaximumRetainedBytes < 0)
            throw new ArgumentOutOfRangeException(nameof(options), "The retained-byte limit cannot be negative.");
        if (options.MaximumLiveBytes < 0)
            throw new ArgumentOutOfRangeException(nameof(options), "The live-byte limit cannot be negative.");
        if (options.MaximumIdleRequests < 0)
            throw new ArgumentOutOfRangeException(nameof(options), "The idle-request limit cannot be negative.");
        BufferDimensionBudget.ThrowIfUninitialized(options.Budget, nameof(options));

        _factory = factory;
        _options = options;

        lock (s_livePools)
            s_livePools.Add(this);
    }

    public RenderTargetPoolStatistics Statistics => new(
        _creates,
        _reuses,
        _misses,
        _evictions,
        _ownedSlots.Count,
        _availableLru.Count,
        _leasedTargets,
        _ownedBytes,
        _retainedBytes,
        _peakLiveTargets,
        _peakLiveBytes);

    public bool HasTargetFactory => _factory is not null;

    internal void ObserveLiveBytes(long liveBytes) => _peakLiveBytes = Math.Max(_peakLiveBytes, liveBytes);

    internal RenderCacheDeviceContextIdentity ResolveProgramCacheContext(RenderTargetLeaseSession request)
    {
        GRRecordingContext? graphicsContext;
        if (_hasContext)
        {
            graphicsContext = _graphicsContext;
        }
        else if (_factory is null && request.ContextIdentity is ImplicitContextBinding { Context: { } backend })
        {
            graphicsContext = backend.SkiaContext;
        }
        else
        {
            // A caller-owned allocator has not supplied a surface yet, so its context is still unknown.
            return request.CacheDeviceContextIdentity;
        }

        object identity = SkRuntimeEffectProgramCache.GetDestinationContextIdentity(graphicsContext);
        return new RenderCacheDeviceContextIdentity(identity, identity);
    }

    public RenderTargetLeaseSession BeginSession(
        RenderIntent intent,
        RenderTarget? externalTarget = null)
    {
        if (!Enum.IsDefined(intent))
            throw new ArgumentOutOfRangeException(nameof(intent));
        ObjectDisposedException.ThrowIf(_disposed, this);

        if (externalTarget is not null)
        {
            externalTarget.VerifyAccess();
            SKSurface surface = externalTarget.RawValue;
            GRRecordingContext? context = surface.Context;
            return BeginSessionCore(
                intent,
                context ?? s_cpuContextIdentity,
                context?.Handle ?? 0,
                externalTarget);
        }

        return BeginImplicitSession(intent, GraphicsContextFactory.SharedContext);
    }

    /// <summary>
    /// <see cref="BeginSession"/> without a destination, against a named shared context rather than the live one.
    /// </summary>
    internal RenderTargetLeaseSession BeginImplicitSession(
        RenderIntent intent,
        IGraphicsContext? sharedContext)
    {
        if (!Enum.IsDefined(intent))
            throw new ArgumentOutOfRangeException(nameof(intent));
        ObjectDisposedException.ThrowIf(_disposed, this);
        return BeginSessionCore(
            intent,
            ResolveImplicitContextIdentity(sharedContext),
            expectedContextHandle: null,
            externalTarget: null);
    }

    /// <summary>The identity a target-less request is bound to.</summary>
    private object ResolveImplicitContextIdentity(IGraphicsContext? sharedContext)
    {
        // A caller-supplied factory picks its own context, and a binding taken from a caller-owned destination
        // or an explicitly named context is the one every surface the pool hands out is checked against.
        // Neither follows the shared context.
        if (_factory is not null || (_hasContext && !ReferenceEquals(_contextIdentity, _implicitBinding)))
            return _hasContext ? _contextIdentity! : _implicitBinding;

        if (!ReferenceEquals(_implicitBinding.Context, sharedContext))
            _implicitBinding = new ImplicitContextBinding(sharedContext);

        return _implicitBinding;
    }

    public void Dispose()
    {
        if (_disposed)
            return;

        _disposed = true;
        lock (s_livePools)
            s_livePools.Remove(this);

        List<Exception> failures = [];
        RenderTargetLeaseSession? activeSession = _activeSession;
        try
        {
            activeSession?.Dispose();
        }
        catch (Exception ex)
        {
            CleanupFailures.Append(failures, ex);
        }

        if (activeSession is not null)
        {
            foreach (Exception failure in activeSession.CleanupFailures)
                CleanupFailures.Append(failures, failure);
        }
        _activeSession = null;

        foreach (TargetSlot slot in _ownedSlots.ToArray())
            Evict(slot, request: null, failures);

        _availableBuckets.Clear();
        _availableLru.Clear();
        _knownTargets.Clear();
        _knownSurfaces.Clear();
        ThrowCleanupFailures(failures);
    }

    /// <summary>
    /// Evicts every live pool's retained targets while the context is still installed, so their backend releases
    /// reach the live device. Leased targets are left to their holders.
    /// </summary>
    internal static void RetireRetainedTargetsBeforeContextTeardown()
        => CleanupFailures.RetireLive(s_livePools, static pool => pool.RetireCurrentContext(), CleanupFailureMessage);

    /// <summary>Evicts every unleased retained target and reports the released byte count.</summary>
    /// <remarks>Disposes backend resources, so it must run on the renderer's thread.</remarks>
    internal long ReleaseRetainedTargets()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        long released = _retainedBytes;
        List<Exception> failures = [];
        EvictAllAvailable(_activeSession, failures);
        ThrowCleanupFailures(failures);
        return released;
    }

    /// <summary>Invalidates the current context before its queued deferred leases are reclaimed.</summary>
    internal void RetireCurrentContext()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        _contextGeneration++;
        _contextIdentity = null;
        _graphicsContext = null;
        _contextHandle = 0;
        _hasContext = false;

        List<Exception> failures = [];
        EvictAllAvailable(_activeSession, failures);
        ThrowCleanupFailures(failures);
    }

    internal RenderTargetLease Acquire(
        RenderTargetLeaseSession request,
        PixelSize deviceSize)
    {
        if (TryAcquire(request, deviceSize, out RenderTargetLease? lease, out RenderTargetAllocationException? failure))
            return lease;
        throw failure;
    }

    internal static RenderTargetAllocationException CreateAllocationFailure(
        PixelSize deviceSize,
        int? maxDimension = null)
        => new(deviceSize, maxDimension, maxDimension is null ? RenderTarget.TakeRefusalReason(deviceSize) : null);

    /// <summary>
    /// Whether <paramref name="deviceSize"/> is past what <paramref name="request"/> may allocate, reporting
    /// the budget it was measured against.
    /// </summary>
    /// <remarks>
    /// A caller consults this to describe a refusal, or to tell one apart from an allocator that merely
    /// declined this time; <see cref="TryAcquire"/> applies it itself.
    /// </remarks>
    internal bool ExceedsBufferBudget(
        RenderTargetLeaseSession request,
        PixelSize deviceSize,
        out int maxDimension)
    {
        BufferDimensionBudget budget = ResolveBufferBudget(request);
        maxDimension = budget.MaxDimension;
        return !budget.Fits(deviceSize);
    }

    /// <summary>The largest extent <paramref name="request"/>'s allocator may be asked for.</summary>
    /// <remarks>
    /// Only the pool's own allocator attaching through a shared context is measured against a device; anything
    /// else gets the engine ceiling. A named <see cref="RenderTargetPoolOptions.Budget"/> overrides both.
    /// </remarks>
    private BufferDimensionBudget ResolveBufferBudget(RenderTargetLeaseSession request)
        => _options.Budget
           ?? (ResolveAttachmentContext(request) is { } context
               ? BufferDimensionBudget.ForDevice(context)
               : BufferDimensionBudget.EngineCeiling);

    /// <summary>
    /// The shared context this pool's own allocator attaches <paramref name="request"/>'s targets to, or
    /// <see langword="null"/> when nothing it allocates for that request reaches one.
    /// </summary>
    private IGraphicsContext? ResolveAttachmentContext(RenderTargetLeaseSession request)
    {
        // A caller-supplied factory and a CPU-bound request never attach through the shared context.
        if (_factory is not null || IsCpuBound(request))
            return null;

        // Everything else attaches wherever RenderTarget.Create would, and a request of BeginImplicitSession is
        // measured against the context it named rather than the live one.
        IGraphicsContext? named = request.ContextIdentity is ImplicitContextBinding binding
            ? binding.Context
            : GraphicsContextFactory.SharedContext;

        // Before any GPU work nothing is named, yet Create still builds a device, so resolve that one.
        return named is not null
            ? RenderTarget.ResolveCreationContext(named)
            : RenderTarget.ResolveCreationContextForAllocation();
    }

    /// <summary>Whether <paramref name="request"/> is bound to a destination that has no graphics context.</summary>
    /// <remarks>
    /// Read from what the request was opened with rather than from the handle <see cref="ValidateContext"/>
    /// adopts afterwards, so every buffer of one request is measured the same way.
    /// </remarks>
    private static bool IsCpuBound(RenderTargetLeaseSession request)
        => request.ExpectedContextHandle == 0
           || ReferenceEquals(request.ContextIdentity, s_cpuContextIdentity);

    /// <summary>Leases an exact-size target, or reports why the budget or allocator refused it.</summary>
    /// <remarks>A stale slot or a contract-violating factory return still throws.</remarks>
    /// <param name="clearContents">
    /// Whether the lease must arrive transparent. A caller that writes every pixel before reading any passes
    /// <see langword="false"/> to skip the clear; the slot's contents stay unknown either way.
    /// </param>
    internal bool TryAcquire(
