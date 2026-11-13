using Beutl.Composition;
using Beutl.Graphics;
using Beutl.Graphics.Effects;
using Beutl.Graphics.Rendering;
using Beutl.Graphics.Rendering.Requests;
using Beutl.Graphics.Shaders;
using Beutl.Media;
using Beutl.Media.TextFormatting;
using Beutl.UnitTests.Engine.Graphics.Backend;
using Beutl.UnitTests.Engine.Graphics.Rendering.Baseline;
using Beutl.UnitTests.Engine.Graphics.Rendering.Fusion;
using SkiaSharp;

namespace Beutl.UnitTests.Engine.Graphics.Rendering.Golden;

[NonParallelizable]
[TestFixture]
public sealed class GpuPassFusionScaleRegionTests
{
    private static readonly Rect s_domain = new(0, 0, 96, 64);

    // The stage runs in half precision and stores RGBA16F, so the CPU oracle and the GPU may disagree by a few
    // half-precision ulps (~4.9e-4 relative near 1.0). Vulkan measures 0.000000; this keeps room for a backend
    // that rounds differently while staying two orders of magnitude below the effect size.
    private const double MaximumSelfAlphaProductDeviation = 0.005;

    // Per premultiplied channel the stage changes a pixel by a - a^2, which peaks at 0.25 for a = 0.5. An
    // antialiased stroke edge sweeps through that coverage, so the observed maximum is 0.2406. This floor sits
    // well under it and far above the 0 that a stage which never ran would produce.
    private const double MinimumSelfAlphaProductChange = 0.10;

    [Test]
    public void MixedVectorBitmapAndTextInputs_ResolveDensestSupplyThenMaximumWorkingScale()
    {
        using var root = new MixedDensityNode();
        using var owner = new RenderRequestOwner();
        var request = new RenderRequest(new RenderRequestOptions(
            RenderIntent.Preview,
            RenderRequestPurpose.Bounds,
            targetDomain: s_domain,
            outputScale: 1,
            maxWorkingScale: 2.5f,
            owner: owner));
        using (request)
        {
            RecordedRenderGraph graph = new RenderRequestRecorder(request).Record(root);
            RenderFragmentReference combined = graph.Fragments
                .Single(static reference => reference.Kind == RenderFragmentKind.OpaqueCombine);

            Assert.Multiple(() =>
            {
                Assert.That(combined.Inputs, Has.Length.EqualTo(4));
                Assert.That(combined.Inputs.Count(static input => input.EffectiveScale.IsUnbounded),
                    Is.EqualTo(2), "vector geometry and text must remain re-rasterizable");
                Assert.That(
                    combined.Inputs
                        .Where(static input => !input.EffectiveScale.IsUnbounded)
                        .Select(static input => input.EffectiveScale.Value),
                    Is.EquivalentTo(new[] { 0.5f, 2.5f }),
                    "each concrete source is capped as it is recorded before the combined boundary resolves");
                Assert.That(combined.EffectiveScale.IsUnbounded, Is.False);
                Assert.That(combined.EffectiveScale.Value, Is.EqualTo(2.5f),
                    "the dense bitmap supply wins before the request ceiling is applied");
            });
        }
    }

    [Test]
    public void CompleteBoundsClamp_PrecedesRequestedRegionAndNeverExceedsTheAxisBudget()
    {
        var completeBounds = new Rect(123.25f, 9, 10_000.25f, 12);
        var requestedRegion = new Rect(9_000, 9, 8, 8);
        using RenderNode root = ScaleRecordingTestHelper.Source(EffectiveScale.At(4), completeBounds);
        using var renderer = new RenderNodeRenderer(root, new RenderNodeRenderRequest
        {
            Intent = RenderIntent.Preview,
            TargetDomain = completeBounds,
            RequestedRegion = requestedRegion,
            OutputScale = 1,
            MaxWorkingScale = float.PositiveInfinity,
            CacheOptions = Beutl.Graphics.Rendering.Cache.RenderCacheOptions.Disabled,
        });

        RenderNodeMeasurement measurement = renderer.Measure();
        float expected = BufferDimensionBudget.EngineCeiling.ClampWorkingScaleToExactFootprint(completeBounds, 4);

        Assert.Multiple(() =>
        {
            Assert.That(expected, Is.LessThan(4), "the fixture must exercise the 16,384-axis clamp");
            Assert.That(measurement.EffectiveScale.IsUnbounded, Is.False);
            Assert.That(measurement.EffectiveScale.Value, Is.EqualTo(expected));
            Assert.That(
                Math.Ceiling(completeBounds.Width * measurement.EffectiveScale.Value),
                Is.LessThanOrEqualTo(BufferDimensionBudget.EngineCeiling.MaxDimension));
            Assert.That(
                measurement.EffectiveScale.Value,
                Is.LessThan(BufferDimensionBudget.EngineCeiling.ClampWorkingScale(requestedRegion, 4)),
                "a late ROI crop must not raise a density already clamped against complete bounds");
        });
    }

    [Test]
    public void RequestedRegionOutsideRootOutputExtent_RasterizesWithoutABitmap()
    {
        var outputBounds = new Rect(10, 20, 30, 40);
        using RenderNode root = ScaleRecordingTestHelper.Source(EffectiveScale.At(1), outputBounds);
        using var renderer = new RenderNodeRenderer(root, new RenderNodeRenderRequest
        {
            Intent = RenderIntent.Preview,
            TargetDomain = new Rect(0, 0, 200, 300),
            RequestedRegion = new Rect(100, 200, 25, 20),
            OutputScale = 1,
            CacheOptions = Beutl.Graphics.Rendering.Cache.RenderCacheOptions.Disabled,
            Purpose = RenderRequestPurpose.Frame,
        }, new CpuRenderTargetFactory());

        using RenderNodeRasterization rasterization = renderer.Rasterize();

        Assert.Multiple(() =>
        {
            Assert.That(rasterization.Bounds, Is.EqualTo(Rect.Empty));
            Assert.That(rasterization.Bitmap, Is.Null);
        });
    }

    [Test]
    public void ShiftedGuardedCallback_LateBindsRequiredAndDeviceRegionsWithoutRunningDuringMeasure()
    {
        var declaredBounds = new Rect(10.25f, 20.5f, 8, 6);
        var requestedRegion = new Rect(12.25f, 22.5f, 3, 2);
        using var node = new ShiftedCallbackNode(declaredBounds);
        using var renderer = new RenderNodeRenderer(node, new RenderNodeRenderRequest
        {
            Intent = RenderIntent.Preview,
            TargetDomain = new Rect(0, 0, 40, 40),
            RequestedRegion = requestedRegion,
            OutputScale = 1,
            MaxWorkingScale = 4,
            CacheOptions = Beutl.Graphics.Rendering.Cache.RenderCacheOptions.Disabled,
        }, new CpuRenderTargetFactory());

        RenderNodeMeasurement measurement = renderer.Measure();
        Assert.That(node.CallbackCount, Is.Zero, "metadata resolution must not execute guarded work");
        Assert.That(measurement.OutputBounds, Is.EqualTo(declaredBounds));

        using RenderNodeRasterization rasterization = renderer.Rasterize();
        PixelRect expectedDeviceBounds = PixelRect.FromRect(requestedRegion, 2);
        var expectedOrigin = new Point(expectedDeviceBounds.X / 2f, expectedDeviceBounds.Y / 2f);

        Assert.Multiple(() =>
        {
            Assert.That(node.CallbackCount, Is.EqualTo(1));
            Assert.That(node.ObservedOutputBounds, Is.EqualTo(declaredBounds));
            Assert.That(node.ObservedRequiredRegion, Is.EqualTo(requestedRegion));
            Assert.That(node.ObservedSessionDeviceBounds, Is.EqualTo(expectedDeviceBounds));
            Assert.That(node.ObservedCanvasBounds, Is.EqualTo(requestedRegion));
            Assert.That(node.ObservedCanvasDeviceBounds, Is.EqualTo(expectedDeviceBounds));
            Assert.That(node.ObservedCanvasOrigin, Is.EqualTo(expectedOrigin));
            Assert.That(node.ObservedDensity, Is.EqualTo(2));
            Assert.That(rasterization.Bounds, Is.EqualTo(PixelRect.FromRect(requestedRegion, 1).ToRect(1)));
            Assert.That(rasterization.Bitmap, Is.Not.Null);
        });
    }

    [Test]
    public void TypedGeometryShaderAndTargetScope_ReceiveTheCroppedRuntimeRequirement()
    {
        var declaredBounds = new Rect(10, 20, 12, 8);
        var requestedRegion = new Rect(12, 22, 4, 3);
        using var node = new TypedValueRoiNode(declaredBounds);
        using var renderer = new RenderNodeRenderer(node, new RenderNodeRenderRequest
        {
            Intent = RenderIntent.Preview,
            TargetDomain = new Rect(0, 0, 40, 40),
            RequestedRegion = requestedRegion,
            OutputScale = 2,
            MaxWorkingScale = 4,
            CacheOptions = Beutl.Graphics.Rendering.Cache.RenderCacheOptions.Disabled,
        }, new CpuRenderTargetFactory());

        RenderNodeMeasurement measurement = renderer.Measure();
        Assert.That(node.TotalCallbackCount, Is.Zero);
        Assert.That(measurement.OutputBounds, Is.EqualTo(declaredBounds));

        using RenderNodeRasterization rasterization = renderer.Rasterize();
        PixelRect expectedDeviceBounds = PixelRect.FromRect(requestedRegion, 2);

        Assert.Multiple(() =>
        {
            Assert.That(node.GeometryOutputBounds, Is.EqualTo(declaredBounds));
            Assert.That(node.GeometryRequiredRegion, Is.EqualTo(requestedRegion));
            Assert.That(node.GeometryDeviceBounds, Is.EqualTo(expectedDeviceBounds));
            Assert.That(node.GeometryCanvasBounds, Is.EqualTo(requestedRegion));
            Assert.That(node.ShaderInputBounds, Is.EqualTo(requestedRegion));
            Assert.That(node.ShaderOutputBounds, Is.EqualTo(declaredBounds));
            Assert.That(node.ShaderRequiredRegion, Is.EqualTo(requestedRegion));
            Assert.That(node.ShaderDeviceBounds, Is.EqualTo(expectedDeviceBounds));
            Assert.That(node.TargetScopeOutputBounds, Is.EqualTo(declaredBounds));
            Assert.That(node.TargetScopeRequiredRegion, Is.EqualTo(requestedRegion));
            Assert.That(node.TargetScopeCanvasBounds, Is.EqualTo(requestedRegion));
            Assert.That(node.TargetScopeCanvasDeviceBounds, Is.EqualTo(expectedDeviceBounds));
            Assert.That(rasterization.Bounds, Is.EqualTo(requestedRegion));
            Assert.That(rasterization.Bitmap, Is.Not.Null);
        });
    }

    [Test]
    public void TargetReadback_ExpandsThePrecedingSnapshotAndCanvasToItsDeclaredReadRegion()
    {
        var declaredBounds = new Rect(10, 20, 12, 8);
        var requestedRegion = new Rect(12, 22, 4, 3);
        using var node = new TargetReadbackRoiNode(declaredBounds);
        using var renderer = new RenderNodeRenderer(node, new RenderNodeRenderRequest
        {
            Intent = RenderIntent.Preview,
            TargetDomain = new Rect(0, 0, 40, 40),
            RequestedRegion = requestedRegion,
            OutputScale = 2,
            MaxWorkingScale = 4,
            CacheOptions = Beutl.Graphics.Rendering.Cache.RenderCacheOptions.Disabled,
        }, new CpuRenderTargetFactory());

        RenderNodeMeasurement measurement = renderer.Measure();
        Assert.That(node.CallbackCount, Is.Zero);
        Assert.That(measurement.OutputBounds, Is.EqualTo(declaredBounds));

        using RenderNodeRasterization rasterization = renderer.Rasterize();
        PixelRect expectedDeviceBounds = PixelRect.FromRect(declaredBounds, 2);

        Assert.Multiple(() =>
        {
            Assert.That(node.CallbackCount, Is.EqualTo(1));
            Assert.That(node.SourceRequiredRegion, Is.EqualTo(declaredBounds));
            Assert.That(node.AffectedBounds, Is.EqualTo(declaredBounds));
            Assert.That(node.RequiredRegion, Is.EqualTo(declaredBounds));
            Assert.That(node.CanvasBounds, Is.EqualTo(declaredBounds));
            Assert.That(node.CanvasDeviceBounds, Is.EqualTo(expectedDeviceBounds));
            Assert.That(node.SnapshotSize, Is.EqualTo(expectedDeviceBounds.Size));
            Assert.That(node.SnapshotOpaquePixelCount,
                Is.EqualTo(expectedDeviceBounds.Width * expectedDeviceBounds.Height));
            Assert.That(node.SnapshotCornerAlpha, Is.GreaterThan(0.99f),
                "the target-read apron must contain the preceding target pixels, not only an expanded allocation");
            Assert.That(rasterization.Bounds, Is.EqualTo(requestedRegion));
            Assert.That(rasterization.Bitmap, Is.Not.Null);
        });
    }

    [Test]
    public void RenderWithTargetReadApron_CommitsOnlyTheRequestedRegionToTheBorrowedTarget()
    {
        var declaredBounds = new Rect(10, 20, 12, 8);
        var requestedRegion = new Rect(12, 22, 4, 3);
        using var node = new TargetReadbackRoiNode(declaredBounds);
        using var renderer = new RenderNodeRenderer(node, new RenderNodeRenderRequest
        {
            Intent = RenderIntent.Preview,
            RequestedRegion = requestedRegion,
            CacheOptions = Beutl.Graphics.Rendering.Cache.RenderCacheOptions.Disabled,
        }, new CpuRenderTargetFactory());
        using var target = new CpuRenderTarget(80, 80);
        using var canvas = new ImmediateCanvas(
            target,
            RenderIntent.Preview,
            density: 2,
            logicalSize: new Size(40, 40));
        canvas.Clear(Colors.Red);

        renderer.Render(canvas);
        using Bitmap completed = target.Snapshot();
        (float outsideRed, float outsideBlue) = ImageMetrics.RedBlueAt(completed, 21, 41);
        (float insideRed, float insideBlue) = ImageMetrics.RedBlueAt(completed, 26, 46);

        Assert.Multiple(() =>
        {
            Assert.That(node.SourceRequiredRegion, Is.EqualTo(declaredBounds));
            Assert.That(node.SnapshotCornerBlue, Is.GreaterThan(node.SnapshotCornerRed),
                "the readback apron must observe the preceding blue graph output, not the borrowed red target");
            Assert.That(outsideRed, Is.GreaterThan(outsideBlue),
                "pixels outside the final commit crop must retain the borrowed target content");
            Assert.That(insideBlue, Is.GreaterThan(insideRed),
                "pixels inside the final commit crop must receive the completed graph output");
        });
    }

    [Test]
    public void ExpandedExecution_RejectsAnActiveCanvasSaveLayerBeforeCopyingStalePixels()
    {
        var declaredBounds = new Rect(10, 20, 12, 8);
        var requestedRegion = new Rect(12, 22, 4, 3);
        using var node = new TargetReadbackRoiNode(declaredBounds);
        using var renderer = new RenderNodeRenderer(node, new RenderNodeRenderRequest
        {
            Intent = RenderIntent.Preview,
            RequestedRegion = requestedRegion,
            CacheOptions = Beutl.Graphics.Rendering.Cache.RenderCacheOptions.Disabled,
        }, new CpuRenderTargetFactory());
        using var target = new CpuRenderTarget(80, 80);
        using var canvas = new ImmediateCanvas(
            target,
            RenderIntent.Preview,
            density: 2,
            logicalSize: new Size(40, 40));
        using var opacity = canvas.PushOpacity(0.5f);

        InvalidOperationException? failure = Assert.Throws<InvalidOperationException>(
            () => renderer.Render(canvas));

        Assert.Multiple(() =>
        {
            Assert.That(failure!.Message, Does.Contain("SaveLayer scope is active"));
            Assert.That(node.CallbackCount, Is.Zero,
                "the request must fail before it copies or executes against a stale root-surface snapshot");
        });
    }

    [Test]
    public void ExpandedClipAndBlur_MatchesNonExpandedExecutionPixels()
    {
        var clip = new Rect(20, 12, 24, 28);
        using Bitmap nonExpanded = RenderClipBlur(requestedRegion: null, clip);
        using Bitmap expanded = RenderClipBlur(clip, clip);

        Assert.That(
            expanded.GetPixelSpan().ToArray(),
            Is.EqualTo(nonExpanded.GetPixelSpan().ToArray()),
            "Expanded target-reading execution must copy the full destination before clipping subsequent draws.");
    }

    [Test]
    public void ExpandedExecution_UsesTheBoundingBoxOfANonRectangularDestinationClip()
    {
        var requestedRegion = new Rect(0, 0, 32, 24);
        using var node = new ClipBlurTargetNode(s_domain);
        using var renderer = CreateClipBlurRenderer(node, requestedRegion);
        using var target = new CpuRenderTarget((int)s_domain.Width, (int)s_domain.Height);
        using var canvas = new ImmediateCanvas(target, RenderIntent.Preview, logicalSize: s_domain.Size);
        canvas.Clear(Colors.OrangeRed);
        var ellipse = new EllipseGeometry
        {
            Width = { Value = requestedRegion.Width },
            Height = { Value = requestedRegion.Height },
        };
        using Geometry.Resource geometry = ellipse.ToResource(new CompositionContext(MediaTime.Zero) { Fonts = TestFonts.Manager });
        using var clip = canvas.PushClip(geometry);

        Assert.That(() => renderer.Render(canvas), Throws.Nothing);
        using Bitmap completed = target.Snapshot();
        (float insideRed, float insideBlue) = ImageMetrics.RedBlueAt(completed, 16, 12);
        (float outsideRed, float outsideBlue) = ImageMetrics.RedBlueAt(completed, 48, 32);

        Assert.Multiple(() =>
        {
            Assert.That(node.CallbackCount, Is.EqualTo(1));
            Assert.That(insideBlue, Is.GreaterThan(insideRed),
                "the expanded target-reading effect must execute inside the ellipse");
            Assert.That(outsideRed, Is.GreaterThan(outsideBlue),
                "pixels outside the non-rectangular clip's bounding box must remain untouched");
        });
    }

    [Test]
    public void ExpandedExecution_RestoresTheClipBeforeReturningThePooledTarget()
    {
        var requestedRegion = new Rect(20, 12, 24, 28);
        using var node = new ClipBlurTargetNode(s_domain);
        using var renderer = CreateClipBlurRenderer(node, requestedRegion);
        using var target = new CpuRenderTarget((int)s_domain.Width, (int)s_domain.Height);
        using var canvas = new ImmediateCanvas(target, RenderIntent.Preview, logicalSize: s_domain.Size);
        canvas.Clear(Colors.OrangeRed);

        using (canvas.PushClip(requestedRegion))
        {
            Assert.That(() => renderer.Render(canvas), Throws.Nothing);
        }

        Assert.That(() => renderer.Render(canvas), Throws.Nothing,
            "the second expanded render must be able to reuse the first render's exact-size pooled target");
        Assert.That(node.CallbackCount, Is.EqualTo(2));
    }

    private static Bitmap RenderClipBlur(Rect? requestedRegion, Rect clip)
    {
        using var node = new ClipBlurTargetNode(s_domain);
        using var renderer = CreateClipBlurRenderer(node, requestedRegion);
        using var target = new CpuRenderTarget((int)s_domain.Width, (int)s_domain.Height);
        using var canvas = new ImmediateCanvas(target, RenderIntent.Preview, logicalSize: s_domain.Size);
        canvas.Clear(Colors.OrangeRed);
        using (canvas.PushClip(clip))
        {
            renderer.Render(canvas);
        }

        return target.Snapshot();
    }

    private static RenderNodeRenderer CreateClipBlurRenderer(RenderNode node, Rect? requestedRegion)
        => new(node, new RenderNodeRenderRequest
        {
            Intent = RenderIntent.Preview,
            RequestedRegion = requestedRegion,
            CacheOptions = Beutl.Graphics.Rendering.Cache.RenderCacheOptions.Disabled,
        }, new CpuRenderTargetFactory());

    [TestCase(CaptureContainer.FiniteLayer)]
    [TestCase(CaptureContainer.TargetLayerScope)]
    public void DeclaredTargetCaptureResamplesWhileBackdropLateBindsToDenserScopeAndCacheIdentity(
        CaptureContainer container)
    {
        using var node = new CaptureDensityNode(container);

        RenderFragmentOutputIdentity declaredAtOne = RecordCaptureIdentity(node, outputScale: 1, builtIn: false);
        RenderFragmentOutputIdentity declaredAtTwo = RecordCaptureIdentity(node, outputScale: 2, builtIn: false);
        RenderFragmentOutputIdentity backdropIdentity = RecordCaptureIdentity(node, outputScale: 1, builtIn: true);

        using var renderer = new RenderNodeRenderer(node, new RenderNodeRenderRequest
        {
            Intent = RenderIntent.Preview,
            TargetDomain = s_domain,
            OutputScale = 1,
            MaxWorkingScale = 2,
            CacheOptions = Beutl.Graphics.Rendering.Cache.RenderCacheOptions.Disabled,
        }, new CpuRenderTargetFactory());
        using RenderNodeRasterization rasterization = renderer.Rasterize();

        Assert.Multiple(() =>
        {
            Assert.That(node.PublicCaptureInputDensity, Is.EqualTo(1),
                "a public capture uses its no-input, output-derived declared density");
            Assert.That(node.BuiltInCaptureInputDensity, Is.EqualTo(2),
                "the engine backdrop must bind to the actual denser owning target");
            Assert.That(node.CommittedBackdropDensity, Is.EqualTo(2));
            Assert.That(declaredAtOne, Is.Not.EqualTo(declaredAtTwo),
                "declared capture density must participate in the output-cache identity");
            Assert.That(declaredAtOne, Is.Not.EqualTo(backdropIdentity),
                "a late-bound backdrop is request-local and cannot alias a public declared-density capture");
            Assert.That(rasterization.Bitmap, Is.Not.Null);
        });
    }

    [Test]
    public void AntialiasedThinStroke_CurrentPixelBoundaryPreservesEdgeCoverage()
    {
        VulkanTestEnvironment.EnsureAvailable();
        VulkanTestEnvironment.InvokeOnRenderThread(() =>
        {
            using var node = new ThinStrokeShaderNode();
            GpuPassFusionParityResult result = GpuPassFusionSameProcessParityHarness.AssertParity(
                mode => RenderThinStroke(node, mode),
                new PixelRect(18, 16, 156, 76));

            Assert.Multiple(() =>
            {
                Assert.That(result.AaEdge, Is.Not.Null);
                Assert.That(result.AaEdge!.Value.EdgeBandMeanError,
                    Is.LessThanOrEqualTo(GpuPassFusionSameProcessParityHarness.MaximumAaEdgeMeanError));
                Assert.That(result.AaEdge.Value.MaximumError.Maximum,
                    Is.LessThanOrEqualTo(GpuPassFusionSameProcessParityHarness.MaximumAaEdgeChannelError));
                using Bitmap shaderFree = RenderThinStroke(node.SourceWithoutShader, FusionMode.Disabled);
                using Bitmap shaderApplied = RenderThinStroke(node, FusionMode.Disabled);
                Assert.That(
                    ImageMetrics.FirstNonFinite(("shader-free", shaderFree), ("shader-applied", shaderApplied)),
                    Is.Null,
                    "thin-stroke control and shader-applied outputs must be finite RGBA16F.");

                // A CurrentPixel stage runs after coverage resolution, so the applied image must equal the
                // control image put through color * color.a. Running the stage before antialiasing instead
                // would yield (c * c.a) * coverage rather than (c * coverage) * (c.a * coverage), which differs
                // on exactly the partially covered edge pixels this test exists to guard.
                using Bitmap expected = MultiplyByOwnAlpha(shaderFree);
                RgbaMaximumError deviation =
                    ImageMetrics.MaximumAbsoluteErrorPerChannel(expected, shaderApplied);
                RgbaMaximumError change =
                    ImageMetrics.MaximumAbsoluteErrorPerChannel(shaderFree, shaderApplied);
                TestContext.WriteLine(
                    $"[color*alpha] oracle deviation={deviation.Maximum:F6} change={change.Maximum:F6} "
                    + $"changeAlpha={change.Alpha:F6}");

                // A whole-region mean cannot serve here: the stroke covers ~2% of the probe region, so even a
                // total change of every covered pixel stays under the harness parity ceiling.
                Assert.That(
                    deviation.Maximum,
                    Is.LessThanOrEqualTo(MaximumSelfAlphaProductDeviation),
                    "the CurrentPixel stage must apply color * color.a to coverage-resolved pixels.");
                Assert.That(
                    change.Maximum,
                    Is.GreaterThanOrEqualTo(MinimumSelfAlphaProductChange),
                    "the color*alpha CurrentPixel shader must actually change the thin-stroke image.");
            });
        });
    }

    private static RenderFragmentOutputIdentity RecordCaptureIdentity(
        RenderNode root,
        float outputScale,
        bool builtIn)
    {
        using var owner = new RenderRequestOwner();
        using var request = new RenderRequest(new RenderRequestOptions(
            RenderIntent.Preview,
            RenderRequestPurpose.Frame,
            targetDomain: s_domain,
            outputScale: outputScale,
            maxWorkingScale: 2,
            owner: owner));
        RecordedRenderGraph graph = new RenderRequestRecorder(request).Record(root);
        RenderFragmentReference reference = graph.Fragments
            .Single(item => item.Kind == (builtIn
                ? RenderFragmentKind.BuiltInBackdropCapture
                : RenderFragmentKind.TargetCapture));
        return RenderFragmentOutputIdentity.Create(reference, request.Id);
    }

