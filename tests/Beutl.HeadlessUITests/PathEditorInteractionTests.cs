using System.Reactive.Linq;
using System.Text.Json.Nodes;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Headless.NUnit;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Styling;
using Avalonia.VisualTree;
using Beutl.Animation;
using Beutl.Animation.Easings;
using Beutl.Api.Services;
using Beutl.Composition;
using Beutl.Controls.PropertyEditors;
using Beutl.Editor;
using Beutl.Editor.Components.ElementPropertyTab.ViewModels;
using Beutl.Editor.Components.Helpers;
using Beutl.Editor.Components.PathEditorTab;
using Beutl.Editor.Components.PathEditorTab.Services;
using Beutl.Editor.Components.PathEditorTab.ViewModels;
using Beutl.Editor.Components.PathEditorTab.Views;
using Beutl.Editor.Components.PropertyEditors.Services;
using Beutl.Editor.Components.PropertyEditors.ViewModels;
using Beutl.Editor.Components.PropertyEditors.Views;
using Beutl.Editor.PropertyEditors;
using Beutl.Editor.Services;
using Beutl.Engine.Expressions;
using Beutl.Graphics.Shapes;
using Beutl.Language;
using Beutl.Media;
using Beutl.ProjectSystem;
using Beutl.PropertyAdapters;
using Beutl.Serialization;
using Beutl.Services;
using Beutl.Testing.Headless;
using Beutl.ViewModels;
using Beutl.Views;
using FluentAvalonia.UI.Controls;
using Moq;
using Reactive.Bindings;
using SkiaSharp;
using BtlPoint = Beutl.Graphics.Point;

namespace Beutl.HeadlessUITests;

[TestFixture]
public class PathEditorInteractionTests
{
    [AvaloniaTest]
    public async Task A_path_tool_tooltip_shows_the_current_shortcut()
    {
        using var editor = await Fixture.Create();
        var manager = new ContextCommandManager(new ContextCommandSettingsStore([], persist: false), new NotificationService());
        manager.Register(PathEditorTabExtension.Instance);
        var entry = manager.GetDefinitions<PathEditorTabExtension>().Single(c => c.Definition.Id == "pathEditor.bend");
        manager.ChangeKeyGesture(entry, new KeyGesture(Key.F8), ContextCommandManager.CurrentPlatform);
        var previous = AppHelper.GetContextCommandManager;
        AppHelper.GetContextCommandManager = () => manager;
        try
        {
            RadioButton bend = editor.View.GetVisualDescendants().OfType<RadioButton>()
                .Single(button => AutomationProperties.GetName(button) == Strings.PathEditor_BendTool);
            ToolTip.SetIsOpen(bend, true);
            try
            {
                Assert.That(ToolTip.GetTip(bend), Is.EqualTo(
                    $"{Strings.PathEditor_BendTool} (F8)\n{Strings.PathEditor_BendTool_Description}"));
            }
            finally
            {
                ToolTip.SetIsOpen(bend, false);
            }

            editor.Key(Key.B);
            Assert.That(editor.View.Tool, Is.EqualTo(PathEditorTool.Move));
            editor.Key(Key.F8);
            Assert.That(editor.View.Tool, Is.EqualTo(PathEditorTool.Bend));
        }
        finally
        {
            AppHelper.GetContextCommandManager = previous;
        }
    }

    [AvaloniaTest]
    public async Task Rebinding_a_path_nudge_moves_and_commits_on_the_new_key()
    {
        using var editor = await Fixture.Create();
        editor.Click(80, 100);
        var manager = new ContextCommandManager(new ContextCommandSettingsStore([], persist: false), new NotificationService());
        manager.Register(PathEditorTabExtension.Instance);
        var entry = manager.GetDefinitions<PathEditorTabExtension>().Single(c => c.Definition.Id == "pathEditor.nudgeRightLarge");
        manager.ChangeKeyGesture(entry, new KeyGesture(Key.F8), ContextCommandManager.CurrentPlatform);
        var previous = AppHelper.GetContextCommandManager;
        AppHelper.GetContextCommandManager = () => manager;
        try
        {
            editor.Key(Key.Right, RawInputModifiers.Shift);
            Assert.That(editor.Figure.Segments[0].GetEndPoint().Value, Is.EqualTo(new BtlPoint(80, 100)));
            editor.Key(Key.F8);
            Assert.Multiple(() =>
            {
                Assert.That(editor.Figure.Segments[0].GetEndPoint().Value, Is.EqualTo(new BtlPoint(90, 100)));
                Assert.That(editor.Editor.HistoryManager.UndoCount, Is.EqualTo(1));
            });
        }
        finally
        {
            AppHelper.GetContextCommandManager = previous;
        }
    }

    [AvaloniaTest]
    public async Task Click_shift_marquee_and_nudge_share_one_selection_and_history()
    {
        using var editor = await Fixture.Create();
        editor.Click(80, 100);
        Assert.That(editor.Selected, Is.EqualTo(new[] { editor.Figure.Segments[0] }));
        editor.Click(180, 100, RawInputModifiers.Shift);
        Assert.That(editor.Selected, Has.Length.EqualTo(2));
        editor.Click(80, 100, RawInputModifiers.Shift);
        Assert.That(editor.Selected, Is.EqualTo(new[] { editor.Figure.Segments[1] }));
        editor.Drag(new(60, 75), new(205, 125));
        Assert.That(editor.Selected, Has.Length.EqualTo(2));
        editor.Key(Key.Right, RawInputModifiers.Shift);
        Assert.That(editor.Figure.Segments[0].GetEndPoint().Value, Is.EqualTo(new BtlPoint(90, 100)));
        Assert.That(editor.Figure.Segments[1].GetEndPoint().Value, Is.EqualTo(new BtlPoint(190, 100)));
        Assert.That(editor.Figure.Segments[2].GetEndPoint().Value, Is.EqualTo(new BtlPoint(280, 180)));
        Assert.That(editor.Editor.HistoryManager.UndoCount, Is.EqualTo(1));
        Assert.That(editor.Editor.HistoryManager.Undo(), Is.True);
        Assert.That(editor.Figure.Segments[0].GetEndPoint().Value, Is.EqualTo(new BtlPoint(80, 100)));
        editor.Key(Key.Escape);
        editor.Key(Key.Right);
        Assert.That(editor.Selected, Is.Empty);
        Assert.That(editor.Figure.Segments[1].GetEndPoint().Value, Is.EqualTo(new BtlPoint(180, 100)));
        editor.Drag(new(60, 75), new(110, 125));
        editor.Drag(new(260, 160), new(300, 200), RawInputModifiers.Shift);
        Assert.That(editor.Selected, Is.EqualTo(new[] { editor.Figure.Segments[0], editor.Figure.Segments[2] }));
    }

    [AvaloniaTest]
    public async Task Pressing_a_point_leaves_the_segment_editors_as_they_were()
    {
        using var editor = await Fixture.Create();
        Element element = editor.Editor.Scene.Children.Single();
        element.Uri = new Uri(Path.Combine(BeutlHomeIsolation.CurrentHome!, $"path-edit-{Guid.NewGuid():N}.belm"));
        ((IEditorSelection)editor.Editor.GetService(typeof(IEditorSelection))!).Select(element);
        GeometryEditorViewModel geometry = editor.Editor.FindToolTab<ElementPropertyTabViewModel>()!.Items
            .SelectMany(item => item.Properties)
            .OfType<GeometryEditorViewModel>()
            .Single();
        geometry.ExpandForEditing();
        var figure = (PathFigureEditorViewModel)geometry.FindPathFigureContext(editor.Figure)!;
        editor.Model.StartOrFinishEdit(figure);
        HeadlessTestHelpers.Render(3);

        editor.Click(180, 100);

        Assert.That(editor.Selected, Is.EqualTo(new[] { editor.Figure.Segments[1] }));
        Assert.That(figure.Group.Value!.Items.Select(item => ((PathSegmentEditorViewModel)item.Context!).IsExpanded.Value),
            Is.All.False);
    }

    [AvaloniaTest]
    [TestCase(RawInputModifiers.Control, false, false)]
    [TestCase(RawInputModifiers.Meta, false, false)]
    [TestCase(RawInputModifiers.Control, true, false)]
    [TestCase(RawInputModifiers.Meta, true, false)]
    [TestCase(RawInputModifiers.Control, false, true)]
    [TestCase(RawInputModifiers.Meta, false, true)]
    [TestCase(RawInputModifiers.Control, true, true)]
    [TestCase(RawInputModifiers.Meta, true, true)]
    public async Task Control_and_command_click_toggle_points_in_the_selection(
        RawInputModifiers modifier, bool preview, bool moveOnHover)
    {
        using var editor = await Fixture.Create();
        PathEditorView? overlay = preview ? editor.UsePreviewOverlay() : null;
        IPathEditorView view = overlay is null ? editor.View : overlay;
        ClickAnchor(0);
        Assert.That(Selected(), Is.EqualTo(new[] { editor.Figure.Segments[0] }));
        Thumb anchor = FindAnchor(1);
        Point positionBeforeHover = default;
        bool moved = false;
        if (moveOnHover)
        {
            // Reproduce layout work invalidating coordinates between mouse move and press.
            editor.Window.PointerMoved += (_, _) =>
            {
                if (moved) return;
                moved = true;
                positionBeforeHover = anchor.TranslatePoint(default, editor.Window)!.Value;
                if (overlay != null) overlay.Matrix *= Matrix.CreateTranslation(40, 30);
                else editor.View.Matrix *= Matrix.CreateTranslation(40, 30);
            };
        }
        editor.ClickControl(anchor, modifier, beforePress: () =>
        {
            Assert.That(moved, Is.EqualTo(moveOnHover));
            if (moveOnHover)
                Assert.That(anchor.TranslatePoint(default, editor.Window)!.Value,
                    Is.Not.EqualTo(positionBeforeHover), "The anchor must move in window coordinates before the mouse press.");
        });
        Assert.That(Selected(), Is.EqualTo(new[] { editor.Figure.Segments[0], editor.Figure.Segments[1] }));
        ClickAnchor(0, modifier);
        Assert.That(Selected(), Is.EqualTo(new[] { editor.Figure.Segments[1] }));
        ClickAnchor(2);
        Assert.That(Selected(), Is.EqualTo(new[] { editor.Figure.Segments[2] }));
        Assert.That(editor.Editor.HistoryManager.UndoCount, Is.Zero);

        PathSegment[] Selected() => view.GetSelectedAnchors().Select(t => (PathSegment)t.DataContext!).ToArray();

        Thumb FindAnchor(int index) => Fixture.FindAnchor(view, editor.Figure.Segments[index]);

        void ClickAnchor(int index, RawInputModifiers modifiers = RawInputModifiers.None)
            => editor.ClickControl(FindAnchor(index), modifiers);
    }

    [AvaloniaTest]
    [TestCase(false, false)]
    [TestCase(false, true)]
    [TestCase(true, false)]
    [TestCase(true, true)]
    public async Task Pen_does_not_sample_a_driven_start_into_new_static_controls(bool empty, bool expression)
    {
        var figure = new PathFigure { StartPoint = { Value = new(80, 100) } };
        if (!empty) figure.Segments.Add(new LineSegment(180, 100));
        using var editor = await Fixture.Create(pathFigure: figure);
        var source = empty ? figure.StartPoint : figure.Segments[^1].GetEndPoint();
        using (editor.Editor.HistoryManager.SuppressRecording())
        {
            if (expression) source.Expression = Expression.Create<BtlPoint>(empty ? "new Point(80, 100)" : "new Point(180, 100)");
            else
            {
                var animation = new KeyFrameAnimation<BtlPoint>();
                animation.KeyFrames.Add(new KeyFrame<BtlPoint> { Value = { Value = source.Value } });
                animation.KeyFrames.Add(new KeyFrame<BtlPoint> { KeyTime = { Value = MediaTime.FromSeconds(1) }, Value = { Value = new(100, 180) } });
                source.SetKeyFrameAnimation(animation);
            }
        }
        editor.View.Refresh();
        HeadlessTestHelpers.Render(3);
        var before = CoreSerializer.SerializeToJsonObject(figure);
        editor.Key(Key.P);
        editor.Drag(new(240, 160), new(270, 160));
        Assert.That(JsonNode.DeepEquals(before, CoreSerializer.SerializeToJsonObject(figure)), Is.True);
        Assert.That(editor.Editor.HistoryManager.UndoCount, Is.Zero);
        Assert.That(editor.Editor.HistoryManager.HasPendingOperations, Is.False);
        Assert.That(editor.View.Tool, Is.EqualTo(PathEditorTool.Pen));
        using (editor.Editor.HistoryManager.SuppressRecording())
        {
            source.SetKeyFrameAnimation(null);
            source.Expression = null;
        }
        editor.View.Refresh();
        HeadlessTestHelpers.Render(3);
        editor.Drag(new(240, 160), new(270, 160));
        Assert.That(figure.Segments, Has.Count.EqualTo(empty ? 1 : 2));
        Assert.That(((CubicBezierSegment)figure.Segments[^1]).ControlPoint2.Value, Is.EqualTo(new BtlPoint(210, 160)));
    }

    [AvaloniaTest]
    [TestCase(RawInputModifiers.Shift, false)]
    [TestCase(RawInputModifiers.Control, false)]
    [TestCase(RawInputModifiers.Meta, false)]
    [TestCase(RawInputModifiers.Shift, true)]
    [TestCase(RawInputModifiers.Control, true)]
    [TestCase(RawInputModifiers.Meta, true)]
    public async Task Extending_selection_to_an_earlier_anchor_keeps_it_active(RawInputModifiers modifiers, bool preview)
    {
        using var editor = await Fixture.Create();
        var model = editor.Editor.Player.PathEditor;
        IPathEditorView view = preview ? editor.UsePreviewOverlay() : editor.View;
        ClickAnchor(2);
        ClickAnchor(0, modifiers);
        Assert.That(view.GetSelectedAnchors(), Has.Length.EqualTo(2));
        Assert.That(Active(), Is.SameAs(editor.Figure.Segments[0]));
        if (!preview)
            Assert.That(((PropertyEditorViewModel)editor.Model.PointProperties.Value[0]).PropertyAdapter.GetEngineProperty(),
                Is.SameAs(editor.Figure.Segments[0].GetEndPoint()));
        ClickAnchor(1, modifiers);
        Assert.That(Active(), Is.SameAs(editor.Figure.Segments[1]));
        ClickAnchor(0, modifiers);
        Assert.That(view.GetSelectedAnchors(), Has.Length.EqualTo(2));
        Assert.That(Active(), Is.SameAs(editor.Figure.Segments[2]));
        ClickAnchor(1, modifiers);
        Assert.That(view.GetSelectedAnchors(), Has.Length.EqualTo(1));
        Assert.That(Active(), Is.SameAs(editor.Figure.Segments[2]));
        Assert.That(editor.Editor.HistoryManager.UndoCount, Is.Zero);

        PathSegment? Active() => preview ? model.SelectedOperation.Value : editor.Model.SelectedOperation.Value;
        void ClickAnchor(int index, RawInputModifiers modifier = RawInputModifiers.None)
            => editor.ClickControl(Fixture.FindAnchor(view, editor.Figure.Segments[index]), modifier);
    }

    [AvaloniaTest]
    [TestCase(RawInputModifiers.Control, false)]
    [TestCase(RawInputModifiers.Meta, false)]
    [TestCase(RawInputModifiers.Control, true)]
    [TestCase(RawInputModifiers.Meta, true)]
    public async Task Player_path_modifier_wheel_zooms_in_global_move_mode(RawInputModifiers modifier, bool pathHand)
    {
        using var editor = await Fixture.Create();
        var model = editor.Editor.Player;
        model.PathEditor.FigureContext.Value = editor.Model.FigureContext.Value;
        model.IsMoveMode.Value = true;
        model.IsHandMode.Value = false;
        var player = new PlayerView { DataContext = model };
        editor.Window.Content = player;
        HeadlessTestHelpers.Render(5);
        try
        {
            var frame = player.FindControl<Panel>("framePanel")!;
            var path = player.FindControl<PathEditorView>("pathEditorView")!;
            path.Tool = pathHand ? PathEditorTool.Hand : PathEditorTool.Move;
            Point local = new(frame.Bounds.Width / 2, frame.Bounds.Height / 2);
            Point cursor = frame.TranslatePoint(local, editor.Window)!.Value;
            var before = model.FrameMatrix.Value;
            editor.Window.MouseWheel(cursor, new Vector(0, 1), modifier);
            HeadlessTestHelpers.Render(3);
            Assert.That(model.FrameMatrix.Value.M11, Is.GreaterThan(before.M11));
            Assert.That(((Vector)(frame.TranslatePoint(local, editor.Window)!.Value - cursor)).Length, Is.LessThan(.01));
            Assert.That(model.IsMoveMode.Value, Is.True);
            Assert.That(model.IsHandMode.Value, Is.False);
            var zoomed = model.FrameMatrix.Value;
            editor.Window.MouseWheel(cursor, new Vector(0, 1));
            HeadlessTestHelpers.Render(3);
            Assert.That(model.FrameMatrix.Value.M11, Is.EqualTo(zoomed.M11));
            Assert.That(model.FrameMatrix.Value.M32, Is.EqualTo(zoomed.M32 + 24).Within(.01));
        }
        finally { player.DataContext = null; model.PathEditor.FigureContext.Value = null; }
    }

    [AvaloniaTest]
    public async Task Drag_selected_points_constrains_axis_and_undo_restores_the_group()
    {
        using var editor = await Fixture.Create();
        editor.Click(80, 100);
        editor.Click(180, 100, RawInputModifiers.Shift);
        editor.Drag(new(80, 100), new(120, 117), RawInputModifiers.Shift);
        Assert.That(editor.Figure.Segments[0].GetEndPoint().Value, Is.EqualTo(new BtlPoint(120, 100)));
        Assert.That(editor.Figure.Segments[1].GetEndPoint().Value, Is.EqualTo(new BtlPoint(220, 100)));
        Assert.That(editor.Selected, Has.Length.EqualTo(2));
        Assert.That(editor.View.SkipUpdatePosition, Is.False);
        Assert.That(editor.Editor.HistoryManager.UndoCount, Is.EqualTo(1));
        editor.Editor.HistoryManager.Undo();
        Assert.That(editor.Figure.Segments[0].GetEndPoint().Value, Is.EqualTo(new BtlPoint(80, 100)));
    }

    [AvaloniaTest]
    public async Task Pan_and_zoom_do_not_move_points_and_zoom_is_centered_on_pointer()
    {
        using var editor = await Fixture.Create();
        editor.View.Focus();
        editor.Window.KeyPress(Key.Space, RawInputModifiers.None, PhysicalKey.Space, " ");
        editor.Drag(new(80, 100), new(115, 120));
        editor.Window.KeyRelease(Key.Space, RawInputModifiers.None, PhysicalKey.Space, " ");
        Assert.That(editor.View.Matrix.M31, Is.EqualTo(35));
        Assert.That(editor.View.Matrix.M32, Is.EqualTo(20));
        Assert.That(editor.Figure.Segments[0].GetEndPoint().Value, Is.EqualTo(new BtlPoint(80, 100)));
        Point screen = new(230, 170);
        Point local = editor.View.Matrix.Invert().Transform(screen);
        editor.MouseWheel(screen, new Vector(0, 1), RawInputModifiers.Control);
        Assert.That(((Vector)(editor.View.Matrix.Transform(local) - screen)).Length, Is.LessThan(.001));
        Assert.That(editor.View.Matrix.M11, Is.GreaterThan(1));
        editor.Key(Key.D0);
        Assert.That(editor.View.Matrix, Is.EqualTo(Matrix.Identity));
        editor.Drag(new(300, 260), new(330, 280), button: MouseButton.Middle);
        Assert.That(editor.View.Matrix.M31, Is.EqualTo(30));
        Assert.That(editor.Editor.HistoryManager.UndoCount, Is.Zero);
    }

    [AvaloniaTest]
    public async Task Pinch_zooms_around_the_pointer_and_ignores_invalid_magnification()
    {
        using var editor = await Fixture.Create();
        Point screen = new(230, 170);
        Point local = editor.View.Matrix.Invert().Transform(screen);
        Assert.That(editor.Pinch(screen, 0.2), Is.True);
        Assert.Multiple(() =>
        {
            Assert.That(editor.View.Matrix.M11, Is.EqualTo(1.2).Within(1e-9), "A pinch scales by 1 + its magnification.");
            Assert.That(((Vector)(editor.View.Matrix.Transform(local) - screen)).Length, Is.LessThan(.001));
        });
        Matrix zoomed = editor.View.Matrix;
        foreach (double delta in new[] { -1, -2, double.NaN })
        {
            Assert.That(editor.Pinch(screen, delta), Is.True);
            Assert.That(editor.View.Matrix, Is.EqualTo(zoomed));
        }
        Assert.That(editor.Figure.Segments[0].GetEndPoint().Value, Is.EqualTo(new BtlPoint(80, 100)));
        Assert.That(editor.Editor.HistoryManager.UndoCount, Is.Zero);
    }

    [AvaloniaTest]
    public async Task Pen_adds_curves_closes_path_and_delete_is_one_undo_step()
    {
        using var editor = await Fixture.Create(empty: true);
        editor.Key(Key.P);
        Assert.That(editor.View.Tool, Is.EqualTo(PathEditorTool.Pen));
        editor.Click(80, 100);
        editor.Drag(new(180, 160), new(215, 160));
        editor.Click(290, 100);
        Assert.That(editor.Figure.Segments, Has.Count.EqualTo(3));
        var curve = (CubicBezierSegment)editor.Figure.Segments[1];
        Assert.That(curve.ControlPoint2.Value, Is.EqualTo(new BtlPoint(145, 160)));
        Assert.That(((CubicBezierSegment)editor.Figure.Segments[2]).ControlPoint1.Value, Is.EqualTo(new BtlPoint(215, 160)));
        editor.Click(80, 100);
        Assert.That(editor.Figure.IsClosed.Value, Is.True);
        Assert.That(editor.View.Tool, Is.EqualTo(PathEditorTool.Move));
        editor.Click(180, 160);
        editor.Click(290, 100, RawInputModifiers.Shift);
        int before = editor.Editor.HistoryManager.UndoCount;
        editor.Key(Key.Delete);
        Assert.That(editor.Figure.Segments, Has.Count.EqualTo(1));
        Assert.That(editor.Editor.HistoryManager.UndoCount, Is.EqualTo(before + 1));
        editor.Editor.HistoryManager.Undo();
        Assert.That(editor.Figure.Segments, Has.Count.EqualTo(3));
    }

    [AvaloniaTest]
    [TestCase(false)]
    [TestCase(true)]
    public async Task Pen_creates_the_first_explicit_edge_with_drag_handles_and_one_history_entry(bool drag)
    {
        var figure = new PathFigure { StartPoint = { Value = new(80, 100) } };
        using var editor = await Fixture.Create(pathFigure: figure);
        editor.Key(Key.P);
        if (drag) editor.Drag(new(180, 160), new(215, 160));
        else editor.Click(180, 160);
        Assert.That(figure.Segments, Has.Count.EqualTo(1));
        var first = figure.Segments[0];
        Assert.That(first.GetEndPoint().Value, Is.EqualTo(new BtlPoint(180, 160)));
        Assert.That(figure.StartPoint.Value, Is.EqualTo(new BtlPoint(80, 100)));
        var midpoint = PathEditingOperations.Evaluate(figure.StartPoint.Value, first, .5f, new CompositionContext(MediaTime.Zero) { Fonts = TestShell.FontManager });
        if (drag)
        {
            Assert.That(first, Is.TypeOf<CubicBezierSegment>());
            Assert.That(((CubicBezierSegment)first).ControlPoint2.Value, Is.EqualTo(new BtlPoint(145, 160)));
            Assert.That(midpoint.Y, Is.Not.EqualTo(130));
        }
        else Assert.That(midpoint.Y, Is.EqualTo(130).Within(.001));
        Assert.That(editor.Editor.HistoryManager.UndoCount, Is.EqualTo(1));
        var firstState = CoreSerializer.SerializeToJsonObject(figure);
        var firstEdge = CoreSerializer.SerializeToJsonObject(first);
        editor.Click(290, 100);
        Assert.That(figure.Segments, Has.Count.EqualTo(2));
        if (drag) Assert.That(((CubicBezierSegment)figure.Segments[1]).ControlPoint1.Value, Is.EqualTo(new BtlPoint(215, 160)));
        var secondState = CoreSerializer.SerializeToJsonObject(figure);
        editor.Click(80, 100);
        Assert.That(figure.IsClosed.Value, Is.True);
        Assert.That(JsonNode.DeepEquals(firstEdge, CoreSerializer.SerializeToJsonObject(first)), Is.True);
        var closedState = CoreSerializer.SerializeToJsonObject(figure);
        Assert.That(editor.Editor.HistoryManager.UndoCount, Is.EqualTo(3));
        editor.Editor.HistoryManager.Undo();
        Assert.That(JsonNode.DeepEquals(secondState, CoreSerializer.SerializeToJsonObject(figure)), Is.True);
        editor.Editor.HistoryManager.Undo();
        Assert.That(JsonNode.DeepEquals(firstState, CoreSerializer.SerializeToJsonObject(figure)), Is.True);
        editor.Editor.HistoryManager.Undo();
        Assert.That(figure.Segments, Is.Empty);
        Assert.That(figure.StartPoint.Value, Is.EqualTo(new BtlPoint(80, 100)));
        editor.Editor.HistoryManager.Redo();
        editor.Editor.HistoryManager.Redo();
        editor.Editor.HistoryManager.Redo();
        Assert.That(JsonNode.DeepEquals(closedState, CoreSerializer.SerializeToJsonObject(figure)), Is.True);
    }

    [AvaloniaTest]
    public async Task Escape_cancels_first_explicit_edge_drag_without_losing_the_start_point()
    {
        var figure = new PathFigure { StartPoint = { Value = new(80, 100) } };
        using var editor = await Fixture.Create(pathFigure: figure);
        editor.Key(Key.P);
        editor.MouseDown(new(180, 160), MouseButton.Left);
        editor.MouseMove(new(215, 160), RawInputModifiers.LeftMouseButton);
        Assert.That(figure.Segments.Single(), Is.TypeOf<CubicBezierSegment>());
        editor.Key(Key.Escape);
        editor.MouseUp(new(215, 160), MouseButton.Left);
        Assert.That(figure.Segments, Is.Empty);
        Assert.That(figure.StartPoint.Value, Is.EqualTo(new BtlPoint(80, 100)));
        Assert.That(editor.Editor.HistoryManager.UndoCount, Is.Zero);
        Assert.That(editor.Editor.HistoryManager.HasPendingOperations, Is.False);
    }

    [AvaloniaTest]
    [TestCase(false)]
    [TestCase(true)]
    public async Task Pen_closing_existing_cubic_applies_outgoing_and_preserves_incoming(bool animatedIncoming)
    {
        var figure = new PathFigure();
        var first = PathEditingOperations.Cubic(new(30, 90), new(40, 140), new(80, 100));
        if (animatedIncoming)
        {
            var animation = new KeyFrameAnimation<BtlPoint>();
            animation.KeyFrames.Add(new KeyFrame<BtlPoint> { Value = { Value = new(35, 85) } });
            first.ControlPoint2.SetKeyFrameAnimation(animation);
        }
        figure.Segments.Add(first);
        figure.Segments.Add(new LineSegment(180, 100));
        figure.Segments.Add(new LineSegment(280, 180));
        using var editor = await Fixture.Create(pathFigure: figure);
        editor.Key(Key.P);
        editor.Click(280, 180);
        editor.Drag(new(240, 120), new(270, 120));
        var before = CoreSerializer.SerializeToJsonObject(figure);
        var incoming = first.ControlPoint2.GetKeyFrameAnimation();
        int history = editor.Editor.HistoryManager.UndoCount;
        editor.Click(80, 100);
        Assert.That(figure.IsClosed.Value, Is.True);
        Assert.That(editor.View.Tool, Is.EqualTo(PathEditorTool.Move));
        Assert.That(figure.Segments[0], Is.SameAs(first));
        Assert.That(first.ControlPoint1.Value, Is.EqualTo(new BtlPoint(270, 120)));
        Assert.That(first.ControlPoint2.Value, Is.EqualTo(new BtlPoint(40, 140)));
        Assert.That(first.ControlPoint2.GetKeyFrameAnimation(), Is.SameAs(incoming));
        Assert.That(first.EndPoint.Value, Is.EqualTo(new BtlPoint(80, 100)));
        Assert.That(editor.Editor.HistoryManager.UndoCount, Is.EqualTo(history + 1));
        var after = CoreSerializer.SerializeToJsonObject(figure);
        editor.Editor.HistoryManager.Undo();
        Assert.That(JsonNode.DeepEquals(before, CoreSerializer.SerializeToJsonObject(figure)), Is.True);
        editor.Editor.HistoryManager.Redo();
        Assert.That(JsonNode.DeepEquals(after, CoreSerializer.SerializeToJsonObject(figure)), Is.True);
    }

    [AvaloniaTest]
    [TestCase("animation")]
    [TestCase("expression")]
    [TestCase("quadratic")]
    [TestCase("last-point-animation")]
    public async Task Pen_rejects_incompatible_implicit_closing_edge_without_losing_outgoing(string kind)
    {
        var figure = new PathFigure();
        var cubic = PathEditingOperations.Cubic(new(30, 90), new(40, 140), new(80, 100));
        figure.Segments.Add(kind == "quadratic" ? new QuadraticBezierSegment(new(40, 140), new(80, 100)) : cubic);
        figure.Segments.Add(new LineSegment(180, 100));
        figure.Segments.Add(new LineSegment(280, 180));
        using var editor = await Fixture.Create(pathFigure: figure);
        editor.Key(Key.P);
        editor.Click(280, 180);
        editor.Drag(new(240, 120), new(270, 120));
        using (editor.Editor.HistoryManager.SuppressRecording())
        {
            if (kind == "expression") cubic.ControlPoint1.Expression = Expression.Create<BtlPoint>("new Point(30, 90)");
            if (kind is "animation" or "last-point-animation")
            {
                var property = kind == "animation" ? cubic.ControlPoint1 : figure.Segments[^1].GetEndPoint();
                var animation = new KeyFrameAnimation<BtlPoint>();
                animation.KeyFrames.Add(new KeyFrame<BtlPoint> { Value = { Value = property.Value } });
                property.SetKeyFrameAnimation(animation);
            }
        }
        editor.View.Refresh();
        HeadlessTestHelpers.Render(3);
        var before = CoreSerializer.SerializeToJsonObject(figure);
        int history = editor.Editor.HistoryManager.UndoCount;
        editor.Click(80, 100);
        Assert.That(JsonNode.DeepEquals(before, CoreSerializer.SerializeToJsonObject(figure)), Is.True);
        Assert.That(editor.View.Tool, Is.EqualTo(PathEditorTool.Pen));
        Assert.That(editor.Editor.HistoryManager.UndoCount, Is.EqualTo(history));
        Assert.That(editor.Editor.HistoryManager.HasPendingOperations, Is.False);
        if (kind == "last-point-animation")
        {
            // Appending from a driven endpoint is protected just like closing it.
            using (editor.Editor.HistoryManager.SuppressRecording())
                figure.Segments[^1].GetEndPoint().SetKeyFrameAnimation(null);
            editor.View.Refresh();
            HeadlessTestHelpers.Render(3);
        }
        editor.Click(220, 160);
        Assert.That(((CubicBezierSegment)figure.Segments[^1]).ControlPoint1.Value, Is.EqualTo(new BtlPoint(270, 120)));
    }

    [AvaloniaTest]
    [TestCase(false, false)]
    [TestCase(true, false)]
    [TestCase(false, true)]
    [TestCase(true, true)]
    public async Task Pen_closes_at_explicit_start_without_changing_the_first_edge(bool curved, bool preview)
    {
        var figure = new PathFigure { StartPoint = { Value = new(80, 100) } };
        var first = new LineSegment(180, 100);
        figure.Segments.Add(first);
        figure.Segments.Add(new LineSegment(280, 180));
        using var editor = await Fixture.Create(pathFigure: figure);
        IPathEditorView view = editor.View;
        if (preview)
        {
            PathEditorView overlay = editor.UsePreviewOverlay();
            overlay.Tool = PathEditorTool.Pen;
            view = overlay;
        }
        else editor.Key(Key.P);
        // Preview matrices are published asynchronously; hit the displayed
        // anchor instead of predicting where its next layout will place it.
        ClickAnchor(figure.Segments[^1]);
        Assert.That(figure.Segments, Has.Count.EqualTo(2));
        Assert.That(view.GetSelectedAnchors().Single().DataContext, Is.SameAs(figure.Segments[^1]));
        if (curved) editor.Drag(Screen(new(240, 120)), Screen(new(270, 120)));
        else Click(new(240, 120));
        Assert.That(figure.Segments, Has.Count.EqualTo(3), "append the endpoint before testing closure");
        var originalEdges = figure.Segments.ToArray();
        var originalFirst = CoreSerializer.SerializeToJsonObject(first);
        int history = editor.Editor.HistoryManager.UndoCount;
        ClickAnchor(first);
        Assert.That(figure.IsClosed.Value, Is.False, "the first segment endpoint is not the start");
        Assert.That(figure.Segments, Is.EqualTo(originalEdges));
        Assert.That(JsonNode.DeepEquals(originalFirst, CoreSerializer.SerializeToJsonObject(first)), Is.True);
        Assert.That(editor.Editor.HistoryManager.UndoCount, Is.EqualTo(history));

        var startMarker = ((Control)view).FindControl<Canvas>("canvas")!.Children.OfType<Border>()
            .Single(b => b.Name == "PathStartPoint");
        editor.ClickControl(startMarker);
        Assert.That(figure.IsClosed.Value, Is.True);
        Assert.That(figure.Segments.Take(originalEdges.Length), Is.EqualTo(originalEdges));
        Assert.That(JsonNode.DeepEquals(originalFirst, CoreSerializer.SerializeToJsonObject(first)), Is.True);
        Assert.That(figure.Segments, Has.Count.EqualTo(originalEdges.Length + (curved ? 1 : 0)));
        if (curved)
        {
            var closing = (CubicBezierSegment)figure.Segments[^1];
            Assert.That(closing.EndPoint.Value, Is.EqualTo(figure.StartPoint.Value));
            Assert.That(closing.ControlPoint1.Value, Is.EqualTo(new BtlPoint(270, 120)));
        }
        Assert.That(editor.Editor.HistoryManager.UndoCount, Is.EqualTo(history + 1));
        editor.Editor.HistoryManager.Undo();
        Assert.That(figure.IsClosed.Value, Is.False);
        Assert.That(figure.Segments, Is.EqualTo(originalEdges));

        Point Screen(BtlPoint p) => view.Matrix.Transform(new Point(p.X, p.Y)) * view.Scale;
        void Click(BtlPoint p) { Point screen = Screen(p); editor.Click(screen.X, screen.Y); }
        void ClickAnchor(PathSegment segment) => editor.ClickControl(Fixture.FindAnchor(view, segment));
    }

    [AvaloniaTest]
    [TestCase(false, false)]
    [TestCase(false, true)]
    [TestCase(true, false)]
    [TestCase(true, true)]
    public async Task Pen_rejects_closure_when_closed_state_has_animation_or_expression(bool explicitStart, bool expression)
    {
        var figure = new PathFigure();
        if (explicitStart) figure.StartPoint.Value = new(80, 100);
        else figure.Segments.Add(new LineSegment(80, 100));
        figure.Segments.Add(new LineSegment(180, 100));
        figure.Segments.Add(new LineSegment(280, 180));
        using var editor = await Fixture.Create(pathFigure: figure);
        editor.Key(Key.P);
        editor.Click(280, 180);
        editor.Drag(new(240, 120), new(270, 120));
        using (editor.Editor.HistoryManager.SuppressRecording())
        {
            if (expression)
            {
                figure.IsClosed.Expression = Expression.Create<bool>("false");
            }
            else
            {
                var animation = new KeyFrameAnimation<bool>();
                animation.KeyFrames.Add(new KeyFrame<bool> { KeyTime = { Value = MediaTime.Zero }, Value = { Value = false } });
                animation.KeyFrames.Add(new KeyFrame<bool> { KeyTime = { Value = MediaTime.FromSeconds(1) }, Value = { Value = true } });
                figure.IsClosed.SetKeyFrameAnimation(animation);
            }
        }
        editor.View.Refresh();
        HeadlessTestHelpers.Render(3);
        var before = CoreSerializer.SerializeToJsonObject(figure);
        int history = editor.Editor.HistoryManager.UndoCount;
        editor.Click(80, 100);
        Assert.That(JsonNode.DeepEquals(before, CoreSerializer.SerializeToJsonObject(figure)), Is.True,
            "reject the entire close operation without touching geometry, keys, expressions, or base values");
        Assert.That(editor.View.Tool, Is.EqualTo(PathEditorTool.Pen));
        Assert.That(editor.Editor.HistoryManager.UndoCount, Is.EqualTo(history));
        Assert.That(editor.Editor.HistoryManager.HasPendingOperations, Is.False);
        editor.Click(220, 160);
        Assert.That(((CubicBezierSegment)figure.Segments[^1]).ControlPoint1.Value, Is.EqualTo(new BtlPoint(270, 120)),
            "a rejected closure must preserve the pending outgoing handle for continuation");
    }

    [AvaloniaTest]
    [TestCase(false, false)]
    [TestCase(false, true)]
    [TestCase(true, false)]
    [TestCase(true, true)]
    public async Task Pen_retains_pending_handle_when_closing_endpoint_is_not_static(bool last, bool expression)
    {
        var figure = new PathFigure { StartPoint = { Value = new(80, 100) } };
        figure.Segments.Add(new LineSegment(180, 100));
        figure.Segments.Add(new LineSegment(280, 180));
        using var editor = await Fixture.Create(pathFigure: figure);
        editor.Key(Key.P);
        editor.Click(280, 180);
        editor.Drag(new(240, 120), new(270, 120));
        var property = last ? figure.Segments[^1].GetEndPoint() : figure.StartPoint;
        using (editor.Editor.HistoryManager.SuppressRecording())
        {
            if (expression)
            {
                property.Expression = Expression.Create<BtlPoint>(last ? "new Point(240, 120)" : "new Point(80, 100)");
            }
            else
            {
                var animation = new KeyFrameAnimation<BtlPoint>();
                animation.KeyFrames.Add(new KeyFrame<BtlPoint> { Value = { Value = property.Value } });
                property.SetKeyFrameAnimation(animation);
            }
        }
        editor.View.Refresh();
        HeadlessTestHelpers.Render(3);
        var before = CoreSerializer.SerializeToJsonObject(figure);
        int history = editor.Editor.HistoryManager.UndoCount;
        editor.Click(80, 100);
        Assert.That(JsonNode.DeepEquals(before, CoreSerializer.SerializeToJsonObject(figure)), Is.True);
        Assert.That(editor.View.Tool, Is.EqualTo(PathEditorTool.Pen));
        Assert.That(editor.Editor.HistoryManager.UndoCount, Is.EqualTo(history));
        Assert.That(editor.Editor.HistoryManager.HasPendingOperations, Is.False);
        using (editor.Editor.HistoryManager.SuppressRecording())
        {
            property.SetKeyFrameAnimation(null);
            property.Expression = null;
        }
        editor.View.Refresh();
        HeadlessTestHelpers.Render(3);
        editor.Click(80, 100);
        Assert.That(figure.IsClosed.Value, Is.True);
        var closing = (CubicBezierSegment)figure.Segments[^1];
        Assert.That(closing.EndPoint.Value, Is.EqualTo(new BtlPoint(80, 100)));
        Assert.That(closing.ControlPoint1.Value, Is.EqualTo(new BtlPoint(270, 120)));
        Assert.That(editor.Editor.HistoryManager.UndoCount, Is.EqualTo(history + 1));
    }

    [AvaloniaTest]
    public async Task Explicit_start_marker_requires_a_live_pen_continuation()
    {
        var figure = new PathFigure { StartPoint = { Value = new(80, 100) } };
        figure.Segments.Add(new LineSegment(180, 100));
        figure.Segments.Add(new LineSegment(280, 180));
        using var editor = await Fixture.Create(pathFigure: figure);
        var marker = editor.View.FindControl<Canvas>("canvas")!.Children.OfType<Border>()
            .Single(b => b.Name == "PathStartPoint");
        editor.Key(Key.P);
        Assert.That(marker.IsVisible, Is.False, "selecting Pen alone cannot offer closure");
        editor.Click(280, 180);
        Assert.That(marker.IsVisible, Is.True);
        editor.Key(Key.V);
        Assert.That(marker.IsVisible, Is.False);
        editor.Key(Key.P);
        Assert.That(marker.IsVisible, Is.False);
        editor.Click(180, 100);
        Assert.That(marker.IsVisible, Is.False);
        editor.Click(280, 180);
        Assert.That(marker.IsVisible, Is.True);
        editor.Key(Key.Delete);
        Assert.That(marker.IsVisible, Is.False, "deleting the continuation endpoint clears the close target");
        editor.MouseMove(new(350, 300));
        Assert.That(marker.IsVisible, Is.False);
    }

    [AvaloniaTest]
    public async Task Player_path_toolbar_stays_in_the_viewport_when_the_frame_is_transformed()
    {
        using var editor = await Fixture.Create();
        var model = editor.Editor.Player;
        model.PathEditor.FigureContext.Value = editor.Model.FigureContext.Value;
        var player = new PlayerView { DataContext = model };
        editor.Window.Content = player;
        HeadlessTestHelpers.Render(5);
        try
        {
            var bar = player.GetVisualDescendants().OfType<Border>()
                .Single(b => b.Child is StackPanel { Name: "PathTools" });
            var tools = (StackPanel)bar.Child!;
            var pathView = player.FindControl<PathEditorView>("pathEditorView")!;
            Point before = bar.TranslatePoint(default, editor.Window)!.Value;
            Point beforeEnd = bar.TranslatePoint(new Point(bar.Bounds.Width, bar.Bounds.Height), editor.Window)!.Value;
            model.FrameMatrix.Value = Beutl.Graphics.Matrix.CreateScale(2, 2) * Beutl.Graphics.Matrix.CreateTranslation(150, -80);
            HeadlessTestHelpers.Render(5);
            Assert.That(bar.TranslatePoint(default, editor.Window), Is.EqualTo(before));
            Assert.That(bar.TranslatePoint(new Point(bar.Bounds.Width, bar.Bounds.Height), editor.Window), Is.EqualTo(beforeEnd));
            editor.ClickControl(tools.Children.OfType<RadioButton>().ElementAt(1));
            Assert.That(pathView.Tool, Is.EqualTo(PathEditorTool.Pen));
            editor.Window.Width = 820;
            HeadlessTestHelpers.Render(3);
            var position = bar.TranslatePoint(default, editor.Window)!.Value;
            Assert.That(position.X, Is.GreaterThanOrEqualTo(0));
            Assert.That(position.X + bar.Bounds.Width, Is.LessThanOrEqualTo(editor.Window.Bounds.Width));
            model.PathEditor.FigureContext.Value = null;
            HeadlessTestHelpers.Render(3);
            Assert.That(bar.IsEffectivelyVisible, Is.False);
        }
        finally { player.DataContext = null; model.PathEditor.FigureContext.Value = null; }
    }

    [AvaloniaTest]
    public async Task Hover_culls_distant_beziers_before_subdivision_at_high_zoom()
    {
        using var editor = await Fixture.Create(empty: true);
        int evaluations = 0;
        const int count = 12;
        using (editor.Editor.HistoryManager.SuppressRecording())
        {
            editor.Figure.StartPoint.Value = new(10000, 10000);
            for (int i = 0; i < count; i++)
            {
                float x = 10000 + i * 400;
                var curve = PathEditingOperations.Cubic(new(x, 10400), new(x + 400, 10400), new(x + 400, 10000));
                curve.ControlPoint1.Expression = new CountingPointExpression(new(x, 10400), () => evaluations++);
                editor.Figure.Segments.Add(curve);
            }
        }
        editor.View.Matrix = Matrix.CreateScale(64, 64);
        HeadlessTestHelpers.Render(3);
        evaluations = 0;
        editor.MouseMove(new(100, 100));
        Assert.That(evaluations, Is.LessThanOrEqualTo(count * 4), "far edges must not be adaptively evaluated");
        Assert.DoesNotThrow(() => CoreSerializer.Visit(editor.Editor.Scene, _ => false));
    }

    private sealed class CountingPointExpression(BtlPoint value, Action evaluated) : IExpression<BtlPoint>
    {
        public string ExpressionString => "distant point";

        public BtlPoint Evaluate(ExpressionContext context)
        {
            evaluated();
            return value;
        }

        public bool Validate(out string? error)
        {
            error = null;
            return true;
        }
    }

    [AvaloniaTest]
    public async Task Pen_inserts_on_edge_without_changing_existing_shape()
    {
        using var editor = await Fixture.Create();
        editor.Key(Key.P);
        editor.Click(130, 100);
        Assert.That(editor.Figure.Segments, Has.Count.EqualTo(4));
        Assert.That(editor.Figure.Segments[1].GetEndPoint().Value, Is.EqualTo(new BtlPoint(130, 100)));
        Assert.That(editor.Figure.Segments[2].GetEndPoint().Value, Is.EqualTo(new BtlPoint(180, 100)));
        editor.Editor.HistoryManager.Undo();
        Assert.That(editor.Figure.Segments, Has.Count.EqualTo(3));
    }

    [AvaloniaTest]
    [TestCase("arc")]
    [TestCase("closing-edge")]
    [TestCase("unrelated-animation")]
    [TestCase("zero-weight-conic")]
    [TestCase("long-edge")]
    public async Task Pen_inserts_on_every_visible_static_edge_and_undo_restores_it(string kind)
    {
        using var editor = await Fixture.Create(empty: true);
        Point click = new(180, 100);
        using (editor.Editor.HistoryManager.SuppressRecording())
        {
            editor.Figure.StartPoint.Value = new(80, 100);
            switch (kind)
            {
                case "arc":
                    editor.Figure.Segments.Add(new ArcSegment
                    {
                        Radius = { Value = new(100, 80) },
                        Point = { Value = new(280, 100) }
                    });
                    click = new(180, 20);
                    break;
                case "closing-edge":
                    editor.Figure.IsClosed.Value = true;
                    editor.Figure.Segments.Add(new LineSegment(280, 100));
                    editor.Figure.Segments.Add(new LineSegment(280, 260));
                    click = new(180, 180);
                    break;
                case "zero-weight-conic":
                    editor.Figure.Segments.Add(new ConicSegment(new(180, 20), new(280, 100), 0));
                    break;
                case "long-edge":
                    editor.Figure.Segments.Add(new LineSegment(100080, 100));
                    click = new(120, 100);
                    break;
                default:
                    editor.Figure.Segments.Add(new LineSegment(280, 100));
                    var animated = new LineSegment(280, 260);
                    var animation = new KeyFrameAnimation<BtlPoint>();
                    animation.KeyFrames.Add(new KeyFrame<BtlPoint> { Value = { Value = new(280, 260) } });
                    animated.GetEndPoint().SetKeyFrameAnimation(animation);
                    editor.Figure.Segments.Add(animated);
                    break;
            }
        }
        HeadlessTestHelpers.Render(3);
        var original = editor.Figure.Segments.ToArray();
        editor.Key(Key.P);
        editor.Click(click.X, click.Y);
        Assert.That(editor.Figure.Segments, Has.Count.EqualTo(original.Length + 1));
        var inserted = editor.Model.SelectedOperation.Value!;
        Assert.That(editor.Figure.Segments.IndexOf(inserted), Is.EqualTo(kind == "closing-edge" ? original.Length : 0),
            "the point must split the clicked edge, not append an unrelated edge");
        BtlPoint point = inserted.GetEndPoint().Value;
        Assert.That(point.X, Is.EqualTo(click.X).Within(.1));
        Assert.That(point.Y, Is.EqualTo(click.Y).Within(.1));
        Assert.That(editor.Editor.HistoryManager.UndoCount, Is.EqualTo(1));
        editor.Editor.HistoryManager.Undo();
        Assert.That(editor.Figure.Segments, Is.EqualTo(original));
        editor.Editor.HistoryManager.Redo();
        Assert.That(editor.Figure.Segments, Has.Count.EqualTo(original.Length + 1));
    }

    [AvaloniaTest]
    [TestCase("cubic")]
    [TestCase("quadratic")]
    [TestCase("conic")]
    public async Task Pen_inserts_at_the_cursor_on_a_straight_curve_with_uneven_parameter_speed(string kind)
    {
        using var editor = await Fixture.Create(empty: true);
        BtlPoint start = new(80, 100), end = new(280, 100);
        PathSegment curve = kind switch
        {
            "quadratic" => new QuadraticBezierSegment(start, end),
            "conic" => new ConicSegment(start, end, .25f),
            _ => PathEditingOperations.Cubic(start, end, end)
        };
        using (editor.Editor.HistoryManager.SuppressRecording())
        {
            editor.Figure.StartPoint.Value = start;
            editor.Figure.Segments.Add(curve);
        }
        HeadlessTestHelpers.Render(3);
        editor.Key(Key.P);
        editor.Click(130, 100);
        Assert.That(editor.Figure.Segments, Has.Count.EqualTo(2));
        Assert.That(editor.Figure.Segments[1], Is.SameAs(curve));
        Assert.That(editor.Figure.Segments[0].GetEndPoint().Value.X, Is.EqualTo(130).Within(.5));
        Assert.That(editor.Figure.Segments[0].GetEndPoint().Value.Y, Is.EqualTo(100).Within(.001));
    }

    [AvaloniaTest]
    public async Task Pen_inserts_on_a_zoomed_bezier_between_hit_test_samples()
    {
        using var editor = await Fixture.Create(empty: true);
        var curve = PathEditingOperations.Cubic(new(0, 2000), new(2000, 2000), new(2000, 0));
        using (editor.Editor.HistoryManager.SuppressRecording())
        {
            editor.Figure.StartPoint.Value = default;
            editor.Figure.Segments.Add(curve);
        }
        BtlPoint point = PathEditingOperations.Evaluate(default, curve, 32.5f / 64, new CompositionContext(MediaTime.Zero) { Fonts = TestShell.FontManager });
        editor.View.Matrix = Matrix.CreateScale(64, 64) * Matrix.CreateTranslation(180 - point.X * 64, 100 - point.Y * 64);
        HeadlessTestHelpers.Render(3);
        editor.Key(Key.P);
        editor.Click(180, 100);
        Assert.That(editor.Figure.Segments, Has.Count.EqualTo(2));
        Assert.That(editor.Figure.Segments[1], Is.SameAs(curve), "split the curve instead of extending the path");
        var inserted = editor.Figure.Segments[0].GetEndPoint().Value;
        Assert.That(inserted.X, Is.EqualTo(point.X).Within(.01));
        Assert.That(inserted.Y, Is.EqualTo(point.Y).Within(.01));
        Assert.That(editor.Editor.HistoryManager.UndoCount, Is.EqualTo(1));
        editor.Editor.HistoryManager.Undo();
        Assert.That(editor.Figure.Segments, Is.EqualTo(new[] { curve }));
    }

    [AvaloniaTest]
    public async Task Bend_and_alt_handle_drag_preserve_the_opposite_handle()
    {
        using var editor = await Fixture.Create();
        editor.Key(Key.B);
        editor.Click(180, 100);
        var incoming = (CubicBezierSegment)editor.Figure.Segments[1];
        var outgoing = (CubicBezierSegment)editor.Figure.Segments[2];
        Assert.That(incoming.ControlPoint2.Value, Is.Not.EqualTo(new BtlPoint(180, 100)));
        BtlPoint original = outgoing.ControlPoint1.Value;
        BtlPoint point = incoming.ControlPoint2.Value;
        editor.Key(Key.V);
        editor.Drag(new(point.X, point.Y), new(point.X, point.Y - 30), RawInputModifiers.Alt);
        Assert.That(outgoing.ControlPoint1.Value, Is.EqualTo(original));
        editor.Drag(new(point.X, point.Y - 30), new(point.X - 15, point.Y - 35));
        Assert.That(outgoing.ControlPoint1.Value, Is.Not.EqualTo(original));
        Assert.That(editor.Model.Symmetry.Value, Is.True);
    }

    [AvaloniaTest]
    public async Task Preview_overlay_uses_the_same_selection_nudge_and_pan_operations()
    {
        using var editor = await Fixture.Create();
        var model = editor.Editor.Player.PathEditor;
        model.FigureContext.Value = editor.Model.FigureContext.Value;
        var overlay = new PathEditorView { DataContext = model };
        Vector pan = default;
        overlay.PanViewport = delta => pan += delta;
        editor.Window.Content = overlay;
        HeadlessTestHelpers.Render(3);
        var canvas = overlay.FindControl<Canvas>("canvas")!;
        Thumb thumb = canvas.Children.OfType<Thumb>().Single(t => ReferenceEquals(t.DataContext, editor.Figure.Segments[0]));
        editor.ClickControl(thumb);
        Assert.That(overlay.GetSelectedAnchors(), Has.Length.EqualTo(1));
        editor.Window.KeyPress(Key.Right, RawInputModifiers.Shift, PhysicalKey.ArrowRight, null);
        editor.Window.KeyRelease(Key.Right, RawInputModifiers.Shift, PhysicalKey.ArrowRight, null);
        Assert.That(editor.Figure.Segments[0].GetEndPoint().Value, Is.EqualTo(new BtlPoint(90, 100)));
        editor.MouseDown(new(350, 280), MouseButton.Middle);
        editor.MouseMove(new(370, 300), RawInputModifiers.MiddleMouseButton);
        editor.MouseUp(new(370, 300), MouseButton.Middle);
        Assert.That(pan, Is.EqualTo(new Vector(20, 20)));
        overlay.DataContext = null;
        model.FigureContext.Value = null;
    }

    [AvaloniaTest]
    public async Task Selecting_a_segment_from_properties_updates_canvas_and_keyboard_selection()
    {
        using var editor = await Fixture.Create();
        editor.Click(80, 100);
        editor.Model.SelectedOperation.Value = editor.Figure.Segments[2];
        HeadlessTestHelpers.Render(3);
        Assert.That(editor.Selected, Is.EqualTo(new[] { editor.Figure.Segments[2] }));
        editor.Key(Key.Right);
        Assert.That(editor.Figure.Segments[0].GetEndPoint().Value, Is.EqualTo(new BtlPoint(80, 100)));
        Assert.That(editor.Figure.Segments[2].GetEndPoint().Value, Is.EqualTo(new BtlPoint(281, 180)));
    }

    [AvaloniaTest]
    public async Task Point_drag_respects_a_rotated_and_zoomed_canvas()
    {
        using var editor = await Fixture.Create();
        editor.View.Matrix = Matrix.CreateRotation(.2) * Matrix.CreateScale(1.5, 1.5) * Matrix.CreateTranslation(20, 30);
        HeadlessTestHelpers.Render(3);
        Point start = editor.View.Matrix.Transform(new Point(80, 100));
        Point end = editor.View.Matrix.Transform(new Point(95, 110));
        editor.Drag(start, end);
        Assert.That(editor.Figure.Segments[0].GetEndPoint().Value, Is.EqualTo(new BtlPoint(95, 110)));
        Assert.That(editor.Editor.HistoryManager.UndoCount, Is.EqualTo(1));
    }

    [AvaloniaTest]
    public async Task Animated_nudge_changes_the_current_keyframe_and_undo_restores_it()
    {
        using var editor = await Fixture.Create();
        var first = new KeyFrame<BtlPoint> { KeyTime = { Value = MediaTime.Zero }, Value = { Value = new(80, 100) } };
        var second = new KeyFrame<BtlPoint> { KeyTime = { Value = MediaTime.FromSeconds(1) }, Value = { Value = new(110, 130) } };
        var animation = new KeyFrameAnimation<BtlPoint> { UseGlobalClock = { Value = true } };
        animation.KeyFrames.Add(first);
        animation.KeyFrames.Add(second);
        using (editor.Editor.HistoryManager.SuppressRecording())
            editor.Figure.Segments[0].GetEndPoint().SetKeyFrameAnimation(animation);
        HeadlessTestHelpers.Render(3);
        editor.Click(80, 100);
        editor.Key(Key.Right, RawInputModifiers.Shift);
        Assert.That(first.Value.Value, Is.EqualTo(new BtlPoint(90, 100)));
        Assert.That(second.Value.Value, Is.EqualTo(new BtlPoint(110, 130)));
        Assert.That(editor.Figure.Segments[0].GetEndPoint().GetKeyFrameAnimation(), Is.SameAs(animation));
        editor.Editor.HistoryManager.Undo();
        Assert.That(first.Value.Value, Is.EqualTo(new BtlPoint(80, 100)));
    }

    [AvaloniaTest]
    [TestCase(0)]
    [TestCase(1)]
    [TestCase(2)]
    public async Task Single_keyframe_control_allows_insertion_on_each_segment(int index)
    {
        var figure = new PathFigure { IsClosed = { Value = true } };
        figure.Segments.Add(PathEditingOperations.Cubic(new(589.81f, 56.57f), new(392.78f, 134.8f), new(276.76f, 115.35f)));
        figure.Segments.Add(PathEditingOperations.Cubic(new(191.89f, 101.12f), new(130.91277f, -95.69183f), new(208.2f, -133.51f)));
        var third = PathEditingOperations.Cubic(new(323.6624f, -190.00803f), new(437.95f, -115.68f), new(580.59f, -33.32f));
        var singleKey = new KeyFrameAnimation<BtlPoint>();
        singleKey.KeyFrames.Add(new KeyFrame<BtlPoint>
        {
            Value = { Value = new(571.368f, -123.206566f) },
            KeyTime = { Value = MediaTime.Zero },
            Easing = { Value = new SplineEasing(0, 0, 1, 1) }
        });
        third.ControlPoint2.SetKeyFrameAnimation(singleKey);
        figure.Segments.Add(third);
        using var editor = await Fixture.Create(pathFigure: figure);
        editor.Window.Width = 900;
        editor.Window.Height = 600;
        editor.View.Matrix = Matrix.CreateScale(1.2, 1.2) * Matrix.CreateTranslation(-100, 250);
        editor.View.Refresh();
        HeadlessTestHelpers.Render(3);
        var context = new CompositionContext(MediaTime.Zero) { Fonts = TestShell.FontManager };
        var original = (CubicBezierSegment)figure.Segments[index];
        BtlPoint start = PathEditingOperations.Start(figure, index, context);
        BtlPoint[] expected = Enumerable.Range(0, 101)
            .Select(i => PathEditingOperations.Evaluate(start, original, i / 100f, context)).ToArray();
        var baseCurve = BaseCurve(original);
        BtlPoint[] expectedBase = Enumerable.Range(0, 101)
            .Select(i => PathEditingOperations.Evaluate(start, baseCurve, i / 100f, context)).ToArray();
        var animation = ((CubicBezierSegment)figure.Segments[2]).ControlPoint2.GetKeyFrameAnimation()!;
        var key = (KeyFrame<BtlPoint>)((KeyFrameAnimation<BtlPoint>)animation).KeyFrames.Single();
        var keyId = key.Id.Value;
        var easing = key.Easing.Value;
        var before = CoreSerializer.SerializeToJsonObject(figure);
        Point click = editor.View.Matrix.Transform(new Point(expected[50].X, expected[50].Y));
        editor.Key(Key.P);
        editor.Click(click.X, click.Y);
        Assert.That(figure.Segments, Has.Count.EqualTo(4), "the keyed segment must not silently reject insertion");
        var inserted = figure.Segments[index];
        Assert.That(editor.Model.SelectedOperation.Value, Is.SameAs(inserted));
        Assert.That(figure.Segments[index + 1], Is.SameAs(original));
        if (index == 2) Assert.That(original.ControlPoint2.GetKeyFrameAnimation(), Is.SameAs(animation));
        Assert.That(key.Id.Value, Is.EqualTo(keyId));
        Assert.That(key.Easing.Value, Is.SameAs(easing));
        Assert.That(key.KeyTime.Value, Is.EqualTo(MediaTime.Zero));
        var animatedProperties = figure.Segments.SelectMany(s => PathEditorHelper.GetControlPointProperties(s).Append(s.GetEndPoint()))
            .Select(p => p.GetKeyFrameAnimation()).OfType<KeyFrameAnimation<BtlPoint>>().ToArray();
        Assert.That(animatedProperties.Select(a => a.Id.Value).Distinct().Count(), Is.EqualTo(animatedProperties.Length));
        Assert.That(animatedProperties.SelectMany(a => a.KeyFrames).Select(k => k.Id.Value).Distinct().Count(), Is.EqualTo(animatedProperties.Length));
        if (index == 2)
        {
            Assert.That(animatedProperties, Has.Length.EqualTo(4));
            var derived = ((KeyFrameAnimation<BtlPoint>)inserted.GetEndPoint().GetKeyFrameAnimation()!).KeyFrames[0];
            Assert.That(derived.Easing.Value, Is.Not.SameAs(easing));
            Assert.That(derived.KeyTime.Value, Is.EqualTo(key.KeyTime.Value));
        }
        var leftBase = BaseCurve((CubicBezierSegment)inserted);
        var rightBase = BaseCurve(original);
        for (int i = 0; i <= 100; i++)
        {
            float t = i / 100f;
            var actual = t <= .5f ? PathEditingOperations.Evaluate(start, leftBase, t * 2, context)
                : PathEditingOperations.Evaluate(leftBase.EndPoint.Value, rightBase, (t - .5f) * 2, context);
            Assert.That(((Beutl.Graphics.Vector)(actual - expectedBase[i])).Length, Is.LessThan(.02), "base values must not be replaced with keyframe values");
        }
        foreach (var time in new[] { -1, 0, 1, 5 })
        {
            context = new CompositionContext(MediaTime.FromSeconds(time)) { Fonts = TestShell.FontManager };
            for (int i = 0; i <= 100; i++)
            {
                float t = i / 100f;
                var actual = t <= .5f ? PathEditingOperations.Evaluate(start, inserted, t * 2, context)
                    : PathEditingOperations.Evaluate(inserted.GetEndPoint().Evaluate(context), original, (t - .5f) * 2, context);
                Assert.That(((Beutl.Graphics.Vector)(actual - expected[i])).Length, Is.LessThan(.02));
            }
        }
        var after = CoreSerializer.SerializeToJsonObject(figure);
        var restored = (PathFigure)CoreSerializer.DeserializeFromJsonObject(after, typeof(PathFigure));
        Assert.That(JsonNode.DeepEquals(CoreSerializer.SerializeToJsonObject(restored), after), Is.True);
        Assert.That(editor.Editor.HistoryManager.UndoCount, Is.EqualTo(1));
        editor.Editor.HistoryManager.Undo();
        Assert.That(JsonNode.DeepEquals(CoreSerializer.SerializeToJsonObject(figure), before), Is.True);
        editor.Editor.HistoryManager.Redo();
        Assert.That(JsonNode.DeepEquals(CoreSerializer.SerializeToJsonObject(figure), after), Is.True);
        if (index == 2)
        {
            editor.View.Refresh();
            HeadlessTestHelpers.Render(3);
            BtlPoint again = PathEditingOperations.Evaluate(start, inserted, .5f, context);
            Point nextClick = editor.View.Matrix.Transform(new Point(again.X, again.Y));
            editor.Click(nextClick.X, nextClick.Y);
            Assert.That(figure.Segments, Has.Count.EqualTo(5), "a derived keyed segment must remain splittable");
            editor.Editor.HistoryManager.Undo();
            Assert.That(JsonNode.DeepEquals(CoreSerializer.SerializeToJsonObject(figure), after), Is.True);
        }

        static CubicBezierSegment BaseCurve(CubicBezierSegment curve) => PathEditingOperations.Cubic(
            curve.ControlPoint1.Value, curve.ControlPoint2.Value, curve.EndPoint.Value);
    }

    [AvaloniaTest]
    public async Task Pen_on_a_time_varying_edge_does_not_append_an_unrelated_point()
    {
        using var editor = await Fixture.Create();
        var animation = new KeyFrameAnimation<BtlPoint>();
        animation.KeyFrames.Add(new KeyFrame<BtlPoint> { KeyTime = { Value = MediaTime.Zero }, Value = { Value = new(180, 100) } });
        animation.KeyFrames.Add(new KeyFrame<BtlPoint> { KeyTime = { Value = MediaTime.FromSeconds(1) }, Value = { Value = new(200, 120) } });
        using (editor.Editor.HistoryManager.SuppressRecording())
            editor.Figure.Segments[1].GetEndPoint().SetKeyFrameAnimation(animation);
        editor.Key(Key.P);
        editor.Click(130, 100);
        Assert.That(editor.Figure.Segments, Has.Count.EqualTo(3));
        Assert.That(editor.Figure.Segments[1].GetEndPoint().GetKeyFrameAnimation(), Is.SameAs(animation));
        Assert.That(editor.Editor.HistoryManager.UndoCount, Is.Zero);
    }

    [AvaloniaTest]
    public async Task Escape_cancels_a_point_drag_or_unfinished_pen_gesture()
    {
        using var editor = await Fixture.Create();
        editor.MouseDown(new(80, 100), MouseButton.Left);
        editor.MouseMove(new(110, 120), RawInputModifiers.LeftMouseButton);
        editor.Key(Key.Escape);
        editor.MouseUp(new(110, 120), MouseButton.Left);
        Assert.That(editor.Figure.Segments[0].GetEndPoint().Value, Is.EqualTo(new BtlPoint(80, 100)));
        Assert.That(editor.Editor.HistoryManager.UndoCount, Is.Zero);
        Assert.That(editor.View.SkipUpdatePosition, Is.False);
        editor.Key(Key.P);
        editor.MouseDown(new(350, 220), MouseButton.Left);
        editor.MouseMove(new(370, 230), RawInputModifiers.LeftMouseButton);
