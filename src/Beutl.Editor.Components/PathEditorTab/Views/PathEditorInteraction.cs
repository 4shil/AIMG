using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.Media;
using Avalonia.VisualTree;
using Beutl.Composition;
using Beutl.Editor.Components.Helpers;
using Beutl.Editor.Components.PathEditorTab.Services;
using Beutl.Editor.Components.Views;
using Beutl.Editor.Services;
using Microsoft.Extensions.DependencyInjection;
using Brushes = Avalonia.Media.Brushes;
using BtlPoint = Beutl.Graphics.Point;
using CubicBezierSegment = Beutl.Media.CubicBezierSegment;
using PathSegment = Beutl.Media.PathSegment;

namespace Beutl.Editor.Components.PathEditorTab.Views;

public enum PathEditorTool { Move, Pen, Bend, Hand }

// Shared by the dedicated path tab and the preview overlay.
internal sealed partial class PathEditorInteraction
{
    private readonly IPathEditorView _view;
    private readonly Control _host;
    private readonly SpacePanKey _space;
    private readonly Canvas _canvas;
    private readonly Action<Vector>? _pan;
    private readonly Action<double, Point>? _zoom;
    private readonly Action<bool>? _fit;
    private readonly Dictionary<PathEditorTool, RadioButton> _buttons = [];
    private readonly Border _marquee;
    private readonly Avalonia.Controls.Shapes.Ellipse _insertion;
    private readonly Avalonia.Controls.Shapes.Line _preview;
    private readonly Border _explicitStart;
    private Border? _floatingToolbar;
    private PathEditorTool _tool;
    private IPointer? _pointer;
    private Point _start;
    private Point _last;
    private bool _panning;
    private bool _adding;
    private HashSet<Thumb> _selectionBefore = [];
    private List<PathPointDragState>? _nudges;
    private List<PathPointDragState>? _coordinateStates;
    private IPathEditorContext? _coordinateContext;
    private DragSession? _coordinateDrag;
    private BtlPoint _coordinateOrigin;
    private PathSegment? _penEnd;
    private BtlPoint? _outgoing;
    private CubicBezierSegment? _penSegment;
    private BtlPoint _penPoint;
    private CubicBezierSegment? _bending;
    private BtlPoint _bendControl1;
    private BtlPoint _bendControl2;
    private float _bendParameter;
    private BtlPoint? _firstIncoming;
    private const double HitRadius = 7;

    public PathEditorInteraction(IPathEditorView view, Canvas canvas,
        Action<Vector>? pan = null, Action<double, Point>? zoom = null, Action<bool>? fit = null, Panel? toolbarHost = null)
    {
        _view = view;
        _host = (Control)view;
        _space = new SpacePanKey(_host);
        _canvas = canvas;
        _pan = pan;
        _zoom = zoom;
        _fit = fit;
        _host.Focusable = true;
        _marquee = new Border
        {
            IsHitTestVisible = false,
            IsVisible = false,
            BorderBrush = TimelineSharedObject.SelectionPen.Brush,
            BorderThickness = new Thickness(1),
            Background = TimelineSharedObject.SelectionFillBrush
        };
        _insertion = new Avalonia.Controls.Shapes.Ellipse
        {
            Width = 8,
            Height = 8,
            Fill = Brushes.White,
            Stroke = Brushes.DodgerBlue,
            StrokeThickness = 1.5,
            IsHitTestVisible = false,
            IsVisible = false
        };
        _preview = new Avalonia.Controls.Shapes.Line
        {
            Stroke = Brushes.DodgerBlue,
            StrokeThickness = 1,
            StrokeDashArray = new Avalonia.Collections.AvaloniaList<double>([4, 3]),
            IsHitTestVisible = false,
            IsVisible = false
        };
        _explicitStart = new Border
        {
            Name = "PathStartPoint",
            Width = 8,
            Height = 8,
            CornerRadius = new Avalonia.CornerRadius(1),
            Background = Brushes.White,
            BorderBrush = Brushes.DodgerBlue,
            BorderThickness = new Thickness(1.5),
            IsHitTestVisible = false,
            IsVisible = false,
            ZIndex = 20
        };
        _host.GetResourceObservable("AccentFillColorDefaultBrush").Subscribe(value =>
        {
            if (value is IBrush brush)
            {
                _marquee.BorderBrush = _insertion.Stroke = _preview.Stroke = brush;
                _explicitStart.BorderBrush = brush;
                _marquee.Background = brush is ISolidColorBrush solid
                    ? new Avalonia.Media.SolidColorBrush(solid.Color, 0.12) : null;
            }
        });
        canvas.Children.Add(_preview);
        canvas.Children.Add(_marquee);
        canvas.Children.Add(_insertion);
        canvas.Children.Add(_explicitStart);
        AddToolbar(toolbarHost);
        canvas.AddHandler(InputElement.PointerPressedEvent, Pressed, RoutingStrategies.Tunnel);
        canvas.AddHandler(InputElement.PointerMovedEvent, Moved, RoutingStrategies.Tunnel);
        canvas.AddHandler(InputElement.PointerReleasedEvent, Released, RoutingStrategies.Tunnel);
        canvas.AddHandler(InputElement.PointerCaptureLostEvent, CaptureLost);
        _host.AddHandler(InputElement.KeyDownEvent, KeyDown);
        _host.AddHandler(InputElement.KeyUpEvent, KeyUp);
        _host.AddHandler(InputElement.LostFocusEvent, LostFocus);
        _host.GetObservable(Control.DataContextProperty).Subscribe(_ => Reset());
        _host.DetachedFromVisualTree += (_, _) => Reset();
    }

    private IPathEditorContext? Context => _view.DataContext as IPathEditorContext;

    // The path stays as it is while its clip is locked or recovery keeps its file.
    private bool CanEdit => ElementEditability.IsEditable(Context?.Element.Value);
    private CompositionContext Composition => new(Context!.EditorContext.GetRequiredService<IEditorClock>().CurrentTime.Value);
    private IEnumerable<Thumb> Anchors => _canvas.Children.OfType<Thumb>().Where(t => !t.Classes.Contains("control"));

    public PathEditorTool Tool
    {
        get => _tool;
        set
        {
            _tool = value;
            _penEnd = null;
            _outgoing = _firstIncoming = null;
            _preview.IsVisible = _insertion.IsVisible = false;
            foreach (var (tool, button) in _buttons) button.IsChecked = tool == value;
            UpdateCursor();
            RefreshOverlays();
        }
    }

    public bool CanDragPoint(Thumb thumb) => !_space.IsPressed && _pointer == null
        && (Tool == PathEditorTool.Move || Tool == PathEditorTool.Bend && thumb.Classes.Contains("control"));

    private void AddToolbar(Panel? toolbarHost)
    {
        var panel = new StackPanel { Name = "PathTools", Orientation = Avalonia.Layout.Orientation.Horizontal };
        string group = $"PathTools-{Guid.NewGuid():N}";
        (PathEditorTool tool, string command, string label, string description, FluentIcons.Common.Icon icon)[] tools =
        [
            (PathEditorTool.Move, "move", Strings.PathEditor_MoveTool, Strings.PathEditor_MoveTool_Description, FluentIcons.Common.Icon.Cursor),
            (PathEditorTool.Pen, "pen", Strings.PathEditor_PenTool, Strings.PathEditor_PenTool_Description, FluentIcons.Common.Icon.Pen),
            (PathEditorTool.Bend, "bend", Strings.PathEditor_BendTool, Strings.PathEditor_BendTool_Description, FluentIcons.Common.Icon.BezierCurveSquare),
            (PathEditorTool.Hand, "hand", Strings.PathEditor_HandTool, Strings.PathEditor_HandTool_Description, FluentIcons.Common.Icon.HandLeft)
        ];
        foreach (var (tool, command, label, description, icon) in tools)
        {
            var button = new RadioButton
            {
                [!Control.ThemeProperty] = new DynamicResourceExtension("LiteNavRadioButton"),
                GroupName = group,
                Padding = new Thickness(7, 6, 5, 6),
                Content = new FluentIcons.Avalonia.Fluent.FluentIcon { Icon = icon, FontSize = 16 }
            };
            SetShortcutToolTip(button, command, label, description);
            AutomationProperties.SetName(button, label);
            button.Click += (_, _) => { Tool = tool; _host.Focus(); };
            _buttons.Add(tool, button);
            panel.Children.Add(button);
        }
        if (toolbarHost != null)
        {
            toolbarHost.Children.Add(panel);
        }
        else
        {
            // Preview editing uses the same controls without reserving any image space.
            panel.VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center;
            var bar = new Border
            {
                [!Border.CornerRadiusProperty] = new DynamicResourceExtension("OverlayCornerRadius"),
                Child = panel,
                Padding = new Thickness(4, 2),
                MinHeight = 38,
                HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Center,
                VerticalAlignment = Avalonia.Layout.VerticalAlignment.Bottom,
                Margin = new Thickness(8),
                ZIndex = 100
            };
            bar.Bind(Border.BackgroundProperty, _host.GetResourceObservable("SolidBackgroundFillColorBaseBrush"));
            bar.Bind(Visual.IsVisibleProperty, _host.GetObservable(Visual.IsVisibleProperty));
            bar.Bind(InputElement.IsHitTestVisibleProperty, _host.GetObservable(InputElement.IsHitTestVisibleProperty));
            _floatingToolbar = bar;
            ((Panel)((UserControl)_host).Content!).Children.Add(bar);
        }
        Tool = PathEditorTool.Move;
    }

    internal static void SetShortcutToolTip(Control control, string command, string label, string? description = null)
    {
        Update();
        ToolTip.AddToolTipOpeningHandler(control, (_, _) => Update());

        void Update()
        {
            KeyGesture? gesture = GetCommandGestureExtension.GetKeyGesture(typeof(PathEditorTabExtension), $"pathEditor.{command}");
            string title = gesture is null ? label : $"{label} ({gesture.ToString("p", null)})";
            ToolTip.SetTip(control, description is null ? title : $"{title}\n{description}");
        }
    }

    public void SetToolbarHost(Panel host)
    {
        if (_floatingToolbar is not { } toolbar || ReferenceEquals(toolbar.Parent, host)) return;
        if (toolbar.Parent is Panel previous) previous.Children.Remove(toolbar);
        host.Children.Add(toolbar);
    }

