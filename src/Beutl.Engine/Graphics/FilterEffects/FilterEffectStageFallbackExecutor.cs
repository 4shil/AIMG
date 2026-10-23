using Beutl.Graphics.Backend;
using Beutl.Graphics.Backend.Vulkan;
using Beutl.Graphics.Rendering;
using Beutl.Graphics.Rendering.Requests;
using Beutl.Graphics.Shaders;
using Beutl.Logging;
using Beutl.Media;
using Microsoft.Extensions.Logging;
using SkiaSharp;

namespace Beutl.Graphics.Effects;

internal static class FilterEffectStageFallbackExecutor
{
    private static readonly ILogger s_logger = Log.CreateLogger("FilterEffectStageFallbackExecutor");

    public static void ApplyShader(
        EffectTargets targets,
        ShaderDescription description,
        FilterEffectExecutionSettings settings)
    {
        ArgumentNullException.ThrowIfNull(targets);
        ArgumentNullException.ThrowIfNull(description);
        ArgumentNullException.ThrowIfNull(settings);
        SkRuntimeEffectProgramAcquirer acquireProgram = settings.ProgramAcquirer
            ?? throw new ArgumentException("A shader stage needs a program acquirer.", nameof(settings));
        settings = settings.WithResolvedBudget();
        ReplaceTargets(
            targets,
            target => ExecuteShader(target, description, acquireProgram, settings));
    }

    public static void ApplyGeometry(
        EffectTargets targets,
        GeometryDescription description,
        FilterEffectExecutionSettings settings)
    {
        ArgumentNullException.ThrowIfNull(targets);
        ArgumentNullException.ThrowIfNull(description);
        ArgumentNullException.ThrowIfNull(settings);
        settings = settings.WithResolvedBudget();
        ReplaceTargets(
            targets,
            target => ExecuteGeometry(target, description, settings));
    }

    /// <param name="requiredOutput">
    /// The part of the output the caller keeps, or <see langword="null"/> for all of it. A piece whose output misses it
    /// is dropped, and the others go into targets of what they cover of it, which leaves the rest undefined.
    /// </param>
    public static void ApplyShaderGraph(EffectTargets targets, ShaderGraphDescription description,
        FilterEffectExecutionSettings settings, Rect? requiredOutput = null)
    {
        ShaderGraphProgramAcquirer acquireProgram = settings.ShaderGraphProgramAcquirer
            ?? throw new ArgumentException("A shader graph stage needs a program acquirer.", nameof(settings));
        settings = settings.WithResolvedBudget();
        // A group's origin lies in the bounds of all of its values, also of those it was handed only part of.
        Rect referenceBounds = targets.CalculateCompleteBounds();
        ReplaceTargets(targets, source =>
        {
            using EffectTarget? normalized = NormalizeInput(source, settings);
            if (normalized is null)
                return source.IsMaterialized ? source.Clone() : null;
            PixelRect footprint = PixelRect.FromRect(normalized.Bounds.Translate(normalized.Allocation.DeviceGridOffset), normalized.Placement.Scale.Value);
            using EffectTarget? cropped = normalized.Placement.DeviceBounds != footprint
                ? CropTarget(normalized, normalized.Bounds, settings) : null;
            EffectTarget? input = normalized.Placement.DeviceBounds != footprint ? cropped : normalized;
            if (input?.RenderTarget is not { } inputTarget)
                return source.Clone();
            // A part keeps the frame of all of its value, and its raster holds the part.
            Rect sourceBounds = source.CompleteBounds ?? input.Bounds;
            Rect bounds = description.TransformBounds(sourceBounds, referenceBounds);
            Rect? part = requiredOutput?.Intersect(bounds);
            Rect outputBounds = part ?? bounds;
            if (IsEmpty(outputBounds))
                return null;
            ITexture2D texture = inputTarget.Texture
                ?? throw new NotSupportedException("The shader graph input requires a backend texture.");
            float density = description.ClampWorkingScale(sourceBounds,
                ResolveSupplyDensity(input, settings), input.Allocation.DeviceGridOffset, referenceBounds,
                input.Placement.DeviceBounds.Size, ((VulkanTexture2D)texture).Usage, part);
            EffectTarget? output = AllocateStageOutput(input, outputBounds, density, settings, native: true);
            if (output?.RenderTarget is not { } outputTarget)
            {
                output?.Dispose();
                return source.Clone();
            }
            try
            {
                inputTarget.PrepareForSampling(RenderTargetSamplingIntent.BackendInterop);
                (ITexture2D Texture, ShaderImageFrame Frame)? sceneDepth = null;
                if (description.UsesSceneDepth && GraphicsContextFactory.SharedContext is { } gfx)
                {
                    ITexture2D zeroDepth = DepthTransformPasses.GetFallbackZeroDepth(gfx);
                    sceneDepth = (zeroDepth, new ShaderImageFrame(
                        sourceBounds, input.Placement.RasterBounds, new PixelSize(1, 1), 1f));
                }
                ShaderGraphExecutor.Execute(description, texture,
                    new(sourceBounds, input.Placement.RasterBounds, input.Placement.DeviceBounds.Size, input.Placement.Scale.Value, referenceBounds),
                    outputTarget.Texture ?? throw new NotSupportedException("The shader graph output requires a backend texture."),
                    output.Placement.Scale.Value, input.Allocation.DeviceGridOffset, acquireProgram, part, settings.ShaderGraphImages,
                    sceneDepth: sceneDepth);
                description.ExecutionObserver?.Invoke(null);
                EffectTarget result = output;
                output = null;
                if (source.CompleteBounds is not null)
                    result.CompleteBounds = bounds;
                return result;
            }
            catch (Exception ex) when (description.ExecutionObserver is { } observer)
            {
                observer(ex);
                return null;
            }
            finally
            {
                output?.Dispose();
            }
        });
    }

    private static EffectTarget? ExecuteShader(
        EffectTarget source,
        ShaderDescription description,
        SkRuntimeEffectProgramAcquirer acquireProgram,
        FilterEffectExecutionSettings settings)
    {
        using EffectTarget? input = NormalizeInput(source, settings);
        if (input?.RenderTarget is not { } inputTarget)
            return null;

        Rect outputBounds = description.Bounds.TransformBounds(input.Bounds);
        if (IsEmpty(outputBounds))
            return null;

        // A current-pixel stage rewrites the colour of the sample it was handed, so its supply is the
        // input's own density; a whole-source stage resolves one from the supply the way any stage does.
        float density = description.Kind == ShaderDescriptionKind.CurrentPixel
            ? input.Placement.Scale.Value
            : ResolveSupplyDensity(input, settings);
        EffectTarget? output = AllocateStageOutput(input, outputBounds, density, settings);
        if (output?.RenderTarget is not { } outputTarget)
        {
            output?.Dispose();
            return null;
        }

        try
        {
            using SurfaceSnapshot.Lease inputSnapshot = SurfaceSnapshot.Take(inputTarget.Value);
            SKImage inputImage = inputSnapshot.Image;
            RunShaderStage(
                description,
                input,
                inputImage,
                inputTarget,
                output,
                outputTarget,
                outputBounds,
                acquireProgram,
                settings);

            EffectTarget result = output;
            output = null;
            return result;
        }
        finally
        {
            output?.Dispose();
        }
    }

    /// <summary>Allocates the buffer a stage writes, at the density its supply and the axis limit allow.</summary>
    private static EffectTarget? AllocateStageOutput(
        EffectTarget input,
        Rect outputBounds,
        float density,
        FilterEffectExecutionSettings settings,
        bool native = false)
    {
        density = settings.ResolveBudget().ClampWorkingScaleToExactFootprint(
            outputBounds.Translate(input.Allocation.DeviceGridOffset),
            density);
        return AllocateTarget(
            outputBounds,
            density,
            settings,
            input.TextPart,
            deviceGridOffset: input.Allocation.DeviceGridOffset,
            native: native);
    }

    /// <summary>Resolves the density a stage's output is rasterized at from the supply of its input.</summary>
    private static float ResolveSupplyDensity(EffectTarget input, FilterEffectExecutionSettings settings)
        => RenderScaleUtilities.ResolveWorkingScale(
            [input.Placement.Scale],
            settings.OutputScale,
            settings.MaxWorkingScale);

    /// <summary>Compiles the stage's program, binds its inputs, and fills the output buffer with it.</summary>
    private static void RunShaderStage(
        ShaderDescription description,
        EffectTarget input,
        SKImage inputImage,
        RenderTarget inputTarget,
        EffectTarget output,
        RenderTarget outputTarget,
        Rect outputBounds,
        SkRuntimeEffectProgramAcquirer acquireProgram,
        FilterEffectExecutionSettings settings)
    {
        StandaloneShaderProgram program = StandaloneShaderProgram.For(description);
        using ProgramCacheLease<CachedSkRuntimeEffect> lease = acquireProgram(output, program.Source);
        using var uniforms = new SKRuntimeEffectUniforms(lease.Program.Effect);
        using var runtimeChildren = new SKRuntimeEffectChildren(lease.Program.Effect);
        var children = new List<SKShader>();
        try
        {
            BindShaderStage(
                description,
                program,
                input,
                inputImage,
                inputTarget,
                output,
                outputBounds,
                uniforms,
                runtimeChildren,
                children,
                settings);
            PaintShaderStage(
                lease.Program.Effect,
                uniforms,
                runtimeChildren,
                output,
                outputTarget,
                settings.MaxWorkingScale,
                settings.Intent);
        }
        finally
        {
            // Children are released in the reverse of the order they were created, which is what a
            // 'using' stack over them would have done had the count been known at compile time.
            for (int index = children.Count - 1; index >= 0; index--)
                children[index].Dispose();
        }
    }

    /// <summary>Runs the description's binders and hands their results to the runtime effect.</summary>
    private static void BindShaderStage(
        ShaderDescription description,
        StandaloneShaderProgram program,
        EffectTarget input,
        SKImage inputImage,
        RenderTarget inputTarget,
        EffectTarget output,
        Rect outputBounds,
        SKRuntimeEffectUniforms uniforms,
        SKRuntimeEffectChildren runtimeChildren,
        List<SKShader> children,
        FilterEffectExecutionSettings settings)
    {
        if (!description.HasExecutionContextBinder)
        {
            BindShaderStageCore(
                description,
                program,
                input,
                inputImage,
                inputTarget,
                output,
                uniforms,
                runtimeChildren,
                children,
                context: null);
            return;
        }

        BindShaderStageWithCallbacks(
            description,
            program,
            input,
            inputImage,
            inputTarget,
            output,
            outputBounds,
            uniforms,
            runtimeChildren,
            children,
            settings);
    }

    /// <remarks>
    /// One execution session covers the whole phase: every binder is handed the same context, and the token
    /// is completed once so none of them can retain what it was given past the phase.
    /// </remarks>
    private static void BindShaderStageWithCallbacks(
        ShaderDescription description,
        StandaloneShaderProgram program,
        EffectTarget input,
        SKImage inputImage,
        RenderTarget inputTarget,
        EffectTarget output,
        Rect outputBounds,
        SKRuntimeEffectUniforms uniforms,
        SKRuntimeEffectChildren runtimeChildren,
        List<SKShader> children,
        FilterEffectExecutionSettings settings)
    {
        var bindingToken = new RenderExecutionSessionToken();
        bindingToken.RunAndComplete(
            () =>
            {
                var context = new ShaderExecutionContext(
                    bindingToken,
                    input.Bounds,
                    outputBounds,
                    outputBounds,
                    output.Placement.DeviceBounds,
                    output.Placement.RasterBounds.Position,
                    input.Placement.Scale,
                    settings.OutputScale,
                    output.Placement.Scale.Value,
                    settings.MaxWorkingScale,
                    settings.Intent,
                    settings.Purpose,
                    description.Kind == ShaderDescriptionKind.WholeSource
                        ? RasterShaderMapping.SemanticRasterOrigin(
                            input.Bounds,
                            input.Placement.Scale.Value,
                            input.Placement.DeviceBounds,
                            input.Placement.RasterBounds)
                        : null,
                    wholeSource: description.Kind == ShaderDescriptionKind.WholeSource);
                BindShaderStageCore(
                    description,
                    program,
                    input,
                    inputImage,
                    inputTarget,
                    output,
                    uniforms,
                    runtimeChildren,
                    children,
                    context);
            });
    }

    private static void BindShaderStageCore(
        ShaderDescription description,
        StandaloneShaderProgram program,
        EffectTarget input,
        SKImage inputImage,
        RenderTarget inputTarget,
        EffectTarget output,
        SKRuntimeEffectUniforms uniforms,
        SKRuntimeEffectChildren runtimeChildren,
        List<SKShader> children,
        ShaderExecutionContext? context)
    {
        SKShader inputShader = RasterShaderMapping.CreateSemanticImageShader(
            inputImage,
            inputTarget.RawValue.Context,
            input.Bounds,
            input.Placement.Scale.Value,
            input.Placement.DeviceBounds,
            input.Placement.RasterBounds,
            output.Placement.Scale.Value,
            output.Placement.RasterBounds,
            program.TileMode);
        children.Add(inputShader);
        runtimeChildren[program.ChildName] = inputShader;
        ShaderArgumentBinder.BindStandalone(description, context, uniforms, runtimeChildren, children);
    }

    /// <summary>Fills the output buffer with the bound program.</summary>
    private static void PaintShaderStage(
        SKRuntimeEffect effect,
        SKRuntimeEffectUniforms uniforms,
        SKRuntimeEffectChildren runtimeChildren,
        EffectTarget output,
        RenderTarget outputTarget,
        float maxWorkingScale,
        RenderIntent intent)
    {
        using SKShader shader = effect.MakeShader(uniforms, runtimeChildren);
        using var paint = new SKPaint { Shader = shader };
        using var canvas = ImmediateCanvas.CreateExecutorManaged(
