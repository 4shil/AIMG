using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.LogicalTree;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Avalonia.Xaml.Interactivity;
using Beutl.Controls.PropertyEditors;
using Beutl.Editor.Components.AgentTab;
using Beutl.Editor.Components.CutDetectionTab.ViewModels;
using Beutl.Editor.Components.Helpers;
using Beutl.Editor.Components.SilenceSplitTab.ViewModels;
using Beutl.Editor.Components.TimelineTab.ViewModels;
using Beutl.Editor.Components.Views;
using Beutl.Editor.Services;
using Beutl.Engine;
using Beutl.Graphics.Transitions;
using Beutl.Logging;
using Beutl.Media.Decoding;
using Beutl.ProjectSystem;
using Beutl.Services;
using Beutl.Services.PrimitiveImpls;
using FluentAvalonia.UI.Controls;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Reactive.Bindings.Extensions;
using ExtensionGuard = Beutl.Api.Services.ExtensionGuard;
using Setter = Avalonia.Styling.Setter;

namespace Beutl.Editor.Components.TimelineTab.Views;

public sealed partial class ElementView : UserControl
{
    private static readonly ILogger s_logger = Log.CreateLogger<ElementView>();
    private readonly CompositeDisposable _disposables = [];
    private TimelineTabView? _timeline;
    private MediaTime _pointerPosition;
    private static SimpleColorPickerFlyout? s_colorPickerFlyout;
    private _ResizeBehavior? _resizeBehavior;
    // The width of an element's edge that counts as its boundary with the element beside it; the same zone
    // the edge resize uses.
    private const double BoundaryHitWidth = 10;
    private ElementEdge? _draggingTransitionEdge;
    private double _transitionDragStartX;
    private MediaTime _transitionDragStartDuration;
    private readonly TimelineSnapFeedback _snapFeedback = new();
    private IPointer? _interactionPointer;
    private int _keepRealized;

    internal bool KeepRealized => _keepRealized > 0 || IsKeyboardFocusWithin
        || border.ContextFlyout?.IsOpen == true
        || _interactionPointer?.Captured is Visual captured
            && (ReferenceEquals(captured, this) || this.IsVisualAncestorOf(captured));

    public ElementView()
    {
        InitializeComponent();
        AddHandler(PointerPressedEvent, (_, e) =>
        {
            _interactionPointer = e.Pointer;
            if (DataContext is ElementViewModel viewModel && e.GetCurrentPoint(this).Properties.IsRightButtonPressed)
                _pointerPosition = e.GetPosition(this).X.PixelToTime(viewModel.Timeline.Options.Value.Scale);
        }, RoutingStrategies.Tunnel, true);
        LostFocus += (_, _) => _timeline?.InvalidateElementViewport();
        TimelineEditingModeMenu.Populate(editingModeMenu, "Timeline.");

        var cm = AppHelper.GetContextCommandManager?.Invoke();
        cm?.Attach(this, TimelineTabExtension.Instance);
        (border.ContextFlyout as FAMenuFlyout)!.Opening += OnContextFlyoutOpening;
        textBox.LostFocus += OnTextBoxLostFocus;
        foreach (Border handle in (ReadOnlySpan<Border>)[enterTransitionHandle, exitTransitionHandle])
        {
            handle.AddHandler(PointerPressedEvent, OnTransitionHandlePressed);
            handle.AddHandler(PointerMovedEvent, OnTransitionHandleMoved);
            handle.AddHandler(PointerReleasedEvent, OnTransitionHandleReleased);
            handle.AddHandler(PointerCaptureLostEvent, OnTransitionHandleCaptureLost);
        }
        InitializeMarkerStrip();
        InitializeFolding();
        this.SubscribeDataContextChange<ElementViewModel>(OnDataContextAttached, OnDataContextDetached);
    }

    private ElementViewModel ViewModel => (ElementViewModel)DataContext!;

    // Keeps the view realized while it is scrolled away, until the scope is disposed.
    private IDisposable KeepRealizedScope()
    {
        _keepRealized++;
        return Disposable.Create(() =>
        {
            _keepRealized--;
            _timeline?.InvalidateElementViewport();
        });
    }

    // A flyout the view has just shown is anchored to it, so the view stays realized until the flyout closes.
    private void KeepRealizedWhileOpen(FlyoutBase flyout)
    {
        if (!flyout.IsOpen) return;

        IDisposable scope = KeepRealizedScope();
        flyout.Closed += OnClosed;

        void OnClosed(object? sender, EventArgs e)
        {
            flyout.Closed -= OnClosed;
            scope.Dispose();
        }
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (e.Key == Key.LeftCtrl)
        {
            _resizeBehavior?.OnLeftCtrlPressed(e);
        }
    }

    private void OnContextFlyoutOpening(object? sender, EventArgs e)
    {
        if (DataContext is not ElementViewModel viewModel) return;

        TimelineSelectionMenu.Populate(bulkSelectionMenu, viewModel.Timeline,
            _pointerPosition, viewModel.Model.ZIndex.Value, viewModel.Model);
        bool editable = viewModel.IsEditable.Value;
        change2OriginalDuration.IsEnabled = editable && viewModel.HasOriginalDuration();
        splitByCurrent.IsEnabled = editable && viewModel.Model.Range.Contains(viewModel.Timeline.EditorContext.GetRequiredService<IEditorClock>().CurrentTime.Value);
        // Not gated by `editable`: these act on the selection's editable members, so they
        // stay valid from a locked element's menu when other selected elements are editable.
        // The checks already filter.
        groupSelectedElements.IsEnabled = viewModel.Timeline.CanGroupSelection();
        ungroupSelectedElements.IsEnabled = viewModel.Timeline.CanUngroupSelection();
        linkSelectedElements.IsEnabled = viewModel.CanGroupSelectedElements();
        unlinkSelectedElements.IsEnabled = viewModel.CanUngroupSelectedElements();
        var toggleLinkAction = TimelineTabExtension.GetGroupToggleAction(viewModel.Timeline);
        KeyGesture? toggleLinkGesture = GetCommandGestureExtension.GetKeyGesture(
            typeof(TimelineTabExtension), TimelineTabExtension.ToggleGroupCommandId);
        linkSelectedElements.InputGesture = toggleLinkAction is { IsUngroup: false } ? toggleLinkGesture : null;
        unlinkSelectedElements.InputGesture = toggleLinkAction is { IsUngroup: true } ? toggleLinkGesture : null;
        split.IsEnabled = editable;
        // A clip with nothing for an analysis to read hides it rather than showing it disabled. A clip
        // that only cannot be edited keeps the item visible and disabled, like the other actions.
        autoSplitBySilence.IsVisible = SilenceWaveform.HasAnalyzableAudio(viewModel.Model);
        autoSplitBySilence.IsEnabled = editable && SilenceSplitViewModel.CanAnalyze(viewModel.Scene, viewModel.Model);
        estimateBpm.IsVisible = BpmEstimateService.CanAnalyze(viewModel.Model);
        estimateBpm.IsEnabled = editable;
        detectCuts.IsVisible = CutDetectionService.FindVideo(viewModel.Model) is not null;
        detectCuts.IsEnabled = editable && CutDetectionViewModel.CanAnalyze(viewModel.Scene, viewModel.Model);
        cut.IsEnabled = editable;
        duplicate.IsEnabled = viewModel.Timeline.CanDuplicateSelectedElements();
        // Recovery protection makes a clip read-only but still lets it be removed.
        delete.IsEnabled = !viewModel.IsLockedByUser.Value;
        finishEditingAnimation.IsEnabled = editable;
        rename.IsEnabled = editable;
        addMarker.IsEnabled = editable;
        sendToAgent.IsEnabled = AgentComposerLauncher.IsAvailable(viewModel.Timeline.EditorContext);
        enableElement.IsEnabled = editable;
        changeColor.IsEnabled = editable;
        // With the layer locked, clearing the element flag has no visible effect
        // (IsEditable stays false), so the toggle would read as broken. A clip that recovery
        // protects cannot be locked either (ElementAttributeService.SetLocked refuses it).
        lockElement.IsEnabled = viewModel.CanToggleLock.Value
                                && viewModel.LayerHeader.Value?.IsLocked.Value != true;
        PopulateFollowMenu(viewModel);
        PopulateTrackMatteMenu(viewModel);
        PopulateTransitionMenu(viewModel, editable);
        PopulateAnimationMenu(viewModel, editable);
    }

    private void PopulateFollowMenu(ElementViewModel viewModel)
    {
        string[] names = viewModel.Scene.GetMarkerNamesInTimeOrder();
        Element[] targets = viewModel.GetEditableFollowTargets();
        // Nearest beat needs no marker, and Stop following stays available after the followed marker is deleted.
        followMenu.IsEnabled = targets.Length > 0;
        followMenu.Items.Clear();
        foreach (string name in names)
        {
            followMenu.Items.Add(new FAMenuFlyoutItem
            {
                Text = name.Length == 0 ? Strings.MarkerSearch_Unnamed : name,
                Command = viewModel.FollowMarker,
                CommandParameter = name,
            });
        }

        if (names.Length > 0)
            followMenu.Items.Add(new FAMenuFlyoutSeparator());

        followMenu.Items.Add(new FAMenuFlyoutItem { Text = Strings.FollowNearestBeat, Command = viewModel.FollowNearestBeat });
        followMenu.Items.Add(new FAMenuFlyoutItem
        {
            Text = Strings.StopFollowing,
            Command = viewModel.StopFollowing,
            IsEnabled = targets.Any(element => element.FollowMarker.Value is not null || element.FollowBeat.Value is not null),
        });
    }

    private async void SendToAgent_Click(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not ElementViewModel viewModel) return;

        var editor = viewModel.Timeline.EditorContext;
        var selection = editor.GetRequiredService<IEditorSelection>().SelectedElements;
        Element[] elements = selection.Count > 1 && selection.Contains(viewModel.Model) ? [.. selection] : [viewModel.Model];
        await AgentComposerLauncher.SendElementsAsync(editor, elements);
    }

    private void AutoSplitBySilence_Click(object? sender, RoutedEventArgs e)
    {
        if (DataContext is ElementViewModel { IsEditable.Value: true } viewModel)
            SilenceSplitTabViewModel.Open(viewModel.Timeline.EditorContext, viewModel.Model);
    }

    private void DetectCuts_Click(object? sender, RoutedEventArgs e)
    {
        if (DataContext is ElementViewModel { IsEditable.Value: true } viewModel)
            CutDetectionTabViewModel.Open(viewModel.Timeline.EditorContext, viewModel.Model);
    }

    private async void EstimateBpm_Click(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not ElementViewModel { IsEditable.Value: true } viewModel
            || !BpmEstimateService.CanAnalyze(viewModel.Model))
        {
            return;
        }

        IEditorContext editor = viewModel.Timeline.EditorContext;
        var flyout = new BpmEstimateFlyout(
            viewModel.Scene,
            viewModel.Model,
            editor.GetRequiredService<Beutl.Media.FontManager>(),
            ExtensionGuard.FindService<DecoderRegistry>(editor),
            viewModel.Timeline.Options.Value.BpmGrid,
            // The grid flyout writes the same options; it records no history, so neither does this.
            options => viewModel.Timeline.Options.Value = viewModel.Timeline.Options.Value with { BpmGrid = options });
        flyout.ShowAt(border, true);
        KeepRealizedWhileOpen(flyout);
        await flyout.AnalyzeAsync();
    }

    // One item per edge, which opens its transition in the property tab, adding the default one first
    // when there is none; its type and properties are changed there.
    private void PopulateTransitionMenu(ElementViewModel viewModel, bool editable)
    {
        transitionMenu.Items.Clear();
        transitionMenu.Items.Add(CreateTransitionEdgeItem(viewModel, ElementEdge.Start, Strings.EnterTransition, editable));
        transitionMenu.Items.Add(CreateTransitionEdgeItem(viewModel, ElementEdge.End, Strings.ExitTransition, editable));
    }

    private FAMenuFlyoutItem CreateTransitionEdgeItem(
        ElementViewModel viewModel, ElementEdge edge, string text, bool editable)
    {
        var item = new FAMenuFlyoutItem
        {
            Text = text,
            IsEnabled = editable || viewModel.GetTransitionType(edge) != null,
        };
        item.Click += (_, _) => (DataContext as ElementViewModel)?.OpenTransition(edge);
        return item;
    }

    private void OnTransitionHandlePressed(object? sender, PointerPressedEventArgs e)
    {
        ElementEdge edge = ReferenceEquals(sender, enterTransitionHandle) ? ElementEdge.Start : ElementEdge.End;
        if (DataContext is not ElementViewModel { IsEditable.Value: true } viewModel
            || viewModel.Timeline.IsRazorMode.Value
            || TimelineHelper.IsTouchOrPen(e)
            || viewModel.GetOwnTransitionDuration(edge) is not { } duration
            || !e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
        {
            return;
        }

        _draggingTransitionEdge = edge;
        _transitionDragStartX = e.GetPosition(border).X;
        _transitionDragStartDuration = duration;
        e.Pointer.Capture((IInputElement?)sender);
        e.Handled = true;
    }

    private void OnTransitionHandleMoved(object? sender, PointerEventArgs e)
    {
        if (_draggingTransitionEdge is not { } edge || DataContext is not ElementViewModel viewModel) return;

        viewModel.PreviewTransitionDuration(edge, GetDraggedTransitionDuration(viewModel, edge, e));
        e.Handled = true;
    }

    private void OnTransitionHandleReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (_draggingTransitionEdge is not { } edge || DataContext is not ElementViewModel viewModel) return;

        _draggingTransitionEdge = null;
        MediaTime duration = GetDraggedTransitionDuration(viewModel, edge, e);
        e.Pointer.Capture(null);
        viewModel.CommitTransitionDuration(edge, duration);
        e.Handled = true;
    }

    private void OnTransitionHandleCaptureLost(object? sender, PointerCaptureLostEventArgs e)
    {
        if (_draggingTransitionEdge is not { } edge) return;

        _draggingTransitionEdge = null;
        (DataContext as ElementViewModel)?.PreviewTransitionDuration(edge, null);
    }

    // The side grows by however far the pointer has moved since the press, away from its edge, snapped to
    // frames and kept within the element. A press without a drag keeps the duration as it is, even when it
    // is not a whole number of frames.
    private MediaTime GetDraggedTransitionDuration(ElementViewModel viewModel, ElementEdge edge, PointerEventArgs e)
    {
        double delta = e.GetPosition(border).X - _transitionDragStartX;
        if (delta == 0) return _transitionDragStartDuration;

        float scale = viewModel.Timeline.Options.Value.Scale;
        Rational rate = viewModel.Scene.GetFrameRate();
        if (edge == ElementEdge.End) delta = -delta;

        MediaTime duration = (_transitionDragStartDuration + delta.PixelToTime(scale)).RoundToFrame(rate, MidpointRounding.AwayFromZero);
        if (duration < MediaTime.Zero) duration = MediaTime.Zero;
        if (duration > viewModel.Model.Length.Value) duration = viewModel.Model.Length.Value;
        return duration;
    }
