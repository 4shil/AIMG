using Beutl.Graphics;
using Beutl.Graphics.Effects;
using Beutl.Graphics.Rendering;
using Beutl.Graphics.Rendering.Cache;
using Beutl.Graphics.Shaders;
using Beutl.Media;
using Beutl.UnitTests.Engine.Graphics.Backend;
using SkiaSharp;

namespace Beutl.UnitTests.Engine.Graphics.Rendering;

[NonParallelizable]
[TestFixture]
public sealed class RasterFootprintMetadataTests
{
    [Test]
    public void ExecutionInput_DrawsTheCompleteRasterFootprintWithoutChangingSemanticBounds()
    {
        const float density = 2;
        var bounds = new Rect(10.25f, 20.25f, 8, 6);
        PixelRect deviceBounds = PixelRect.FromRect(bounds, density);
        Rect rasterBounds = deviceBounds.ToRect(density);
        var token = new RenderExecutionSessionToken();
        using var inputTarget = new CpuRenderTarget(deviceBounds.Width, deviceBounds.Height);
        inputTarget.Value.Canvas.Clear(SKColors.White);
        using SKImage inputImage = inputTarget.Value.Snapshot();
        var input = new RenderExecutionInput(
            token,
            bounds,
            EffectiveScale.At(density),
            deviceBounds,
            rasterBounds,
            inputImage,
            createSnapshot: null);

        using var target = new CpuRenderTarget(deviceBounds.Width, deviceBounds.Height);
        target.Value.Canvas.Clear(SKColors.Transparent);
        var canvas = new RenderCallbackCanvas(
            token,
            density,
            bounds,
            deviceBounds,
            () => new ImmediateCanvas(target, RenderIntent.Preview, density, logicalSize: rasterBounds.Size),
            CallbackCanvasCapability.Draw);

        canvas.Use(input.Draw);
        using Bitmap rendered = target.Snapshot();

        Assert.Multiple(() =>
        {
            Assert.That(input.Placement.LogicalBounds, Is.EqualTo(bounds));
            Assert.That(input.Placement.DeviceBounds, Is.EqualTo(deviceBounds));
            Assert.That(input.Placement.RasterBounds, Is.EqualTo(rasterBounds));
            Assert.That(input.Placement.LogicalOrigin, Is.EqualTo(rasterBounds.Position));
            Assert.That(
                MeasureAlphaBounds(rendered),
                Is.EqualTo(new PixelRect(0, 0, deviceBounds.Width, deviceBounds.Height)));
        });

        token.Complete();
    }

    [Test]
    public void CallbackCanvas_UsesAnExplicitPhysicalFootprintForOriginAndClipping()
    {
        const float density = 2;
        var logicalBounds = new Rect(10.25f, 20.25f, 8, 6);
        PixelRect canonical = PixelRect.FromRect(logicalBounds, density);
        var deviceBounds = new PixelRect(
            canonical.X - 1,
            canonical.Y - 1,
            canonical.Width + 2,
            canonical.Height + 2);
        Rect rasterBounds = deviceBounds.ToRect(density);
        var token = new RenderExecutionSessionToken();
        using RenderTarget target = RenderTarget.CreateNull(deviceBounds.Width, deviceBounds.Height);
        var facade = new RenderCallbackCanvas(
            token,
            density,
            logicalBounds,
            deviceBounds,
            () => new ImmediateCanvas(target, RenderIntent.Preview, density, logicalSize: rasterBounds.Size),
            CallbackCanvasCapability.Draw);

        facade.Use(canvas =>
        {
            Assert.Multiple(() =>
            {
                Assert.That(facade.Placement.LogicalBounds, Is.EqualTo(logicalBounds));
                Assert.That(facade.Placement.DeviceBounds, Is.EqualTo(deviceBounds));
                Assert.That(facade.Placement.RasterBounds, Is.EqualTo(rasterBounds));
                Assert.That(facade.Placement.LogicalOrigin, Is.EqualTo(rasterBounds.Position));
                Assert.That(canvas.Transform.Transform(rasterBounds.Position), Is.EqualTo(default(Point)));
            });
        });

        token.Complete();
    }

    [Test]
    public void TargetAttachedCallback_DrawDeviceSpaceUsesTheBackingSurfaceOrigin()
    {
        var callbackBounds = new Rect(10, 12, 8, 6);
        var token = new RenderExecutionSessionToken();
        var inputBounds = new Rect(0, 0, 2, 2);
        PixelRect inputDeviceBounds = PixelRect.FromRect(inputBounds, 1);
        using var inputTarget = new CpuRenderTarget(inputDeviceBounds.Width, inputDeviceBounds.Height);
        inputTarget.Value.Canvas.Clear(SKColors.White);
        using SKImage inputImage = inputTarget.Value.Snapshot();
        var input = new RenderExecutionInput(
            token,
            inputBounds,
            EffectiveScale.At(1),
            inputDeviceBounds,
            inputDeviceBounds.ToRect(1),
            inputImage,
            createSnapshot: null);
        using var target = new CpuRenderTarget(64, 48);
        target.Value.Canvas.Clear(SKColors.Transparent);
        PixelRect callbackDeviceBounds = PixelRect.FromRect(callbackBounds, 1);
        var facade = new RenderCallbackCanvas(
            token,
            density: 1,
            callbackBounds,
            callbackDeviceBounds,
            () => new ImmediateCanvas(target, RenderIntent.Preview, logicalSize: new Size(64, 48)),
            CallbackCanvasCapability.TargetCommandRegion,
            mapLogicalOrigin: false);

        facade.Use(canvas => input.DrawDeviceSpace(canvas, new Point(14, 15)));
        using Bitmap rendered = target.Snapshot();

        Assert.That(MeasureAlphaBounds(rendered), Is.EqualTo(new PixelRect(14, 15, 2, 2)));
        token.Complete();
    }

    [Test]
    public void TargetAttachedCallback_ReportsTheAmbientTranslationDeviceGrid()
    {
        var callbackBounds = new Rect(10, 12, 8, 6);
        var expectedOffset = new Vector(0.25f, 0.75f);
        var token = new RenderExecutionSessionToken();
        using RenderTarget target = RenderTarget.CreateNull(64, 48);
        using var destination = new ImmediateCanvas(target, RenderIntent.Preview, logicalSize: new Size(64, 48));
        using (destination.PushTransform(Matrix.CreateTranslation(expectedOffset)))
        {
            RenderCallbackCanvas facade = RenderCallbackCanvas.CreateTargetAttached(
                token,
                callbackBounds,
                destination,
                CallbackCanvasCapability.TargetCommandRegion);

            Assert.Multiple(() =>
            {
                Assert.That(facade.Placement.DeviceGridOffset, Is.EqualTo(expectedOffset));
                Assert.That(
                    facade.Placement.RasterBounds,
                    Is.EqualTo(facade.Placement.DeviceBounds.ToRect(facade.Placement.Scale.Value).Translate(-expectedOffset)));
                Assert.That(facade.Placement.RasterBounds.Contains(callbackBounds), Is.True);
            });
        }

        token.Complete();
    }

    [Test]
    public void TargetAttachedCallback_AcceptsRoundingNoiseAcrossLargeDeviceTranslation()
    {
        var callbackBounds = new Rect(
            -0.025896728f,
            -3.2809492E-06f,
            150.05179f,
            110);
        var translation = new Vector(49.97410583f, 70);
        var token = new RenderExecutionSessionToken();
        using RenderTarget target = RenderTarget.CreateNull(256, 192);
        using var destination = new ImmediateCanvas(target, RenderIntent.Preview, logicalSize: new Size(256, 192));
        using (destination.PushTransform(Matrix.CreateTranslation(translation)))
        {
            RenderCallbackCanvas facade = RenderCallbackCanvas.CreateTargetAttached(
                token,
                callbackBounds,
                destination,
                CallbackCanvasCapability.TargetScope);

            Assert.Multiple(() =>
            {
                Assert.That(facade.Placement.Scale.Value, Is.EqualTo(1));
                Assert.That(facade.Placement.DeviceGridOffset, Is.EqualTo(translation));
                Assert.That(facade.Placement.DeviceBounds, Is.EqualTo(new PixelRect(49, 70, 151, 110)));
                Assert.That(facade.Placement.RasterBounds, Is.EqualTo(new Rect(-0.97410583f, 0, 151, 110)));
            });
        }

        token.Complete();
    }

    [TestCase(1.7f)]
    [TestCase(1.3333333f)]
    [TestCase(1.06f)]
    public void CallbackCanvas_AcceptsLargeCanonicalDeviceFootprints(float density)
    {
        var logicalBounds = new Rect(0, 0, 1920, 1080);
        PixelRect deviceBounds = PixelRect.FromRect(logicalBounds, density);
        Rect rasterBounds = deviceBounds.ToRect(density);
        var token = new RenderExecutionSessionToken();
        try
        {
            Assert.That(
                () => new RenderCallbackCanvas(
                    token,
                    density,
                    logicalBounds,
                    deviceBounds,
                    static () => throw new InvalidOperationException("The constructor must not open a canvas."),
                    CallbackCanvasCapability.Draw,
                    rasterBounds: rasterBounds),
                Throws.Nothing);
        }
        finally
        {
            token.Complete();
        }
    }

    [Test]
    public void DeviceBoundsValidation_RejectsOffByOneExtentAboveFloatPrecisionBoundary()
    {
        const int deviceExtent = 8_388_610;

        Assert.Multiple(() =>
        {
            Assert.That(
                DeviceBoundsValidation.MatchesExtent(deviceExtent, density: 1, deviceExtent),
                Is.True);
            Assert.That(
                DeviceBoundsValidation.MatchesExtent(deviceExtent + 1, density: 1, deviceExtent),
                Is.False,
                "An off-by-one backing extent must not be accepted when float ULPs exceed one pixel.");
        });
    }

    [Test]
    public void CallbackCanvas_RejectsAnOffByOneBackingExtent()
    {
        const float density = 1.7f;
        var logicalBounds = new Rect(0, 0, 1920, 1080);
        PixelRect canonical = PixelRect.FromRect(logicalBounds, density);
        Rect rasterBounds = canonical.ToRect(density);
        var mismatched = new PixelRect(
            canonical.X,
            canonical.Y,
            canonical.Width + 1,
            canonical.Height);
        var token = new RenderExecutionSessionToken();
        try
        {
            Assert.That(
                () => new RenderCallbackCanvas(
                    token,
                    density,
                    logicalBounds,
                    mismatched,
                    static () => throw new InvalidOperationException("The constructor must not open a canvas."),
                    CallbackCanvasCapability.Draw,
                    rasterBounds: rasterBounds),
                Throws.ArgumentException.With.Message.Contains("backing size"));
        }
        finally
        {
            token.Complete();
        }
    }

    [Test]
    public void RenderNodeRenderer_TargetScopeRendersAtScaleOnePointSeven()
    {
        const float density = 1.7f;
        var logicalBounds = new Rect(0, 0, 1920, 1080);
        using var root = new TransformRenderNode(Matrix.Identity, TransformOperator.Prepend);
        root.AddChild(new RectangleRenderNode(logicalBounds, Brushes.Resource.White, pen: null));
        using var target = new CpuRenderTarget(
            (int)Math.Ceiling(logicalBounds.Width * density),
            (int)Math.Ceiling(logicalBounds.Height * density));
        using var destination = new ImmediateCanvas(
            target,
            RenderIntent.Preview,
            density,
            logicalSize: logicalBounds.Size);
        using var renderer = new RenderNodeRenderer(root, new RenderNodeRenderRequest
        {
            Intent = RenderIntent.Preview,
            TargetDomain = logicalBounds,
            OutputScale = density,
            MaxWorkingScale = density,
            CacheOptions = Beutl.Graphics.Rendering.Cache.RenderCacheOptions.Disabled,
        });

        Assert.That(() => renderer.Render(destination), Throws.Nothing);
    }

    [Test]
    public void TargetAttachedTargetScope_ClipsTheRasterApronOnTheAmbientDeviceGrid()
    {
        VulkanTestEnvironment.EnsureAvailable();
        VulkanTestEnvironment.InvokeOnRenderThread(() =>
        {
            var callbackBounds = new Rect(10, 4, 4, 4);
            var gridOffset = new Vector(0.25f, 0.75f);
            var token = new RenderExecutionSessionToken();
            using RenderTarget target = RenderTarget.Create(32, 16)
                ?? throw new InvalidOperationException("RenderTarget.Create returned null.");
            using var destination = new ImmediateCanvas(target, RenderIntent.Preview, logicalSize: new Size(32, 16));
            destination.Clear();
            PixelRect expectedBounds;
            using (destination.PushTransform(Matrix.CreateTranslation(gridOffset)))
            {
                RenderCallbackCanvas facade = RenderCallbackCanvas.CreateTargetAttached(
                    token,
                    callbackBounds,
                    destination,
                    CallbackCanvasCapability.TargetScope);
                expectedBounds = RenderScaleUtilities.AddRasterApron(facade.Placement.DeviceBounds);
                using var paint = new SKPaint { Color = SKColors.White };
                var session = new TargetScopeSession(
                    callbackBounds,
                    RenderIntent.Preview,
                    RenderRequestPurpose.Frame,
                    facade,
                    [],
                    canvas => canvas.Canvas.DrawRect(SKRect.Create(32, 16), paint));

                facade.Use(_ => session.ReplayInput());
                session.ValidateCompletion();
            }

            token.Complete();
            using Bitmap bitmap = target.Snapshot();

            Assert.That(MeasureAlphaBounds(bitmap), Is.EqualTo(expectedBounds));
        });
    }

    [Test]
    public void CachedValue_PreservesThePhysicalFootprintIndependentlyOfSemanticBounds()
    {
        const float density = 2;
        var bounds = new Rect(10.25f, 20.25f, 8, 6);
        PixelRect canonical = PixelRect.FromRect(bounds, density);
        var deviceBounds = new PixelRect(
            canonical.Position,
            new PixelSize(canonical.Width + 1, canonical.Height + 2));
        using RenderTarget target = RenderTarget.CreateNull(deviceBounds.Width, deviceBounds.Height);
        var value = new RenderNodeCachedValue(
            target,
            bounds,
            EffectiveScale.At(density),
            deviceBounds);

        Assert.Multiple(() =>
        {
            Assert.That(value.Bounds, Is.EqualTo(bounds));
            Assert.That(value.CompleteBounds, Is.EqualTo(bounds));
            Assert.That(value.DeviceBounds, Is.EqualTo(deviceBounds));
        });
    }

    [Test]
    public void CachedValue_RejectsAPhysicalFootprintThatDoesNotContainSemanticBounds()
    {
        const float density = 2;
        var bounds = new Rect(10.25f, 20.25f, 8, 6);
        PixelRect canonical = PixelRect.FromRect(bounds, density);
        var shifted = new PixelRect(
            canonical.X + 1,
            canonical.Y,
            canonical.Width,
            canonical.Height);
        using RenderTarget target = RenderTarget.CreateNull(shifted.Width, shifted.Height);

        Assert.That(
            () => new RenderNodeCachedValue(target, bounds, EffectiveScale.At(density), shifted),
            Throws.ArgumentException.With.Property("ParamName").EqualTo("deviceBounds"));
    }

    [Test]
    public void EffectTarget_TranslatesRasterBoundsWithoutMutatingItsAllocationFootprint()
    {
        const float density = 2;
        var bounds = new Rect(10.25f, 20.25f, 8, 6);
        var deviceGridOffset = new Vector(0.25f, -0.125f);
        PixelRect deviceBounds = PixelRect.FromRect(bounds.Translate(deviceGridOffset), density);
        using RenderTarget renderTarget = RenderTarget.CreateNull(deviceBounds.Width, deviceBounds.Height);
        using var target = new EffectTarget(
            renderTarget,
            bounds,
            EffectiveScale.At(density),
            deviceBounds,
            deviceGridOffset);
