using System.Globalization;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Automation.Peers;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using Beutl.Animation.Easings;
using Beutl.Language;

namespace Beutl.Controls.PropertyEditors;

public sealed class EasingCurveEditedEventArgs(SplineEasing oldValue, SplineEasing newValue) : EventArgs
{
    public SplineEasing OldValue { get; } = oldValue;

    public SplineEasing NewValue { get; } = newValue;
}

// Plots an easing over progress [0, 1] and lets the control points of a spline be dragged.
// A drag never mutates the displayed spline: each step reports a new instance, so the owner
// can write it through the property and record the whole drag as one history entry.
public sealed partial class EasingCurveEditor : Control
{
    // Keeps handles placed on the plot corners and their focus ring fully inside the bounds, clear of the focus border.
    private const double Inset = 12;
    private const double HandleRadius = 4;
    private const double ActiveHandleRadius = 5.5;
    private const double HitRadius = 8;
    private const int SampleCount = 128;
    private const float KeyStep = 0.01f;
    private const float LargeKeyStep = 0.1f;

    private ControlPoint _hovered;
    private ControlPoint _dragging;
    private ControlPoint _selected;
    private SplineEasing? _dragStart;
    private Point _pressPosition;
    private IPointer? _capturedPointer;
    // The vertical range follows the curve, so it is held still while a handle is dragged
    // or the plot would rescale under the pointer.
    private ValueRange? _frozenRange;
    private Easing? _observedEasing;
    private bool _isAttached;
    private Cursor? _handCursor;

    public static readonly StyledProperty<IBrush?> GridBrushProperty =
        AvaloniaProperty.Register<EasingCurveEditor, IBrush?>(nameof(GridBrush), Brushes.Gray);

    public static readonly StyledProperty<IBrush?> CurveBrushProperty =
        AvaloniaProperty.Register<EasingCurveEditor, IBrush?>(nameof(CurveBrush), Brushes.White);

    public static readonly StyledProperty<IBrush?> HandleBrushProperty =
        AvaloniaProperty.Register<EasingCurveEditor, IBrush?>(nameof(HandleBrush), Brushes.DodgerBlue);

    static EasingCurveEditor()
    {
        AffectsRender<EasingCurveEditor>(
            EasingProperty, IsReadOnlyProperty, BackgroundProperty, GridBrushProperty, CurveBrushProperty, HandleBrushProperty);
    }

    public EasingCurveEditor()
    {
        ClipToBounds = true;
    }

    public event EventHandler<EasingCurveEditedEventArgs>? Editing;

    public event EventHandler<EasingCurveEditedEventArgs>? Edited;

    private enum ControlPoint
    {
        None,
        First,
        Second
    }

    private readonly record struct ValueRange(double Minimum, double Maximum);

    [GeneratedStyledProperty]
    public partial Easing? Easing { get; set; }

    [GeneratedStyledProperty]
    public partial bool IsReadOnly { get; set; }

    [GeneratedStyledProperty]
    public partial IBrush? Background { get; set; }

    public IBrush? GridBrush
    {
        get => GetValue(GridBrushProperty);
        set => SetValue(GridBrushProperty, value);
    }

    public IBrush? CurveBrush
    {
        get => GetValue(CurveBrushProperty);
        set => SetValue(CurveBrushProperty, value);
    }

    public IBrush? HandleBrush
    {
        get => GetValue(HandleBrushProperty);
        set => SetValue(HandleBrushProperty, value);
    }

    public bool IsDragging => _dragging != ControlPoint.None;

    protected override AutomationPeer OnCreateAutomationPeer() => new CurveAutomationPeer(this);

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == EasingProperty || change.Property == IsReadOnlyProperty)
        {
            // Only a curve with handles to move is worth stopping at.
            Focusable = GetEditableSpline() != null;
        }

        if (change.Property == EasingProperty)
        {
            if (_isAttached)
            {
                ObserveEasing(change.GetNewValue<Easing?>());
            }

            if (IsDragging && change.GetNewValue<Easing?>() is not SplineEasing)
            {
                CancelDrag();
            }

            AnnounceToAutomation();
        }
        else if (change.Property == IsReadOnlyProperty && change.GetNewValue<bool>())
        {
            // The steps so far were already written, so they are confirmed rather than left uncommitted.
            CompleteDrag();
            UpdateHover(ControlPoint.None);
        }
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        _isAttached = true;
        ObserveEasing(Easing);
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        _isAttached = false;
        ObserveEasing(null);
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        double width = double.IsFinite(availableSize.Width) ? availableSize.Width : 160;
        double height = Math.Clamp(width * 0.6, 80, 140);
        if (double.IsFinite(availableSize.Height))
        {
            height = Math.Min(height, availableSize.Height);
        }

        return new Size(Math.Min(width, 160), height);
    }

    public override void Render(DrawingContext context)
    {
        base.Render(context);
        var bounds = new Rect(Bounds.Size);
        if (Background is { } background)
        {
            context.FillRectangle(background, bounds);
        }

        Easing? easing = Easing;
        ValueRange range = GetRange(easing);
        DrawGrid(context, range);

        if (easing is null) return;

        DrawCurve(context, easing, range);
        // Handles invite a drag; a curve that cannot be dragged only shows its shape.
        if (GetEditableSpline() is { } spline)
        {
            DrawHandles(context, spline, range);
        }
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        if (IsDragging || GetEditableSpline() is not { } spline) return;
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;

        ValueRange range = GetRange(spline);
        ControlPoint hit = HitTest(e.GetPosition(this), spline, range);
        if (hit == ControlPoint.None) return;

        _dragging = hit;
        _selected = hit;
        AnnounceToAutomation();
        _dragStart = spline;
        _pressPosition = e.GetPosition(this);
        _frozenRange = range;
        e.Pointer.Capture(this);
        _capturedPointer = e.Pointer;
        e.Handled = true;
        InvalidateVisual();
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        if (!IsDragging)
        {
            UpdateHover(GetEditableSpline() is { } hoverSpline
                ? HitTest(e.GetPosition(this), hoverSpline, GetRange(hoverSpline))
                : ControlPoint.None);
            return;
        }

        // Only the pointer that began the drag moves the handle; another touch must not.
        if (e.Pointer != _capturedPointer) return;
        if (Easing is not SplineEasing current || _dragStart is not { } start || _frozenRange is not { } range) return;

        // The handle follows the pointer's offset from the press, so grabbing it off-centre does not
        // make it jump, and returning to the press position restores the exact starting values.
        (double x, double y) = FromScreen(e.GetPosition(this), range);
        (double pressX, double pressY) = FromScreen(_pressPosition, range);
        (float startX, float startY) = GetPoint(start, _dragging);
        // KeySpline rejects X outside [0, 1]; Y may overshoot to describe anticipation and overshoot.
        float newX = (float)Math.Clamp(startX + (x - pressX), 0, 1);
        float newY = (float)(startY + (y - pressY));
        if (!float.IsFinite(newY)) return;

        SplineEasing next = WithPoint(current, _dragging, newX, newY);
        e.Handled = true;
        Editing?.Invoke(this, new EasingCurveEditedEventArgs(current, next));
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        base.OnPointerReleased(e);
        if (!IsDragging || e.Pointer != _capturedPointer) return;

        CompleteDrag();
        e.Handled = true;
    }

    protected override void OnPointerCaptureLost(PointerCaptureLostEventArgs e)
    {
        base.OnPointerCaptureLost(e);
        // A second touch is implicitly captured too; losing that capture must not end this drag.
        if (e.Pointer != _capturedPointer) return;

        CompleteDrag();
    }

    protected override void OnPointerExited(PointerEventArgs e)
    {
        base.OnPointerExited(e);
        if (!IsDragging)
        {
            UpdateHover(ControlPoint.None);
        }
    }

    protected override void OnGotFocus(FocusChangedEventArgs e)
    {
        base.OnGotFocus(e);
        // Going backwards through the controls arrives at the last handle, as it would at the last item of a list.
        if (_selected == ControlPoint.None || e.NavigationMethod == NavigationMethod.Tab)
        {
            bool backwards = e.NavigationMethod == NavigationMethod.Tab && e.KeyModifiers.HasFlag(KeyModifiers.Shift);
            _selected = FirstMovable(backwards ? ControlPoint.Second : ControlPoint.First);
        }

        AnnounceToAutomation();
        InvalidateVisual();
    }

    protected override void OnLostFocus(FocusChangedEventArgs e)
    {
        base.OnLostFocus(e);
        InvalidateVisual();
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (IsDragging || GetEditableSpline() is not { } spline) return;

        bool large = e.KeyModifiers.HasFlag(KeyModifiers.Shift);
        switch (e.Key)
        {
            case Key.Tab:
                // Tab reaches the other handle before it leaves the control.
                ControlPoint target = large ? ControlPoint.First : ControlPoint.Second;
                if (_selected != target && IsMovable(spline, target))
                {
                    _selected = target;
                    e.Handled = true;
                    AnnounceToAutomation();
                    InvalidateVisual();
                }

                break;
            case Key.Left:
                e.Handled = MoveSelected(spline, large ? -LargeKeyStep : -KeyStep, 0);
                break;
            case Key.Right:
                e.Handled = MoveSelected(spline, large ? LargeKeyStep : KeyStep, 0);
                break;
            case Key.Up:
                e.Handled = MoveSelected(spline, 0, large ? LargeKeyStep : KeyStep);
                break;
            case Key.Down:
                e.Handled = MoveSelected(spline, 0, large ? -LargeKeyStep : -KeyStep);
                break;
        }
    }

    // One key press is one edit, the way one drag is.
    private bool MoveSelected(SplineEasing spline, float deltaX, float deltaY)
    {
