using Beutl.Engine;
using Beutl.Graphics.Effects;

namespace Beutl.Graphics.Rendering;

public class FilterEffectRenderNode(FilterEffect.Resource filterEffect) : ContainerRenderNode
{
    public (FilterEffect.Resource Resource, int Version)? FilterEffect { get; private set; } = filterEffect.Capture();

    public bool Update(FilterEffect.Resource? fe)
    {
        if (!fe.Compare(FilterEffect))
        {
            FilterEffect = fe.Capture();
            MarkChanged();
            return true;
        }

        return false;
    }

    /// <summary>Gets an optional working-input scale contract.</summary>
    /// <returns>
    /// A contract applied after input isolation, or <see langword="null"/> for supply-driven scale.
    /// </returns>
    /// <remarks>
    /// Override this hook instead of <see cref="Process"/>. The contract is folded into the first authored operation
    /// and evaluated per surviving branch; multi-input effects use the densest concrete result. It must be deterministic
    /// because symbolic metadata resolution may evaluate it again. Effects that author no operations remain pass-through.
    /// </remarks>
    protected virtual RenderScaleContract? GetWorkingScaleContract() => null;

    /// <summary>Reads each input's recorded metadata hint into one array.</summary>
    /// <remarks>A loop, since a method group over the instance hint reader builds a delegate per recording.</remarks>
    private static RenderFragmentMetadata[] RecordedMetadataHints(
        RenderNodeContext context,
        IReadOnlyList<RenderFragmentHandle> inputs)
    {
        var hints = new RenderFragmentMetadata[inputs.Count];
        for (int index = 0; index < hints.Length; index++)
            hints[index] = context.GetRecordedMetadataHint(inputs[index]);
        return hints;
    }

    public override void Process(RenderNodeContext context)
    {
        if (FilterEffect is not { } effectSnapshot || !effectSnapshot.Resource.IsEnabled)
        {
            context.PassThrough();
            return;
        }

        if (context.Inputs.Count == 0)
            return;

        FilterEffect.Resource effectResource = effectSnapshot.Resource;
        if (effectResource.GetOriginal() is null)
        {
            throw new InvalidOperationException(
                "FilterEffectRenderNode cannot process a detached filter-effect resource. "
                + "Use an attached resource or override Process() in a custom render node that supports detached resources.");
        }

        bool hasConcreteInputMetadata = context.TryCalculateInputBounds(out Rect inputBounds);
        Rect recordedInputBounds = hasConcreteInputMetadata
            ? inputBounds
            : context.CalculateRecordedInputBoundsHint();
        IReadOnlyList<RenderFragmentHandle> effectInputs = context.Inputs;
        bool requiresInputIsolation = AnyInputRequiresIsolation(effectInputs);

        bool hasFiniteIsolationDomain = false;
        Rect isolationDomain = default;
        RenderFragmentMetadata[] authorInputMetadata;
        if (requiresInputIsolation)
        {
            if (context.TryCalculateFiniteIsolationDomain(out isolationDomain))
            {
                if (isolationDomain.Width == 0 || isolationDomain.Height == 0)
                {
                    context.PassThrough();
                    return;
                }

                hasFiniteIsolationDomain = true;
                inputBounds = isolationDomain;
                hasConcreteInputMetadata = true;
                recordedInputBounds = isolationDomain;
            }
            else
            {
                inputBounds = default;
                hasConcreteInputMetadata = false;
            }

            authorInputMetadata =
            [
                new RenderFragmentMetadata(recordedInputBounds, EffectiveScale.Unbounded),
            ];
        }
        else
        {
            authorInputMetadata = RecordedMetadataHints(context, effectInputs);
        }
        float outputScale = context.OutputScale;
        float maxWorkingScale = context.MaxWorkingScale;

        FilterEffectWorkingScalePolicy? workingScalePolicy = null;
        FilterEffectWorkingScalePolicy GetOrCreateWorkingScalePolicy()
            => workingScalePolicy ??= new FilterEffectWorkingScalePolicy(
                GetWorkingScaleContract() ?? RenderScaleContract.MaterializeAtWorkingScale);

        bool hasResolvedWorkingScale = hasConcreteInputMetadata && authorInputMetadata.Length == 1;
        FilterEffectContext recordingContext;
        if (hasResolvedWorkingScale)
        {
            recordingContext = new FilterEffectContext(
                inputBounds,
                context.OutputScale,
                () => ResolveWorkingScale(
                    authorInputMetadata,
                    authorInputMetadata.SelectToArray(static item => item.Bounds),
                    outputScale,
                    maxWorkingScale,
                    GetOrCreateWorkingScalePolicy()),
                context);
        }
        else
        {
            recordingContext = new FilterEffectContext(
                hasConcreteInputMetadata ? inputBounds : Rect.Invalid,
                context.OutputScale,
                workingScale: default,
                renderContext: context,
                hasResolvedWorkingScale: false);
        }
        try
        {
            recordingContext.ApplyTransactional(effectResource);
            IReadOnlyList<IFEItem> items = recordingContext.GetOrderedItems();
            if (recordingContext.IsPreviewFrame)
                EffectEditingPlacement.ObserveFilter(effectResource, items, context);
            if (items.Count == 0)
            {
                context.PassThrough();
                return;
            }

            FilterEffectWorkingScalePolicy resolvedWorkingScalePolicy = GetOrCreateWorkingScalePolicy();
            if (!requiresInputIsolation
                && effectInputs.Count > 1
                && HasDistinctDepthMetadata(context, effectInputs)
                && !items.OfType<IFEItem_Custom>().Any()
                && !items.OfType<FEItem_ShaderGraph>().Any(static g => g.Description.UsesGroupOrigin))
            {
                RenderInputStamp? perInputStamp = AnyReusesWorkForUnchangedInput(items)
                    ? RenderInputStamp.CaptureInputs(this)
                    : null;
                var published = new List<RenderFragmentHandle>(effectInputs.Count);
                for (int i = 0; i < effectInputs.Count; i++)
                {
                    RenderFragmentHandle singleInput = effectInputs[i];
                    SceneDepthMetadata? singleDepth = context.TryGetDepthMetadata(singleInput, out SceneDepthMetadata meta)
                        ? meta
                        : null;
                    Rect singleBounds = i < authorInputMetadata.Length
                        ? authorInputMetadata[i].Bounds
                        : Rect.Invalid;
                    using var singleContext = new FilterEffectContext(
                        singleBounds,
                        context.OutputScale,
                        workingScale: default,
                        renderContext: context,
                        hasResolvedWorkingScale: false);
                    singleContext.OverrideDepthMetadata(singleDepth);
                    singleContext.ApplyTransactional(effectResource);
                    IReadOnlyList<IFEItem> singleItems = singleContext.GetOrderedItems();
                    if (singleItems.Count == 0)
                    {
                        published.Add(singleInput);
                    }
                    else
                    {
                        IReadOnlyList<RenderFragmentHandle> singleOutputs = RecordEffectItems(
                            context,
                            singleItems,
                            [singleInput],
                            resolvedWorkingScalePolicy,
                            outputScale,
                            maxWorkingScale,
                            perInputStamp,
                            perInputStamp?.WithNode(this));
                        published.AddRange(singleOutputs);
                    }

                    singleContext.TransferResources();
                }

                context.PublishRange(published);
                return;
            }

            if (requiresInputIsolation)
            {
                effectInputs =
                [
                    hasFiniteIsolationDomain
                        ? context.Layer(effectInputs, isolationDomain)
                        : context.OwningTargetLayer(effectInputs),
                ];
            }

            // A callback that keeps work across frames learns whether its targets changed from what the nodes below
            // recorded. They have recorded by now, since recording walks children first, and nothing has run yet.
            RenderInputStamp? inputStamp = AnyReusesWorkForUnchangedInput(items)
                ? RenderInputStamp.CaptureInputs(this)
                : null;
            IReadOnlyList<RenderFragmentHandle> current = RecordEffectItems(
                context,
                items,
                effectInputs,
                resolvedWorkingScalePolicy,
                outputScale,
                maxWorkingScale,
                inputStamp,
                inputStamp?.WithNode(this));
            context.PublishRange(current);
            recordingContext.TransferResources();
        }
        finally
        {
            recordingContext.Dispose();
        }
    }

    private static bool HasDistinctDepthMetadata(
        RenderNodeContext context,
        IReadOnlyList<RenderFragmentHandle> inputs)
    {
        SceneDepthMetadata? first = null;
