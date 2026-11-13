using System.Reactive;
using Beutl.Composition;
using Beutl.Engine;
using Beutl.Graphics;
using Beutl.Graphics.Effects;
using Beutl.Graphics.Rendering;
using Beutl.Graphics.Rendering.Cache;
using Beutl.Graphics.Rendering.Requests;
using Beutl.Graphics.Shaders;
using Beutl.Media;
using static Beutl.UnitTests.Engine.Graphics.Rendering.Golden.ImageMetrics;
using static Beutl.UnitTests.Engine.Graphics.Rendering.RenderGraphTestSupport;

namespace Beutl.UnitTests.Engine.Graphics.Rendering.Planning;

[TestFixture]
public sealed class SymbolicOwningDomainTests
{
    private static readonly Rect s_rootDomain = new(0, 0, 100, 60);

    [Test]
    public void UnknownEffectItem_UnderTranslation_ResolvesLocalDomainBeforeMappingToRoot()
    {
        var effect = new SymbolicDomainFilterEffect();
        using TransformRenderNode root = WrapInTranslation(
            CreateFilter(effect, new Rect(-5, 10, 10, 10)),
            10);

        using CompiledRenderRequest compiled = Compile(root, s_rootDomain);
        RenderFragmentReference effectItem = References(compiled.Graph).Values
            .Single(static reference => reference.Kind == RenderFragmentKind.FilterEffectSegment);
        RenderFragmentReference transform = References(compiled.Graph).Values
            .Single(static reference => reference.Kind == RenderFragmentKind.TargetScope);

        Assert.Multiple(() =>
        {
            Assert.That(effectItem.BoundsRequirement, Is.EqualTo(RenderFragmentBoundsRequirement.OwningTargetDomain));
            Assert.That(effectItem.RecordedBounds, Is.EqualTo(new Rect(-5, 10, 10, 10)));
            Assert.That(effectItem.Bounds, Is.EqualTo(new Rect(-10, 0, 100, 60)));
            Assert.That(transform.Bounds, Is.EqualTo(s_rootDomain));
            Assert.That(compiled.Regions.Metadata[effectItem.Id!.Value].Bounds, Is.EqualTo(effectItem.Bounds));
            Assert.That(compiled.Measurement.OutputBounds, Is.EqualTo(s_rootDomain));
        });
    }

    [Test]
    public void UnknownEffectItem_LargeResolvedDomain_RecomputesDownstreamScaleClamp()
    {
        var domain = new Rect(0, 0, 10_000, 100);
        var effect = new SymbolicDomainFilterEffect();
        using TransformRenderNode root = WrapInTranslation(
            CreateFilter(effect, new Rect(5, 6, 20, 12)),
            0);

        using CompiledRenderRequest compiled = Compile(root, domain, outputScale: 2);
        RenderFragmentReference effectItem = References(compiled.Graph).Values
            .Single(static reference => reference.Kind == RenderFragmentKind.FilterEffectSegment);
        RenderFragmentReference transform = References(compiled.Graph).Values
            .Single(static reference => reference.Kind == RenderFragmentKind.TargetScope);
        float expected = BufferDimensionBudget.EngineCeiling.ClampWorkingScale(domain, 2);

        Assert.Multiple(() =>
        {
            Assert.That(effectItem.RecordedEffectiveScale, Is.EqualTo(EffectiveScale.At(2)));
            Assert.That(effectItem.EffectiveScale.Value, Is.EqualTo(expected).Within(1e-6f));
            Assert.That(transform.EffectiveScale.Value, Is.EqualTo(expected).Within(1e-6f));
            Assert.That(compiled.Regions.Metadata[transform.Id!.Value].EffectiveScale,
                Is.EqualTo(transform.EffectiveScale));
        });
    }

    [Test]
    public void UnknownEffectItem_NoOpUnderTranslation_PreservesPixelsFromLocalNegativeCoordinates()
    {
        var effect = new SymbolicDomainFilterEffect();
        using TransformRenderNode root = WrapInTranslation(
            CreateFilter(effect, new Rect(-5, 10, 10, 10)),
            10);
        using var renderer = new RenderNodeRenderer(root, new RenderNodeRenderRequest
        {
            Intent = RenderIntent.Preview,
            TargetDomain = s_rootDomain,
            CacheOptions = Beutl.Graphics.Rendering.Cache.RenderCacheOptions.Disabled,
        }, new CpuRenderTargetFactory());
        using var target = new CpuRenderTarget(100, 60);
        using var canvas = new ImmediateCanvas(target, RenderIntent.Preview);

        renderer.Render(canvas);
        using Bitmap bitmap = target.Snapshot();

        Assert.Multiple(() =>
        {
            Assert.That(effect.CallbackCount, Is.EqualTo(1));
            Assert.That(AlphaAt(bitmap, 6, 15), Is.GreaterThan(0.9f));
        });
    }

    [Test]
    public void UnknownEffectItem_UnderIntersectClip_ResolvesToClippedLocalDomain()
    {
        var clip = new Rect(20, 5, 30, 40);
        var effect = new SymbolicDomainFilterEffect();
        using var root = new RectClipRenderNode(clip, ClipOperation.Intersect);
        root.AddChild(CreateFilter(effect, new Rect(25, 10, 5, 5)));

        using CompiledRenderRequest compiled = Compile(root, s_rootDomain);
        RenderFragmentReference effectItem = References(compiled.Graph).Values
            .Single(static reference => reference.Kind == RenderFragmentKind.FilterEffectSegment);
        RenderFragmentReference clipped = References(compiled.Graph).Values
            .Single(static reference => reference.Kind == RenderFragmentKind.TargetScope);

        Assert.Multiple(() =>
        {
            Assert.That(effectItem.Bounds, Is.EqualTo(clip));
            Assert.That(clipped.Bounds, Is.EqualTo(clip));
            Assert.That(compiled.Measurement.OutputBounds, Is.EqualTo(clip));
        });
    }

    [Test]
    public void UnknownEffectItem_ExplicitTargetlessDomain_ResolvesDuringMetadata()
    {
        var domain = new Rect(-20, -10, 80, 50);
        var effect = new SymbolicDomainFilterEffect();
        using FilterEffectRenderNode root = CreateFilter(effect, new Rect(5, 6, 20, 12));

        using CompiledRenderRequest compiled = Compile(root, domain);
        RenderFragmentReference effectItem = References(compiled.Graph).Values
            .Single(static reference => reference.Kind == RenderFragmentKind.FilterEffectSegment);

        Assert.Multiple(() =>
        {
            Assert.That(effectItem.Bounds, Is.EqualTo(domain));
            Assert.That(compiled.Measurement.OutputBounds, Is.EqualTo(domain));
            Assert.That(effect.CallbackCount, Is.Zero);
        });
    }

    [Test]
    public void UnknownEffectItem_RealDestinationSuppliesOwningDomain()
    {
        var effect = new SymbolicDomainFilterEffect();
        using FilterEffectRenderNode root = CreateFilter(effect, new Rect(5, 6, 20, 12));
        using var renderer = new RenderNodeRenderer(root, new RenderNodeRenderRequest
        {
            Intent = RenderIntent.Preview,
            CacheOptions = Beutl.Graphics.Rendering.Cache.RenderCacheOptions.Disabled,
        }, new CpuRenderTargetFactory());
        using var target = new CpuRenderTarget(64, 48);
        using var canvas = new ImmediateCanvas(target, RenderIntent.Preview);

        Assert.That(() => renderer.Render(canvas), Throws.Nothing);
        Assert.That(effect.CallbackCount, Is.EqualTo(1));
    }

    [Test]
    public void UnknownEffectItem_WithoutOwningDomain_FailsBeforeRuntimeCallback()
    {
        var effect = new SymbolicDomainFilterEffect();
        using FilterEffectRenderNode root = CreateFilter(effect, new Rect(5, 6, 20, 12));
        using var renderer = new RenderNodeRenderer(root, new RenderNodeRenderRequest
        {
            Intent = RenderIntent.Preview,
            CacheOptions = Beutl.Graphics.Rendering.Cache.RenderCacheOptions.Disabled,
        });

        InvalidOperationException? error = Assert.Throws<RenderTargetDomainRequiredException>(() => renderer.Measure());

        Assert.Multiple(() =>
        {
            Assert.That(error!.Message, Does.Contain("transformBounds").And.Contain("owning target domain"));
            Assert.That(effect.CallbackCount, Is.Zero);
        });
    }

    [Test]
    public void UnknownEffectItem_InsideFiniteLayer_UsesLayerDomainWithoutRootDomain()
    {
        var domain = new Rect(-20, 5, 40, 30);
        var effect = new SymbolicDomainFilterEffect();
        using var root = new LayerRenderNode(domain);
        root.AddChild(CreateFilter(effect, new Rect(-10, 10, 5, 5)));

        using CompiledRenderRequest compiled = Compile(root, targetDomain: null);
        RenderFragmentReference effectItem = References(compiled.Graph).Values
            .Single(static reference => reference.Kind == RenderFragmentKind.FilterEffectSegment);

        Assert.Multiple(() =>
        {
            Assert.That(effectItem.Bounds, Is.EqualTo(domain));
            Assert.That(compiled.Measurement.OutputBounds, Is.EqualTo(domain));
            Assert.That(effect.CallbackCount, Is.Zero);
        });
    }

    [Test]
    public void FullTargetCommand_FilterUsesOwningDomainLayerAndRecomputesEffectItemBounds()
    {
        var effect = new FiniteEffectItemEffect();
        using var root = new FilterEffectRenderNode(effect.ToResource(CompositionContext.Default));
        root.AddChild(new ClearRenderNode(Colors.White));

        using CompiledRenderRequest compiled = Compile(root, s_rootDomain);
        RenderFragmentReference layer = References(compiled.Graph).Values
            .Single(static reference => reference.Kind == RenderFragmentKind.Layer);
        RenderFragmentReference effectItem = References(compiled.Graph).Values
            .Single(static reference => reference.Kind == RenderFragmentKind.FilterEffectSegment);
        var layerPayload = (LayerRenderFragmentPayload)layer.Payload!;

        Assert.Multiple(() =>
        {
            Assert.That(effect.ObservedInputBounds.IsInvalid, Is.True,
                "A full target domain must remain symbolic while the filter records.");
            Assert.That(layerPayload.Domain, Is.Null,
                "The internal Layer must resolve from its owning target instead of freezing a root placeholder.");
            Assert.That(layer.BoundsRequirement,
                Is.EqualTo(RenderFragmentBoundsRequirement.OwningTargetDomain));
            Assert.That(layer.Bounds, Is.EqualTo(s_rootDomain));
            Assert.That(effectItem.Bounds, Is.EqualTo(s_rootDomain.Inflate(new Thickness(2))));
            Assert.That(compiled.Measurement.OutputBounds, Is.EqualTo(s_rootDomain));
        });
    }

    [Test]
    public void UnknownEffectItem_FiniteEffectItemParentRecomputesBoundsAndHitTestFromResolvedInput()
    {
        var unknown = new SymbolicDomainFilterEffect();
        var finite = new FiniteEffectItemEffect();
        using FilterEffectRenderNode root = CreateFilter(finite, unknown, new Rect(5, 6, 20, 12));

        using CompiledRenderRequest compiled = Compile(root, s_rootDomain);
        RenderFragmentReference[] effectItem = References(compiled.Graph).Values
            .Where(static reference => reference.Kind == RenderFragmentKind.FilterEffectSegment)
            .ToArray();
        RenderFragmentReference unknownFragment = effectItem.Single(static reference =>
            reference.BoundsRequirement == RenderFragmentBoundsRequirement.OwningTargetDomain);
        RenderFragmentReference finiteFragment = effectItem.Single(static reference =>
            reference.BoundsRequirement == RenderFragmentBoundsRequirement.Finite);
        Rect inflatedDomain = s_rootDomain.Inflate(new Thickness(2));

        Assert.Multiple(() =>
        {
            Assert.That(finite.ObservedInputBounds.IsInvalid, Is.True,
                "EffectItem authoring must not observe provisional finite bounds from a symbolic input.");
            Assert.That(unknownFragment.Bounds, Is.EqualTo(s_rootDomain));
            Assert.That(finiteFragment.RecordedBounds, Is.EqualTo(new Rect(3, 4, 24, 16)));
            Assert.That(finiteFragment.Bounds, Is.EqualTo(inflatedDomain));
            Assert.That(finiteFragment.HitTest(new Point(-1, 30)), Is.True);
            Assert.That(compiled.Measurement.OutputBounds, Is.EqualTo(s_rootDomain));
        });
    }

    [Test]
    public void UnknownEffectItem_KeepsShaderAndGeometrySuffixInOneOpaqueSegment()
    {
        var effect = new SymbolicDomainFilterEffect { AppendTypedSuffix = true };
        using FilterEffectRenderNode root = CreateFilter(effect, new Rect(5, 6, 20, 12));

        using CompiledRenderRequest compiled = Compile(root, s_rootDomain);
        RenderFragmentReference[] references = References(compiled.Graph).Values.ToArray();
        RenderFragmentReference effectItem = references
            .Single(static reference => reference.Kind == RenderFragmentKind.FilterEffectSegment);
        var payload = (FilterEffectSegmentRenderFragmentPayload)effectItem.Payload!;
        IFEItem[] items = payload.Context.Registry.Use(
            payload.Context,
            static context => context.GetOrderedItems().ToArray());

        Assert.Multiple(() =>
        {
            Assert.That(references.Any(static reference =>
                reference.Kind is RenderFragmentKind.Shader or RenderFragmentKind.Geometry), Is.False);
            Assert.That(items, Has.Length.EqualTo(3));
            Assert.That(items[0], Is.InstanceOf<IFEItem_Custom>());
            Assert.That(items[1], Is.InstanceOf<FEItem_Shader>());
            Assert.That(items[2], Is.InstanceOf<FEItem_Geometry>());
            Assert.That(effectItem.Bounds, Is.EqualTo(s_rootDomain));
        });
    }

    [Test]
    public void BuiltInBackdrop_DerivedShaderGeometryFanOut_UsesProducerDomain()
    {
        var producerDomain = new Rect(0, 0, 40, 30);
        var secondConsumerDomain = new Rect(20, 0, 40, 30);
        using var root = new BuiltInDerivedFanOutNode(producerDomain, secondConsumerDomain);

        using CompiledRenderRequest compiled = Compile(root, targetDomain: null);
        RenderFragmentReference[] references = References(compiled.Graph).Values.ToArray();
        RenderFragmentReference capture = references.Single(static reference =>
            reference.Kind == RenderFragmentKind.BuiltInBackdropCapture);
        RenderFragmentReference shader = references.Single(static reference =>
            reference.Kind == RenderFragmentKind.Shader);
        RenderFragmentReference geometry = references.Single(static reference =>
            reference.Kind == RenderFragmentKind.Geometry);
        RenderFragmentReference[] layers = references
            .Where(static reference => reference.Kind == RenderFragmentKind.Layer)
            .ToArray();

        Assert.Multiple(() =>
        {
            Assert.That(capture.Bounds, Is.EqualTo(producerDomain));
            Assert.That(shader.Bounds, Is.EqualTo(producerDomain));
            Assert.That(geometry.Bounds, Is.EqualTo(producerDomain));
            Assert.That(layers.Single(reference =>
                    ((LayerRenderFragmentPayload)reference.Payload!).Domain == producerDomain).Bounds,
                Is.EqualTo(producerDomain));
            Assert.That(layers.Single(reference =>
                    ((LayerRenderFragmentPayload)reference.Payload!).Domain == secondConsumerDomain).Bounds,
                Is.EqualTo(producerDomain.Intersect(secondConsumerDomain)));
        });
    }

    [Test]
    public void UnknownEffectItem_DerivedFanOutAcrossDifferentDomains_IsRejected()
    {
        var effect = new SymbolicDomainFilterEffect();
        using var root = new UnknownEffectItemDerivedFanOutNode(
            effect,
            new Rect(0, 0, 40, 30),
            new Rect(20, 0, 40, 30));

        InvalidOperationException? error = Assert.Throws<InvalidOperationException>(() =>
        {
            using CompiledRenderRequest _ = Compile(root, targetDomain: null);
        });

        Assert.Multiple(() =>
        {
            Assert.That(error!.Message, Does.Contain("two different owning target domains"));
            Assert.That(effect.CallbackCount, Is.Zero);
        });
    }

    [Test]
    public void BuiltInBackdrop_InsideFiniteLayer_ResolvesLayerDomainWithoutRootDomain()
    {
        var domain = new Rect(12, 8, 40, 30);
