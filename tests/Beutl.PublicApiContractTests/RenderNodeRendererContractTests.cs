using Beutl.Graphics;
using Beutl.Graphics.Rendering;
using Beutl.Graphics.Rendering.Cache;
using Beutl.Media;
using SkiaSharp;

namespace Beutl.PublicApiContractTests;

[TestFixture]
public sealed class RenderNodeRendererContractTests
{
    [Test]
    public void RenderNodeCache_IsNotExposedToExternalAuthors()
    {
        Assert.That(
            typeof(RenderNode).Assembly.GetExportedTypes()
                .Any(static type => type.FullName == "Beutl.Graphics.Rendering.Cache.RenderNodeCache"),
            Is.False);
    }

    [TestCase(float.NaN, 1f)]
    [TestCase(0f, 1f)]
    [TestCase(-2f, 1f)]
    [TestCase(float.PositiveInfinity, 1f)]
    [TestCase(2.5f, 2.5f)]
    public void DefaultRequest_IsCopiedAndSanitizesOutputScale(float authored, float expected)
    {
        using var root = new DelegateNode(static _ => { });
        var supplied = new RenderNodeRenderRequest
        {
            Intent = RenderIntent.Delivery,
            OutputScale = authored,
            MaxWorkingScale = 3,
            CacheOptions = Beutl.Graphics.Rendering.Cache.RenderCacheOptions.Disabled,
            Purpose = RenderRequestPurpose.Frame,
        };
        using var renderer = new RenderNodeRenderer(root, supplied);

        Assert.Multiple(() =>
        {
            Assert.That(renderer.Root, Is.SameAs(root));
            Assert.That(renderer.DefaultRequest, Is.Not.SameAs(supplied));
            Assert.That(renderer.DefaultRequest.Intent, Is.EqualTo(RenderIntent.Delivery));
            Assert.That(renderer.DefaultRequest.OutputScale, Is.EqualTo(expected));
            Assert.That(renderer.DefaultRequest.MaxWorkingScale, Is.EqualTo(3));
            Assert.That(renderer.DefaultRequest.CacheOptions, Is.EqualTo(RenderCacheOptions.Disabled));
            Assert.That(renderer.DefaultRequest.Purpose, Is.EqualTo(RenderRequestPurpose.Frame));
        });
    }

    [Test]
    public void DefaultRequest_SanitizesMaxWorkingScaleAndRejectsInvalidRectangles()
    {
        using var root = new DelegateNode(static _ => { });
        foreach (float invalid in new[] { float.NaN, 0, -1, float.NegativeInfinity })
        {
            using var renderer = new RenderNodeRenderer(
                root,
                new RenderNodeRenderRequest
                {
                    Intent = RenderIntent.Preview,
                    MaxWorkingScale = invalid,
                });
            Assert.That(renderer.DefaultRequest.MaxWorkingScale, Is.EqualTo(float.PositiveInfinity));
        }

        using (var renderer = new RenderNodeRenderer(
                   root,
                   new RenderNodeRenderRequest
                   {
                       Intent = RenderIntent.Preview,
                       MaxWorkingScale = float.PositiveInfinity,
                   }))
        {
            Assert.That(renderer.DefaultRequest.MaxWorkingScale, Is.EqualTo(float.PositiveInfinity));
        }

        Assert.Multiple(() =>
        {
            Assert.That(
                () => new RenderNodeRenderer(
                    root,
                    new RenderNodeRenderRequest
                    {
                        Intent = RenderIntent.Preview,
                        TargetDomain = Rect.Empty,
                    }),
                Throws.TypeOf<ArgumentException>());
            Assert.That(
                () => new RenderNodeRenderer(
                    root,
                    new RenderNodeRenderRequest
                    {
                        Intent = RenderIntent.Preview,
                        TargetDomain = new Rect(float.NaN, 0, 1, 1),
                    }),
                Throws.TypeOf<ArgumentException>());
            Assert.That(
                () => new RenderNodeRenderer(
                    root,
                    new RenderNodeRenderRequest
                    {
                        Intent = RenderIntent.Preview,
                        RequestedRegion = new Rect(0, 0, float.PositiveInfinity, 1),
                    }),
                Throws.TypeOf<ArgumentException>());
            Assert.That(
                () => new RenderNodeRenderer(
                    root,
                    new RenderNodeRenderRequest
                    {
                        Intent = (RenderIntent)12345,
                    }),
                Throws.TypeOf<ArgumentOutOfRangeException>());
            Assert.That(
                () => new RenderNodeRenderer(
                    root,
                    new RenderNodeRenderRequest
                    {
                        Intent = RenderIntent.Preview,
                        Purpose = (RenderRequestPurpose)12345,
                    }),
                Throws.TypeOf<ArgumentOutOfRangeException>());
        });
    }

    [Test]
    public void Rasterize_PropagatesThePublicRequestPurpose()
    {
        var bounds = new Rect(0, 0, 4, 3);
        RenderRequestPurpose observedPurpose = default;
        using var root = new DelegateNode(context =>
        {
            RenderFragmentHandle source = context.OpaqueSource(ExecutingSource(
                bounds,
                session => observedPurpose = session.Purpose));
            context.Publish(source);
        });
        using var renderer = new RenderNodeRenderer(
            root,
            new RenderNodeRenderRequest
            {
                Intent = RenderIntent.Preview,
                CacheOptions = Beutl.Graphics.Rendering.Cache.RenderCacheOptions.Disabled
            });

        using RenderNodeRasterization rasterization = renderer.Rasterize(
            renderer.DefaultRequest with { Purpose = RenderRequestPurpose.Frame });

        Assert.Multiple(() =>
        {
            Assert.That(rasterization.IsEmpty, Is.False);
            Assert.That(observedPurpose, Is.EqualTo(RenderRequestPurpose.Frame));
            Assert.That(renderer.DefaultRequest.Purpose, Is.EqualTo(RenderRequestPurpose.Auxiliary));
        });
    }

    [TestCase(RenderRequestPurpose.Bounds)]
    [TestCase(RenderRequestPurpose.HitTest)]
    public void Rasterize_RejectsMetadataOnlyRequestPurposes(RenderRequestPurpose purpose)
    {
        using var root = new DelegateNode(static _ => { });
        using var renderer = new RenderNodeRenderer(
            root,
            new RenderNodeRenderRequest { Intent = RenderIntent.Preview });

        Assert.That(
            () => renderer.Rasterize(new RenderNodeRenderRequest
            {
                Intent = RenderIntent.Preview,
                Purpose = purpose
            }),
            Throws.TypeOf<ArgumentOutOfRangeException>()
                .With.Property("ParamName").EqualTo("purpose"));
    }

    [Test]
    public void Operations_AcceptCompletePerCallRequestsOnOnePersistentRenderer()
    {
        var factory = new TrackingTargetFactory(static size => new CpuRenderTarget(size));
        using DelegateNode root = SourceNode(new Rect(0, 0, 8, 6));
        using var renderer = new RenderNodeRenderer(root, new RenderNodeRenderRequest
        {
            Intent = RenderIntent.Preview,
            CacheOptions = Beutl.Graphics.Rendering.Cache.RenderCacheOptions.Disabled
        }, factory);
        RenderNodeRenderRequest leftRequest = renderer.DefaultRequest with
        {
            RequestedRegion = new Rect(0, 0, 4, 6),
            OutputScale = 1,
        };
        RenderNodeRenderRequest rightRequest = renderer.DefaultRequest with
        {
            RequestedRegion = new Rect(4, 0, 4, 6),
            OutputScale = 2,
        };

        using RenderNodeRasterization left = renderer.Rasterize(leftRequest);
        using RenderNodeRasterization right = renderer.Rasterize(rightRequest);

        Assert.Multiple(() =>
        {
            Assert.That(left.Bounds, Is.EqualTo(new Rect(0, 0, 4, 6)));
            Assert.That(left.OutputScale, Is.EqualTo(1));
            Assert.That(left.Bitmap, Is.Not.Null);
            Assert.That((left.Bitmap!.Width, left.Bitmap.Height), Is.EqualTo((4, 6)));
            Assert.That(right.Bounds, Is.EqualTo(new Rect(4, 0, 4, 6)));
            Assert.That(right.OutputScale, Is.EqualTo(2));
            Assert.That(right.Bitmap, Is.Not.Null);
            Assert.That((right.Bitmap!.Width, right.Bitmap.Height), Is.EqualTo((8, 12)));
            Assert.That(renderer.DefaultRequest.RequestedRegion, Is.Null);
            Assert.That(renderer.DefaultRequest.OutputScale, Is.EqualTo(1));
            Assert.That(renderer.IsDisposed, Is.False);
        });
    }

    [Test]
    public void MeasureHitTestAndRender_UseMetadataOrDestinationStateAsRequired()
    {
        var bounds = new Rect(3, 4, 8, 6);
        var requested = new Rect(4, 5, 3, 2);
        int executions = 0;
        float executionOutputScale = 0;
        float executionMaxWorkingScale = 0;
        RenderRequestPurpose executionPurpose = default;
        RenderIntent executionIntent = default;
        var factory = new TrackingTargetFactory(static size => new CpuRenderTarget(size));

        using var root = new DelegateNode(context =>
        {
            RenderFragmentHandle source = context.OpaqueSource(
                ExecutingSource(
                    bounds,
                    session =>
                    {
                        executions++;
                        executionOutputScale = session.OutputScale;
                        executionMaxWorkingScale = session.MaxWorkingScale;
                        executionPurpose = session.Purpose;
                        executionIntent = session.Intent;
                    }));
            context.Publish(source);
        });
        using var renderer = new RenderNodeRenderer(root, new RenderNodeRenderRequest
        {
            Intent = RenderIntent.Delivery,
            RequestedRegion = requested,
            OutputScale = 8,
            MaxWorkingScale = 3,
            CacheOptions = Beutl.Graphics.Rendering.Cache.RenderCacheOptions.Disabled,
        }, factory);

        RenderNodeMeasurement measurement = renderer.Measure();
        bool hitInside = renderer.HitTest(new Point(5, 6));
        bool hitOutsideRequested = renderer.HitTest(new Point(3.5f, 4.5f));

        Assert.Multiple(() =>
        {
            Assert.That(executions, Is.Zero, "Measure and HitTest are metadata-only requests.");
            Assert.That(measurement.OutputBounds, Is.EqualTo(bounds));
            Assert.That(measurement.QueryBounds, Is.EqualTo(bounds));
            Assert.That(measurement.ValueCardinality, Is.EqualTo(RenderValueCardinality.Single));
            Assert.That(measurement.HasFragments, Is.True);
            Assert.That(measurement.HasContributingValues, Is.True);
            Assert.That(measurement.HasTargetEffects, Is.False);
            Assert.That(hitInside, Is.True);
            Assert.That(hitOutsideRequested, Is.False);
        });

        using var destinationTarget = new CpuRenderTarget(new PixelSize(40, 30));
        using var destination = new ImmediateCanvas(
            destinationTarget,
            RenderIntent.Preview,
            density: 2,
            maxWorkingScale: 1.5f,
            logicalSize: new Size(20, 15));
        destination.Opacity = 0.4f;
        destination.BlendMode = BlendMode.Multiply;
        using (destination.PushTransform(Matrix.CreateTranslation(2, 1)))
        using (destination.PushClip(new Rect(0, 0, 12, 10)))
        {
            Matrix transform = destination.Transform;
            renderer.Render(destination);

            Assert.Multiple(() =>
            {
                Assert.That(destination.Transform, Is.EqualTo(transform));
                Assert.That(destination.Opacity, Is.EqualTo(0.4f));
                Assert.That(destination.BlendMode, Is.EqualTo(BlendMode.Multiply));
            });
        }

        Assert.Multiple(() =>
        {
            Assert.That(executions, Is.EqualTo(1));
            Assert.That(
                executionOutputScale,
                Is.EqualTo(2),
                "Render uses the destination density, not DefaultRequest.OutputScale.");
            Assert.That(executionMaxWorkingScale, Is.EqualTo(1.5f));
            Assert.That(executionPurpose, Is.EqualTo(RenderRequestPurpose.Auxiliary));
            Assert.That(executionIntent, Is.EqualTo(RenderIntent.Delivery));
            Assert.That(destination.IsDisposed, Is.False);
            Assert.That(destinationTarget.IsDisposed, Is.False);
            Assert.That(factory.Allocations, Is.Not.Empty);
            Assert.That(factory.Allocations, Has.All.Matches<RenderTargetAllocationDescriptor>(allocation =>
                allocation.PixelFormat == RenderTargetPixelFormat.LinearPremultipliedRgba16Float
                && allocation.GraphicsContext is null
                && allocation.GraphicsContextHandle == 0
                && allocation.GraphicsBackend is null));
        });
    }

    [Test]
    public void Render_InverseMapsTranslatedDestinationViewportAndIgnoresDefaultRequestTargetDomain()
    {
        AssertRenderedTargetDomain(
            Matrix.CreateTranslation(10, 5),
            new Rect(-10, -5, 40, 30));
    }

    [Test]
    public void Render_InverseMapsScaledDestinationViewportAndIgnoresDefaultRequestTargetDomain()
    {
        AssertRenderedTargetDomain(
            Matrix.CreateScale(2, 3),
            new Rect(0, 0, 20, 10));
    }

    [Test]
    public void Render_ConservativelyInverseMapsRotatedDestinationViewportAndIgnoresDefaultRequestTargetDomain()
    {
        AssertRenderedTargetDomain(
            Matrix.CreateRotation(MathF.PI / 2),
            new Rect(0, -40, 30, 40));
    }

    [Test]
    public void Render_InverseMapsTheLogicalViewportAtTheActiveDestinationDensity()
    {
        AssertRenderedTargetDomain(
            Matrix.CreateTranslation(10, 5),
            new Rect(-10, -5, 35, 25),
            new PixelSize(80, 60),
            density: 2,
            logicalSize: new Size(35, 25));
    }

    [Test]
    public void Render_SingularDestinationTransformIsASuccessfulNoOp()
    {
        var bounds = new Rect(0, 0, 10, 10);
        int recordings = 0;
        int executions = 0;
        var factory = new TrackingTargetFactory(static size => new CpuRenderTarget(size));
        using var root = new DelegateNode(context =>
        {
            recordings++;
            RenderFragmentHandle source = context.OpaqueSource(
                ExecutingSource(bounds, _ => executions++));
            context.Publish(source);
        });
        using var renderer = new RenderNodeRenderer(root, new RenderNodeRenderRequest
        {
            Intent = RenderIntent.Preview,
            CacheOptions = Beutl.Graphics.Rendering.Cache.RenderCacheOptions.Disabled,
        }, factory);
        using var target = new CpuRenderTarget(new PixelSize(20, 20));
        using var destination = new ImmediateCanvas(target, RenderIntent.Preview);

        using (destination.PushTransform(Matrix.CreateScale(0, 1)))
        {
            Matrix transform = destination.Transform;
            Assert.That(() => renderer.Render(destination), Throws.Nothing);
            Assert.That(destination.Transform, Is.EqualTo(transform));
        }

        Assert.Multiple(() =>
        {
            Assert.That(recordings, Is.EqualTo(1));
            Assert.That(executions, Is.Zero);
            Assert.That(factory.Requests, Is.Empty);
            Assert.That(destination.IsDisposed, Is.False);
            Assert.That(target.IsDisposed, Is.False);
        });
    }

    [Test]
    public void Render_SingularDestinationTransformRejectsAFullTargetAccess()
    {
        int executions = 0;
        var factory = new TrackingTargetFactory(static size => new CpuRenderTarget(size));
        using var root = new DelegateNode(context =>
        {
            RenderFragmentHandle command = context.TargetCommand(
                [],
                RenderDescriptionFactory.TargetCommand(
                    _ => executions++,
                    TargetRegion.Full,
                    Rect.Empty,
                    RenderHitTestContract.None));
            context.Publish(command);
        });
        using var renderer = new RenderNodeRenderer(root, new RenderNodeRenderRequest
        {
            Intent = RenderIntent.Preview,
            CacheOptions = Beutl.Graphics.Rendering.Cache.RenderCacheOptions.Disabled,
        }, factory);
        using var target = new CpuRenderTarget(new PixelSize(20, 20));
        using var destination = new ImmediateCanvas(target, RenderIntent.Preview);

        using (destination.PushTransform(Matrix.CreateScale(0, 1)))
        {
            Assert.That(
                () => renderer.Render(destination),
                Throws.TypeOf<RenderTargetDomainRequiredException>()
                    .With.Message.Contains("requires a finite owning target domain"));
        }

        Assert.Multiple(() =>
        {
            Assert.That(executions, Is.Zero);
            Assert.That(factory.Requests, Is.Empty);
            Assert.That(destination.IsDisposed, Is.False);
            Assert.That(target.IsDisposed, Is.False);
        });
    }

    [Test]
    public void Render_SingularDestinationTransformPreservesAnEmptyTargetCommand()
    {
        int executions = 0;
        var factory = new TrackingTargetFactory(static size => new CpuRenderTarget(size));
        using var root = new DelegateNode(context =>
        {
