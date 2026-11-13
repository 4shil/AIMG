using Beutl.Graphics;
using Beutl.Graphics.Backend;
using Beutl.Graphics.Effects;
using Beutl.Graphics.Rendering;
using Beutl.Graphics.Rendering.Cache;
using Beutl.Graphics.Rendering.Requests;
using Beutl.Graphics.Shaders;
using Beutl.Media;
using Beutl.UnitTests.Engine.Graphics.Backend;
using Beutl.UnitTests.Engine.Graphics.Rendering.Golden;
using SkiaSharp;
using static Beutl.UnitTests.Engine.Graphics.Rendering.Fusion.FusionBoundaryExecutionTestSupport;

namespace Beutl.UnitTests.Engine.Graphics.Rendering.Fusion;

[TestFixture]
[NonParallelizable]
public sealed class CrossNodeShaderFusionTests
{
    private static readonly Rect s_bounds = new(3, 5, 12, 8);

    [Test]
    public void Enabled_CompilesDistinctShaderOpacityShaderNodesAsOneRun()
    {
        using CompiledRenderRequest compiled = CompilePrimaryChain(FusionMode.Enabled);

        CompiledShaderRun run = compiled.ExecutionPlan.ShaderRuns.Single();
        Assert.Multiple(() =>
        {
            Assert.That(compiled.ExecutionPlan.Islands, Has.Length.EqualTo(1));
            Assert.That(run.StageFragmentIndices.Select(index => compiled.Graph.Fragments[index].Kind), Is.EqualTo(new[]
            {
                RenderFragmentKind.Shader,
                RenderFragmentKind.Opacity,
                RenderFragmentKind.Shader,
            }));
            Assert.That(run.Program.StageCount, Is.EqualTo(3));
            Assert.That(run.IsFused, Is.True);
            Assert.That(run.GetOutput(compiled.Graph).CanBeUsedAsValueInput, Is.True,
                "The typed opacity descriptor must preserve value-input eligibility.");
            Assert.That(run.GetInput(compiled.Graph).Kind, Is.EqualTo(RenderFragmentKind.MaterializedInput));
        });

        string source = run.Program.Source;
        int gamma = source.IndexOf("__beutl_s0_apply", StringComparison.Ordinal);
        int opacity = source.IndexOf("__beutl_s1_apply", StringComparison.Ordinal);
        int invert = source.IndexOf("__beutl_s2_apply", StringComparison.Ordinal);
        Assert.That(gamma, Is.GreaterThanOrEqualTo(0));
        Assert.That(opacity, Is.GreaterThan(gamma));
        Assert.That(invert, Is.GreaterThan(opacity));
    }

    [Test]
    public void Disabled_KeepsIdenticalSemanticStagesButPreventsComposition()
    {
        using CompiledRenderRequest enabled = CompilePrimaryChain(FusionMode.Enabled);
        using CompiledRenderRequest disabled = CompilePrimaryChain(FusionMode.Disabled);

        RenderFragmentReference[] enabledStages = enabled.ExecutionPlan.ShaderRuns
            .SelectMany(run => run.StageFragmentIndices.Select(index => enabled.Graph.Fragments[index]))
            .ToArray();
        RenderFragmentReference[] disabledStages = disabled.ExecutionPlan.ShaderRuns
            .SelectMany(run => run.StageFragmentIndices.Select(index => disabled.Graph.Fragments[index]))
            .ToArray();
        ShaderDescription[] enabledDescriptions = enabled.ExecutionPlan.ShaderRuns
            .SelectMany(run => Enumerable.Range(0, run.StageFragmentIndices.Length)
                .Select(index => run.GetDescription(enabled.Graph, index)))
            .ToArray();
        ShaderDescription[] disabledDescriptions = disabled.ExecutionPlan.ShaderRuns
            .SelectMany(run => Enumerable.Range(0, run.StageFragmentIndices.Length)
                .Select(index => run.GetDescription(disabled.Graph, index)))
            .ToArray();

        Assert.Multiple(() =>
        {
            Assert.That(enabled.Request.Options.PlanIdentity,
                Is.Not.EqualTo(disabled.Request.Options.PlanIdentity));
            Assert.That(enabled.ExecutionPlan.ShaderRuns.Count(), Is.EqualTo(1));
            Assert.That(disabled.ExecutionPlan.ShaderRuns.Count(), Is.EqualTo(3));
            Assert.That(disabled.ExecutionPlan.ShaderRuns.Select(static run => run.StageFragmentIndices.Length),
                Is.EqualTo(new[] { 1, 1, 1 }));
            Assert.That(disabledStages.Select(static stage => stage.Kind),
                Is.EqualTo(enabledStages.Select(static stage => stage.Kind)));
            Assert.That(disabledDescriptions.Select(static stage => stage.Source.Text),
                Is.EqualTo(enabledDescriptions.Select(static stage => stage.Source.Text)));
        });
    }

    [TestCase(-1f, 0f)]
    [TestCase(2f, 1f)]
    public void FiniteOutOfRangeOpacity_NormalizesBeforePlanningAndMatchesUnfusedExecution(
        float authoredOpacity,
        float expectedOpacity)
    {
        var targetFactory = new CpuRenderTargetFactory();
        using var source = new CpuRenderTarget((int)s_bounds.Width, (int)s_bounds.Height);
        source.Value.Canvas.Clear(new SKColor(48, 112, 216, 176));
        using var enabledNode = new PrimaryChainNode(source, s_bounds, authoredOpacity);
        using var disabledNode = new PrimaryChainNode(source, s_bounds, authoredOpacity);
        using var expectedNode = new PrimaryChainNode(source, s_bounds, expectedOpacity);
        using var enabled = CreateCpuRenderer(enabledNode, FusionMode.Enabled, targetFactory);
        using var disabled = CreateCpuRenderer(disabledNode, FusionMode.Disabled, targetFactory);
        using var expected = CreateCpuRenderer(expectedNode, FusionMode.Enabled, targetFactory);

        using RenderNodeRasterization enabledRaster = enabled.Rasterize();
        using RenderNodeRasterization disabledRaster = disabled.Rasterize();
        using RenderNodeRasterization expectedRaster = expected.Rasterize();

        Assert.That(enabledRaster.Bitmap, Is.Not.Null);
        Assert.That(disabledRaster.Bitmap, Is.Not.Null);
        Assert.That(expectedRaster.Bitmap, Is.Not.Null);
        RgbaMaximumError fusionParity = ImageMetrics.MaximumAbsoluteErrorPerChannel(
            disabledRaster.Bitmap!,
            enabledRaster.Bitmap!);
        RgbaMaximumError normalizedParity = ImageMetrics.MaximumAbsoluteErrorPerChannel(
            expectedRaster.Bitmap!,
            enabledRaster.Bitmap!);

        Assert.Multiple(() =>
        {
            Assert.That(enabled.LastExecutionStatistics.ShaderStageExecutions, Is.EqualTo(3));
            Assert.That(enabled.LastExecutionStatistics.FusedShaderRunExecutions, Is.EqualTo(1),
                "The normalized opacity must remain eligible for its adjacent shader run.");
            Assert.That(disabled.LastExecutionStatistics.ShaderStageExecutions, Is.EqualTo(3));
            Assert.That(disabled.LastExecutionStatistics.FusedShaderRunExecutions, Is.Zero);
            Assert.That(normalizedParity.Maximum, Is.Zero,
                "Recording must make an out-of-range opacity identical to its clamped value.");
            Assert.That(fusionParity.Maximum, Is.LessThanOrEqualTo(0.003),
                "FusionMode must not change finite out-of-range opacity semantics.");
        });
    }

    [Test]
    public void CpuDestination_SplitLongShaderChainMapsFinalCallbackStage()
    {
        int stageCount = SkslBackendBudgetResolver.Portable.MaxStages + 1;
        using var node = new LongShaderChainNode(stageCount, bindLastStage: true);
        using var renderer = new RenderNodeRenderer(node, new RenderNodeRenderRequest
        {
            Intent = RenderIntent.Preview,
            CacheOptions = Beutl.Graphics.Rendering.Cache.RenderCacheOptions.Disabled,
            FusionMode = FusionMode.Enabled,
            Purpose = RenderRequestPurpose.Frame,
        }, new CpuRenderTargetFactory());
        using var destination = new CpuRenderTarget(24, 16);
        using var canvas = new ImmediateCanvas(destination, RenderIntent.Preview, logicalSize: new Size(24, 16));

        Assert.That(destination.Value.Context, Is.Null);
        renderer.Render(canvas);

        Assert.Multiple(() =>
        {
            Assert.That(node.BindingCalls, Is.EqualTo(1));
            Assert.That(renderer.LastExecutionStatistics.ShaderRunExecutions, Is.EqualTo(2));
            Assert.That(renderer.LastExecutionStatistics.ShaderStageExecutions, Is.EqualTo(stageCount));
            Assert.That(renderer.LastExecutionStatistics.FusedShaderRunExecutions, Is.EqualTo(1));
        });
    }

    [Test]
    public void ChangingFromCpuToGpuDestination_SelectsTheActualSurfaceCapabilityClass()
    {
        VulkanTestEnvironment.EnsureAvailable();
        VulkanTestEnvironment.InvokeOnRenderThread(() =>
        {
            int stageCount = SkslBackendBudgetResolver.Portable.MaxStages + 1;
            using var node = new LongShaderChainNode(stageCount);
            using var renderer = new RenderNodeRenderer(node, new RenderNodeRenderRequest
            {
                Intent = RenderIntent.Preview,
                CacheOptions = Beutl.Graphics.Rendering.Cache.RenderCacheOptions.Disabled,
                FusionMode = FusionMode.Enabled,
                Purpose = RenderRequestPurpose.Frame,
            });
            using var cpuDestination = new CpuRenderTarget(24, 16);
            using var cpuCanvas = new ImmediateCanvas(cpuDestination, RenderIntent.Preview, logicalSize: new Size(24, 16));
            using RenderTarget gpuDestination = RenderTarget.Create(24, 16)
                ?? throw new InvalidOperationException("Could not create the GPU fusion-test surface.");
            using var gpuCanvas = new ImmediateCanvas(gpuDestination, RenderIntent.Preview, logicalSize: new Size(24, 16));

            Assert.Multiple(() =>
            {
                Assert.That(cpuDestination.Value.Context, Is.Null);
                Assert.That(
                    gpuDestination.Value.Context?.Backend,
                    Is.AnyOf(GRBackend.Vulkan, GRBackend.Metal));
            });

            renderer.Render(cpuCanvas);
            StructuralPlanCacheStatistics cpuStatistics = renderer.StructuralPlanCacheStatistics;
            renderer.Render(gpuCanvas);
            StructuralPlanCacheStatistics firstGpuStatistics = renderer.StructuralPlanCacheStatistics;
            renderer.Render(gpuCanvas);
            StructuralPlanCacheStatistics warmedGpuStatistics = renderer.StructuralPlanCacheStatistics;

            Assert.Multiple(() =>
            {
                Assert.That(cpuStatistics.Compilations, Is.EqualTo(1));
                Assert.That(firstGpuStatistics.Compilations, Is.EqualTo(2));
                Assert.That(firstGpuStatistics.Replacements, Is.EqualTo(1));
                Assert.That(warmedGpuStatistics.Compilations, Is.EqualTo(2));
                Assert.That(warmedGpuStatistics.Hits, Is.EqualTo(1));
                Assert.That(renderer.LastExecutionStatistics.ShaderRunExecutions, Is.EqualTo(2));
                Assert.That(renderer.LastExecutionStatistics.ShaderStageExecutions, Is.EqualTo(stageCount));
            });
        });
    }

    [Test]
    public void ProgramCache_ContextChangeMissesAndThenWarmsTheNewContext()
    {
        VulkanTestEnvironment.EnsureAvailable();
        VulkanTestEnvironment.InvokeOnRenderThread(() =>
        {
            using IGraphicsContext firstContext = GraphicsContextFactory.CreateContext();
            using IGraphicsContext secondContext = GraphicsContextFactory.CreateContext();
            using RenderTarget firstDestination = CreateContextTarget(firstContext, 24, 16);
            using RenderTarget secondDestination = CreateContextTarget(secondContext, 24, 16);
            using var firstCanvas = new ImmediateCanvas(
                firstDestination,
                RenderIntent.Preview,
                logicalSize: new Size(24, 16));
            using var secondCanvas = new ImmediateCanvas(
                secondDestination,
                RenderIntent.Preview,
                logicalSize: new Size(24, 16));
            using var source = new CpuRenderTarget((int)s_bounds.Width, (int)s_bounds.Height);
            source.Value.Canvas.Clear(new SKColor(48, 112, 216, 176));
            using var node = new PrimaryChainNode(source, s_bounds);
            using var renderer = CreateRenderer(node, FusionMode.Enabled);

            renderer.Render(firstCanvas);
            ProgramCacheStatistics firstCold = renderer.ProgramCacheStatistics;
            renderer.Render(firstCanvas);
            ProgramCacheStatistics firstWarm = renderer.ProgramCacheStatistics;
            renderer.Render(secondCanvas);
            ProgramCacheStatistics secondCold = renderer.ProgramCacheStatistics;
            renderer.Render(secondCanvas);
            ProgramCacheStatistics secondWarm = renderer.ProgramCacheStatistics;

            Assert.Multiple(() =>
            {
                Assert.That(firstDestination.Value.Context?.Backend,
                    Is.EqualTo(secondDestination.Value.Context?.Backend));
                Assert.That(firstDestination.Value.Context?.Handle,
                    Is.Not.EqualTo(secondDestination.Value.Context?.Handle));
                Assert.That(firstCold.Creations, Is.EqualTo(1));
                Assert.That(firstCold.Hits, Is.Zero);
                Assert.That(firstCold.RetainedPrograms, Is.EqualTo(1));
                Assert.That(firstWarm.Creations, Is.EqualTo(1));
                Assert.That(firstWarm.Hits, Is.EqualTo(1));
                Assert.That(firstWarm.RetainedPrograms, Is.EqualTo(1));
                Assert.That(secondCold.Creations, Is.EqualTo(2));
                Assert.That(secondCold.Hits, Is.EqualTo(1));
                Assert.That(secondCold.Evictions, Is.EqualTo(1));
                Assert.That(secondCold.RetainedPrograms, Is.EqualTo(1),
                    "switching contexts must eagerly discharge the old context's program");
                Assert.That(secondWarm.Creations, Is.EqualTo(2));
                Assert.That(secondWarm.Hits, Is.EqualTo(2));
                Assert.That(secondWarm.Evictions, Is.EqualTo(1));
                Assert.That(secondWarm.RetainedPrograms, Is.EqualTo(1));
            });
        });
    }

    [Test]
    public void ChangingOneRenderersDestinationKeepsAnotherRenderersProgramsWarm()
    {
        VulkanTestEnvironment.EnsureAvailable();
        VulkanTestEnvironment.InvokeOnRenderThread(() =>
        {
            using RenderTarget gpu = RenderTarget.Create(24, 16)!;
            using var gpuCanvas = new ImmediateCanvas(gpu, RenderIntent.Delivery);
            using var cpu = new CpuRenderTarget(24, 16);
            using var cpuCanvas = new ImmediateCanvas(cpu, RenderIntent.Delivery);
            using var source = new CpuRenderTarget(12, 8);
            source.Value.Canvas.Clear(new SKColor(48, 112, 216, 176));
            using var node = new PrimaryChainNode(source, s_bounds);
            var request = new RenderNodeRenderRequest
            {
                Intent = RenderIntent.Delivery,
                TargetDomain = new Rect(0, 0, 24, 16),
                CacheOptions = RenderCacheOptions.Disabled,
                FusionMode = FusionMode.Enabled
            };
            using var peer = new RenderNodeRenderer(node, request);
            using var empty = new ContainerRenderNode();
            using var changing = new RenderNodeRenderer(empty, request);
            peer.Render(gpuCanvas);
            changing.Render(gpuCanvas);
            changing.Render(cpuCanvas);
            long misses = peer.ProgramCacheStatistics.Misses;

            peer.Render(gpuCanvas);

            Assert.That(peer.ProgramCacheStatistics.Misses, Is.EqualTo(misses));
            Assert.That(peer.LastExecutionStatistics.ProgramCacheHits, Is.GreaterThan(0));
        });
    }

    [Test]
    public void PublishedIntermediateFanOut_IsAnExplicitDeterministicBoundary()
    {
        using CompiledRenderRequest compiled = CompilePrimaryChain(
            FusionMode.Enabled,
            publishFirstShader: true);

        CompiledShaderRun[] runs = compiled.ExecutionPlan.ShaderRuns.ToArray();
        Assert.Multiple(() =>
        {
            Assert.That(runs, Has.Length.EqualTo(2));
            Assert.That(runs[0].StageFragmentIndices.Select(index => compiled.Graph.Fragments[index].Kind),
                Is.EqualTo(new[] { RenderFragmentKind.Shader }));
            Assert.That(runs[1].StageFragmentIndices.Select(index => compiled.Graph.Fragments[index].Kind),
                Is.EqualTo(new[] { RenderFragmentKind.Opacity, RenderFragmentKind.Shader }));
            Assert.That(runs[1].GetInput(compiled.Graph), Is.SameAs(runs[0].GetOutput(compiled.Graph)));
        });
    }

    [Test]
    public void Planner_OmitsCommittedFragmentsThatAreNotReachableFromAPublication()
    {
        var requestId = new RenderRequestId(1);
        RenderFragmentReference source = Fragment(
            RenderFragmentKind.MaterializedInput,
            s_bounds,
            EffectiveScale.At(1),
            payload: null);
        ShaderDescription description = ShaderDescription.CurrentPixel(
            "half4 apply(half4 color) { return color; }");
        RenderFragmentReference unpublished = Fragment(
            RenderFragmentKind.Shader,
            s_bounds,
            EffectiveScale.At(1),
            new ShaderRenderFragmentPayload(description),
            source);
        RecordedRenderGraph graph = BuildGraph(requestId, [source, unpublished], [source]);

        ExecutionIslandPlan plan = new ExecutionIslandPlanner().Plan(
            graph,
            RenderRequestCompiler.ResolveRoots(graph),
            new RenderCacheResolution([]),
            FusionMode.Enabled,
            SkslBackendBudget.Unlimited);

        Assert.Multiple(() =>
        {
            Assert.That(graph.Fragments, Has.Length.EqualTo(2));
            Assert.That(plan.Islands, Is.Empty);
        });
    }

    [Test]
    public void Enabled_ExecutesDistinctNodePrimaryChainOnce_WithParityAndAWarmedProgram()
    {
        VulkanTestEnvironment.EnsureAvailable();
        VulkanTestEnvironment.InvokeOnRenderThread(() =>
        {
            using RenderTarget source = CreateSourceTarget();
            using var node = new PrimaryChainNode(source, s_bounds);
            using var enabled = CreateRenderer(node, FusionMode.Enabled);
            using var disabled = CreateRenderer(node, FusionMode.Disabled);

            using RenderNodeRasterization disabledRaster = disabled.Rasterize();
            using RenderNodeRasterization enabledRaster = enabled.Rasterize();
            using RenderNodeRasterization warmedRaster = enabled.Rasterize();

            Assert.That(disabledRaster.Bitmap, Is.Not.Null);
            Assert.That(enabledRaster.Bitmap, Is.Not.Null);
            Assert.That(warmedRaster.Bitmap, Is.Not.Null);
            RgbaMaximumError parity = ImageMetrics.MaximumAbsoluteErrorPerChannel(
                disabledRaster.Bitmap!,
                enabledRaster.Bitmap!);
            RgbaMaximumError warmedParity = ImageMetrics.MaximumAbsoluteErrorPerChannel(
                enabledRaster.Bitmap!,
                warmedRaster.Bitmap!);
            double ssim = ImageMetrics.Ssim(disabledRaster.Bitmap!, enabledRaster.Bitmap!);
            double energy = FusionBoundaryExecutionTestSupport.SumAbsoluteChannels(enabledRaster.Bitmap!);

            Assert.Multiple(() =>
            {
                Assert.That(energy, Is.GreaterThan(1), "the execution oracle must not be transparent or vacuous");
                Assert.That(ssim, Is.GreaterThanOrEqualTo(0.99));
                Assert.That(parity.Maximum, Is.LessThanOrEqualTo(0.0025));
                Assert.That(warmedParity.Maximum, Is.Zero);
                Assert.That(enabled.LastExecutionStatistics.ShaderRunExecutions, Is.EqualTo(1));
                Assert.That(enabled.LastExecutionStatistics.ShaderStageExecutions, Is.EqualTo(3));
                Assert.That(enabled.LastExecutionStatistics.FusedShaderRunExecutions, Is.EqualTo(1));
                Assert.That(enabled.LastExecutionStatistics.IntermediateTargetAcquisitions, Is.Zero);
                Assert.That(enabled.LastExecutionStatistics.Synchronizations, Is.Zero);
                Assert.That(enabled.LastExecutionStatistics.ProgramCacheHits, Is.EqualTo(1));
                Assert.That(enabled.ProgramCacheStatistics.Creations, Is.EqualTo(1));
                Assert.That(enabled.ProgramCacheStatistics.Hits, Is.EqualTo(1));
                Assert.That(enabled.TargetPoolStatistics.Creates, Is.EqualTo(1));
                Assert.That(enabled.TargetPoolStatistics.Misses, Is.EqualTo(1));
                Assert.That(enabled.TargetPoolStatistics.Reuses, Is.EqualTo(1));
                Assert.That(enabled.TargetPoolStatistics.LeasedTargets, Is.Zero);
                Assert.That(disabled.LastExecutionStatistics.ShaderRunExecutions, Is.EqualTo(3));
                Assert.That(disabled.LastExecutionStatistics.FusedShaderRunExecutions, Is.Zero);
                Assert.That(enabled.DefaultRequest.FusionMode, Is.EqualTo(FusionMode.Enabled));
                Assert.That(disabled.DefaultRequest.FusionMode, Is.EqualTo(FusionMode.Disabled));
                Assert.That(enabled.StructuralPlanCacheStatistics.Compilations, Is.EqualTo(1));
                Assert.That(enabled.StructuralPlanCacheStatistics.Misses, Is.EqualTo(1));
                Assert.That(enabled.StructuralPlanCacheStatistics.Hits, Is.EqualTo(1));
                Assert.That(disabled.StructuralPlanCacheStatistics.Compilations, Is.EqualTo(1));
                Assert.That(disabled.StructuralPlanCacheStatistics.Misses, Is.EqualTo(1));
                Assert.That(disabled.StructuralPlanCacheStatistics.Hits, Is.Zero);
                Assert.That(node.ProcessCounts, Is.EqualTo(new[] { 3, 3, 3 }), "Every stage records for every request.");
            });
        });
    }

    [Test]
    public void UnboundedVectorShaderRoot_DrawsTerminalRunDirectlyAndCacheForcesMaterialization()
    {
        VulkanTestEnvironment.EnsureAvailable();
        VulkanTestEnvironment.InvokeOnRenderThread(() =>
        {
            using var directNode = new VectorTerminalShaderNode(publishTwice: false);
            using var direct = CreateRenderer(
                directNode,
                FusionMode.Enabled);
            using RenderNodeRasterization directRaster = direct.Rasterize();

            using var cachedNode = new VectorTerminalShaderNode(publishTwice: false);
            cachedNode.Cache.RecordStableRequests();
            using var cached = CreateRenderer(
                cachedNode,
                FusionMode.Enabled,
                useRenderCache: true);
            using RenderNodeRasterization missRaster = cached.Rasterize();
            RenderExecutionStatistics missStatistics = cached.LastExecutionStatistics;
            using RenderNodeRasterization hitRaster = cached.Rasterize();
