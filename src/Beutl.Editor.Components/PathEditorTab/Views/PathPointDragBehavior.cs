using System.Diagnostics.CodeAnalysis;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.LogicalTree;
using Avalonia.Xaml.Interactivity;
using Beutl.Animation;
using Beutl.Api.Services;
using Beutl.Composition;
using Beutl.Controls;
using Beutl.Editor.Components.Helpers;
using Beutl.Editor.Components.PathEditorTab.Services;
using Beutl.Editor.Services;
using Beutl.Engine;
using Beutl.Media;
using Beutl.ProjectSystem;
using Microsoft.Extensions.DependencyInjection;
using BtlPoint = Beutl.Graphics.Point;
using BtlVector = Beutl.Graphics.Vector;

namespace Beutl.Editor.Components.PathEditorTab.Views;

public sealed partial class PathPointDragBehavior : Behavior<Thumb>
{
    private PathPointDragState? _dragState;
    private PathPointDragState[]? _coordDragStates;
    private Point? _lastPoint;
    private Point _startThumbPosition;
    private bool _toggleOnClick;
    private bool _collapseOnClick;
    private Control? _gestureHost;
    private IPointer? _gesturePointer;

    static PathPointDragBehavior()
    {
        IsSelectedProperty.Changed.Subscribe(e =>
            (e.Sender as Thumb)?.Classes.Set("selected", e.NewValue.GetValueOrDefault()));
    }

    [GeneratedAttachedProperty]
    public static partial bool GetIsSelected(Thumb owner);

    protected override void OnAttached()
    {
        base.OnAttached();
        if (AssociatedObject is { })
        {
            AssociatedObject.AddHandler(InputElement.PointerPressedEvent, OnThumbPointerPressed,
                handledEventsToo: true);
            AssociatedObject.AddHandler(InputElement.PointerReleasedEvent, OnThumbPointerReleased,
                handledEventsToo: true);
            AssociatedObject.AddHandler(InputElement.PointerMovedEvent, OnThumbPointerMoved, handledEventsToo: true);
            AssociatedObject.AddHandler(InputElement.PointerCaptureLostEvent, OnThumbPointerCaptureLost,
                handledEventsToo: true);
        }
    }

    protected override void OnDetaching()
    {
        base.OnDetaching();
        if (AssociatedObject is { })
        {
            AssociatedObject.RemoveHandler(InputElement.PointerPressedEvent, OnThumbPointerPressed);
            AssociatedObject.RemoveHandler(InputElement.PointerReleasedEvent, OnThumbPointerReleased);
            AssociatedObject.RemoveHandler(InputElement.PointerMovedEvent, OnThumbPointerMoved);
            AssociatedObject.RemoveHandler(InputElement.PointerCaptureLostEvent, OnThumbPointerCaptureLost);
        }
    }

    private void OnReleased()
    {
        _gestureHost?.RemoveHandler(InputElement.KeyDownEvent, OnGestureKeyDown);
        _gestureHost = null;
        _gesturePointer = null;
        IPathEditorView? parent = AssociatedObject?.FindLogicalAncestorOfType<IPathEditorView>();
        if (parent is { DataContext: IPathEditorContext { Element.Value: { } element } viewModel })
        {
            parent.SkipUpdatePosition = false;
            if (_dragState != null)
                viewModel.EditorContext.GetRequiredService<HistoryManager>().Commit(CommandNames.EditPathPoint);
            parent.Refresh();
        }

        _coordDragStates = null;
        _dragState = null;
        _lastPoint = null;
    }

    private void OnThumbPointerCaptureLost(object? sender, PointerCaptureLostEventArgs e)
    {
        if (_lastPoint.HasValue)
        {
            e.Handled = true;

            OnReleased();
        }

        _coordDragStates = null;
        _dragState = null;
        _lastPoint = null;
    }

    private void OnThumbPointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (AssociatedObject == null) return;

        if (e.InitialPressMouseButton == MouseButton.Right
            && AssociatedObject is { ContextFlyout: { } flyout })
        {
            flyout.ShowAt(AssociatedObject);
        }

        if (e.InitialPressMouseButton == MouseButton.Left && _lastPoint.HasValue)
        {
            e.Handled = true;

            if (_dragState == null && !AssociatedObject.Classes.Contains("control"))
            {
                if (_toggleOnClick)
                {
                    SetIsSelected(AssociatedObject, false);
                    SynchronizeSelection();
                }
                else if (_collapseOnClick)
                {
                    var parent = AssociatedObject.FindLogicalAncestorOfType<IPathEditorView>();
                    foreach (Thumb item in parent?.GetSelectedAnchors() ?? [])
                        SetIsSelected(item, item == AssociatedObject);
                }
            }

            OnReleased();
        }

        _coordDragStates = null;
        _dragState = null;
        _lastPoint = null;
    }

    private static PathSegment? GetAnchor(IPathEditorContext viewModel, PathFigure figure, PathSegment segment,
        object? tag, IEnumerable<PathSegment>? selectedAnchors = null)
    {
        if (tag is not string name) return null;
        var property = PathEditorHelper.GetControlPointProperties(segment).FirstOrDefault(p => p.Name == name);
        if (property == null) return null;
        var clock = viewModel.EditorContext.GetRequiredService<IEditorClock>();
        var composition = new CompositionContext(clock.CurrentTime.Value);
        bool Connected(PathSegment anchor) => PathPointProperties.Get(figure, anchor, composition)
            .Any(p => p.Role != PathPointPropertyRole.Position && ReferenceEquals(p.Property, property));
        if (viewModel.SelectedOperation.Value is { } active && Connected(active)) return active;
        return (selectedAnchors ?? figure.Segments).FirstOrDefault(Connected);
    }

    private void OnThumbPointerMoved(object? sender, PointerEventArgs e)
    {
        IPathEditorView? parent = AssociatedObject?.FindLogicalAncestorOfType<IPathEditorView>();
        if (AssociatedObject is not { DataContext: PathSegment segment }
            || parent is not
            {
                DataContext: IPathEditorContext { PathFigure.Value: { } figure, Element.Value: { } element } viewModel
            }
            || !_lastPoint.HasValue)
        {
            return;
        }

        // Measure from a stable coordinate system; the thumb itself moves during the gesture.
        Point total = e.GetPosition((Control)parent) - _lastPoint.Value;
        if (_dragState == null && Math.Abs(total.X) < 3 && Math.Abs(total.Y) < 3) return;
        if ((_dragState == null || _coordDragStates == null)
            && !CreateDragState(parent, viewModel, AssociatedObject, figure, segment)) return;

        if (e.KeyModifiers.HasFlag(KeyModifiers.Shift) && !AssociatedObject.Classes.Contains("control"))
            total = Math.Abs(total.X) >= Math.Abs(total.Y) ? new Point(total.X, 0) : new Point(0, total.Y);

        var linear = new Matrix(parent.Matrix.M11, parent.Matrix.M12,
            parent.Matrix.M21, parent.Matrix.M22, 0, 0);
        if (parent.Scale <= 0 || !linear.TryInvert(out Matrix inverse)) return;
        Point local = inverse.Transform(total / parent.Scale);
        var delta = new BtlVector((float)local.X, (float)local.Y);
        if (e.KeyModifiers.HasFlag(KeyModifiers.Shift) && AssociatedObject.Classes.Contains("control")
            && GetAnchor(viewModel, figure, segment, AssociatedObject.Tag) is { } snapAnchor)
        {
            var clock = viewModel.EditorContext.GetRequiredService<IEditorClock>();
            BtlPoint origin = snapAnchor.GetEndPoint().Evaluate(new CompositionContext(clock.CurrentTime.Value));
            Point initial = parent.Matrix.Invert().Transform(_startThumbPosition / parent.Scale);
            BtlPoint desired = new((float)initial.X + delta.X, (float)initial.Y + delta.Y);
            BtlPoint snapped = PathEditingOperations.SnapAngle(origin, desired);
            delta = new BtlVector(snapped.X - (float)initial.X, snapped.Y - (float)initial.Y);
        }
        _dragState.MoveFromStart(delta);
        UpdatePosition(_dragState);

        void UpdatePosition(PathPointDragState state)
        {
            if (state.Thumb is not { } thumb) return;
            var clock = viewModel.EditorContext.GetRequiredService<IEditorClock>();
            Point point = state.GetInterpolatedValue(clock.CurrentTime.Value).ToAvaPoint();
            PathEditorHelper.SetCanvasPosition(thumb, parent.Matrix.Transform(point) * parent.Scale);
        }

        if (_coordDragStates != null)
        {
            if (AssociatedObject.Classes.Contains("control"))
            {
                if (!e.KeyModifiers.HasFlag(KeyModifiers.Alt)
                    && (viewModel.Symmetry.Value || viewModel.Asymmetry.Value))
                {
                    MirrorOppositeHandles(parent, viewModel, figure, segment, element);
                }
            }
            else
            {
                foreach (PathPointDragState item in _coordDragStates)
                {
                    item.MoveFromStart(delta);
                    UpdatePosition(item);
                }
            }

            viewModel.FigureContext.Value?.InvalidateFrameCache();
        }
    }

    private void MirrorOppositeHandles(
        IPathEditorView parent,
        IPathEditorContext viewModel,
        PathFigure figure,
        PathSegment segment,
        ProjectSystem.Element element)
    {
        PathSegment? anchor = GetAnchor(viewModel, figure, segment, AssociatedObject!.Tag);
        if (anchor != null)
        {
            Debug.Assert(_coordDragStates!.Length == 1 || _coordDragStates.Length == 0);

            foreach (PathPointDragState c in _coordDragStates)
            {
                void UpdateThumbPosition(Thumb? thumb, BtlPoint point)
                {
                    if (thumb == null) return;

                    Point p = parent.Matrix.Transform(point.ToAvaPoint());
                    p *= parent.Scale;
