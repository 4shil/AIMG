using System.Collections.Immutable;

namespace Beutl.Graphics.Rendering.Requests;

internal sealed partial class RegionAnalyzer
{
    /// <summary>
    /// Resolves forward metadata and measures the request, without deriving any region requirement.
    /// </summary>
    /// <remarks>
    /// Resolving forward metadata mutates the symbolic fragment bounds that target-scope lowering reads, so a
    /// caller that goes on to compile must re-lower and call <see cref="Analyze"/> when any symbolic metadata
    /// changed. Requirements derived here would come from the pre-mutation dependency plan and be discarded, so
    /// this entry point does not spend the propagation that produces them.
    /// </remarks>
    public RenderNodeMeasurement ResolveMeasurement(
        RenderRequestOptions options,
        IReadOnlyList<RenderFragmentReference> roots,
        TargetDependencyPlan targetDependencies)
        => ResolveMeasurementPass(options, roots, targetDependencies).Measurement;

    internal MetadataPass ResolveMeasurementPass(
        RenderRequestOptions options,
        IReadOnlyList<RenderFragmentReference> roots,
        TargetDependencyPlan targetDependencies)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(roots);

        return ResolveMetadataPass(options, roots, targetDependencies);
    }

    public RegionAnalysis Analyze(
        RenderRequestOptions options,
        IReadOnlyList<RenderFragmentReference> roots,
        TargetDependencyPlan targetDependencies)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(roots);

        MetadataPass pass = ResolveMetadataPass(options, roots, targetDependencies);
        return AnalyzeFromMetadataPass(options, roots, targetDependencies, pass);
    }

    internal RegionAnalysis AnalyzeFromMetadataPass(
        RenderRequestOptions options,
        IReadOnlyList<RenderFragmentReference> roots,
        TargetDependencyPlan targetDependencies,
        MetadataPass pass)
    {
        ImmutableArray<RenderFragmentReference> topologicalOrder = pass.TopologicalOrder;
        ImmutableHashSet<RenderFragmentId> backingTargetBackdropCaptures = pass.BackingTargetBackdropCaptures;
        Rect?[] targetDomains = pass.TargetDomains;
        IReadOnlyDictionary<RenderFragmentId, ResolvedFragmentMetadata> metadata = pass.Metadata;
        RenderNodeMeasurement measurement = pass.Measurement;
        Rect finalCommitBounds = options.RequestedRegion switch
        {
            { Width: 0 } empty => empty,
            { Height: 0 } empty => empty,
            { } requested => requested.Intersect(measurement.OutputBounds),
            null => measurement.OutputBounds,
        };
        _ = RequiredRegion.Region(finalCommitBounds);

        int capacity = pass.MaxFragmentIndex;
        if (topologicalOrder.IsDefaultOrEmpty || capacity == 0)
        {
            return new RegionAnalysis(
                measurement,
                finalCommitBounds,
                DenseFragmentMap<RequiredRegion>.Empty,
                DenseFragmentMap<RequiredRegion>.Empty,
                metadata,
                backingTargetBackdropCaptures,
                isPreviewWorkingScaleClamped: false);
        }

        var fragmentRequirements = new RequiredRegion[capacity];
        for (int i = 0; i < roots.Count; i++)
        {
            RenderFragmentReference root = roots[i];
            RequiredRegion requirement = GetRootRequirement(
                root,
                finalCommitBounds,
                options.TargetDomain,
                options.OutputScale);
            UnionRequirement(fragmentRequirements, GetIndex(root), requirement);
        }

        var targetRequirements = new RequiredRegion[capacity];
        RenderFragmentReference?[] referencesById = pass.ReferencesById;
        ImmutableArray<TargetScopePlan> targetScopes = targetDependencies.Scopes;

        int[]? tokenProducers = null;
        int[]? scopeAncestorScratch = null;
        int[]? destinationPathScratch = null;
        int remainingPasses = checked(topologicalOrder.Length + targetDependencies.Steps.Length + 1);
        bool hasAnyTargetRequirement = false;
        bool hasAnyNonEmptyTargetRequirement = false;
        bool changed;
        do
        {
            changed = PropagateFragmentRequirements(
                topologicalOrder,
                targetDomains,
                fragmentRequirements,
                targetRequirements,
                ref hasAnyTargetRequirement,
                ref hasAnyNonEmptyTargetRequirement);

            if (hasAnyNonEmptyTargetRequirement && !targetDependencies.Steps.IsDefaultOrEmpty)
            {
                tokenProducers ??= BuildTokenProducerIndex(targetDependencies.Steps);
                changed |= PropagateTargetTokenRequirements(
                    targetDependencies,
                    tokenProducers,
                    targetScopes,
                    referencesById,
                    targetRequirements,
                    fragmentRequirements,
                    ref scopeAncestorScratch,
                    ref destinationPathScratch);
            }
            else
            {
                // Without any non-empty target token consumer, one reverse topological pass is exact.
                break;
            }

            remainingPasses--;
            if (changed && remainingPasses == 0)
            {
                throw new InvalidOperationException(
                    "Target-token region propagation did not converge within the finite request graph.");
            }
        }
        while (changed);

        var fragmentRegionEntries = new DenseFragmentMap<RequiredRegion>.Entry[capacity];
        DenseFragmentMap<RequiredRegion>.Entry[]? targetAccessEntries = hasAnyTargetRequirement
            ? new DenseFragmentMap<RequiredRegion>.Entry[capacity]
            : null;
        int targetAccessCount = 0;

        bool checkWorkingScale = options.CanReportPreviewWorkingScaleClamp;
        bool isWorkingScaleClamped = false;
        UncappedWorkingScaleResolver? uncapped = null;
        for (int i = 0; i < topologicalOrder.Length; i++)
        {
            RenderFragmentReference reference = topologicalOrder[i];
            int idx = GetIndex(reference);
            RequiredRegion requirement = GetRequirement(fragmentRequirements, idx);
            fragmentRegionEntries[idx] = new DenseFragmentMap<RequiredRegion>.Entry
            {
                HasValue = true,
                Value = requirement,
            };

            if (targetAccessEntries is not null && targetRequirements[idx].IsInitialized)
            {
                targetAccessEntries[idx] = new DenseFragmentMap<RequiredRegion>.Entry
                {
                    HasValue = true,
                    Value = targetRequirements[idx],
                };
                targetAccessCount++;
            }

            // A buffer budget can leave the working scale below the preview ceiling. Check nonempty
            // requirements before cache lookup so the diagnostic also covers cached contributions.
            if (checkWorkingScale && !isWorkingScaleClamped && !requirement.IsEmpty
                && !reference.EffectiveScale.IsUnbounded && reference.EffectiveScale.Value == options.MaxWorkingScale
                && HasFilterEffectWorkingScale(reference))
            {
                uncapped ??= new UncappedWorkingScaleResolver(options.OutputScale);
                isWorkingScaleClamped = uncapped.IsClamped(reference, requirement.ResolveWithin(reference.Bounds));
            }
        }

        RenderRequestId requestId = pass.RequestId;
        var fragmentRegions = new DenseFragmentMap<RequiredRegion>(
            requestId,
            fragmentRegionEntries,
            topologicalOrder.Length);
        IReadOnlyDictionary<RenderFragmentId, RequiredRegion> targetAccessRegions = targetAccessCount == 0
            ? DenseFragmentMap<RequiredRegion>.Empty
            : new DenseFragmentMap<RequiredRegion>(requestId, targetAccessEntries!, targetAccessCount);

        return new RegionAnalysis(
            measurement,
            finalCommitBounds,
            fragmentRegions,
            targetAccessRegions,
            metadata,
            backingTargetBackdropCaptures,
            isWorkingScaleClamped);
    }

    private static MetadataPass ResolveMetadataPass(
        RenderRequestOptions options,
        IReadOnlyList<RenderFragmentReference> roots,
        TargetDependencyPlan targetDependencies)
    {
        ImmutableArray<RenderFragmentReference> topologicalOrder = GetTopologicalOrder(
            roots,
            out RenderRequestId requestId,
            out int maxFragmentIndex);

        if (topologicalOrder.Length == 0)
        {
            return new MetadataPass(
                topologicalOrder,
                requestId,
                MaxFragmentIndex: 0,
                ReferencesById: [],
                BackingTargetBackdropCaptures: ImmutableHashSet<RenderFragmentId>.Empty,
                TargetDomains: [],
                Metadata: DenseFragmentMap<ResolvedFragmentMetadata>.Empty,
                Measurement: Measure(options, roots, queryBoundsByIndex: []),
                HasSymbolicMutation: false);
        }

        bool hasUnknownEffectBounds = false;
        var referencesById = new RenderFragmentReference?[maxFragmentIndex];
        for (int i = 0; i < topologicalOrder.Length; i++)
        {
            RenderFragmentReference reference = topologicalOrder[i];
            referencesById[GetIndex(reference)] = reference;
            hasUnknownEffectBounds |= reference.Kind == RenderFragmentKind.FilterEffectSegment
                && reference.BoundsRequirement == RenderFragmentBoundsRequirement.OwningTargetDomain;
        }

        ImmutableArray<TargetScopePlan> scopes = targetDependencies.Scopes;
        List<(RenderFragmentId FragmentId, TargetScopePlan Scope)>? captureScopes = ResolveCaptureScopes(
            targetDependencies,
            referencesById,
            scopes,
            out ImmutableHashSet<RenderFragmentId> backingTargetBackdropCaptures);
        Rect?[] targetDomains = ResolveTargetDomains(
            roots,
            options.TargetDomain,
            maxFragmentIndex,
            captureScopes);
        IReadOnlyDictionary<RenderFragmentId, ResolvedFragmentMetadata> metadata = ResolveForwardMetadata(
            topologicalOrder,
            requestId,
            maxFragmentIndex,
            targetDomains,
            options,
            out Rect[] queryBounds,
            out bool hasSymbolicMutation);
        return new MetadataPass(
            topologicalOrder,
            requestId,
            maxFragmentIndex,
            referencesById,
            backingTargetBackdropCaptures,
            targetDomains,
            metadata,
            Measure(options, roots, queryBounds) with { HasUnknownEffectBounds = hasUnknownEffectBounds },
            hasSymbolicMutation);
    }

    internal readonly record struct MetadataPass(
        ImmutableArray<RenderFragmentReference> TopologicalOrder,
        RenderRequestId RequestId,
        int MaxFragmentIndex,
        RenderFragmentReference?[] ReferencesById,
        ImmutableHashSet<RenderFragmentId> BackingTargetBackdropCaptures,
        Rect?[] TargetDomains,
        IReadOnlyDictionary<RenderFragmentId, ResolvedFragmentMetadata> Metadata,
        RenderNodeMeasurement Measurement,
        bool HasSymbolicMutation);

    private static int[] BuildTokenProducerIndex(ImmutableArray<TargetDependencyStep> steps)
    {
        int maxToken = 0;
        for (int i = 0; i < steps.Length; i++)
        {
            int tokenValue = steps[i].OutputToken.Value;
            if (tokenValue > maxToken)
                maxToken = tokenValue;
        }

        var producers = new int[maxToken + 1];
        Array.Fill(producers, -1);
        for (int i = 0; i < steps.Length; i++)
        {
            int tokenValue = steps[i].OutputToken.Value;
            if (producers[tokenValue] >= 0)
            {
                throw new InvalidOperationException(
                    "Multiple target-dependency steps produced the same output token.");
            }
            producers[tokenValue] = i;
        }

        return producers;
    }

    private static TargetScopePlan GetScope(
        ImmutableArray<TargetScopePlan> scopes,
        TargetScopeId id)
    {
        int index = id.Value - 1;
        if ((uint)index < (uint)scopes.Length && scopes[index].Id == id)
            return scopes[index];

        for (int i = 0; i < scopes.Length; i++)
        {
            if (scopes[i].Id == id)
                return scopes[i];
        }

        throw new KeyNotFoundException($"Target scope {id} was not found in the target dependency plan.");
    }

    private static bool PropagateFragmentRequirements(
        ImmutableArray<RenderFragmentReference> topologicalOrder,
        Rect?[] targetDomains,
        RequiredRegion[] fragmentRequirements,
        RequiredRegion[] targetRequirements,
        ref bool hasAnyTargetRequirement,
        ref bool hasAnyNonEmptyTargetRequirement)
    {
        bool changed = false;
        for (int index = topologicalOrder.Length - 1; index >= 0; index--)
        {
            RenderFragmentReference reference = topologicalOrder[index];
            int idx = GetIndex(reference);
