using System.Numerics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.NUnit;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using Beutl.Animation;
using Beutl.Animation.Easings;
using Beutl.Controls;
using Beutl.Controls.PropertyEditors;
using Beutl.Editor;
using Beutl.Editor.Components.PropertyEditors.ViewModels;
using Beutl.Editor.PropertyEditors;
using Beutl.Editor.Services;
using Beutl.Engine.Expressions;
using Beutl.Media;
using Beutl.PropertyAdapters;
using Beutl.Testing.Headless;
using Moq;
using Reactive.Bindings;
using AvaColor = Avalonia.Media.Color;
using Point = Avalonia.Point;

namespace Beutl.HeadlessUITests;

// The row of an animated property shows the value at the playhead, and an edit there adds a keyframe unless one is on that
// frame already.
[TestFixture]
public sealed class ValueAtPlayheadTests
{
    [AvaloniaTest]
    public void The_row_shows_what_the_keyframes_make_at_the_playhead()
    {
        using var row = new KeyedRow<float>(4, 200, 400, 600);
        var editor = (NumberEditor<float>)row.Control;
        Assert.That(editor.Value, Is.EqualTo(500));

        foreach (double time in new[] { 0, 0.5, 1.5, 2, 4.5, 8 })
        {
            row.MoveTo(time);
            Assert.That(row.Model.EditingKeyFrame.Value, Is.Null, $"No keyframe is at {time}.");
            Assert.That(editor.Value, Is.EqualTo(row.Animation.Interpolate(MediaTime.FromSeconds(time))), $"At {time}.");
        }

        row.MoveTo(3);
        Assert.That(row.Model.EditingKeyFrame.Value, Is.SameAs(row.Animation.KeyFrames[1]));
        Assert.That(editor.Value, Is.EqualTo(400));
    }

    [AvaloniaTest]
    public void The_shown_value_follows_each_change_of_the_keyframes_around_the_playhead()
    {
        using var row = new KeyedRow<float>(2, 200, 400, 600);
        var editor = (NumberEditor<float>)row.Control;
        var next = (KeyFrame<float>)row.Animation.KeyFrames[1];
        var added = new KeyFrame<float> { KeyTime = { Value = MediaTime.FromSeconds(2.5) }, Value = { Value = 1000 } };

        Check("a value", () => next.Value.Value = 500);
        Check("a time", () => next.KeyTime.Value = MediaTime.FromSeconds(3.5));
        Check("a control point", () => ((SplineEasing)next.Easing.Value).Y1 = 0.8f);
        Check("an easing", () => next.Easing.Value = new LinearEasing());
        Check("a new keyframe", () => row.Animation.KeyFrames.Add(added, out _));
        Check("a removed keyframe", () => row.Animation.KeyFrames.Remove(added));
        Check("the object's start", () => row.Owner.TimeRange.Value = new TimeRange(MediaTime.FromSeconds(6), MediaTime.FromSeconds(10)), 1);

        void Check(string change, Action edit, double time = 2)
        {
            float before = editor.Value;
            edit();
            Assert.That(editor.Value, Is.EqualTo(row.Animation.Interpolate(MediaTime.FromSeconds(time))), change);
            Assert.That(editor.Value, Is.Not.EqualTo(before), change);
        }
    }

    [AvaloniaTest]
    public void Typing_between_keyframes_adds_one_and_undo_takes_it_out_again()
    {
        using var row = new KeyedRow<float>(2, 200, 400, 600);
        row.Show();

        row.Type("320");
        Assert.That(row.History.UndoCount, Is.Zero, "What is typed is not confirmed yet.");
        row.Leave();

        (double, float)[] edited = [(1, 200f), (2, 320f), (3, 400f), (5, 600f)];
        Assert.Multiple(() =>
        {
            Assert.That(row.Keys, Is.EqualTo(edited));
            Assert.That(row.Animation.KeyFrames[2].Easing.Value.ValuesEqual(row.Easings[1]), Is.False,
                "The new keyframe takes the first part of the easing after it.");
            Assert.That(row.Model.EditingKeyFrame.Value, Is.SameAs(row.Animation.KeyFrames[1]));
            Assert.That(((NumberEditor<float>)row.Control).Value, Is.EqualTo(320));
            Assert.That(row.History.UndoCount, Is.EqualTo(1));
            Assert.That(row.History.HasPendingOperations, Is.False);
        });

        row.History.Undo();
        row.AssertUntouched(undoCount: 0);
        row.History.Redo();
        Assert.That(row.Keys, Is.EqualTo(edited));
    }

    [AvaloniaTest]
    [TestCase(0, 0)]
    [TestCase(7, 3)]
    public void Before_the_first_and_after_the_last_keyframe_an_edit_adds_one(double playhead, int index)
    {
        using var row = new KeyedRow<float>(playhead, 200, 400, 600);
        row.Show();
        Assert.That(row.Box.Text, Is.EqualTo(index == 0 ? "200" : "600"));

        row.Type("50");
        row.Leave();

        Assert.That(row.Keys[index], Is.EqualTo((playhead, 50f)));
        Assert.That(row.Keys.Where((_, i) => i != index), Is.EqualTo(new[] { (1.0, 200f), (3.0, 400f), (5.0, 600f) }));
        row.History.Undo();
        row.AssertUntouched(undoCount: 0);
    }

    // The object ends at 10 seconds of its own time, where it is no longer there.
    [AvaloniaTest]
    [TestCase(-1, 0)]
    [TestCase(10, 2)]
    [TestCase(12, 2)]
    public void Outside_the_time_of_its_object_an_edit_changes_the_nearest_keyframe(double playhead, int index)
    {
        using var row = new KeyedRow<float>(playhead, 200, 400, 600);
        row.Show();
        Assert.That(row.Model.EditingKeyFrame.Value, Is.SameAs(row.Animation.KeyFrames[index]));
        Assert.That(row.Box.Text, Is.EqualTo(index == 0 ? "200" : "600"));

        row.Type("50");
        row.Leave();

        (double, float)[] expected = [(1, 200f), (3, 400f), (5, 600f)];
        expected[index].Item2 = 50;
        Assert.That(row.Keys, Is.EqualTo(expected));
        row.History.Undo();
        row.AssertUntouched(undoCount: 0);
    }

    [AvaloniaTest]
    public void A_playhead_between_two_frames_adds_the_keyframe_on_the_nearest_and_edits_it_from_then_on()
    {
        using var row = new KeyedRow<float>(2.01, 200, 400, 600);
        row.Show();
        row.Type("320");
        row.Leave();
        Assert.That(row.Keys, Is.EqualTo(new[] { (1.0, 200f), (2.0, 320f), (3.0, 400f), (5.0, 600f) }));

        row.MoveTo(1.99);
        row.Type("340");
        row.Leave();
        Assert.That(row.Keys, Is.EqualTo(new[] { (1.0, 200f), (2.0, 340f), (3.0, 400f), (5.0, 600f) }));
        Assert.That(row.History.UndoCount, Is.EqualTo(2));
    }

    // As a drag in the graph editor moves it.
    [AvaloniaTest]
    public void A_keyframe_is_edited_while_it_is_at_the_playhead_and_not_once_it_is_moved_away()
    {
        using var row = new KeyedRow<float>(3, 200, 400, 600);
        row.Show();
        IKeyFrame moved = row.Animation.KeyFrames[1];
        Assert.That(row.Model.EditingKeyFrame.Value, Is.SameAs(moved));

        moved.KeyTime.Value = MediaTime.FromSeconds(3.5);
        HeadlessTestHelpers.Render();
        Assert.Multiple(() =>
        {
            Assert.That(row.Model.EditingKeyFrame.Value, Is.Null);
            Assert.That(row.Model.IsAtKeyFrame.Value, Is.False);
            Assert.That(((NumberEditor<float>)row.Control).Value, Is.EqualTo(row.Animation.Interpolate(MediaTime.FromSeconds(3))));
        });

        row.Type("320");
        row.Leave();
        Assert.That(row.Keys, Is.EqualTo(new[] { (1.0, 200f), (3.0, 320f), (3.5, 400f), (5.0, 600f) }));

        row.MoveTo(4);
        Assert.That(row.Model.EditingKeyFrame.Value, Is.Null);
        moved.KeyTime.Value = MediaTime.FromSeconds(4);
        Assert.That(row.Model.EditingKeyFrame.Value, Is.SameAs(moved));
    }

    [AvaloniaTest]
    public void A_drag_between_keyframes_adds_one_in_one_undo_step()
    {
        using var pointerLock = PointerLockScope.Off(TestShell.Configuration.EditorConfig);
        using var row = new KeyedRow<float>(4, 200, 400, 600);
        row.Show();

        Point end = row.Drag(5, 10);
        row.Window.MouseUp(end, MouseButton.Left);
        HeadlessTestHelpers.Render();

        Assert.Multiple(() =>
        {
            Assert.That(row.Keys, Is.EqualTo(new[] { (1.0, 200f), (3.0, 400f), (4.0, 510f), (5.0, 600f) }));
            Assert.That(row.History.UndoCount, Is.EqualTo(1));
        });
        row.History.Undo();
        row.AssertUntouched(undoCount: 0);
    }

    [AvaloniaTest]
    [TestCase(false)]
    [TestCase(true)]
    public void A_drag_cancelled_or_ended_where_it_began_leaves_no_keyframe(bool escape)
    {
        using var pointerLock = PointerLockScope.Off(TestShell.Configuration.EditorConfig);
        using var row = new KeyedRow<float>(2, 200, 400, 600);
        row.Show();
        string? before = row.Box.Text;

        Point end = escape ? row.Drag(5, 10) : row.Drag(5, 10, 0);
        Assert.That(row.Keys, Has.Length.EqualTo(4), "The drag has added a keyframe.");
        if (escape)
        {
            row.Window.KeyPress(Key.Escape, RawInputModifiers.LeftMouseButton, PhysicalKey.Escape, null);
            row.Window.KeyRelease(Key.Escape, RawInputModifiers.LeftMouseButton, PhysicalKey.Escape, null);
        }

        row.Window.MouseUp(end, MouseButton.Left);
        HeadlessTestHelpers.Render();

        row.AssertUntouched(undoCount: 0);
        Assert.That(row.Box.Text, Is.EqualTo(before));
        row.MoveTo(4);
        Assert.That(row.Box.Text, Is.EqualTo("500"), "The row follows the playhead again.");
    }

    [AvaloniaTest]
    public void A_value_typed_back_to_where_it_began_leaves_no_keyframe()
    {
        using var row = new KeyedRow<float>(2, 200, 400, 600);
        row.Show();
        string before = row.Box.Text!;

        row.Type("9");
        Assert.That(row.Keys, Has.Length.EqualTo(4));
        row.Type(before);
        row.Leave();

        row.AssertUntouched(undoCount: 0);
        row.MoveTo(4);
        Assert.That(row.Box.Text, Is.EqualTo("500"), "The row follows the playhead again.");
    }

    [AvaloniaTest]
    public void An_undo_while_a_value_is_typed_lets_the_row_follow_the_playhead_again()
    {
        using var row = new KeyedRow<float>(2, 200, 400, 600);
        row.Show();
        row.Type("9");
        row.History.Undo();
        row.AssertUntouched(undoCount: 0);

        row.MoveTo(4);
        Assert.That(((NumberEditor<float>)row.Control).Value, Is.EqualTo(500));
        row.Leave();
        row.AssertUntouched(undoCount: 0);
    }

    [AvaloniaTest]
    [TestCase(2, "32")]
    [TestCase(3, "32")]
    public void What_is_typed_stays_at_the_frame_where_typing_began(double playhead, string firstKeys)
    {
        using var row = new KeyedRow<float>(playhead, 200, 400, 600);
        row.Show();

        row.Type(firstKeys);
        row.MoveTo(4);
        Assert.That(row.Box.Text, Is.EqualTo(firstKeys), "The row shows what is typed while the playhead moves.");
        row.Window.KeyTextInput("0");
        row.Leave();

        Assert.Multiple(() =>
        {
            Assert.That(row.Keys, Is.EqualTo(playhead == 2
                ? new[] { (1.0, 200f), (2.0, 320f), (3.0, 400f), (5.0, 600f) }
                : [(1.0, 200f), (3.0, 320f), (5.0, 600f)]));
            Assert.That(row.History.UndoCount, Is.EqualTo(1));
            Assert.That(row.Box.Text, Is.EqualTo(playhead == 2 ? "500" : "460"), "The row follows the playhead again.");
        });
    }

    [AvaloniaTest]
    [TestCase(null)]
    [TestCase("Value + 50")]
    public void Leaving_a_box_in_which_nothing_was_typed_writes_nothing_though_the_playhead_moved(string? expression)
    {
        using var row = new KeyedRow<float>(2, 200, 400, 600);
        if (expression != null) row.Owner.Value.Expression = new StringExpression<float>(expression);
        row.History.Commit();
        int undoCount = row.History.UndoCount;
        row.Show();

        row.Box.Focus();
        HeadlessTestHelpers.Render();
        row.MoveTo(4);
        Assert.That(row.Box.Text, Is.EqualTo("500"), "A focused box shows the value below an expression.");
        row.Leave();

        row.AssertUntouched(undoCount);
        Assert.That(row.Box.Text, Is.EqualTo(expression == null ? "500" : "550"));
    }

    [AvaloniaTest]
    [TestCase(null)]
    [TestCase("new Point(Value.X + 50, Value.Y)")]
    public void Leaving_a_component_box_in_which_nothing_was_typed_writes_nothing_though_the_playhead_moved(string? expression)
    {
        using var row = new KeyedRow<Graphics.Point>(2, new(0, 0), new(100, 200), new(200, 400));
        if (expression != null) row.Owner.Value.Expression = new StringExpression<Graphics.Point>(expression);
        row.History.Commit();
        int undoCount = row.History.UndoCount;
        row.Show();

        row.Box.Focus();
        HeadlessTestHelpers.Render();
        row.MoveTo(4);
        row.Leave();

        row.AssertUntouched(undoCount);
        Assert.That(row.Boxes.Select(box => box.Text), Is.EqualTo(new[] { expression == null ? "150" : "200", "300" }));
    }

    // As during playback, which changes the text of the box that a click has selected.
    [AvaloniaTest]
    public void What_is_typed_replaces_a_selected_value_that_changed_with_the_playhead()
    {
        using var number = new KeyedRow<float>(4, 200, 400, 600);
        number.Show();
        TypeOverMovingValue(number);
        Assert.That(number.Keys[1], Is.EqualTo((2.0, 9f)));

        using var point = new KeyedRow<Graphics.Point>(4, new(0, 0), new(100, 200), new(200, 400));
        point.Show();
        TypeOverMovingValue(point);
        Assert.That(point.Keys[1].Item2.X, Is.EqualTo(9));

        static void TypeOverMovingValue<T>(KeyedRow<T> row)
        {
            row.Box.Focus();
            row.Box.SelectAll();
            int length = row.Box.Text!.Length;
            row.MoveTo(2);
            Assert.That(row.Box.Text, Has.Length.GreaterThan(length));
            row.Window.KeyTextInput("9");
            row.Leave();
        }
    }

    [AvaloniaTest]
    public void Text_that_does_not_parse_ends_the_edit_with_the_value_typed_before()
    {
        using var row = new KeyedRow<float>(2, 200, 400, 600);
        row.Show();

        row.Type("320");
        row.Window.KeyTextInput("x");
        row.Leave();

        Assert.That(row.Keys, Is.EqualTo(new[] { (1.0, 200f), (2.0, 320f), (3.0, 400f), (5.0, 600f) }));
        Assert.That(row.History.UndoCount, Is.EqualTo(1));
        row.MoveTo(4);
        Assert.That(((NumberEditor<float>)row.Control).Value, Is.EqualTo(500), "The row follows the playhead again.");
    }

    [AvaloniaTest]
    public void Typing_one_component_of_a_point_keeps_the_other_as_the_keyframes_make_it()
    {
        using var row = new KeyedRow<Graphics.Point>(4, new(0, 0), new(100, 200), new(200, 400));
        row.Show();
        Assert.That(row.Boxes.Select(box => box.Text), Is.EqualTo(new[] { "150", "300" }));

