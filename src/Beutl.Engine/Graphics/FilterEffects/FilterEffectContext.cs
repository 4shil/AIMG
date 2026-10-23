using System.ComponentModel;
using Beutl.Collections.Pooled;
using Beutl.Graphics.Rendering;
using Beutl.Graphics.Shaders;
using Microsoft.Extensions.ObjectPool;
using SkiaSharp;

namespace Beutl.Graphics.Effects;

public sealed partial class FilterEffectContext : IDisposable
{
    internal readonly PooledList<IFEItem> _items;
    internal readonly PooledList<IFEItem> _renderTimeItems;
    private readonly FilterEffectResourceState _resourceState;
    private readonly float _resolvedWorkingScale;
    private readonly Lazy<float>? _workingScaleResolver;
    private readonly bool _hasResolvedWorkingScale;
    private bool _disposed;

    internal static readonly ObjectPool<float[]> s_colorMatPool;

    static FilterEffectContext()
    {
        s_colorMatPool = new DefaultObjectPool<float[]>(new ArrayPooledObjectPolicy<float>(ColorMatrixShader.SkiaColorMatrixLength));
    }

    /// <summary>Holds a Skia colour-matrix buffer rented from <see cref="s_colorMatPool"/> and returns it on dispose.</summary>
    private readonly struct PooledColorMatrix : IDisposable
    {
        private readonly float[] _array;

        private PooledColorMatrix(float[] array)
        {
            _array = array;
        }

        public static PooledColorMatrix Rent(out float[] array)
        {
            array = s_colorMatPool.Get();
            return new PooledColorMatrix(array);
        }

        public void Dispose() => s_colorMatPool.Return(_array);
    }

    public FilterEffectContext(Rect bounds, float outputScale = 1f, float workingScale = 1f)
        : this(
            bounds,
            outputScale,
            workingScale,
            workingScaleResolver: null,
            hasResolvedWorkingScale: true,
            new FilterEffectResourceState(renderContext: null))
    {
    }

    internal FilterEffectContext(
        Rect bounds,
        float outputScale,
        float workingScale,
        RenderNodeContext renderContext,
        bool hasResolvedWorkingScale = true)
        : this(
            bounds,
            outputScale,
            workingScale,
            workingScaleResolver: null,
            hasResolvedWorkingScale,
            new FilterEffectResourceState(renderContext))
    {
    }

    internal FilterEffectContext(
        Rect bounds,
        float outputScale,
        Func<float> resolveWorkingScale,
        RenderNodeContext renderContext)
        : this(
            bounds,
            outputScale,
            resolvedWorkingScale: default,
            workingScaleResolver: new Lazy<float>(
                resolveWorkingScale ?? throw new ArgumentNullException(nameof(resolveWorkingScale))),
            hasResolvedWorkingScale: true,
            new FilterEffectResourceState(renderContext))
    {
    }

    private FilterEffectContext(
        Rect bounds,
        float outputScale,
        float resolvedWorkingScale,
        Lazy<float>? workingScaleResolver,
        bool hasResolvedWorkingScale,
        FilterEffectResourceState resourceState)
    {
        _bounds = OriginalBounds = bounds;
        OutputScale = outputScale;
        _resolvedWorkingScale = resolvedWorkingScale;
        _workingScaleResolver = workingScaleResolver;
        _hasResolvedWorkingScale = hasResolvedWorkingScale;
        _resourceState = resourceState;
        _renderTimeItems = [];
        _items = [];
        _depthMetadata = resourceState.InputDepthMetadata;
    }

    private FilterEffectContext(FilterEffectContext obj)
    {
        OriginalBounds = obj.OriginalBounds;
        _bounds = obj._bounds;
        OutputScale = obj.OutputScale;
        _resolvedWorkingScale = obj._resolvedWorkingScale;
        _workingScaleResolver = obj._workingScaleResolver;
        _hasResolvedWorkingScale = obj._hasResolvedWorkingScale;
        _resourceState = obj._resourceState.AddReference();
        _renderTimeItems = new PooledList<IFEItem>(obj._renderTimeItems);
        _items = new PooledList<IFEItem>(obj._items);
        _skipColorStages = obj._skipColorStages;
        _depthMetadata = obj._depthMetadata;
        InputStamp = obj.InputStamp;
        NodeStamp = obj.NodeStamp;
    }

    private FilterEffectContext(
        FilterEffectContext obj,
        Rect bounds)
    {
        OriginalBounds = _bounds = bounds;
        OutputScale = obj.OutputScale;
        _resolvedWorkingScale = obj._resolvedWorkingScale;
        _workingScaleResolver = obj._workingScaleResolver;
        _hasResolvedWorkingScale = obj._hasResolvedWorkingScale;
        _resourceState = obj._resourceState.AddReference();
        _renderTimeItems = [];
        _items = [];
        _skipColorStages = obj._skipColorStages;
        _depthMetadata = obj._depthMetadata;
    }

    private Rect _bounds;

    private SceneDepthMetadata? _depthMetadata;

    /// <summary>Gets whether the incoming render stream carries a linear scene depth channel from a 3D scene.</summary>
    public bool HasDepth
    {
        get { ThrowIfDisposed(); return _depthMetadata.HasValue; }
    }

    /// <summary>Gets the camera/depth metadata of the incoming 3D scene depth channel, if available.</summary>
    public bool TryGetDepthMetadata(out SceneDepthMetadata metadata)
    {
        ThrowIfDisposed();
        if (_depthMetadata is { } value)
        {
            metadata = value;
            return true;
        }

        metadata = default;
        return false;
    }

    internal void OverrideDepthMetadata(SceneDepthMetadata? metadata)
    {
        _depthMetadata = metadata;
    }

    // While an effect in CompositionConditions.ColorStagesSkipped records, its per-pixel color stages are left out.
    private bool _skipColorStages;

    // For an effect that records color stages later, in a context of its own.
    internal bool SkipsColorStages => _skipColorStages;

    internal Rect Bounds => _bounds;

    internal bool IsPreviewFrame => _resourceState.IsPreviewFrame;

    /// <summary>
    /// What the nodes this segment's inputs come from recorded, when its inputs are those of the node that records it,
    /// or <see langword="null"/>.
    /// </summary>
    /// <remarks>
    /// The renderer stamps a segment for the callbacks that keep work across frames
    /// (<see cref="CustomFilterEffectOptions.ReusesWorkForUnchangedInput"/>). This stamp holds for what the segment's
    /// first item receives: the effect's own settings do not change it. A clone keeps the stamps, since it holds the
    /// same items over the same inputs; a child context starts without them.
    /// </remarks>
    internal RenderInputStamp? InputStamp { get; private set; }

    /// <summary>
    /// What the node that records this segment and the nodes it records through recorded, or <see langword="null"/>.
    /// </summary>
    /// <remarks>It holds for what any item of the segment receives, after the effect's own earlier items.</remarks>
    internal RenderInputStamp? NodeStamp { get; private set; }

    public Rect OriginalBounds { get; }

    /// <summary>
    /// The output scale <c>s_out</c> for this render request; never a ceiling on working scale.
    /// </summary>
    public float OutputScale { get; }

    /// <summary>
    /// The nominal effect-input density <c>w</c> from which authored operations negotiate their buffers using the
    /// canonical near-edge/far-edge composition-device footprint.
    /// Resolved per-effect via <see cref="Beutl.Graphics.Rendering.RenderScaleUtilities.ResolveWorkingScale"/>.
    /// </summary>
    /// <remarks>An expanding operation may run below this value after its own per-buffer dimension clamp.</remarks>
    /// <exception cref="InvalidOperationException">
    /// The effect is being authored against unresolved or branch-dependent input metadata, so one final working
    /// scale is not available. Use <see cref="TryGetWorkingScale"/> to probe availability and defer device-pixel
    /// math to execution-time shader, geometry, or custom-effect callbacks.
    /// </exception>
    public float WorkingScale
        => TryGetWorkingScale(out float workingScale)
            ? workingScale
            : throw new InvalidOperationException(
                "The filter-effect working scale is unavailable because its input metadata is unresolved or "
                + "different branches may lower at different densities. Use TryGetWorkingScale during ApplyTo "
                + "and perform device-pixel math in an "
                + "execution-time shader, geometry, or custom-effect callback.");

    /// <summary>Tries to get the nominal effect-input working density available while authoring this effect.</summary>
    /// <param name="workingScale">
    /// Receives the positive finite working density, or <see langword="default"/> when input metadata is unresolved
    /// or multiple input branches may lower at different densities.
    /// </param>
    /// <returns>
    /// <see langword="true"/> when one concrete effect-input density is available;
    /// otherwise <see langword="false"/> because the inputs are unresolved or branch-dependent.
    /// </returns>
    /// <remarks>See the remarks on <see cref="WorkingScale"/>.</remarks>
    public bool TryGetWorkingScale(out float workingScale)
    {
        workingScale = _hasResolvedWorkingScale
            ? _workingScaleResolver?.Value ?? _resolvedWorkingScale
            : default;
        return _hasResolvedWorkingScale;
    }

    public FilterEffectContext Clone()
    {
        ThrowIfDisposed();
        return new FilterEffectContext(this);
    }

    public FilterEffectContext CreateChildContext()
    {
        ThrowIfDisposed();
        return new FilterEffectContext(this, _bounds);
    }

    private void AddItem(IFEItem item)
    {
        ThrowIfDisposed();
        if (!_bounds.IsInvalid)
        {
            _items.Add(item);
        }
        else
        {
            _renderTimeItems.Add(item);
        }
    }

    /// <summary>Appends one shader stage to this filter-effect stream.</summary>
    /// <param name="description">
    /// The non-null immutable stage contract. Every declared resource must belong to this context's family.
    /// </param>
    public void Shader(ShaderDescription description)
    {
        ArgumentNullException.ThrowIfNull(description);
        _resourceState.ValidateResources(
            description.Resources,
            static binding => binding.Resource,
            nameof(description));
        if (_skipColorStages && description.Kind == ShaderDescriptionKind.CurrentPixel)
            return;

        if (description.Kind != ShaderDescriptionKind.CurrentPixel)
            _depthMetadata = null;

        AppendDescription(new FEItem_Shader(description));
    }

    /// <summary>Appends one deferred geometry operation to this filter-effect stream.</summary>
    /// <param name="description">
    /// The non-null immutable geometry contract. Every declared resource must belong to this context's family.
    /// </param>
    public void Geometry(GeometryDescription description)
    {
        ArgumentNullException.ThrowIfNull(description);
        _resourceState.ValidateResources(
            description.Resources,
            static binding => binding.Resource,
            nameof(description));
        _depthMetadata = null;
        AppendDescription(new FEItem_Geometry(description));
    }

    public RenderResource<T> Own<T>(T resource)
        where T : class, IDisposable
    {
        ThrowIfDisposed();
        return _resourceState.Own(resource);
    }

    public RenderResource<T> Borrow<T>(T resource)
        where T : class
    {
        ThrowIfDisposed();
        return _resourceState.Borrow(resource);
    }

    private void AppendDescription(IFEItem item)
    {
        ThrowIfDisposed();
        if (_bounds.IsInvalid)
        {
            _renderTimeItems.Add(item);
            return;
        }

        Rect nextBounds = item.TransformBounds(_bounds);
        _items.Add(item);
        _bounds = nextBounds;
    }

    /// <param name="transformSamplingBounds">
    /// Maps a requested output region to the input region the filter reads while producing it. Omit it when
    /// the footprint is not proven; the region analyzer then materializes the complete input instead of
    /// inferring a footprint from <paramref name="transformBounds"/>, which may be narrower than what the
    /// filter reads.
    /// </param>
    // The factory must not re-enter its executor.
    [EditorBrowsable(EditorBrowsableState.Never)]
    public void AppendSkiaFilter<T>(T data, Func<T, SKImageFilter?, FilterEffectExecutor, SKImageFilter?> factory,
        Func<T, Rect, Rect> transformBounds, Func<T, Rect, Rect>? transformSamplingBounds = null)
        where T : IEquatable<T>
    {
        _depthMetadata = null;
        AppendDescription(new FEItem_Skia<T>(data, factory, transformBounds)
        {
            TransformSamplingBounds = transformSamplingBounds,
        });
    }

    /// <param name="needsBoundsCoordinates">See <see cref="IFEItem_Skia.NeedsBoundsCoordinates"/>.</param>
    /// <param name="needsOneTarget">See <see cref="IFEItem_Skia.NeedsOneTarget"/>.</param>
    private void AppendDirectSkiaFilter<T>(
        T data,
        Func<T, SKImageFilter?, SKImageFilter?> factory,
        Func<T, Rect, Rect> transformBounds,
        Func<T, Rect, Rect>? transformSamplingBounds = null,
        bool needsBoundsCoordinates = false,
