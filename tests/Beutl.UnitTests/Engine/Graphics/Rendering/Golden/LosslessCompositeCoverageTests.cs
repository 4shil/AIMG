using Beutl.Composition;
using Beutl.Graphics;
using Beutl.Graphics.Effects;
using Beutl.Graphics.Rendering;
using Beutl.Graphics.Rendering.Cache;
using Beutl.Graphics.Rendering.Requests;
using Beutl.Graphics.Shaders;
using Beutl.Graphics.Shapes;
using Beutl.Graphics.Transformation;
using Beutl.Media;
using Beutl.UnitTests.Engine.Graphics.Backend;
using SkiaSharp;

namespace Beutl.UnitTests.Engine.Graphics.Rendering.Golden;

[NonParallelizable]
[TestFixture]
public sealed class LosslessCompositeCoverageTests
{
    private static readonly PixelSize s_frame = new(200, 140);
    private static readonly PixelSize s_fractionalFrame = new(800, 400);

    [TestCase(1f)]
    [TestCase(2f)]
    public void EffectFreeCurvedGeometry_MatchesDirectRasterization(float density)
    {
        VulkanTestEnvironment.EnsureAvailable();
        VulkanTestEnvironment.InvokeOnRenderThread(() =>
        {
            using Drawable.Resource resource = CreateEllipse(effect: null);
            using Bitmap expected = RenderDirect(resource, density);
            using Bitmap actual = RenderThroughPipeline(resource, density);

            GoldenImageHarness.AssertByteIdentical(expected, actual, $"effect-free ellipse at density {density}");
        });
    }

    [TestCase(1f)]
    [TestCase(2f)]
    public void IdentityColorEffect_PreservesEdgeCoverage(float density)
    {
        VulkanTestEnvironment.EnsureAvailable();
        VulkanTestEnvironment.InvokeOnRenderThread(() =>
        {
            var identity = new Brightness();
            identity.Amount.Value = 100;
            using Drawable.Resource plain = CreateRectangle(effect: null);
            using Drawable.Resource filtered = CreateRectangle(identity);
            using Bitmap expected = RenderThroughPipeline(plain, density);
            using Bitmap actual = RenderThroughPipeline(filtered, density);

            GoldenImageHarness.AssertByteIdentical(expected, actual, $"identity Brightness at density {density}");
        });
    }

    [TestCase(0.25f)]
    [TestCase(0.75f)]
    public void IdentityColorEffect_AtFractionalDevicePosition_IsByteIdenticalToUnfiltered(float density)
    {
        VulkanTestEnvironment.EnsureAvailable();
        VulkanTestEnvironment.InvokeOnRenderThread(() =>
        {
            var identity = new Brightness();
            identity.Amount.Value = 100;
            using Drawable.Resource plain = CreateRectangle(
                width: 301,
                height: 201,
                effect: null);
            using Drawable.Resource filtered = CreateRectangle(
                width: 301,
                height: 201,
                identity);
            using Bitmap expected = RenderThroughPipeline(plain, density, s_fractionalFrame);
            using Bitmap actual = RenderThroughPipeline(filtered, density, s_fractionalFrame);

            GoldenImageHarness.AssertByteIdentical(
                expected,
                actual,
                $"identity Brightness at fractional device position and density {density}");
        });
    }

    [TestCase(0.25f)]
    [TestCase(0.75f)]
    public void IdentityColorEffect_OnFractionallyPositionedText_IsByteIdenticalToUnfiltered(float density)
    {
        VulkanTestEnvironment.EnsureAvailable();
        VulkanTestEnvironment.InvokeOnRenderThread(() =>
        {
            var identity = new Brightness();
            identity.Amount.Value = 100;
            using Drawable.Resource plain = CreateText(effect: null);
            using Drawable.Resource filtered = CreateText(identity);
            using Bitmap expected = RenderThroughPipeline(plain, density, s_fractionalFrame);
            using Bitmap actual = RenderThroughPipeline(filtered, density, s_fractionalFrame);

            GoldenImageHarness.AssertByteIdentical(
                expected,
                actual,
                $"identity Brightness on fractionally positioned text at density {density}");
        });
    }

    [TestCase(0.25f)]
    [TestCase(0.75f)]
    public void IdentityTypedShader_AtFractionalDevicePosition_MatchesUnfilteredUpToEdgeTruncation(float density)
    {
        VulkanTestEnvironment.EnsureAvailable();
        VulkanTestEnvironment.InvokeOnRenderThread(() =>
        {
            using Drawable.Resource plain = CreateRectangle(
                width: 301,
                height: 201,
                effect: null);
            using Drawable.Resource filtered = CreateRectangle(
                width: 301,
                height: 201,
                new IdentityTypedShaderEffect());
            using Bitmap expected = RenderThroughPipeline(plain, density, s_fractionalFrame);
            using Bitmap actual = RenderThroughPipeline(filtered, density, s_fractionalFrame);

            AssertIdenticalUpToHalfWriteTruncation(
                expected,
                actual,
                $"identity typed shader at fractional device position and density {density}");
        });
    }

    [TestCase(false, TestName = "FractionalTranslationCacheMove_EffectItem_MatchesUncached")]
    [TestCase(true, TestName = "FractionalTranslationCacheMove_TypedShader_MatchesUncached")]
    public void FractionalTranslationCacheMove_MatchesUncached(bool typedShader)
    {
        VulkanTestEnvironment.EnsureAvailable();
        VulkanTestEnvironment.InvokeOnRenderThread(() =>
        {
            using FilterEffect.Resource effect = CreateIdentityEffectResource(typedShader);
            using TransformRenderNode cachedRoot = CreateCachedEffectTree(effect, translation: 0.25f);
            using var cachedRenderer = CreateNodeRenderer(cachedRoot, useRenderCache: true);
            using Bitmap warm = RenderNodeRendererToBitmap(cachedRenderer);

            cachedRoot.Update(
                Matrix.CreateTranslation(0.75f, 0.75f),
                TransformOperator.Prepend);
            using Bitmap actual = RenderNodeRendererToBitmap(cachedRenderer);

            using FilterEffect.Resource controlEffect = CreateIdentityEffectResource(typedShader);
            using TransformRenderNode controlRoot = CreateCachedEffectTree(
                controlEffect,
                translation: 0.75f,
                enableCaches: false);
            using var controlRenderer = CreateNodeRenderer(controlRoot, useRenderCache: false);
            using Bitmap expected = RenderNodeRendererToBitmap(controlRenderer);

            GoldenImageHarness.AssertByteIdentical(
                expected,
                actual,
                $"{(typedShader ? "typed shader" : "effectItem filter")} after a device-phase cache move");
            Assert.That(
                cachedRoot.Children[0].Cache.IsCached,
                Is.False,
                "A subtree rasterized against an ambient device grid must not publish a phase-ambiguous cache.");
        });
    }

    [Test]
    public void IntegralDestinationTranslation_UsesEffectDensityWhenRejectingPhaseAmbiguousCache()
    {
        VulkanTestEnvironment.EnsureAvailable();
        VulkanTestEnvironment.InvokeOnRenderThread(() =>
        {
            using FilterEffect.Resource effect = CreateIdentityEffectResource(typedShader: false);
            using TransformRenderNode cachedRoot = CreateCachedEffectTree(effect, translation: 0);
            using var cachedRenderer = CreateNodeRenderer(
                cachedRoot,
                useRenderCache: true,
                maxWorkingScale: 0.75f);
            using Bitmap warm = RenderNodeRendererToBitmap(cachedRenderer, destinationTranslation: 1);
            using Bitmap actual = RenderNodeRendererToBitmap(cachedRenderer, destinationTranslation: 2);

            using FilterEffect.Resource controlEffect = CreateIdentityEffectResource(typedShader: false);
            using TransformRenderNode controlRoot = CreateCachedEffectTree(
                controlEffect,
                translation: 0,
                enableCaches: false);
            using var controlRenderer = CreateNodeRenderer(
                controlRoot,
                useRenderCache: false,
                maxWorkingScale: 0.75f);
            using Bitmap expected = RenderNodeRendererToBitmap(
                controlRenderer,
                destinationTranslation: 2);

            Assert.Multiple(() =>
            {
                GoldenImageHarness.AssertByteIdentical(
                    expected,
                    actual,
                    "identity effect after an integral destination move at density 0.75");
                Assert.That(
                    cachedRoot.Children[0].Cache.IsCached,
                    Is.False,
                    "The logical destination offset must be evaluated at the effect's working density.");
            });
        });
    }

    [Test]
    public void CancellingTransformChain_DoesNotPublishPhaseAmbiguousEffectCache()
    {
        VulkanTestEnvironment.EnsureAvailable();
        VulkanTestEnvironment.InvokeOnRenderThread(() =>
        {
            using FilterEffect.Resource effect = CreateIdentityEffectResource(typedShader: true);
            var source = new RectangleRenderNode(
                new Rect(20, 20, 101, 81),
                Brushes.Resource.White,
                pen: null);
            var filter = new FilterEffectRenderNode(effect);
            filter.AddChild(source);
            var inner = new TransformRenderNode(
                Matrix.CreateScale(new Vector(0.5f, 0.5f))
                    .Append(Matrix.CreateTranslation(0.75f, 0.75f)),
                TransformOperator.Prepend);
            inner.AddChild(filter);
            using var root = new TransformRenderNode(
                Matrix.CreateScale(new Vector(2, 2)),
                TransformOperator.Prepend);
            root.AddChild(inner);
            source.Cache.RecordStableRequests();
            filter.Cache.RecordStableRequests();
            inner.Cache.RecordStableRequests();
            root.Cache.RecordStableRequests();
            using var renderer = CreateNodeRenderer(root, useRenderCache: true);

            using Bitmap first = RenderNodeRendererToBitmap(renderer);
            using Bitmap second = RenderNodeRendererToBitmap(renderer);

            Assert.Multiple(() =>
            {
                Assert.That(
                    filter.Cache.IsCached,
                    Is.False,
                    "The composed transform is translation-only even though neither transform is.");
                GoldenImageHarness.AssertByteIdentical(first, second, "repeated cancelling-transform render");
            });
        });
    }

    [Test]
    public void FusedShaderStages_ReportTheSameGridAwareFootprintsAsStandaloneStages()
    {
        VulkanTestEnvironment.EnsureAvailable();
        VulkanTestEnvironment.InvokeOnRenderThread(() =>
        {
            using var fusedChain = new FootprintObservingShaderChainNode();
            using TransformRenderNode fusedRoot = WrapInFractionalTranslation(fusedChain);
            using var fusedRenderer = CreateNodeRenderer(
                fusedRoot,
                useRenderCache: false,
                fusionMode: FusionMode.Enabled);
            using Bitmap fusedBitmap = RenderNodeRendererToBitmap(fusedRenderer);

            using var standaloneChain = new FootprintObservingShaderChainNode();
            using TransformRenderNode standaloneRoot = WrapInFractionalTranslation(standaloneChain);
            using var standaloneRenderer = CreateNodeRenderer(
                standaloneRoot,
                useRenderCache: false,
                fusionMode: FusionMode.Disabled);
            using Bitmap standaloneBitmap = RenderNodeRendererToBitmap(standaloneRenderer);

            Assert.That(fusedChain.Observations, Has.Count.EqualTo(2));
            Assert.That(standaloneChain.Observations, Has.Count.EqualTo(2));
            Assert.Multiple(() =>
            {
                Assert.That(fusedChain.Observations, Is.EqualTo(standaloneChain.Observations));
                foreach (ShaderFootprintObservation observation in fusedChain.Observations)
                {
                    Assert.That(
                        observation.DeviceBounds
                            .ToRect(observation.WorkingScale)
                            .Translate(-observation.DeviceGridOffset)
                            .Position,
                        Is.EqualTo(observation.LogicalOrigin));
                }
            });
        });
    }

    [TestCase(0.5f)]
    [TestCase(1f)]
    [TestCase(2f)]
    public void MosaicClamp_PreservesConstantOpaqueSourceAndFarEdgeAlpha(float density)
    {
        VulkanTestEnvironment.EnsureAvailable();
        VulkanTestEnvironment.InvokeOnRenderThread(() =>
        {
            var mosaic = new MosaicEffect();
            mosaic.TileSize.Value = new Size(20, 20);
            mosaic.Origin.Value = RelativePoint.Center;
            var frame = new PixelSize(180, 180);
            using Drawable.Resource plain = CreateRectangle(
                width: 180,
                height: 180,
                effect: null,
                alignmentX: AlignmentX.Left,
                alignmentY: AlignmentY.Top);
            using Drawable.Resource filtered = CreateRectangle(
                width: 180,
                height: 180,
                mosaic,
                AlignmentX.Left,
                AlignmentY.Top);
            using Bitmap expected = RenderThroughPipeline(plain, density, frame);
            using Bitmap actual = RenderThroughPipeline(filtered, density, frame);

            ReadOnlySpan<ushort> expectedPixels = expected.GetPixelSpan<ushort>();
            ReadOnlySpan<ushort> actualPixels = actual.GetPixelSpan<ushort>();
            int differingChannels = 0;
            float minimumFarEdgeAlpha = 1;
            for (int y = 0; y < actual.Height; y++)
            {
                for (int x = 0; x < actual.Width; x++)
                {
                    int pixelOffset = ((y * actual.Width) + x) * 4;
                    for (int channel = 0; channel < 4; channel++)
                    {
                        if (actualPixels[pixelOffset + channel] != expectedPixels[pixelOffset + channel])
                            differingChannels++;
                    }

                    if (x == actual.Width - 1 || y == actual.Height - 1)
                    {
                        minimumFarEdgeAlpha = Math.Min(
                            minimumFarEdgeAlpha,
                            (float)BitConverter.UInt16BitsToHalf(actualPixels[pixelOffset + 3]));
                    }
                }
            }

            Assert.Multiple(() =>
            {
                Assert.That(
                    differingChannels,
                    Is.Zero,
                    "Mosaic over a constant opaque source must preserve every premultiplied channel.");
                Assert.That(
                    minimumFarEdgeAlpha,
                    Is.EqualTo(1).Within(0.001f),
                    "Clamp sampling must preserve opaque alpha at the source's right and bottom edges.");
            });
        });
    }

    [TestCase(1f, false, TestName = "Mosaic_EvenTileCentre_SamplesThePixelStartingThere(1x, columns)")]
    [TestCase(1f, true, TestName = "Mosaic_EvenTileCentre_SamplesThePixelStartingThere(1x, rows)")]
    [TestCase(2f, false, TestName = "Mosaic_EvenTileCentre_SamplesThePixelStartingThere(2x, columns)")]
    [TestCase(2f, true, TestName = "Mosaic_EvenTileCentre_SamplesThePixelStartingThere(2x, rows)")]
    public void Mosaic_EvenTileCentre_SamplesThePixelStartingThere(float density, bool alongY)
    {
        VulkanTestEnvironment.EnsureAvailable();
        VulkanTestEnvironment.InvokeOnRenderThread(() =>
        {
            // An even tile's centre is a pixel corner. Two-device-pixel stripes put white on the pixel that
            // starts there and black on the one before it, so a tile that reads the earlier neighbour turns
            // black. Which neighbour unsnapped nearest sampling takes depends on the device and the texture
            // size; this frame makes both AMD Radeon and Apple's Metal take the earlier one. The frame holds
            // whole tiles only: a partial tile's centre lies past the source and clamps to its last pixel.
            var mosaic = new MosaicEffect();
            mosaic.TileSize.Value = new Size(8, 8);
            mosaic.Origin.Value = new RelativePoint(0, 0, RelativeUnit.Absolute);
            var frame = new PixelSize(200, 200);
            using Drawable.Resource plain = CreateDevicePixelStripes(frame, density, alongY, effect: null);
            using Drawable.Resource filtered = CreateDevicePixelStripes(frame, density, alongY, mosaic);
            using Bitmap source = RenderThroughPipeline(plain, density, frame);
            using Bitmap actual = RenderThroughPipeline(filtered, density, frame);

            Assert.Multiple(() =>
            {
                Assert.That(
                    CountDarkPixels(source),
                    Is.EqualTo(source.Width * source.Height / 2),
                    "The fixture must alternate white and black on every device pixel along the tested axis.");
                Assert.That(
                    CountDarkPixels(actual),
                    Is.Zero,
                    "Every tile must take the pixel that starts at its centre, not the one before it.");
            });
        });
    }

    [Test]
    public void ScaledComposite_StaysInsideTheSourceRange()
