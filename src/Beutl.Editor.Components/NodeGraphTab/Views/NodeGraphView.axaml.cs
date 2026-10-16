using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.PanAndZoom;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Shapes;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Beutl.Controls;
using Beutl.Editor.Components.Helpers;
using Beutl.Editor.Components.NodeGraphTab.ViewModels;
using Beutl.Editor.Services;
using Beutl.Extensibility;
using Beutl.Language;
using Beutl.NodeGraph;
using Beutl.Services;
using FluentAvalonia.UI.Controls;
using Microsoft.Extensions.DependencyInjection;
using Reactive.Bindings.Extensions;

namespace Beutl.Editor.Components.NodeGraphTab.Views;

public partial class NodeGraphView : UserControl
{
    private readonly CompositeDisposable _disposables = [];
    private readonly Func<PointerWheelEventArgs, bool> _usesGestureAxes;
    private Point _rightClickedPosition;
    private bool _rangeSelectionPressed;
    private readonly List<(GraphNodeView GraphNode, bool IsSelectedOriginal)> _rangeSelection = [];
    private bool _matrixUpdating;
    // While the canvas takes in what a graph has, which appears as it is; what is added afterwards fades in.
    private bool _populating;
    private FAMenuFlyout? _portDropMenu;
    private int _addNodeMenuRefreshQueued;

    // Test seam: tests reach the menu a port drop opens through this.
    internal FAMenuFlyout? PortDropMenu => _portDropMenu;

    public NodeGraphView()
        : this(NativeScrollInput.UsesGestureAxes)
    {
    }

    internal NodeGraphView(Func<PointerWheelEventArgs, bool> usesGestureAxes, Func<TopLevel, IDisposable?>? attachNativeInput = null)
    {
        _usesGestureAxes = usesGestureAxes;
        NativeScrollInput.AttachWhileShown(this, attachNativeInput);
        InitializeComponent();
        this.SubscribeDataContextChange<NodeGraphViewModel>(OnDataContextAttached, OnDataContextDetached);
        LayoutUpdated += (_, _) =>
        {
            if (DataContext is NodeGraphViewModel { PendingReveal.Value: not null })
                Dispatcher.UIThread.Post(RevealPendingNode, DispatcherPriority.Loaded);
        };

        AddHandler(PointerPressedEvent, OnNodeGraphPointerPressed, RoutingStrategies.Tunnel);
        AddHandler(PointerReleasedEvent, OnNodeGraphPointerReleased, RoutingStrategies.Tunnel);
        AddHandler(PointerMovedEvent, OnNodeGraphPointerMoved, RoutingStrategies.Tunnel);

        zoomBorder.AddHandler(KeyDownEvent, OnGraphKeyDown, RoutingStrategies.Tunnel);
        KeyDown += OnDeleteKeyDown;
        zoomBorder.AddHandler(PointerWheelChangedEvent, OnGraphPointerWheelChanged, RoutingStrategies.Tunnel);
        // Register before ZoomBorder attaches its built-in magnify handler.
        zoomBorder.AddHandler(PointerTouchPadGestureMagnifyEvent, OnGraphMagnify);

        DragDrop.SetAllowDrop(this, true);
        AddHandler(DragDrop.DragEnterEvent, OnDragEnter);
        AddHandler(DragDrop.DropEvent, OnDrop);
        zoomBorder.ZoomChanged += OnZoomChanged;
    }

    private void OnGraphKeyDown(object? sender, KeyEventArgs e)
    {
        // Leave the event unhandled so the editor still receives key and text input.
        zoomBorder.EnableKeyboardNavigation = !ContextCommandInput.IsFromTextInput(e);
    }

    private void OnDeleteKeyDown(object? sender, KeyEventArgs e)
        => AppHelper.GetContextCommandManager?.Invoke()?.HandleKeyDown(NodeGraphTabExtension.Instance, this, e);

    internal bool DeleteSelectedNodes(object? source)
    {
        if (DataContext is not NodeGraphViewModel model) return false;

        GraphNodeViewModel[] nodes = [.. model.Nodes.Where(node => node.IsSelected.Value)];
        if (nodes.Length == 0 && source is Visual visual
            && visual.FindAncestorOfType<GraphNodeView>(includeSelf: true) is
            { IsHeaderFocused: true, DataContext: GraphNodeViewModel focusedNode })
        {
            nodes = [focusedNode];
        }

        return model.DeleteNodes(nodes);
    }

    private void OnGraphPointerWheelChanged(object? sender, PointerWheelEventArgs e)
    {
        if (e.KeyModifiers == KeyGestureHelper.GetCommandModifier())
        {
            Point point = e.GetPosition(canvas);
            zoomBorder.ZoomDeltaTo(e.Delta.Y, point.X, point.Y, true);
            e.Handled = true;
        }
        else if (_usesGestureAxes(e) && !IsInScrollingTextBox(e.Source))
        {
            // Match the timeline's scroll distance and preserve the OS gesture axes/direction.
            zoomBorder.PanDelta(e.Delta.X * 50, e.Delta.Y * 50, true);
            e.Handled = true;
        }
    }

    // A script too long for its field scrolls there, as it does with a mouse wheel.
    private static bool IsInScrollingTextBox(object? source)
        => source is Visual visual
           && visual.FindAncestorOfType<TextBox>(includeSelf: true) is { } box
           && box.FindDescendantOfType<ScrollViewer>() is { } scroll
           && (scroll.ScrollBarMaximum.X > 0 || scroll.ScrollBarMaximum.Y > 0);

    private void OnGraphMagnify(object? sender, PointerDeltaEventArgs e)
    {
        if (NativeScrollInput.TryGetMagnifyFactor(e, out double factor))
        {
            Point point = e.GetPosition(canvas);
            zoomBorder.ZoomTo(factor, point.X, point.Y, true);
        }
        e.Handled = true;
    }

    private void OnDrop(object? sender, DragEventArgs e)
    {
        if (DataContext is NodeGraphViewModel { CanEdit.Value: true } viewModel
            && e.DataTransfer.TryGetValue(BeutlDataFormats.GraphNode) is { } typeName
            && TypeFormat.ToType(typeName) is { } item)
        {
            string? libraryItemId = e.DataTransfer.TryGetValue(BeutlDataFormats.LibraryItemId);
            viewModel.AddNodeUnderPointer(item, e.GetPosition(canvas), libraryItemId);
        }
    }

    private void OnDragEnter(object? sender, DragEventArgs e)
    {
        if (e.DataTransfer.Contains(BeutlDataFormats.GraphNode) && DataContext is NodeGraphViewModel { CanEdit.Value: true })
        {
            e.DragEffects = DragDropEffects.Copy;
        }
        else
        {
            e.DragEffects = DragDropEffects.None;
        }
    }

    private void OnZoomChanged(object sender, ZoomChangedEventArgs e)
    {
        if (DataContext is NodeGraphViewModel viewModel)
        {
            _matrixUpdating = true;
            viewModel.Matrix.Value = zoomBorder.Matrix;
            _matrixUpdating = false;
        }

        if (_rangeSelectionPressed)
        {
            UpdateRangeSelection();
        }
    }

    // VisualTreeからデタッチされて、再度アタッチされた後のレイアウトでZoomBorderのMatrixがリセットされてしまうため、レイアウト更新後にMatrixを再設定する
    private Matrix? _initialMatrix;

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        GraphNodeRegistry.Changed += OnNodeRegistryChanged;
        _initialMatrix = (DataContext as NodeGraphViewModel)?.Matrix.Value;
        LayoutUpdated += OnLayoutUpdated;

        void OnLayoutUpdated(object? sender, EventArgs eventArgs)
        {
            if (_initialMatrix.HasValue)
            {
                zoomBorder.SetMatrix(_initialMatrix.Value, true);
            }
            LayoutUpdated -= OnLayoutUpdated;
        }
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        GraphNodeRegistry.Changed -= OnNodeRegistryChanged;
        ClearAddNodeMenu();
        base.OnDetachedFromVisualTree(e);
    }

    private void UpdateRangeSelection()
    {
        foreach ((GraphNodeView? node, bool isSelectedOriginal) in _rangeSelection)
        {
            if (node.DataContext is GraphNodeViewModel nodeViewModel)
            {
                nodeViewModel.IsSelected.Value = isSelectedOriginal;
            }
        }

        _rangeSelection.Clear();
        Rect rect = overlay.SelectionRange.Normalize();

        foreach (Control item in canvas.Children)
        {
            if (item is GraphNodeView { DataContext: GraphNodeViewModel nodeViewModel } nodeView)
            {
                var bounds = new Rect(nodeView.GetPoint(), nodeView.Bounds.Size);
                if (rect.Intersects(bounds))
                {
                    _rangeSelection.Add((nodeView, nodeViewModel.IsSelected.Value));
                    nodeViewModel.IsSelected.Value = true;
                }
            }
        }
    }

    private void OnNodeGraphPointerMoved(object? sender, PointerEventArgs e)
    {
        if (_rangeSelectionPressed)
        {
            PointerPoint point = e.GetCurrentPoint(canvas);
            Rect rect = overlay.SelectionRange;
            overlay.SelectionRange = new(rect.Position, point.Position);
            UpdateRangeSelection();
        }
    }

    private void OnNodeGraphPointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (_rangeSelectionPressed)
        {
            overlay.SelectionRange = default;
            _rangeSelection.Clear();
            _rangeSelectionPressed = false;
        }
    }

    private void OnNodeGraphPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        PointerPoint point = e.GetCurrentPoint(canvas);
        if (point.Properties.IsRightButtonPressed)
        {
            _rightClickedPosition = point.Position;
        }
        else if (point.Properties.IsLeftButtonPressed)
        {
            if (e.KeyModifiers is KeyModifiers.Control or KeyModifiers.Meta
                && e.Source is ZoomBorder)
            {
                zoomBorder.Focus();
                _rangeSelectionPressed = true;
                overlay.SelectionRange = new(point.Position, default(Size));
                e.Handled = true;
            }
        }
    }

    private void OnNodeRegistryChanged(object? sender, EventArgs e)
    {
        if (Interlocked.Exchange(ref _addNodeMenuRefreshQueued, 1) != 0)
            return;

        Dispatcher.UIThread.Post(() =>
        {
            Volatile.Write(ref _addNodeMenuRefreshQueued, 0);
            if (this.IsAttachedToVisualTree())
                RebuildAddNodeMenu();
        }, DispatcherPriority.Background);
    }

    private void CanvasMenuOpening(object? sender, EventArgs e) => RebuildAddNodeMenu();

    private void ClearAddNodeMenu()
    {
        zoomBorder.ContextFlyout?.Hide();
        addNode.Items.Clear();
    }

    private void RebuildAddNodeMenu()
    {
        addNode.Items.Clear();
        if (DataContext is not NodeGraphViewModel viewModel)
            return;

        Func<Type, bool> isAvailable = NodeGraphMutationService.GetNodeTypeFilter(viewModel.NodeGraph);
        LibraryService? library = viewModel.EditorContext.GetService<LibraryService>();
        foreach (GraphNodeRegistry.BaseRegistryItem registry in NodeMenuCatalog.GetItems(library))
        {
            if (CreateMenuItem(registry, CreateNodeItem) is { } item)
                addNode.Items.Add(item);
        }

        Control? CreateNodeItem(GraphNodeRegistry.RegistryItem item)
