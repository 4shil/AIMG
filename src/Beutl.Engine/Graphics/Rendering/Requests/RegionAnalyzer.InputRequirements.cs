using System.Collections.Immutable;

using Beutl.Graphics.Shaders;
using Beutl.Media;

namespace Beutl.Graphics.Rendering.Requests;

internal sealed partial class RegionAnalyzer
{
    /// <param name="destinationScale">The density the roots' values are drawn into.</param>
    private static RequiredRegion GetRootRequirement(
        RenderFragmentReference root,
        Rect finalCommitBounds,
        Rect? targetDomain,
        float destinationScale)
    {
        RequiredRegion result = RequiredRegion.Empty;
        if (root.ContributesValuesToTarget)
        {
            result = result.Union(RequiredRegion.Region(
                AddEnlargementMargin(finalCommitBounds, root.EffectiveScale, destinationScale).Intersect(root.Bounds)));
        }

        if (TargetWriteMetadataResolver.Resolve(root, targetDomain) is { } affected)
        {
            result = result.Union(
                RequiredRegion.Region(finalCommitBounds.Intersect(affected)));
        }

        return result;
    }

    // A value of a lower density is enlarged into the destination with filtering, so the outermost pixels read the
    // texels just past what they cover, as under a transform (#4096). The margin is whole pixels of the destination, so
    // the region keeps its place on the destination's grid: an effect lays its targets out from their logical origin. A
    // denser value is reduced, and each pixel's centre then lies past the centre of the value's first texel.
    private static Rect AddEnlargementMargin(Rect committed, EffectiveScale density, float destinationScale)
    {
        if (density.IsUnbounded
            || density.Value >= destinationScale
            || committed.Width <= 0
            || committed.Height <= 0)
        {
            return committed;
        }

        return committed.Inflate(MathF.Ceiling(2 * destinationScale / density.Value) / destinationScale);
    }

    private static bool TryGetSingleInputRequirement(
        RenderFragmentReference reference,
        RequiredRegion outputRequirement,
        Rect? targetDomain,
        out RequiredRegion inputRequirement)
    {
        switch (reference.Payload)
        {
            case ShaderRenderFragmentPayload shader:
                inputRequirement = MapUnarySingle(reference, outputRequirement, shader.Description.Bounds);
                return true;
            case GeometryRenderFragmentPayload geometry:
                inputRequirement = MapUnarySingle(reference, outputRequirement, geometry.Description.Bounds);
                return true;
            case TargetScopeRenderFragmentPayload scope:
                inputRequirement = MapTargetScopeSingle(
                    reference,
                    outputRequirement,
                    scope.Description.Bounds,
                    targetDomain,
                    scope.Description.IsValueReplayMap
                    || scope.Description.DeviceGridMapping == RenderDeviceGridMapping.Remapped);
                return true;
            case BlendRenderFragmentPayload blend
                when BlendModeRenderNode.RequiresFullTargetRegion(blend.BlendMode):
                inputRequirement = outputRequirement.Intersect(reference.Inputs[0].Bounds);
                return true;
            case OpacityRenderFragmentPayload:
            case BlendRenderFragmentPayload:
                inputRequirement = RestrictToSemanticCoverage(reference.Inputs[0], outputRequirement, targetDomain);
                return true;
            case RawTargetScopeRenderFragmentPayload:
            case TargetCommandRenderFragmentPayload:
            case RawTargetCommandRenderFragmentPayload:
                inputRequirement = RequiredRegion.Full;
                return true;
            case null:
                inputRequirement = outputRequirement.IsFull
                    ? RequiredRegion.Full
                    : outputRequirement.Intersect(reference.Inputs[0].Bounds);
                return true;
            default:
                inputRequirement = default;
                return false;
        }
    }

    private static RequiredRegion MapUnarySingle(
        RenderFragmentReference reference,
        RequiredRegion outputRequirement,
        RenderBoundsContract bounds)
    {
        if (bounds.RequiresFullInput)
            return RequiredRegion.Full;
        if (outputRequirement.IsFull
            && bounds.StructuralIdentity is RenderBoundsStructuralIdentity
            {
                Kind: RenderBoundsContractKind.Identity,
            })
        {
            return RequiredRegion.Full;
        }

        Rect requested = outputRequirement.Resolve(reference.Bounds);
        Rect required = bounds.GetRequiredInputBounds(requested);
        return RequiredRegion.Region(required.Intersect(reference.Inputs[0].Bounds));
    }

    /// <param name="resamplesInput">Whether the scope replays its input onto another grid, as under a matrix.</param>
    private static RequiredRegion MapTargetScopeSingle(
        RenderFragmentReference reference,
        RequiredRegion outputRequirement,
        RenderBoundsContract bounds,
        Rect? targetDomain,
        bool resamplesInput)
    {
        // MaterializeValueReplayMap skips the input when the selected output is empty. Resolve even a
        // Full requirement against that output before a singular transform requests its complete input.
        if (reference.CanBeUsedAsValueInput && outputRequirement.Intersect(reference.Bounds).IsEmpty)
            return RequiredRegion.Empty;

        RequiredRegion required;
        if (bounds.RequiresFullInput)
        {
            required = RequiredRegion.Full;
        }
        else if (outputRequirement.IsFull
                 && bounds.StructuralIdentity is RenderBoundsStructuralIdentity
                 {
                     Kind: RenderBoundsContractKind.Identity,
                 })
        {
            required = RequiredRegion.Full;
        }
        else
        {
            Rect requested = outputRequirement.Resolve(ResolveSemanticBounds(reference, targetDomain));
            Rect input = bounds.GetRequiredInputBounds(requested);
            // A value drawn under the matrix is filtered: the outermost pixels read the texels next to what the matrix
            // maps them to, and the value's raster can sit off the destination's grid by a phase. A vector input is
            // drawn again under the matrix and reads nothing past it.
            if (resamplesInput && reference.Inputs[0].EffectiveScale is { IsUnbounded: false } supply)
                input = input.Inflate(2 / supply.Value);
            required = RequiredRegion.Region(input);
        }

        Rect? inputTargetDomain = targetDomain is { } domain
            ? bounds.GetRequiredInputBounds(domain)
            : null;
        return RestrictToSemanticCoverage(reference.Inputs[0], required, inputTargetDomain);
    }

    private static ImmutableArray<RequiredRegion> GetInputRequirements(
        RenderFragmentReference reference,
        RequiredRegion outputRequirement,
        Rect? targetDomain)
    {
        if (reference.Inputs.IsDefaultOrEmpty)
            return [];
        if (outputRequirement.IsEmpty)
            return RepeatInputs(RequiredRegion.Empty, reference.Inputs.Length);

        return reference.Payload switch
        {
            ShaderRenderFragmentPayload shader
                => MapUnary(reference, outputRequirement, shader.Description.Bounds),
            ShaderGraphRenderFragmentPayload graph => MapShaderGraph(reference, outputRequirement, graph),
            GeometryRenderFragmentPayload geometry
                => MapUnary(reference, outputRequirement, geometry.Description.Bounds),
            TargetScopeRenderFragmentPayload scope
                => MapTargetScope(
                    reference,
                    outputRequirement,
                    scope.Description.Bounds,
                    targetDomain,
                    // A transform scope draws its value under its matrix, and with an identity matrix still at the density
                    // of what it draws into. A public scope's matrix is hidden in its callback, but its declared grid mapping
                    // says whether it replays its input onto another grid.
                    scope.Description.IsValueReplayMap
                    || scope.Description.DeviceGridMapping == RenderDeviceGridMapping.Remapped),
            RawTargetScopeRenderFragmentPayload
                => FullInputs(reference),
            OpaqueRenderFragmentPayload opaque
                => MapOpaque(reference, outputRequirement, opaque.Description.Bounds),
            TargetCommandRenderFragmentPayload or RawTargetCommandRenderFragmentPayload
                => FullInputs(reference),
            FilterEffectSegmentRenderFragmentPayload effectItem
                => MapEffectItem(reference, outputRequirement, effectItem, targetDomain),
            BlendRenderFragmentPayload blend
                when BlendModeRenderNode.RequiresFullTargetRegion(blend.BlendMode)
                => MapDestructiveBlendInput(reference, outputRequirement),
            OpacityRenderFragmentPayload or BlendRenderFragmentPayload
                => MapScopedIdentityInputs(reference, outputRequirement, targetDomain),
            OpacityMaskRenderFragmentPayload
                => MapOpacityMask(reference, outputRequirement, targetDomain),
            LayerRenderFragmentPayload layer
                => MapScopeInputs(reference, outputRequirement, layer.Domain ?? reference.Bounds),
            TargetLayerScopeRenderFragmentPayload layer
                => MapScopeInputs(
                    reference,
                    outputRequirement,
                    ResolveTargetRegion(layer.Region, targetDomain)),
            _ => MapIdentityInputs(reference, outputRequirement),
        };
    }

    private static ImmutableArray<RequiredRegion> MapShaderGraph(RenderFragmentReference reference,
        RequiredRegion outputRequirement, ShaderGraphRenderFragmentPayload graph)
    {
        // A collection's union stands for each of its values only when the graph reads around the points it draws: what a
        // value reads then lies within what the union reads.
        if (outputRequirement.IsFull
            || (reference.Inputs[0].ValueCardinality.Maximum != 1 && !graph.Description.ReadsAroundEachPoint))
            return FullInputs(reference);
        Rect bounds = reference.Inputs[0].Bounds;
        if (bounds.Width == 0 || bounds.Height == 0) return FullInputs(reference);
        Rect required = outputRequirement.ResolveWithin(reference.Bounds);
        float scale = graph.ClampDensity(reference.Inputs[0], reference.EffectiveScale.Value, required);
        float inputScale = ShaderGraphRenderFragmentPayload.InputDensity(reference.Inputs[0], scale);
        var pixels = PixelRect.FromRect(bounds, inputScale);
        // A graph that keeps its source whole lays the part it reads into all of the source's bounds, at the density the
        // part comes at. When all of them would not fit at that density, it asks for the whole source, which then comes at
        // a density that fits, as it does for a graph that does not say what it reads.
        if (!graph.Description.AcceptsPartialSource && !BufferDimensionBudget.EngineCeiling.Fits(pixels.Size))
            return FullInputs(reference);
        var source = ShaderImageFrame.FromPixels(bounds, pixels, inputScale, default);
        var regions = new ShaderGraphRegions(graph.Description, source, scale, default, required);
        // A generated output still needs the incoming value's existence and complete logical bounds.
        return regions.SourceRegion.IsEmpty
            ? FullInputs(reference)
            : [RequiredRegion.Region(regions.SourceRegion), .. RepeatInputs(RequiredRegion.Full, reference.Inputs.Length - 1)];
    }

    private static ImmutableArray<RequiredRegion> MapUnary(
        RenderFragmentReference reference,
        RequiredRegion outputRequirement,
        RenderBoundsContract bounds)
    {
        if (reference.Inputs.Length != 1)
            throw new InvalidOperationException("A unary bounds contract requires exactly one input fragment.");

        return [MapUnarySingle(reference, outputRequirement, bounds)];
    }

    private static ImmutableArray<RequiredRegion> MapTargetScope(
        RenderFragmentReference reference,
        RequiredRegion outputRequirement,
        RenderBoundsContract bounds,
        Rect? targetDomain,
        bool resamplesInput)
    {
        if (reference.Inputs.Length != 1)
            throw new InvalidOperationException("A target scope requires exactly one input fragment.");

        return [MapTargetScopeSingle(reference, outputRequirement, bounds, targetDomain, resamplesInput)];
    }

    private static ImmutableArray<RequiredRegion> MapOpaque(
        RenderFragmentReference reference,
        RequiredRegion outputRequirement,
        OpaqueRenderBoundsContract bounds)
    {
        if (RequiresFullInputs(bounds))
            return FullInputs(reference);
        if (outputRequirement.IsFull && IsIdentityMap(bounds))
            return FullInputs(reference);

        Rect requested = outputRequirement.Resolve(reference.Bounds);
        Rect[] inputBounds = reference.Inputs.SelectToArray(static input => input.Bounds);
        IReadOnlyList<Rect> required = bounds.GetRequiredInputBounds(requested, inputBounds);
        var result = ImmutableArray.CreateBuilder<RequiredRegion>(required.Count);
        for (int index = 0; index < required.Count; index++)
        {
            result.Add(RequiredRegion.Region(required[index].Intersect(inputBounds[index])));
        }

        return result.MoveToImmutable();
    }

    private static bool RequiresFullInputs(OpaqueRenderBoundsContract bounds)
    {
        if (bounds.Kind == OpaqueRenderBoundsKind.FullInputs)
            return true;

        return bounds.StructuralIdentity is OpaqueRenderBoundsStructuralIdentity
        {
            Kind: OpaqueRenderBoundsKind.Map,
            ForwardIdentity: RenderBoundsStructuralIdentity
            {
                Kind: RenderBoundsContractKind.FullInput or RenderBoundsContractKind.CustomFullInput,
