using System.Collections.Immutable;
using Beutl.Graphics.Effects;
using Beutl.Graphics.Rendering.Requests;
using Beutl.Media;

namespace Beutl.Graphics.Rendering;

public sealed partial class RenderNodeContext
{
    /// <summary>Records a source fragment painted through an <see cref="ImmediateCanvas"/>.</summary>
    /// <typeparam name="TState">The callback state type.</typeparam>
    /// <param name="state">Immutable state retained until the deferred callback runs.</param>
    /// <param name="draw">A non-null static painting callback; see <see cref="PaintedSourceDraw{TState}"/>.</param>
    /// <param name="fill">A request-borrowed fill, or <see langword="null"/>.</param>
    /// <param name="pen">A request-borrowed stroke pen, or <see langword="null"/>.</param>
    /// <param name="outputBounds">Finite, non-empty local bounds. Use <see cref="PenHelper"/> for strokes.</param>
    /// <param name="hitTest">An initialized hit-test contract describing which points the source claims.</param>
    /// <param name="scale">An initialized scale contract for repaintable or materialized content.</param>
    /// <param name="directReplayAtExactIntegerReduction">
    /// Whether the source may still be replayed directly when the surrounding transform reduces it by an exact
    /// integer factor. Pass <see langword="false"/> unless re-painting at the reduced size is what the source
    /// wants; that routes such a reduction through an intermediate so the downsample is filtered. It carries no
    /// default here on purpose: naming it is what selects this overload over the public one beside it.
    /// </param>
    /// <param name="deviceGridSensitivity">
    /// Whether device-grid phase affects the pixels. Analytically anti-aliased content is phase-dependent.
    /// </param>
    /// <param name="supportsDirectDstOut">
    /// Whether destination-out may paint directly. Overlapping coverage requires <see langword="false"/>.
    /// </param>
    /// <param name="resources">
    /// Optional additional declared resources this source depends on, on top of the fill and the pen. Every entry
    /// must already belong to the active request family.
    /// </param>
    /// <param name="rasterOutset">
    /// Extra padding, in the node's own coordinate space, that the rasterizer adds around
    /// <paramref name="outputBounds"/> so filtering or anti-aliasing that spills past the declared bounds is not
    /// clipped. Leave it default when the callback paints strictly inside its bounds.
    /// </param>
    /// <returns>A new transaction-scoped source fragment. The result is not published automatically.</returns>
    /// <remarks>
    /// This is the engine-side overload, and it keeps two things the public one beside it withholds:
    /// <paramref name="directReplayAtExactIntegerReduction"/>, which names a planner fast path an out-of-tree node
    /// has no model of and cannot decide for itself, and a bare <paramref name="resources"/> list converted to
    /// engine-only bindings that no declared hit test can address.
    /// </remarks>
    internal RenderFragmentHandle PaintedSource<TState>(
        TState state,
        PaintedSourceDraw<TState> draw,
        Brush.Resource? fill,
        Pen.Resource? pen,
        Rect outputBounds,
        RenderHitTestContract hitTest,
        RenderScaleContract scale,
        bool directReplayAtExactIntegerReduction,
        RenderDeviceGridSensitivity deviceGridSensitivity = RenderDeviceGridSensitivity.PhaseDependent,
        bool supportsDirectDstOut = true,
        IReadOnlyList<RenderResource>? resources = null,
        Thickness rasterOutset = default,
        TextPartTag? textPart = null,
        bool supportsDirectOpacity = false)
    {
        ThrowIfPaintedSourceInvalid(draw, hitTest, scale, outputBounds);

        // The result is sized from the declaration rather than grown into by a projection. Declaring none is
        // what every painted primitive that only fills and strokes does, so that case shares the empty array.
        IReadOnlyList<RenderResource> declared = resources ?? Array.Empty<RenderResource>();
        RenderResourceBinding[] engineBindings = declared.Count == 0
            ? []
            : new RenderResourceBinding[declared.Count];
        for (int index = 0; index < engineBindings.Length; index++)
            engineBindings[index] = RenderResourceBinding.CreateEngineBinding(declared[index]);

        return PaintedSourceCore(
            state,
            draw,
            fill,
            pen,
            outputBounds,
            rasterOutset,
            hitTest,
            scale,
            directReplayAtExactIntegerReduction,
            deviceGridSensitivity,
            supportsDirectDstOut,
            supportsDirectOpacity,
            engineBindings,
            textPart);
    }


    /// <summary>
    /// Records a source fragment that paints itself with a fill brush and a stroke pen through an
    /// <see cref="ImmediateCanvas"/>.
    /// </summary>
    /// <typeparam name="TState">The type of the state handed back to <paramref name="draw"/> unchanged.</typeparam>
    /// <param name="state">
    /// The state the callback paints from. Treat it as immutable once recorded: the callback runs later, so a value
    /// mutated after this call changes what the fragment paints without the engine noticing.
    /// </param>
    /// <param name="draw">
    /// A non-null painting callback. Declare it as a static lambda so it carries no per-frame identity; see
    /// <see cref="PaintedSourceDraw{TState}"/>.
    /// </param>
    /// <param name="fill">
    /// The fill brush the callback receives, or <see langword="null"/> for an unfilled source. A non-null brush is
    /// borrowed for the request, so the caller keeps ownership of it.
    /// </param>
    /// <param name="pen">
    /// The stroke pen the callback receives, or <see langword="null"/> for an unstroked source. A non-null pen is
    /// borrowed for the request, so the caller keeps ownership of it.
    /// </param>
    /// <param name="outputBounds">
    /// The finite, non-empty bounds the callback paints within, in the node's own coordinate space. Compute stroked
    /// bounds with <see cref="PenHelper.GetBounds(Rect, Pen.Resource)"/> so they follow the same stroke-alignment and
    /// offset convention as the built-in shape nodes.
    /// </param>
    /// <param name="hitTest">An initialized hit-test contract describing which points the source claims.</param>
    /// <param name="scale">
    /// An initialized scale contract. Use <see cref="RenderScaleContract.Vector"/> for content the callback can
    /// re-paint at any density, and a materializing contract for content that is only correct at its working scale.
    /// </param>
    /// <param name="deviceGridSensitivity">
    /// Whether the painted pixels depend on where the device pixel grid falls. Keep the
    /// <see cref="RenderDeviceGridSensitivity.PhaseDependent"/> default for analytically anti-aliased content, and
    /// declare <see cref="RenderDeviceGridSensitivity.Insensitive"/> only when a sub-pixel shift of the grid cannot
    /// change the output.
    /// </param>
    /// <param name="supportsDirectDstOut">
    /// Whether the source may be painted straight into a destination-out composite instead of an isolated layer.
    /// Set it to <see langword="false"/> when the callback paints overlapping coverage that would double up.
    /// </param>
    /// <param name="bindings">
    /// Additional slot-addressed resources, or <see langword="null"/>.
    /// </param>
    /// <param name="rasterOutset">
    /// Local buffer-only padding for filtering or anti-aliasing outside <paramref name="outputBounds"/>.
    /// </param>
    /// <returns>A new transaction-scoped source fragment. The result is not published automatically.</returns>
    public RenderFragmentHandle PaintedSource<TState>(
        TState state,
        PaintedSourceDraw<TState> draw,
        Brush.Resource? fill,
        Pen.Resource? pen,
        Rect outputBounds,
        RenderHitTestContract hitTest,
        RenderScaleContract scale,
        RenderDeviceGridSensitivity deviceGridSensitivity = RenderDeviceGridSensitivity.PhaseDependent,
        bool supportsDirectDstOut = true,
        IReadOnlyList<RenderResourceBinding>? bindings = null,
        Thickness rasterOutset = default)
        where TState : notnull
        => PaintedSourceWithBindings(null, state, draw, fill, pen, outputBounds, hitTest, scale,
            deviceGridSensitivity, supportsDirectDstOut, bindings, rasterOutset);

    internal RenderFragmentHandle PaintedSourceWithBindings<TState>(
        TextPartTag? textPart,
        TState state,
        PaintedSourceDraw<TState> draw,
        Brush.Resource? fill,
        Pen.Resource? pen,
        Rect outputBounds,
        RenderHitTestContract hitTest,
        RenderScaleContract scale,
        RenderDeviceGridSensitivity deviceGridSensitivity = RenderDeviceGridSensitivity.PhaseDependent,
        bool supportsDirectDstOut = true,
        IReadOnlyList<RenderResourceBinding>? bindings = null,
        Thickness rasterOutset = default,
        bool supportsDirectOpacity = false)
        where TState : notnull
    {
        ThrowIfPaintedSourceInvalid(draw, hitTest, scale, outputBounds);
        IReadOnlyList<RenderResourceBinding> declaredBindings = bindings ?? Array.Empty<RenderResourceBinding>();
        RenderDescriptionValidation.ThrowIfBindingsUndeclarable(declaredBindings, nameof(bindings));

        return PaintedSourceCore(
            state,
            draw,
            fill,
            pen,
            outputBounds,
            rasterOutset,
            hitTest,
            scale,
            directReplayAtExactIntegerReduction: false,
            deviceGridSensitivity,
            supportsDirectDstOut,
            supportsDirectOpacity,
            declaredBindings,
            textPart);
    }

    // Both overloads check these first, so a bad declaration is reported before their own resource checks.
    private static void ThrowIfPaintedSourceInvalid<TState>(
        PaintedSourceDraw<TState> draw,
        RenderHitTestContract hitTest,
        RenderScaleContract scale,
        Rect outputBounds)
    {
        ArgumentNullException.ThrowIfNull(draw);
        hitTest.ThrowIfUninitialized(nameof(hitTest));
        scale.ThrowIfUninitialized(nameof(scale));
        RenderDescriptionValidation.ThrowUnlessFiniteNonEmpty(outputBounds, nameof(outputBounds));
    }

    private RenderFragmentHandle PaintedSourceCore<TState>(
        TState state,
        PaintedSourceDraw<TState> draw,
        Brush.Resource? fill,
        Pen.Resource? pen,
        Rect outputBounds,
        Thickness rasterOutset,
        RenderHitTestContract hitTest,
        RenderScaleContract scale,
        bool directReplayAtExactIntegerReduction,
        RenderDeviceGridSensitivity deviceGridSensitivity,
        bool supportsDirectDstOut,
        bool supportsDirectOpacity,
        IReadOnlyList<RenderResourceBinding> declaredBindings,
        TextPartTag? textPart)
    {
        OpaqueRenderBoundsContract bounds = OpaqueRenderBoundsContract.Source(outputBounds, rasterOutset);
        GetTransaction();

        // Sized for what goes in it: the declared bindings, then the fill and the pen where present. A
        // list sized to the declaration alone reallocates on the first of those two appends.
        var bindings = new RenderResourceBinding[
            declaredBindings.Count + (fill is null ? 0 : 1) + (pen is null ? 0 : 1)];
        for (int index = 0; index < declaredBindings.Count; index++)
            bindings[index] = declaredBindings[index];

        int appended = declaredBindings.Count;
        if (fill is not null)
            bindings[appended++] = RenderResourceBinding.CreateEngineBinding(Borrow(fill));
        if (pen is not null)
            bindings[appended++] = RenderResourceBinding.CreateEngineBinding(Borrow(pen));

        var source = new PlainPaintedSource<TState>(
            state,
            draw,
            fill,
            pen,
            DistinctResources(bindings));
        // Both callbacks are static, so the description's identity is the pair of declarations rather than
        // this frame's helper instance, which a method group over `source` would have made it.
        Action<EngineDirectRenderSession, PlainPaintedSource<TState>>? directReplay =
            ContainsDrawableBrush(fill, pen)
                ? null
                : static (session, source) => source.ExecuteDirect(session);
        OpaqueRenderDescription description = OpaqueRenderDescription.CreateEngineSource(
            state: source,
            execute: static (session, source) => source.Execute(session),
            directReplay: directReplay,
            bounds: bounds,
            hitTest: hitTest,
            scale: scale,
            directReplayAtExactIntegerReduction: directReplayAtExactIntegerReduction,
            deviceGridSensitivity: deviceGridSensitivity,
            supportsDirectDstOut: supportsDirectDstOut,
            supportsDirectOpacity: supportsDirectOpacity,
            resources: bindings);
        return OpaqueSource(description, textPart);
    }

    /// <summary>Lists a painted source's declared resources once each, in declaration order.</summary>
    /// <remarks>The list holds a handful of entries, so a scan costs less than building a set.</remarks>
    private static RenderResource[] DistinctResources(RenderResourceBinding[] bindings)
    {
        var distinct = new RenderResource[bindings.Length];
        int count = 0;
        for (int index = 0; index < bindings.Length; index++)
        {
            RenderResource resource = bindings[index].Resource;
            bool seen = false;
            for (int other = 0; other < count; other++)
            {
                if (ReferenceEquals(distinct[other], resource))
                {
                    seen = true;
                    break;
                }
            }

            if (!seen)
                distinct[count++] = resource;
        }

        return count == distinct.Length ? distinct : distinct[..count];
    }

    private static bool ContainsDrawableBrush(Brush.Resource? fill, Pen.Resource? pen)
        => ContainsDrawableBrush(fill) || ContainsDrawableBrush(pen?.Brush);

    private static bool ContainsDrawableBrush(Brush.Resource? brush)
    {
        // A presenter chain is normally absent and never long, so the cycle guard is built only once one
