using Beutl.Composition;
using Beutl.Graphics;
using Beutl.Graphics.Effects;
using Beutl.Graphics.Rendering;
using Beutl.Graphics.Rendering.Cache;
using Beutl.Media;
using Beutl.Media.Pixel;
using Beutl.Media.Source;
using Beutl.Serialization;
using SkiaSharp;

namespace Beutl.UnitTests.Engine.Graphics.Rendering;

public sealed class DirectSkiaFilterReplayTests
{
    private static readonly Rect s_sourceBounds = new(24, 20, 40, 32);
    private static readonly float[] s_blurSigmas = [1, 2, 3];
    private static readonly PixelSize s_deepPatternSize = new(384, 216);
    private static readonly Rect s_deepTargetDomain = new(default, s_deepPatternSize.ToSize(1));
    private const int DeepAlternatingPairCount = 4;
    private const float DeepAlternatingBlurSigma = 3;

    [Test]
    public void PureBuiltInBlurGroup_ReplaysDirectlyWithoutIntermediateTargets()
    {
        using FilterEffectRenderNode node = CreateFilterNode(CreateBlurGroup());
        using RenderNodeRenderer renderer = CreateRenderer(node);

        using RenderNodeRasterization result = renderer.Rasterize();

        Assert.Multiple(() =>
        {
            Assert.That(result.IsEmpty, Is.False);
            Assert.That(result.Bitmap!.GetPixelSpan().ToArray(), Has.Some.Not.Zero);
            Assert.That(
                renderer.LastExecutionStatistics.IntermediateTargetAcquisitions,
                Is.Zero,
                "A root pure built-in Skia chain should replay its vector input directly into the destination.");
        });
    }

    [Test]
    public void SeparateBuiltInBlurNodes_ReplayWithoutSynchronousCanvasFlushes()
    {
        using FilterEffectRenderNode node = CreateSerialBlurNodes();
        using RenderNodeRenderer renderer = CreateRenderer(node);
        Rect bounds = GetBlurChainBounds();
        PixelRect deviceBounds = PixelRect.FromRect(bounds, 1);
        using RenderTarget target = new CpuRenderTarget(deviceBounds.Size);
        using var canvas = new ImmediateCanvas(
            target,
            RenderIntent.Preview,
            density: 1,
            maxWorkingScale: 4,
            logicalSize: deviceBounds.ToRect(1).Size);
        var flushes = new List<ImmediateCanvasFlushKind>();

        using (ImmediateCanvas.ObserveFlushes(flushes.Add))
        using (canvas.PushTransform(Matrix.CreateTranslation(-bounds.X, -bounds.Y)))
            renderer.Render(canvas);

        Assert.That(flushes, Is.Empty,
            "A direct Blur chain must not submit or synchronously flush an intermediate canvas.");
    }

    [Test]
    public void PureBuiltInBlurGroup_MatchesNestedSkiaImageFilterReferenceExactly()
    {
        using FilterEffectRenderNode node = CreateFilterNode(CreateBlurGroup());
        using RenderNodeRenderer renderer = CreateRenderer(node);
        using RenderNodeRasterization actual = renderer.Rasterize();
        Rect expectedBounds = GetBlurChainBounds();
        using Bitmap expected = RenderNestedSkiaReference(
            expectedBounds,
            s_sourceBounds,
            static canvas => canvas.DrawEllipse(s_sourceBounds, Brushes.Resource.White, null));

        Assert.Multiple(() =>
        {
            Assert.That(actual.Bounds, Is.EqualTo(expectedBounds));
            Assert.That(actual.Bitmap, Is.Not.Null);
            Assert.That(actual.Bitmap!.ColorType, Is.EqualTo(BitmapColorType.RgbaF16));
            Assert.That(actual.Bitmap.Width, Is.EqualTo(expected.Width));
            Assert.That(actual.Bitmap.Height, Is.EqualTo(expected.Height));
            Assert.That(
                actual.Bitmap.GetPixelSpan().SequenceEqual(expected.GetPixelSpan()),
                Is.True,
                "Direct replay must be byte-identical to drawing the same source under the nested Skia filter chain.");
        });
    }

    [Test]
    public void SeparateBuiltInBlurNodes_ReplayDirectlyWithExactNestedSkiaPixels()
    {
        using FilterEffectRenderNode node = CreateSerialBlurNodes();
        using RenderNodeRenderer renderer = CreateRenderer(node);

        using RenderNodeRasterization actual = renderer.Rasterize();
        Rect expectedBounds = GetBlurChainBounds();
        using Bitmap expected = RenderNestedSkiaReference(
            expectedBounds,
            s_sourceBounds,
            static canvas => canvas.DrawEllipse(s_sourceBounds, Brushes.Resource.White, null));

        Assert.Multiple(() =>
        {
            Assert.That(actual.Bounds, Is.EqualTo(expectedBounds));
            Assert.That(actual.Bitmap, Is.Not.Null);
            Assert.That(actual.Bitmap!.ColorType, Is.EqualTo(BitmapColorType.RgbaF16));
            Assert.That(actual.Bitmap.Width, Is.EqualTo(expected.Width));
            Assert.That(actual.Bitmap.Height, Is.EqualTo(expected.Height));
            Assert.That(
                actual.Bitmap.GetPixelSpan().SequenceEqual(expected.GetPixelSpan()),
                Is.True,
                "Separate Blur nodes must preserve the same nested Skia image-filter pixels.");
            Assert.That(
                renderer.LastExecutionStatistics.IntermediateTargetAcquisitions,
                Is.Zero,
                "Serial pure built-in Skia nodes should recursively replay into the root destination.");
        });
    }

    [Test]
    public void ConcreteImageSource_BuiltInBlurGroup_ReplaysDirectlyWithExactNestedSkiaPixels()
    {
        using ImageSource.Resource source = CreateImageSourceResource();
        Rect sourceBounds = new(default, source.FrameSize.ToSize(1));
        using var node = new FilterEffectRenderNode(
            CreateBlurGroup().ToResource(CompositionContext.Default));
        node.AddChild(new ImageSourceRenderNode(source, Brushes.Resource.White, null));
        using RenderNodeRenderer renderer = CreateRenderer(node);

        using RenderNodeRasterization actual = renderer.Rasterize();
        Rect expectedBounds = GetBlurChainBounds(sourceBounds);
        using Bitmap expected = RenderNestedSkiaReference(
            expectedBounds,
            layerBounds: null,
            canvas => canvas.DrawImageSource(source, Brushes.Resource.White, null));

        Assert.Multiple(() =>
        {
            Assert.That(renderer.Measure().EffectiveScale, Is.EqualTo(EffectiveScale.At(1)));
            Assert.That(actual.Bounds, Is.EqualTo(expectedBounds));
            Assert.That(actual.Bitmap, Is.Not.Null);
            Assert.That(actual.Bitmap!.ColorType, Is.EqualTo(BitmapColorType.RgbaF16));
            Assert.That(actual.Bitmap.GetPixelSpan().ToArray(), Has.Some.Not.Zero);
            Assert.That(
                actual.Bitmap.GetPixelSpan().SequenceEqual(expected.GetPixelSpan()),
                Is.True,
                "A native-density image source under Blur must match the same nested Skia image-filter draw.");
            Assert.That(
                renderer.LastExecutionStatistics.IntermediateTargetAcquisitions,
                Is.Zero,
                "A native-density image source should replay through the pure built-in Blur chain into the destination.");
        });
    }

    [Test]
    public void ConcreteImageSource_DestinationDensityMismatch_RemainsMaterialized()
    {
        const float sourceDensity = 1;
        const float destinationDensity = 2;
        using ImageSource.Resource source = CreateImageSourceResource();
        using var image = new ImageSourceRenderNode(source, Brushes.Resource.White, null);
        using RenderNodeRenderer sourceRenderer = CreateRenderer(image);
        Assert.That(sourceRenderer.Measure().EffectiveScale, Is.EqualTo(EffectiveScale.At(sourceDensity)));

        using var node = new FilterEffectRenderNode(
            CreateBlurGroup().ToResource(CompositionContext.Default));
        node.AddChild(new ImageSourceRenderNode(source, Brushes.Resource.White, null));
        using RenderNodeRenderer renderer = CreateRenderer(
            node,
            outputDensity: destinationDensity,
            maxWorkingDensity: destinationDensity);

        RenderNodeMeasurement measurement = renderer.Measure();
        using RenderNodeRasterization result = renderer.Rasterize();

        Assert.Multiple(() =>
        {
            Assert.That(result.IsEmpty, Is.False);
            Assert.That(measurement.EffectiveScale, Is.EqualTo(EffectiveScale.At(destinationDensity)));
            Assert.That(
                renderer.LastExecutionStatistics.IntermediateTargetAcquisitions,
                Is.GreaterThan(0),
                "A native-density image cannot replay directly when the destination uses a different density.");
        });
    }

    [Test]
    public void PureBuiltInBlurGroup_PartialRequestedRegion_ReplaysDirectlyWithExactPixels()
    {
        Rect completeBounds = GetBlurChainBounds();
        var requestedRegion = new Rect(18, 16, 28, 24);
        using FilterEffectRenderNode node = CreateFilterNode(CreateBlurGroup());
        using RenderNodeRenderer renderer = CreateRenderer(
            node,
            requestedRegion: requestedRegion);

        using RenderNodeRasterization actual = renderer.Rasterize();
        using Bitmap completeReference = RenderNestedSkiaReference(
            completeBounds,
            s_sourceBounds,
            static canvas => canvas.DrawEllipse(s_sourceBounds, Brushes.Resource.White, null));
        using Bitmap expected = ExtractGlobalRegion(
            completeReference,
            completeBounds,
            requestedRegion);

        Assert.Multiple(() =>
        {
            Assert.That(actual.Bounds, Is.EqualTo(requestedRegion));
            Assert.That(actual.Bitmap, Is.Not.Null);
            Assert.That(actual.Bitmap!.ColorType, Is.EqualTo(BitmapColorType.RgbaF16));
            Assert.That(actual.Bitmap.GetPixelSpan().ToArray(), Has.Some.Not.Zero);
            Assert.That(
                actual.Bitmap.GetPixelSpan().SequenceEqual(expected.GetPixelSpan()),
                Is.True,
                "A clipped root request must match the same region of the complete nested Skia render.");
            Assert.That(
                renderer.LastExecutionStatistics.IntermediateTargetAcquisitions,
                Is.Zero,
                "A partial root request must not force a pure built-in Skia segment to materialize.");
        });
    }

    [Test]
    public void SelectedStaticPrefixCache_IsReusedBeforeDynamicBlurTail()
    {
        var prefix = new CacheableEllipseSourceNode();
        prefix.Cache.RecordStableRequests();
        Blur blur = CreateBlur(1);
        FilterEffect.Resource resource = blur.ToResource(CompositionContext.Default);
        using var tail = new FilterEffectRenderNode(resource);
        tail.AddChild(prefix);
        using RenderNodeRenderer renderer = CreateRenderer(
            tail,
            cacheOptions: RenderCacheOptions.Enabled);

        using RenderNodeRasterization cold = renderer.Rasterize();
        blur.Sigma.Value = new Size(4, 4);
        bool versionBumped = false;
        resource.Reconcile(blur, CompositionContext.Default, ref versionBumped);
        Assert.That(tail.Update(resource), Is.True);
        using RenderNodeRasterization warm = renderer.Rasterize();

        var referencePrefix = new CacheableEllipseSourceNode();
        using var referenceTail = new FilterEffectRenderNode(
            CreateBlur(4).ToResource(CompositionContext.Default));
        referenceTail.AddChild(referencePrefix);
        using RenderNodeRenderer referenceRenderer = CreateRenderer(referenceTail);
        using RenderNodeRasterization expected = referenceRenderer.Rasterize();

        Assert.Multiple(() =>
        {
            Assert.That(prefix.Cache.IsCached, Is.True);
            Assert.That(prefix.ExecuteCount, Is.EqualTo(1),
                "Changing the Blur tail must reuse the selected static-prefix cache entry.");
            Assert.That(cold.Bitmap, Is.Not.Null);
            Assert.That(warm.Bounds, Is.EqualTo(expected.Bounds));
            Assert.That(warm.Bitmap, Is.Not.Null);
            Assert.That(expected.Bitmap, Is.Not.Null);
            Assert.That(
                warm.Bitmap!.GetPixelSpan().SequenceEqual(expected.Bitmap!.GetPixelSpan()),
                Is.True,
                "A cached prefix followed by a changed Blur tail must match an uncached render of that tail.");
            Assert.That(
                warm.Bitmap.GetPixelSpan().SequenceEqual(cold.Bitmap!.GetPixelSpan()),
                Is.False,
                "The changed Blur sigma must make the cache-reuse fixture observably dynamic.");
        });
    }

    [Test]
    public void CachedBuiltInBlurPrefix_AnimatedBlurTail_MatchesUncachedFramesExactly()
    {
        var source = new CacheableEllipseSourceNode();
        using var prefix = new FilterEffectRenderNode(
            CreateBlur(3).ToResource(CompositionContext.Default));
        prefix.AddChild(source);
        prefix.SettleConstruction();
        prefix.Cache.RecordStableRequests();

        Blur tailEffect = CreateBlur(1);
        FilterEffect.Resource tailResource = tailEffect.ToResource(CompositionContext.Default);
        using var tail = new FilterEffectRenderNode(tailResource);
        tail.AddChild(prefix);
        using RenderNodeRenderer renderer = CreateRenderer(
            tail,
            cacheOptions: RenderCacheOptions.Enabled);

        using RenderNodeRasterization cold = renderer.Rasterize();
        using RenderNodeRasterization coldReference = RasterizeMaterializedBlurPrefixTail(
            prefixSigma: 3,
            tailSigma: 1);

        tailEffect.Sigma.Value = new Size(4, 4);
        bool versionBumped = false;
        tailResource.Reconcile(tailEffect, CompositionContext.Default, ref versionBumped);
        Assert.That(tail.Update(tailResource), Is.True);

        using RenderNodeRasterization warm = renderer.Rasterize();
        using RenderNodeRasterization warmReference = RasterizeMaterializedBlurPrefixTail(
            prefixSigma: 3,
            tailSigma: 4);

        Assert.Multiple(() =>
        {
            Assert.That(prefix.Cache.IsCached, Is.True);
            Assert.That(source.ExecuteCount, Is.EqualTo(1),
                "The warmed static Blur prefix must be replayed from its selected cache entry.");
            Assert.That(cold.Bounds, Is.EqualTo(coldReference.Bounds));
            Assert.That(warm.Bounds, Is.EqualTo(warmReference.Bounds));
            Assert.That(cold.Bitmap, Is.Not.Null);
            Assert.That(warm.Bitmap, Is.Not.Null);
            Assert.That(coldReference.Bitmap, Is.Not.Null);
            Assert.That(warmReference.Bitmap, Is.Not.Null);
            Assert.That(
                cold.Bitmap!.GetPixelSpan().SequenceEqual(coldReference.Bitmap!.GetPixelSpan()),
                Is.True,
                "The direct cache-capture miss must match an uncached render byte for byte.");
            Assert.That(
                warm.Bitmap!.GetPixelSpan().SequenceEqual(warmReference.Bitmap!.GetPixelSpan()),
                Is.True,
                "The cached Blur prefix followed by the changed tail must match an uncached render.");
            Assert.That(
                warm.Bitmap.GetPixelSpan().SequenceEqual(cold.Bitmap.GetPixelSpan()),
                Is.False,
                "Changing the outer Blur must make the two cached frames visibly different.");
        });
    }

    [Test]
    public void BlurCustomBlurGroup_MaterializesAndInvokesCustomCallbackOnce()
    {
        int callbackCount = 0;
        var group = new FilterEffectGroup();
        group.Children.Add(CreateBlur(1));
        group.Children.Add(CreateCallbackCustomEffect(() => callbackCount++));
        group.Children.Add(CreateBlur(2));
        using FilterEffectRenderNode node = CreateFilterNode(group);
        using RenderNodeRenderer renderer = CreateRenderer(node);

        using RenderNodeRasterization result = renderer.Rasterize();

        Assert.Multiple(() =>
        {
            Assert.That(result.IsEmpty, Is.False);
            Assert.That(callbackCount, Is.EqualTo(1));
            Assert.That(
                renderer.LastExecutionStatistics.IntermediateTargetAcquisitions,
                Is.GreaterThan(0),
                "A segment containing CustomEffect must retain its materialized compatibility boundary.");
        });
    }

    [Test]
    public void BuiltInBlur_DynamicCustomInputProducingNoValues_CompletesWithoutDoubleUse()
    {
        int callbackCount = 0;
        using FilterEffectRenderNode node = CreateDynamicCustomBlurChain(
            outputCount: 0,
            CreateBlur(2),
            () => callbackCount++);
        using RenderNodeRenderer renderer = CreateRenderer(node);

        RenderNodeMeasurement measurement = renderer.Measure();
        using RenderNodeRasterization result = renderer.Rasterize();

        Assert.Multiple(() =>
        {
            Assert.That(measurement.ValueCardinality.Maximum, Is.Null,
                "The outer Blur must probe the dynamically declared CustomEffect at execution time.");
            Assert.That(result.Bitmap, Is.Not.Null);
            Assert.That(result.Bitmap!.GetPixelSpan().ToArray(), Has.All.Zero,
                "A runtime-empty value sequence must contribute no pixels to the premeasured output bounds.");
            Assert.That(callbackCount, Is.EqualTo(1));
            Assert.That(renderer.TargetPoolStatistics.LeasedTargets, Is.Zero,
                "Completing the empty dynamic input must not leave a second fragment use outstanding.");
        });
    }

    [Test]
    public void BuiltInBlur_DynamicCustomInputProducingOneValue_MatchesMaterializedReferenceExactly()
    {
        int callbackCount = 0;
        int referenceCallbackCount = 0;
        using FilterEffectRenderNode actualNode = CreateDynamicCustomBlurChain(
            outputCount: 1,
            CreateBlur(2),
            () => callbackCount++);
        using FilterEffectRenderNode referenceNode = CreateDynamicCustomBlurChain(
            outputCount: 1,
            CreatePublicSkiaBlurEffect(2),
            () => referenceCallbackCount++);
        using RenderNodeRenderer actualRenderer = CreateRenderer(actualNode);
        using RenderNodeRenderer referenceRenderer = CreateRenderer(referenceNode);

        RenderNodeMeasurement measurement = actualRenderer.Measure();
        using RenderNodeRasterization actual = actualRenderer.Rasterize();
        using RenderNodeRasterization expected = referenceRenderer.Rasterize();

        Assert.Multiple(() =>
        {
            Assert.That(measurement.ValueCardinality.Maximum, Is.Null,
                "The outer Blur must probe the dynamically declared CustomEffect at execution time.");
            Assert.That(callbackCount, Is.EqualTo(1));
            Assert.That(referenceCallbackCount, Is.EqualTo(1));
            AssertMatchingRgbaF16Rasterization(
                actual,
                expected,
                "A runtime-single CustomEffect result must match the materialized public-Skia semantics byte for byte.");
            Assert.That(actualRenderer.TargetPoolStatistics.LeasedTargets, Is.Zero);
        });
    }

    [Test]
    public void BuiltInBlur_DynamicCustomInputProducingTwoValues_StaysMaterializedAndMatchesReferenceExactly()
    {
        int callbackCount = 0;
        int referenceCallbackCount = 0;
        using FilterEffectRenderNode actualNode = CreateDynamicCustomBlurChain(
            outputCount: 2,
            CreateBlur(2),
            () => callbackCount++);
        using FilterEffectRenderNode referenceNode = CreateDynamicCustomBlurChain(
            outputCount: 2,
            CreatePublicSkiaBlurEffect(2),
            () => referenceCallbackCount++);
        using RenderNodeRenderer actualRenderer = CreateRenderer(actualNode);
        using RenderNodeRenderer referenceRenderer = CreateRenderer(referenceNode);

        RenderNodeMeasurement measurement = actualRenderer.Measure();
        using RenderNodeRasterization actual = actualRenderer.Rasterize();
        using RenderNodeRasterization expected = referenceRenderer.Rasterize();

        Assert.Multiple(() =>
        {
            Assert.That(measurement.ValueCardinality.Maximum, Is.Null,
                "The outer Blur must probe the dynamically declared CustomEffect at execution time.");
            Assert.That(callbackCount, Is.EqualTo(1));
            Assert.That(referenceCallbackCount, Is.EqualTo(1));
            AssertMatchingRgbaF16Rasterization(
                actual,
                expected,
                "A runtime-multiple CustomEffect result must retain per-value materialized Blur semantics.");
            Assert.That(
                actualRenderer.LastExecutionStatistics.IntermediateTargetAcquisitions,
                Is.EqualTo(referenceRenderer.LastExecutionStatistics.IntermediateTargetAcquisitions),
                "Runtime-multiple values must keep the same materialization boundary as the public-Skia fallback.");
            Assert.That(
                actualRenderer.LastExecutionStatistics.IntermediateTargetAcquisitions,
                Is.GreaterThan(0),
                "Runtime-multiple values must not collapse into one direct destination replay.");
            Assert.That(actualRenderer.TargetPoolStatistics.LeasedTargets, Is.Zero);
        });
    }

    [Test]
    public void PublicSkiaFactory_RemainsOnTheMaterializedCompatibilityPath()
    {
        using FilterEffectRenderNode node = CreateFilterNode(CreatePublicSkiaBlurEffect());
        using RenderNodeRenderer renderer = CreateRenderer(node);

        using RenderNodeRasterization result = renderer.Rasterize();

        Assert.Multiple(() =>
        {
            Assert.That(result.IsEmpty, Is.False);
            Assert.That(
                renderer.LastExecutionStatistics.IntermediateTargetAcquisitions,
                Is.GreaterThan(0),
                "A public Skia factory can observe its executor and must not be assumed pure.");
        });
    }

    [Test]
    public void PureBuiltInBlurGroup_WithDifferentWorkingDensity_RemainsMaterialized()
    {
        const float outputDensity = 1;
        const float workingDensity = 2;
        using var node = new FixedWorkingScaleFilterRenderNode(
            CreateBlurGroup().ToResource(CompositionContext.Default),
            workingDensity);
        node.AddChild(CreateSource());
        using RenderNodeRenderer renderer = CreateRenderer(
            node,
            outputDensity,
            maxWorkingDensity: workingDensity);

        RenderNodeMeasurement measurement = renderer.Measure();
        using RenderNodeRasterization result = renderer.Rasterize();

        Assert.Multiple(() =>
        {
            Assert.That(result.IsEmpty, Is.False);
            Assert.That(measurement.EffectiveScale, Is.EqualTo(EffectiveScale.At(workingDensity)));
            Assert.That(result.OutputScale, Is.EqualTo(outputDensity));
            Assert.That(
                renderer.LastExecutionStatistics.IntermediateTargetAcquisitions,
                Is.GreaterThan(0),
                "Direct replay cannot substitute a segment whose working density differs from the destination.");
        });
    }

    [Test]
    public void BuiltInBlur_MultipleLeafValues_MatchesMaterializedPublicSkiaFallbackExactly()
    {
        using var actualNode = new FilterEffectRenderNode(
            CreateBlur(2).ToResource(CompositionContext.Default));
        actualNode.AddChild(new TwoValueExpansionNode());
        using RenderNodeRenderer actualRenderer = CreateRenderer(actualNode);

        using var referenceNode = new FilterEffectRenderNode(
            CreatePublicSkiaBlurEffect().ToResource(CompositionContext.Default));
        referenceNode.AddChild(new TwoValueExpansionNode());
        using RenderNodeRenderer referenceRenderer = CreateRenderer(referenceNode);

        using RenderNodeRasterization actual = actualRenderer.Rasterize();
        using RenderNodeRasterization expected = referenceRenderer.Rasterize();

        Assert.Multiple(() =>
        {
            AssertMatchingRgbaF16Rasterization(
                actual,
                expected,
                "Blur over a multi-value leaf must preserve the materialized per-value filter semantics.");
            Assert.That(
                actualRenderer.LastExecutionStatistics.IntermediateTargetAcquisitions,
                Is.GreaterThan(0),
                "A leaf that can yield multiple values cannot be replayed directly through one Blur paint.");
            Assert.That(
                actualRenderer.LastExecutionStatistics.IntermediateTargetAcquisitions,
                Is.EqualTo(referenceRenderer.LastExecutionStatistics.IntermediateTargetAcquisitions),
                "Built-in Blur must retain the same materialization boundary as the public Skia fallback.");
        });
    }

    [Test]
    public void DeepAlternatingBuiltInBlurAndCombiningCopy_MatchesExplicitlySynchronizedControlExactly()
    {
        int actualCopyCount = 0;
        int referenceCopyCount = 0;
        using ImageSource.Resource source = CreatePatternImageSourceResource();
        using FilterEffectRenderNode actualNode = CreateDeepAlternatingBlurCopyChain(
            source,
