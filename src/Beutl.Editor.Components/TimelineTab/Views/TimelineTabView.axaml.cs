using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Beutl.Controls;
using Beutl.Editor;
using Beutl.Editor.Components.Helpers;
using Beutl.Editor.Components.TimelineTab.ViewModels;
using Beutl.Logging;
using Beutl.ProjectSystem;
using Beutl.Services.PrimitiveImpls;
using FluentAvalonia.UI.Controls;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Reactive.Bindings.Extensions;
using MouseFlags = Beutl.Editor.Components.Helpers.TimelineHelper.MouseFlags;

namespace Beutl.Editor.Components.TimelineTab.Views;

public sealed partial class TimelineTabView : UserControl
{
    internal MouseFlags _mouseFlag = MouseFlags.Free;
    internal MediaTime _pointerFrame;
    private readonly TimelineRulerDrag _rulerDrag;
    private bool _rightButtonPressed;
    private SceneMarker? _pressedMarker;
    private Point _markerPressPosition;
    private DragSession? _markerDrag;
    private const double MarkerDragThreshold = 4d;
    private static readonly MediaTime s_defaultElementLength = MediaTime.FromSeconds(5);
    private readonly ILogger _logger = Log.CreateLogger<TimelineTabView>();
    private readonly CompositeDisposable _disposables = [];
    private readonly Func<PointerWheelEventArgs, bool> _usesGestureAxes;
    private CancellationTokenSource? _scrollCts;
    private Task _scrollTask = Task.CompletedTask;
    private ElementView? _dragReadoutOwner;

    public TimelineTabView()
        : this(NativeScrollInput.UsesGestureAxes)
    {
    }

    internal TimelineTabView(Func<PointerWheelEventArgs, bool> usesGestureAxes,
        Func<TopLevel, IDisposable?>? attachNativeInput = null)
    {
        _usesGestureAxes = usesGestureAxes;
        NativeScrollInput.AttachWhileShown(this, attachNativeInput);
        _rulerDrag = new TimelineRulerDrag(() => _mouseFlag = MouseFlags.Free);
        InitializeComponent();
        TimelineEditingModeMenu.Populate(EditingModeMenu, "");
        ShowToolTip(RazorModeButton, Strings.RazorTool, Strings.RazorTool_Description, "timeline.toggleRazorMode");
        ShowToolTip(SlipModeButton, Strings.SlipTool, Strings.SlipTool_Description, "timeline.toggleSlipMode");
        ShowToolTip(RollModeButton, Strings.RollTool, Strings.RollTool_Description, "timeline.toggleRollMode");
        ShowToolTip(SlideModeButton, Strings.SlideTool, Strings.SlideTool_Description, "timeline.toggleSlideMode");
        ShowToolTip(RippleButton, Strings.RippleEdit, Strings.RippleEdit_Description, "timeline.toggleRippleMode");
        ShowToolTip(SnapButton, Strings.TimelineSnap, Strings.TimelineSnap_Description, commandId: null);

        gridSplitter.DragDelta += GridSplitter_DragDelta;
        gridSplitter.DragCompleted += (_, _) =>
        {
            if (ViewModel is { } vm)
                vm.HeaderWidth.Value = grid.ColumnDefinitions[0].ActualWidth;
        };
        // Keep the six editing controls available at their original width. The search button needs more room,
        // but the ruler context menu still opens search when the button is hidden.
        PaneScroll.GetObservable(BoundsProperty)
            .Subscribe(bounds =>
            {
                ToolBar.IsVisible = bounds.Width >= ToolBarMinWidth;
                SearchMarkersButton.IsVisible = bounds.Width >= SearchMarkersMinHeaderWidth;
            });

        RulerBar.AddHandler(PointerWheelChangedEvent, ContentScroll_PointerWheelChanged, RoutingStrategies.Tunnel);
        ContentScroll.AddHandler(PointerWheelChangedEvent, ContentScroll_PointerWheelChanged, RoutingStrategies.Tunnel);
        RulerBar.AddHandler(PointerTouchPadGestureMagnifyEvent, OnTimelineMagnify);
        ContentScroll.AddHandler(PointerTouchPadGestureMagnifyEvent, OnTimelineMagnify);
        ContentScroll.GestureRecognizers.Add(new PinchGestureRecognizer());
        RulerBar.GestureRecognizers.Add(new PinchGestureRecognizer());
        ContentScroll.AddHandler(PinchEvent, ContentScroll_Pinch);
        RulerBar.AddHandler(PinchEvent, RulerBar_Pinch);
        ContentScroll.AddHandler(PinchEndedEvent, OnPinchEnded);
        RulerBar.AddHandler(PinchEndedEvent, OnPinchEnded);
        ContentScroll.ScrollChanged += ContentScroll_ScrollChanged;
        TimelinePanel.AddHandler(PointerReleasedEvent, (_, _) => InvalidateElementViewport(), RoutingStrategies.Tunnel, true);
        TimelinePanel.AddHandler(PointerCaptureLostEvent, (_, _) => InvalidateElementViewport(), RoutingStrategies.Bubble, true);
        // The range gesture captures the pointer to the panel, and capture loss routes directly.
        TimelinePanel.AddHandler(PointerCaptureLostEvent, RangeSelectionCaptureLost, RoutingStrategies.Direct, true);
        TimelinePanel.AddHandler(PointerMovedEvent, OnElementPointerMoved, RoutingStrategies.Tunnel, true);
        TimelinePanel.PointerExited += OnElementPointerExited;
        TrackPointerDrag();

        TimelinePanel.AddHandler(DragDrop.DragOverEvent, TimelinePanel_DragOver);
        TimelinePanel.AddHandler(DragDrop.DropEvent, TimelinePanel_Drop);
        TimelinePanel.AddHandler(DragDrop.DragLeaveEvent, (_, _) => HideDropOnGroups());
        DragDrop.SetAllowDrop(TimelinePanel, true);

        this.SubscribeDataContextChange<TimelineTabViewModel>(OnDataContextAttached, OnDataContextDetached);

        if (TimelinePanel.ContextFlyout is FAMenuFlyout contextFlyout)
        {
            contextFlyout.Opening += (_, _) =>
            {
                PopulateAddElementSubMenu();
                PopulateAddFromTemplateSubMenu();
                if (ViewModel is { } timeline)
                {
                    TimelineSelectionMenu.Populate(BulkSelectionMenu, timeline,
                        timeline.ClickedPosition.X.PixelToTime(timeline.Options.Value.Scale),
                        timeline.CalculateClickedLayer());
                }
            };
        }
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        ClearDragReadout();
        ResetPinchScale();
        base.OnDetachedFromVisualTree(e);
    }

    internal void ShowDragReadout(ElementView owner, PointerEventArgs e, string change, string details)
    {
        _dragReadoutOwner = owner;
        // Keep the anchor in viewport coordinates so scrolling leaves it under the pointer.
        Point position = e.GetPosition(TimelinePanel) - ContentScroll.Offset;
        overlay.SetDragReadout((position, change, details));
    }

    internal void ClearDragReadout(ElementView? owner = null)
    {
        if (owner != null && _dragReadoutOwner != owner) return;

        _dragReadoutOwner = null;
        overlay.SetDragReadout(null);
    }

    // Beside the bar of the group that the drag would change.
    private void ShowGroupChange(GroupChangeHint? change)
    {
        if (change is null || ViewModel?.FindViewModelFor(change.Group) is not { } group)
        {
            overlay.SetDragHint(null);
            return;
        }

        const double Gap = 10;
        overlay.SetDragHint((
            new Point(group.BorderMargin.Value.Left + group.Width.Value + Gap, group.Margin.Value.Top + 1), change.Text));
    }

    internal (double Offset, double Width)? ReadVisibleViewport(TimelineTabViewModel model)
    {
        if (!ReferenceEquals(ViewModel, model) || !this.IsAttachedToVisualTree() || !IsEffectivelyVisible
            || !ContentScroll.IsEffectivelyVisible || ContentScroll.Viewport.Width is not (> 0 and < double.PositiveInfinity)
            || !double.IsFinite(ContentScroll.Offset.X))
        {
            return null;
        }

        return (ContentScroll.Offset.X, ContentScroll.Viewport.Width);
    }

    private void OnDataContextDetached(TimelineTabViewModel obj)
    {
        if (obj.ViewportView?.TryGetTarget(out TimelineTabView? view) == true && ReferenceEquals(view, this))
            obj.ViewportView = null;
        ClearDragReadout();
        if (_mouseFlag == MouseFlags.RangeSelectionPressed)
        {
            // End the gesture on the view model that is leaving, as a release would.
            EndRangeSelection();
        }
        else
        {
            _rangeSelectionBase = null;
            overlay.SelectionRange = default;
        }
        Scale.SetFrameSelection(null);
        ViewModel = null;
        ClearElementViewport();
        _recycledElementViews.Clear();
        int contentStart = TimelinePanel.Children.IndexOf(overlay) + 1;
        TimelinePanel.Children.RemoveRange(contentStart, TimelinePanel.Children.Count - contentStart);

        _disposables.Clear();
    }

    private void OnDataContextAttached(TimelineTabViewModel vm)
    {
        ViewModel = vm;
        vm.ViewportView = new(this);
        vm.FrameSelection.Subscribe(Scale.SetFrameSelection).DisposeWith(_disposables);
        SubscribeNoteRanges(vm);
        // The saved width can arrive after the view attaches, when the tab's state is read.
        vm.HeaderWidth
            .Subscribe(_ => ApplyHeaderWidth())
            .DisposeWith(_disposables);
        grid.GetObservable(BoundsProperty)
            .Subscribe(_ => ApplyHeaderWidth())
            .DisposeWith(_disposables);
        ContentScroll.GetObservable(ScrollViewer.ViewportProperty)
            .Subscribe(viewport => vm.ViewportWidth.Value = viewport.Width)
            .DisposeWith(_disposables);
        PopulateAddElementSubMenu();

        TimelinePanel.Children.AddRange(vm.Inlines.Select(e => new InlineAnimationLayer { DataContext = e }));

        foreach (ElementViewModel element in vm.RealizedElements)
        {
            AddElement(element);
        }

        // A clip with no view model does not report that the view can now show it. One with a view model reports
        // through its ViewportElement, and an edit inside a clip moves none.
        void OnSceneEdited(object? sender, EventArgs e)
        {
            if (sender is Scene or TimelineLayer || (sender is Element element && vm.FindViewModelFor(element) is null))
                InvalidateElementViewport();
        }

        vm.ElementRealized += AddElement;
        vm.ElementReleased += RemoveElement;
        vm.FlowInputWarningsInvalidated += InvalidateElementViewport;
        vm.Scene.Edited += OnSceneEdited;
        Disposable.Create(() =>
            {
                vm.ElementRealized -= AddElement;
                vm.ElementReleased -= RemoveElement;
                vm.FlowInputWarningsInvalidated -= InvalidateElementViewport;
                vm.Scene.Edited -= OnSceneEdited;
            })
            .DisposeWith(_disposables);
        // A clip painted from its element has nothing else to report a new color or lock through.
        vm.EditorContext.GetService<HistoryManager>()?.StateChanged
            .Subscribe(_ =>
