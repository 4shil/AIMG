using System.Linq;
using System.Reflection;
using Beutl.Animation;
using Beutl.Composition;
using Beutl.Engine;
using Beutl.Graphics;
using Beutl.Graphics.Effects;
using Beutl.Graphics.Rendering;
using Beutl.Graphics.Rendering.Cache;
using Beutl.Graphics.Rendering.Requests;
using Beutl.Media;
using Beutl.Media.Proxy;
using Beutl.Media.Source;
using Beutl.NodeGraph;
using Beutl.NodeGraph.Composition;
using Beutl.NodeGraph.Nodes;
using Beutl.NodeGraph.Nodes.Utilities;
using Beutl.Serialization;
using Beutl.UnitTests.Engine.Graphics.Backend;
using Beutl.UnitTests.Engine.Graphics.Rendering;
using Beutl.UnitTests.TestInfrastructure;
using SkiaSharp;

namespace Beutl.UnitTests.NodeGraph;

// NodeGraphFilterEffectRenderNode.Process forwards OutputScale / MaxWorkingScale through request-local
// graph recording. These tests assert those scales reach the effect inside the graph.
[TestFixture]
public class NodeGraphFilterEffectRenderNodeTests
{
    private static readonly Rect s_effectSourceBounds = new(24, 24, 64, 40);

    [Test]
    public void BloomNode_MatchesDirectEffect()
    {
        AssertEffectNodeMatchesDirect<Bloom>(effect =>
        {
            effect.Radius.Value = 8;
            effect.Threshold.Value = 0.3f;
            effect.Intensity.Value = 1.4f;
        });
    }

    [Test]
    public void LightRaysNode_MatchesDirectEffect()
    {
        AssertEffectNodeMatchesDirect<LightRays>(effect =>
        {
            effect.Center.Value = new RelativePoint(0.2f, 0.5f, RelativeUnit.Relative);
            effect.Length.Value = 75;
            effect.Threshold.Value = 0.25f;
        });
    }

    [Test]
    public void WaveRefractionNode_MatchesDirectEffect()
    {
        AssertEffectNodeMatchesDirect<WaveRefraction>(effect =>
        {
            effect.Amount.Value = 4;
            effect.Wavelength.Value = 17;
            effect.Phase.Value = 30;
        });
    }

    [Test]
    public void PuppetNode_MatchesDirectEffect()
    {
        AssertEffectNodeMatchesDirect<Puppet>(effect =>
        {
            effect.Pins.Add(new PuppetPin
            {
                RestPosition = { Value = new Point(0.25f, 0.5f) },
                Position = { Value = new Point(0.25f, 0.5f) },
            });
            effect.Pins.Add(new PuppetPin
            {
                RestPosition = { Value = new Point(0.75f, 0.4f) },
                Position = { Value = new Point(0.8f, 0.65f) },
            });
        });
    }

    [Test]
    public void DelayAnimationNode_AfterSplitMatchesDirectEffectsAndEvaluatesEachTileAtItsOwnTime()
    {
        VulkanTestEnvironment.EnsureAvailable();
        VulkanTestEnvironment.InvokeOnRenderThread(() =>
        {
            var context = new CompositionContext(MediaTime.FromSeconds(1));
            var split = new FilterEffectNode<SplitEffect>();
            split.Object.Value.VerticalDivisions.Value = 1;
            var delay = new FilterEffectNode<DelayAnimationEffect>();
            ConfigureDelay(delay.Object.Value);
            NodeGraphFilterEffect graph = BuildEffectGraph(split, delay);

            var directDelay = new DelayAnimationEffect();
            ConfigureDelay(directDelay);
            var direct = new FilterEffectGroup
            {
                Children = { new SplitEffect { VerticalDivisions = { Value = 1 } }, directDelay },
            };

            using var expected = RasterizeEffect(direct, context);
            using var actual = RasterizeEffect(graph, context);
            using var restored = RasterizeEffect(RestoreEffectGraph(graph), context);
            AssertRasterizationMatches(expected, actual, "As authored");
            AssertRasterizationMatches(expected, restored, "After saving");

            SKBitmap bitmap = actual.Bitmap!.SKBitmap;
            int left = (int)(s_effectSourceBounds.X - actual.Bounds.X);
            int middleY = (int)(s_effectSourceBounds.Center.Y - actual.Bounds.Y);
            Assert.Multiple(() =>
            {
                Assert.That(bitmap.GetPixel(left + 16, middleY).Alpha, Is.EqualTo(255));
                Assert.That(bitmap.GetPixel(left + 48, middleY).Alpha, Is.EqualTo(51).Within(1));
            });
        });

        static void ConfigureDelay(DelayAnimationEffect effect)
        {
            var opacity = new OpacityEffect();
            opacity.Opacity.SetKeyFrameAnimation(new KeyFrameAnimation<float>
            {
                KeyFrames =
                {
                    new KeyFrame<float> { Value = { Value = 20 } },
                    new KeyFrame<float> { KeyTime = { Value = MediaTime.FromSeconds(1) }, Value = { Value = 100 } },
                },
            });
            effect.Delay.Value = 1000;
            effect.Effect.Value = opacity;
        }
    }

    private static void AssertEffectNodeMatchesDirect<T>(Action<T> configure) where T : FilterEffect, new()
    {
        VulkanTestEnvironment.EnsureAvailable();
        VulkanTestEnvironment.InvokeOnRenderThread(() =>
        {
            var direct = new T();
            configure(direct);
            var node = new FilterEffectNode<T>();
            configure(node.Object.Value);
            NodeGraphFilterEffect graph = BuildEffectGraph(node);

            using var input = RasterizeEffect(new FilterEffectGroup(), CompositionContext.Default);
            using var expected = RasterizeEffect(direct, CompositionContext.Default);
            using var actual = RasterizeEffect(graph, CompositionContext.Default);
            using var restored = RasterizeEffect(RestoreEffectGraph(graph), CompositionContext.Default);
            Assert.That(expected.Bitmap, Is.Not.Null);
            Assert.That(expected.Bounds != input.Bounds
                        || !expected.Bitmap!.GetPixelSpan<ushort>().SequenceEqual(input.Bitmap!.GetPixelSpan<ushort>()),
                Is.True, "The configured effect must visibly change the source.");
            AssertRasterizationMatches(expected, actual, "As authored");
            AssertRasterizationMatches(expected, restored, "After saving");
        });
    }

    private static NodeGraphFilterEffect BuildEffectGraph(params ConfigureNode[] nodes)
    {
        var effect = new NodeGraphFilterEffect();
        GraphModel graph = effect.Model.Value!;
        IOutputPort previous = graph.Add(new FilterEffectInputNode()).Output;
        foreach (ConfigureNode node in nodes)
        {
            graph.Nodes.Add(node);
            graph.Connect(node.NamedInput("Input"), previous);
            previous = node.Items.OfType<IOutputPort>().Single();
        }

        graph.Connect(graph.Add(new OutputNode()).InputPort, previous);
        return effect;
    }

    private static NodeGraphFilterEffect RestoreEffectGraph(NodeGraphFilterEffect effect)
    {
        var restored = new NodeGraphFilterEffect();
        CoreSerializer.PopulateFromJsonObject(restored, CoreSerializer.SerializeToJsonObject(effect));
        return restored;
    }

    private static RenderNodeRasterization RasterizeEffect(FilterEffect effect, CompositionContext context)
    {
        var gradient = new LinearGradientBrush
        {
            StartPoint = { Value = RelativePoint.TopLeft },
            EndPoint = { Value = RelativePoint.BottomRight },
            GradientStops = { new GradientStop(Colors.White, 0), new GradientStop(Colors.DarkBlue, 1) },
        };
        using var fill = gradient.ToResource(CompositionContext.Default);
        using var resource = effect.ToResource(context);
        using var root = ScaleRecordingTestHelper.Pipeline(
            new RectangleRenderNode(s_effectSourceBounds, fill, null), resource.CreateRenderNode());
        using var renderer = CreatePreviewRenderer(root, new Rect(0, 0, 160, 120));
        return renderer.Rasterize();
    }

    private static void AssertRasterizationMatches(
        RenderNodeRasterization expected, RenderNodeRasterization actual, string message)
    {
        Assert.That(actual.Bounds, Is.EqualTo(expected.Bounds), message);
        Assert.That(actual.Bitmap, Is.Not.Null, message);
        Assert.That(actual.Bitmap!.GetPixelSpan<ushort>().ToArray(),
            Is.EqualTo(expected.Bitmap!.GetPixelSpan<ushort>().ToArray()), message);
    }

    // Graph: FilterEffectInputNode -> FilterEffectNode<ScaleProbeEffect> -> OutputNode.
    private static NodeGraphFilterEffect.Resource BuildGraphResource()
    {
        var effect = new NodeGraphFilterEffect();
        GraphModel model = effect.Model.Value!;

        var inputNode = new FilterEffectInputNode();
        var probeNode = new FilterEffectNode<ScaleProbeEffect>();
        var outputNode = new OutputNode();
        model.Nodes.Add(inputNode);
        model.Nodes.Add(probeNode);
        model.Nodes.Add(outputNode);

        // The render-chain ports are not exposed publicly: Items[0] = Output, Items[1] = list Input
        // (per-property value inputs follow at Items[2+]). Reach them by index.
        var probeChainInput = (IInputPort)probeNode.Items[1];
        var probeChainOutput = (IOutputPort)probeNode.Items[0];
        model.Connect(probeChainInput, inputNode.Output);
        model.Connect(outputNode.InputPort, probeChainOutput);

        return effect.ToResource(CompositionContext.Default);
    }

    // An At(1) source lets OutputScale drive the working scale: w = max(s_out, 1).
    [TestCase(1.0f, 1.0f)]
    [TestCase(2.0f, 2.0f)]
    [TestCase(4.0f, 4.0f)]
    public void Process_ForwardsOutputScale_IntoGraphOutputSubtree(float outputScale, float expectedW)
    {
        using NodeGraphFilterEffect.Resource resource = BuildGraphResource();
        RenderNodeMeasurement measurement = ScaleRecordingTestHelper.MeasureThrough(
            resource.CreateRenderNode(),
            EffectiveScale.At(1),
            outputScale);

        Assert.That(measurement.HasFragments, Is.True, "the graph dropped the input fragment");
        Assert.That(measurement.EffectiveScale.Value, Is.EqualTo(expectedW).Within(1e-4),
            "the forwarded OutputScale did not drive the working scale inside the graph");
    }

    // An At(4) source pushes supply above s_out, so only the forwarded MaxWorkingScale can cap it.
    [TestCase(float.PositiveInfinity, 4.0f)]
    [TestCase(2.0f, 2.0f)]
    public void Process_ForwardsMaxWorkingScale_IntoGraphOutputSubtree(float maxWorkingScale, float expectedW)
    {
        using NodeGraphFilterEffect.Resource resource = BuildGraphResource();
        RenderNodeMeasurement measurement = ScaleRecordingTestHelper.MeasureThrough(
            resource.CreateRenderNode(),
            EffectiveScale.At(4),
            outputScale: 1,
            maxWorkingScale);

        Assert.That(measurement.HasFragments, Is.True, "the graph dropped the input fragment");
        Assert.That(measurement.EffectiveScale.Value, Is.EqualTo(expectedW).Within(1e-4),
            "the forwarded MaxWorkingScale did not cap the working scale inside the graph");
    }

    [Test]
    public void SingleConsumer_DoesNotRasterizeTheGraphInputIntoALayer()
    {
        var effect = new NodeGraphFilterEffect();
        GraphModel model = effect.Model.Value!;
        var input = new FilterEffectInputNode();
        var output = new OutputNode();
        model.Nodes.Add(input);
        model.Nodes.Add(output);
        model.Connect(output.InputPort, input.Output);
        using var resource = (NodeGraphFilterEffect.Resource)effect.ToResource(CompositionContext.Default);
        var source = new CountingOpaqueSourceRenderNode(new Rect(0, 0, 8, 8));
        using var pipeline = ScaleRecordingTestHelper.Pipeline(source, resource.CreateRenderNode());
        var domain = new Rect(0, 0, 8, 8);
        using var request = new RenderRequest(new RenderRequestOptions(
            RenderIntent.Preview, RenderRequestPurpose.Frame, domain, domain,
            cachePolicy: RenderCacheOptions.Disabled));
        RecordedRenderGraph graph = new RenderRequestRecorder(request).Record(pipeline);
        Assert.That(graph.Fragments.Any(fragment => fragment.Payload is LayerRenderFragmentPayload), Is.False,
            "A single-consumer graph must preserve the original recording without an intermediate raster layer.");
    }

    [Test]
    public void NonValueInput_CanFeedTwoSeparateBranches()
    {
        var effect = new NodeGraphFilterEffect();
        GraphModel model = effect.Model.Value!;
        var input = new FilterEffectInputNode();
        model.Nodes.Add(input);
        foreach (int ignored in new[] { 0, 1 })
        {
            var branch = new CountingPassThroughGraphNode();
            var output = new OutputNode();
            model.Nodes.Add(branch);
            model.Nodes.Add(output);
            model.Connect(branch.Input, input.Output);
            model.Connect(output.InputPort, branch.Output);
        }
        using var resource = (NodeGraphFilterEffect.Resource)effect.ToResource(CompositionContext.Default);
        var source = new CountingOpaqueSourceRenderNode(new Rect(0, 0, 8, 8));
        using var pipeline = ScaleRecordingTestHelper.Pipeline(source, resource.CreateRenderNode());
        using var renderer = new RenderNodeRenderer(pipeline, new RenderNodeRenderRequest { Intent = RenderIntent.Preview });
        Assert.DoesNotThrow(() => renderer.Measure());
    }

    [Test]
    public void ToResource_CapturesProxyPreferencesFromCompositionContext()
    {
        var effect = new NodeGraphFilterEffect();
        var context = new CompositionContext(MediaTime.Zero)
        {
            PreferProxy = true,
            PreferredProxyPreset = ProxyPreset.Eighth,
            DisableResourceShare = true,
        };

        using var resource = (NodeGraphFilterEffect.Resource)effect.ToResource(context);

        // The render node replays the graph with a fresh context; without these captured flags a
        // VideoSourceNode inside the graph evaluates with PreferProxy=false and loses export-time
        // reader isolation (DisableResourceShare=false).
        Assert.Multiple(() =>
        {
            Assert.That(resource.PreferProxy, Is.True);
            Assert.That(resource.PreferredProxyPreset, Is.EqualTo(ProxyPreset.Eighth));
            Assert.That(resource.DisableResourceShare, Is.True);
        });
    }

    // The render node leaves ChildNodes empty, so it must remain dirty after every graph rebuild and never warm
    // its own persistent cache.
    [Test]
    public void RepeatedBuilds_NeverAdmitTheGraphRenderNodeToTheCache()
    {
        var effect = new NodeGraphFilterEffect();
        using var resource = (NodeGraphFilterEffect.Resource)effect.ToResource(CompositionContext.Default);
        using FilterEffectRenderNode node = resource.CreateRenderNode();

        for (int i = 0; i < RenderNodeCache.StableRequestCount + 1; i++)
        {
            bool versionBumped = false;
            resource.Reconcile(effect, CompositionContext.Default, ref versionBumped);
            node.Update(resource);
            RenderNodeCacheLifecycle.Create(node).CompleteSuccessfully(advanceWarmup: true);

            Assert.That(node.Cache.CanCapture, Is.False,
                "a build left the graph render node cacheable although its subtree is invisible to the cache pass");
        }
    }

    [Test]
    public void ToResource_DefaultContext_LeavesProxyPreferencesOff()
    {
        var effect = new NodeGraphFilterEffect();

        using var resource = (NodeGraphFilterEffect.Resource)effect.ToResource(CompositionContext.Default);

        Assert.That(resource.PreferProxy, Is.False);
    }

    [Test]
    public void Process_WhenGraphResourceIsDisabled_PassesThroughWithoutEvaluatingGraph()
    {
        var bounds = new Rect(2, 3, 18, 12);
        var graph = BuildUtilityGraph(connectPreview: true);
        using NodeGraphFilterEffect.Resource resource = graph.Resource;
        resource.IsEnabled = false;
        NodeMonitor<Ref<Bitmap>?> monitor = GetPreviewMonitor(graph.Preview);
        monitor.IsEnabled.Value = true;
        using Ref<Bitmap> previous = Ref<Bitmap>.Create(new Bitmap(1, 1));
        monitor.Value = previous;
        var source = new CountingOpaqueSourceRenderNode(bounds);
        using var pipeline = ScaleRecordingTestHelper.Pipeline(source, resource.CreateRenderNode());
        using var renderer = CreatePreviewRenderer(pipeline);

        using RenderNodeRasterization rasterization = renderer.Rasterize();

        Assert.Multiple(() =>
        {
            Assert.That(rasterization.Bounds, Is.EqualTo(bounds));
            Assert.That(source.ExecutionCount, Is.EqualTo(1));
            Assert.That(graph.Shared.EvaluationCount, Is.Zero,
                "A disabled NodeGraphFilterEffect resource must not evaluate its snapshot.");
            Assert.That(graph.Shared.ProcessCount, Is.Zero);
            Assert.That(monitor.Value, Is.SameAs(previous));
            Assert.That(previous.Value.IsDisposed, Is.False);
        });
    }

    [Test]
    public void MeasureAndPreview_UseBoundInputAndShareOneRecording()
    {
        var bounds = new Rect(7, 11, 48, 32);
        var graph = BuildUtilityGraph(connectPreview: true);
        using NodeGraphFilterEffect.Resource resource = graph.Resource;
        NodeMonitor<Ref<Bitmap>?> monitor = GetPreviewMonitor(graph.Preview);
        monitor.IsEnabled.Value = true;
        Ref<Bitmap> previous = Ref<Bitmap>.Create(new Bitmap(1, 1));
        monitor.Value = previous;

        var source = new CountingOpaqueSourceRenderNode(bounds);
        using var pipeline = ScaleRecordingTestHelper.Pipeline(source, resource.CreateRenderNode());
        using var renderer = CreatePreviewRenderer(pipeline);

        RenderNodeMeasurement measurement = renderer.Measure();

        Assert.Multiple(() =>
        {
            Assert.That(measurement.QueryBounds, Is.EqualTo(bounds));
            Assert.That(graph.MeasureCapture.Value, Is.EqualTo(bounds),
                "Measure must read the request-bound FilterEffect input metadata.");
            Assert.That(graph.Shared.ProcessCount, Is.EqualTo(1),
                "Measure, Preview, and Output must share one identity-cached subtree recording.");
            Assert.That(source.ExecutionCount, Is.Zero,
                "Preview readback must not execute while the request is only being recorded/measured.");
            Assert.That(monitor.Value, Is.SameAs(previous));
            Assert.That(previous.Value, Is.Not.Null);
        });

        using RenderNodeRasterization rasterization = renderer.Rasterize();

        Ref<Bitmap>? replacement = monitor.Value;
        Assert.Multiple(() =>
        {
            Assert.That(graph.Shared.ProcessCount, Is.EqualTo(2),
                "The shared subtree should be recorded once in each request.");
            Assert.That(source.ExecutionCount, Is.EqualTo(1),
                "Fan-out to Output and Preview must not duplicate the deferred source side effect.");
            Assert.That(replacement, Is.Not.Null.And.Not.SameAs(previous));
            Assert.That(replacement!.Value.Width, Is.EqualTo(48));
            Assert.That(replacement.Value.Height, Is.EqualTo(32));
            Assert.That(previous.Value, Is.Null,
                "Replacing the monitor value must release the previous Ref ownership.");
        });

        replacement?.Dispose();
    }

    [Test]
    public void Preview_WithNullInput_DefersClearUntilExecution()
    {
        var graph = BuildUtilityGraph(connectPreview: false);
        using NodeGraphFilterEffect.Resource resource = graph.Resource;
        NodeMonitor<Ref<Bitmap>?> monitor = GetPreviewMonitor(graph.Preview);
        monitor.IsEnabled.Value = true;
        Ref<Bitmap> previous = Ref<Bitmap>.Create(new Bitmap(1, 1));
        monitor.Value = previous;

        var source = new CountingOpaqueSourceRenderNode(new Rect(0, 0, 16, 12));
        using var pipeline = ScaleRecordingTestHelper.Pipeline(source, resource.CreateRenderNode());
        using var renderer = CreatePreviewRenderer(pipeline);

        renderer.Measure();
        Assert.That(monitor.Value, Is.SameAs(previous),
            "An empty preview must not mutate its monitor during recording.");

        using RenderNodeRasterization rasterization = renderer.Rasterize();
        Assert.Multiple(() =>
        {
            Assert.That(monitor.Value, Is.Null);
            Assert.That(previous.Value, Is.Null,
                "The deferred empty-preview command must release the previous monitor value.");
        });
    }

    [Test]
    public void Preview_ZeroOrOneInputThatProducesNoValue_ClearsDuringExecution()
    {
        var effect = new NodeGraphFilterEffect();
        GraphModel model = effect.Model.Value!;
        var inputNode = new FilterEffectInputNode();
        using var emptyRenderNode = new EmptyZeroOrOneRenderNode(new Rect(0, 0, 16, 12));
        var emptyNode = new FixedRenderNodeGraphNode(emptyRenderNode);
        var previewNode = new PreviewNode();
        var outputNode = new OutputNode();
        model.Nodes.Add(inputNode);
        model.Nodes.Add(emptyNode);
        model.Nodes.Add(previewNode);
        model.Nodes.Add(outputNode);
        model.Connect(previewNode.Input, emptyNode.Output);
        model.Connect(outputNode.InputPort, emptyNode.Output);
        using var resource = (NodeGraphFilterEffect.Resource)effect.ToResource(CompositionContext.Default);
        NodeMonitor<Ref<Bitmap>?> monitor = GetPreviewMonitor(previewNode);
        monitor.IsEnabled.Value = true;
        Ref<Bitmap> previous = Ref<Bitmap>.Create(new Bitmap(1, 1));
        monitor.Value = previous;
        var source = new CountingOpaqueSourceRenderNode(new Rect(0, 0, 16, 12));
        using var pipeline = ScaleRecordingTestHelper.Pipeline(source, resource.CreateRenderNode());
        using var renderer = CreatePreviewRenderer(pipeline);

        using RenderNodeRasterization rasterization = renderer.Rasterize();

        Assert.Multiple(() =>
        {
            Assert.That(emptyRenderNode.ExecutionCount, Is.EqualTo(1));
            Assert.That(source.ExecutionCount, Is.Zero,
                "The optional graph source does not consume the FilterEffect input.");
            Assert.That(monitor.Value, Is.Null,
                "A readback command whose optional input produced no runtime value must clear the preview.");
            Assert.That(previous.Value, Is.Null);
        });
    }

    [Test]
    public void Preview_WhenDisabled_LeavesExistingValueUntouched()
    {
        var graph = BuildUtilityGraph(connectPreview: true);
        using NodeGraphFilterEffect.Resource resource = graph.Resource;
        NodeMonitor<Ref<Bitmap>?> monitor = GetPreviewMonitor(graph.Preview);
        monitor.IsEnabled.Value = false;
        Ref<Bitmap> previous = Ref<Bitmap>.Create(new Bitmap(1, 1));
        monitor.Value = previous;

        var source = new CountingOpaqueSourceRenderNode(new Rect(0, 0, 16, 12));
        using var pipeline = ScaleRecordingTestHelper.Pipeline(source, resource.CreateRenderNode());
        using var renderer = CreatePreviewRenderer(pipeline);
        using RenderNodeRasterization rasterization = renderer.Rasterize();

        Assert.Multiple(() =>
        {
            Assert.That(monitor.Value, Is.SameAs(previous));
            Assert.That(previous.Value, Is.Not.Null);
        });

        previous.Dispose();
    }

    [Test]
    public void Preview_WhenContentChangedThrows_RestoresPreviousOwnership()
    {
        var graph = BuildUtilityGraph(connectPreview: true);
        using NodeGraphFilterEffect.Resource resource = graph.Resource;
        NodeMonitor<Ref<Bitmap>?> monitor = GetPreviewMonitor(graph.Preview);
        monitor.IsEnabled.Value = true;
        using Ref<Bitmap> previous = Ref<Bitmap>.Create(new Bitmap(1, 1));
        Bitmap previousBitmap = previous.Value;
        monitor.Value = previous;
        Ref<Bitmap>? attempted = null;
        Bitmap? attemptedBitmap = null;
        int notifications = 0;
        EventHandler handler = (_, _) =>
        {
            notifications++;
            if (notifications == 1)
            {
                attempted = monitor.Value;
                attemptedBitmap = attempted?.Value;
                throw new InvalidOperationException("preview monitor notification failed");
            }
        };
        monitor.ContentChanged += handler;
        var source = new CountingOpaqueSourceRenderNode(new Rect(0, 0, 16, 12));
        using var pipeline = ScaleRecordingTestHelper.Pipeline(source, resource.CreateRenderNode());
        using var renderer = CreatePreviewRenderer(pipeline);

        InvalidOperationException? failure;
        try
        {
            failure = Assert.Throws<InvalidOperationException>(() =>
            {
                using RenderNodeRasterization rasterization = renderer.Rasterize();
            });
        }
        finally
        {
            monitor.ContentChanged -= handler;
        }

        Assert.Multiple(() =>
        {
            Assert.That(failure!.Message, Does.Contain("preview monitor notification failed"));
            Assert.That(notifications, Is.EqualTo(2),
                "The failed assignment must issue one restoration notification.");
            Assert.That(monitor.Value, Is.SameAs(previous));
            Assert.That(previous.Value, Is.SameAs(previousBitmap));
            Assert.That(previousBitmap.IsDisposed, Is.False);
            Assert.That(attempted, Is.Not.Null.And.Not.SameAs(previous));
            Assert.That(attempted!.Value, Is.Null,
                "The failed replacement Ref must be released exactly once by its caller.");
            Assert.That(attemptedBitmap, Is.Not.Null);
            Assert.That(attemptedBitmap!.IsDisposed, Is.True);
        });
    }

    [Test]
    public void Preview_MixedMultipleOutputs_AreCompositedBeforeDeferredReadback()
    {
        var effect = new NodeGraphFilterEffect();
        GraphModel model = effect.Model.Value!;
        var inputNode = new FilterEffectInputNode();
        var mixedNode = new MixedPreviewGraphNode();
        var previewNode = new PreviewNode();
        var outputNode = new OutputNode();
        model.Nodes.Add(inputNode);
        model.Nodes.Add(mixedNode);
        model.Nodes.Add(previewNode);
        model.Nodes.Add(outputNode);
        model.Connect(mixedNode.Input, inputNode.Output);
        model.Connect(previewNode.Input, mixedNode.Output);
        model.Connect(outputNode.InputPort, mixedNode.Output);

        using var resource = (NodeGraphFilterEffect.Resource)effect.ToResource(CompositionContext.Default);
        NodeMonitor<Ref<Bitmap>?> monitor = GetPreviewMonitor(previewNode);
        monitor.IsEnabled.Value = true;
        var source = new CountingOpaqueSourceRenderNode(new Rect(0, 0, 20, 10));
        using var pipeline = ScaleRecordingTestHelper.Pipeline(source, resource.CreateRenderNode());
        using var renderer = CreatePreviewRenderer(pipeline);

        using RenderNodeRasterization rasterization = renderer.Rasterize();

        Assert.Multiple(() =>
        {
            Assert.That(monitor.Value, Is.Not.Null);
            Assert.That(monitor.Value!.Value.Width, Is.EqualTo(20));
            Assert.That(monitor.Value.Value.Height, Is.EqualTo(10));
            Assert.That(source.ExecutionCount, Is.EqualTo(1),
                "The normalized preview layer must be reused by the later graph output.");
            Assert.That(mixedNode.CommandExecutionCount, Is.EqualTo(1),
                "A mixed non-value output must stay ordered inside the normalized preview layer.");
        });

        monitor.Value?.Dispose();
    }

    [Test]
    public void DuplicateOutputRoots_NormalizeSharedNonValueSubtreeBeforePublication()
    {
        var effect = new NodeGraphFilterEffect();
        GraphModel model = effect.Model.Value!;
        var inputNode = new FilterEffectInputNode();
        var mixedNode = new MixedPreviewGraphNode();
        var firstOutput = new OutputNode();
        var secondOutput = new OutputNode();
        model.Nodes.Add(inputNode);
        model.Nodes.Add(mixedNode);
        model.Nodes.Add(firstOutput);
        model.Nodes.Add(secondOutput);
        model.Connect(mixedNode.Input, inputNode.Output);
        model.Connect(firstOutput.InputPort, mixedNode.Output);
        model.Connect(secondOutput.InputPort, mixedNode.Output);
        using var resource = (NodeGraphFilterEffect.Resource)effect.ToResource(CompositionContext.Default);
        var source = new CountingOpaqueSourceRenderNode(new Rect(0, 0, 20, 10));
        using var pipeline = ScaleRecordingTestHelper.Pipeline(source, resource.CreateRenderNode());
        using var renderer = CreatePreviewRenderer(pipeline);

        using RenderNodeRasterization rasterization = renderer.Rasterize();

        Assert.Multiple(() =>
        {
            Assert.That(rasterization.Bitmap, Is.Not.Null);
            Assert.That(source.ExecutionCount, Is.EqualTo(1));
            Assert.That(mixedNode.CommandExecutionCount, Is.EqualTo(1));
        });
    }

    [Test]
    public void InputFacadeFanOut_RendersByteIdenticallyToSingleOutputControl()
    {
        using NodeGraphFilterEffect.Resource controlResource = BuildFanOutGraph(
            transform: null,
            outputCount: 1);
        using NodeGraphFilterEffect.Resource fanOutResource = BuildFanOutGraph(
            transform: null,
            outputCount: 2);
        using Bitmap control = RasterizeGraph(controlResource, transformInputBeforeGraph: true);
        using Bitmap fanOut = RasterizeGraph(fanOutResource, transformInputBeforeGraph: true);

        Assert.Multiple(() =>
        {
            Assert.That((fanOut.Width, fanOut.Height), Is.EqualTo((control.Width, control.Height)));
            Assert.That(
                fanOut.GetPixelSpan().SequenceEqual(control.GetPixelSpan()),
                Is.True,
                "Publishing the input facade twice must match the equivalent single-output graph.");
        });
    }

    [Test]
    public void TransformNodeFanOut_RendersByteIdenticallyToSingleOutputControl()
    {
        Matrix rotation = Matrix.CreateRotation(MathF.PI * 25f / 180f);
        using NodeGraphFilterEffect.Resource controlResource = BuildFanOutGraph(rotation, outputCount: 1);
        using NodeGraphFilterEffect.Resource fanOutResource = BuildFanOutGraph(rotation, outputCount: 2);
        using Bitmap control = RasterizeGraph(controlResource);
        using Bitmap fanOut = RasterizeGraph(fanOutResource);

        Assert.Multiple(() =>
        {
            Assert.That((fanOut.Width, fanOut.Height), Is.EqualTo((control.Width, control.Height)));
            Assert.That(
                fanOut.GetPixelSpan().SequenceEqual(control.GetPixelSpan()),
                Is.True,
                "Publishing a shared TransformNode result twice must match the single-output control.");
        });
    }

    [Test]
    public void DivergentFilterBranches_RenderByteIdenticallyToSeparateGraphControl()
    {
        using NodeGraphFilterEffect.Resource fanOutResource = BuildDivergentFilterGraph(
            includeBlur: true,
            includeBrightness: true);
        using Bitmap fanOut = RasterizeGraph(fanOutResource, transformInputBeforeGraph: true);
        using NodeGraphFilterEffect.Resource blurResource = BuildDivergentFilterGraph(
            includeBlur: true,
            includeBrightness: false);
        using NodeGraphFilterEffect.Resource brightnessResource = BuildDivergentFilterGraph(
            includeBlur: false,
            includeBrightness: true);
        using Bitmap control = RasterizeSeparateGraphs(
            blurResource,
            brightnessResource,
            transformInputBeforeGraph: true);

        Assert.Multiple(() =>
        {
            Assert.That((fanOut.Width, fanOut.Height), Is.EqualTo((control.Width, control.Height)));
            Assert.That(
                fanOut.GetPixelSpan().SequenceEqual(control.GetPixelSpan()),
                Is.True,
                "Divergent filter branches must match two equivalent non-fan-out graphs.");
        });
    }

    [Test]
    public void PreviewOnlyInputFacade_RendersFrameAndPreview()
    {
        var effect = new NodeGraphFilterEffect();
        GraphModel model = effect.Model.Value!;
        var input = new FilterEffectInputNode();
        var preview = new PreviewNode();
        model.Nodes.Add(input);
        model.Nodes.Add(preview);
        model.Connect(preview.Input, input.Output);
        NodeMonitor<Ref<Bitmap>?> monitor = GetPreviewMonitor(preview);
        monitor.IsEnabled.Value = true;
        using var resource = (NodeGraphFilterEffect.Resource)effect.ToResource(CompositionContext.Default);
        var source = new CountingOpaqueSourceRenderNode(new Rect(3, 5, 24, 18));
        using var pipeline = ScaleRecordingTestHelper.Pipeline(
            source,
            new TransformRenderNode(Matrix.CreateTranslation(7, 4), TransformOperator.Prepend),
            resource.CreateRenderNode());
        using var renderer = CreatePreviewRenderer(pipeline);

        using RenderNodeRasterization rasterization = renderer.Rasterize();

        Assert.Multiple(() =>
        {
            Assert.That(rasterization.Bitmap, Is.Not.Null);
            Assert.That(monitor.Value, Is.Not.Null);
        });
        monitor.Value?.Dispose();
    }

    [Test]
    public void PreviewOnlySourceNode_RendersFrameAndPreview()
    {
        var effect = new NodeGraphFilterEffect();
        GraphModel model = effect.Model.Value!;
        var input = new FilterEffectInputNode();
        using var previewSource = new CountingOpaqueSourceRenderNode(new Rect(8, 6, 18, 14));
        var sourceNode = new FixedRenderNodeGraphNode(previewSource);
        var preview = new PreviewNode();
        model.Nodes.Add(input);
        model.Nodes.Add(sourceNode);
        model.Nodes.Add(preview);
        model.Connect(preview.Input, sourceNode.Output);
        NodeMonitor<Ref<Bitmap>?> monitor = GetPreviewMonitor(preview);
        monitor.IsEnabled.Value = true;
        using var resource = (NodeGraphFilterEffect.Resource)effect.ToResource(CompositionContext.Default);
        var source = new CountingOpaqueSourceRenderNode(new Rect(3, 5, 24, 18));
        using var pipeline = ScaleRecordingTestHelper.Pipeline(source, resource.CreateRenderNode());
        using var renderer = CreatePreviewRenderer(pipeline);

        using RenderNodeRasterization rasterization = renderer.Rasterize();

        Assert.Multiple(() =>
        {
            Assert.That(rasterization.Bitmap, Is.Not.Null);
            Assert.That(monitor.Value, Is.Not.Null);
        });
        monitor.Value?.Dispose();
    }

    // A NodeGraphFilterEffect on a DrawableGroup nests PushFilterEffect around PushLayer, so the graph's
    // bound inputs are a TargetLayerScope(Full) whose recording metadata stays symbolic.
    [Test]
    public void Preview_WithSymbolicInputBounds_RendersTheOwningTargetDomain()
    {
        var effect = new NodeGraphFilterEffect();
        GraphModel model = effect.Model.Value!;
        var inputNode = new FilterEffectInputNode();
        var previewNode = new PreviewNode();
        var outputNode = new OutputNode();
        model.Nodes.Add(inputNode);
        model.Nodes.Add(previewNode);
        model.Nodes.Add(outputNode);
        model.Connect(previewNode.Input, inputNode.Output);
        model.Connect(outputNode.InputPort, inputNode.Output);
        using var resource = (NodeGraphFilterEffect.Resource)effect.ToResource(CompositionContext.Default);
        NodeMonitor<Ref<Bitmap>?> monitor = GetPreviewMonitor(previewNode);
        monitor.IsEnabled.Value = true;

        var source = new CountingOpaqueSourceRenderNode(new Rect(3, 5, 24, 18));
        using var pipeline = ScaleRecordingTestHelper.Pipeline(
            source,
            new LayerRenderNode(default),
            resource.CreateRenderNode());
        using var renderer = CreatePreviewRenderer(pipeline, new Rect(0, 0, 64, 48));

        using RenderNodeRasterization rasterization = renderer.Rasterize();

        Assert.Multiple(() =>
        {
            Assert.That(monitor.Value, Is.Not.Null,
                "A symbolic-bounds subtree must not be previewed as an empty subtree.");
            Assert.That(monitor.Value!.Value.Width, Is.EqualTo(64));
            Assert.That(monitor.Value.Value.Height, Is.EqualTo(48));
        });

        monitor.Value?.Dispose();
    }

    [Test]
    public void Preview_FullTargetClearUsesTheResolvedTargetExtent()
    {
        var effect = new NodeGraphFilterEffect();
        GraphModel model = effect.Model.Value!;
        var inputNode = new FilterEffectInputNode();
        using var clearRenderNode = new ClearRenderNode(Colors.CornflowerBlue);
        var clearNode = new FixedRenderNodeGraphNode(clearRenderNode);
        var previewNode = new PreviewNode();
        var outputNode = new OutputNode();
        model.Nodes.Add(inputNode);
        model.Nodes.Add(clearNode);
        model.Nodes.Add(previewNode);
        model.Nodes.Add(outputNode);
        model.Connect(previewNode.Input, clearNode.Output);
        model.Connect(outputNode.InputPort, clearNode.Output);
        using var resource = (NodeGraphFilterEffect.Resource)effect.ToResource(CompositionContext.Default);
        NodeMonitor<Ref<Bitmap>?> monitor = GetPreviewMonitor(previewNode);
        monitor.IsEnabled.Value = true;
        var source = new CountingOpaqueSourceRenderNode(new Rect(0, 0, 16, 12));
        using var pipeline = ScaleRecordingTestHelper.Pipeline(source, resource.CreateRenderNode());
        using var renderer = new RenderNodeRenderer(pipeline, new RenderNodeRenderRequest
        {
            Intent = RenderIntent.Preview,
            TargetDomain = new Rect(0, 0, 64, 48),
            CacheOptions = RenderCacheOptions.Disabled,
        }, new CpuTargetFactory());

        using RenderNodeRasterization rasterization = renderer.Rasterize();

        Assert.Multiple(() =>
        {
            Assert.That(monitor.Value, Is.Not.Null,
                "A Full target write must not be classified as empty from its zero-area query bounds.");
            Assert.That(monitor.Value!.Value.Width, Is.EqualTo(64));
            Assert.That(monitor.Value.Value.Height, Is.EqualTo(48));
        });

        monitor.Value?.Dispose();
    }

    // The recording node observes its own local space, which every enclosing target scope separates from
    // root space, so a normalizing layer sized from the root request rect clips local content away.
    // The child paints at local (-40,-40,80,80) and the enclosing translate maps it to root (60,60,80,80).
    [TestCase(true)]
    [TestCase(false)]
    public void SymbolicNormalization_UnderATranslatedEnclosingScope_KeepsContentOutsideTheRootDomainRect(
        bool preview)
    {
        var effect = new NodeGraphFilterEffect();
        GraphModel model = effect.Model.Value!;
        var inputNode = new FilterEffectInputNode();
        var outputNode = new OutputNode();
        model.Nodes.Add(inputNode);
        model.Nodes.Add(outputNode);
        model.Connect(outputNode.InputPort, inputNode.Output);
        NodeMonitor<Ref<Bitmap>?>? monitor = null;
        if (preview)
        {
            var previewNode = new PreviewNode();
            model.Nodes.Add(previewNode);
            model.Connect(previewNode.Input, inputNode.Output);
            monitor = GetPreviewMonitor(previewNode);
            monitor.IsEnabled.Value = true;
        }
        else
        {
            var secondOutput = new OutputNode();
            model.Nodes.Add(secondOutput);
            model.Connect(secondOutput.InputPort, inputNode.Output);
        }

        using var resource = (NodeGraphFilterEffect.Resource)effect.ToResource(CompositionContext.Default);
        var content = new Rect(60, 60, 80, 80);
        var source = new CountingOpaqueSourceRenderNode(new Rect(-40, -40, 80, 80));
        using var pipeline = ScaleRecordingTestHelper.Pipeline(
            source,
            new LayerRenderNode(default),
            resource.CreateRenderNode(),
            new TransformRenderNode(Matrix.CreateTranslation(100, 100), TransformOperator.Prepend));
        using var renderer = CreatePreviewRenderer(pipeline, new Rect(0, 0, 200, 200));

        using RenderNodeRasterization rasterization = renderer.Rasterize();
        Bitmap bitmap = rasterization.Bitmap
            ?? throw new AssertionException("The translated graph subtree produced no bitmap.");
        Assert.That(rasterization.Bounds.Contains(content), Is.True,
            "Normalizing the graph subtree must not shrink the output extent to the root domain rect "
            + "reinterpreted in the recording node's local space.");

        var sample = bitmap.SKBitmap.GetPixel(
            (int)(content.Center.X - rasterization.Bounds.X),
            (int)(content.Center.Y - rasterization.Bounds.Y));

        Assert.That(sample.Alpha, Is.EqualTo(byte.MaxValue),
            "Content whose local coordinates fall outside the root domain rect must still be composited.");

        monitor?.Value?.Dispose();
    }

    [Test]
    public void DuplicateOutputRoots_WithSymbolicBounds_NormalizeAgainstTheOwningTargetDomain()
    {
        var effect = new NodeGraphFilterEffect();
        GraphModel model = effect.Model.Value!;
        var inputNode = new FilterEffectInputNode();
        var firstOutput = new OutputNode();
