using System.Collections.Immutable;
using Beutl.Graphics.Rendering.Requests;

namespace Beutl.Graphics.Rendering;

public sealed partial class RenderNodeContext
{
    /// <summary>Records a declared capture of the active target.</summary>
    /// <param name="description">The non-null immutable capture region, bounds, scale, and access contract.</param>
    /// <returns>
    /// A new transaction-scoped, non-contributing value fragment that contains the captured pixels when executed.
    /// The result is not published automatically.
    /// </returns>
    /// <remarks>The captured value is request-owned until it is released or transferred to an accepted cache.</remarks>
    public RenderFragmentHandle TargetCapture(TargetCaptureDescription description)
    {
        ArgumentNullException.ThrowIfNull(description);
        ValidateDescriptionResources(description.Resources, nameof(description));
        EffectiveScale scale = description.Scale.PreservesTargetSupply
            ? EffectiveScale.Unbounded
            : description.Scale.ResolveDeclared(
                description.Bounds,
                OutputScale,
                MaxWorkingScale);
        return GetTransaction().CreateFragment(
            RenderFragmentKind.TargetCapture,
            description.Bounds,
            scale,
            RenderValueCardinality.Single,
            contributesValuesToTarget: false,
            canBeUsedAsValueInput: true,
            hasTargetEffects: true,
            hasOpaqueExternalWork: false,
            inputs: [],
            new TargetCaptureRenderFragmentPayload(description),
            RenderFragmentHitTest.FromContract(description.HitTest, description.Resources));
    }

    internal RenderFragmentHandle BuiltInBackdropCapture(IBuiltInBackdropCaptureSink identity)
    {
        ArgumentNullException.ThrowIfNull(identity);
        NodeRecordingTransaction transaction = GetTransaction();
        var placeholder = new Rect(0, 0, 1, 1);
        var description = TargetCaptureDescription.Create(
            TargetRegion.Full,
            placeholder,
            RenderHitTestContract.None,
            TargetCaptureScaleContract.PreserveTargetSupply);
        RenderFragmentHandle handle = transaction.CreateFragment(
            RenderFragmentKind.BuiltInBackdropCapture,
            placeholder,
            EffectiveScale.Unbounded,
            RenderValueCardinality.Single,
            contributesValuesToTarget: false,
            canBeUsedAsValueInput: true,
            hasTargetEffects: true,
            hasOpaqueExternalWork: false,
            inputs: [],
            new BuiltInBackdropCaptureRenderFragmentPayload(description, identity),
            RenderFragmentHitTest.FromContract(description.HitTest, description.Resources),
            boundsRequirement: RenderFragmentBoundsRequirement.OwningTargetDomain);
        transaction.BindBuiltInBackdrop(identity, handle);
        return handle;
    }

    internal bool TryBuiltInBackdrop(
        object identity,
        out RenderFragmentHandle? capture)
        => GetTransaction().TryGetBuiltInBackdrop(identity, out capture);

    /// <summary>Records a finite off-screen layer and returns its composited value.</summary>
    /// <param name="inputs">A non-null ordered list of non-null fragments replayed inside the layer.</param>
    /// <param name="domain">The finite logical layer domain.</param>
    /// <param name="domainIsQueryFootprint">
    /// <see langword="true"/> when the layer occupies its whole <paramref name="domain"/> for bounds queries even
    /// where it draws nothing — a fixed-size viewport such as a nested scene, whose layout footprint is the frame
    /// it references rather than its content. Output bounds, rasterization regions, and hit testing stay
    /// content-derived either way; only the queried footprint changes.
    /// </param>
    /// <returns>
    /// A new transaction-scoped single-value fragment. The result is not published automatically and owns no
    /// execution resource itself.
    /// </returns>
    /// <remarks>
    /// A finite Layer is a concrete-metadata barrier. If any input has symbolic recording metadata, the result uses
    /// the complete <paramref name="domain"/> for conservative bounds and hit testing.
    /// </remarks>
    public RenderFragmentHandle Layer(
        IReadOnlyList<RenderFragmentHandle> inputs,
        Rect domain,
        bool domainIsQueryFootprint = false)
        => LayerCore(inputs, domain, domainIsQueryFootprint, null);

    // Compositors can exclude auxiliary inputs, such as a matte, from selection while retaining
    // those inputs in the rendered layer. The contract also survives symbolic metadata resolution.
    internal RenderFragmentHandle Layer(
        IReadOnlyList<RenderFragmentHandle> inputs, Rect domain, RenderHitTestContract hitTest)
        => LayerCore(inputs, domain, false, hitTest);

    private RenderFragmentHandle LayerCore(
        IReadOnlyList<RenderFragmentHandle> inputs, Rect domain, bool domainIsQueryFootprint,
        RenderHitTestContract? hitTestOverride)
    {
        if (!RenderRectValidation.IsFiniteNonNegative(domain)
            || domain.Width == 0
            || domain.Height == 0)
        {
            throw new ArgumentException("A finite Layer domain must be finite and non-empty.", nameof(domain));
        }

        NodeRecordingTransaction transaction = GetTransaction();
        ImmutableArray<RenderFragmentReference> references =
            transaction.GetReferences(inputs, nameof(inputs));
        bool hasConcreteInputMetadata = references.All(
            static reference => reference.HasConcreteRecordingMetadata);
        bool contributes = false;
        Rect bounds = default;
        foreach (RenderFragmentReference reference in references)
        {
            if (reference.ContributesValuesToTarget)
            {
                contributes = true;
                bounds = bounds.Union(reference.Bounds);
            }

            if (TargetWriteMetadataResolver.Resolve(reference, domain) is { } affected)
            {
                contributes = true;
                bounds = bounds.Union(affected);
            }
        }
        bounds = hasConcreteInputMetadata
            ? bounds.Intersect(domain)
            : domain;
        // The layer's own bounds are clipped to the domain above, so a point the domain excludes names
        // content the layer cannot render however far an input's geometry reaches.
        RenderFragmentHitTest hitTest = hitTestOverride is { } contract
            ? RenderFragmentHitTest.FromContract(contract, null)
            : hasConcreteInputMetadata
            ? RenderFragmentHitTest.RegionAndInputs(domain)
            : RenderFragmentHitTest.Region(domain);
        return transaction.CreateFragment(
            RenderFragmentKind.Layer,
            bounds,
            EffectiveScale.Unbounded,
            RenderValueCardinality.Single,
            contributes,
            canBeUsedAsValueInput: true,
            hasTargetEffects: true,
            hasOpaqueExternalWork: references.Any(static item => item.HasOpaqueExternalWork),
            references,
            new LayerRenderFragmentPayload(domain, domainIsQueryFootprint, hitTestOverride),
            hitTest);
    }

    /// <summary>
    /// Records an off-screen layer whose finite domain is resolved from its owning target after surrounding
    /// target scopes are known.
    /// </summary>
    /// <param name="inputs">A non-null ordered list of non-null fragments replayed inside the layer.</param>
    /// <returns>
    /// A new transaction-scoped single-value fragment. The result is not published automatically and remains
    /// symbolic until graph-wide target-domain resolution.
    /// </returns>
    /// <remarks>
    /// Use this form when a mixed painter sequence must become value-eligible but no finite domain is available
    /// during recording. Graph finalization rejects the fragment unless an enclosing scope or request supplies a
    /// finite owning target domain.
    /// </remarks>
    public RenderFragmentHandle OwningTargetLayer(
        IReadOnlyList<RenderFragmentHandle> inputs)
    {
        NodeRecordingTransaction transaction = GetTransaction();
        ImmutableArray<RenderFragmentReference> references =
            transaction.GetReferences(inputs, nameof(inputs));
        Rect recordedBounds = CalculateReferenceBounds(references);
        return transaction.CreateFragment(
            RenderFragmentKind.Layer,
            recordedBounds,
            EffectiveScale.Unbounded,
            RenderValueCardinality.Single,
            references.Any(static reference =>
                reference.ContributesValuesToTarget || reference.PotentiallyWritesTarget),
            canBeUsedAsValueInput: true,
            hasTargetEffects: true,
            hasOpaqueExternalWork: references.Any(static item => item.HasOpaqueExternalWork),
            references,
            new LayerRenderFragmentPayload(Domain: null),
            RenderFragmentHitTest.Inputs,
            boundsRequirement: RenderFragmentBoundsRequirement.OwningTargetDomain);
    }

    /// <summary>Records ordered target work scoped to a symbolic target region.</summary>
    /// <param name="inputs">A non-null ordered list of non-null fragments replayed inside the scope.</param>
    /// <param name="region">The target region resolved after surrounding domains are known.</param>
    /// <returns>
    /// A new transaction-scoped, non-value-eligible target-effect fragment. The result is not published
    /// automatically.
    /// </returns>
    public RenderFragmentHandle TargetLayerScope(
        IReadOnlyList<RenderFragmentHandle> inputs,
        TargetRegion region)
        => TargetLayerScope(inputs, region, contributesToBackdrop: true);

    // An effect's combined output must not become the backdrop of its later input samples.
    internal RenderFragmentHandle TargetLayerScope(
        IReadOnlyList<RenderFragmentHandle> inputs,
        TargetRegion region,
        bool contributesToBackdrop,
        bool preservesTargetClear = false)
    {
        region.ThrowIfUninitialized(nameof(region));
        NodeRecordingTransaction transaction = GetTransaction();
        ImmutableArray<RenderFragmentReference> references =
