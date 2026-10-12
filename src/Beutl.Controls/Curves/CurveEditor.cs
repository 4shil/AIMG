using System.Collections.Specialized;

using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;

using Beutl.Graphics;

using AvaPoint = Avalonia.Point;
using AvaRect = Avalonia.Rect;
using BtlPoint = Beutl.Graphics.Point;

namespace Beutl.Controls.Curves;

public partial class CurveEditor : Control
{
    private static readonly IPen s_curvePen = new Pen(new SolidColorBrush(Color.FromArgb(200, 0, 122, 204)), 2).ToImmutable();
    private static readonly IPen s_axisPen = new Pen(new SolidColorBrush(Color.FromArgb(120, 255, 255, 255)), 1).ToImmutable();
    private static readonly IPen s_handleLinePen = new Pen(new SolidColorBrush(Color.FromArgb(150, 255, 200, 100)), 1).ToImmutable();
    private static readonly IBrush s_handleBrush = new SolidColorBrush(Color.FromArgb(200, 255, 200, 100)).ToImmutable();
    private static readonly IBrush s_markerRangeBrush = new SolidColorBrush(Color.FromArgb(36, 255, 255, 255)).ToImmutable();
    private static readonly IPen s_markerRangeEdgePen =
        new Pen(new SolidColorBrush(Color.FromArgb(120, 255, 255, 255)), 1, new DashStyle([3, 3], 0)).ToImmutable();
    private static readonly IPen s_markerShadowPen = new Pen(new SolidColorBrush(Color.FromArgb(110, 0, 0, 0)), 3).ToImmutable();
    private static readonly IPen s_markerPen = new Pen(new SolidColorBrush(Color.FromArgb(235, 255, 255, 255)), 1.5).ToImmutable();
    private static readonly IPen s_hoverPen =
        new Pen(new SolidColorBrush(Color.FromArgb(180, 255, 255, 255)), 1, new DashStyle([2, 2], 0)).ToImmutable();

    private int _draggingIndex = -1;
    private DragTarget _dragTarget = DragTarget.None;
    private int _selectedIndex = -1;

    private enum DragTarget
    {
        None,
        Point,
        LeftHandle,
        RightHandle
    }

    public event EventHandler? DragStarted;

    public event EventHandler? DragCompleted;

    static CurveEditor()
    {
        AffectsRender<CurveEditor>(
            PointsProperty, VisualizationProperty, MarkerPositionProperty, MarkerRangeProperty, HoverPositionProperty);
    }

    [GeneratedStyledProperty]
    public partial IList<CurveControlPoint>? Points { get; set; }

    [GeneratedStyledProperty]
    public partial bool IsReadOnly { get; set; }

    [GeneratedStyledProperty(DefaultValue = CurveVisualization.None)]
    public partial CurveVisualization Visualization { get; set; }

    [GeneratedStyledProperty]
    public partial CurveVisualizationRenderer? VisualizationRenderer { get; set; }

    // Where a picked color stands on the curve, from 0 to 1, drawn as a line; null draws none.
    [GeneratedStyledProperty]
    public partial double? MarkerPosition { get; set; }

    // The width of the band around the marker that the color's range covers, from 0 to 1. The band goes on at the
    // other edge where it passes one, as hue does.
    [GeneratedStyledProperty]
    public partial double MarkerRange { get; set; }

    // Where the color under an eyedropper stands, drawn as a dashed line; null draws none.
    [GeneratedStyledProperty]
    public partial double? HoverPosition { get; set; }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);

        if (change.Property == PointsProperty)
        {
            // A drag and a selection belong to the list they were made on.
            if (_draggingIndex >= 0)
                EndDrag();
            _selectedIndex = -1;

            if (VisualRoot is not null)
            {
                if (change.OldValue is INotifyCollectionChanged oldPoints)
                    oldPoints.CollectionChanged -= OnPointsCollectionChanged;

                if (change.NewValue is INotifyCollectionChanged newPoints)
                    newPoints.CollectionChanged += OnPointsCollectionChanged;
            }
        }
        else if (change.Property == VisualizationRendererProperty)
        {
            if (change.OldValue is CurveVisualizationRenderer oldRenderer)
                oldRenderer.Updated -= OnRendererUpdated;

            if (change.NewValue is CurveVisualizationRenderer newRenderer)
                newRenderer.Updated += OnRendererUpdated;

            InvalidateVisual();
        }
    }

    private void OnRendererUpdated(object? sender, EventArgs e)
    {
        InvalidateVisual();
    }

    // The points change from outside as well, as an undo or the color range in the curves tab changes the curve, so the
    // editor follows the list while it is shown.
    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        if (Points is INotifyCollectionChanged points)
            points.CollectionChanged += OnPointsCollectionChanged;
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        if (Points is INotifyCollectionChanged points)
            points.CollectionChanged -= OnPointsCollectionChanged;
    }

    private void OnPointsCollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        InvalidateVisual();
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        if (Points is null || IsReadOnly) return;

        var pos = e.GetPosition(this);
        var norm = Normalize(pos);
        var pointerPoint = e.GetCurrentPoint(this);

        var (index, target) = HitTest(pos);

        if (index >= 0)
        {
            if (pointerPoint.Properties.IsRightButtonPressed)
            {
                if (target == DragTarget.LeftHandle || target == DragTarget.RightHandle)
                {
                    var point = Points[index];
                    bool isHandleDefault = target == DragTarget.LeftHandle
                        ? point.LeftHandle == default
                        : point.RightHandle == default;

                    if (!isHandleDefault)
                    {
                        DragStarted?.Invoke(this, EventArgs.Empty);
                        Points[index] = target == DragTarget.LeftHandle
                            ? point.WithLeftHandle(default)
                            : point.WithRightHandle(default);
                        DragCompleted?.Invoke(this, EventArgs.Empty);
                        InvalidateVisual();
                        return;
                    }

                    target = DragTarget.Point;
                }

                if (target == DragTarget.Point && index > 0 && index < Points.Count - 1)
                {
                    // 端点は削除不可
                    DragStarted?.Invoke(this, EventArgs.Empty);
                    Points.RemoveAt(index);
                    _selectedIndex = -1;
                    DragCompleted?.Invoke(this, EventArgs.Empty);
                    InvalidateVisual();
                }
            }
            else if (pointerPoint.Properties.IsLeftButtonPressed)
            {
                _draggingIndex = index;
                _dragTarget = target;
                _selectedIndex = index;
                e.Pointer.Capture(this);
                DragStarted?.Invoke(this, EventArgs.Empty);
                InvalidateVisual();
            }
        }
        else if (pointerPoint.Properties.IsLeftButtonPressed)
        {
            DragStarted?.Invoke(this, EventArgs.Empty);
            index = InsertPoint(norm);
            _selectedIndex = index;
            InvalidateVisual();

            _draggingIndex = index;
            _dragTarget = DragTarget.Point;
            e.Pointer.Capture(this);
        }
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        if (Points is null || IsReadOnly) return;

        if (_draggingIndex >= 0 && _dragTarget != DragTarget.None)
        {
            var norm = Normalize(e.GetPosition(this));
            var point = Points[_draggingIndex];

            switch (_dragTarget)
            {
                case DragTarget.Point:
                    norm = new BtlPoint(Math.Clamp(norm.X, 0, 1), Math.Clamp(norm.Y, 0, 1));
                    if (_draggingIndex == 0)
                        norm = new BtlPoint(0, norm.Y);
                    else if (_draggingIndex == Points.Count - 1)
                        norm = new BtlPoint(1, norm.Y);

                    Points[_draggingIndex] = point.WithPoint(norm);
                    SortPoints();
                    break;

                case DragTarget.LeftHandle:
                    var leftOffsetX = Math.Min(0, norm.X - point.Point.X); // 左側のみ
                    var leftOffset = new BtlPoint(leftOffsetX, norm.Y - point.Point.Y);
                    Points[_draggingIndex] = point.WithLeftHandle(leftOffset);
                    break;

                case DragTarget.RightHandle:
                    var rightOffsetX = Math.Max(0, norm.X - point.Point.X); // 右側のみ
                    var rightOffset = new BtlPoint(rightOffsetX, norm.Y - point.Point.Y);
                    Points[_draggingIndex] = point.WithRightHandle(rightOffset);
                    break;
            }

            InvalidateVisual();
        }
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        base.OnPointerReleased(e);
        if (_draggingIndex >= 0)
        {
            EndDrag();
            e.Pointer.Capture(null);
        }
    }

    // Capture loss keeps the curve where the drag reached, as release does.
    protected override void OnPointerCaptureLost(PointerCaptureLostEventArgs e)
    {
        base.OnPointerCaptureLost(e);
        if (_draggingIndex >= 0)
            EndDrag();
    }

    // Ends the drag in progress without DragCompleted, for a host that ended the gesture itself.
    public void StopDrag()
    {
        _draggingIndex = -1;
        _dragTarget = DragTarget.None;
        // For a host that reverts the points next: a list without change notifications would keep the old drawing.
        InvalidateVisual();
    }

