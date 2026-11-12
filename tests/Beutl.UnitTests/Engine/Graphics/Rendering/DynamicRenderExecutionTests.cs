using Beutl.Composition;
using Beutl.Graphics;
using Beutl.Graphics.Effects;
using Beutl.Graphics.Rendering;
using Beutl.Graphics.Rendering.Cache;
using Beutl.Graphics.Rendering.Requests;
using Beutl.Media;
using Beutl.Media.Source;
using SkiaSharp;

namespace Beutl.UnitTests.Engine.Graphics.Rendering;

[TestFixture]
[NonParallelizable]
public sealed class DynamicRenderExecutionTests
{
    private static readonly Rect Domain = new(0, 0, 32, 24);

    [TestCase(0)]
    [TestCase(1)]
    [TestCase(3)]
    public void ContinuationExecutesRecordedSuffixWithoutReauthoring(int repetitions)
    {
        int recordings = 0, executions = 0;
        using var program = new FilterEffectContext(Domain);
        program.ContinuationEffect(repetitions, static (count, execution, continuation) =>
        {
            for (int i = 0; i < count; i++) continuation.ApplyTo(execution.Targets);
        });
        var tail = new EffectItemSuffixCallbackFilterEffect((context, _) =>
        {
            recordings++;
            context.CustomEffect(0, (_, _) => executions++);
            context.Saturate(0);
        });
        using var resource = tail.ToResource(CompositionContext.Default);
        program.ApplyTransactional(resource);
        using var target = new CpuRenderTarget(new PixelSize(32, 24));
        target.Value.Canvas.Clear(SKColors.Red);
        using var targets = new EffectTargets { new(target, Domain) };
        using var builder = new SKImageFilterBuilder();
        using var executor = new FilterEffectExecutor(targets, builder, RenderIntent.Preview,
            RenderRequestPurpose.Auxiliary, null, targetDomain: Domain);
        executor.Apply(program);
        executor.Flush();
        Assert.That(recordings, Is.EqualTo(1));
        Assert.That(executions, Is.EqualTo(repetitions));
    }

    [Test]
    public void RepeatedContinuationSharesTheRenderersShaderProgramCache()
    {
        using var root = Effect(context =>
        {
            context.ContinuationEffect(0, static (_, execution, continuation) =>
            {
                continuation.ApplyTo(execution.Targets);
                continuation.ApplyTo(execution.Targets);
            });
            context.Shader(Beutl.Graphics.Shaders.ShaderDescription.CurrentPixel(
                "uniform float gain; half4 apply(half4 color) { return color * gain; }",
                static bindings => bindings.Uniform("gain", 0.5f)));
        });
        using var renderer = Renderer(root);
        using (renderer.Rasterize()) { }
        Assert.That(renderer.ProgramCacheStatistics.Creations, Is.EqualTo(1));
        using (renderer.Rasterize()) { }
        Assert.That(renderer.ProgramCacheStatistics.Creations, Is.EqualTo(1));
        Assert.That(renderer.ProgramCacheStatistics.Hits, Is.GreaterThanOrEqualTo(3));
    }

    [Test]
    public void NestedContinuationAndCallbackLifetimeAreEnforced()
    {
        int calls = 0;
        FilterEffectContinuation? captured = null;
        using var node = Effect(context =>
        {
            context.ContinuationEffect(0, (_, execution, continuation) =>
            {
                captured = continuation;
                captured.ApplyTo(execution.Targets);
                captured.ApplyTo(execution.Targets);
            });
            context.ContinuationEffect(0, static (_, execution, continuation) =>
            {
                continuation.ApplyTo(execution.Targets);
                continuation.ApplyTo(execution.Targets);
            });
            context.CustomEffect(0, (_, _) => calls++);
        });
        using var renderer = Renderer(node);
        using var output = new CpuRenderTarget(new PixelSize(32, 24));
        using var canvas = new ImmediateCanvas(output, RenderIntent.Delivery, logicalSize: Domain.Size);
        renderer.Render(canvas);
        Assert.That(calls, Is.EqualTo(4));
        using var targets = new EffectTargets();
        Assert.That(() => captured!.ApplyTo(targets), Throws.TypeOf<ObjectDisposedException>());
    }

    [Test]
    public void ExecutionAccessExpiresBeforeTheNextCallbackInTheSameProgram()
    {
        CompositionTargetAccess? captured = null;
        using var root = Effect(context =>
        {
            context.TargetEffect(0, (_, _, target) => captured = target);
            context.CustomEffect(0, (_, _) =>
                Assert.That(() => captured!.Capture(), Throws.TypeOf<ObjectDisposedException>()));
        });
        using var renderer = Renderer(root);
        using var result = renderer.Rasterize();
    }

    [Test]
    public void DependenciesShareAllocationPolicyAndAreReusedWithinTheRequest()
    {
        int childCalls = 0;
        RenderExecutionContext? captured = null;
        RenderTargetImageLease? escaped = null;
        using var child = Effect(context => context.CustomEffect(0, (_, execution) =>
        {
            childCalls++;
            Assert.That(execution.Intent, Is.EqualTo(RenderIntent.Delivery));
            Assert.That(execution.Purpose, Is.EqualTo(RenderRequestPurpose.Frame));
            Assert.That(execution.WorkingScale, Is.LessThanOrEqualTo(1));
        }));
        var childDomain = new Rect(0, 0, 16, 12);
        using var root = Effect(context => context.CustomEffect(0, (_, execution) =>
        {
            captured = execution.ExecutionContext!;
            escaped = captured.RenderDependency(child, ("layer", 3), childDomain);
            using var second = captured.RenderDependency(child, ("layer", 3), childDomain);
            Assert.That(second.Image.Width, Is.EqualTo(16));
            Assert.That(captured.CanAccessTarget, Is.False);
            Assert.That(() => captured.CaptureTarget(), Throws.InvalidOperationException);
        }));
        var factory = new CountingFactory();
        using var renderer = Renderer(root, factory);
        using var target = new CpuRenderTarget(new PixelSize(32, 24));
        using var canvas = new ImmediateCanvas(target, RenderIntent.Delivery, logicalSize: Domain.Size);
        try
        {
            renderer.Render(canvas);
            Assert.That(childCalls, Is.EqualTo(1));
            Assert.That(factory.Sizes, Does.Contain(new PixelSize(16, 12)));
            Assert.That(escaped!.Image.Width, Is.EqualTo(16), "A returned image survives request cleanup.");
            Assert.That(() => captured!.RenderDependency(child, "late", childDomain),
                Throws.TypeOf<ObjectDisposedException>());
        }
        finally { escaped?.Dispose(); }
    }

    [Test]
    public void EmptyDependencyReturnsATransparentImageAtTheRequestedSize()
    {
        using var empty = new ContainerRenderNode();
        using var root = Effect(context => context.CustomEffect(0, (_, execution) =>
        {
            using var result = execution.ExecutionContext!.RenderDependency(empty, "empty", Domain);
            using var pixels = SKBitmap.FromImage(result.Image);
            Assert.That(pixels.Width, Is.EqualTo(32));
            Assert.That(pixels.Height, Is.EqualTo(24));
            Assert.That(pixels.Pixels.All(static pixel => pixel.Alpha == 0), Is.True);
        }));
        using var renderer = Renderer(root);
        using var output = renderer.Rasterize();
    }

    [Test]
    public void TargetEffectsPreserveTheDeclaredWorkingScalePolicy()
    {
        int calls = 0;
        var effect = new EffectItemSuffixCallbackFilterEffect((context, _) =>
            context.TargetEffect(0, (_, execution, _) =>
            {
                calls++;
                Assert.That(execution.WorkingScale, Is.EqualTo(0.5f));
                Assert.That(execution.ExecutionContext!.WorkingScale, Is.EqualTo(0.5f));
            }), declaresTargetAccess: true);
        using var root = new ScaledFilterNode(effect.ToResource(CompositionContext.Default));
        root.AddChild(new RectangleRenderNode(Domain, Brushes.Resource.Red, null));
        using var renderer = Renderer(root);
        using var output = renderer.Rasterize();
        Assert.That(calls, Is.EqualTo(1));
    }

    [TestCase(1f, 2f)]
    [TestCase(1f, 0.5f)]
    [TestCase(0.6f, 1f)]
    [TestCase(0.6f, 0.5f)]
    public void DeclaringTargetAccessPreservesTheOrdinaryEffectRasterFootprint(float density, float boundsFactor)
    {
        SKColor[] Render(bool accessesTarget)
        {
            void Draw(CustomFilterEffectContext execution)
            {
                foreach (EffectTarget target in execution.Targets)
                {
                    // Isolate output placement from how each path rasterizes the input edges.
                    SKCanvas pixels = target.RenderTarget!.Value.Canvas;
                    pixels.Clear(SKColors.Blue);
                    using var stripe = new SKPaint { Color = SKColors.Red };
                    pixels.DrawRect(0, 0, 2, target.RenderTarget.Height, stripe);
                    target.Bounds = new Rect(target.Bounds.Position, target.Bounds.Size * boundsFactor);
                }
            }

            var effect = new EffectItemSuffixCallbackFilterEffect((context, _) =>
            {
                if (accessesTarget) context.TargetEffect(0, (_, execution, _) => Draw(execution));
                else context.CustomEffect(0, (_, execution) => Draw(execution));
            }, declaresTargetAccess: accessesTarget);
            using var root = new ScaledFilterNode(effect.ToResource(CompositionContext.Default), density);
            root.AddChild(new RectangleRenderNode(new Rect(4, 3, 11, 7), Brushes.Resource.Blue, null));
            using var renderer = Renderer(root);
            using var target = new CpuRenderTarget(new PixelSize(32, 24));
            using var canvas = new ImmediateCanvas(target, RenderIntent.Delivery, logicalSize: Domain.Size);
            renderer.Render(canvas);
            using var image = target.AcquireImage();
            using var pixels = SKBitmap.FromImage(image.Image);
            return pixels.Pixels;
        }

        SKColor[] expected = Render(false);
        Assert.That(expected.Any(pixel => pixel.Alpha != 0), Is.True);
        Assert.That(Render(true), Is.EqualTo(expected));
    }

    [Test]
    public void DynamicCycleFailsAndTheNextRequestCanRun()
    {
        bool recurse = true;
        FilterEffectRenderNode? child = null;
        child = Effect(context => context.CustomEffect(0, (_, execution) =>
        {
            if (recurse)
                using (execution.ExecutionContext!.RenderDependency(child!, "cycle", Domain)) { }
        }));
        using (child)
        using (var root = Effect(context => context.CustomEffect(0, (_, execution) =>
        {
            using var dependency = execution.ExecutionContext!.RenderDependency(child, "cycle", Domain);
        })))
        using (var renderer = Renderer(root))
        using (var target = new CpuRenderTarget(new PixelSize(32, 24)))
        using (var canvas = new ImmediateCanvas(target, RenderIntent.Delivery, logicalSize: Domain.Size))
        {
            Assert.That(() => renderer.Render(canvas), Throws.Exception.With.Message.Contains("Circular"));
            recurse = false;
            Assert.DoesNotThrow(() => renderer.Render(canvas));
        }
    }

    [Test]
    public void TargetCoordinatesLocateTheTransformedPixelInTheCapture()
    {
        using var root = new ContainerRenderNode();
        root.AddChild(new RectangleRenderNode(new Rect(5, 3, 4, 4), Brushes.Resource.Red, null));
        var moved = new TransformRenderNode(Matrix.CreateTranslation(5, 3), TransformOperator.Prepend);
        root.AddChild(moved);
        CompositionTargetAccess? access = null;
        moved.AddChild(Effect(context => context.TargetEffect(0, (_, _, target) =>
        {
            access = target;
            Point point = new Point(1, 1) * target.LocalToDevice;
            Assert.That(point, Is.EqualTo(new Point(12, 8)));
            using var captured = target.Capture();
            using var pixels = SKBitmap.FromImage(captured.Image);
            Assert.That(pixels.GetPixel((int)point.X, (int)point.Y), Is.EqualTo(SKColors.Red));
        })));
        using var renderer = Renderer(root);
        using var output = new CpuRenderTarget(new PixelSize(64, 48));
        using var canvas = new ImmediateCanvas(output, RenderIntent.Delivery, logicalSize: Domain.Size, density: 2);
        renderer.Render(canvas);
        Assert.That(() => access!.LocalToDevice, Throws.TypeOf<ObjectDisposedException>());
    }

    [Test]
    public void DeclaredTargetEffectSamplesAndErasesPrecedingContent()
    {
        CompositionTargetAccess? captured = null;
        using var root = new ContainerRenderNode();
        root.AddChild(new RectangleRenderNode(Domain, Brushes.Resource.Red, null));
        root.AddChild(Effect(context => context.TargetEffect(0, (_, execution, target) =>
        {
            captured = target;
            using var before = target.Capture();
            using var pixels = SKBitmap.FromImage(before.Image);
            Assert.That(pixels.GetPixel(15, 12).Red, Is.GreaterThan(240));
            using var blank = new SKBitmap(32, 24);
            blank.Erase(SKColors.Transparent);
            using var image = SKImage.FromBitmap(blank);
            target.Replace(image);
            execution.Targets.Clear();
        })));
        root.AddChild(new RectangleRenderNode(new Rect(0, 0, 4, 4), Brushes.Resource.Lime, null));
        using var renderer = Renderer(root);
