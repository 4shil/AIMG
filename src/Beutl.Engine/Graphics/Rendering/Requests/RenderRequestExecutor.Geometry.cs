using System.Collections.Immutable;
using System.Runtime.ExceptionServices;
using Beutl.Graphics.Effects;
using Beutl.Graphics.Rendering.Cache;
using Beutl.Media;
using SkiaSharp;

namespace Beutl.Graphics.Rendering.Requests;

internal sealed partial class RenderRequestExecutor
{
    private sealed partial class RenderRequestExecutionState
    {
        private IReadOnlyList<MaterializedRenderValue> ExecuteGeometry(
            RenderFragmentReference fragment,
            ImmediateCanvas currentTarget,
            EffectiveScale? requestedScale)
            => ExecuteOnDeviceGrid(
                currentTarget,
                () => ExecuteGeometryCore(fragment, currentTarget, requestedScale));

        private IReadOnlyList<MaterializedRenderValue> ExecuteGeometryCore(
            RenderFragmentReference fragment,
            ImmediateCanvas currentTarget,
            EffectiveScale? requestedScale)
        {
            if (fragment.Inputs.Length != 1)
                throw new InvalidOperationException("A Geometry fragment requires exactly one input stream.");

            GeometryDescription description = ((GeometryRenderFragmentPayload)fragment.Payload!).Description;
            EffectiveScale requestScale = requestedScale
                ?? (!fragment.EffectiveScale.IsUnbounded
                    ? fragment.EffectiveScale
                    : EffectiveScale.At(currentTarget.Density));
            IReadOnlyList<MaterializedRenderValue> inputs = Materialize(
                fragment.Inputs[0],
                currentTarget,
                fragment.Inputs[0].EffectiveScale.IsUnbounded
                    ? ResolveInputCallerScale(description.InputDemand, 0, requestScale)
                    : null);
            var results = EffectRenderValues.MapFrom(inputs);
            try
            {
                for (int i = 0; i < inputs.Count; i++)
                {
                    results.CopyClippedTextAt(i);
                    MaterializedRenderValue input = inputs[i];
                    Rect outputBounds = description.Bounds.TransformBounds(input.CompleteBounds);
                    if (outputBounds.Width == 0 || outputBounds.Height == 0)
                        continue;

                    Rect requiredRegion = ResolveFragmentRequirement(fragment, outputBounds);
                    if (requiredRegion.Width == 0 || requiredRegion.Height == 0)
                        continue;

                    float density = requestScale.Value;
                    density = BufferDimensionBudget.EngineCeiling.ClampWorkingScaleToExactFootprint(
                        outputBounds.Translate(_activeDeviceGridOffset),
                        density);
                    EffectiveScale outputScale = EffectiveScale.At(density);
                    MaterializedRenderValue output = CreateOwnedValue(
                        requiredRegion,
                        outputScale,
                        outputBounds,
                        allowPreviewDrop: true);
                    output.TextPart = input.TextPart;
                    bool keepOutput = false;
                    try
                    {
                        Rect? finalBounds = ExecuteGeometryElement(
                            fragment,
                            description,
                            input,
                            output,
                            outputBounds,
                            requiredRegion);
                        if (finalBounds is not { Width: > 0, Height: > 0 } selectedBounds)
                            continue;

                        if (selectedBounds != requiredRegion)
                        {
                            MaterializedRenderValue cropped = CropValue(
                                output,
                                selectedBounds,
                                allowPreviewDrop: true);
                            ReleaseUnpublished(output);
                            output = cropped;
                        }

                        results.Add(output);
                        keepOutput = true;
                    }
                    finally
                    {
                        if (!keepOutput)
                            ReleaseUnpublished(output);
                    }
                }

                results.CopyClippedTextAt(inputs.Count);
                return results;
            }
            catch
            {
                foreach (MaterializedRenderValue value in results)
                    ReleaseUnpublished(value);
                throw;
            }
            finally
            {
                CompleteFragmentUse(fragment.Inputs[0]);
            }
        }

        private Rect? ExecuteGeometryElement(
            RenderFragmentReference fragment,
            GeometryDescription description,
            MaterializedRenderValue input,
            MaterializedRenderValue output,
            Rect outputBounds,
            Rect requiredRegion)
        {
            using SurfaceSnapshot.Lease inputSnapshot = SurfaceSnapshot.Take(input.Target.Value);
            SKImage inputImage = inputSnapshot.Image;
            RenderExecutionSessionToken token = CreateExecutionSessionToken();
            return token.RunAndComplete<Rect?>(
                () =>
                {
                    Func<Bitmap>? createSnapshot = description.RequiresReadback
                        ? () => SnapshotInputForReadback(input)
                        : null;
                    var executionInput = new RenderExecutionInput(
                        token,
                        input.Bounds,
                        input.EffectiveScale,
                        input.DeviceBounds,
                        input.RasterBounds,
                        inputImage,
                        createSnapshot);
                    var callbackCanvas = new RenderCallbackCanvas(
                        token,
                        output.EffectiveScale.Value,
                        requiredRegion,
                        output.DeviceBounds,
                        () => CreateExecutorCanvas(
                            output.Target,
                            output.EffectiveScale.Value,
                            _options.MaxWorkingScale,
                            output.RasterBounds.Size,
                            _options.Intent,
                            output.DeviceBounds.Position),
                        CallbackCanvasCapability.Draw,
                        rasterBounds: output.RasterBounds);
                    var session = new GeometrySession(
                        executionInput,
                        outputBounds,
                        _options.OutputScale,
                        _options.MaxWorkingScale,
                        _options.Intent,
                        _options.Purpose,
                        callbackCanvas,
                        description.Resources);
                    description.Render(session);
                    if (session.IsOutputDiscarded)
                        return null;

                    return session.OutputBounds.Intersect(requiredRegion);
                });
        }

        private MaterializedRenderValue CropValue(
            RenderFragmentReference fragment,
            MaterializedRenderValue source,
            Rect selectedBounds)
            => CropValue(
                source,
                selectedBounds,
                _previewDropEligibleMaterializations.Contains(fragment));

        private MaterializedRenderValue CropValue(
            MaterializedRenderValue source,
            Rect selectedBounds,
            bool allowPreviewDrop)
        {
            EffectiveScale scale = ClampToDeviceGrid(selectedBounds, source.EffectiveScale, source.DeviceGridOffset);
            MaterializedRenderValue cropped = CreateOwnedValue(
                selectedBounds,
                scale,
                source.CompleteBounds,
                deviceGridOffset: source.DeviceGridOffset,
                allowPreviewDrop: allowPreviewDrop);
            cropped.TextPart = source.TextPart;
            bool succeeded = false;
            try
            {
                Vector rasterTranslation = DeviceGridAlignment.ResolveRasterTranslation(
                    cropped.DeviceBounds,
                    cropped.DeviceGridOffset,
                    cropped.EffectiveScale.Value);
                using var canvas = CreateExecutorCanvas(
                    cropped.Target,
                    cropped.EffectiveScale.Value,
                    _options.MaxWorkingScale,
                    cropped.RasterBounds.Size,
                    _options.Intent,
                    cropped.DeviceBounds.Position);
                using (canvas.PushTransform(Matrix.CreateTranslation(
                           rasterTranslation.X,
                           rasterTranslation.Y)))
                {
                    canvas.ClipRectCoveringDevicePixels(selectedBounds);
                    canvas.DrawRenderTargetScaledWithoutFlush(source.Target, source.RasterBounds);
                }
                succeeded = true;
                return cropped;
            }
            finally
            {
                if (!succeeded)
                    ReleaseUnpublished(cropped);
            }
        }

        private IReadOnlyList<MaterializedRenderValue> InvokeOpaque(
            RenderFragmentReference fragment,
            OpaqueRenderDescription description,
            IReadOnlyList<MaterializedRenderValue> inputs,
            IReadOnlyList<bool> inputReadbacks,
