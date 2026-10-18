using Avalonia;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Xaml.Interactivity;
using Beutl.Configuration;
using Beutl.Editor.Components.Helpers;
using Beutl.Editor.Components.TimelineTab.ViewModels;
using Beutl.Editor.Services;
using Beutl.Media.Decoding;
using Beutl.ProjectSystem;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using TimeRange = Beutl.Media.TimeRange;

namespace Beutl.Editor.Components.TimelineTab.Views;

public sealed partial class ElementView
{
    internal static double CalculateRightResizeX(
        double pointerX,
        double? afterStartX,
        double leftX,
        double? originalDurationWidth,
        bool ripple)
    {
        double x = ripple || afterStartX is null ? pointerX : Math.Min(afterStartX.Value, pointerX);

        if (originalDurationWidth is { } maxWidth)
        {
            x = Math.Min(x, leftX + maxWidth);
        }

        return x;
    }

    internal static double CalculateLeftResizeX(
        double pointerX,
        double? beforeEndX,
        double? rippleFloorX,
        bool ripple)
    {
        if (beforeEndX is null) return pointerX;

        double floor = ripple && rippleFloorX is { } f ? f : beforeEndX.Value;
        return Math.Max(floor, pointerX);
    }

    // Smallest Start among same-layer elements that end at or before the target's start —
    // the set ripple pushes left. Its Start hitting 0 bounds how far the left edge can grow.
    private static MediaTime? GetLeftmostUpstreamStart(Scene scene, Element element)
    {
        MediaTime? leftmost = null;
        foreach (Element other in scene.Children)
        {
            if (other != element && other.ZIndex.Value == element.ZIndex.Value && other.Range.End <= element.Start.Value)
            {
                if (leftmost is not { } cur || other.Start.Value < cur)
                {
                    leftmost = other.Start.Value;
                }
            }
        }

        return leftmost;
    }

    // Restore previews when a drag is cancelled or its completion animation fails.
    private static void ForceRestoreVisualToModel(IEnumerable<ElementViewModel> targets)
    {
        foreach (ElementViewModel vm in targets)
        {
            // Restoration must not let one element's failure escape an event handler.
            try
            {
                float scale = vm.Timeline.Options.Value.Scale;
                vm.BorderMargin.Value = new Thickness(vm.Model.Start.Value.TimeToPixel(scale), 0, 0, 0);
                vm.Margin.Value = new Thickness(0, vm.GetTop(), 0, 0);
                vm.Width.Value = vm.Model.Length.Value.TimeToPixel(scale);
            }
            catch (Exception ex)
            {
                s_logger.LogWarning(ex, "Failed to restore visual state to model for element {Id}.", vm.Model.Id.Value);
            }
        }
    }

    // Must await: a fire-and-forget AnimationRequest swallows exceptions
    // and leaves the visual stuck where the drag took it.
    private static async Task AnimateToModelAsync(
        (ElementViewModel ViewModel, ElementViewModel.PrepareAnimationContext Context)[] animations,
        Action<Exception> logFailure)
    {
        try
        {
            await Task.WhenAll(animations.Select(a => a.ViewModel.AnimationRequest(a.Context)));
        }
        catch (Exception ex)
        {
            logFailure(ex);
            ForceRestoreVisualToModel(animations.Select(a => a.ViewModel));
        }
    }

    private sealed class _ResizeBehavior : Behavior<ElementView>
    {
        private record struct ElementResizeContext(
            ElementViewModel ViewModel,
            Element? Before,
            Element? After,
            MediaTime RecordedStartTime,
            MediaTime RecordedEndTime,
            MediaTime? LeftmostUpstreamStart,
            MediaTime? OriginalDuration,
            SlippableMedia.ResizeConstraints? MediaConstraints,
            bool ResampleRange);

        private enum TrimDragKind { None, Roll, Slide }

        private record struct TrimSegment(
            ElementViewModel ViewModel,
            double InitialLeft,
            double InitialWidth,
            TimeRange InitialRange,
            SlippableMedia.Target? ResampleTarget = null,
            bool ResampleRange = false);

        private record struct TrimDragContext(
            TrimDragKind Kind,
            TrimSegment[] Fronts,
            TrimSegment[] Middles,
            TrimSegment[] Backs,
            ElementTrimPair[] RollPairs,
            ElementSlideLane[] SlideLanes,
            double InitialPointerX,
            Func<MediaTime, MediaTime> ClampDelta);

        private bool _pressed;
        private AlignmentX _resizeType;
        private ElementResizeContext[] _resizeContexts = [];
        private IReadOnlyDictionary<Element, SlippableMedia.ResizeConstraints>? _resizeMediaConstraints;
        private TrimDragContext _trimDrag;
        private Point _lastPosition;
        private bool _lastAlt;
        private DragSession? _drag;

        public void OnLeftCtrlPressed(KeyEventArgs e)
        {
            if (AssociatedObject is { } view && !_pressed)
            {
                view.Cursor = null;
                _resizeType = AlignmentX.Center;
                e.Handled = true;
            }
        }

        protected override void OnAttached()
        {
            base.OnAttached();
            if (AssociatedObject == null) return;

            AssociatedObject.AddHandler(PointerMovedEvent, OnPointerMoved);
            AssociatedObject.border.AddHandler(PointerPressedEvent, OnBorderPointerPressed);
            AssociatedObject.border.AddHandler(PointerReleasedEvent, OnBorderPointerReleased);
            AssociatedObject.border.AddHandler(PointerMovedEvent, OnBorderPointerMoved);
            AssociatedObject.border.AddHandler(PointerCaptureLostEvent, OnBorderPointerCaptureLost);
        }

        protected override void OnDetaching()
        {
            base.OnDetaching();
            _drag?.Confirm();
            if (AssociatedObject != null)
            {
                AssociatedObject.RemoveHandler(PointerMovedEvent, OnPointerMoved);
                AssociatedObject.border.RemoveHandler(PointerPressedEvent, OnBorderPointerPressed);
                AssociatedObject.border.RemoveHandler(PointerReleasedEvent, OnBorderPointerReleased);
                AssociatedObject.border.RemoveHandler(PointerMovedEvent, OnBorderPointerMoved);
                AssociatedObject.border.RemoveHandler(PointerCaptureLostEvent, OnBorderPointerCaptureLost);
            }
        }

        // A drag in progress confirms through its DragSession; a press that never moved has nothing to keep.
        private void OnBorderPointerCaptureLost(object? sender, PointerCaptureLostEventArgs e)
        {
            if (_pressed && _drag is null)
                CancelResize();
        }

        // Escape and Undo restore both ordinary resizing and Roll/Slide previews.
        private void CancelResize()
        {
            AssociatedObject?.ClearDragFeedback();
            _drag = null;
            _pressed = false;
            TrimDragContext ctx = _trimDrag;
            _trimDrag = default;
            ElementResizeContext[] resizeContexts = _resizeContexts;
            _resizeContexts = [];
            _resizeMediaConstraints = null;
            if (ctx.Kind is not TrimDragKind.None)
            {
                RestoreTrimDragVisuals(ctx);
                EndTrimMediaPreviews(ctx, committed: false, scale: 0);
            }
            else
            {
                ForceRestoreVisualToModel(resizeContexts.Select(context => context.ViewModel));
                foreach (ElementResizeContext resizeCtx in resizeContexts)
                {
                    resizeCtx.ViewModel.EndMediaPreview(committed: false);
                }
            }
        }

        private void OnPointerMoved(object? sender, PointerEventArgs e)
        {
            if (AssociatedObject is not { ViewModel: { } viewModel } view) return;

            Point point = e.GetPosition(view);
            float scale = viewModel.Timeline.Options.Value.Scale;
            MediaTime pointerFrame = point.X.PixelToTime(scale);

            if (view._timeline is null || !_pressed) return;

            _drag ??= DragSession.Begin(
                viewModel.Timeline.EditorContext, view.border, CommandNames.MoveElement, ConfirmResize, CancelResize);
            if (_drag is null)
            {
                // Another gesture holds history.
                CancelResize();
                return;
            }

            bool alt = e.KeyModifiers.HasFlag(KeyModifiers.Alt);
            _lastPosition = point;
            _lastAlt = alt;
            Rational rate = viewModel.Scene.GetFrameRate();

            if (_trimDrag.Kind is not TrimDragKind.None)
            {
                PreviewTrimDrag(view, pointerFrame, scale, alt, rate, e);
                e.Handled = true;
                return;
            }

            SnapResult snap = view.SnapTime(pointerFrame, scale, alt);
            pointerFrame = snap.Time;
            point = point.WithX(pointerFrame.TimeToPixel(scale));
            double minWidth = SceneTimeRangeService.GetFrameDuration(viewModel.Scene).TimeToPixel(scale);

            if (view.Cursor != Cursors.Arrow && view.Cursor is { })
            {
                bool leftEdge = _resizeType == AlignmentX.Left;
                bool ripple = viewModel.Timeline.IsRippleEnabled.Value;
                foreach (ElementResizeContext ctx in _resizeContexts)
                {
                    ctx.ViewModel.BeginMediaPreview();
                    if (_resizeType == AlignmentX.Right)
                    {
                        PreviewRightEdge(ctx, point.X, scale, minWidth, ripple);
                    }
                    else if (leftEdge && pointerFrame >= MediaTime.Zero)
                    {
                        PreviewLeftEdge(ctx, point.X, scale, minWidth, ripple);
                    }
                }
                AlignSharedResizeEdges(scale);
                PreviewResizeMedia(_resizeContexts, ripple, leftEdge, scale, rate);

                double edge = viewModel.BorderMargin.Value.Left
                    + (_resizeType == AlignmentX.Right ? viewModel.Width.Value : 0);
                bool reachedSnap = snap.DidSnap && Math.Abs(edge - point.X) < 0.01;
                view.UpdateSnapFeedback(reachedSnap ? snap.Time : null, scale, e.Timestamp);
                ShowResizeReadout(view, viewModel, ripple, leftEdge, scale, rate, e);

                e.Handled = true;
            }
        }

        private void ShowResizeReadout(ElementView view, ElementViewModel viewModel, bool ripple, bool leftEdge,
            float scale, Rational rate, PointerEventArgs e)
        {
            if (_resizeContexts.Length == 0
                || viewModel.Timeline.EditorContext.GetService<IElementResizeService>() is not ElementResizeService resize)
                return;

            Element anchor = _resizeContexts.Any(ctx => ctx.ViewModel == viewModel)
                ? viewModel.Model
                : _resizeContexts[0].ViewModel.Model;
            ElementResizeRequest[] requests = GetResizeRequests(_resizeContexts, ripple, leftEdge, scale, rate, addHeaders: false);
            TimeRange result = resize.PreviewResize(viewModel.Scene, requests, ripple, anchor, _resizeMediaConstraints).Range;
            MediaTime previousEdge = leftEdge ? anchor.Start.Value : anchor.Range.End;
            MediaTime resultingEdge = leftEdge ? result.Start : result.End;
            string details = string.Format(leftEdge ? Strings.TimelineDrag_StartLength : Strings.TimelineDrag_EndLength,
                view.FormatDragTime(resultingEdge), view.FormatDragTime(result.Duration));
            view.ShowDragReadout(e, resultingEdge - previousEdge, details);
        }

        private static void PreviewResizeMedia(ElementResizeContext[] contexts, bool ripple, bool leftEdge, float scale, Rational rate)
        {
            MediaTime? sharedEdge = contexts.Length > 1 ? GetSharedResizeEdge(contexts, leftEdge, scale, rate) : null;
            foreach (ElementResizeContext ctx in contexts)
            {
                if (!ctx.ResampleRange) continue;

                TimeRange range = contexts.Length == 1
                    ? ctx.ViewModel.GetResizeRange(ripple, leftEdge, scale, rate)
                    : GetGroupResizeRange(ctx, leftEdge, scale, rate, sharedEdge);
                ctx.ViewModel.UpdateMediaPreview(0, new ElementViewModel.MediaPreviewMapping(MediaTime.Zero,
                    range.Start - ctx.RecordedStartTime, range.Duration - (ctx.RecordedEndTime - ctx.RecordedStartTime)));
            }
        }

        // Mirror the release commit exactly: snap both endpoints with the same
        // function, round to the frame rate, clamp to the bounds captured at drag
        // start. Only the pointer's final, reachable target produces alignment feedback.
        private void PreviewTrimDrag(ElementView view, MediaTime pointerFrame, float scale, bool alt, Rational rate, PointerEventArgs e)
        {
            SnapResult snap = view.SnapTime(pointerFrame, scale, alt);
            MediaTime requestedDelta = view.GetSnappedDragDelta(_trimDrag.InitialPointerX, snap.Time, scale, alt, rate);
            MediaTime previewDelta = _trimDrag.ClampDelta(requestedDelta);
            ApplyTrimDragPreview(previewDelta, scale);
            view.UpdateSnapFeedback(snap.DidSnap && previewDelta == requestedDelta ? snap.Time : null, scale, e.Timestamp);

            Element anchor = view.ViewModel.Model;
            string details;
            if (_trimDrag.Kind == TrimDragKind.Roll)
            {
                ElementTrimPair pair = _trimDrag.RollPairs.First(pair => pair.Front == anchor || pair.Back == anchor);
                details = string.Format(Strings.TimelineDrag_RollLengths,
                    view.FormatDragTime(pair.Front.Length.Value + previewDelta),
                    view.FormatDragTime(pair.Back.Length.Value - previewDelta));
            }
            else
            {
                details = string.Format(Strings.TimelineDrag_StartEnd,
                    view.FormatDragTime(anchor.Start.Value + previewDelta),
                    view.FormatDragTime(anchor.Range.End + previewDelta));
            }
            view.ShowDragReadout(e, previewDelta, details);
        }

        private static void PreviewRightEdge(ElementResizeContext ctx, double pointerX, float scale, double minWidth, bool ripple)
        {
            double left = ctx.ViewModel.BorderMargin.Value.Left;
            double x = CalculateRightResizeX(
                pointerX,
                ctx.After?.Start.Value.TimeToPixel(scale),
                left,
                ctx.OriginalDuration?.TimeToPixel(scale),
                ripple);

            double width = Math.Max(x - left, minWidth);
            if (ctx.MediaConstraints is { } constraints)
                width = Math.Max(constraints.ClampLength(width.PixelToTime(scale)).TimeToPixel(scale), minWidth);
            ctx.ViewModel.Width.Value = width;
        }

        private static void PreviewLeftEdge(ElementResizeContext ctx, double pointerX, float scale, double minWidth, bool ripple)
        {
            double? rippleFloorX = ctx.LeftmostUpstreamStart is { } upstreamStart
                ? (ctx.RecordedStartTime - upstreamStart).TimeToPixel(scale)
                : null;
            double x = CalculateLeftResizeX(
                pointerX,
                ctx.Before?.Range.End.TimeToPixel(scale),
                rippleFloorX,
                ripple);
            if (ctx.MediaConstraints is { } constraints)
            {
                x = constraints.ClampStart(x.PixelToTime(scale)).TimeToPixel(scale);
            }

            double endPos = ctx.RecordedEndTime.TimeToPixel(scale);

            double newWidth = endPos - x;
            if (minWidth < newWidth)
            {
                ctx.ViewModel.Width.Value = newWidth;
                ctx.ViewModel.BorderMargin.Value = new Thickness(x, 0, 0, 0);
            }
            else
            {
                ctx.ViewModel.Width.Value = minWidth;
                ctx.ViewModel.BorderMargin.Value = new Thickness(endPos - minWidth, 0, 0, 0);
            }
        }

        private void ApplyTrimDragPreview(MediaTime delta, float scale)
        {
            TrimDragContext ctx = _trimDrag;
            double deltaPixels = delta.TimeToPixel(scale);

            foreach (TrimSegment front in ctx.Fronts)
            {
                ElementViewModel.MediaPreviewMapping? mapping = front.ResampleRange
                    ? new(MediaTime.Zero, DurationDelta: delta)
                    : null;
                front.ViewModel.UpdateMediaPreview(0, mapping);
                front.ViewModel.Width.Value = front.InitialWidth + deltaPixels;
            }

            foreach (TrimSegment middle in ctx.Middles)
            {
                if (middle.ResampleRange)
                    middle.ViewModel.UpdateMediaPreview(0, new ElementViewModel.MediaPreviewMapping(MediaTime.Zero, delta));
                middle.ViewModel.BorderMargin.Value = new Thickness(middle.InitialLeft + deltaPixels, 0, 0, 0);
            }

            foreach (TrimSegment back in ctx.Backs)
            {
                ElementViewModel.MediaPreviewMapping? mapping = back.ResampleTarget is { } target
                    ? new(target.SourceDelta(delta, trim: true), delta, -delta)
                    : null;
                back.ViewModel.UpdateMediaPreview(-deltaPixels, mapping);
                back.ViewModel.BorderMargin.Value = new Thickness(back.InitialLeft + deltaPixels, 0, 0, 0);
                back.ViewModel.Width.Value = back.InitialWidth - deltaPixels;
            }
        }

        private void OnBorderPointerPressed(object? sender, PointerPressedEventArgs e)
        {
            if (TimelineHelper.IsTouchOrPen(e))
            {
                return;
            }

            if (AssociatedObject is not { _timeline: not null, ViewModel: { } viewModel } view) return;

            if (viewModel.Timeline.IsRazorMode.Value)
