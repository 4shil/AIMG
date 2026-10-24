using System.Collections.Immutable;
using System.Numerics;
using System.Runtime.InteropServices;
using Beutl.Media;

namespace Beutl.Graphics.Rendering.Requests;

internal sealed record RenderMaterializationDemandResolution(
    IReadOnlyDictionary<RenderFragmentReference, EffectiveScale> Demands,
    IReadOnlySet<RenderFragmentReference> PreviewDropEligibleMaterializations);

/// <summary>
/// Resolves cache candidates only after target dependencies, metadata, and required regions are known. It does
/// not mutate the recorded graph: substitutions and capture points refer back to the original producer, leaving
/// every fragment input and target-token edge intact.
/// </summary>
internal sealed partial class RenderCacheResolver
{
    private const int MaximumResolutionPasses = 4;

    /// <summary>
    /// Counts the final sweeps over the candidates, so a test can pin that a request none of whose candidates can
    /// capture or hit skips it.
    /// </summary>
    internal int FinalResolutionCount { get; private set; }

    public RenderCachePlanningResult Resolve(
        RenderRequest request,
        RecordedRenderGraph graph,
        RegionAnalysis regions,
        IReadOnlyList<RenderFragmentReference> roots,
        RenderCacheResolutionContext context,
        IRenderCacheLookup? lookup,
        IReadOnlySet<RenderFragmentReference>? depthRequiredFragments = null)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(graph);
        ArgumentNullException.ThrowIfNull(regions);
        ArgumentNullException.ThrowIfNull(roots);
        ValidateRequest(request, graph);

        // Fast path: when caching is inactive or there are no candidates, every candidate (if any) bypasses.
        // Skip ResolverIndex construction and fixed-point iteration completely.
        if (graph.CacheCandidates.IsDefaultOrEmpty
            || !request.Options.CachePolicy.IsEnabled
            || request.Options.Purpose is RenderRequestPurpose.Bounds or RenderRequestPurpose.HitTest
            || (!context.AllowPersistentLookup && !context.AllowCapturePublication))
        {
            RenderMaterializationDemandResolution demandResolution =
                RenderMaterializationDemandResolver.Resolve(
                    roots,
                    request.Options.OutputScale,
                    request.Options.MaxWorkingScale,
                    RenderMaterializationDemandResolver.EmptyReferences,
                    graph);
            return new RenderCachePlanningResult(
                CreateBypassResolution(graph),
                demandResolution.Demands,
                demandResolution.PreviewDropEligibleMaterializations);
        }

        var index = new ResolverIndex(graph);
        var lookupMemo = new LookupMemo(lookup, depthRequiredFragments, graph);
        var planningBoundaries = new HashSet<RenderFragmentReference>(
            ReferenceEqualityComparer.Instance);
        RenderMaterializationDemandResolution? uncachedDemandResolution = null;
        // Selecting a hit or miss changes a fragment from target replay to value
        // materialization, which can change descendant density and therefore identity.
        // Resolve every candidate independently while finding the fixed point. Parent-hit
        // supersedence is an execution selection and must not remove a child from density
        // planning before the ancestor identity that selected the hit is stable.
        for (int pass = 1; pass <= MaximumResolutionPasses; pass++)
        {
            RenderMaterializationDemandResolution demandResolution =
                RenderMaterializationDemandResolver.Resolve(
                    roots,
                    request.Options.OutputScale,
                    request.Options.MaxWorkingScale,
                    planningBoundaries,
                    graph);
            IReadOnlyDictionary<RenderFragmentReference, EffectiveScale> demands = demandResolution.Demands;
            uncachedDemandResolution ??= demandResolution;
            HashSet<RenderFragmentReference> nextPlanningBoundaries =
                ResolvePlanningBoundaries(
                    request,
                    index,
                    regions,
                    demands,
                    context,
                    lookupMemo);
            if (nextPlanningBoundaries.SetEquals(planningBoundaries))
            {
                // A candidate that could capture or hit is a planning boundary, so with none every one bypasses,
                // and neither another sweep nor the candidates' topology can change a decision.
                if (planningBoundaries.Count == 0)
                {
                    return new RenderCachePlanningResult(
                        CreateBypassResolution(graph),
                        demands,
                        demandResolution.PreviewDropEligibleMaterializations);
                }

                FinalResolutionCount++;
                RenderCacheResolution resolution = ResolveFinal(
                    request,
                    index,
                    regions,
                    demands,
                    context,
                    lookupMemo);
                return new RenderCachePlanningResult(
                    resolution,
                    demands,
                    demandResolution.PreviewDropEligibleMaterializations);
            }

            planningBoundaries = nextPlanningBoundaries;
        }

        return CreateUnstableBoundaryFallback(graph, uncachedDemandResolution!);
    }

    private static HashSet<RenderFragmentReference> ResolvePlanningBoundaries(
        RenderRequest request,
        ResolverIndex index,
        RegionAnalysis regions,
        IReadOnlyDictionary<RenderFragmentReference, EffectiveScale> materializationDemands,
        RenderCacheResolutionContext context,
        LookupMemo lookupMemo)
    {
        var result = new HashSet<RenderFragmentReference>(
            ReferenceEqualityComparer.Instance);
        Dictionary<RenderFragmentReference, RenderFragmentOutputIdentity>? identityMemo =
            context.AllowCapturePublication
                ? null
                : new(ReferenceEqualityComparer.Instance);
        foreach (RenderCacheCandidate candidate in index.Graph.CacheCandidates)
        {
            RenderFragmentReference reference = index.Graph.GetFragment(candidate.FragmentId);
            CandidateEvaluation evaluation = EvaluateCandidate(
                request,
                reference,
                regions,
                context,
                materializationDemands,
                index);
            if (!evaluation.IsEligible)
                continue;

            if (context.AllowCapturePublication)
            {
                result.Add(reference);
                continue;
            }

            RenderOutputCacheIdentity identity = CreateIdentity(
                request,
                candidate,
                reference,
                evaluation,
                context,
                materializationDemands,
                identityMemo!);
            if (context.AllowPersistentLookup
                && lookupMemo.TryGet(candidate, identity, out _))
            {
                result.Add(reference);
            }
        }

        return result;
    }

    private static RenderCacheResolution ResolveFinal(
        RenderRequest request,
        ResolverIndex index,
        RegionAnalysis regions,
        IReadOnlyDictionary<RenderFragmentReference, EffectiveScale> materializationDemands,
        RenderCacheResolutionContext context,
        LookupMemo lookupMemo)
    {
        CandidateTopology? topology =
            context.AllowPersistentLookup
            && lookupMemo.HasLookup
            && index.Graph.CacheCandidates.Length > 1
                ? index.GetTopology()
                : null;
        IReadOnlyList<RenderCacheCandidate> candidates = topology is null
            ? index.Graph.CacheCandidates
            : topology.ParentFirst;
        var identityMemo = new Dictionary<RenderFragmentReference, RenderFragmentOutputIdentity>(
            ReferenceEqualityComparer.Instance);
        var decisions = new RenderCacheDecision[index.Graph.CacheCandidates.Length];
        var selectedHits = new List<RenderCacheCandidateId>();
        foreach (RenderCacheCandidate candidate in candidates)
        {
            if (topology is not null)
            {
                RenderCacheCandidateId superseding = default;
                for (int hit = 0; hit < selectedHits.Count; hit++)
                {
                    if (topology.Descendants[selectedHits[hit]].Contains(candidate.Id))
                    {
                        superseding = selectedHits[hit];
                        break;
                    }
                }

                if (superseding.Value > 0)
                {
                    decisions[GetCandidateIndex(candidate.Id)] = Superseded(candidate);
                    continue;
                }
            }

            RenderCacheDecision decision = ResolveCandidate(
                request,
                candidate,
                index.Graph.GetFragment(candidate.FragmentId),
                regions,
                context,
                materializationDemands,
                lookupMemo,
                identityMemo,
                index);
            decisions[GetCandidateIndex(candidate.Id)] = decision;
            if (decision.Kind == RenderCacheResolutionKind.Hit)
                selectedHits.Add(candidate.Id);
        }

        return new RenderCacheResolution(ImmutableCollectionsMarshal.AsImmutableArray(decisions));
    }

    private static void ValidateRequest(
        RenderRequest request,
        RecordedRenderGraph graph)
    {
        if (request.Id != graph.RequestId)
        {
            throw new ArgumentException(
                "The recorded graph belongs to a different render request.",
                nameof(graph));
        }
        if (request.State != RenderRequestState.RegionsResolved)
        {
            throw new InvalidOperationException(
                "Render-cache resolution requires completed graph, target-dependency, metadata, and region discovery.");
        }
    }

    private static RenderCacheResolution CreateBypassResolution(RecordedRenderGraph graph)
    {
        ImmutableArray<RenderCacheCandidate> candidates = graph.CacheCandidates;
        if (candidates.IsDefaultOrEmpty)
            return new RenderCacheResolution([]);

        var decisions = new RenderCacheDecision[candidates.Length];
        foreach (RenderCacheCandidate candidate in candidates)
            decisions[GetCandidateIndex(candidate.Id)] = Bypass(candidate);

        return new RenderCacheResolution(ImmutableCollectionsMarshal.AsImmutableArray(decisions));
    }

    private static RenderCachePlanningResult CreateUnstableBoundaryFallback(
        RecordedRenderGraph graph,
        RenderMaterializationDemandResolution uncachedDemandResolution)
    {
        return new RenderCachePlanningResult(
            CreateBypassResolution(graph),
            uncachedDemandResolution.Demands,
            uncachedDemandResolution.PreviewDropEligibleMaterializations);
    }

    private static RenderCacheDecision Superseded(RenderCacheCandidate candidate)
        => new(
            candidate,
            RenderCacheResolutionKind.Superseded,
            null,
            null);

    private static int GetCandidateIndex(RenderCacheCandidateId id)
        => checked((int)id.Value - 1);

    private static RenderCacheDecision ResolveCandidate(
        RenderRequest request,
        RenderCacheCandidate candidate,
        RenderFragmentReference reference,
        RegionAnalysis regions,
        RenderCacheResolutionContext context,
        IReadOnlyDictionary<RenderFragmentReference, EffectiveScale> materializationDemands,
        LookupMemo lookupMemo,
        IDictionary<RenderFragmentReference, RenderFragmentOutputIdentity> identityMemo,
        ResolverIndex index)
    {
        CandidateEvaluation evaluation = EvaluateCandidate(
            request,
            reference,
            regions,
            context,
            materializationDemands,
            index);
        if (!evaluation.IsEligible)
            return Bypass(candidate);

        RenderOutputCacheIdentity identity = CreateIdentity(
            request,
            candidate,
            reference,
            evaluation,
            context,
            materializationDemands,
            identityMemo);

        if (context.AllowPersistentLookup
            && lookupMemo.TryGet(candidate, identity, out RenderCacheEntry? entry))
        {
            return new RenderCacheDecision(
                candidate,
                RenderCacheResolutionKind.Hit,
                null,
                entry);
        }

        if (!context.AllowCapturePublication)
            return Bypass(candidate);

        return new RenderCacheDecision(
            candidate,
            RenderCacheResolutionKind.MissCapture,
            identity,
            null);
    }

    private static RenderOutputCacheIdentity CreateIdentity(
        RenderRequest request,
        RenderCacheCandidate candidate,
        RenderFragmentReference reference,
        CandidateEvaluation evaluation,
        RenderCacheResolutionContext context,
        IReadOnlyDictionary<RenderFragmentReference, EffectiveScale> materializationDemands,
        IDictionary<RenderFragmentReference, RenderFragmentOutputIdentity> identityMemo)
        => new(
            candidate.CacheKey,
            RenderFragmentOutputIdentity.Create(
                reference,
                graphRequestId: request.Id,
                materializationDemands,
                identityMemo,
                request.Options.OutputScale,
                request.Options.MaxWorkingScale),
            evaluation.Metadata.Bounds,
            evaluation.Coverage,
            evaluation.Density,
            context.Format,
            request.Options.Intent,
            request.Options.Purpose,
            request.Options.FusionMode,
            context.DeviceContext,
            evaluation.DeviceGridOffset);

    private static CandidateEvaluation EvaluateCandidate(
        RenderRequest request,
        RenderFragmentReference reference,
        RegionAnalysis regions,
        RenderCacheResolutionContext context,
        IReadOnlyDictionary<RenderFragmentReference, EffectiveScale> materializationDemands,
        ResolverIndex index)
    {
        if (!request.Options.CachePolicy.IsEnabled || request.HasCacheDisabledInput(reference))
            return CandidateEvaluation.Bypass;
        if (request.Options.Purpose is RenderRequestPurpose.Bounds or RenderRequestPurpose.HitTest)
            return CandidateEvaluation.Bypass;
        if (!context.AllowPersistentLookup && !context.AllowCapturePublication)
            return CandidateEvaluation.Bypass;
        if (!reference.CanBeUsedAsValueInput || reference.ValueCardinality.Maximum == 0)
            return CandidateEvaluation.Bypass;
        if (reference.Kind == RenderFragmentKind.MaterializedInput
            && reference.Payload is MaterializedInputRenderFragmentPayload input
            && !BufferDimensionBudget.EngineCeiling.Fits(input.Description.Placement.DeviceBounds.Size))
        {
            return CandidateEvaluation.Bypass;
        }

        RenderFragmentId fragmentId = reference.Id
            ?? throw new InvalidOperationException("A cache candidate refers to an uncommitted fragment.");
        int fragmentIndex = checked((int)fragmentId.Value - 1);
        if (index.ContainsRawTargetWork(fragmentIndex))
            return CandidateEvaluation.Bypass;
        if (index.HasExternalTargetDependency(fragmentIndex))
            return CandidateEvaluation.Bypass;
        if (!regions.FragmentRequirements.TryGetValue(fragmentId, out RequiredRegion requirement)
            || !regions.Metadata.TryGetValue(fragmentId, out ResolvedFragmentMetadata metadata))
        {
            return CandidateEvaluation.Bypass;
        }
        if (requirement.IsEmpty)
            return CandidateEvaluation.Bypass;

        float density = ResolveMaterializationDensity(
            reference,
            materializationDemands,
            regions);
        bool isDeviceGridAffected = index.IsDeviceGridAffected(fragmentIndex);
        if (index.IsTransformDependent(fragmentIndex)
            || (isDeviceGridAffected
                && DeviceGridAlignment.NormalizePhase(context.DeviceGridOffset, density) != default))
        {
            return CandidateEvaluation.Bypass;
        }

        if (!TryResolveCacheCaptureSize(
                reference,
                regions,
                metadata,
                requirement,
                density,
                out PixelSize captureSize))
        {
            return CandidateEvaluation.Bypass;
