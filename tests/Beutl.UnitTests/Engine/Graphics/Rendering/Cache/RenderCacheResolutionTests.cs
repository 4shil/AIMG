using System.Collections.Immutable;
using Beutl.Composition;
using Beutl.Graphics;
using Beutl.Graphics.Rendering;
using Beutl.Graphics.Rendering.Cache;
using Beutl.Graphics.Rendering.Requests;
using Beutl.Graphics.Shaders;
using Beutl.Media;

namespace Beutl.UnitTests.Engine.Graphics.Rendering.Cache;

[TestFixture]
public sealed class RenderCacheResolutionTests
{
    private static readonly Rect s_bounds = new(0, 0, 64, 64);
    private static readonly RenderCacheResolutionContext s_context = new(
        RenderCacheFormatIdentity.LinearPremultipliedRgba16Float,
        new RenderCacheDeviceContextIdentity("device-a", "context-a"));

    [TestCase(false)]
    [TestCase(true)]
    public void LayerDoesNotCacheAnOptedOutDescendant(bool completeTarget)
    {
        var child = new SolidCacheNode(disableCache: true);
        using var layer = new LayerRenderNode(s_bounds);
        layer.AddChild(child);
        layer.Cache.RecordStableRequests();
        using var target = new CompleteTargetRenderNode(layer, []);
        using var renderer = CreateFrameRenderer(completeTarget ? target : layer);
        for (int i = 0; i < 8; i++)
        {
            using var raster = renderer.Rasterize();
        }
        Assert.That(child.ExecuteCount, Is.EqualTo(8), "An ancestor cache must not suppress execution of an opted-out child.");
    }

    [Test]
    public void RendererDoesNotCacheAnOptedOutDescendant()
    {
        RenderThread.Dispatcher.Invoke(() =>
        {
            SolidCacheNode? child = null;
            var drawable = new OptOutNodeDrawable(() => child = new SolidCacheNode(disableCache: true));
            using var resource = drawable.ToResource(CompositionContext.Default);
            using var renderer = new Renderer(64, 64, RenderIntent.Preview)
            {
                CacheOptions = RenderCacheOptions.Enabled,
            };
            var frame = new CompositionFrame(
                [resource],
                new TimeRange(MediaTime.Zero, MediaTime.FromSeconds(1)),
                new PixelSize(64, 64),
                null);

            for (int i = 0; i < 8; i++)
            {
                renderer.Render(frame);
            }

            Assert.That(child, Is.Not.Null);
            Assert.That(child!.ExecuteCount, Is.EqualTo(8), "Renderer must not cache an ancestor above an opted-out child.");
        });
    }

    [Test]
    public void Recorder_DeclaresOnlyWarmEnabledNodeCandidatesWithoutReadingCachePixels()
    {
        using var coldNode = new CacheableNode(disableCache: false);
        using var warmNode = new CacheableNode(disableCache: false);
        using var disabledNode = new CacheableNode(disableCache: true);
        warmNode.Cache.RecordStableRequests();
        disabledNode.Cache.RecordStableRequests();

        using var coldRequest = NewRequest();
        using var firstWarmRequest = NewRequest();
        using var secondWarmRequest = NewRequest();
        using var disabledRequest = NewRequest();
        RecordedRenderGraph cold = new RenderRequestRecorder(coldRequest).Record(coldNode);
        RecordedRenderGraph firstWarm = new RenderRequestRecorder(firstWarmRequest).Record(warmNode);
        RecordedRenderGraph secondWarm = new RenderRequestRecorder(secondWarmRequest).Record(warmNode);
        RecordedRenderGraph disabled = new RenderRequestRecorder(disabledRequest).Record(disabledNode);

        Assert.Multiple(() =>
        {
            Assert.That(cold.CacheCandidates, Is.Empty);
            Assert.That(disabled.CacheCandidates, Is.Empty);
            Assert.That(firstWarm.CacheCandidates.Length, Is.EqualTo(1));
            Assert.That(firstWarm.CacheCandidates.Single().Cache, Is.SameAs(warmNode.Cache));
            Assert.That(
                secondWarm.CacheCandidates.Single().CacheKey,
                Is.SameAs(firstWarm.CacheCandidates.Single().CacheKey));
            Assert.That(warmNode.ExecuteCount, Is.EqualTo(0));
        });
    }

    [Test]
    public void Recorder_OffersOneCandidatePerNodeEvenWhenTwoParentsShareIt()
    {
        var shared = new CacheableNode(disableCache: false);
        shared.Cache.RecordStableRequests();
        using var container = new ContainerRenderNode();
        container.AddChild(new ReferencesChildRenderNode(shared));
        container.AddChild(new ReferencesChildRenderNode(shared));

        using var request = NewRequest();
        RecordedRenderGraph graph = new RenderRequestRecorder(request).Record(container);

        Assert.That(
            graph.CacheCandidates.Count(candidate => ReferenceEquals(candidate.Cache, shared.Cache)),
            Is.EqualTo(1),
            "A shared node must offer its cache one candidate, not one per parent.");
    }

    [Test]
    public void Recorder_PreparesASharedNodeOncePerRequestAndStillRecordsEachOccurrence()
    {
        var shared = new PreparationCountingNode();
        using var container = new ContainerRenderNode();
        container.AddChild(new ReferencesChildRenderNode(shared));
        container.AddChild(new ReferencesChildRenderNode(shared));

        using var first = NewRequest();
        using var second = NewRequest();
        RecordedRenderGraph firstGraph = new RenderRequestRecorder(first).Record(container);
        RecordedRenderGraph secondGraph = new RenderRequestRecorder(second).Record(container);

        Assert.Multiple(() =>
        {
            Assert.That(
                shared.PrepareCount,
                Is.EqualTo(2),
                "PrepareForRequest runs once per request however many parents reach the node.");
            Assert.That(
                new[] { firstGraph.PublicationRoots.Length, secondGraph.PublicationRoots.Length },
                Is.All.EqualTo(2),
                "each parent still publishes the occurrence it recorded, so one call did not merge them.");
        });
    }

    // The recorder takes its node sets from a per-thread pool. A recording that failed part-way must hand them
    // back empty, or the next request would skip preparing every node the failed one had reached.
    [Test]
    public void Recorder_PreparesEveryNodeAgainAfterARecordingThatFailed()
    {
        var prepared = new PreparationCountingNode();
        var failing = new FailsWhileSetNode { Fail = true };
        using var container = new ContainerRenderNode();
        container.AddChild(prepared);
        container.AddChild(failing);

        using (RenderRequest failedRequest = NewRequest())
        {
            Assert.That(
                () => new RenderRequestRecorder(failedRequest).Record(container),
                Throws.InvalidOperationException.With.Message.EqualTo(FailsWhileSetNode.Message));
        }

        failing.Fail = false;
        using RenderRequest request = NewRequest();
        RecordedRenderGraph graph = new RenderRequestRecorder(request).Record(container);

        Assert.Multiple(() =>
        {
            Assert.That(prepared.PrepareCount, Is.EqualTo(2), "Each request prepares the node again.");
            Assert.That(graph.PublicationRoots, Has.Length.EqualTo(2));
        });
    }

    [Test]
    public void Recorder_PreparesANodeReachedWithExplicitInputsOncePerRequest()
    {
        var shared = new PreparationCountingNode();
        using var container = new ContainerRenderNode();
        container.AddChild(new ReferencesChildRenderNode(shared));
        container.AddChild(new RecordsWithExplicitInputsNode(shared));

        using var request = NewRequest();
        RecordedRenderGraph graph = new RenderRequestRecorder(request).Record(container);

        Assert.Multiple(() =>
        {
            Assert.That(shared.PrepareCount, Is.EqualTo(1));
            Assert.That(graph.PublicationRoots.Length, Is.EqualTo(2));
        });
    }

    [Test]
    public void Recorder_KeepsSiblingsCacheableAfterOneOfThemOptsOut()
    {
        var disabledNode = new CacheableNode(disableCache: true);
        var laterNode = new CacheableNode(disableCache: false);
        disabledNode.Cache.RecordStableRequests();
        laterNode.Cache.RecordStableRequests();
        using var container = new ContainerRenderNode();
        container.AddChild(disabledNode);
        container.AddChild(laterNode);

        using var request = NewRequest();
        RecordedRenderGraph graph = new RenderRequestRecorder(request).Record(container);

        Assert.That(
            graph.CacheCandidates.Select(static candidate => candidate.Cache),
            Is.EqualTo(new[] { laterNode.Cache }),
            "A container hierarchy is recorded onto one parent checkpoint, so a node opting out of the "
            + "cache must not decide for the siblings recorded after it.");
    }

    [Test]
    public void FrameCache_ColdMissPublishesAndWarmHitSkipsProducerWithPixelParity()
    {
        using var node = new SolidCacheNode();
        node.Cache.RecordStableRequests();
        using var renderer = CreateFrameRenderer(node);

        using RenderNodeRasterization cold = renderer.Rasterize();
        using RenderNodeRasterization warm = renderer.Rasterize();

        Assert.Multiple(() =>
        {
            Assert.That(cold.Bitmap, Is.Not.Null);
            Assert.That(warm.Bitmap, Is.Not.Null);
            Assert.That(node.ExecuteCount, Is.EqualTo(1));
            Assert.That(node.Cache.IsCached, Is.True);
            Assert.That(
                warm.Bitmap!.GetPixelSpan<ushort>().SequenceEqual(cold.Bitmap!.GetPixelSpan<ushort>()),
                Is.True);
        });
    }

    [Test]
    public void StaticPrefixCache_AcceptsHundredAnimatedFramesWithZeroPrefixExecution()
    {
        using var node = new SolidCacheNode();
        node.Cache.RecordStableRequests();
        using var renderer = CreateFrameRenderer(node);

        using RenderNodeRasterization first = renderer.Rasterize();
        Assert.That(node.ExecuteCount, Is.EqualTo(1),
            "the static prefix must execute exactly once on the cold frame");
        ushort[] firstPixels = first.Bitmap!.GetPixelSpan<ushort>().ToArray();

        for (int frame = 1; frame < 100; frame++)
        {
            using RenderNodeRasterization rasterization = renderer.Rasterize();
            Assert.That(
                rasterization.Bitmap!.GetPixelSpan<ushort>().SequenceEqual(firstPixels),
                Is.True,
                $"warm frame {frame} must match the cold prefix output");
        }

        Assert.Multiple(() =>
        {
            Assert.That(node.ExecuteCount, Is.EqualTo(1),
                "the static prefix must not re-execute across 100 animated frames");
            Assert.That(node.Cache.IsCached, Is.True);
        });
    }

    [Test]
    public void ExecutionFailure_RejectsEveryStagedCaptureWithoutPartialPublication()
    {
        using var root = new ContainerRenderNode();
        var completed = new SolidCacheNode();
        var failing = new SolidCacheNode(throwOnExecute: true);
        completed.Cache.RecordStableRequests();
        failing.Cache.RecordStableRequests();
        root.AddChild(completed);
        root.AddChild(failing);
        using var renderer = CreateFrameRenderer(root);

        Assert.That(() => renderer.Rasterize(), Throws.InvalidOperationException);
        Assert.Multiple(() =>
        {
            Assert.That(completed.ExecuteCount, Is.EqualTo(1));
            Assert.That(failing.ExecuteCount, Is.EqualTo(1));
            Assert.That(completed.Cache.IsCached, Is.False);
            Assert.That(failing.Cache.IsCached, Is.False);
        });
    }

    [Test]
    public void PublicationFailure_RejectsTheWholeBatch()
    {
        using var root = new ContainerRenderNode();
        var first = new SolidCacheNode();
        var invalidatedOwner = new SolidCacheNode();
        invalidatedOwner.OnExecute = invalidatedOwner.Cache.Dispose;
        first.Cache.RecordStableRequests();
        invalidatedOwner.Cache.RecordStableRequests();
        root.AddChild(first);
        root.AddChild(invalidatedOwner);
        using var renderer = CreateFrameRenderer(root);

        Assert.That(() => renderer.Rasterize(), Throws.InstanceOf<ObjectDisposedException>());
        Assert.Multiple(() =>
        {
            Assert.That(first.Cache.IsCached, Is.False);
            Assert.That(invalidatedOwner.Cache.IsCached, Is.False);
        });
    }


    [Test]
    public void AuxiliaryRequests_MayNotPublishPersistentMisses()
    {
        using var node = new SolidCacheNode();
        node.Cache.RecordStableRequests();
        using var renderer = new RenderNodeRenderer(node, new RenderNodeRenderRequest
        {
            Intent = RenderIntent.Preview,
            TargetDomain = s_bounds,
            CacheOptions = Beutl.Graphics.Rendering.Cache.RenderCacheOptions.Enabled,
        });

        using (renderer.Rasterize())
        using (renderer.Rasterize())
        {
        }

        Assert.Multiple(() =>
        {
            Assert.That(node.ExecuteCount, Is.EqualTo(2));
            Assert.That(node.Cache.IsCached, Is.False);
        });
    }

    [Test]
    public void ParentHit_SupersedesChildWithoutLookingUpOrRewritingIt()
    {
        RenderFragmentReference child = Pure();
        RenderFragmentReference parent = Pure([child]);
        using Scenario scenario = Build(
            [child, parent],
            [parent],
            [(child, "child"), (parent, "parent")]);
        RenderCacheResolution cold = Resolve(scenario);
        var lookup = new RecordingLookup();
        lookup.AddRange(GetMissCaptures(cold));

        RenderCacheResolution warmed = Resolve(scenario, lookup);
        RenderCacheDecision childDecision = GetDecision(warmed, scenario.Candidate(child));
        RenderCacheDecision parentDecision = GetDecision(warmed, scenario.Candidate(parent));

        Assert.Multiple(() =>
        {
            Assert.That(parentDecision.Kind, Is.EqualTo(RenderCacheResolutionKind.Hit));
            Assert.That(childDecision.Kind, Is.EqualTo(RenderCacheResolutionKind.Superseded));
            Assert.That(lookup.RequestedKeys, Is.EqualTo(new object[] { "parent" }));
            Assert.That(parent.Inputs.Single(), Is.SameAs(child));
            Assert.That(scenario.Graph.Fragments.Count, Is.EqualTo(2));
        });
    }

    [Test]
    public void ParentMiss_LeavesValidChildHitSelectableAndStagesTheParent()
    {
        RenderFragmentReference child = Pure();
        RenderFragmentReference parent = Pure([child], payload: new RuntimeValue(1));
        using Scenario scenario = Build(
            [child, parent],
            [parent],
            [(child, "child"), (parent, "parent")]);
        RenderCacheResolution cold = Resolve(scenario);
        var lookup = new RecordingLookup();
        lookup.Add(GetDecision(cold, scenario.Candidate(child)));

        RenderCacheResolution warmed = Resolve(scenario, lookup);

        Assert.Multiple(() =>
        {
            Assert.That(
                GetDecision(warmed, scenario.Candidate(parent)).Kind,
                Is.EqualTo(RenderCacheResolutionKind.MissCapture));
            Assert.That(
                GetDecision(warmed, scenario.Candidate(child)).Kind,
                Is.EqualTo(RenderCacheResolutionKind.Hit));
            Assert.That(GetHits(warmed).Single().Candidate.FragmentId, Is.EqualTo(child.Id));
            Assert.That(GetMissCaptures(warmed).Single().Candidate.FragmentId, Is.EqualTo(parent.Id));
            Assert.That(lookup.RequestedKeys, Is.EqualTo(new object[] { "parent", "child" }));
        });
    }

    [Test]
    public void SelectedIndex_PreservesHitAndEveryMissForTheSameProducer()
    {
        RenderFragmentReference first = Pure();
        RenderFragmentReference second = Pure();
        RenderFragmentReference third = Pure();
        using Scenario scenario = Build(
            [first, second, third],
            [first, second, third],
            [(first, "first"), (second, "second"), (third, "third")]);
        RenderCacheResolution cold = Resolve(scenario);
        RenderCacheCandidate producer = cold.Decisions[0].Candidate;
        RenderCacheCandidate secondCandidate = cold.Decisions[1].Candidate with
        {
            FragmentId = producer.FragmentId,
        };
        RenderCacheCandidate thirdCandidate = cold.Decisions[2].Candidate with
        {
            FragmentId = producer.FragmentId,
        };
        RenderOutputCacheIdentity hitIdentity = cold.Decisions[0].Identity!;
        var hitEntry = new RenderCacheEntry(hitIdentity, new object());
        var resolution = new RenderCacheResolution(
        [
            new RenderCacheDecision(
                producer,
                RenderCacheResolutionKind.Hit,
                null,
                hitEntry),
            cold.Decisions[1] with { Candidate = secondCandidate },
            cold.Decisions[2] with { Candidate = thirdCandidate },
        ]);

        int[] missDecisionIndices = resolution
            .GetMissCaptureDecisionIndices(producer.FragmentId)
            .ToArray();

        Assert.Multiple(() =>
        {
            Assert.That(resolution.Decisions.Select(static decision => decision.Candidate.Id.Value),
                Is.EqualTo(new long[] { 1, 2, 3 }));
            Assert.That(GetHits(resolution), Has.Length.EqualTo(1));
            Assert.That(resolution.MissCaptureCount, Is.EqualTo(2));
            Assert.That(resolution.TryGetHit(producer.FragmentId, out RenderCacheDecision hit), Is.True);
            Assert.That(hit.HitEntry, Is.SameAs(hitEntry));
            Assert.That(missDecisionIndices, Is.EqualTo(new[] { 1, 2 }));
            Assert.That(
                GetDecision(resolution, thirdCandidate.Id).Candidate,
                Is.SameAs(thirdCandidate));
        });
    }

    [TestCase("TargetCommand")]
    [TestCase("RawTargetScope")]
    [TestCase("TargetCapture")]
    public void TargetAndRawCandidates_BypassWhilePureChildrenRemainSelectable(
        string boundaryKindName)
    {
        RenderFragmentKind boundaryKind = Enum.Parse<RenderFragmentKind>(boundaryKindName);
        RenderFragmentReference child = Pure();
        RenderFragmentReference boundary = Boundary(boundaryKind, child);
        RenderFragmentReference[] roots = boundaryKind == RenderFragmentKind.TargetCapture
            ? [child, boundary]
            : [boundary];
        using Scenario scenario = Build(
            [child, boundary],
            roots,
            [(child, "child"), (boundary, "boundary")]);
        RenderCacheResolution cold = Resolve(scenario);
        var lookup = new RecordingLookup();
        RenderCacheDecision coldChildDecision = GetDecision(cold, scenario.Candidate(child));
        Assert.That(coldChildDecision.Kind, Is.EqualTo(RenderCacheResolutionKind.MissCapture));
        lookup.Add(coldChildDecision);

        RenderCacheResolution warmed = Resolve(scenario, lookup);
        RenderCacheDecision boundaryDecision = GetDecision(warmed, scenario.Candidate(boundary));
        RenderCacheDecision childDecision = GetDecision(warmed, scenario.Candidate(child));

        Assert.Multiple(() =>
        {
            Assert.That(boundaryDecision.Kind, Is.EqualTo(RenderCacheResolutionKind.Bypass));
            Assert.That(childDecision.Kind, Is.EqualTo(RenderCacheResolutionKind.Hit));
        });
    }

    [Test]
    public void CompleteIdentity_InvalidatesCoverageDensityFormatPurposeDeviceContextAndBounds()
    {
        using Scenario baseline = SingleCandidate();
        RenderCacheResolution cold = Resolve(baseline);
        var lookup = new RecordingLookup();
        lookup.Add(GetMissCaptures(cold).Single());

        AssertMiss(SingleCandidate(requestedRegion: new Rect(0, 0, 32, 64)), s_context, lookup);
        AssertMiss(SingleCandidate(outputScale: 2), s_context, lookup);
        AssertMiss(
            SingleCandidate(),
            new RenderCacheResolutionContext(
                new RenderCacheFormatIdentity("RGBA8", "Premultiplied", "LinearSrgb"),
                s_context.DeviceContext),
            lookup);
        AssertMiss(SingleCandidate(purpose: RenderRequestPurpose.Auxiliary), s_context, lookup);
        AssertMiss(
            SingleCandidate(),
            new RenderCacheResolutionContext(
                s_context.Format,
                new RenderCacheDeviceContextIdentity("device-b", "context-a")),
            lookup);
        AssertMiss(
            SingleCandidate(),
            new RenderCacheResolutionContext(
                s_context.Format,
                new RenderCacheDeviceContextIdentity("device-a", "context-b")),
            lookup);
        AssertMiss(SingleCandidate(bounds: new Rect(0, 0, 63, 64)), s_context, lookup);
    }

    [Test]
    public void BinderFreeShaderIdentity_ReusesAcrossUnobservedSharedStageRequirement()
    {
        ShaderDescription description = ShaderDescription.CurrentPixel(
            "half4 apply(half4 color) { return color; }");
        using Scenario baseline = ShaderFanOut(description, widenSiblingRequirement: false);
        RenderCacheResolution cold = Resolve(baseline);
        var lookup = new RecordingLookup();
        lookup.Add(GetMissCaptures(cold).Single());

        using Scenario expanded = ShaderFanOut(description, widenSiblingRequirement: true);
        RenderCacheResolution resolution = Resolve(expanded, lookup);

        Assert.Multiple(() =>
        {
            Assert.That(
                expanded.Regions.GetFragmentRequirement(expanded.Named("shared")),
                Is.Not.EqualTo(baseline.Regions.GetFragmentRequirement(baseline.Named("shared"))));
            Assert.That(GetHits(resolution), Has.Length.EqualTo(1));
            Assert.That(resolution.MissCaptureCount, Is.Zero);
        });
    }

    [Test]
    public void BinderFreeCandidateIdentity_ReusesWhenExternalReusableSiblingChangesSharedRequirement()
    {
        using Scenario baseline = ExternalReusableShaderFanOut(widenSiblingRequirement: false);
        RenderCacheResolution cold = Resolve(baseline);
        var lookup = new RecordingLookup();
        lookup.Add(GetMissCaptures(cold).Single());

        using Scenario expanded = ExternalReusableShaderFanOut(widenSiblingRequirement: true);
        RenderCacheResolution resolution = Resolve(expanded, lookup);

        Assert.Multiple(() =>
        {
            Assert.That(
                expanded.Regions.GetFragmentRequirement(expanded.Named("candidate")),
                Is.EqualTo(baseline.Regions.GetFragmentRequirement(baseline.Named("candidate"))));
            Assert.That(
                baseline.Regions.GetFragmentRequirement(baseline.Named("producer")),
                Is.EqualTo(RequiredRegion.Region(new Rect(16, 16, 16, 16))));
            Assert.That(
                expanded.Regions.GetFragmentRequirement(expanded.Named("producer")),
                Is.EqualTo(RequiredRegion.Region(new Rect(8, 8, 32, 32))));
            Assert.That(GetHits(resolution), Has.Length.EqualTo(1));
            Assert.That(resolution.MissCaptureCount, Is.Zero);
        });
    }

    [Test]
    public void GridSensitiveIdentity_DistinguishesIntegralDestinationTranslations()
    {
        ShaderDescription description = ShaderDescription.CurrentPixel(
            "half4 apply(half4 color) { return color; }");
        var firstContext = new RenderCacheResolutionContext(
            s_context.Format,
            s_context.DeviceContext,
            deviceGridOffset: new Vector(1, 1));
        var secondContext = new RenderCacheResolutionContext(
            s_context.Format,
            s_context.DeviceContext,
            deviceGridOffset: new Vector(2, 2));
        var lookup = new RecordingLookup();
        using (Scenario first = ShaderCandidate(description))
        {
            RenderCacheResolution cold = Resolve(first, context: firstContext);
            lookup.AddRange(GetMissCaptures(cold));
        }

        using Scenario second = ShaderCandidate(description);
        RenderCacheResolution moved = Resolve(second, lookup, secondContext);

        Assert.Multiple(() =>
        {
            Assert.That(GetHits(moved), Is.Empty);
            Assert.That(moved.MissCaptureCount, Is.EqualTo(1));
        });
    }

    [TestCase(2f, 2f)]
    [TestCase(1.5f, 1.5f)]
    public void DivergentFanOut_ColdAndWarmCacheUseHighestCappedDensity(
        float maxWorkingScale,
        float expectedDensity)
    {
        RenderFragmentReference source = Pure();
        RenderFragmentReference unitScale = FixedScaleMap(source, 1, 1);
        RenderFragmentReference doubleScale = FixedScaleMap(source, 2, expectedDensity);
        using Scenario scenario = Build(
            [source, unitScale, doubleScale],
            [unitScale, doubleScale],
            [(source, "source")],
            maxWorkingScale: maxWorkingScale);

        RenderCacheResolution cold = Resolve(scenario);
        RenderCacheDecision capture = GetMissCaptures(cold).Single();
        var lookup = new RecordingLookup();
        lookup.Add(capture);

        RenderCacheResolution warm = Resolve(scenario, lookup);
        RenderCacheDecision decision = GetDecision(warm, scenario.Candidate(source));

        Assert.Multiple(() =>
        {
            Assert.That(capture.Identity!.Density, Is.EqualTo(expectedDensity));
            Assert.That(decision.Kind, Is.EqualTo(RenderCacheResolutionKind.Hit));
            Assert.That(decision.HitEntry!.Identity.Density, Is.EqualTo(expectedDensity));
        });
    }

    [Test]
    public void MaterializationDemands_OpacityMaskDependencyUsesActiveTargetDensity()
    {
        RenderFragmentReference primary = Pure(scale: EffectiveScale.At(0.5f));
        RenderFragmentReference maskDependency = Pure();
        var opacityMask = new RenderFragmentReference(
            RenderFragmentKind.OpacityMask,
            s_bounds,
            EffectiveScale.At(0.5f),
            RenderValueCardinality.Single,
            contributesValuesToTarget: true,
            canBeUsedAsValueInput: true,
            hasTargetEffects: false,
            hasOpaqueExternalWork: false,
            [primary, maskDependency],
            payload: null,
            RenderFragmentHitTest.Bounds);

        IReadOnlyDictionary<RenderFragmentReference, EffectiveScale> demands =
            ResolveSyntheticDemands(
                [opacityMask],
                outputScale: 1,
                maxWorkingScale: float.PositiveInfinity,
                cacheBoundaries: ImmutableHashSet<RenderFragmentReference>.Empty).Demands;

        Assert.Multiple(() =>
        {
            Assert.That(demands[opacityMask], Is.EqualTo(EffectiveScale.At(0.5f)));
            Assert.That(demands[primary], Is.EqualTo(EffectiveScale.At(0.5f)));
            Assert.That(demands[maskDependency], Is.EqualTo(EffectiveScale.At(1)));
        });
    }

    [Test]
    public void MaterializationDemands_CachedOpacityMaskDependencyUsesValueDensity()
    {
        RenderFragmentReference primary = Pure(scale: EffectiveScale.At(0.5f));
        RenderFragmentReference maskDependency = Pure();
        var opacityMask = new RenderFragmentReference(
            RenderFragmentKind.OpacityMask,
            s_bounds,
            EffectiveScale.At(0.5f),
            RenderValueCardinality.Single,
            contributesValuesToTarget: true,
            canBeUsedAsValueInput: true,
            hasTargetEffects: false,
            hasOpaqueExternalWork: false,
            [primary, maskDependency],
            payload: null,
            RenderFragmentHitTest.Bounds);
        var boundaries = new HashSet<RenderFragmentReference>(
            ReferenceEqualityComparer.Instance)
        {
            opacityMask,
        };

        IReadOnlyDictionary<RenderFragmentReference, EffectiveScale> demands =
            ResolveSyntheticDemands(
                [opacityMask],
                outputScale: 1,
                maxWorkingScale: float.PositiveInfinity,
                boundaries).Demands;

        Assert.Multiple(() =>
        {
            Assert.That(demands[opacityMask], Is.EqualTo(EffectiveScale.At(0.5f)));
            Assert.That(demands[primary], Is.EqualTo(EffectiveScale.At(0.5f)));
            Assert.That(demands[maskDependency], Is.EqualTo(EffectiveScale.At(0.5f)));
        });
    }




    [Test]
    public void OpacityMaskIdentity_IncludesUnboundedDependencyMaterializationDemand()
    {
        using Scenario unitScale = OpacityMaskCandidate(outputScale: 1);
        using Scenario doubleScale = OpacityMaskCandidate(outputScale: 2);
        ImmutableArray<RenderFragmentReference> unitRoots =
            RenderRequestCompiler.ResolveRoots(unitScale.Graph);
        ImmutableArray<RenderFragmentReference> doubleRoots =
            RenderRequestCompiler.ResolveRoots(doubleScale.Graph);
        IReadOnlyDictionary<RenderFragmentReference, EffectiveScale> unitDemands =
            RenderMaterializationDemandResolver.Resolve(
                unitRoots,
                outputScale: 1,
                maxWorkingScale: float.PositiveInfinity,
                cacheBoundaries: ImmutableHashSet<RenderFragmentReference>.Empty,
                unitScale.Graph).Demands;
        IReadOnlyDictionary<RenderFragmentReference, EffectiveScale> doubleDemands =
            RenderMaterializationDemandResolver.Resolve(
                doubleRoots,
                outputScale: 2,
                maxWorkingScale: float.PositiveInfinity,
                cacheBoundaries: ImmutableHashSet<RenderFragmentReference>.Empty,
                doubleScale.Graph).Demands;

        RenderFragmentOutputIdentity unitIdentity = RenderFragmentOutputIdentity.Create(
            unitRoots.Single(),
            unitScale.Graph.RequestId,
            unitDemands);
        RenderFragmentOutputIdentity doubleIdentity = RenderFragmentOutputIdentity.Create(
            doubleRoots.Single(),
            doubleScale.Graph.RequestId,
            doubleDemands);

        Assert.Multiple(() =>
        {
            Assert.That(
                unitDemands[unitScale.Named("dependency")],
                Is.EqualTo(EffectiveScale.At(1)));
            Assert.That(
                doubleDemands[doubleScale.Named("dependency")],
                Is.EqualTo(EffectiveScale.At(2)));
            Assert.That(doubleIdentity, Is.Not.EqualTo(unitIdentity));
        });
    }

    [Test]
    public void SingleCandidate_ColdAndWarmConvergeWithinTwoPassesAndProbeLookupOnce()
    {
        using Scenario scenario = SingleCandidate();
        var lookup = new RecordingLookup();

        RenderCachePlanningResult cold = ResolvePlanning(scenario, lookup);
        Assert.Multiple(() =>
        {
            Assert.That(cold.Resolution.MissCaptureCount, Is.EqualTo(1));
            Assert.That(lookup.RequestedKeys, Is.EqualTo(new object[] { "source" }));
        });

        lookup.Add(GetMissCaptures(cold.Resolution).Single());
        lookup.RequestedKeys.Clear();
        RenderCachePlanningResult warm = ResolvePlanning(scenario, lookup);

        Assert.Multiple(() =>
        {
            Assert.That(GetHits(warm.Resolution), Has.Length.EqualTo(1));
            Assert.That(lookup.RequestedKeys, Is.EqualTo(new object[] { "source" }));
        });
    }

    [Test]
    public void LookupOnlyStableHit_ConvergesInTwoPassesWithOneUnderlyingProbe()
    {
        using Scenario scenario = SingleCandidate();
        RenderCachePlanningResult cold = ResolvePlanning(scenario);
        var lookup = new RecordingLookup();
        lookup.Add(GetMissCaptures(cold.Resolution).Single());
        var lookupOnlyContext = new RenderCacheResolutionContext(
            s_context.Format,
            s_context.DeviceContext,
            allowPersistentLookup: true,
            allowCapturePublication: false);

        RenderCachePlanningResult result = ResolvePlanning(
            scenario,
            lookup,
            lookupOnlyContext);

        Assert.Multiple(() =>
        {
            Assert.That(GetHits(result.Resolution), Has.Length.EqualTo(1));
            Assert.That(result.Resolution.MissCaptureCount, Is.Zero);
            Assert.That(lookup.RequestedKeys, Is.EqualTo(new object[] { "source" }));
        });
    }

    [Test]
    public void FourPassBoundaryCascade_FallsBackWithUncachedDemandsAndReportsTheCap()
    {
        RenderFragmentReference source = Pure();
        RenderFragmentReference fourth = ValueReplayMap(
            source,
            EffectiveScale.At(0.0625f),
            "fourth-runtime");
        RenderFragmentReference third = ValueReplayMap(
            fourth,
            EffectiveScale.At(0.125f),
            "third-runtime");
        RenderFragmentReference second = ValueReplayMap(
            third,
            EffectiveScale.At(0.25f),
            "second-runtime");
        RenderFragmentReference first = ValueReplayMap(
            second,
            EffectiveScale.At(0.5f),
            "first-runtime");
        using Scenario scenario = Build(
            [source, fourth, third, second, first],
            [first],
            [
                (fourth, "fourth"),
                (third, "third"),
                (second, "second"),
                (first, "first"),
            ],
            names: new Dictionary<string, RenderFragmentReference>
            {
                ["source"] = source,
            });
        var lookup = new DelayedIdentityHitLookup(
            new Dictionary<object, int>
            {
                ["first"] = 1,
                ["second"] = 2,
                ["third"] = 3,
                ["fourth"] = 4,
            });
        var lookupOnlyContext = new RenderCacheResolutionContext(
            s_context.Format,
            s_context.DeviceContext,
            allowPersistentLookup: true,
            allowCapturePublication: false);

        RenderCachePlanningResult result = ResolvePlanning(
            scenario,
            lookup,
            lookupOnlyContext);

        Assert.Multiple(() =>
        {
            Assert.That(
                result.Resolution.Decisions,
                Has.All.Property(nameof(RenderCacheDecision.Kind))
                    .EqualTo(RenderCacheResolutionKind.Bypass));
            Assert.That(
                result.MaterializationDemands[scenario.Named("source")],
                Is.EqualTo(EffectiveScale.At(1)));
        });
    }

    [Test]
    public void OpacityMaskCacheBoundary_ColdAndWarmCrossDensityUseStableValueDemand()
    {
        using Scenario coldScenario = OpacityMaskCandidate(outputScale: 1);
        RenderCachePlanningResult cold = ResolvePlanning(coldScenario);
        var lookup = new RecordingLookup();
        lookup.Add(GetMissCaptures(cold.Resolution).Single());

        using Scenario warmScenario = OpacityMaskCandidate(outputScale: 2);
        RenderCachePlanningResult warm = ResolvePlanning(warmScenario, lookup);

        Assert.Multiple(() =>
        {
            Assert.That(
                cold.MaterializationDemands[coldScenario.Named("dependency")],
                Is.EqualTo(EffectiveScale.At(0.5f)));
            Assert.That(
                warm.MaterializationDemands[warmScenario.Named("dependency")],
                Is.EqualTo(EffectiveScale.At(0.5f)));
            Assert.That(GetHits(warm.Resolution), Has.Length.EqualTo(1));
            Assert.That(
                GetHits(warm.Resolution).Single().Identity,
                Is.EqualTo(GetMissCaptures(cold.Resolution).Single().Identity));
        });
    }

    [Test]
    public void LookupOnlyBoundaryCycle_FallsBackToUncachedReplayDemands()
    {
        using Scenario scenario = OpacityMaskCandidate(outputScale: 1);
        var lookup = new FirstIdentityOnlyLookup();
        var lookupOnlyContext = new RenderCacheResolutionContext(
            s_context.Format,
            s_context.DeviceContext,
            allowPersistentLookup: true,
            allowCapturePublication: false);

        RenderCachePlanningResult result = ResolvePlanning(
            scenario,
            lookup,
            lookupOnlyContext);

        Assert.Multiple(() =>
        {
            Assert.That(GetHits(result.Resolution), Is.Empty);
            Assert.That(result.Resolution.MissCaptureCount, Is.Zero);
            Assert.That(
                result.Resolution.Decisions.Single().Kind,
                Is.EqualTo(RenderCacheResolutionKind.Bypass));
            Assert.That(
                result.MaterializationDemands[scenario.Named("dependency")],
                Is.EqualTo(EffectiveScale.At(1)));
        });
    }

    [Test]
    public void NestedValueReplayCaches_WarmParentHitUsesRawPlanningBoundaries()
    {
        RenderFragmentReference dependency = Pure();
        RenderFragmentReference child = ValueReplayMap(dependency, EffectiveScale.At(1), "child");
        RenderFragmentReference parent = ValueReplayMap(child, EffectiveScale.At(0.5f), "parent");
        using Scenario scenario = Build(
            [dependency, child, parent],
            [parent],
            [(child, "child"), (parent, "parent")],
            names: new Dictionary<string, RenderFragmentReference>
            {
                ["dependency"] = dependency,
                ["child"] = child,
                ["parent"] = parent,
            });
        RenderCachePlanningResult cold = ResolvePlanning(scenario);
        var lookup = new RecordingLookup();
        lookup.AddRange(GetMissCaptures(cold.Resolution));

        RenderCachePlanningResult warm = ResolvePlanning(scenario, lookup);

        Assert.Multiple(() =>
        {
            Assert.That(
                GetDecision(warm.Resolution, scenario.Candidate("parent")).Kind,
                Is.EqualTo(RenderCacheResolutionKind.Hit));
            Assert.That(
                GetDecision(warm.Resolution, scenario.Candidate("child")).Kind,
                Is.EqualTo(RenderCacheResolutionKind.Superseded));
            Assert.That(
                warm.MaterializationDemands[scenario.Named("dependency")],
                Is.EqualTo(EffectiveScale.At(1)));
        });
    }

    [Test]
    public void PlanningBoundaryThatBecomesIneligible_IsRemovedFromFinalDemands()
    {
        var expandedBounds = new Rect(0, 0, 12_000, 1);
        var parentBounds = new Rect(0, 0, 32, 32);
        RenderFragmentReference dependency = Pure();
        RenderBoundsContract expandChild = RenderBoundsContract.Create(
            static _ => new Rect(0, 0, 12_000, 1),
            static _ => s_bounds);
        RenderFragmentReference child = ValueReplayMap(
            dependency,
            EffectiveScale.Unbounded,
            "expanding-child",
            expandedBounds,
            expandChild);
        RenderBoundsContract shrinkToParent = RenderBoundsContract.CreateFullInput(
            static _ => new Rect(0, 0, 32, 32));
        RenderFragmentReference parent = ValueReplayMap(
            child,
            EffectiveScale.At(2),
            "shrink-parent",
            parentBounds,
            shrinkToParent);
        using Scenario scenario = Build(
            [dependency, child, parent],
            [parent],
            [(child, "child"), (parent, "parent")],
            names: new Dictionary<string, RenderFragmentReference>
            {
                ["dependency"] = dependency,
                ["child"] = child,
                ["parent"] = parent,
            },
            cacheRules: new RenderCacheRules(MaxPixels: 20_000, MinPixels: 1));

        RenderCachePlanningResult result = ResolvePlanning(scenario);

        Assert.Multiple(() =>
        {
            Assert.That(
                GetDecision(result.Resolution, scenario.Candidate("parent")).Kind,
                Is.EqualTo(RenderCacheResolutionKind.MissCapture));
            Assert.That(
                GetDecision(result.Resolution, scenario.Candidate("child")).Kind,
                Is.EqualTo(RenderCacheResolutionKind.Bypass));
            Assert.That(
                result.MaterializationDemands[scenario.Named("dependency")],
                Is.EqualTo(EffectiveScale.At(2)));
        });
    }

    [Test]
    public void MaterializationDemands_TargetCommandLayerUsesConcreteInputSupply()
    {
        RenderFragmentReference denseInput = Pure(scale: EffectiveScale.At(2));
        var layer = new RenderFragmentReference(
            RenderFragmentKind.Layer,
            s_bounds,
            EffectiveScale.Unbounded,
            RenderValueCardinality.Single,
            contributesValuesToTarget: true,
            canBeUsedAsValueInput: true,
            hasTargetEffects: true,
            hasOpaqueExternalWork: false,
            [denseInput],
            payload: null,
            RenderFragmentHitTest.Bounds);
        var command = new RenderFragmentReference(
            RenderFragmentKind.TargetCommand,
            s_bounds,
            EffectiveScale.Unbounded,
            RenderValueCardinality.None,
            contributesValuesToTarget: false,
            canBeUsedAsValueInput: false,
            hasTargetEffects: true,
            hasOpaqueExternalWork: false,
            [layer],
            payload: null,
            RenderFragmentHitTest.None);

        IReadOnlyDictionary<RenderFragmentReference, EffectiveScale> demands =
            ResolveSyntheticDemands(
                [command],
                outputScale: 1,
                maxWorkingScale: float.PositiveInfinity,
                cacheBoundaries: ImmutableHashSet<RenderFragmentReference>.Empty).Demands;

        Assert.Multiple(() =>
        {
            Assert.That(demands[layer], Is.EqualTo(EffectiveScale.At(2)));
            Assert.That(demands[denseInput], Is.EqualTo(EffectiveScale.At(2)));
        });
    }

    [Test]
    public void MaterializationDemands_AnInputLogicalScopeCarriesItsDeclaredDemandBackwards()
    {
        RenderFragmentReference leaf = Pure();
        RenderFragmentReference scope = AuthoredTargetScope(
            leaf,
            RenderScaleContract.MapInputSupply(ReduceSupplyByFour, QuadrupleDemand),
            RenderScopeTransformSpace.InputLogical);

        IReadOnlyDictionary<RenderFragmentReference, EffectiveScale> demands =
            ResolveSyntheticDemands(
                [scope],
                outputScale: 1,
                maxWorkingScale: float.PositiveInfinity,
                cacheBoundaries: ImmutableHashSet<RenderFragmentReference>.Empty).Demands;

        Assert.That(demands[leaf], Is.EqualTo(EffectiveScale.At(4)));
    }

    [Test]
    public void MaterializationDemands_AnAmbientTargetScopeLeavesTheDemandAlone()
    {
        RenderFragmentReference leaf = Pure();
        RenderFragmentReference scope = AuthoredTargetScope(
            leaf,
            RenderScaleContract.MapInputSupply(ReduceSupplyByFour, QuadrupleDemand),
            RenderScopeTransformSpace.AmbientTarget);

        IReadOnlyDictionary<RenderFragmentReference, EffectiveScale> demands =
            ResolveSyntheticDemands(
                [scope],
                outputScale: 1,
                maxWorkingScale: float.PositiveInfinity,
                cacheBoundaries: ImmutableHashSet<RenderFragmentReference>.Empty).Demands;

        Assert.That(demands[leaf], Is.EqualTo(EffectiveScale.At(1)));
    }

    [Test]
    public void MaterializationDemands_RawTargetScopeCarriesItsDeclaredDemandBackwards()
    {
        RenderFragmentReference leaf = Pure();
        RenderFragmentReference scope = RawTargetScope(
            leaf,
            RenderScaleContract.MapInputSupply(ReduceSupplyByFour, QuadrupleDemand));

        IReadOnlyDictionary<RenderFragmentReference, EffectiveScale> demands =
            ResolveSyntheticDemands(
                [scope],
                outputScale: 1,
                maxWorkingScale: float.PositiveInfinity,
                cacheBoundaries: ImmutableHashSet<RenderFragmentReference>.Empty).Demands;

        Assert.That(demands[leaf], Is.EqualTo(EffectiveScale.At(4)));
    }

    [Test]
    public void MaterializationDemands_RawTargetScopeWithoutABackwardMapLeavesTheDemandAlone()
    {
        RenderFragmentReference leaf = Pure();
        RenderFragmentReference scope = RawTargetScope(
            leaf,
            RenderScaleContract.MapInputSupplyPreservingDemand(ReduceSupplyByFour));

        IReadOnlyDictionary<RenderFragmentReference, EffectiveScale> demands =
            ResolveSyntheticDemands(
                [scope],
                outputScale: 1,
                maxWorkingScale: float.PositiveInfinity,
                cacheBoundaries: ImmutableHashSet<RenderFragmentReference>.Empty).Demands;

        Assert.That(demands[leaf], Is.EqualTo(EffectiveScale.At(1)));
    }

    [TestCase(4f)]
    [TestCase(float.PositiveInfinity)]
    public void MaterializationDemands_UpscalingTransformStaysWithinWorkingAndBufferCeilings(
        float maxWorkingScale)
    {
        var bounds = new Rect(0, 0, 8, 6);
        RenderFragmentReference leaf = Pure(bounds: bounds);
        var layer = new RenderFragmentReference(
            RenderFragmentKind.Layer,
            bounds,
            EffectiveScale.Unbounded,
            RenderValueCardinality.Single,
            contributesValuesToTarget: true,
            canBeUsedAsValueInput: true,
            hasTargetEffects: true,
            hasOpaqueExternalWork: false,
            [leaf],
            new LayerRenderFragmentPayload(bounds),
            RenderFragmentHitTest.Bounds);
        RenderFragmentReference transform = ValueReplayMap(
            layer,
            EffectiveScale.Unbounded,
            "upscale",
            scaleContract: RenderScaleContract.MapInputSupply(
                static supply => supply,
                ScaleDemandByOneMillion));

        IReadOnlyDictionary<RenderFragmentReference, EffectiveScale> demands =
            ResolveSyntheticDemands(
                [transform],
                outputScale: 1,
                maxWorkingScale: maxWorkingScale,
                cacheBoundaries: ImmutableHashSet<RenderFragmentReference>.Empty).Demands;
