using Beutl.Graphics.Backend.Vulkan;
using Beutl.Graphics.Rendering;
using Beutl.Graphics.Rendering.Requests;
using Beutl.Graphics.Shaders;
using Beutl.Logging;
using Beutl.Media;
using Microsoft.Extensions.Logging;
using SkiaSharp;

namespace Beutl.Graphics.Effects;

/// <summary>
/// Executes the filter operations recorded in a <see cref="FilterEffectContext"/> on a set of <see cref="EffectTargets"/>.
/// </summary>
/// <remarks>
/// <para>
/// The public constructor builds a <i>standalone</i> executor, which allocates its own intermediates from
/// the process-wide shared graphics context. That is the right answer only when the executor belongs to no
/// render — there is no caller allocation policy to honour.
/// </para>
/// <para>
/// Inside a custom effect callback there is one, so call
/// <see cref="CustomFilterEffectContext.CreateExecutor(EffectTargets, SKImageFilterBuilder)"/>
/// instead of constructing an executor: it carries
/// the running render's lease session, and so allocates through a caller-supplied
/// <see cref="IRenderTargetFactory"/> rather than drawing factory-made inputs into a shared-context buffer.
/// </para>
/// </remarks>
public sealed partial class FilterEffectExecutor : IDisposable
{
    private static readonly ILogger s_logger = Log.CreateLogger("FilterEffectExecutor");
    // Replaced rather than copied field by field when the working scale or execution context changes,
    // so whatever this executor starts takes the current values. Its program acquirers are always set.
    private FilterEffectExecutionSettings _settings;
    private ProgramCache<CachedSkRuntimeEffect>? _ownedProgramCache;
    private ProgramCache<ShaderGraphPipeline>? _ownedGraphProgramCache;
    private Dictionary<EffectTarget, PendingSkiaTarget>? _pendingSkiaTargets;
    // Whether an item of the pending chain reads positions in the coordinates of the bounds (IFEItem_Skia.NeedsBoundsCoordinates).
    private bool _pendingChainNeedsBoundsCoordinates;
    private bool _customEffectBoundaryMaterialized;

    /// <param name="drawableBrushMaterializer">
    /// The hook that rasterizes a <see cref="DrawableBrush.Resource"/> an effect paints with, or
    /// <see langword="null"/> when the caller applies no drawable brush. Stated rather than defaulted: left
    /// implicit, a <see cref="DrawableBrush"/> resolves to transparent instead of to its content.
    /// </param>
    public FilterEffectExecutor(
        EffectTargets targets,
        SKImageFilterBuilder builder,
        RenderIntent intent,
        RenderRequestPurpose purpose,
        DrawableBrushMaterializer? drawableBrushMaterializer,
        float outputScale = 1f,
        float workingScale = 1f,
        float maxWorkingScale = float.PositiveInfinity,
        Rect? targetDomain = null)
        : this(
            targets,
            builder,
            new FilterEffectExecutionSettings(intent, purpose)
            {
                DrawableBrushMaterializer = drawableBrushMaterializer,
                OutputScale = outputScale,
                WorkingScale = workingScale,
                MaxWorkingScale = maxWorkingScale,
                TargetDomain = targetDomain,
            })
    {
    }

    /// <remarks>Without program acquirers in <paramref name="settings"/>, the executor keeps its own caches.</remarks>
    internal FilterEffectExecutor(
        EffectTargets targets,
        SKImageFilterBuilder builder,
        FilterEffectExecutionSettings settings)
    {
        ArgumentNullException.ThrowIfNull(targets);
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(settings);
        BufferDimensionBudget.ThrowIfUninitialized(settings.Budget, nameof(settings));

        Builder = builder;
        CurrentTargets = targets;
        _settings = settings with
        {
            OutputScale = SanitizePositiveFinite(settings.OutputScale, nameof(settings.OutputScale)),
            WorkingScale = SanitizePositiveFinite(settings.WorkingScale, nameof(settings.WorkingScale)),
            MaxWorkingScale = SanitizeCeiling(settings.MaxWorkingScale, nameof(settings.MaxWorkingScale)),
            ProgramAcquirer = settings.ProgramAcquirer ?? AcquireOwnedProgram,
            ShaderGraphProgramAcquirer = settings.ShaderGraphProgramAcquirer ?? AcquireOwnedShaderGraphProgram,
        };
    }

    internal RenderExecutionContext? ExecutionContext
    {
        get => _settings.ExecutionContext;
        set => _settings = _settings with { ExecutionContext = value };
    }

    /// <summary>
    /// What the targets were made from, with the stamp of the node that records the effect, when the renderer vouches
    /// for it, or <see langword="null"/>. It reaches the callbacks of <see cref="Apply(FilterEffectContext)"/> that keep
    /// work across frames (<see cref="CustomFilterEffectOptions.ReusesWorkForUnchangedInput"/>), up to the first
    /// callback without that option, and no executor a callback starts.
    /// </summary>
    /// <remarks>
    /// A callback that the effect's first item runs receives the node's inputs as they are, so it is given the stamp of
    /// the inputs (<see cref="FilterEffectContext.InputStamp"/>), which the effect's own settings leave alone.
    /// </remarks>
    internal CustomEffectInputSource? InputSource { get; set; }

    public SKImageFilterBuilder Builder { get; }

    public EffectTargets CurrentTargets { get; }

    /// <summary>The render request's output scale <c>s_out</c>. Sanitized to positive-finite.</summary>
    public float OutputScale => _settings.OutputScale;

    /// <summary>
    /// Working density <c>w</c> for buffer allocation. Reduced in place by <see cref="Flush"/>
    /// when the dimension clamp fires. Sanitized to positive-finite.
    /// </summary>
    public float WorkingScale
    {
        get => _settings.WorkingScale;
        private set => _settings = _settings with { WorkingScale = value };
    }

    /// <summary>Working-scale ceiling forwarded into nested canvases. NaN or non-positive becomes +Inf (no ceiling).</summary>
    public float MaxWorkingScale => _settings.MaxWorkingScale;

    /// <summary>
    /// Gets the budget an allocation from this executor is held to, on both axes.
    /// </summary>
    /// <remarks>
    /// Resolved per call rather than in the constructor: an executor can outlive the moment the graphics
    /// context first answers, and until it does the engine ceiling stands in for the device's own limit.
    /// </remarks>
    public BufferDimensionBudget Budget => _settings.ResolveBudget();

    /// <summary>Gets the explicit preview or delivery classification for this execution.</summary>
    public RenderIntent Intent => _settings.Intent;

    /// <summary>Gets the explicit request purpose for this execution.</summary>
    public RenderRequestPurpose Purpose => _settings.Purpose;

    private static float SanitizeCeiling(float value, string name)
    {
        float sanitized = RenderScaleUtilities.SanitizeMaxWorkingScale(value);
        return sanitized != value ? LogAndFallback(value, name, sanitized) : sanitized;
    }

    private static float SanitizePositiveFinite(float value, string name)
    {
        if (float.IsFinite(value) && value > 0f)
            return value;
        s_logger.LogWarning("FilterEffectExecutor: {Param} ({Value}) is not positive-finite; falling back to 1.0.",
            name, value);
        return 1f;
    }

    private static float LogAndFallback(float value, string name, float fallback)
    {
        s_logger.LogWarning("FilterEffectExecutor: {Param} ({Value}) is not positive; falling back to {Fallback}.",
            name, value, fallback);
        return fallback;
    }

    private ProgramCacheLease<CachedSkRuntimeEffect> AcquireOwnedProgram(
        EffectTarget target,
        string source)
    {
        ProgramCache<CachedSkRuntimeEffect> cache =
            _ownedProgramCache ??= SkRuntimeEffectProgramCache.Create();
        RenderTarget destination = target.RenderTarget
            ?? throw new InvalidOperationException(
                "An effect-item shader program requires a materialized execution destination.");
        return SkRuntimeEffectProgramCache.AcquireForDestination(
            cache,
            destination,
            source);
    }

    private ProgramCacheLease<ShaderGraphPipeline> AcquireOwnedShaderGraphProgram(VulkanContext context, ShaderPassDescription pass,
        ShaderProgramIdentity identity)
    {
        ProgramCache<ShaderGraphPipeline> cache = _ownedGraphProgramCache ??= ShaderGraphPipeline.CreateCache();
        cache.SynchronizeContext(cache, context);
        return ShaderGraphPipeline.Acquire(cache, new ProgramCacheContextKey(cache, context, "shader-graph", "v1"), context, pass, identity);
    }

    public void Dispose()
    {
        _ownedProgramCache?.Dispose();
        _ownedGraphProgramCache?.Dispose();
    }

    private void BeginSkiaChain()
    {
        if (_pendingSkiaTargets is not null) return;
        _pendingSkiaTargets = new Dictionary<EffectTarget, PendingSkiaTarget>();
        foreach (EffectTarget target in CurrentTargets)
        {
            Rect physicalBounds = target.Placement.RasterBounds.Translate(
                target.OriginalBounds.Position - target.Bounds.Position);
            // OriginalBounds cannot serve as the anchor frame: a stage the fallback executor allocated
            // itself begins a chain with OriginalBounds == Bounds, which anchors the chain at zero.
            _pendingSkiaTargets.Add(
                target,
                new PendingSkiaTarget(
                    target.Bounds,
                    physicalBounds,
                    new Rect(default, target.Bounds.Size)));
        }
    }

    public void Apply(FilterEffectContext context) => Apply(context, null);

    /// <param name="requiredOutput">
    /// The part of the output the caller keeps, or <see langword="null"/> for all of it. A shader graph that only Skia
    /// filters with a sampling footprint follow then produces only what they read of it. It holds for this call alone:
    /// nested executors and continuations produce all of their output.
    /// </param>
    internal void Apply(FilterEffectContext context, Rect? requiredOutput)
    {
        ArgumentNullException.ThrowIfNull(context);
        if (CurrentTargets.Count == 0) return;
        context.PrepareStandaloneResourcesForExecution();

        IReadOnlyList<IFEItem> items = context.GetOrderedItems();
        CustomEffectInputSource? inputSource = InputSource;
        for (int index = 0; index < items.Count; index++)
        {
            // Nothing has acted on the targets yet, so they hold the inputs as the nodes below recorded them.
            bool first = index == 0;
            if (index == context._items.Count && context._renderTimeItems.Count > 0)
            {
                Flush(false);
                if (CurrentTargets.Count == 0) return;
            }
            IFEItem item = items[index];
            switch (item)
            {
                case IFEItem_Skia skia:
                    if (skia.NeedsOneTarget && CurrentTargets.Count > 1)
                    {
                        Flush(false);
                        MergeTargets();
                        if (CurrentTargets.Count == 0) return;
                    }

                    AccumulateSkiaItem(skia);
                    break;
                case IFEItem_Custom custom:
                    // Flush pending filters, preserving existing rasters when the callback accepts their placement.
                    AlignedPlacement? placement = Flush(force: true, callbackOptions: custom.Options);
                    if (CurrentTargets.Count == 0) return;
                    bool controlsContinuation = custom.Options.HasFlag(CustomFilterEffectOptions.ControlsContinuation);
                    bool reusesWork = custom.Options.HasFlag(CustomFilterEffectOptions.ReusesWorkForUnchangedInput);
                    CustomEffectInputSource? source = reusesWork ? inputSource : null;
                    if (source is not null && first && context.InputStamp is { } inputStamp)
                        source = source with { Stamp = inputStamp };
                    RunCustomEffectItem(
