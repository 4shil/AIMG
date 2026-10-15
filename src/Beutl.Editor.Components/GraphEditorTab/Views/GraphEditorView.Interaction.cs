using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Beutl.Animation;
using Beutl.Animation.Easings;
using Beutl.Editor.Components.GraphEditorTab.ViewModels;
using Beutl.Editor.Components.Helpers;
using Beutl.Editor.Components.Services;
using Beutl.Editor.Services;
using Beutl.Language;
using FluentAvalonia.UI.Controls;
using Reactive.Bindings.Extensions;

namespace Beutl.Editor.Components.GraphEditorTab.Views;

public partial class GraphEditorView
{
    private IPointer? _interactionPointer;
    private Point? _marqueeStart;
    private Point? _seekClickStart;
    private IKeyFrame[] _marqueeSelection = [];
    private bool _editStarted;
    private bool _finishingInteraction;
    private Rect? _selectionBounds;
    private Point? _transformAnchor;

    private void AttachGraphInteractions(GraphEditorViewModel model)
    {
        // External retiming can leave both selection membership and vertical range unchanged.
        EventHandler animationEdited = (_, _) => UpdateSelectionAdorner();
        model.Animation.Edited += animationEdited;
        Disposable.Create(() => model.Animation.Edited -= animationEdited).DisposeWith(_disposables);
        model.Options.Select(options => options.Scale).DistinctUntilChanged()
            .Subscribe(_ => UpdateSelectionAdorner()).DisposeWith(_disposables);
        model.Margin.Subscribe(_ => UpdateSelectionAdorner()).DisposeWith(_disposables);
        model.IsSpeedGraph.Subscribe(speed => GraphTypePicker.SelectedIndex = speed ? 1 : 0).DisposeWith(_disposables);
        foreach (var channel in model.Views)
        {
            EventHandler selectionChanged = (_, _) => { _contextVersion++; _transformAnchor = null; UpdateSelectionAdorner(); };
            channel.SelectionChanged += selectionChanged;
            EventHandler rangeChanged = (_, _) => Dispatcher.UIThread.Post(() =>
            {
                if (model.AutoZoomHeight.Value && !model.IsEditing) FitGraph(false, true);
                UpdateSelectionAdorner();
            });
            channel.VerticalRangeChanged += rangeChanged;
            Disposable.Create(() => channel.VerticalRangeChanged -= rangeChanged).DisposeWith(_disposables);
            Disposable.Create(() => channel.SelectionChanged -= selectionChanged).DisposeWith(_disposables);
        }
        model.SelectedView.Subscribe(_ => { _contextVersion++; _transformAnchor = null; UpdateSelectionAdorner(); })
            .DisposeWith(_disposables);
        model.IsSpeedGraph.Skip(1).Subscribe(_ =>
        {
            model.RefreshVerticalRange();
            Dispatcher.UIThread.Post(() => { FitGraph(false, true); UpdateSelectionAdorner(); });
        }).DisposeWith(_disposables);
        model.ShowTransformBox.Subscribe(_ => UpdateSelectionAdorner()).DisposeWith(_disposables);
        model.Baseline.Subscribe(_ => UpdateSelectionAdorner()).DisposeWith(_disposables);
        model.AutoZoomHeight.Subscribe(enabled => { if (enabled) FitGraph(false, true); })
            .DisposeWith(_disposables);
    }

    internal void StartKeyFrameDrag(GraphEditorKeyFrameViewModel item, PointerPressedEventArgs e)
    {
        if (DataContext is not GraphEditorViewModel model || _interactionPointer != null) return;
        Focus();
        var channel = item.Parent;
        bool selected = item.IsSelected.Value;
        bool shift = e.KeyModifiers.HasFlag(KeyModifiers.Shift);
        if (!selected)
            channel.SetSelection(shift
                ? channel.KeyFrames.Where(x => x.IsSelected.Value).Select(x => x.Model).Append(item.Model)
                : [item.Model]);
        KeyTimeMoveState = new KeyTimeMoveState
        {
            KeyFrame = item.Model,
            Origin = e.GetPosition(grid),
            Snapshot = new GraphEditorDragSnapshot(channel),
            ToggleOnRelease = shift && selected
        };
        CaptureInteraction(e.Pointer);
        e.Handled = true;
    }

    private void CaptureInteraction(IPointer pointer)
    {
        _interactionPointer = pointer;
        pointer.Capture(graphPanel);
    }

    private void BeginGraphEdit(GraphEditorViewModel model)
    {
        if (_editStarted) return;
        model.HistoryManager.FlushPendingMutations();
        model.HistoryManager.Commit();
        model.BeginEditing();
        _editStarted = true;
    }

    private void OnPlotPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (e.Handled || DataContext is not GraphEditorViewModel { SelectedView.Value: { } channel } model
            || !e.GetCurrentPoint(graphPanel).Properties.IsLeftButtonPressed || _interactionPointer != null) return;
        Focus();
        Point position = e.GetPosition(graphPanel);
        if (model.ShowTransformBox.Value && _selectionBounds is { } bounds)
        {
            int handle = SelectionAdorner.HitHandle(position);
            if (handle >= 0)
            {
                var first = channel.KeyFrames.First(x => x.IsSelected.Value);
                KeyTimeMoveState = new KeyTimeMoveState
                {
                    KeyFrame = first.Model,
                    Origin = e.GetPosition(grid),
                    Snapshot = new GraphEditorDragSnapshot(channel),
                    TransformHandle = handle,
                    TransformBounds = bounds,
                    TransformAnchor = _transformAnchor ?? bounds.Center
                };
                CaptureInteraction(e.Pointer);
                e.Handled = true;
                return;
            }
        }
        if (!e.KeyModifiers.HasFlag(KeyGestureHelper.GetCommandModifier()))
        {
            _mouseFlag = TimelineHelper.MouseFlags.SeekBarPressed;
            _seekClickStart = e.KeyModifiers.HasFlag(KeyModifiers.Shift) ? null : e.GetPosition(grid);
            CaptureInteraction(e.Pointer);
            OnContentPointerMoved(graphPanel, e);
            return;
        }

        _marqueeStart = position;
        _marqueeSelection = e.KeyModifiers.HasFlag(KeyModifiers.Shift)
            ? channel.KeyFrames.Where(x => x.IsSelected.Value).Select(x => x.Model).ToArray() : [];
        channel.SetSelection(_marqueeSelection);
        CaptureInteraction(e.Pointer);
        e.Handled = true;
    }

    private void OnGraphPanelPointerMoved(object? sender, PointerEventArgs e)
    {
        if (DataContext is not GraphEditorViewModel { SelectedView.Value: { } channel } model) return;
        if (_panStart != null) { MovePan(e); return; }
        if (_speedHandle != null) { MoveSpeedHandle(e); return; }
        if (_marqueeStart is { } start)
        {
            var rectangle = new Rect(start, e.GetPosition(graphPanel)).Normalize();
            SelectionAdorner.Marquee = rectangle;
            channel.SetSelection(channel.KeyFrames.Where(x => rectangle.Contains(GetKeyPoint(x)))
                .Select(x => x.Model).Concat(_marqueeSelection));
            SelectionAdorner.InvalidateVisual();
            e.Handled = true;
            return;
        }
        if (KeyTimeMoveState is not { Snapshot: { } snapshot } state) return;
        Point delta = e.GetPosition(grid) - state.Origin + state.ScrollDelta;
        if (!state.HasMoved && Math.Abs(delta.X) + Math.Abs(delta.Y) < 3) return;
        state.HasMoved = true;
        state.ToggleOnRelease = false;
        if (state.TransformHandle == 8)
        {
            _transformAnchor = state.TransformAnchor + delta;
            UpdateSelectionAdorner();
            e.Handled = true;
            return;
        }
        // On a read-only clip the press only selects.
        if (!model.CanEdit.Value)
        {
            e.Handled = true;
            return;
        }
        BeginGraphEdit(model);
        if (state.TransformHandle >= 0)
        {
            TransformSelection(state, delta, e.KeyModifiers);
        }
        else
        {
            DragKeyFrames(model, state, snapshot, delta, e);
        }
        AutoScrollWhileDragging(model, state, e);
        UpdateSelectionAdorner();
        e.Handled = true;
    }

    // Shift locks the drag to the axis it started along.
    private void DragKeyFrames(
        GraphEditorViewModel model, KeyTimeMoveState state, GraphEditorDragSnapshot snapshot, Point delta, PointerEventArgs e)
    {
        if (e.KeyModifiers.HasFlag(KeyModifiers.Shift))
        {
            state.HorizontalConstraint ??= Math.Abs(delta.X) >= Math.Abs(delta.Y);
            delta = state.HorizontalConstraint.Value ? delta.WithY(0) : delta.WithX(0);
        }
        else state.HorizontalConstraint = null;
        double seconds = delta.X.PixelToTime(model.Options.Value.Scale).ToSeconds();
        double value = -delta.Y / model.ScaleY.Value;
        if (model.Snap.Value && !e.KeyModifiers.HasFlag(KeyModifiers.Alt))
        {
            if (delta.X != 0) seconds = SnapTime(snapshot, seconds);
            if (delta.Y != 0 && !model.IsSpeedGraph.Value) value = SnapValue(snapshot, value);
        }
        if (model.IsSpeedGraph.Value)
        {
            snapshot.Apply(entry => (entry.Time.ToSeconds() + seconds, entry.Number));
            ApplyVelocityDelta(snapshot, value);
        }
        else snapshot.Apply(entry => (entry.Time.ToSeconds() + seconds, entry.Number + value));
    }

    // Dragging past the viewport edge scrolls the graph; the scrolled distance joins the drag.
    private void AutoScrollWhileDragging(GraphEditorViewModel model, KeyTimeMoveState state, PointerEventArgs e)
    {
        var pointer = e.GetPosition(scroll);
        double dx = pointer.X < 0 ? pointer.X : Math.Max(0, pointer.X - scroll.Viewport.Width);
        double dy = pointer.Y < 0 ? pointer.Y : Math.Max(0, pointer.Y - scroll.Viewport.Height);
        if (dx != 0 || dy != 0)
        {
            var previousOffset = scroll.Offset;
            SetScrollOffset(model, scroll.Offset + new Avalonia.Vector(Math.Clamp(dx, -24, 24),
                model.AutoZoomHeight.Value ? 0 : Math.Clamp(dy, -24, 24)));
            state.ScrollDelta += (Point)(scroll.Offset - previousOffset);
        }
    }

    private double SnapTime(GraphEditorDragSnapshot snapshot, double delta)
    {
        if (DataContext is not GraphEditorViewModel model) return delta;
        var selected = snapshot.Entries.Select(x => x.Model).ToHashSet();
        var targets = model.Animation.KeyFrames.Where(x => !selected.Contains(x)).Select(x => x.KeyTime.Value.ToSeconds())
            .Concat([(model.CurrentTime.Value - model.TimeOrigin.Value).ToSeconds(),
                (model.Scene.Start.Value - model.TimeOrigin.Value).ToSeconds(),
                (model.Scene.FromWindowTime(model.Scene.Duration.Value) - model.TimeOrigin.Value).ToSeconds(), 0]);
        double tolerance = 6d.PixelToTime(model.Options.Value.Scale).ToSeconds();
        double best = tolerance;
        double correction = 0;
        foreach (double target in targets)
            foreach (var entry in snapshot.Entries)
            {
                double distance = target - (entry.Time.ToSeconds() + delta);
                if (Math.Abs(distance) < best) { best = Math.Abs(distance); correction = distance; }
            }
        return delta + correction;
    }

    private double SnapValue(GraphEditorDragSnapshot snapshot, double delta)
