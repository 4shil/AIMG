using System.Runtime.ExceptionServices;
using Beutl.Graphics.Effects;
using Beutl.Graphics.Rendering.Cache;
using Beutl.Graphics.Shaders;
using Beutl.Media;
using SkiaSharp;

namespace Beutl.Graphics.Rendering.Requests;

internal sealed partial class RenderRequestExecutor
{
    private sealed partial class RenderRequestExecutionState
    {
        private void ReplayOpacityMask(
            RenderFragmentReference fragment,
            ImmediateCanvas destination,
            EffectiveScale callerScale)
        {
            if (fragment.Inputs.Length != 1)
                throw new InvalidOperationException("An opacity mask requires exactly one input.");

            if (_activeLayerDepthCollector is not null
                && ReferenceEquals(destination.Canvas, _activeLayerDepthCanvas)
                && fragment.Inputs[0].CanBeUsedAsValueInput
                && fragment.Bounds.Width > 0
                && fragment.Bounds.Height > 0)
            {
                Rect targetBounds = ResolveDepthMaskedTargetBounds(fragment, destination);
                if (targetBounds.Width > 0 && targetBounds.Height > 0)
                {
                    // Materialize the masked result so depth collection sees the exact post-mask alpha coverage,
                    // sized to the region required by the destination while keeping payload.BrushBounds intact.
                    IReadOnlyList<MaterializedRenderValue> maskedValues = MaterializeOpacityComposite(
                        fragment,
                        destination,
                        fragment.EffectiveScale.IsUnbounded ? callerScale : null,
                        targetBounds);
                    try
                    {
                        DrawValues(maskedValues, destination);
                    }
                    finally
                    {
                        foreach (MaterializedRenderValue masked in maskedValues)
                            ReleaseUnpublished(masked);
                    }
                    return;
                }
            }

            var payload = (OpacityMaskRenderFragmentPayload)fragment.Payload!;
            bool savedAllowsDepthless = _activeLayerAllowsDepthlessCoverage;
            if (ReferenceEquals(destination.Canvas, _activeLayerDepthCanvas))
                _activeLayerAllowsDepthlessCoverage = false;
            try
            {
                _ = payload.Mask.Registry.Use(
                    payload.Mask,
                    mask =>
                    {
                        using (destination.PushOpacityMask(mask, payload.BrushBounds, payload.Invert))
                            Replay(fragment.Inputs[0], destination, callerScale);
                        return true;
                    });
            }
            finally
            {
                _activeLayerAllowsDepthlessCoverage = savedAllowsDepthless;
            }
        }

        private Rect ResolveDepthMaskedTargetBounds(
            RenderFragmentReference fragment,
            ImmediateCanvas destination)
        {
            Rect bounds = fragment.Bounds;
            Rect required = ResolveFragmentRequirement(fragment, fragment.Bounds);
            if (RenderRectValidation.IsFiniteNonNegative(required) && required.Width > 0 && required.Height > 0)
            {
                bounds = bounds.Intersect(required);
            }

            SKRect localClip = destination.Canvas.LocalClipBounds;
            if (localClip is { Width: > 0, Height: > 0 }
                && float.IsFinite(localClip.Left) && float.IsFinite(localClip.Top)
                && float.IsFinite(localClip.Right) && float.IsFinite(localClip.Bottom))
            {
                bounds = bounds.Intersect(new Rect(localClip.Left, localClip.Top, localClip.Width, localClip.Height));
            }

            return bounds;
        }

        private IReadOnlyList<MaterializedRenderValue> MaterializeOpacityComposite(
            RenderFragmentReference fragment,
            ImmediateCanvas currentTarget,
            EffectiveScale? requestedScale,
            Rect? targetBoundsOverride = null)
        {
            if (fragment.Inputs.Length != 1)
            {
                throw new InvalidOperationException(fragment.Kind == RenderFragmentKind.OpacityMask
                    ? "An opacity mask requires exactly one input."
                    : "An opacity fragment requires exactly one input.");
            }
            Rect compositeBounds = targetBoundsOverride ?? fragment.Bounds;
            if (compositeBounds.Width <= 0 || compositeBounds.Height <= 0)
            {
                CompleteFragmentUse(fragment.Inputs[0]);
                return [];
            }

            EffectiveScale scale = ClampToActiveDeviceGrid(
                compositeBounds,
                requestedScale ?? ResolveConcreteScale(fragment));
            RenderFragmentReference input = fragment.Inputs[0];
            IReadOnlyList<MaterializedRenderValue> values = Materialize(
                input,
                currentTarget,
                input.EffectiveScale.IsUnbounded ? scale : null);
            try
            {
                MaterializedRenderValue value = CreateOwnedValue(
                    compositeBounds,
                    scale,
                    allowPreviewDrop: _previewDropEligibleMaterializations.Contains(fragment));
                // The composite occupies one animation slot, including when only one glyph remains visible.
                if (TextPartTag.GetCommon(values, static value => value.TextPart) is { } textPart)
                    value.TextPart = textPart with { IncludeHiddenUnits = false };
                bool succeeded = false;
                try
                {
                    using (var canvas = CreateValueCanvas(value))
                    using (canvas.PushTransform(value.RasterAlignmentTransform))
                    {
                        if (fragment.Payload is OpacityMaskRenderFragmentPayload mask)
                        {
                            DrawMasked(mask, values, canvas);
                        }
                        else
                        {
                            using (canvas.PushOpacity(((OpacityRenderFragmentPayload)fragment.Payload!).Opacity))
                                DrawValues(values, canvas);
                        }
                    }

                    if (_depthRequiredFragments.Contains(fragment) && values.Count == 1 && values[0].Depth is not null)
                    {
                        if (fragment.Payload is OpacityMaskRenderFragmentPayload)
                        {
                            Backend.IGraphicsContext? gfx = Backend.GraphicsContextFactory.SharedContext;
                            Backend.ITexture2D? maskedColor = value.Target.Texture;
                            if (gfx is not null && maskedColor is not null)
                            {
                                value.Target.PrepareForSampling(RenderTargetSamplingIntent.BackendInterop);
                                ShaderImageFrame maskedFrame = new(
                                    value.CompleteBounds,
                                    value.RasterBounds,
                                    value.DeviceBounds.Size,
                                    value.EffectiveScale.Value);
                                RenderDepthSnapshot? maskedDepth = DepthTransformPasses.CompositeOver(
                                    gfx,
                                    underDepth: null,
                                    values[0].Depth,
                                    maskedColor,
                                    maskedFrame,
                                    Matrix.Identity,
                                    maskedFrame);
                                if (maskedDepth is not null)
                                    value.SetDepth(maskedDepth);
                            }
                        }
                        else if (fragment.Payload is OpacityRenderFragmentPayload opacityPayload
                            && opacityPayload.Opacity > 1e-4f)
                        {
                            value.AttachDepthCopy(values[0].Depth);
                        }
                    }

                    succeeded = true;
                    return [value];
                }
                finally
                {
                    if (!succeeded)
                        ReleaseUnpublished(value);
                }
            }
            finally
            {
                CompleteFragmentUse(input);
            }
        }

        // Kept out of MaterializeOpacityComposite so that only the mask path allocates the callback's closure.
        private void DrawMasked(
            OpacityMaskRenderFragmentPayload payload,
            IReadOnlyList<MaterializedRenderValue> values,
            ImmediateCanvas canvas)
            => _ = payload.Mask.Registry.Use(
                payload.Mask,
                mask =>
                {
                    using (canvas.PushOpacityMask(mask, payload.BrushBounds, payload.Invert))
                        DrawValues(values, canvas);
                    return true;
                });

        private IReadOnlyList<MaterializedRenderValue> ExecuteOpaque(
            RenderFragmentReference fragment,
            ImmediateCanvas currentTarget,
            EffectiveScale? requestedScale)
            => ExecuteOnDeviceGrid(
                currentTarget,
                () => ExecuteOpaqueCore(fragment, currentTarget, requestedScale));

        private IReadOnlyList<MaterializedRenderValue> ExecuteOpaqueCore(
            RenderFragmentReference fragment,
            ImmediateCanvas currentTarget,
            EffectiveScale? requestedScale)
        {
            var payload = (OpaqueRenderFragmentPayload)fragment.Payload!;
            OpaqueRenderDescription description = payload.Description;
            var flattened = new List<MaterializedRenderValue>();
            var inputReadbacks = new List<bool>();
            var inputRanges = new List<RenderExecutionInputRange>(fragment.Inputs.Length);
            EffectiveScale outputSupply = requestedScale
                ?? (!fragment.EffectiveScale.IsUnbounded
                    ? fragment.EffectiveScale
                    : EffectiveScale.At(currentTarget.Density));
            for (int inputIndex = 0; inputIndex < fragment.Inputs.Length; inputIndex++)
            {
                RenderFragmentReference input = fragment.Inputs[inputIndex];
                IReadOnlyList<MaterializedRenderValue> inputValues = Materialize(
                    input,
                    currentTarget,
                    input.EffectiveScale.IsUnbounded
                        ? ResolveOpaqueInputCallerScale(fragment, description, inputIndex, outputSupply)
                        : null);
                RenderInputReadback readback = payload.InputReadbacks[inputIndex];
                readback.ValidateRuntimeCount(input.ValueCardinality, inputValues.Count);
                inputRanges.Add(new RenderExecutionInputRange(flattened.Count, inputValues.Count));
                for (int valueIndex = 0; valueIndex < inputValues.Count; valueIndex++)
                {
                    flattened.Add(inputValues[valueIndex]);
                    inputReadbacks.Add(readback.RequiresValue(valueIndex));
                }
            }

            try
            {
                if (payload.Topology == OpaqueRenderTopology.Map)
                {
                    var mapped = new List<MaterializedRenderValue>();
                    for (int inputIndex = 0; inputIndex < flattened.Count; inputIndex++)
                    {
                        MaterializedRenderValue input = flattened[inputIndex];
                        Rect outputBounds = description.Bounds.TransformBounds([input.CompleteBounds]);
                        EffectiveScale outputScale = requestedScale
                            ?? description.Scale.Resolve(
                                [input.EffectiveScale],
                                outputBounds,
                                _options.OutputScale,
                                _options.MaxWorkingScale);
                        mapped.AddRange(InvokeOpaque(
                            fragment,
                            description,
                            [input],
                            [inputReadbacks[inputIndex]],
                            [new RenderExecutionInputRange(0, 1)],
                            outputBounds,
                            outputScale,
                            description.ValueCardinality));
                    }

                    return mapped;
                }

                Rect declaredBounds = description.Bounds.TransformBounds(
                    flattened.SelectToArray(static value => value.CompleteBounds));
                EffectiveScale declaredScale = requestedScale
                    ?? description.Scale.Resolve(
                        flattened.SelectToArray(static value => value.EffectiveScale),
                        declaredBounds,
                        _options.OutputScale,
                        _options.MaxWorkingScale);
                IReadOnlyList<MaterializedRenderValue> result = InvokeOpaque(
                    fragment,
                    description,
                    flattened,
                    inputReadbacks,
                    inputRanges,
                    declaredBounds,
                    declaredScale,
                    description.ValueCardinality);
                return result;
            }
            finally
            {
                foreach (RenderFragmentReference input in fragment.Inputs)
                    CompleteFragmentUse(input);
            }
        }

        private IReadOnlyList<MaterializedRenderValue> ExecuteEffectItem(
            RenderFragmentReference fragment,
            ImmediateCanvas currentTarget,
            EffectiveScale? requestedScale)
            => ExecuteOnDeviceGrid(
                currentTarget,
                () => ExecuteEffectItemCore(fragment, currentTarget, requestedScale),
                normalizeGridPhase: fragment.Payload is FilterEffectSegmentRenderFragmentPayload payload
                                    && payload.StripsDeviceGridPhase);

        private IReadOnlyList<MaterializedRenderValue> ExecuteEffectItemCore(
            RenderFragmentReference fragment,
            ImmediateCanvas currentTarget,
            EffectiveScale? requestedScale)
        {
            Rect requiredRegion = ResolveFragmentRequirement(fragment, fragment.Bounds);
            var payload = (FilterEffectSegmentRenderFragmentPayload)fragment.Payload!;
            if (FilterEffectSegmentDirectReplaySupport.CanMaterialize(fragment))
            {
                return ExecuteDirectSkiaFilterMaterialization(
                    fragment,
                    currentTarget,
                    payload,
                    requiredRegion,
                    requestedScale);
            }

            var inputs = new EffectRenderValues();
            EffectiveScale inputRequestScale = requestedScale
                ?? (!fragment.EffectiveScale.IsUnbounded
                    ? fragment.EffectiveScale
                    : EffectiveScale.At(currentTarget.Density));
            for (int index = 0; index < fragment.Inputs.Length; index++)
            {
                RenderFragmentReference input = fragment.Inputs[index];
                inputs.Append(Materialize(
                    input,
                    currentTarget,
                    input.EffectiveScale.IsUnbounded ? inputRequestScale : null));
            }

            try
            {
                return payload.Context.Registry.Use(
                    payload.Context,
                    effectContext =>
                    {
                        using EffectTargets targets = CreateEffectTargets(
                            inputs,
                            ResolveCallbackReadRegion(payload, inputs, requiredRegion, fragment.EffectiveScale.Value),
                            fragment.EffectiveScale.Value);
                        using var builder = new SKImageFilterBuilder();
                        using FilterEffectExecutor executor = CreateFilterEffectExecutor(
                            targets,
                            builder,
                            fragment.EffectiveScale.Value);
                        executor.InputSource = ResolveCustomEffectInputSource(fragment, effectContext);
                        ApplyFilterEffects(
                            executor,
                            effectContext,
                            payload.WorkingScalePolicy.HasValue,
                            executor.WorkingScale,
                            executor.MaxWorkingScale,
                            target: null,
                            requiredRegion);

                        EffectTargets output = executor.CurrentTargets;
                        var result = new EffectRenderValues(output.Count, output.ClippedText);
                        for (int i = 0; i < output.Count; i++)
                        {
                            result.CopyClippedTextAt(i);
                            EffectTarget target = output[i];
                            if (target.RenderTarget is not { } renderTarget)
                                continue;

                            // A part still stands for all of its value, as far as the effects moved it.
                            MaterializedRenderValue value = MaterializeEffectItemTarget(
                                target,
                                renderTarget,
                                target.CompleteBounds ?? target.Bounds);
                            value.TextPart = target.TextPart;
                            _ownedValues.Add(value);

                            // Cropping the input to the backward region leaves the surrounding output
                            // undefined, so the published value must not claim it.
                            Rect selectedBounds = value.Bounds.Intersect(requiredRegion);
                            if (selectedBounds.Width == 0 || selectedBounds.Height == 0)
                            {
                                ReleaseUnpublished(value);
                                continue;
                            }

                            if (selectedBounds != value.Bounds)
                            {
                                if (value.PreserveImperativeRasterPlacement
                                    || value.RasterBounds.Contains(value.CompleteBounds))
                                {
                                    // Preserve a complete backing so later effect-item effects can sample
                                    // the physical footprint while Bounds remains the selected output.
                                    value.Bounds = selectedBounds;
                                }
                                else
                                {
                                    MaterializedRenderValue cropped = CropValue(
                                        fragment,
                                        value,
                                        selectedBounds);
                                    ReleaseUnpublished(value);
