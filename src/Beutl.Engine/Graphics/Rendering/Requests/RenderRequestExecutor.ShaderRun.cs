using Beutl.Graphics.Shaders;
using Beutl.Media;
using SkiaSharp;

namespace Beutl.Graphics.Rendering.Requests;

internal sealed partial class RenderRequestExecutor
{
    private sealed partial class RenderRequestExecutionState
    {
        private IReadOnlyList<MaterializedRenderValue> ExecuteCompiledShaderRun(
            CompiledShaderRun run,
            ImmediateCanvas currentTarget,
            EffectiveScale? requestedScale)
            => ExecuteOnDeviceGrid(
                currentTarget,
                () => ExecuteCompiledShaderRunCore(run, currentTarget, requestedScale));

        private IReadOnlyList<MaterializedRenderValue> ExecuteCompiledShaderRunCore(
            CompiledShaderRun run,
            ImmediateCanvas currentTarget,
            EffectiveScale? requestedScale)
        {
            RenderFragmentReference inputFragment = run.GetInput(_graph);
            RenderFragmentReference outputFragment = run.GetOutput(_graph);
            ShaderDescription? wholeSourceHead = run.GetWholeSourceHead(_graph);
            Rect outputBounds = outputFragment.Bounds;
            if (outputBounds.Width == 0 || outputBounds.Height == 0)
            {
                CompleteFragmentUse(inputFragment);
                return [];
            }

            RenderFragmentReference requirementFragment = wholeSourceHead is null
                ? outputFragment
                : run.GetStage(_graph, 0);
            Rect requiredRegion = ResolveFragmentRequirement(requirementFragment, outputBounds);
            if (requiredRegion.Width == 0 || requiredRegion.Height == 0)
            {
                CompleteFragmentUse(inputFragment);
                return [];
            }

            EffectiveScale outputRequestScale = !outputFragment.EffectiveScale.IsUnbounded
                ? outputFragment.EffectiveScale
                : requestedScale ?? EffectiveScale.At(currentTarget.Density);
            EffectiveScale inputRequestScale = ResolveShaderRunInputCallerScale(
                run,
                requestedScale ?? outputRequestScale);
            IReadOnlyList<MaterializedRenderValue> inputs = Materialize(
                inputFragment,
                currentTarget,
                inputFragment.EffectiveScale.IsUnbounded ? inputRequestScale : null);
            if (inputs.Count == 0)
            {
                CompleteFragmentUse(inputFragment);
                return [];
            }
            if (inputs.Count != 1)
            {
                throw new InvalidOperationException(
                    "A compiled Shader run requires its declared single input to materialize exactly one value.");
            }

            MaterializedRenderValue input = inputs[0];
            float density = BufferDimensionBudget.EngineCeiling.ClampWorkingScaleToExactFootprint(
                outputBounds.Translate(_activeDeviceGridOffset),
                outputRequestScale.Value);
            MaterializedRenderValue output = CreateOwnedValue(
                requiredRegion,
                EffectiveScale.At(density),
                outputBounds,
                allowPreviewDrop: true,
                initializeTarget: false);
            output.TextPart = input.TextPart;
            bool succeeded = false;
            try
            {
                MaterializedRenderValue shaderInput = wholeSourceHead is null
                    ? input
                    : NormalizeSemanticShaderInput(input);
                try
                {
                    ExecuteCompiledShaderRunElement(
                        run,
                        shaderInput,
                        output,
                        outputBounds,
                        requiredRegion);
                }
                finally
                {
                    if (!ReferenceEquals(shaderInput, input))
                        ReleaseUnpublished(shaderInput);
                }

                if (_depthRequiredFragments.Contains(outputFragment) && input.Depth is not null)
                    output.AttachDepthCopy(input.Depth);

                succeeded = true;
                return [output];
            }
            finally
            {
                if (!succeeded)
                    ReleaseUnpublished(output);
                CompleteFragmentUse(inputFragment);
            }
        }

        private void ExecuteCompiledShaderRunElement(
            CompiledShaderRun run,
            MaterializedRenderValue input,
            MaterializedRenderValue output,
            Rect outputBounds,
            Rect requiredRegion)
        {
            if (TryExecuteSpirvShaderRun(
                    run,
                    input,
                    output,
                    outputBounds,
                    requiredRegion))
            {
                return;
            }

            ExecuteCompiledShaderRunProgram(
                run,
                input,
                ShaderRunDestination.ForMaterialized(output),
                outputBounds,
                requiredRegion);
        }

        private void ExecuteCompiledShaderRunProgram(
            CompiledShaderRun run,
            MaterializedRenderValue input,
            ShaderRunDestination destination,
            Rect outputBounds,
            Rect requiredRegion)
        {
            ShaderDescription? wholeSourceHead = run.GetWholeSourceHead(_graph);
            RenderFragmentReference inputFragment = run.GetInput(_graph);
            PixelRect outputDeviceBounds = destination.DeviceBounds;
            Rect outputRasterBounds = destination.RasterBounds;
            float outputScale = destination.Scale;
            ShaderEvaluationFrame frame = wholeSourceHead is null
                ? ShaderEvaluationFrame.Destination(outputDeviceBounds, outputRasterBounds)
                : RasterShaderMapping.CreateWholeSourceFrame(
                    outputBounds,
                    outputDeviceBounds,
                    outputRasterBounds,
                    outputScale);
            using SurfaceSnapshot.Lease inputSnapshot = SurfaceSnapshot.Take(input.Target.Value);
            SKImage inputImage = inputSnapshot.Image;
            ProgramCacheContextKey contextKey = CreateProgramContextKey(run.Program.Budget);
            using ProgramCacheLease<CachedSkRuntimeEffect> lease = AcquireProgram(run, contextKey);
            using var uniforms = new SKRuntimeEffectUniforms(lease.Program.Effect);
            using var runtimeChildren = new SKRuntimeEffectChildren(lease.Program.Effect);
            var children = new List<SKShader>();
            try
            {
                SKShader inputShader;
                if (wholeSourceHead is { } head)
                {
                    inputShader = RasterShaderMapping.CreateSemanticImageShader(
                        inputImage,
                        input.Target.RawValue.Context,
                        input.Bounds,
                        input.EffectiveScale.Value,
                        input.DeviceBounds,
                        input.RasterBounds,
                        outputScale,
                        frame.RasterBounds,
                        head.SourceTileMode);
                }
                else
                {
                    bool interpolatedBitmap = inputFragment.Kind == RenderFragmentKind.OpaqueSource
                        && ((OpaqueRenderFragmentPayload)inputFragment.Payload!).Description
                            .DirectReplayAtExactIntegerReduction;
                    SKSamplingOptions sampling = interpolatedBitmap
                        ? RasterShaderMapping.SamplingFor(input.EffectiveScale.Value, outputScale)
                        : SKSamplingOptions.Default;
                    SKShaderTileMode tileMode = interpolatedBitmap
                        ? SKShaderTileMode.Clamp
                        : SKShaderTileMode.Decal;
                    inputShader = inputImage.ToShader(
                        tileMode,
                        tileMode,
                        sampling,
                        RasterShaderMapping.CreateLocalMatrix(
                            outputScale,
                            input.EffectiveScale.Value,
                            outputRasterBounds,
                            input.RasterBounds));
                }
                children.Add(inputShader);
                runtimeChildren[SkslSnippetMerger.SourceChildName] = inputShader;

                if (HasExecutionContextBinders(run))
                {
                    BindCompiledShaderBindingsWithCallbacks(
                        run,
                        input,
                        outputBounds,
                        requiredRegion,
                        outputDeviceBounds,
                        outputRasterBounds,
                        outputScale,
                        uniforms,
                        runtimeChildren,
                        children);
                }
                else
                {
                    BindCompiledShaderBindingsCore(
                        run,
                        contexts: null,
                        uniforms,
                        runtimeChildren,
                        children);
                }

                using SKShader shader = lease.Program.Effect.MakeShader(uniforms, runtimeChildren);
                PaintInEvaluationFrame(destination, shader, frame);

                _shaderRunExecutions++;
                _shaderStageExecutions = checked(_shaderStageExecutions + run.StageFragmentIndices.Length);
                if (run.IsFused)
                    _fusedShaderRunExecutions++;
                if (lease.IsCacheHit)
                    _programCacheHits++;
            }
            finally
            {
                for (int index = children.Count - 1; index >= 0; index--)
                    children[index].Dispose();
            }
        }

        private bool HasExecutionContextBinders(CompiledShaderRun run)
        {
            for (int index = 0; index < run.Program.StageCount; index++)
            {
                if (run.GetDescription(_graph, index).HasExecutionContextBinder)
                    return true;
            }
            return false;
        }

        private void BindCompiledShaderBindingsWithCallbacks(
            CompiledShaderRun run,
            MaterializedRenderValue input,
            Rect outputBounds,
            Rect requiredRegion,
