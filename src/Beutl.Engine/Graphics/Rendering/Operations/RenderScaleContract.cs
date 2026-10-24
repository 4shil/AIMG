using System.Collections.ObjectModel;
using System.Reflection;

namespace Beutl.Graphics.Rendering;

/// <summary>Both density maps of a supply-mapping contract, answered by an engine object instead of bound delegates.</summary>
internal interface IRenderScaleMap
{
    EffectiveScale MapSupply(EffectiveScale supply);

    EffectiveScale MapDemand(EffectiveScale demand);
}

public readonly struct RenderScaleContract
{
    private readonly RenderScaleContractKind _kind;
    private readonly Func<RenderScaleContext, float>? _resolve;
    // A Func<EffectiveScale, EffectiveScale>, or an IRenderScaleMap that also answers the backward map.
    private readonly object? _mapInputSupply;
    private readonly Func<EffectiveScale, EffectiveScale>? _mapOutputDemandToInput;
    private readonly object? _structuralIdentity;

    private RenderScaleContract(RenderScaleContractKind kind)
    {
        _kind = kind;
        _resolve = null;
        _mapInputSupply = null;
        _mapOutputDemandToInput = null;
        _structuralIdentity = kind;
    }

    private RenderScaleContract(Func<RenderScaleContext, float> resolve, object structuralIdentity)
    {
        _kind = RenderScaleContractKind.Custom;
        _resolve = resolve;
        _mapInputSupply = null;
        _mapOutputDemandToInput = null;
        _structuralIdentity = structuralIdentity;
    }

    private RenderScaleContract(
        Func<EffectiveScale, EffectiveScale> mapInputSupply,
        object structuralIdentity)
    {
        _kind = RenderScaleContractKind.MapInputSupply;
        _resolve = null;
        _mapInputSupply = mapInputSupply;
        _mapOutputDemandToInput = null;
        _structuralIdentity = new RenderScaleContractStructuralIdentity(_kind, structuralIdentity);
    }

    private RenderScaleContract(
        Func<EffectiveScale, EffectiveScale> mapInputSupply,
        Func<EffectiveScale, EffectiveScale> mapOutputDemandToInput,
        object structuralIdentity)
    {
        _kind = RenderScaleContractKind.MapInputSupply;
        _resolve = null;
        _mapInputSupply = mapInputSupply;
        _mapOutputDemandToInput = mapOutputDemandToInput;
        _structuralIdentity = new RenderScaleContractStructuralIdentity(_kind, structuralIdentity);
    }

    private RenderScaleContract(IRenderScaleMap map, object structuralIdentity)
    {
        _kind = RenderScaleContractKind.MapInputSupply;
        _resolve = null;
        _mapInputSupply = map;
        _mapOutputDemandToInput = null;
        _structuralIdentity = structuralIdentity;
    }

    public static RenderScaleContract Vector { get; } = new(RenderScaleContractKind.Vector);

    public static RenderScaleContract PreserveInputSupply { get; } = new(RenderScaleContractKind.PreserveInputSupply);

    public static RenderScaleContract MaterializeAtWorkingScale { get; } =
        new(RenderScaleContractKind.MaterializeAtWorkingScale);

    /// <summary>
    /// Maps both directions of the density relationship of an element-wise one-input operation: the resolved
    /// input supply forward to the output supply, and the resolved output demand backward to the input demand.
    /// </summary>
    /// <param name="map">
    /// A pure metadata callback that maps the corresponding input supply to the output supply.
    /// The callback may return <see cref="EffectiveScale.Unbounded"/>.
    /// </param>
    /// <param name="mapOutputDemandToInput">
    /// A pure metadata callback that maps a concrete output demand to the concrete input demand that satisfies
    /// it. It must return a finite positive density; the engine bounds the result by the request ceiling.
    /// </param>
    /// <returns>A declarative bidirectional one-input density mapping contract.</returns>
    /// <remarks>
    /// This is the complete form and the right default for a one-input density map. An operation that enlarges
    /// its input lowers its output supply and raises its input demand, so a purely forward map would let an
    /// unbounded input rasterize below the density the enlargement consumes.
    /// Both callbacks may be evaluated again during graph-wide metadata resolution, so they must remain
    /// deterministic and side-effect-free. The backward map is not derived from the forward one: the forward
    /// map may collapse to <see cref="EffectiveScale.Unbounded"/> and need not be invertible.
    /// </remarks>
    public static RenderScaleContract MapInputSupply(
        Func<EffectiveScale, EffectiveScale> map,
        Func<EffectiveScale, EffectiveScale> mapOutputDemandToInput)
    {
        ArgumentNullException.ThrowIfNull(map);
        ArgumentNullException.ThrowIfNull(mapOutputDemandToInput);
        RenderDescriptionValidation.ValidatePureMetadataCallback(map, nameof(map));
        RenderDescriptionValidation.ValidatePureMetadataCallback(
            mapOutputDemandToInput,
            nameof(mapOutputDemandToInput));
        return new RenderScaleContract(
            map,
            mapOutputDemandToInput,
            new RenderScaleBidirectionalMappingStructuralIdentity(
                RenderDescriptionValidation.StructuralIdentityOf(map),
                RenderDescriptionValidation.StructuralIdentityOf(mapOutputDemandToInput)));
    }

    /// <summary>
    /// Maps the resolved supply metadata of an element-wise one-input operation that consumes its input at the
    /// density its own consumer demands, so backward demand passes through unchanged.
    /// </summary>
    /// <param name="map">
    /// A pure metadata callback that maps the corresponding input supply to the output supply.
    /// The callback may return <see cref="EffectiveScale.Unbounded"/>.
    /// </param>
    /// <returns>A declarative forward-only one-input supply mapping contract.</returns>
    /// <remarks>
    /// The unchanged demand is the precondition, not a degraded default: it is what a supply map that reports a
    /// different density without resampling, or one that collapses to <see cref="EffectiveScale.Unbounded"/>,
    /// actually needs. An operation that resamples — an enlargement, a reduction — must use
    /// <see cref="MapInputSupply"/> instead, because leaving demand unchanged lets an unbounded input
    /// materialize below the density the operation consumes and blurs the result by the resampling factor.
    /// The callback may be evaluated again during graph-wide metadata resolution when an upstream fragment has
    /// symbolic recording metadata, so it must remain deterministic and side-effect-free.
    /// </remarks>
    public static RenderScaleContract MapInputSupplyPreservingDemand(
        Func<EffectiveScale, EffectiveScale> map)
    {
        ArgumentNullException.ThrowIfNull(map);
        RenderDescriptionValidation.ValidatePureMetadataCallback(map, nameof(map));
        return new RenderScaleContract(map, RenderDescriptionValidation.StructuralIdentityOf(map));
    }

    /// <summary>
    /// Maps input supply with a forward map that reads call-owned state instead of closing over it.
    /// </summary>
    /// <typeparam name="TState">The immutable state the map reads.</typeparam>
    /// <param name="state">The per-recording values the map needs, which are request data.</param>
    /// <param name="map">A pure forward supply map, declared <see langword="static"/>.</param>
    public static RenderScaleContract MapInputSupplyPreservingDemand<TState>(
        TState state,
        Func<TState, EffectiveScale, EffectiveScale> map)
    {
        ArgumentNullException.ThrowIfNull(map);
        RenderDescriptionValidation.ValidatePureMetadataCallback(map, nameof(map));
        var binding = new ScaleMapping<TState>(state, map, null);
        return new RenderScaleContract(
            binding.MapSupply,
            RenderDescriptionValidation.StructuralIdentityOf(map));
    }

    /// <summary>
    /// Resolves this operation's own concrete supply density from its inputs, output bounds, and the request's
    /// output scale and ceiling.
    /// </summary>
    /// <param name="resolve">
    /// A pure metadata callback returning a finite positive density. A throw or an invalid result fails the
    /// recording rather than being sanitized to a fallback.
    /// </param>
    /// <returns>A custom supply-resolving contract.</returns>
    /// <remarks>
    /// A custom resolver declares no backward map, so an output demand reaches this operation's inputs unchanged.
    /// A one-input operation that resamples must use <see cref="MapInputSupply"/> instead.
    /// </remarks>
    public static RenderScaleContract Custom(
        Func<RenderScaleContext, float> resolve)
    {
        ArgumentNullException.ThrowIfNull(resolve);
        RenderDescriptionValidation.ValidatePureMetadataCallback(resolve, nameof(resolve));
        return new RenderScaleContract(
            resolve,
            RenderDescriptionValidation.StructuralIdentityOf(resolve));
    }

    /// <summary>
    /// Maps input supply and backward demand with callbacks that read call-owned state.
    /// </summary>
    /// <typeparam name="TState">The immutable state the maps read.</typeparam>
    /// <param name="state">The per-recording values the maps need, which are request data.</param>
    /// <param name="map">A pure forward supply map, declared <see langword="static"/>.</param>
    /// <param name="mapOutputDemandToInput">A pure backward demand map, declared the same way.</param>
    public static RenderScaleContract MapInputSupply<TState>(
        TState state,
        Func<TState, EffectiveScale, EffectiveScale> map,
        Func<TState, EffectiveScale, EffectiveScale> mapOutputDemandToInput)
    {
        ArgumentNullException.ThrowIfNull(map);
        ArgumentNullException.ThrowIfNull(mapOutputDemandToInput);
        RenderDescriptionValidation.ValidatePureMetadataCallback(map, nameof(map));
        RenderDescriptionValidation.ValidatePureMetadataCallback(
            mapOutputDemandToInput,
            nameof(mapOutputDemandToInput));
        var binding = new ScaleMapping<TState>(state, map, mapOutputDemandToInput);
        return new RenderScaleContract(
            binding.MapSupply,
            binding.MapDemand,
            new RenderScaleBidirectionalMappingStructuralIdentity(
                RenderDescriptionValidation.StructuralIdentityOf(map),
                RenderDescriptionValidation.StructuralIdentityOf(mapOutputDemandToInput)));
    }

    /// <summary>
    /// Maps input supply and backward demand through an engine object, under an identity its caller computed once
    /// with <see cref="CreateMapInputSupplyIdentity"/>.
    /// </summary>
    internal static RenderScaleContract MapInputSupply(IRenderScaleMap map, object structuralIdentity)
    {
        ArgumentNullException.ThrowIfNull(map);
        ArgumentNullException.ThrowIfNull(structuralIdentity);
        return new RenderScaleContract(map, structuralIdentity);
    }

    /// <summary>The identity <see cref="MapInputSupply{TState}"/> gives a contract with these two maps.</summary>
    internal static object CreateMapInputSupplyIdentity(Delegate map, Delegate mapOutputDemandToInput)
        => new RenderScaleContractStructuralIdentity(
