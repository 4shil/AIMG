using Beutl.Graphics.Backend;
using Beutl.Graphics.Rendering;
using Beutl.Graphics.Rendering.Requests;
using Beutl.Media;
using Beutl.Threading;
using SkiaSharp;

namespace Beutl.Graphics;

public partial class ImmediateCanvas : IDisposable, IPopable
{
    private static readonly AsyncLocal<FlushObserverScope?> s_flushObserver = new();
    private static readonly AsyncLocal<AmbientCanvasScope<DrawableBrushMaterializer>?> s_drawableBrushMaterializer = new();
    private static readonly AsyncLocal<AmbientCanvasScope<RenderTargetLeaseSession>?> s_renderTargetLeaseSession = new();
    private static readonly Lazy<SKRuntimeEffect> s_rectCoverageEffect = new(CreateRectCoverageEffect);
    private static readonly Lazy<SKRuntimeEffect> s_opacityScaleEffect = new(CreateOpacityScaleEffect);
    private static readonly SKSamplingOptions s_bitmapSampling = new(SKCubicResampler.Mitchell);

    // A tent kernel has no negative lobe, so a resampled composite cannot emit a value outside the
    // range of the samples it interpolated.
    private static readonly SKSamplingOptions s_compositeSampling = new(SKFilterMode.Linear, SKMipmapMode.None);

    private readonly RenderTarget _renderTargetValue;
    private readonly Dispatcher? _dispatcher;
    // Made on first use: most execution views only push a transform and a clip and replay their input.
    private SKPaint? _sharedFillPaint;
    private SKPaint? _sharedStrokePaint;
    private readonly Stack<CanvasPushedState> _states = new();
    internal bool HasActiveSaveLayer => _states.Any(static state => state is
        CanvasPushedState.LayerPushedState
        or CanvasPushedState.MaskPushedState
        or CanvasPushedState.BlendModePushedState
        or CanvasPushedState.OpacityPushedState);
    private int _disposeClaimed;
    private Matrix _currentTransform;
    // Base CTM = CreateScale(SurfaceDensity); identity when density == 1.
    private readonly Matrix _baseTransform;
    // SKCanvas save depth pinning the base CTM. -1 when density == 1 (no base Save).
    // Default -1 so Dispose is safe if the constructor throws before the base Save.
    private readonly int _baseSaveCount = -1;
    // Density of the current coordinate space: SurfaceDensity normally, 1 inside PushDeviceSpace().
    private float _currentDensity;
    // Base matrix for the Set transform operator: _baseTransform normally, identity inside PushDeviceSpace().
    private Matrix _currentBaseTransform;
    private RenderExecutionSessionToken? _executionToken;
    private CallbackCanvasCapability? _callbackCapability;
    private bool _isReplayingTargetScope;
    private BlendMode? _directBlendMode;
    private float? _directOpacity;
    private SKColorFilter? _directOpacityFilter;
    private bool _productRectangleCoverage;
    private int _callbackStateFloor;
    private readonly bool _flushOnDispose;
    private bool _allowDeferredSameContextSampling;
    private bool _submitOnDispose;

    /// <param name="intent">
    /// The classification of the render this canvas paints for (see <see cref="Intent"/>). It precedes the optional
    /// parameters so a delivery host cannot silently inherit <see cref="RenderIntent.Preview"/>.
    /// </param>
    /// <param name="drawableBrushMaterializer">
    /// The hook that rasterizes a <see cref="DrawableBrush.Resource"/>'s nested content, or
    /// <see langword="null"/> to inherit the ambient one (see <see cref="DrawableBrushMaterializer"/>).
    /// </param>
    public ImmediateCanvas(RenderTarget renderTarget, RenderIntent intent, float density = 1f,
        float maxWorkingScale = float.PositiveInfinity, Size logicalSize = default,
        DrawableBrushMaterializer? drawableBrushMaterializer = null)
        : this(renderTarget, density, maxWorkingScale, logicalSize, intent, flushOnDispose: true,
            deviceOrigin: default, drawableBrushMaterializer)
    {
    }

    private ImmediateCanvas(
        RenderTarget renderTarget,
        float density,
        float maxWorkingScale,
        Size logicalSize,
        RenderIntent intent,
        bool flushOnDispose,
        PixelPoint deviceOrigin,
        DrawableBrushMaterializer? drawableBrushMaterializer = null)
    {
        ArgumentNullException.ThrowIfNull(renderTarget);
        if (density <= 0f || !float.IsFinite(density))
            throw new ArgumentOutOfRangeException(nameof(density), density,
                "Density must be a positive finite value.");
        if (!Enum.IsDefined(intent))
            throw new ArgumentOutOfRangeException(nameof(intent), intent, "Unknown render intent.");

        _dispatcher = Dispatcher.Current;
        _flushOnDispose = flushOnDispose;
        _renderTargetValue = renderTarget;
        Canvas = _renderTarget.RawValue.Canvas;
        DeviceSize = new PixelSize(renderTarget.Width, renderTarget.Height);
        DeviceOrigin = deviceOrigin;
        LogicalSize = logicalSize.IsDefault ? DeviceSize.ToSize(density) : logicalSize;
        SurfaceDensity = density;
        _currentDensity = density;
        MaxWorkingScale = RenderScaleUtilities.SanitizeMaxWorkingScale(maxWorkingScale);
        Intent = intent;
        DrawableBrushMaterializer = drawableBrushMaterializer ?? s_drawableBrushMaterializer.Value?.Value;
        RenderTargetLeaseSession = s_renderTargetLeaseSession.Value?.Value;
        if (density == 1f)
        {
            _baseTransform = Matrix.Identity;
            _baseSaveCount = -1;
            _currentTransform = Canvas.TotalMatrix.ToMatrix();
        }
        else
        {
            // Pin the base scale below all Push/Pop so RestoreToCount cannot unwind past it.
            _baseTransform = Matrix.CreateScale(density, density);
            _baseSaveCount = Canvas.Save();
            Canvas.SetMatrix((SKMatrix44)_baseTransform.ToSKMatrix());
            _currentTransform = _baseTransform;
        }

        _currentBaseTransform = _baseTransform;
        _renderTarget.BeginDraw();
    }

    private ImmediateCanvas(ImmediateCanvas parent)
    {
        parent.VerifyAccess();
        _dispatcher = Dispatcher.Current;
        _flushOnDispose = false;
        _renderTargetValue = parent._renderTargetValue;
        Canvas = parent.Canvas;
        DeviceSize = parent.DeviceSize;
        DeviceOrigin = parent.DeviceOrigin;
        LogicalSize = parent.LogicalSize;
        SurfaceDensity = parent.SurfaceDensity;
        _currentDensity = parent._currentDensity;
        _directBlendMode = parent._directBlendMode;
        _directOpacity = parent._directOpacity;
        _directOpacityFilter = parent._directOpacityFilter;
        _productRectangleCoverage = parent._productRectangleCoverage;
        _allowDeferredSameContextSampling = parent._allowDeferredSameContextSampling;
        MaxWorkingScale = parent.MaxWorkingScale;
        Intent = parent.Intent;
        DrawableBrushMaterializer = parent.DrawableBrushMaterializer;
        RenderTargetLeaseSession = parent.RenderTargetLeaseSession;
        _baseTransform = parent._currentBaseTransform;
        _currentBaseTransform = parent._currentBaseTransform;
        _baseSaveCount = Canvas.Save();
        _currentTransform = Canvas.TotalMatrix.ToMatrix();
        _renderTargetValue.BeginDraw();
    }

    ~ImmediateCanvas()
    {
        // A finalizer must never throw — an unhandled exception on the finalizer thread aborts the process.
        // Dispose can throw on a leaked / half-built canvas (dispatcher Invoke or context-lost GPU op), so the
        // GC path swallows; explicit Dispose() still surfaces errors.
        try
        {
            Dispose(disposing: false);
        }
        catch
        {
            // ignore — never crash the finalizer thread
        }
    }

    public bool IsDisposed { get; private set; }

    // A paint keeps the last shader set on it, which can hold an image on the GPU.
    private SKPaint SharedFillPaint => _sharedFillPaint ??= GpuResourceRelease.FreedByOwner(new SKPaint());

    private SKPaint SharedStrokePaint => _sharedStrokePaint ??= GpuResourceRelease.FreedByOwner(new SKPaint());

    public BlendMode BlendMode { get; set; } = BlendMode.SrcOver;

    public float Opacity { get; set; } = 1;

    /// <summary>The logical viewport, independent of the device pixel size.</summary>
    public Size LogicalSize { get; }

    /// <summary>The physical backing-surface size in device pixels (<c>ceil(LogicalSize × SurfaceDensity)</c>).</summary>
    public PixelSize DeviceSize { get; }

    internal PixelPoint DeviceOrigin { get; }

    /// <summary>
    /// Pixel density of the current coordinate space. Equals <see cref="SurfaceDensity"/> normally;
    /// 1 inside a <see cref="PushDeviceSpace"/> block.
    /// </summary>
    public float Density => _currentDensity;

    /// <summary>
    /// The immutable density the backing surface is rasterized at (device px per logical unit), fixed at
    /// construction: the output scale on the root canvas, the buffer's working scale on a nested one.
    /// </summary>
    public float SurfaceDensity { get; }

    /// <summary>Working-scale ceiling forwarded into nested pulls. <c>+Inf</c> = no ceiling.</summary>
    public float MaxWorkingScale { get; }

    /// <summary>
    /// Preview or delivery classification, inherited by brush intermediates and nested requests opened from
    /// this canvas. <see cref="RenderIntent.Preview"/> degrades on an allocation failure;
    /// <see cref="RenderIntent.Delivery"/> fails instead of dropping the contribution.
    /// </summary>
    public RenderIntent Intent { get; }

    /// <summary>
    /// Runtime hook that materializes a <see cref="DrawableBrush.Resource"/>'s nested content into an
    /// <see cref="SKImage"/> covering <paramref name="bounds"/> at <paramref name="scale"/> device px per
    /// logical unit. The executor sets it while a canvas is open and clears it when the canvas closes;
    /// without it a DrawableBrush fill degrades or fails as <see cref="Intent"/> describes.
    /// </summary>
    public DrawableBrushMaterializer? DrawableBrushMaterializer { get; internal set; }

    /// <summary>
    /// The render pass's target lease session, or <see langword="null"/> outside one. Brush-owned intermediates
    /// allocate through it so a caller-supplied <see cref="IRenderTargetFactory"/> is honoured.
    /// </summary>
    internal RenderTargetLeaseSession? RenderTargetLeaseSession { get; set; }

    /// <summary>
    /// Creates a brush constructor bound to this canvas's current density, working-scale ceiling and
    /// render intent, so a caller painting onto this canvas never has to restate them.
    /// </summary>
    /// <param name="bounds">The logical frame the brush maps onto.</param>
    /// <param name="brush">The brush to paint with, or <see langword="null"/> for no paint.</param>
    /// <param name="blendMode">The blend mode to configure.</param>
    public BrushConstructor CreateBrushConstructor(Rect bounds, Brush.Resource? brush, BlendMode blendMode)
        => CreateCanvasBrushConstructor(bounds, brush, blendMode, _currentDensity, canvasTotalMatrix: null);

    private BrushConstructor CreateCanvasBrushConstructor(
        Rect bounds,
        Brush.Resource? brush,
        BlendMode blendMode,
        float scale,
        SKMatrix? canvasTotalMatrix)
        => new(
            bounds,
            brush,
            blendMode,
            scale,
            MaxWorkingScale,
            Intent,
            DrawableBrushMaterializer,
            RenderTargetLeaseSession,
            ResolveCanvasSvgDensity(brush, scale),
            canvasTotalMatrix);

    private float ResolveCanvasSvgDensity(Brush.Resource? brush, float fallbackScale)
    {
        // Only an SVG image brush, given directly or behind presenters, reads this density.
        if (brush is not (ImageBrush.Resource { Source.Picture: not null } or BrushPresenter.Resource))
            return fallbackScale;

        Matrix totalTransform = Canvas.TotalMatrix.ToMatrix();
        if (DeviceGridAlignment.IsPerspective(totalTransform))
            return fallbackScale;

        return DeviceGridAlignment.ResolveAffineDensity(totalTransform, fallbackScale);
    }

    public Matrix Transform
    {
        get { return _currentTransform; }
        // Internal: bypasses the base CTM. Public mutation goes through PushTransform.
        internal set
        {
            if (_currentTransform == value)
                return;

            _currentTransform = value;
            Canvas.SetMatrix((SKMatrix44)_currentTransform.ToSKMatrix());
        }
    }

    internal SKCanvas Canvas { get; }

    internal static ImmediateCanvas CreateExecutorManaged(
        RenderTarget renderTarget,
        float density,
        float maxWorkingScale,
        Size logicalSize,
        RenderIntent intent,
        PixelPoint deviceOrigin = default)
        => new(
            renderTarget,
            density,
            maxWorkingScale,
            logicalSize,
            intent,
            flushOnDispose: false,
            deviceOrigin);
