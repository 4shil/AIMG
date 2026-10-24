using System.Collections.Immutable;
using System.Runtime.CompilerServices;
using Beutl.Graphics.Effects;
using Beutl.Graphics.Shaders;

namespace Beutl.Graphics.Rendering.Requests;

internal sealed partial class RegionAnalyzer
{
    private static Rect?[] ResolveTargetDomains(
        IReadOnlyList<RenderFragmentReference> roots,
        Rect? rootDomain,
        int maxFragmentIndex,
        List<(RenderFragmentId FragmentId, TargetScopePlan Scope)>? captureScopes)
    {
        var result = new Rect?[maxFragmentIndex];
        var hasDomain = new bool[maxFragmentIndex];
        HashSet<VisitedDomain>? multiDomainVisited = null;
        for (int i = 0; i < roots.Count; i++)
            Visit(roots[i], rootDomain, result, hasDomain, ref multiDomainVisited);

        if (captureScopes is not null)
        {
            for (int i = 0; i < captureScopes.Count; i++)
            {
                (RenderFragmentId fragmentId, TargetScopePlan scope) = captureScopes[i];
                result[checked((int)fragmentId.Value - 1)] = scope.ResolvedDomain;
            }
        }

        return result;

        static void Visit(
            RenderFragmentReference reference,
            Rect? domain,
            Rect?[] result,
            bool[] hasDomain,
            ref HashSet<VisitedDomain>? multiDomainVisited)
        {
            int idx = GetIndex(reference);
            if (hasDomain[idx])
            {
                Rect? existing = result[idx];
                if (existing == domain)
                    return;

                bool isReusableCapture = reference.Kind is RenderFragmentKind.TargetCapture
                    or RenderFragmentKind.BuiltInBackdropCapture;
                if ((reference.BoundsRequirement == RenderFragmentBoundsRequirement.OwningTargetDomain
                     || (reference.HasTargetEffects && !reference.CanBeUsedAsValueInput))
                    && !isReusableCapture)
                {
                    throw new InvalidOperationException(
                        "A target-effect fragment cannot be lowered into two different owning target domains.");
                }

                multiDomainVisited ??= new HashSet<VisitedDomain>(VisitedDomainComparer.Instance);
                if (!multiDomainVisited.Add(new VisitedDomain(reference, domain)))
                    return;
            }
            else
            {
                hasDomain[idx] = true;
                result[idx] = domain;
            }

            Rect? inputDomain = reference.Payload switch
            {
                TargetScopeRenderFragmentPayload scope when domain is { } finite
                    => scope.Description.Bounds.GetRequiredInputBounds(finite),
                RawTargetScopeRenderFragmentPayload scope when domain is { } finite
                    => scope.Description.Bounds.GetRequiredInputBounds(finite),
                LayerRenderFragmentPayload layer => layer.Domain ?? domain,
                TargetLayerScopeRenderFragmentPayload layer
                    => ResolveTargetRegion(layer.Region, domain),
                _ => domain,
            };
            ImmutableArray<RenderFragmentReference> inputs = reference.Inputs;
            for (int i = 0; i < inputs.Length; i++)
                Visit(inputs[i], inputDomain, result, hasDomain, ref multiDomainVisited);
        }
    }

    private readonly record struct VisitedDomain(RenderFragmentReference Reference, Rect? Domain);

    /// <summary>
    /// Pairs a fragment with a domain the traversal already lowered it into.
    /// </summary>
    private sealed class VisitedDomainComparer : IEqualityComparer<VisitedDomain>
    {
        public static readonly VisitedDomainComparer Instance = new();

        public bool Equals(VisitedDomain x, VisitedDomain y)
            => ReferenceEquals(x.Reference, y.Reference) && Nullable.Equals(x.Domain, y.Domain);

        public int GetHashCode(VisitedDomain obj)
            => HashCode.Combine(RuntimeHelpers.GetHashCode(obj.Reference), obj.Domain);
    }

    /// <summary>Resolves, for each capture step in order, the scope whose domain the capture reads.</summary>
    /// <remarks>
    /// A value replay map materializes its input before replaying it through a transform. A backdrop reads the
    /// backing target outside that materialization boundary; resolving it inside the map would inverse-rasterize
    /// the target only to transform it forward again during replay. A backdrop whose scope moves outward is one
    /// that reads the backing target.
    /// </remarks>
    private static List<(RenderFragmentId FragmentId, TargetScopePlan Scope)>? ResolveCaptureScopes(
        TargetDependencyPlan targetDependencies,
        RenderFragmentReference?[] references,
        ImmutableArray<TargetScopePlan> scopes,
        out ImmutableHashSet<RenderFragmentId> backingTargetBackdropCaptures)
    {
        List<(RenderFragmentId FragmentId, TargetScopePlan Scope)>? result = null;
        ImmutableHashSet<RenderFragmentId>.Builder? backing = null;
        ImmutableArray<TargetDependencyStep> steps = targetDependencies.Steps;
        for (int i = 0; i < steps.Length; i++)
        {
            TargetDependencyStep capture = steps[i];
            if (capture.Kind != TargetDependencyKind.Capture)
                continue;

            TargetScopePlan captureScope = GetScope(scopes, capture.ScopeId);
            if (references[checked((int)capture.FragmentId.Value - 1)]!.Kind == RenderFragmentKind.BuiltInBackdropCapture)
            {
                TargetScopePlan current = captureScope;
                while (current.ParentId is { } parentId)
                {
                    RenderFragmentReference? owner = current.OwnerFragmentId is { } ownerId
                        ? references[checked((int)ownerId.Value - 1)]
                        : null;
                    if (owner?.Payload is LayerRenderFragmentPayload
                        or TargetLayerScopeRenderFragmentPayload)
                    {
                        break;
                    }

                    if (owner?.Payload is TargetScopeRenderFragmentPayload scope
                        && scope.Description.BuiltInBackdropCapturesBackingTarget)
                    {
                        captureScope = GetScope(scopes, parentId);
                    }

                    current = GetScope(scopes, parentId);
                }

                if (captureScope.Id != capture.ScopeId)
                    (backing ??= ImmutableHashSet.CreateBuilder<RenderFragmentId>()).Add(capture.FragmentId);
            }

            (result ??= []).Add((capture.FragmentId, captureScope));
        }

        backingTargetBackdropCaptures = backing is null
            ? ImmutableHashSet<RenderFragmentId>.Empty
            : backing.ToImmutable();
        return result;
    }

    private static IReadOnlyDictionary<RenderFragmentId, ResolvedFragmentMetadata> ResolveForwardMetadata(
        ImmutableArray<RenderFragmentReference> topologicalOrder,
        RenderRequestId requestId,
        int maxFragmentIndex,
        Rect?[] targetDomains,
        RenderRequestOptions options,
        out Rect[] queryBounds,
        out bool hasSymbolicMutation)
    {
        var entries = new DenseFragmentMap<ResolvedFragmentMetadata>.Entry[maxFragmentIndex];
        Rect[]? declaredFootprints = null;
        bool[]? declaredFootprintComputed = null;
        queryBounds = new Rect[maxFragmentIndex];
        hasSymbolicMutation = false;

        for (int i = 0; i < topologicalOrder.Length; i++)
        {
            RenderFragmentReference reference = topologicalOrder[i];
            int idx = GetIndex(reference);
            Rect previousBounds = reference.Bounds;
            EffectiveScale previousScale = reference.EffectiveScale;

            Rect resolvedBounds = ResolveForwardBounds(reference, targetDomains[idx]);
            RenderRectValidation.ThrowIfInvalidResult(
                resolvedBounds,
                "A resolved fragment contains invalid forward bounds.");
            if (!reference.HasSymbolicBoundsDependency)
            {
                if (resolvedBounds != reference.RecordedBounds)
                {
                    // Concrete mappings are deliberately evaluated both while recording and here. Exact equality
                    // enforces the public contract that bounds delegates are deterministic over an immutable snapshot;
                    // a tolerance would hide mutable captures rather than accommodate numeric drift from identical inputs.
                    throw new InvalidOperationException(
                        "A forward bounds mapping changed between recording and graph-wide metadata resolution.");
                }
            }
            else
            {
                // Symbolic inputs were meant to move, so replay the mapping over the recorded inputs instead.
                SymbolicMetadataCrossCheck.VerifyForwardBounds(reference);
            }

            EffectiveScale resolvedScale;
            if (reference.HasSymbolicBoundsDependency)
            {
                resolvedScale = ResolveForwardScale(reference, resolvedBounds, options.OutputScale,
                    options.MaxWorkingScale, static input => input.EffectiveScale);
                // The density contract is held to its recorded answer the same way, and for the same reason.
                SymbolicMetadataCrossCheck.VerifyForwardScale(reference, options);
            }
            else
            {
                resolvedScale = reference.RecordedEffectiveScale;
            }
            RenderFragmentHitTest? resolvedHitTest = reference.HasSymbolicBoundsDependency
                ? ResolveForwardHitTest(reference)
                : null;
            reference.ApplyResolvedMetadata(resolvedBounds, resolvedScale, resolvedHitTest);
            if (reference.HasSymbolicBoundsDependency
                && (resolvedBounds != previousBounds || resolvedScale != previousScale))
            {
                hasSymbolicMutation = true;
            }

            Rect fragmentQueryBounds = ComputeQueryBounds(
                reference,
                maxFragmentIndex,
                queryBounds,
                ref declaredFootprints,
                ref declaredFootprintComputed);
            queryBounds[idx] = fragmentQueryBounds;

            entries[idx] = new DenseFragmentMap<ResolvedFragmentMetadata>.Entry
            {
                HasValue = true,
                Value = new ResolvedFragmentMetadata(
                    resolvedBounds,
                    fragmentQueryBounds,
                    resolvedScale),
            };
        }

        return new DenseFragmentMap<ResolvedFragmentMetadata>(requestId, entries, topologicalOrder.Length);
    }

    private static Rect ResolveForwardBounds(
        RenderFragmentReference reference,
        Rect? targetDomain)
    {
        if (reference.BoundsRequirement == RenderFragmentBoundsRequirement.OwningTargetDomain)
        {
            return targetDomain
                ?? throw new RenderTargetDomainRequiredException(reference.Kind == RenderFragmentKind.FilterEffectSegment
                    ? "A CustomEffect without transformBounds requires a finite owning target domain from a "
                      + "destination, finite Layer, or explicit TargetDomain."
                    : "A symbolic full-target capture requires a finite owning target domain.");
        }

        // Only these arms build a projection array, since this runs per fragment in metadata resolution.
        switch (reference.Kind)
        {
            case RenderFragmentKind.OpaqueSource:
            case RenderFragmentKind.OpaqueMap:
            case RenderFragmentKind.OpaqueCombine:
            case RenderFragmentKind.OpaqueExpand:
                return ((OpaqueRenderFragmentPayload)reference.Payload!).Description.Bounds
                    .TransformBounds(reference.Inputs.SelectToArray(static input => input.Bounds));
            case RenderFragmentKind.FilterEffectSegment:
                return ResolveEffectItemBounds(reference);
        }

        return reference.Kind switch
        {
            RenderFragmentKind.ContributeValues when reference.Inputs.Length == 0
                => reference.RecordedBounds,
            RenderFragmentKind.ContributeValues
                or RenderFragmentKind.Opacity
                or RenderFragmentKind.Blend
                or RenderFragmentKind.OpacityMask
                => reference.Inputs[0].Bounds,
            RenderFragmentKind.Shader
                => ((ShaderRenderFragmentPayload)reference.Payload!).Description.Bounds
