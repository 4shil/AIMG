using System.Reactive;
using Beutl.Composition;
using Beutl.Engine;
using Beutl.Graphics;
using Beutl.Graphics.Effects;
using Beutl.Graphics.Rendering;
using Beutl.Media;

namespace Beutl.PublicApiContractTests;

[TestFixture]
public sealed class RenderNodeAuthoringContractTests
{
    private static readonly RenderResourceSlot<TrackingDisposable> s_ownedSlot = new();
    private static readonly RenderResourceSlot<TrackingDisposable> s_borrowedSlot = new();

    [Test]
    public void PublishingNothing_DropsInputs_WhilePassThroughPreservesOrderAndMetadata()
    {
        var firstBounds = new Rect(2, 3, 10, 20);
        var secondBounds = new Rect(30, 5, 4, 8);

        using var drop = new DelegateContainerNode(context =>
        {
            Assert.Multiple(() =>
            {
                Assert.That(context.Inputs, Has.Count.EqualTo(2));
                Assert.That(
                    context.Inputs[0].TryGetMetadata(out RenderFragmentMetadata firstMetadata),
                    Is.True);
                Assert.That(firstMetadata.Bounds, Is.EqualTo(firstBounds));
                Assert.That(
                    context.Inputs[1].TryGetMetadata(out RenderFragmentMetadata secondMetadata),
                    Is.True);
                Assert.That(secondMetadata.Bounds, Is.EqualTo(secondBounds));
                Assert.That(context.TryCalculateInputBounds(out Rect inputBounds), Is.True);
                Assert.That(inputBounds, Is.EqualTo(firstBounds.Union(secondBounds)));
            });

            // Returning without publishing is the intentional no-output shape.
        });
        drop.AddChild(SourceNode(firstBounds));
        drop.AddChild(SourceNode(secondBounds));

        RenderNodeMeasurement dropped = Measure(drop);
        Assert.Multiple(() =>
        {
            Assert.That(dropped.HasFragments, Is.False);
            Assert.That(dropped.ValueCardinality, Is.EqualTo(RenderValueCardinality.None));
            Assert.That(dropped.OutputBounds, Is.EqualTo(default(Rect)));
        });

        using var passThrough = new DelegateContainerNode(context => context.PassThrough());
        passThrough.AddChild(SourceNode(firstBounds));
        passThrough.AddChild(SourceNode(secondBounds));

        RenderNodeMeasurement passed = Measure(passThrough);
        Assert.Multiple(() =>
        {
            Assert.That(passed.HasFragments, Is.True);
            Assert.That(passed.HasContributingValues, Is.True);
            Assert.That(passed.ValueCardinality, Is.EqualTo(RenderValueCardinality.Exactly(2)));
            Assert.That(passed.OutputBounds, Is.EqualTo(firstBounds.Union(secondBounds)));
        });
    }

    [Test]
    public void PublishMappedInputs_IsAvailableToExternalNodeAuthorsAndPreservesOrderedMetadata()
    {
        var firstBounds = new Rect(2, 3, 10, 20);
        var secondBounds = new Rect(30, 5, 4, 8);
        var mappedInputs = new List<FragmentSnapshot>();
        var mappedOutputs = new List<FragmentSnapshot>();

        using var simpleNode = new DelegateContainerNode(context =>
        {
            context.PublishMappedInputs(input =>
            {
                mappedInputs.Add(FragmentSnapshot.From(input));
                RenderFragmentHandle mapped = context.Opacity(input, 0.5f);
                mappedOutputs.Add(FragmentSnapshot.From(mapped));
                return mapped;
            });
        });
        simpleNode.AddChild(SourceNode(firstBounds));
        simpleNode.AddChild(SourceNode(secondBounds));

        RenderNodeMeasurement simpleMeasurement = Measure(simpleNode);

        var stateMappedBounds = new List<Rect>();
        using var stateNode = new DelegateContainerNode(context =>
            context.PublishMappedInputs(
                stateMappedBounds,
                static (current, input, observedBounds) =>
                {
                    Assert.That(input.TryGetMetadata(out RenderFragmentMetadata metadata), Is.True);
                    observedBounds.Add(metadata.Bounds);
                    return current.Opacity(input, 0.75f);
                }));
        stateNode.AddChild(SourceNode(firstBounds));

        RenderNodeMeasurement stateMeasurement = Measure(stateNode);

        Assert.Multiple(() =>
        {
            Assert.That(
                mappedInputs.Select(static snapshot => snapshot.Bounds),
                Is.EqualTo(new[] { firstBounds, secondBounds }));
            Assert.That(mappedOutputs, Is.EqualTo(mappedInputs));
            Assert.That(simpleMeasurement.ValueCardinality, Is.EqualTo(RenderValueCardinality.Exactly(2)));
            Assert.That(simpleMeasurement.HasContributingValues, Is.True);
            Assert.That(simpleMeasurement.OutputBounds, Is.EqualTo(firstBounds.Union(secondBounds)));

            Assert.That(stateMappedBounds, Is.EqualTo(new[] { firstBounds }));
            Assert.That(stateMeasurement.ValueCardinality, Is.EqualTo(RenderValueCardinality.Single));
            Assert.That(stateMeasurement.HasContributingValues, Is.True);
            Assert.That(stateMeasurement.OutputBounds, Is.EqualTo(firstBounds));
        });
    }

    [Test]
    public void PublishMappedInputs_WithNoInputs_DoesNotInvokeMapperOrPublishOutputs()
    {
        var mapperCalls = new List<int>();
        using var node = new DelegateContainerNode(context =>
            context.PublishMappedInputs(
                mapperCalls,
                static (current, input, calls) =>
                {
                    calls.Add(0);
                    return current.Opacity(input, 0.5f);
                }));

        RenderNodeMeasurement measurement = Measure(node);

        Assert.Multiple(() =>
        {
            Assert.That(mapperCalls, Is.Empty);
            Assert.That(measurement.HasFragments, Is.False);
            Assert.That(measurement.HasContributingValues, Is.False);
            Assert.That(measurement.ValueCardinality, Is.EqualTo(RenderValueCardinality.None));
            Assert.That(measurement.OutputBounds, Is.EqualTo(default(Rect)));
        });
    }

    [Test]
    public void PublishMappedInputs_RejectsMapperSidePublication()
    {
        using var node = new DelegateContainerNode(context =>
            context.PublishMappedInputs(input =>
            {
                context.Publish(input);
                return context.Opacity(input, 0.5f);
            }));
        node.AddChild(SourceNode(new Rect(0, 0, 10, 10)));

        InvalidOperationException? exception = Assert.Throws<InvalidOperationException>(() => Measure(node));

        Assert.That(exception!.Message, Does.Contain("must return its output without publishing fragments"));
    }

    [Test]
    public void OpaqueShapes_ExposeTheirApplicableCardinalityContributionAndValueEligibility()
    {
        var firstBounds = new Rect(0, 0, 10, 10);
        var secondBounds = new Rect(20, 5, 8, 12);
        var observed = new Dictionary<string, FragmentSnapshot>();

        using var node = new DelegateNode(context =>
        {
            RenderFragmentHandle first = context.OpaqueSource(SourceDescription(
                firstBounds,
                RenderValueCardinality.Single,
                RenderScaleContract.Vector));
            RenderFragmentHandle second = context.OpaqueSource(SourceDescription(
                secondBounds,
                RenderValueCardinality.Single,
                RenderScaleContract.Custom(static _ => 2f)));
            RenderFragmentHandle map = context.OpaqueMap(
                first,
                MapDescription(RenderValueCardinality.ZeroOrOne));
            RenderFragmentHandle combine = context.OpaqueCombine(
                [first, second],
                CombineDescription(RenderValueCardinality.Single));
            RenderFragmentHandle expand = context.OpaqueExpand(
                [first, second],
                CombineDescription(RenderValueCardinality.Dynamic));
            RenderFragmentHandle emptyCombine = context.OpaqueCombine(
                [],
                EmptyInputDescription(RenderValueCardinality.ZeroOrOne));
            RenderFragmentHandle emptyExpand = context.OpaqueExpand(
                [],
                EmptyInputDescription(RenderValueCardinality.Dynamic));

            observed["source"] = FragmentSnapshot.From(first);
            observed["map"] = FragmentSnapshot.From(map);
            observed["combine"] = FragmentSnapshot.From(combine);
            observed["expand"] = FragmentSnapshot.From(expand);
            observed["empty-combine"] = FragmentSnapshot.From(emptyCombine);
            observed["empty-expand"] = FragmentSnapshot.From(emptyExpand);

            RenderFragmentHandle contributed = context.ContributeValues(emptyCombine);
            observed["contributed"] = FragmentSnapshot.From(contributed);
            Assert.That(context.ContributeValues(contributed), Is.SameAs(contributed));

            context.PublishRange([map, combine, expand, contributed]);
        });

        RenderNodeMeasurement measurement = Measure(node, outputScale: 1, maxWorkingScale: 4);

        Assert.Multiple(() =>
        {
            Assert.That(observed["source"].Cardinality, Is.EqualTo(RenderValueCardinality.Single));
            Assert.That(observed["source"].CanBeUsedAsValueInput, Is.True);
            Assert.That(observed["source"].ContributesValues, Is.True);
            Assert.That(observed["source"].EffectiveScale, Is.EqualTo(EffectiveScale.Unbounded));

            Assert.That(observed["map"].Cardinality, Is.EqualTo(RenderValueCardinality.ZeroOrOne));
            Assert.That(observed["map"].CanBeUsedAsValueInput, Is.True);
            Assert.That(observed["map"].ContributesValues, Is.True);

            Assert.That(observed["combine"].Bounds, Is.EqualTo(firstBounds.Union(secondBounds)));
            Assert.That(observed["combine"].Cardinality, Is.EqualTo(RenderValueCardinality.Single));
            Assert.That(observed["combine"].CanBeUsedAsValueInput, Is.True);
            Assert.That(observed["combine"].ContributesValues, Is.True);

            Assert.That(observed["expand"].Cardinality, Is.EqualTo(RenderValueCardinality.Dynamic));
            Assert.That(observed["expand"].CanBeUsedAsValueInput, Is.True);

            Assert.That(observed["empty-combine"].CanBeUsedAsValueInput, Is.True);
            Assert.That(observed["empty-combine"].ContributesValues, Is.False);
            Assert.That(observed["empty-expand"].CanBeUsedAsValueInput, Is.True);
            Assert.That(observed["empty-expand"].ContributesValues, Is.False);
            Assert.That(observed["contributed"].CanBeUsedAsValueInput, Is.True);
            Assert.That(observed["contributed"].ContributesValues, Is.True);

            Assert.That(measurement.HasFragments, Is.True);
            Assert.That(measurement.HasContributingValues, Is.True);
        });
    }

    [Test]
    public void TypedValueAndTargetWrappers_FollowThePublishedEligibilityTable()
    {
        var bounds = new Rect(4, 6, 20, 10);
        var observed = new Dictionary<string, FragmentSnapshot>();
        var fallbackBrush = new FallbackBrush();
        using Brush.Resource fallbackMask =
            (Brush.Resource)fallbackBrush.ToResource(CompositionContext.Default);

        using var node = new DelegateNode(context =>
        {
            RenderResource<Brush.Resource> whiteMask = context.Borrow((Brush.Resource)Brushes.Resource.White);
            RenderResource<Brush.Resource> fallbackMaskToken = context.Borrow(fallbackMask);
            RenderFragmentHandle source = context.OpaqueSource(SourceDescription(bounds));
            RenderFragmentHandle command = context.TargetCommand(
                [],
                RenderDescriptionFactory.TargetCommand(
                    static _ => throw new AssertionException("Metadata queries must not execute target commands."),
                    TargetRegion.Region(bounds),
                    bounds,
                    RenderHitTestContract.OutputBounds));

            RenderFragmentHandle opacityValue = context.Opacity(source, 0.5f);
            RenderFragmentHandle opacityCommand = context.Opacity(command, 0.5f);
            RenderFragmentHandle maskValue = context.OpacityMask(
                source,
                whiteMask,
                bounds);
            RenderFragmentHandle maskCommand = context.OpacityMask(
                command,
                whiteMask,
                bounds);
            RenderFragmentHandle maskFallback = context.OpacityMask(
                source,
                fallbackMaskToken,
                bounds);
            RenderFragmentHandle blend = context.Blend(source, BlendMode.SrcOver);
            RenderFragmentHandle targetScope = context.TargetScope(
                source,
                RenderDescriptionFactory.TargetScope(
                    static _ => throw new AssertionException("Metadata queries must not execute target scopes."),
                    RenderBoundsContract.Identity,
                    RenderHitTestContract.AnyInput,
                    RenderScaleContract.PreserveInputSupply));
            RenderFragmentHandle targetLayer = context.TargetLayerScope(
                [source, command],
                TargetRegion.Region(bounds));
            RenderFragmentHandle layer = context.Layer([source, command], bounds);

            observed["opacity-value"] = FragmentSnapshot.From(opacityValue);
            observed["opacity-command"] = FragmentSnapshot.From(opacityCommand);
            observed["mask-value"] = FragmentSnapshot.From(maskValue);
            observed["mask-command"] = FragmentSnapshot.From(maskCommand);
            observed["mask-fallback"] = FragmentSnapshot.From(maskFallback);
            observed["blend"] = FragmentSnapshot.From(blend);
            observed["target-scope"] = FragmentSnapshot.From(targetScope);
            observed["command"] = FragmentSnapshot.From(command);
            observed["target-layer"] = FragmentSnapshot.From(targetLayer);
            observed["layer"] = FragmentSnapshot.From(layer);

            Assert.That(
                () => context.OpaqueMap(command, MapDescription(RenderValueCardinality.Single)),
                Throws.TypeOf<ArgumentException>());
            Assert.That(() => context.ContributeValues(command), Throws.TypeOf<ArgumentException>());

            context.Drop(targetLayer);
            context.PublishRange(
                [opacityValue, maskValue, maskFallback, blend, targetScope, layer]);
        });

        _ = Measure(node, targetDomain: bounds);

        Assert.Multiple(() =>
        {
            Assert.That(observed["opacity-value"].CanBeUsedAsValueInput, Is.True);
            Assert.That(observed["opacity-command"].CanBeUsedAsValueInput, Is.False);
            Assert.That(observed["mask-value"].CanBeUsedAsValueInput, Is.True);
            Assert.That(observed["mask-command"].CanBeUsedAsValueInput, Is.False);
            Assert.That(observed["mask-fallback"].CanBeUsedAsValueInput, Is.True);
            Assert.That(observed["blend"].CanBeUsedAsValueInput, Is.False);
            Assert.That(observed["target-scope"].CanBeUsedAsValueInput, Is.False);
            Assert.That(observed["command"].CanBeUsedAsValueInput, Is.False);
            Assert.That(observed["target-layer"].CanBeUsedAsValueInput, Is.False);
            Assert.That(observed["layer"].CanBeUsedAsValueInput, Is.True);

            Assert.That(observed["opacity-value"].Cardinality, Is.EqualTo(RenderValueCardinality.Single));
            Assert.That(observed["blend"].Cardinality, Is.EqualTo(RenderValueCardinality.Single));
            Assert.That(observed["command"].Cardinality, Is.EqualTo(RenderValueCardinality.None));
            Assert.That(observed["target-layer"].Cardinality, Is.EqualTo(RenderValueCardinality.Exactly(1)));
            Assert.That(observed["layer"].Cardinality, Is.EqualTo(RenderValueCardinality.Single));
        });
    }

    [Test]
    public void MaterializedInputAndResourceTokens_AreUsableWithoutFriendAccessAndHonorOwnership()
    {
        var bounds = new Rect(10, 20, 10, 20);
        using RenderTarget target = RenderTarget.CreateNull(20, 40);
        var owned = new TrackingDisposable();
        var borrowed = new TrackingDisposable();
        FragmentSnapshot materialized = default;

        using var node = new DelegateNode(context =>
        {
            RenderResource<TrackingDisposable> ownedToken = context.Own(owned);
            RenderResource<TrackingDisposable> borrowedToken = context.Borrow(borrowed);
            RenderResource<RenderTarget> targetToken = context.Borrow(target);

            RenderFragmentHandle input = context.MaterializedInput(
                MaterializedInputDescription.FromRenderTarget(
                    targetToken,
                    new RenderPlacement(bounds, EffectiveScale.At(2)),
                    RenderHitTestContract.OutputBounds));
            materialized = FragmentSnapshot.From(input);

            RenderFragmentHandle declaredResourceSource = context.OpaqueSource(
                RenderDescriptionFactory.Opaque(
                    static _ => throw new AssertionException("Measure must not execute opaque callbacks."),
                    OpaqueRenderBoundsContract.Source(new Rect(0, 0, 1, 1)),
                    RenderHitTestContract.None,
                    RenderValueCardinality.Single,
                    RenderScaleContract.Vector,
                    resources:
                    [
                        s_ownedSlot.Bind(ownedToken),
                        s_borrowedSlot.Bind(borrowedToken),
                    ]));
            context.PublishRange([input, declaredResourceSource]);
        });

        RenderNodeMeasurement measurement = Measure(node);

        Assert.Multiple(() =>
        {
            Assert.That(materialized.Bounds, Is.EqualTo(bounds));
            Assert.That(materialized.EffectiveScale, Is.EqualTo(EffectiveScale.At(2)));
            Assert.That(materialized.Cardinality, Is.EqualTo(RenderValueCardinality.Single));
            Assert.That(materialized.CanBeUsedAsValueInput, Is.True);
            Assert.That(materialized.ContributesValues, Is.True);
            Assert.That(materialized.HitAtCenter, Is.True);
            Assert.That(measurement.OutputBounds, Is.EqualTo(bounds.Union(new Rect(0, 0, 1, 1))));

            Assert.That(owned.DisposeCalls, Is.EqualTo(1));
            Assert.That(borrowed.DisposeCalls, Is.Zero);
            Assert.That(target.IsDisposed, Is.False);
        });
    }

    [Test]
    public void Publication_AllowsPureFanOut_ButRejectsEffectfulFanOut()
    {
        var bounds = new Rect(1, 2, 8, 6);
        using var pureNode = new DelegateNode(context =>
        {
            RenderFragmentHandle source = context.OpaqueSource(SourceDescription(bounds));
            context.Publish(source);
