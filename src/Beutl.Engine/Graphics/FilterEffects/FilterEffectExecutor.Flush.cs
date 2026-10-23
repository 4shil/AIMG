using Beutl.Graphics.Rendering;
using Beutl.Media;
using Microsoft.Extensions.Logging;
using SkiaSharp;

namespace Beutl.Graphics.Effects;

public sealed partial class FilterEffectExecutor
{
    /// <summary>The widest target list a flush plan is held on the stack for.</summary>
    /// <remarks>
    /// A flush almost always sees one target - a split effect is what produces more, and the widest any
    /// built-in reaches across the graphics suite is nine. Past this width the plan is heap-allocated.
    /// </remarks>
    private const int StackFlushPlanLimit = 16;

    public void Flush(bool force = true) => Flush(force, callbackOptions: null);

    /// <param name="force">Whether to materialize the targets even without a pending Skia chain.</param>
    /// <param name="callbackOptions">
    /// Placement options for a custom effect receiving the materialized targets, or <see langword="null"/> outside a callback.
    /// </param>
    /// <returns>Where the content was laid on the device grid, or <see langword="null"/> when none of it was.</returns>
    private AlignedPlacement? Flush(bool force, CustomFilterEffectOptions? callbackOptions)
    {
        bool hasFilter = Builder.HasFilter();
        if (!force && !hasFilter)
        {
            _pendingSkiaTargets = null;
            _pendingChainNeedsBoundsCoordinates = false;
            return null;
        }

        using var paint = hasFilter ? new SKPaint() : null;
        paint?.ImageFilter = Builder.GetFilter();

        int count = CurrentTargets.Count;
        Span<FlushTarget?> plan = count <= StackFlushPlanLimit
            ? stackalloc FlushTarget?[StackFlushPlanLimit]
            : new FlushTarget?[count];
        plan = plan[..count];
        CustomFilterEffectOptions options = callbackOptions.GetValueOrDefault();
        bool alignToDeviceGrid = options.HasFlag(CustomFilterEffectOptions.KeepsPlacement);
        bool reuseRasters = options.HasFlag(CustomFilterEffectOptions.AcceptsMaterializedTargets) && !hasFilter;
        PlanFlush(plan, hasFilter, alignToDeviceGrid, reuseRasters, keepDeviceFootprint: callbackOptions is null);
        AlignedPlacement? placement = MaterializeFlush(plan, paint, hasFilter, alignToDeviceGrid, reuseRasters);

        _pendingSkiaTargets = null;
        _pendingChainNeedsBoundsCoordinates = false;
        Builder.Clear();
        return placement;
    }

    /// <summary>
    /// Resolves each target's flush frame, and settles <see cref="WorkingScale"/> for the whole flush.
    /// </summary>
    /// <remarks>
    /// Separate from materialization because the dimension clamp belongs to the flush rather than to one
    /// target: a target whose buffer would exceed the axis limit lowers the density every other target is
    /// then allocated at, so none may be allocated until all of them have been measured. The plan is
    /// positional - slot <c>i</c> answers for the target at index <c>i</c> - which is what lets
    /// materialization read it while removing entries from the list it was measured against.
    /// </remarks>
    private void PlanFlush(Span<FlushTarget?> plan, bool hasFilter, bool alignToDeviceGrid, bool reuseRasters,
        bool keepDeviceFootprint)
    {
        for (int i = 0; i < plan.Length; i++)
        {
            plan[i] = null;
            EffectTarget target = CurrentTargets[i];
            if (reuseRasters && target.IsMaterialized)
                continue;
            // Re-clamp against the physical runtime footprint. A retained raster can be wider than
            // semantic Bounds after a custom effect moves or shrinks the target.
            Rect allocationBounds = hasFilter ? target.OriginalBounds : target.Bounds;
            if (RenderScaleUtilities.IsEmptyBounds(allocationBounds)
                || !RenderScaleUtilities.IsAllocatableBounds(allocationBounds))
                continue;

            FlushTarget flushTarget = ResolveFlushTarget(target, hasFilter, keepDeviceFootprint);
            if (!RenderScaleUtilities.IsAllocatableBounds(flushTarget.PhysicalBounds))
                continue;

            plan[i] = flushTarget;
            ClampWorkingScaleToFlushBudget(target, flushTarget, hasFilter, alignToDeviceGrid);
        }
    }

    /// <summary>Lowers <see cref="WorkingScale"/> when this target's flush buffer would exceed the axis limit.</summary>
    private void ClampWorkingScaleToFlushBudget(
        EffectTarget target,
        FlushTarget flushTarget,
        bool hasFilter,
        bool alignToDeviceGrid)
    {
        // A buffer laid on the device grid covers every pixel the bounds touch, which a fractional origin can widen
        // by one.
        bool aligned = AlignsToDeviceGrid(target, hasFilter, alignToDeviceGrid);
        bool exactFootprint = aligned || hasFilter || flushTarget.KeepDeviceFootprint;
        Rect budgetBounds = hasFilter && !aligned
            ? ResolveDeviceRoundingSource(target, flushTarget)
            : exactFootprint ? target.Bounds : new Rect(default, target.Bounds.Size);
        BufferDimensionBudget budget = Budget;
        float fit = exactFootprint
            ? budget.ClampWorkingScaleToExactFootprint(
                budgetBounds.Translate(target.Allocation.DeviceGridOffset),
                WorkingScale)
            : budget.ClampWorkingScale(budgetBounds, WorkingScale);
        if (fit >= WorkingScale)
            return;

        s_logger.LogWarning(
            "Working scale clamped {From} -> {To} to keep an effect buffer within the {Limit} px GPU axis limit (bounds {Bounds}).",
            WorkingScale, fit, budget.MaxDimension, budgetBounds);
        WorkingScale = fit;
    }

    /// <summary>Allocates a buffer for every planned target and draws the pending chain into it.</summary>
    /// <returns>Where the content was laid on the device grid, or <see langword="null"/> when none of it was.</returns>
    private AlignedPlacement? MaterializeFlush(
        ReadOnlySpan<FlushTarget?> plan,
        SKPaint? paint,
        bool hasFilter,
        bool alignToDeviceGrid,
        bool reuseRasters)
    {
        // Only a flush that lays its targets on the device grid returns where it put them.
        List<TargetPlacement>? placements = null;
        bool aligned = false;
        // 'planned' counts targets consumed rather than list positions, so it keeps naming the slot this
        // target was measured into while removals move the list index back under it.
        for (int i = 0, planned = 0; i < CurrentTargets.Count; i++, planned++)
        {
            EffectTarget target = CurrentTargets[i];
            if (reuseRasters && target.IsMaterialized)
                continue;

            Rect allocationBounds = hasFilter ? target.OriginalBounds : target.Bounds;
            if (RenderScaleUtilities.IsEmptyBounds(allocationBounds))
            {
                // An empty target has nothing to render; drop it in every mode (it is not an
                // allocation failure), so degenerate glyph/GPU no-op cases do not fail delivery.
                target.Dispose();
                CurrentTargets.RemoveAt(i);
                i--;
                continue;
            }

            if (plan[planned] is not { } flushTarget)
            {
                ReportUnallocatableBounds(target, i, allocationBounds);
                i--;
                continue;
            }

            float w = WorkingScale;
            if (!hasFilter && CanReuseEffectItemTarget(target, w))
            {
                if (alignToDeviceGrid)
                    (placements ??= []).Add(new TargetPlacement(target.Bounds, target.Bounds));
                continue;
            }

            FlushGeometry geometry = ResolveFlushGeometry(
                target,
                flushTarget,
                w,
                hasFilter,
                alignToDeviceGrid);
            if (geometry.DeviceBounds.Width == 0 || geometry.DeviceBounds.Height == 0)
            {
                // Bounds with a zero extent have nothing to render either.
                CurrentTargets.RemoveAt(i);
                i--;
                continue;
            }

            EffectTarget? newTarget = EffectTargetAllocation.Allocate(
                _settings.RenderTargetLeaseSession,
                geometry.Bounds,
                w,
                geometry.DeviceBounds,
                geometry.DeviceGridOffset,
                geometry.PreserveImperativeRasterPlacement);
            if (newTarget is null)
            {
                ReportRefusedFlushBuffer(target, i, geometry.DeviceBounds, w, flushTarget.PhysicalBounds);
                i--;
                continue;
            }

            DrawIntoFlushTarget(target, newTarget, flushTarget, geometry, paint, w);
            newTarget.OriginalBounds = target.OriginalBounds;
            newTarget.CompleteBounds = target.CompleteBounds;
            newTarget.TextPart = target.TextPart;
            newTarget.KeepDeviceFootprintOnFlush = target.KeepDeviceFootprintOnFlush;
            if (alignToDeviceGrid)
                (placements ??= []).Add(new TargetPlacement(target.Bounds, newTarget.Bounds));
            if (AlignsToDeviceGrid(target, hasFilter, alignToDeviceGrid))
            {
                newTarget.ContentBounds = target.Bounds;
                aligned = true;
            }
            CurrentTargets[i] = newTarget;
            target.Dispose();
        }

        return aligned && placements is not null ? new AlignedPlacement(placements) : null;
    }

    /// <summary>Reports a target whose own bounds no allocator could be asked for.</summary>
    private void ReportUnallocatableBounds(EffectTarget target, int index, Rect allocationBounds)
    {
        // Non-finite/negative bounds cannot be allocated (and would crash the native
        // allocator), so never reach it: delivery fails fast, preview drops the target.
        s_logger.LogWarning(
            "Effect flush buffer allocation failed (non-allocatable bounds {Bounds}); preview drops this target, delivery render fails fast.",
            allocationBounds);
        DropUnflushableTarget(
            target,
            index,
            $"Effect flush buffer allocation failed (non-allocatable bounds {allocationBounds}).");
    }

    /// <summary>Reports a flush buffer the allocator would not give.</summary>
    private void ReportRefusedFlushBuffer(
        EffectTarget target,
        int index,
        PixelRect deviceBounds,
        float w,
        Rect physicalBounds)
    {
        // The layer would silently vanish from the output otherwise — make the failure visible.
        s_logger.LogWarning(
            "Effect flush buffer allocation failed ({Width}x{Height} px, w {WorkingScale}, bounds {Bounds}); preview drops this target, delivery render fails fast.",
            deviceBounds.Width, deviceBounds.Height, w, physicalBounds);
        DropUnflushableTarget(
            target,
            index,
            $"Effect flush buffer allocation failed ({deviceBounds.Width}x{deviceBounds.Height} px, w {w}, bounds {physicalBounds}).");
    }

    /// <summary>Reports a target that cannot be flushed, and takes it out of the chain.</summary>
    /// <remarks>
    /// Delivery throws before the removal, so a render that was asked for exact output never returns a
    /// frame missing a layer; preview drops the target and records that the content went missing.
    /// </remarks>
    private void DropUnflushableTarget(EffectTarget target, int index, string message)
    {
        target.Dispose();
        EffectTargetAllocation.FailDeliveryOrDrop(Intent, _settings.RenderTargetLeaseSession, message);
        CurrentTargets.RemoveAt(index);
    }

    /// <summary>
    /// Where a flush buffer sits on the device grid, the raster frame it is drawn in, and the bounds and placement
    /// the new target takes.
    /// </summary>
    private readonly record struct FlushGeometry(
        PixelRect DeviceBounds,
        Vector DeviceGridOffset,
        Rect RasterBounds,
        Rect Bounds,
        bool PreserveImperativeRasterPlacement);

    /// <summary>The bounds of a target's content before a flush, and of the whole pixels the flush laid it on.</summary>
    internal readonly record struct TargetPlacement(Rect Content, Rect Aligned)
    {
        public TargetPlacement Union(TargetPlacement other)
            => new(Content.Union(other.Content), Aligned.Union(other.Aligned));
    }

    /// <summary>Where a flush laid each target's content on the device grid.</summary>
    internal sealed class AlignedPlacement(List<TargetPlacement> targets)
    {
        // How far apart, beside the size of the edges, two edges may be and still be one. A callback finds an edge again
        // from other edges and sizes, as a union finds its right edge from its left edge and its width, and the rounding
        // of that arithmetic can leave it a few units in the last place off the edge it lies on.
        private const float EdgeTolerance = 1e-6f;

        /// <summary>
        /// Moves each edge of <paramref name="bounds"/> that lies on or beyond the laid-out one back by as much as the
        /// content's edge lay inside it. An edge a callback moved inwards stays where it put it.
        /// </summary>
        /// <remarks>
        /// The bounds are measured against the targets they hold whole, as a copy, an expansion or a merge of them holds
        /// them; or else the ones they overlap, as a crop of one does; or else all of them.
        /// </remarks>
        public Rect Restore(Rect bounds)
        {
            if ((Join(bounds, whole: true) ?? Join(bounds, whole: false) ?? Join(bounds: null, whole: false))
                is not { } placement)
            {
                return bounds;
            }

            (Rect content, Rect aligned) = placement;
            if (bounds == aligned)
                return content;

            float left = Start(bounds.Left, aligned.Left, content.Left);
            float top = Start(bounds.Top, aligned.Top, content.Top);
            float right = End(bounds.Right, aligned.Right, content.Right);
            float bottom = End(bounds.Bottom, aligned.Bottom, content.Bottom);
            return right > left && bottom > top ? new Rect(left, top, right - left, bottom - top) : bounds;
        }

        // The targets the bounds hold whole, or overlap; every target when no bounds are given.
        private TargetPlacement? Join(Rect? bounds, bool whole)
        {
            TargetPlacement? joined = null;
            foreach (TargetPlacement target in targets)
            {
                if (bounds is { } b && !(whole ? Holds(b, target.Aligned) : b.Intersects(target.Aligned)))
                    continue;

                joined = joined is { } j ? j.Union(target) : target;
            }

