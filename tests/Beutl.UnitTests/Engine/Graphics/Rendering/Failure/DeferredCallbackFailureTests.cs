using Beutl.Graphics;
using Beutl.Graphics.Effects;
using Beutl.Graphics.Rendering;
using Beutl.Media;

using SkiaSharp;

namespace Beutl.UnitTests.Engine.Graphics.Rendering.Failure;

[TestFixture]
public sealed class DeferredCallbackFailureTests
{
    private static readonly Rect s_bounds = new(0, 0, 8, 8);

    [TestCase(GuardedCanvasViolation.AuthorDispose)]
    [TestCase(GuardedCanvasViolation.Snapshot)]
    [TestCase(GuardedCanvasViolation.NestedDraw)]
    [TestCase(GuardedCanvasViolation.SaveLayer)]
    [TestCase(GuardedCanvasViolation.OpacityLayer)]
    [TestCase(GuardedCanvasViolation.BlendLayer)]
    [TestCase(GuardedCanvasViolation.MaskLayer)]
    [TestCase(GuardedCanvasViolation.PaintLayer)]
    [TestCase(GuardedCanvasViolation.NativeTarget)]
    [TestCase(GuardedCanvasViolation.HiddenAllocation)]
    [TestCase(GuardedCanvasViolation.HiddenFlush)]
    public void GuardedCallbackCanvas_RejectsAuthorEscapeHatchesWithoutLeakingTargets(
        GuardedCanvasViolation violation)
    {
        using var node = new GuardedCanvasViolationNode(violation);
        var factory = new FailureTestTargetFactory();
        using var renderer = FailureTestSupport.CreateRenderer(node, factory, useRenderCache: false);

        Assert.That(() => renderer.Rasterize(), Throws.TypeOf<InvalidOperationException>());

        Assert.Multiple(() =>
        {
            Assert.That(node.CallbackEntries, Is.EqualTo(1));
            Assert.That(renderer.TargetPoolStatistics.LeasedTargets, Is.Zero);
            Assert.That(node.Cache.IsCached, Is.False);
            Assert.That(factory.Targets, Has.All.Matches<FailureTestRenderTarget>(target => target is { IsDisposed: false }));
        });
    }

    [TestCase(GeometryFailure.UndeclaredInputReadback)]
    [TestCase(GeometryFailure.DuplicateInputReadback)]
    [TestCase(GeometryFailure.Callback)]
    [TestCase(GeometryFailure.InvalidShrink)]
    [TestCase(GeometryFailure.SecondCanvasOpen)]
    [TestCase(GeometryFailure.UseAfterCanvasClose)]
    public void GeometryDeferredPhases_PreserveTheFirstFailureAndInvalidateTheSession(
        GeometryFailure failurePoint)
    {
        using var node = new GeometryFailureNode(failurePoint);
        using var renderer = FailureTestSupport.CreateRenderer(node, useRenderCache: false);

        Type expectedType = failurePoint switch
        {
            GeometryFailure.InvalidShrink => typeof(ArgumentException),
            GeometryFailure.UseAfterCanvasClose => typeof(ObjectDisposedException),
            _ => typeof(InvalidOperationException),
        };
        Assert.That(
            () => renderer.Rasterize(),
            failurePoint == GeometryFailure.Callback
                ? Throws.TypeOf(expectedType).And.Message.EqualTo("geometry-callback-primary")
                : Throws.TypeOf(expectedType));

        Assert.Multiple(() =>
        {
            Assert.That(node.CallbackEntries, Is.EqualTo(1));
            Assert.That(renderer.TargetPoolStatistics.LeasedTargets, Is.Zero);
            Assert.That(node.Cache.IsCached, Is.False);
            Assert.That(node.RetainedSession, Is.Not.Null);
            Assert.That(() => _ = node.RetainedSession!.OutputBounds, Throws.TypeOf<InvalidOperationException>());
        });
    }

    [Test]
    public void GeometryOutputAcquisitionFailure_HappensBeforeCallbackAndReturnsPriorTargets()
    {
        using var node = new GeometryFailureNode(GeometryFailure.Callback);
        var factory = new FailureTestTargetFactory(failAt: 2);
        using var renderer = FailureTestSupport.CreateRenderer(
            node, factory, useRenderCache: false, intent: RenderIntent.Delivery);

        InvalidOperationException? failure = Assert.Throws<RenderTargetAllocationException>(() => renderer.Rasterize());

        Assert.Multiple(() =>
        {
            Assert.That(failure!.Message, Does.Contain("could not allocate"));
            Assert.That(node.CallbackEntries, Is.Zero);
            Assert.That(factory.CreateCalls, Is.EqualTo(3));
            Assert.That(renderer.TargetPoolStatistics.LeasedTargets, Is.Zero);
            Assert.That(node.Cache.IsCached, Is.False);
        });
    }

    [Test]
    public void GeometryOutputAcquisitionFailure_DropsInPreviewWithoutEnteringTheCallback()
    {
        using var node = new GeometryFailureNode(GeometryFailure.Callback);
        var factory = new FailureTestTargetFactory(failAt: 2);
        using var renderer = FailureTestSupport.CreateRenderer(
            node, factory, useRenderCache: false);

        using RenderNodeRasterization rasterization = renderer.Rasterize();

        Assert.Multiple(() =>
        {
            Assert.That(node.CallbackEntries, Is.Zero);
            Assert.That(factory.CreateCalls, Is.EqualTo(3));
            Assert.That(renderer.TargetPoolStatistics.LeasedTargets, Is.Zero);
            Assert.That(node.Cache.IsCached, Is.False);
        });
    }

    [Test]
    public void CallbackCanvasOpenFailure_PreservesProviderExceptionAndKeepsTheFacadeOneShot()
    {
        var primary = new InvalidOperationException("callback-canvas-open-primary");
        var token = new RenderExecutionSessionToken();
        var canvas = new RenderCallbackCanvas(
            token,
            density: 1,
            s_bounds,
            PixelRect.FromRect(s_bounds, 1),
            () => throw primary,
            CallbackCanvasCapability.Draw);

        InvalidOperationException? failure = Assert.Throws<InvalidOperationException>(
            () => canvas.Use(static _ => { }));

        Assert.Multiple(() =>
        {
            Assert.That(failure, Is.SameAs(primary));
            Assert.That(() => canvas.Use(static _ => { }), Throws.TypeOf<InvalidOperationException>());
        });
        token.Complete();
        Assert.That(() => _ = canvas.Placement.LogicalBounds, Throws.TypeOf<InvalidOperationException>());
    }

    [Test]
    public void SessionCompletion_PreservesBodyFailureWhenAnActiveCanvasAlsoFailsCompletion()
    {
        var primary = new InvalidOperationException("session-body-primary");
        var token = new RenderExecutionSessionToken();
        using RenderTarget target = RenderTarget.CreateNull(8, 8);
        using var canvas = new ImmediateCanvas(target, RenderIntent.Preview, logicalSize: s_bounds.Size);
        token.EnterCanvas(canvas, facade: null);

        InvalidOperationException? failure = Assert.Throws<InvalidOperationException>(
            () => token.RunAndComplete(() => throw primary));

        Assert.Multiple(() =>
        {
            Assert.That(failure, Is.SameAs(primary));
            Assert.That(token.ThrowIfInactive, Throws.TypeOf<InvalidOperationException>());
        });
    }

    [Test]
    public void SessionCompletion_SurfacesActiveCanvasFailureWithoutAPrimaryFailure()
    {
        var token = new RenderExecutionSessionToken();
        using RenderTarget target = RenderTarget.CreateNull(8, 8);
        using var canvas = new ImmediateCanvas(target, RenderIntent.Preview, logicalSize: s_bounds.Size);
        token.EnterCanvas(canvas, facade: null);

        InvalidOperationException? failure = Assert.Throws<InvalidOperationException>(
            () => token.RunAndComplete(static () => { }));

        Assert.Multiple(() =>
        {
            Assert.That(failure!.Message, Does.Contain("canvas is still active"));
            Assert.That(token.ThrowIfInactive, Throws.TypeOf<InvalidOperationException>());
        });
    }

    [TestCase(OpaqueTopology.Source)]
    [TestCase(OpaqueTopology.Map)]
    [TestCase(OpaqueTopology.Combine)]
    [TestCase(OpaqueTopology.Expand)]
    public void EveryOpaqueTopology_PropagatesItsDeferredCallbackFailure(OpaqueTopology topology)
    {
        var primary = new InvalidOperationException($"opaque-{topology}");
        using var node = new OpaqueTopologyFailureNode(topology, primary);
        using var renderer = FailureTestSupport.CreateRenderer(node, useRenderCache: false);

        InvalidOperationException? failure = Assert.Throws<InvalidOperationException>(() => renderer.Rasterize());

        Assert.Multiple(() =>
        {
            Assert.That(failure, Is.SameAs(primary));
            Assert.That(node.FaultingCallbackEntries, Is.EqualTo(1));
            Assert.That(renderer.TargetPoolStatistics.LeasedTargets, Is.Zero);
            Assert.That(node.Cache.IsCached, Is.False);
        });
    }

    [TestCase(DynamicOutputFailure.MissingRequiredOutput)]
    [TestCase(DynamicOutputFailure.ExceedsMaximum)]
    [TestCase(DynamicOutputFailure.OutOfDeclaredBounds)]
    public void OpaqueDynamicOutputValidation_RejectsInvalidPublicationAtomically(
        DynamicOutputFailure failurePoint)
    {
        using var node = new DynamicOutputFailureNode(failurePoint);
        using var renderer = FailureTestSupport.CreateRenderer(node, useRenderCache: false);

        Exception? failure = Assert.Catch(() => renderer.Rasterize());

        Type expectedType = failurePoint == DynamicOutputFailure.OutOfDeclaredBounds
            ? typeof(ArgumentException)
            : typeof(InvalidOperationException);
        string expectedMessage = failurePoint switch
        {
            DynamicOutputFailure.MissingRequiredOutput => "published 0 values outside its declared cardinality [1, 1]",
            DynamicOutputFailure.ExceedsMaximum => "published 2 values outside its declared cardinality [0, 1]",
            DynamicOutputFailure.OutOfDeclaredBounds => "contained by the declared output bounds",
            _ => throw new ArgumentOutOfRangeException(nameof(failurePoint), failurePoint, null),
        };

        Assert.Multiple(() =>
        {
            Assert.That(failure!.GetType(), Is.EqualTo(expectedType));
            Assert.That(failure!.Message, Does.Contain(expectedMessage));
            Assert.That(node.CallbackEntries, Is.EqualTo(1));
            Assert.That(node.ReachedFailurePoint, Is.EqualTo(failurePoint));
            Assert.That(renderer.TargetPoolStatistics.LeasedTargets, Is.Zero);
            Assert.That(node.Cache.IsCached, Is.False);
        });
    }

    [Test]
    public void UndeclaredResourceUse_IsRejectedInsideTheRealOpaqueSession()
    {
        using var node = new UndeclaredResourceNode();
        using var renderer = FailureTestSupport.CreateRenderer(node, useRenderCache: false);

        InvalidOperationException? failure = Assert.Throws<InvalidOperationException>(() => renderer.Rasterize());

        Assert.Multiple(() =>
        {
            Assert.That(failure!.Message, Does.Contain("was not declared"));
            Assert.That(node.Borrowed.DisposeCalls, Is.Zero);
            Assert.That(renderer.TargetPoolStatistics.LeasedTargets, Is.Zero);
            Assert.That(node.Cache.IsCached, Is.False);
        });
    }

    [Test]
    public void SuccessfulDeferredCallback_SealsSessionInputOutputAndCanvasFacadesAfterReturn()
    {
        using var node = new RetainedFacadeNode();
        using var renderer = FailureTestSupport.CreateRenderer(node, useRenderCache: false);

        using RenderNodeRasterization rasterization = renderer.Rasterize();

        Assert.Multiple(() =>
        {
            Assert.That(rasterization.IsEmpty, Is.False);
            Assert.That(() => _ = node.Session!.OutputBounds, Throws.TypeOf<InvalidOperationException>());
            Assert.That(() => _ = node.Input!.Placement.LogicalBounds, Throws.TypeOf<InvalidOperationException>());
            Assert.That(() => _ = node.Output!.Placement.LogicalBounds, Throws.TypeOf<InvalidOperationException>());
            Assert.That(() => _ = node.CanvasFacade!.Placement.LogicalBounds, Throws.TypeOf<InvalidOperationException>());
            Assert.That(node.ImmediateCanvas, Is.Not.Null);
            Assert.That(
                () => node.ImmediateCanvas!.Clear(),
                Throws.TypeOf<ObjectDisposedException>());
            Assert.That(renderer.TargetPoolStatistics.LeasedTargets, Is.Zero);
        });
    }

    [TestCase(HiddenRendererCall.Render, false)]
    [TestCase(HiddenRendererCall.Rasterize, false)]
    [TestCase(HiddenRendererCall.Measure, false)]
    [TestCase(HiddenRendererCall.HitTest, false)]
    [TestCase(HiddenRendererCall.Render, true)]
    [TestCase(HiddenRendererCall.Rasterize, true)]
    [TestCase(HiddenRendererCall.Measure, true)]
    [TestCase(HiddenRendererCall.HitTest, true)]
    public void DeferredCallback_RejectsHiddenRendererLaunchAndClearsTheGuard(
        HiddenRendererCall call,
        bool constructBeforeCallback)
    {
        using var hiddenRoot = new RectangleRenderNode(s_bounds, Brushes.Resource.White, null);
        using var preconstructed = constructBeforeCallback ? FailureTestSupport.CreateRenderer(hiddenRoot) : null;
        using var node = new HiddenRendererLaunchNode(hiddenRoot, preconstructed, call);
        using var renderer = FailureTestSupport.CreateRenderer(node, useRenderCache: false);

        InvalidOperationException? failure = Assert.Throws<InvalidOperationException>(
            () => renderer.Rasterize());

        Assert.Multiple(() =>
        {
            Assert.That(failure!.Message, Does.Contain("cannot be launched"));
            Assert.That(node.CallbackEntries, Is.EqualTo(1));
            Assert.That(renderer.TargetPoolStatistics.LeasedTargets, Is.Zero);
        });

        using RenderNodeRenderer outside = preconstructed ?? FailureTestSupport.CreateRenderer(hiddenRoot);
        Assert.That(() => outside.Measure(), Throws.Nothing,
            "The execution-callback guard must be cleared even when the callback fails.");
    }

    public enum GuardedCanvasViolation
    {
        AuthorDispose,
        Snapshot,
        NestedDraw,
        SaveLayer,
        OpacityLayer,
        BlendLayer,
        MaskLayer,
        PaintLayer,
        NativeTarget,
        HiddenAllocation,
        HiddenFlush,
    }

    public enum GeometryFailure
    {
        UndeclaredInputReadback,
        DuplicateInputReadback,
        Callback,
        InvalidShrink,
        SecondCanvasOpen,
        UseAfterCanvasClose,
    }

    public enum OpaqueTopology
    {
        Source,
        Map,
        Combine,
        Expand,
    }

