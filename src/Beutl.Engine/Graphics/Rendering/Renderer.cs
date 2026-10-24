using System.Runtime.CompilerServices;
using Beutl.Composition;
using Beutl.Graphics.Backend;
using Beutl.Graphics.Rendering.Cache;
using Beutl.Graphics.Rendering.Requests;
using Beutl.Graphics.Shaders;
using Beutl.Logging;
using Beutl.Media;
using Beutl.Threading;
using Microsoft.Extensions.Logging;
using SkiaSharp;

namespace Beutl.Graphics.Rendering;

public class Renderer : IRenderer
{
    private static readonly ILogger s_logger = Log.CreateLogger<Renderer>();

    private readonly ImmediateCanvas _immediateCanvas;
    private readonly RenderTarget _surface;
    private readonly Dispatcher _dispatcher;
    private readonly ConditionalWeakTable<Drawable, Entry> _nodeCache = new();
    private readonly List<Entry> _allCurrentEntries = [];
    private bool _frameContainsScene3D;
    // Every draw reports its warning to the preview; the log gets it only when it changes.
    private string? _loggedWarning;

    private readonly ClearRenderNode _frameClear;
    private readonly CompleteTargetRenderNode _completeTarget;
    private RenderNodeRenderer _frameRenderer;
    private RenderCacheOptions _cacheOptions;
    private SKSurface? _exportOutputSurface;
    private BitmapColorSpace? _exportOutputColorSpace;

    private class Entry(DrawableRenderNode node, RenderNodeRenderer renderer, Dispatcher dispatcher) : IDisposable
    {
        private Rect _bounds;
        public bool HasUnknownEffectBounds { get; private set; }

        ~Entry()
        {
            GpuResourceRelease.DispatchFinalizer(
                dispatcher,
                () =>
                {
                    Dispose();
                });
        }

        public DrawableRenderNode Node { get; } = node;

        public RenderNodeRenderer Renderer { get; } = renderer;

        public bool IsDisposed { get; private set; }

        public void InvalidateBounds()
        {
            _bounds = default;
            HasValidBounds = false;
        }

        public Rect GetBounds()
            => HasValidBounds ? _bounds : RecalculateBounds();

        public Rect RecalculateBounds()
        {
            RenderNodeMeasurement measurement = Renderer.Measure();
            _bounds = measurement.QueryBounds;
            HasUnknownEffectBounds = measurement.HasUnknownEffectBounds;
            HasValidBounds = true;
            return _bounds;
        }

        private bool HasValidBounds { get; set; }

        public void Dispose()
        {
            VerifyCleanupAccess(dispatcher);
            if (!IsDisposed)
            {
                IsDisposed = true;
                GC.SuppressFinalize(this);
                Renderer.Dispose();
                Node.Dispose();
            }
        }
    }

    /// <summary>Creates a renderer for one declared purpose.</summary>
    /// <param name="width">The output width in logical units.</param>
    /// <param name="height">The output height in logical units.</param>
    /// <param name="intent">
    /// What the output is for. This is not a hint: it decides whether an intermediate allocation failure
    /// drops the contribution or fails the render, so it has no safe default - a delivery host that let it
    /// default would export a frame missing whatever could not be allocated.
    /// </param>
    /// <param name="renderScale">The output scale applied to the logical size.</param>
    /// <param name="maxWorkingScale">The global upper bound on any intermediate's working density.</param>
    public Renderer(
        int width,
        int height,
        RenderIntent intent,
        float renderScale = 1f,
        float maxWorkingScale = float.PositiveInfinity,
        RenderCacheOptions? cacheOptions = null)
        : this(
            width,
            height,
            intent,
            renderScale,
            maxWorkingScale,
            surface: null,
            cacheOptions: cacheOptions)
    {
    }

    // Test seam: only tests pass a surface or a dispatcher, so they can render on a CPU target.
    internal Renderer(
        int width,
        int height,
        RenderIntent intent,
        float renderScale,
        float maxWorkingScale,
        RenderTarget? surface,
        Dispatcher? dispatcher = null,
        RenderCacheOptions? cacheOptions = null)
    {
        _cacheOptions = cacheOptions ?? RenderCacheOptions.Default;
        _dispatcher = dispatcher ?? RenderThread.Dispatcher;

        if (!Enum.IsDefined(intent))
        {
            // This constructor owns `surface` from entry.
            surface?.Dispose();
            throw new ArgumentOutOfRangeException(nameof(intent), intent, "Unknown render intent.");
        }

        float outputScale = RenderScaleUtilities.SanitizeOutputScale(renderScale);
        float maxScale = RenderScaleUtilities.SanitizeMaxWorkingScale(maxWorkingScale);
        FrameSize = new PixelSize(width, height);
        OutputScale = outputScale;
        MaxWorkingScale = maxScale;
        Intent = intent;
        DeviceSize = new PixelSize(
            (int)MathF.Ceiling(width * outputScale),
            (int)MathF.Ceiling(height * outputScale));
        _frameClear = new ClearRenderNode(default);
        _completeTarget = new CompleteTargetRenderNode(_frameClear, []);
        _frameRenderer = CreateEntryRenderer(
            _completeTarget,
            RenderRequestPurpose.Frame);
        try
        {
            (_immediateCanvas, _surface) = _dispatcher.Invoke(() =>
            {
                RenderTarget? actualSurface = null;
                try
                {
                    actualSurface = surface ?? CreateRootSurface(DeviceSize);
                    if (actualSurface.Width != DeviceSize.Width || actualSurface.Height != DeviceSize.Height)
                    {
                        throw new ArgumentException(
                            "The injected render target must match the renderer device size.",
                            nameof(surface));
                    }

                    var canvas = new ImmediateCanvas(actualSurface, intent, outputScale, maxScale,
                        logicalSize: FrameSize.ToSize(1));
                    return (canvas, actualSurface);
                }
                catch
                {
                    actualSurface?.Dispose();
                    throw;
                }
            });
        }
        catch
        {
            _frameRenderer.Dispose();
            _completeTarget.Dispose();
            _frameClear.Dispose();

            throw;
        }
    }

    /// <summary>Allocates the root output surface, refusing an extent the device cannot attach.</summary>
    /// <remarks>
    /// Unlike a pooled intermediate, the root goes straight to the allocator, so it is measured here before an
    /// over-scaled export reaches the driver as an attachment it may answer with undefined behaviour.
    /// </remarks>
    private static RenderTarget CreateRootSurface(PixelSize deviceSize)
    {
        BufferDimensionBudget budget = BufferDimensionBudget.Resolve(BufferBudgetScope.Allocation);
        if (!budget.Fits(deviceSize))
            throw RenderTargetPool.CreateAllocationFailure(deviceSize, budget.MaxDimension);

        return RenderTarget.Create(deviceSize.Width, deviceSize.Height)
               ?? throw RenderTargetPool.CreateAllocationFailure(deviceSize);
    }

    ~Renderer()
    {
        // A finalizer must never throw or release render-owned resources from the finalizer thread.
        if (Interlocked.CompareExchange(ref _disposeClaimed, 1, 0) != 0)
            return;

        try
        {
            OnDispose(false);
        }
        catch (Exception ex)
        {
            s_logger.LogDebug(ex, "Renderer finalizer: OnDispose threw during last-resort disposal");
        }

        try
        {
            DispatchFinalizerRenderResourceCleanup();
        }
        catch (Exception ex)
        {
            s_logger.LogDebug(ex, "Renderer finalizer: cleanup dispatch threw during last-resort disposal");
        }
    }

    private int _disposeClaimed;

    public bool IsDisposed => Volatile.Read(ref _disposeClaimed) != 0;

    public bool IsGraphicsRendering { get; private set; }

    public RenderCacheOptions CacheOptions
    {
        get => _cacheOptions;
        set
        {
            ArgumentNullException.ThrowIfNull(value);
            ObjectDisposedException.ThrowIf(IsDisposed, this);
            GpuResourceRelease.RunRequired(_dispatcher, () => SetCacheOptionsCore(value));
        }
    }

    public MediaTime Time { get; internal set; }

    public PixelSize FrameSize { get; }

    /// <summary>Output scale <c>s_out</c> (device px per logical unit). <see cref="FrameSize"/> stays logical.</summary>
    public float OutputScale { get; }

    /// <summary>Working-scale ceiling. Preview: <c>2 * s_out</c>; export: <c>+Inf</c>.</summary>
    public float MaxWorkingScale { get; }

    /// <summary>
    /// Intent applied to every request this renderer issues. <see cref="RenderIntent.Preview"/> drops a
    /// contribution whose intermediate target cannot be allocated; <see cref="RenderIntent.Delivery"/>
    /// fails the render instead, so a delivery-grade output never silently loses content.
    /// </summary>
    public RenderIntent Intent { get; }

    /// <summary>
    /// The physical backing-surface size, <c>ceil(FrameSize × OutputScale)</c>.
    /// Ceiling preserves fractional edge pixels; only place OutputScale sizes a surface.
    /// </summary>
    public PixelSize DeviceSize { get; }

    internal RenderIntent FrameRequestIntent
        => _frameRenderer.DefaultRequest.Intent;

    internal StructuralPlanCacheStatistics FrameStructuralPlanCacheStatistics
        => _frameRenderer.StructuralPlanCacheStatistics;

    internal ProgramCacheStatistics FrameProgramCacheStatistics
        => _frameRenderer.ProgramCacheStatistics;

    internal RenderTargetPoolStatistics FrameTargetPoolStatistics
        => _frameRenderer.TargetPoolStatistics;

    internal long RetainedRenderTargetBytes
        => _frameRenderer.TargetPoolStatistics.RetainedBytes
           + _nodeCache.Sum(static pair => pair.Value.Renderer.TargetPoolStatistics.RetainedBytes);

    public void Dispose()
    {
        if (Interlocked.CompareExchange(ref _disposeClaimed, 1, 0) != 0)
            return;

        GC.SuppressFinalize(this);
        OnDispose(true);
        GpuResourceRelease.Run(_dispatcher, DisposeRenderResourcesCore);
    }

    private static void VerifyCleanupAccess(Dispatcher dispatcher)
    {
        if (!dispatcher.CheckAccess() && !dispatcher.HasShutdownFinished)
        {
            dispatcher.VerifyAccess();
        }
    }

    private void DisposeRenderResourcesCore()
    {
        VerifyCleanupAccess(_dispatcher);
        _completeTarget?.UpdateRoots([]);
        _frameRenderer?.Dispose();
        _completeTarget?.Dispose();
        _frameClear?.Dispose();
        _immediateCanvas?.Dispose();
        _exportOutputSurface?.Dispose();
        _exportOutputSurface = null;
        _exportOutputColorSpace = null;
        _surface?.Dispose();
        ClearEntryCachesCore();
        DisposeAllEntriesCore();
    }

    /// <summary>Releases resources owned by a derived renderer.</summary>
    /// <param name="disposing">
    /// <c>true</c> when called synchronously by <see cref="Dispose"/>; <c>false</c> when called by the finalizer.
    /// </param>
    /// <remarks>
    /// <see cref="IsDisposed"/> is already <c>true</c> when this method is called. The <c>true</c> path runs
    /// inline and synchronously on the thread calling <see cref="Dispose"/>. The <c>false</c> path runs inline
    /// on the finalizer thread before render-resource cleanup is dispatched, and must not access
    /// render-thread-affine resources.
    /// </remarks>
    protected virtual void OnDispose(bool disposing)
    {
    }

    public void Render(CompositionFrame frame) => RenderWithDiagnostics(frame);

    internal PreviewRenderDiagnostics RenderWithDiagnostics(CompositionFrame frame)
    {
        _dispatcher.VerifyAccess();
        frame.CancellationToken.ThrowIfCancellationRequested();
        if (IsGraphicsRendering)
            return default;

        try
        {
            IsGraphicsRendering = true;
            Time = frame.Time.Start;
            using (_immediateCanvas.Push())
            {
                return RenderObjects(frame);
            }
        }
        finally
        {
            IsGraphicsRendering = false;
        }
    }

    private PreviewRenderDiagnostics RenderObjects(CompositionFrame frame)
    {
        var pendingEntries = new List<Entry>();
        PreviewRenderDiagnostics diagnostics;
        try
        {
            PrepareEntries(frame, pendingEntries);

            _completeTarget.UpdateRoots(pendingEntries.Select(static entry => (RenderNode)entry.Node));
            diagnostics = _frameRenderer.RenderWithDiagnostics(_immediateCanvas, null, frame.CancellationToken);
        }
        finally
        {
            ClearFrame();
        }

        InvalidateEntryBounds(pendingEntries);
        _allCurrentEntries.AddRange(pendingEntries);
        _frameContainsScene3D = frame.ContainsScene3D;
        if (diagnostics.Warning != _loggedWarning)
        {
            _loggedWarning = diagnostics.Warning;
            if (diagnostics.Warning is { } warning)
                s_logger.LogWarning("A preview render reported a warning. {Reason}", warning);
        }

        return diagnostics;
    }

    private void PrepareEntries(CompositionFrame frame, List<Entry> destination)
    {
        foreach (var obj in frame.Objects)
        {
            frame.CancellationToken.ThrowIfCancellationRequested();
            if (obj is not Drawable.Resource drawableResource)
                continue;

            destination.Add(PrepareDrawable(drawableResource));
        }
    }

    private static void InvalidateEntryBounds(List<Entry> entries)
    {
        foreach (Entry entry in entries)
        {
            entry.InvalidateBounds();
        }
    }

    private Entry PrepareDrawable(Drawable.Resource resource)
    {
        Drawable drawable = resource.RequireOriginal();
        Entry entry;
        bool shouldRender;

        if (!_nodeCache.TryGetValue(drawable, out entry!))
        {
            AddDetachedHandler(drawable);
            entry = CreateEntry(resource);
            _nodeCache.Add(drawable, entry);
            shouldRender = true;
        }
        else
        {
            shouldRender = entry.Node.Update(resource) || entry.Node.HasChanges;
        }

        if (shouldRender)
        {
            try
            {
                using var ctx = new GraphicsContext2D(entry.Node, FrameSize.ToSize(1), OutputScale);
                resource.Render(ctx);
            }
            catch
            {
                entry.Node.MarkChanged();
                throw;
            }
        }

        return entry;
    }

    private Entry CreateEntry(Drawable.Resource resource)
    {
        var node = new DrawableRenderNode(resource);
        try
        {
            return new Entry(node, CreateEntryRenderer(node), _dispatcher);
        }
        catch
        {
            node.Dispose();
            throw;
        }
    }

    private RenderNodeRenderer CreateEntryRenderer(
        RenderNode node,
        RenderRequestPurpose purpose = RenderRequestPurpose.Auxiliary,
        RenderCacheOptions? cacheOptions = null,
        Rect? targetDomain = null)
        => new(
            node,
            new RenderNodeRenderRequest
            {
                Intent = Intent,
                TargetDomain = targetDomain ?? new Rect(default, FrameSize.ToSize(1)),
                OutputScale = OutputScale,
                MaxWorkingScale = MaxWorkingScale,
                CacheOptions = cacheOptions ?? CacheOptions,
                Purpose = purpose,
            });

    private void AddDetachedHandler(Drawable drawable)
    {
        var weakRef = new WeakReference<Renderer>(this);
        Dispatcher dispatcher = _dispatcher;

        void Handler(object? sender, HierarchyAttachmentEventArgs e)
        {
            if (sender is not Drawable senderDrawable) return;

            senderDrawable.DetachedFromHierarchy -= Handler;
            if (dispatcher.HasShutdownStarted)
            {
                return;
            }

            var drawableRef = new WeakReference<Drawable>(senderDrawable);

            // Detaching happens on the edit thread, but the entry's cache is GPU state owned by the
            // render thread. Queued rather than awaited so an edit never blocks behind a frame.
            dispatcher.Dispatch(() =>
            {
                if (!weakRef.TryGetTarget(out Renderer? renderer)
                    || !drawableRef.TryGetTarget(out Drawable? detachedDrawable))
                {
                    return;
                }

                try
                {
                    renderer.EvictEntryCore(detachedDrawable);
                }
                catch (Exception ex)
                {
                    s_logger.LogWarning(ex, "Failed to dispose a detached drawable's render entry");
                }
            });
        }

        drawable.DetachedFromHierarchy += Handler;
    }

    private void EvictEntryCore(Drawable drawable)
    {
        _dispatcher.VerifyAccess();
        if (_nodeCache.TryGetValue(drawable, out Entry? entry))
        {
            _nodeCache.Remove(drawable);
            entry.Dispose();
        }
    }

    private void ClearFrame()
    {
        _allCurrentEntries.Clear();
    }

    public void UpdateFrame(CompositionFrame frame)
    {
        _dispatcher.VerifyAccess();
        Time = frame.Time.Start;
        ClearFrame();
        var pendingEntries = new List<Entry>();

        PrepareEntries(frame, pendingEntries);
        InvalidateEntryBounds(pendingEntries);
        _allCurrentEntries.AddRange(pendingEntries);
        _frameContainsScene3D = frame.ContainsScene3D;
    }

    public Drawable? HitTest(CompositionFrame frame, Point point)
    {
        _dispatcher.VerifyAccess();
        UpdateFrame(frame);

        for (int i = _allCurrentEntries.Count - 1; i >= 0; i--)
        {
            Entry entry = _allCurrentEntries[i];
            // Same scale pair as the render pass to avoid thrashing scale-stateful nodes.
            if (entry.Renderer.HitTest(point))
            {
                Drawable.Resource? hit = entry.Node.Drawable?.Resource;
                // A presenter's source may cover more than its content. Select an actual drawable,
                // continuing to the layers beneath when only the matte was under the pointer.
                if (HitTestPresented(entry.Node, hit, point) is { } drawable)
                    return drawable;
            }
        }

        return null;
    }

    // Select a presenter's content, including a matte inside a transition. A transition tries the
    // incoming side first, mapping the point through each side's transforms and clips.
    private Drawable? HitTestPresented(DrawableRenderNode node, Drawable.Resource? resource, Point point)
    {
        if (resource is not IContentPresenter presenter)
            return resource?.GetOriginal();

        var children = new Dictionary<Drawable.Resource, (DrawableRenderNode Node, RenderNode[] Path)>(
            ReferenceEqualityComparer.Instance);
        CollectDrawableNodes(node, [], children);
        foreach (IReadOnlyList<Drawable.Resource> side in presenter.PresentedSides)
        {
            for (int i = side.Count - 1; i >= 0; i--)
            {
                if (!children.TryGetValue(side[i], out (DrawableRenderNode Node, RenderNode[] Path) child)
                    || MapIntoDrawable(point, child.Path) is not { } local)
                {
                    continue;
                }

                using RenderNodeRenderer renderer = CreateEntryRenderer(child.Node);
                if (renderer.HitTest(local) && HitTestPresented(child.Node, side[i], local) is { } hit)
                {
                    return hit;
                }
            }
        }

        return presenter.UnhitTarget;
    }

    // Each drawable node with the container nodes above it, outermost first.
    private static void CollectDrawableNodes(
        ContainerRenderNode container,
        List<RenderNode> path,
        Dictionary<Drawable.Resource, (DrawableRenderNode Node, RenderNode[] Path)> nodes)
    {
        foreach (RenderNode child in container.Children)
        {
            if (child is DrawableRenderNode { Drawable.Resource: { } resource } drawable)
            {
                nodes.TryAdd(resource, (drawable, [.. path]));
                if (resource is IContentPresenter)
                {
                    path.Add(drawable);
                    CollectDrawableNodes(drawable, path, nodes);
                    path.RemoveAt(path.Count - 1);
                }
            }
            else if (child is ContainerRenderNode inner)
            {
                path.Add(inner);
                CollectDrawableNodes(inner, path, nodes);
                path.RemoveAt(path.Count - 1);
            }
        }
    }

    // The node an active transition draws drawable with, and the container nodes above it, outermost first.
    // Null when no transition draws it.
    private (DrawableRenderNode Node, RenderNode[] Path)? FindTransitionedNode(Drawable drawable)
    {
        foreach (Entry entry in _allCurrentEntries)
        {
            if (entry.Node.Drawable?.Resource is not IContentPresenter) continue;

            var children = new Dictionary<Drawable.Resource, (DrawableRenderNode Node, RenderNode[] Path)>(
                ReferenceEqualityComparer.Instance);
            CollectDrawableNodes(entry.Node, [], children);
            foreach (KeyValuePair<Drawable.Resource, (DrawableRenderNode Node, RenderNode[] Path)> child in children)
            {
                if (ReferenceEquals(child.Key.GetOriginal(), drawable))
                {
                    return child.Value;
                }
            }
        }

        return null;
    }

    // The node another entry, such as a group's, draws drawable with, and the container nodes above it, outermost
    // first. Null when no entry draws it inside itself.
    private (Entry Owner, DrawableRenderNode Node, RenderNode[] Path)? FindNestedNode(Drawable drawable)
    {
        var path = new List<RenderNode>();
        foreach (Entry entry in _allCurrentEntries)
        {
            if (Find(entry.Node) is { } node) return (entry, node, [.. path]);
        }

        return null;

        DrawableRenderNode? Find(ContainerRenderNode container)
        {
            foreach (RenderNode child in container.Children)
            {
                if (child is DrawableRenderNode { Drawable.Resource: { } resource } node
                    && ReferenceEquals(resource.GetOriginal(), drawable))
                {
                    return node;
                }

                if (child is ContainerRenderNode inner)
                {
                    path.Add(inner);
                    if (Find(inner) is { } found) return found;
                    path.RemoveAt(path.Count - 1);
                }
            }

            return null;
        }
    }

    private static Rect MapOutOfDrawable(Rect bounds, RenderNode[] path, Matrix? initialTransform = null)
    {
        Matrix pending = initialTransform ?? Matrix.Identity;
        bool hasPending = initialTransform.HasValue;
        for (int i = path.Length - 1; i >= 0; i--)
        {
            switch (path[i])
            {
                case RectClipRenderNode { Operation: ClipOperation.Intersect } clip:
                    if (hasPending)
                    {
                        bounds = bounds.TransformToAABB(pending);
                        pending = Matrix.Identity;
                        hasPending = false;
                    }

                    bounds = bounds.Intersect(clip.Clip);
