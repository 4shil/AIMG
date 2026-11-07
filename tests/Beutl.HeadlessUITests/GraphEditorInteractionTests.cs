using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.NUnit;
using Avalonia.Input;
using Beutl.Animation;
using Beutl.Animation.Easings;
using Beutl.Configuration;
using Beutl.Editor.Components.GraphEditorTab.ViewModels;
using Beutl.Editor.Components.GraphEditorTab.Views;
using Beutl.Editor.Components.Helpers;
using Beutl.Testing.Headless;
using Beutl.ViewModels;
using GraphScope = Beutl.HeadlessUITests.GraphEditorContextMenuTests.GraphScope;

namespace Beutl.HeadlessUITests;

[TestFixture]
public class GraphEditorInteractionTests
{
    [AvaloniaTest]
    public async Task Fit_selection_shows_a_key_at_the_end_at_the_left_margin_on_a_wide_view()
    {
        using var graph = await GraphScope.CreateAsync(elementStart: MediaTime.FromSeconds(20));
        graph.Model.Scene.Duration.Value = MediaTime.FromSeconds(22);
        graph.Second.KeyTime.Value = MediaTime.FromSeconds(2);
        graph.Model.SelectedView.Value!.SetSelection([graph.Second]);
        graph.Window.Width = 1660;
        HeadlessTestHelpers.Render();

        var scroll = graph.View.FindControl<ScrollViewer>("scroll")!;
        graph.View.Focus();
        graph.PressKey(Key.F, RawInputModifiers.Shift);

        double left = scroll.TranslatePoint(default, graph.Window)!.Value.X;
        HeadlessCapture.SaveIfRequested(graph.View, nameof(GraphEditorInteractionTests), "fit-selection-wide");
        Assert.That(graph.Position(graph.Second).X - left, Is.EqualTo(32).Within(0.5));
    }

    [AvaloniaTest]
    [TestCase(RawInputModifiers.None, false)]
    [TestCase(RawInputModifiers.Alt, false)]
    [TestCase(RawInputModifiers.None, true)]
    [TestCase(RawInputModifiers.Alt, true)]
    public async Task Command_shift_a_clears_selection_without_editing_keys(RawInputModifiers extra, bool speedGraph)
    {
        using var graph = await GraphScope.CreateAsync(separateHandles: true, selectAll: false);
        graph.Model.IsSpeedGraph.Value = speedGraph;
        HeadlessTestHelpers.Render(3);
        int undo = graph.Model.HistoryManager.UndoCount;
        MediaTime playhead = graph.Model.CurrentTime.Value;
        graph.View.Focus();
        var command = OperatingSystem.IsMacOS() ? RawInputModifiers.Meta : RawInputModifiers.Control;
        graph.PressKey(Key.A, command | extra);
        Assert.That(Selected(graph), Is.EquivalentTo(new[] { graph.First, graph.Second }));
        graph.PressKey(Key.A, command | extra | RawInputModifiers.Shift);
        Assert.That(Selected(graph), Is.Empty);
        Assert.That(graph.Model.SelectedView.Value!.SelectionCount.Value, Is.Zero);
        graph.PressKey(Key.A, command | extra);
        Assert.That(Selected(graph), Has.Length.EqualTo(2));
        Assert.That(graph.Model.HistoryManager.UndoCount, Is.EqualTo(undo));
        Assert.That(graph.Model.CurrentTime.Value, Is.EqualTo(playhead));
        Assert.That(graph.First.KeyTime.Value.ToSeconds(), Is.EqualTo(0.5));
        Assert.That(graph.Second.KeyTime.Value.ToSeconds(), Is.EqualTo(1.5));
    }

    [AvaloniaTest]
    [TestCase(KeyModifiers.Control, false)]
    [TestCase(KeyModifiers.Meta, false)]
    [TestCase(KeyModifiers.Control, true)]
    [TestCase(KeyModifiers.Meta, true)]
    public async Task Command_drag_selects_without_panning_or_seeking(KeyModifiers command, bool speedGraph)
    {
        using var graph = await GraphScope.CreateAsync(separateHandles: true, selectAll: false);
        using var commandModifier = CommandModifierScope.Use(command);
        graph.Model.IsSpeedGraph.Value = speedGraph;
        graph.Model.Seek(MediaTime.FromSeconds(0.2));
        HeadlessTestHelpers.Render(3);
        graph.Click(graph.Position(graph.First));
        Assert.That(Selected(graph), Is.EqualTo(new[] { graph.First }));
        graph.Click(graph.Position(graph.Second), RawInputModifiers.Shift);
        Assert.That(Selected(graph), Is.EquivalentTo(new[] { graph.First, graph.Second }));
        graph.Click(graph.Position(graph.First), RawInputModifiers.Shift);
        Assert.That(Selected(graph), Is.EqualTo(new[] { graph.Second }));
        graph.Click(new Point(500, 220));
        Assert.That(Selected(graph), Is.Empty);

        var scroll = graph.View.FindControl<ScrollViewer>("scroll")!;
        Vector offset = scroll.Offset;
        MediaTime currentTime = graph.Model.CurrentTime.Value;
        int undo = graph.Model.HistoryManager.UndoCount;
        Point first = graph.Position(graph.First), second = graph.Position(graph.Second);
        graph.Drag(new Point(first.X - 15, Math.Min(first.Y, second.Y) - 15),
            new Point(second.X + 15, Math.Max(first.Y, second.Y) + 15), GraphScope.CommandModifier);
        Assert.That(Selected(graph), Is.EquivalentTo(new[] { graph.First, graph.Second }));

        // Start inside the existing transform box, away from its handles.
        graph.Drag(second + new Vector(-12, 12), second + new Vector(12, -12), GraphScope.CommandModifier);
        Assert.That(Selected(graph), Is.EqualTo(new[] { graph.Second }));
        // Press above the lower key, inside the plot rather than its horizontal scrollbar.
        graph.Drag(first + new Vector(12, -12), first + new Vector(-12, 12), GraphScope.CommandModifier | RawInputModifiers.Shift);
        Assert.Multiple(() =>
        {
            Assert.That(Selected(graph), Is.EquivalentTo(new[] { graph.First, graph.Second }));
            Assert.That(scroll.Offset, Is.EqualTo(offset));
            Assert.That(graph.Model.CurrentTime.Value, Is.EqualTo(currentTime));
            Assert.That(graph.Model.HistoryManager.UndoCount, Is.EqualTo(undo));
            Assert.That(graph.First.KeyTime.Value, Is.EqualTo(MediaTime.FromSeconds(0.5)));
            Assert.That(graph.Second.KeyTime.Value, Is.EqualTo(MediaTime.FromSeconds(1.5)));
        });
    }

    [AvaloniaTest]
    [TestCase(false, 0, 1f)]
    [TestCase(true, 0, 1f)]
    [TestCase(false, 75, 1.5f)]
    [TestCase(true, 75, 1.5f)]
    public async Task Plain_background_drag_seeks_without_scrolling_or_editing_keys(bool speedGraph, double offsetX, float scale)
    {
        using var graph = await GraphScope.CreateAsync(separateHandles: true);
        graph.Second.Easing.Value = new SplineEasing(0.25f, 0, 0.75f, 0.75f);
        graph.Model.Element!.Start.Value = MediaTime.FromSeconds(0.2);
        graph.Model.HistoryManager.Commit();
        graph.Model.IsSpeedGraph.Value = speedGraph;
        graph.Model.Options.Value = graph.Model.Options.Value with { Scale = scale };
        HeadlessTestHelpers.Render(3);
        graph.Model.ScrollOffset.Value = graph.Model.ScrollOffset.Value.WithX(offsetX);
        HeadlessTestHelpers.Render();
        var scroll = graph.View.FindControl<ScrollViewer>("scroll")!;
        var panel = graph.View.FindControl<Panel>("graphPanel")!;
        Vector offset = scroll.Offset;
        int undo = graph.Model.HistoryManager.UndoCount;
        MediaTime sceneStart = graph.Model.Scene.Start.Value, duration = graph.Model.Scene.Duration.Value;
        var channel = graph.Model.SelectedView.Value!;
        Point first = graph.View.GetKeyPoint(channel.KeyFrames.Single(x => x.Model == graph.First));
        Point second = graph.View.GetKeyPoint(channel.KeyFrames.Single(x => x.Model == graph.Second));
        Point start = panel.TranslatePoint(new Point(MediaTime.FromSeconds(1).TimeToPixel(scale),
            (first.Y + 2 * second.Y) / 3), graph.Window)!.Value;
        Point end = start + new Vector(-MediaTime.FromSeconds(0.2).TimeToPixel(scale), -20);
        graph.HitTest(start);
        graph.Window.MouseDown(start, MouseButton.Left);
        Assert.That(graph.Model.CurrentTime.Value, Is.EqualTo(MediaTime.FromSeconds(1)),
            "Pressing the plot seeks to global time, including scroll and zoom, without subtracting the element start.");
        graph.Window.MouseMove(end, RawInputModifiers.LeftMouseButton);
        Assert.That(graph.Model.CurrentTime.Value, Is.EqualTo(MediaTime.FromSeconds(0.8)));
        graph.Window.MouseUp(end, MouseButton.Left);
        graph.Window.MouseMove(end + new Vector(40, -10));
        HeadlessTestHelpers.Render();
        Assert.Multiple(() =>
        {
            Assert.That(scroll.Offset, Is.EqualTo(offset));
            Assert.That(Selected(graph), Is.EquivalentTo(new[] { graph.First, graph.Second }));
            Assert.That(graph.First.KeyTime.Value, Is.EqualTo(MediaTime.FromSeconds(0.5)));
            Assert.That(graph.Second.KeyTime.Value, Is.EqualTo(MediaTime.FromSeconds(1.5)));
            Assert.That(graph.First.Value.Value, Is.EqualTo(100));
            Assert.That(graph.Second.Value.Value, Is.EqualTo(500));
            Assert.That(graph.Model.CurrentTime.Value, Is.EqualTo(MediaTime.FromSeconds(0.8)), "Hovering after release must not continue seeking.");
            Assert.That(graph.Model.Scene.Start.Value, Is.EqualTo(sceneStart));
            Assert.That(graph.Model.Scene.Duration.Value, Is.EqualTo(duration));
            Assert.That(graph.Model.HistoryManager.UndoCount, Is.EqualTo(undo));
            Assert.That(graph.View.FindControl<GraphEditorSelectionAdorner>("SelectionAdorner")!.Marquee, Is.Null);
        });

        graph.Window.MouseDown(start, MouseButton.Left);
        Point beforeZero = panel.TranslatePoint(new Point(-10, first.Y), graph.Window)!.Value;
        graph.Window.MouseMove(beforeZero, RawInputModifiers.LeftMouseButton);
        Assert.That(graph.Model.CurrentTime.Value, Is.EqualTo(MediaTime.Zero));
        graph.PressKey(Key.Escape);
        graph.Window.MouseMove(end, RawInputModifiers.LeftMouseButton);
        graph.Window.MouseUp(end, MouseButton.Left);
        Assert.That(graph.Model.CurrentTime.Value, Is.EqualTo(MediaTime.Zero), "Escape must end the seek gesture.");
    }

    [AvaloniaTest]
    public async Task Selected_keys_move_together_clamp_as_a_group_and_undo_once()
    {
        using var graph = await GraphScope.CreateAsync(separateHandles: true, selectAll: false);
        graph.Click(graph.Position(graph.First));
        graph.Click(graph.Position(graph.Second), RawInputModifiers.Shift);
        int undo = graph.Model.HistoryManager.UndoCount;
        Point start = graph.Position(graph.First);
        graph.Drag(start, start + new Vector(30, -20));
        Assert.Multiple(() =>
        {
            Assert.That(graph.First.KeyTime.Value.ToSeconds(), Is.EqualTo(0.7).Within(0.00001));
            Assert.That(graph.Second.KeyTime.Value.ToSeconds(), Is.EqualTo(1.7).Within(0.00001));
            Assert.That(graph.First.Value.Value, Is.EqualTo(140).Within(0.001));
            Assert.That(graph.Second.Value.Value, Is.EqualTo(540).Within(0.001));
            Assert.That(graph.Model.HistoryManager.UndoCount, Is.EqualTo(undo + 1));
        });
        Assert.That(graph.Model.HistoryManager.Undo(), Is.True);
        HeadlessTestHelpers.Render();
        Assert.That(graph.First.Value.Value, Is.EqualTo(100));
        Assert.That(graph.Second.KeyTime.Value, Is.EqualTo(MediaTime.FromSeconds(1.5)));
        start = graph.Position(graph.First);
        graph.Drag(start, start + new Vector(-120, 0));
        Assert.That(graph.First.KeyTime.Value, Is.EqualTo(MediaTime.Zero));
        Assert.That(graph.Second.KeyTime.Value, Is.EqualTo(MediaTime.FromSeconds(1)));
    }

    [AvaloniaTest]
    [TestCase(false, false)]
    [TestCase(true, false)]
    [TestCase(false, true)]
    [TestCase(true, true)]
    public async Task Dragging_onto_an_occupied_frame_keeps_the_last_valid_position(bool speed, bool cancel)
    {
        using var graph = await GraphScope.CreateAsync(separateHandles: true, selectAll: false);
        graph.Model.IsSpeedGraph.Value = speed;
        graph.Model.SelectedView.Value!.SetSelection([graph.First]);
        HeadlessTestHelpers.Render(3);
        Point start = graph.Position(graph.First);
        int undo = graph.Model.HistoryManager.UndoCount;
        graph.HitTest(start);
        graph.Window.MouseDown(start, MouseButton.Left);
        graph.Window.MouseMove(start + new Vector(120, 0), RawInputModifiers.LeftMouseButton);
        Assert.That(graph.First.KeyTime.Value.ToSeconds(), Is.EqualTo(1.3).Within(0.00001));
        graph.Window.MouseMove(start + new Vector(150, 0), RawInputModifiers.LeftMouseButton);
        Assert.That(graph.First.KeyTime.Value.ToSeconds(), Is.EqualTo(1.3).Within(0.00001));
        Assert.That(graph.Second.KeyTime.Value.ToSeconds(), Is.EqualTo(1.5));
        Assert.That(graph.Animation.KeyFrames.Select(key => key.KeyTime.Value).Distinct().Count(), Is.EqualTo(2));
        Assert.That(Selected(graph), Is.EqualTo(new[] { graph.First }));
        if (cancel) graph.PressKey(Key.Escape);
        graph.Window.MouseUp(start + new Vector(150, 0), MouseButton.Left);
        HeadlessTestHelpers.Render();
        Assert.That(graph.Model.HistoryManager.UndoCount, Is.EqualTo(undo + (cancel ? 0 : 1)));
        if (!cancel) graph.Model.HistoryManager.Undo();
        Assert.That(graph.First.KeyTime.Value.ToSeconds(), Is.EqualTo(0.5));
        Assert.That(graph.Second.KeyTime.Value.ToSeconds(), Is.EqualTo(1.5));
        if (!cancel)
        {
            graph.Model.HistoryManager.Redo();
            Assert.That(graph.First.KeyTime.Value.ToSeconds(), Is.EqualTo(1.3).Within(0.00001));
        }
    }

    [AvaloniaTest]
    [TestCase(false)]
    [TestCase(true)]
    public async Task Group_retime_rejects_collisions_before_changing_values_or_handles(bool collapse)
    {
        using var graph = await GraphScope.CreateAsync(separateHandles: true);
        var third = new KeyFrame<float> { KeyTime = { Value = MediaTime.FromSeconds(2.5) }, Value = { Value = 200 } };
        graph.Animation.KeyFrames.Add(third);
        graph.Model.HistoryManager.Commit();
        var snapshot = new GraphEditorDragSnapshot(graph.Model.SelectedView.Value!);
        var easing = (SplineEasing)graph.Second.Easing.Value;
        var before = (easing.X1, easing.Y1, easing.X2, easing.Y2);
        int undo = graph.Model.HistoryManager.UndoCount;
        graph.Model.HistoryManager.ExecuteInTransaction(() => snapshot.Apply(
            entry => (collapse ? 1 + entry.Time.ToSeconds() * 0.001 : entry.Time.ToSeconds() + 1, entry.Number + 10),
            collapse ? 0.001 : 1, 1, transformHandles: collapse));
        Assert.That(graph.Animation.KeyFrames.Select(key => key.KeyTime.Value.ToSeconds()), Is.EqualTo(new[] { 0.5, 1.5, 2.5 }));
        Assert.That(graph.First.Value.Value, Is.EqualTo(100));
        Assert.That(graph.Second.Value.Value, Is.EqualTo(500));
        Assert.That((easing.X1, easing.Y1, easing.X2, easing.Y2), Is.EqualTo(before));
        Assert.That(graph.Model.HistoryManager.UndoCount, Is.EqualTo(undo));
        snapshot.Apply(entry => (entry.Time.ToSeconds() + 0.6, entry.Number));
        Assert.That(graph.Animation.KeyFrames.Select(key => key.KeyTime.Value.ToSeconds()), Is.EqualTo(new[] { 1.1, 2.1, 2.5 }));
    }

    [AvaloniaTest]
    public async Task Crossing_keyframes_preserves_selection_and_escape_rolls_back_drag()
    {
        using var graph = await GraphScope.CreateAsync(separateHandles: true, selectAll: false);
        Point start = graph.Position(graph.First);
        graph.Drag(start, start + new Vector(180, -20));
        Assert.That(graph.Animation.KeyFrames[1], Is.SameAs(graph.First));
        Assert.That(graph.First.KeyTime.Value, Is.EqualTo(MediaTime.FromSeconds(1.7)));
        Assert.That(graph.First.Value.Value, Is.EqualTo(140));
        Assert.That(Selected(graph), Is.EqualTo(new[] { graph.First }));
        int undo = graph.Model.HistoryManager.UndoCount;
        start = graph.Position(graph.First);
        graph.Window.MouseDown(start, MouseButton.Left);
        graph.Window.MouseMove(start + new Vector(30, -10), RawInputModifiers.LeftMouseButton);
        graph.PressKey(Key.Escape);
        graph.Window.MouseUp(start + new Vector(30, -10), MouseButton.Left);
        Assert.That(graph.First.KeyTime.Value, Is.EqualTo(MediaTime.FromSeconds(1.7)));
        Assert.That(graph.First.Value.Value, Is.EqualTo(140));
        Assert.That(graph.Model.HistoryManager.UndoCount, Is.EqualTo(undo));
        Assert.That(graph.View.KeyTimeMoveState, Is.Null);
    }

    [AvaloniaTest]
    [TestCase(40, 8, 0.7666667, 100)]
    [TestCase(8, -40, 0.5, 180)]
    public async Task Shift_drag_constrains_the_selected_key_instead_of_moving_all(int dx, int dy, double seconds, double value)
    {
        using var graph = await GraphScope.CreateAsync(separateHandles: true, selectAll: false);
        Point start = graph.Position(graph.First);
        graph.Drag(start, start + new Vector(dx, dy), RawInputModifiers.Shift);
        Assert.That(graph.First.KeyTime.Value.ToSeconds(), Is.EqualTo(seconds).Within(0.00001));
        Assert.That(graph.First.Value.Value, Is.EqualTo(value).Within(0.001));
        Assert.That(graph.Second.KeyTime.Value, Is.EqualTo(MediaTime.FromSeconds(1.5)));
        Assert.That(graph.Second.Value.Value, Is.EqualTo(500));
    }

    [AvaloniaTest]
    public async Task Easy_ease_in_out_changes_the_correct_side_and_delete_is_atomic()
    {
        using var graph = await GraphScope.CreateAsync(separateHandles: true, selectAll: false);
        var third = new KeyFrame<float>
        {
            KeyTime = { Value = MediaTime.FromSeconds(2.5) },
            Value = { Value = 200 },
            Easing = { Value = new SplineEasing(0.25f, 0.25f, 0.75f, 0.75f) }
        };
        graph.Animation.KeyFrames.Add(third);
        graph.Model.HistoryManager.Commit();
        HeadlessTestHelpers.Render();
        graph.Click(graph.Position(graph.Second));
        graph.PressKey(Key.F9, RawInputModifiers.Shift);
        var incoming = (SplineEasing)graph.Second.Easing.Value;
        var outgoing = (SplineEasing)third.Easing.Value;
        Assert.That(incoming.X2, Is.EqualTo(2f / 3));
        Assert.That(incoming.Y2, Is.EqualTo(1));
        Assert.That(outgoing.Y1, Is.EqualTo(1f / 3));
        graph.PressKey(Key.F9, GraphScope.CommandModifier);
        Assert.That(outgoing.X1, Is.EqualTo(1f / 3));
        Assert.That(outgoing.Y1, Is.Zero);
        Assert.That(incoming.Y2, Is.EqualTo(2f / 3));
        graph.PressKey(Key.A, GraphScope.CommandModifier);
        Assert.That(Selected(graph), Has.Length.EqualTo(3));
        int undo = graph.Model.HistoryManager.UndoCount;
        graph.PressKey(Key.Delete);
        Assert.That(graph.Animation.KeyFrames, Is.Empty);
        Assert.That(graph.Model.HistoryManager.UndoCount, Is.EqualTo(undo + 1));
        graph.Model.HistoryManager.Undo();
        Assert.That(graph.Animation.KeyFrames, Has.Count.EqualTo(3));
    }

    [AvaloniaTest]
    [TestCase(false, false)]
    [TestCase(false, true)]
    [TestCase(true, false)]
    [TestCase(true, true)]
    public async Task Ruler_wheel_scrolls_only_the_hovered_axis(bool horizontal, bool shift)
    {
        using var graph = await GraphScope.CreateAsync(selectAll: false,
            scrollDetector: _ => throw new AssertionException("Ruler scrolling must not depend on the scroll device."));
        graph.Model.Options.Value = graph.Model.Options.Value with { Scale = 2 };
        graph.Model.ScaleY.Value = 2;
        HeadlessTestHelpers.Render(3);
        var scroll = graph.View.FindControl<ScrollViewer>("scroll")!;
        Control ruler = horizontal ? graph.View.FindControl<Border>("RulerBar")!
            : graph.View.FindControl<GraphEditorScale>("verticalScale")!;
        Point pointer = ruler.TranslatePoint(horizontal ? new Point(180, 16) : new Point(20, 160), graph.Window)!.Value;
        graph.HitTest(pointer);
        int undo = graph.Model.HistoryManager.UndoCount;
        MediaTime playhead = graph.Model.CurrentTime.Value;
        foreach (Vector delta in new[] { new Vector(0, -1), new Vector(-1, 0), new Vector(-2, -1) })
        {
            graph.Model.ScrollOffset.Value = new Vector(75, 80);
            HeadlessTestHelpers.Render();
            graph.Window.MouseWheel(pointer, delta, shift ? RawInputModifiers.Shift : RawInputModifiers.None);
            HeadlessTestHelpers.Render();
            double amount = horizontal && delta.X != 0 ? delta.X : delta.Y != 0 ? delta.Y : delta.X;
            Assert.That(scroll.Offset.X, Is.EqualTo(horizontal ? 75 - amount * 50 : 75).Within(0.01));
            Assert.That(scroll.Offset.Y, Is.EqualTo(horizontal ? 80 : 80 - amount * 50).Within(0.01));
            Assert.That(graph.Model.Options.Value.Scale, Is.EqualTo(2));
            Assert.That(graph.Model.ScaleY.Value, Is.EqualTo(2));
        }
        Assert.That(graph.Model.CurrentTime.Value, Is.EqualTo(playhead));
        Assert.That(graph.Model.HistoryManager.UndoCount, Is.EqualTo(undo));
    }

    [AvaloniaTest]
    [TestCase(false, KeyModifiers.Control, false)]
    [TestCase(false, KeyModifiers.Meta, false)]
    [TestCase(true, KeyModifiers.Control, false)]
    [TestCase(true, KeyModifiers.Meta, false)]
    [TestCase(true, KeyModifiers.Meta, true)]
    public async Task Ruler_zoom_uses_the_hovered_axis_and_keeps_the_pointer_anchor(bool horizontal, KeyModifiers command, bool autoHeight)
    {
        using var graph = await GraphScope.CreateAsync(light: command == KeyModifiers.Control, selectAll: false);
        using var commandModifier = CommandModifierScope.Use(command);
        graph.Model.Options.Value = graph.Model.Options.Value with { Scale = 1 };
        graph.Model.ScaleY.Value = 2;
        graph.Model.AutoZoomHeight.Value = autoHeight;
        HeadlessTestHelpers.Render(3);
        graph.Model.ScrollOffset.Value = new Vector(75, autoHeight ? graph.Model.ScrollOffset.Value.Y : 80);
        HeadlessTestHelpers.Render();
        var scroll = graph.View.FindControl<ScrollViewer>("scroll")!;
        Control ruler = horizontal ? graph.View.FindControl<Border>("RulerBar")!
            : graph.View.FindControl<GraphEditorScale>("verticalScale")!;
        Point local = horizontal ? new Point(180, 16) : new Point(20, 160);
        Point pointer = ruler.TranslatePoint(local, graph.Window)!.Value;
        Point plotPointer = ruler.TranslatePoint(local, scroll)!.Value;
        graph.HitTest(pointer);
        int undo = graph.Model.HistoryManager.UndoCount;
        MediaTime playhead = graph.Model.CurrentTime.Value;
        foreach (RawInputModifiers modifier in new[] { RawInputModifiers.Alt, GraphScope.CommandModifier, GraphScope.CommandModifier | RawInputModifiers.Alt })
            foreach (Vector delta in new[] { new Vector(0, 1), new Vector(-1, 0) })
            {
                float scaleX = graph.Model.Options.Value.Scale;
                double scaleY = graph.Model.ScaleY.Value;
                Vector offset = scroll.Offset;
                double time = (offset.X + plotPointer.X) / scaleX;
                double value = (graph.Model.Baseline.Value - offset.Y - plotPointer.Y) / scaleY;
                graph.Window.MouseWheel(pointer, delta, modifier);
                HeadlessTestHelpers.Render();
                double factor = Math.Pow(1.2, delta.Y != 0 ? delta.Y : delta.X);
                Assert.That(graph.Model.Options.Value.Scale, Is.EqualTo(horizontal ? scaleX * factor : scaleX).Within(0.001));
                Assert.That(graph.Model.ScaleY.Value, Is.EqualTo(horizontal ? scaleY : scaleY * factor).Within(0.001));
                if (horizontal)
                {
                    Assert.That((scroll.Offset.X + plotPointer.X) / graph.Model.Options.Value.Scale, Is.EqualTo(time).Within(0.01));
                    Assert.That(scroll.Offset.Y, Is.EqualTo(offset.Y).Within(0.01));
                }
                else
                {
                    Assert.That((graph.Model.Baseline.Value - scroll.Offset.Y - plotPointer.Y) / graph.Model.ScaleY.Value,
                        Is.EqualTo(value).Within(0.01));
                    Assert.That(scroll.Offset.X, Is.EqualTo(offset.X).Within(0.01));
                }
            }
        Assert.That(graph.Model.CurrentTime.Value, Is.EqualTo(playhead));
        Assert.That(graph.Model.HistoryManager.UndoCount, Is.EqualTo(undo));
    }

    [AvaloniaTest]
    [TestCase(false)]
    [TestCase(true)]
    public async Task Ruler_pinch_zooms_the_hovered_axis_and_keeps_the_pointer_anchor(bool horizontal)
    {
        using var graph = await GraphScope.CreateAsync(selectAll: false);
        graph.Model.Options.Value = graph.Model.Options.Value with { Scale = 1 };
        graph.Model.ScaleY.Value = 2;
        HeadlessTestHelpers.Render(3);
        graph.Model.ScrollOffset.Value = new Vector(75, 80);
        HeadlessTestHelpers.Render();
        var scroll = graph.View.FindControl<ScrollViewer>("scroll")!;
        Control ruler = horizontal ? graph.View.FindControl<Border>("RulerBar")!
            : graph.View.FindControl<GraphEditorScale>("verticalScale")!;
        Point local = horizontal ? new Point(180, 16) : new Point(20, 160);
        Point pointer = ruler.TranslatePoint(local, graph.Window)!.Value;
        Point plotPointer = ruler.TranslatePoint(local, scroll)!.Value;
        foreach (double delta in new[] { 0.2, -0.1 })
        {
            float scaleX = graph.Model.Options.Value.Scale;
            double scaleY = graph.Model.ScaleY.Value;
            Vector offset = scroll.Offset;
            double time = (offset.X + plotPointer.X) / scaleX;
            double value = (graph.Model.Baseline.Value - offset.Y - plotPointer.Y) / scaleY;

            PointerDeltaEventArgs args = Pinch(graph, pointer, delta);

            double factor = 1 + delta;
            Assert.That(args.Handled, Is.True);
            Assert.That(graph.Model.Options.Value.Scale, Is.EqualTo(horizontal ? scaleX * factor : scaleX).Within(0.001));
            Assert.That(graph.Model.ScaleY.Value, Is.EqualTo(horizontal ? scaleY : scaleY * factor).Within(0.001));
            if (horizontal)
            {
                Assert.That((scroll.Offset.X + plotPointer.X) / graph.Model.Options.Value.Scale, Is.EqualTo(time).Within(0.01));
                Assert.That(scroll.Offset.Y, Is.EqualTo(offset.Y).Within(0.01));
            }
            else
            {
                Assert.That((graph.Model.Baseline.Value - scroll.Offset.Y - plotPointer.Y) / graph.Model.ScaleY.Value,
                    Is.EqualTo(value).Within(0.01));
                Assert.That(scroll.Offset.X, Is.EqualTo(offset.X).Within(0.01));
            }
        }
