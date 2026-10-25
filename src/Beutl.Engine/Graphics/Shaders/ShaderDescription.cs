using Beutl.Graphics.Rendering;
using SkiaSharp;

namespace Beutl.Graphics.Shaders;

/// <summary>Declares one immutable renderer-neutral shader stage recorded into a render graph.</summary>
/// <remarks>
/// Every description keeps its validated SkSL lowering for compatibility and may also carry an engine-authored
/// SPIR-V lowering. Create instances through <see cref="CurrentPixel"/> or <see cref="WholeSource"/>. The renderer
/// derives plan shape from source and declared binding layout. Declared binding callbacks run only during execution
/// and receive execution-scoped writers and contexts that must not be retained.
/// </remarks>
public sealed class ShaderDescription
{
    private ShaderDescription(
        SkslSource parsed,
        SpirvShaderLowering? spirvLowering,
        RenderBoundsContract bounds,
        RenderInputDemandContract inputDemand,
        Action<ShaderBindingBuilder>? bindings,
        SKShaderTileMode sourceTileMode,
        RenderHitTestContract? hitTest,
        IReadOnlyList<RenderResourceBinding> hitTestResources)
    {
        ShaderBindingBuilder? builder = DeclareBindings(
            bindings,
            out IReadOnlyList<ShaderUniformBinding> uniforms,
            out IReadOnlyList<ShaderResourceBinding> resources);
        ShaderDescriptionKind kind = parsed.Kind;
        ValidateBindings(parsed, builder, uniforms, resources, kind);

        Source = parsed;
        Bounds = bounds;
        InputDemand = inputDemand;
        HitTest = hitTest;
        HitTestResources = hitTestResources;
        Uniforms = uniforms;
        Resources = resources;
        HasExecutionContextBinder = ComputeHasExecutionContextBinder(Uniforms, Resources);
        SourceTileMode = sourceTileMode;
        spirvLowering?.ValidateForDescription(kind, parsed, Uniforms, Resources);
        SpirvLowering = spirvLowering;
        ShaderBindingStructuralIdentity[] uniformIdentities = CreateUniformIdentities(Uniforms);
        ShaderResourceStructuralIdentity[] resourceIdentities = CreateResourceIdentities(Resources);
        StructuralIdentity = new ShaderDescriptionStructuralIdentity(
            kind,
            parsed.Text,
            spirvLowering?.StructuralIdentity,
            bounds.StructuralIdentity,
            inputDemand.StructuralIdentity,
            hitTest?.StructuralIdentity,
            sourceTileMode,
            uniformIdentities,
            resourceIdentities);
    }

    /// <summary>Runs the declaration callback, if any, and returns the closed builder it filled.</summary>
    private static ShaderBindingBuilder? DeclareBindings(
        Action<ShaderBindingBuilder>? bindings,
        out IReadOnlyList<ShaderUniformBinding> uniforms,
        out IReadOnlyList<ShaderResourceBinding> resources)
    {
        if (bindings is null)
        {
            uniforms = Array.Empty<ShaderUniformBinding>();
            resources = Array.Empty<ShaderResourceBinding>();
            return null;
        }

        var builder = new ShaderBindingBuilder();
        bindings(builder);
        builder.Close();
        uniforms = builder.Uniforms;
        resources = builder.Resources;
        return builder;
    }

    private static bool ComputeHasExecutionContextBinder(
        IReadOnlyList<ShaderUniformBinding> uniforms,
        IReadOnlyList<ShaderResourceBinding> resources)
    {
        // Every resource binding is produced by an execution binder; a uniform may or may not be. Indexed
        // rather than queried: a description is built once per recording, so an enumerator here is garbage
        // once a frame.
        bool hasExecutionContextBinder = resources.Count > 0;
        for (int index = 0; !hasExecutionContextBinder && index < uniforms.Count; index++)
            hasExecutionContextBinder = uniforms[index].ReadsExecutionContext;
        return hasExecutionContextBinder;
    }

    private static ShaderBindingStructuralIdentity[] CreateUniformIdentities(IReadOnlyList<ShaderUniformBinding> uniforms)
    {
        ShaderBindingStructuralIdentity[] uniformIdentities = uniforms.Count == 0
            ? Array.Empty<ShaderBindingStructuralIdentity>()
            : new ShaderBindingStructuralIdentity[uniforms.Count];
        for (int index = 0; index < uniformIdentities.Length; index++)
        {
            ShaderUniformBinding uniform = uniforms[index];
            uniformIdentities[index] = new ShaderBindingStructuralIdentity(
                uniform.Name,
                uniform.DefinitionFingerprint);
        }

        return uniformIdentities;
    }

    private static ShaderResourceStructuralIdentity[] CreateResourceIdentities(IReadOnlyList<ShaderResourceBinding> resources)
    {
        ShaderResourceStructuralIdentity[] resourceIdentities = resources.Count == 0
            ? Array.Empty<ShaderResourceStructuralIdentity>()
            : new ShaderResourceStructuralIdentity[resources.Count];
        for (int index = 0; index < resourceIdentities.Length; index++)
        {
            ShaderResourceBinding resource = resources[index];
            resourceIdentities[index] = new ShaderResourceStructuralIdentity(
                resource.Name,
                resource.CoordinateSpace,
                resource.Resource.ValueType,
                resource.BinderIdentity);
        }

        return resourceIdentities;
    }

    /// <summary>Gets whether the stage transforms only the current pixel or samples the complete upstream source.</summary>
    public ShaderDescriptionKind Kind => Source.Kind;

    /// <summary>Gets the non-null normalized SkSL compatibility source.</summary>
    /// <remarks>Backend program validation may still reject the source during execution.</remarks>
    public SkslSource Source { get; }

    /// <summary>Gets the pure mapping from complete input bounds to complete output bounds.</summary>
    /// <remarks><see cref="CurrentPixel"/> descriptions always use <see cref="RenderBoundsContract.Identity"/>.</remarks>
    public RenderBoundsContract Bounds { get; }

    /// <summary>Gets the mapping from this stage's resolved output demand to the demand on its input.</summary>
    /// <remarks>
    /// <see cref="CurrentPixel"/> descriptions always leave demand unchanged; they consume one resolved pixel
    /// value and never resample.
    /// </remarks>
    public RenderInputDemandContract InputDemand { get; }

    /// <summary>Gets the non-null immutable uniform bindings in declaration order.</summary>
    internal IReadOnlyList<ShaderUniformBinding> Uniforms { get; }

    /// <summary>Gets the non-null immutable child-shader resource bindings in declaration order.</summary>
    internal IReadOnlyList<ShaderResourceBinding> Resources { get; }

    /// <summary>Gets the sampling mode used outside the implicit <c>src</c> input bounds.</summary>
    /// <remarks>The value is meaningful for <see cref="ShaderDescriptionKind.WholeSource"/> descriptions.</remarks>
    public SKShaderTileMode SourceTileMode { get; }

    /// <summary>Gets the author-declared CPU hit-test contract, or <see langword="null"/> when none was declared.</summary>
    /// <remarks>
    /// A stage that leaves its input where it found it does not need one: forwarding the question to the input
    /// answers for exactly the pixels the stage produced. A stage whose <see cref="Bounds"/> relocate the
    /// content has to declare one, or the forwarded question is asked at a point the content no longer covers.
    /// </remarks>
    public RenderHitTestContract? HitTest { get; }

    /// <summary>Gets the slot-addressed resource bindings a declared hit test resolves against.</summary>
    /// <remarks>
    /// <see cref="Resources"/> holds the child-shader bindings execution needs, which are addressed by SkSL
    /// name. A hit test addresses the same request-scoped tokens by the slot the call bound them to, so it
    /// reads this list instead of that one.
    /// </remarks>
    public IReadOnlyList<RenderResourceBinding> HitTestResources { get; }

    /// <summary>States, in one place, how a recorded fragment of this stage answers a hit test.</summary>
    /// <remarks>
    /// Recording and the graph-wide re-resolution of a symbolic fragment both build this rule, and the two
    /// have to agree: a fragment whose bounds are resolved later must not change what it hits.
    /// </remarks>
    internal RenderFragmentHitTest CreateFragmentHitTest()
        => HitTest is { } contract
            ? RenderFragmentHitTest.FromContract(contract, HitTestResources)
            : RenderFragmentHitTest.Inputs;

    /// <summary>
    /// Gets whether any binding of this stage produces its value through an author-supplied binder that runs
    /// during execution and receives a <see cref="ShaderExecutionContext"/>.
    /// </summary>
    /// <remarks>
    /// A binder may read request state that the recorded graph does not otherwise express - the request's
    /// output scale and maximum working scale among it - and turn it into different pixels at bounds,
    /// coverage, and density a cache identity would otherwise call interchangeable. A stage that reports
    /// <see langword="true"/> therefore has to carry that request state in its cache identity; a stage whose
    /// values are all fixed while recording must not, or it would lose its reuse for nothing.
    /// </remarks>
    internal bool HasExecutionContextBinder { get; }

    /// <summary>Gets the optional engine-authored Vulkan lowering for this stage.</summary>
    internal SpirvShaderLowering? SpirvLowering { get; }

    internal object StructuralIdentity { get; }

    /// <summary>Creates a coordinate-independent shader stage that transforms one resolved pixel value.</summary>
    /// <param name="source">
    /// SkSL with one <c>half4 apply(half4 color)</c> over premultiplied linear-light RGBA16F.
    /// </param>
    /// <param name="bindings">
    /// An immediate binding declaration callback; registered binders run during execution.
    /// </param>
    /// <param name="hitTest">
    /// A CPU output hit test, or <see langword="null"/> to forward to the input. Supply one when transparent
    /// input can produce non-zero alpha.
    /// </param>
    /// <param name="hitTestResources">
    /// Slot-addressed resources used by <paramref name="hitTest"/>, or <see langword="null"/>.
    /// </param>
    /// <returns>An immutable deferred shader description.</returns>
    /// <remarks>
    /// The stage preserves input bounds and scale. Filter-effect lowering may fold its working-scale contract into
    /// the first stage, but public stages do not fuse across analytic or antialiased coverage production.
    /// </remarks>
    /// <exception cref="ArgumentNullException"><paramref name="source"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException">
    /// The source grammar, entry point, declarations, or supplied bindings are invalid or incompatible.
    /// </exception>
    public static ShaderDescription CurrentPixel(
        string source,
        Action<ShaderBindingBuilder>? bindings = null,
        RenderHitTestContract? hitTest = null,
        IReadOnlyList<RenderResourceBinding>? hitTestResources = null)
        => CurrentPixel(
            new SkslSource(source, ShaderDescriptionKind.CurrentPixel),
            bindings,
            hitTest,
            hitTestResources);

    /// <summary>
    /// Creates a current-pixel stage from a source that was already normalized and validated.
    /// </summary>
    /// <remarks>
    /// Engine stages whose SkSL text is a compile-time constant share one parsed source so that recording a
    /// fragment does not re-tokenize and re-validate it.
    /// </remarks>
    public static ShaderDescription CurrentPixel(
        SkslSource source,
        Action<ShaderBindingBuilder>? bindings,
        RenderHitTestContract? hitTest = null,
        IReadOnlyList<RenderResourceBinding>? hitTestResources = null)
        => CreateCurrentPixel(source, spirvLowering: null, bindings, hitTest, hitTestResources);

    /// <summary>Creates a current-pixel stage with both its existing SkSL and Vulkan-native lowerings.</summary>
    /// <inheritdoc cref="CurrentPixel(string, Action{ShaderBindingBuilder}, RenderHitTestContract?, IReadOnlyList{RenderResourceBinding})" path="/param[@name='hitTest']|/param[@name='hitTestResources']"/>
    internal static ShaderDescription CurrentPixel(
        SkslSource source,
        SpirvShaderLowering spirvLowering,
