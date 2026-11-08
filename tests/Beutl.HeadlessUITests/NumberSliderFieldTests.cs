using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.NUnit;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.VisualTree;
using Beutl.Controls.PropertyEditors;
using Beutl.Editor;
using Beutl.Editor.Components.PropertyEditors.ViewModels;
using Beutl.Editor.PropertyEditors;
using Beutl.Engine;
using Beutl.Graphics.Effects;
using Beutl.Graphics.Shapes;
using Beutl.Graphics3D;
using Beutl.PropertyAdapters;
using Beutl.Testing.Headless;
using FluentAvalonia.Styling;
using static Beutl.HeadlessUITests.PropertyEditorTestHost;
using AvaPoint = Avalonia.Point;
using Pen = Beutl.Media.Pen;

namespace Beutl.HeadlessUITests;

[TestFixture]
public class NumberSliderFieldTests
{
    private static readonly object[] s_themes = [ThemeVariant.Light, ThemeVariant.Dark, FluentAvaloniaTheme.HighContrastTheme];

    [AvaloniaTest]
    public void In_the_panel_every_number_takes_a_drag_and_is_a_slider_where_it_has_a_range()
    {
        var grading = new ColorGrading();
        var scene = new Scene3D();
        var pen = new Pen();
        var shape = new RectShape();

        Assert.Multiple(() =>
        {
            Assert.That(HasRange(grading.Temperature, grading), Is.True, "-100 to 100 in whole numbers.");
            Assert.That(HasRange(grading.ContrastPivot, grading), Is.True, "0 to 1 in steps of its NumberStep.");
            Assert.That(HasRange(pen.Thickness, pen), Is.False, "A range with no real end.");
            Assert.That(HasRange(scene.RenderWidth, scene), Is.False, "Thousands of steps.");
            Assert.That(HasRange(shape.Width, shape), Is.False, "No range at all.");
            foreach (EditorSurface surface in new[] { EditorSurface.Node, EditorSurface.Settings, EditorSurface.ListItem })
                Assert.That(TakesADrag(grading.Temperature, grading, surface), Is.False, surface.ToString());
        });
    }

    [AvaloniaTest]
    public void A_number_with_no_range_takes_a_drag_and_a_click_like_any_other()
    {
        var shape = new RectShape();
        using var host = new FieldHost(shape, shape.Width);
        AvaPoint press = HeadlessTestHelpers.Center(host.Slider, host.Window);
        host.Window.MouseMove(press);
        host.Window.MouseDown(press, MouseButton.Left);
        host.DragTo(press + new AvaPoint(4, 0));
        AvaPoint end = press + new AvaPoint(34, 0);
        host.DragTo(end);
        host.Window.MouseUp(end, MouseButton.Left);
        HeadlessTestHelpers.Render();
        Assert.Multiple(() =>
        {
            Assert.That(host.Property.Value, Is.EqualTo(130f));
            Assert.That(host.History.UndoCount, Is.EqualTo(1));
        });

        // Away from the last press, so that it does not count as a double click.
        host.Click(press + new AvaPoint(8, 0));
        Assert.Multiple(() =>
        {
            Assert.That(host.Box.IsKeyboardFocusWithin, Is.True);
            Assert.That(host.Box.SelectedText, Is.EqualTo("130"));
        });
    }

    [AvaloniaTest]
    public void With_no_range_the_box_shows_neither_a_fill_nor_a_thumb()
    {
        var slider = new ValueSliderField
        {
            Minimum = 0,
            Maximum = 100,
            Value = 50,
            ShowsValue = false,
            Foreground = Brushes.White,
            ThumbBrush = Brushes.White,
            BorderBrush = null,
            Background = null,
            Opacity = 1,
        };
        var window = new Window { Content = slider, Width = 200, Height = 24, Background = Brushes.Black };
        try
        {
            Beutl.Controls.ControlConfiguration.SetConfiguration(window, TestShell.Configuration);
            Beutl.Controls.ControlFonts.SetFonts(window, TestShell.FontManager);
            Beutl.Controls.ControlNotifications.SetNotifications(window, TestShell.Notifications);
            window.Show();
            HeadlessTestHelpers.Render(3);
            (byte[] pixels, int rowBytes, _) = HeadlessTestHelpers.CaptureFramePixels(window);
            Assert.That(
                Enumerable.Range(0, 200).Select(x => pixels[(rowBytes * 12) + (x * 4) + 1]),
                Has.All.LessThan(40));
        }
        finally
        {
            window.Close();
        }
    }

    // Showing no range is for the box. A slider beside the box still has to reach the whole of the property.
    [AvaloniaTest]
    public void A_slider_beside_the_box_keeps_a_range_too_wide_for_a_box_to_show()
    {
        var scene = new Scene3D();
        using var model = new NumberEditorViewModel<float>(new AnimatablePropertyAdapter<float>((AnimatableProperty<float>)scene.RenderWidth, scene));
        var editor = new NumberSliderEditor<float> { Theme = (ControlTheme)Application.Current!.FindResource("NumberSliderEditorTheme")! };

        model.Accept(editor);

        Assert.Multiple(() =>
        {
            Assert.That(editor.Minimum, Is.EqualTo(1));
            Assert.That(editor.Maximum, Is.EqualTo(8192));
            Assert.That(editor.ShowsRange, Is.False);
        });
    }

    [AvaloniaTest]
    public void Escape_ends_a_number_box_drag_and_restores_the_value()
    {
        using var host = new FieldHost(effect => effect.Temperature, start: 20);
        AvaPoint press = host.PointAt(20);
        int scrubs = HeaderScrubGesture.ActiveCount;
        host.Window.MouseDown(press, MouseButton.Left);
        host.DragTo(press + new AvaPoint(4, 0));
        host.DragTo(press + new AvaPoint(24, 0));
        Assert.That(host.Property.Value, Is.EqualTo(40f));
        Assert.That(host.History.IsEditing, Is.True);

        host.Window.KeyPress(Key.Escape, RawInputModifiers.LeftMouseButton, PhysicalKey.Escape, null);
        host.Window.KeyRelease(Key.Escape, RawInputModifiers.LeftMouseButton, PhysicalKey.Escape, null);
        Assert.That(host.Editor.Classes, Does.Not.Contain(":sliding"));
        Assert.That(HeaderScrubGesture.ActiveCount, Is.EqualTo(scrubs));
        host.DragTo(press + new AvaPoint(48, 0));
        host.Window.MouseUp(press + new AvaPoint(48, 0), MouseButton.Left);
        HeadlessTestHelpers.Render();
        Assert.Multiple(() =>
        {
            Assert.That(host.Property.Value, Is.EqualTo(20f));
            Assert.That(host.Editor.Value, Is.EqualTo(20f));
            Assert.That(host.History.UndoCount, Is.Zero);
            Assert.That(host.History.IsEditing, Is.False);
        });
    }

    [AvaloniaTest]
    public void A_click_edits_the_text_with_all_of_it_selected_and_leaves_the_value()
    {
        using var host = new FieldHost(effect => effect.Temperature, start: 20);
        AvaPoint away = host.PointAt(-60);

        host.Click(away);

        Assert.Multiple(() =>
        {
            Assert.That(host.Property.Value, Is.EqualTo(20f));
            Assert.That(host.History.UndoCount, Is.Zero);
            Assert.That(host.Box.IsKeyboardFocusWithin, Is.True);
            Assert.That(host.Box.SelectedText, Is.EqualTo("20"));
        });
        // While the text is edited, the pointer goes to the text box, to place the caret.
        TimelineTestHost.WaitForHitTest(host.Window, host.Box, away);
    }

    [AvaloniaTest]
    public void A_press_that_barely_moves_is_still_a_click()
    {
        using var host = new FieldHost(effect => effect.Temperature, start: 20);
        AvaPoint press = host.PointAt(-60);
        AvaPoint release = press + new AvaPoint(2, 1);

        host.Window.MouseMove(press);
        host.Window.MouseDown(press, MouseButton.Left);
        host.Window.MouseMove(release, RawInputModifiers.LeftMouseButton);
        host.Window.MouseUp(release, MouseButton.Left);
        HeadlessTestHelpers.Render();

        Assert.Multiple(() =>
        {
            Assert.That(host.Property.Value, Is.EqualTo(20f));
            Assert.That(host.Box.IsKeyboardFocusWithin, Is.True);
        });
    }

    [AvaloniaTest]
    public void A_drag_moves_the_value_by_the_pointers_travel_in_one_undo_step_with_the_pointer_locked()
    {
        using var host = new FieldHost(effect => effect.Temperature);
        int scrubs = HeaderScrubGesture.ActiveCount;
        AvaPoint start = host.PointAt(0);
        host.Window.MouseMove(start);
        host.Window.MouseDown(start, MouseButton.Left);
        Assert.Multiple(() =>
        {
            Assert.That(host.Editor.Classes, Does.Not.Contain(":sliding"), "A press alone can still be a click.");
            Assert.That(HeaderScrubGesture.ActiveCount, Is.EqualTo(scrubs), "A click keeps the cursor.");
        });

        // The drag starts once the press has travelled, from there.
        host.DragTo(start + new AvaPoint(4, 0));
        Assert.Multiple(() =>
        {
            Assert.That(host.Editor.Classes, Does.Contain(":sliding"));
            Assert.That(HeaderScrubGesture.ActiveCount, Is.EqualTo(scrubs + 1), "The drag hides the cursor.");
            Assert.That(host.Property.Value, Is.Zero);
        });

        host.DragTo(start + new AvaPoint(34, 0));
        Assert.Multiple(() =>
        {
            Assert.That(host.Property.Value, Is.EqualTo(30f));
            Assert.That(host.Box.Text, Is.EqualTo("30"));
        });

        AvaPoint end = start + new AvaPoint(59, 0);
        host.DragTo(end);
        host.Window.MouseUp(end, MouseButton.Left);
        HeadlessTestHelpers.Render();
        Assert.Multiple(() =>
        {
            Assert.That(host.Property.Value, Is.EqualTo(55f));
            Assert.That(host.History.UndoCount, Is.EqualTo(1));
            Assert.That(host.Editor.Classes, Does.Not.Contain(":sliding"));
            Assert.That(HeaderScrubGesture.ActiveCount, Is.EqualTo(scrubs), "The release shows the cursor again.");
            Assert.That(host.Box.IsKeyboardFocusWithin, Is.False);
        });

        Assert.That(host.History.Undo(), Is.True);
        Assert.That(host.Property.Value, Is.Zero);
    }

    [AvaloniaTest]
    public void A_drag_goes_on_from_the_value_wherever_in_the_box_it_starts()
    {
        using var host = new FieldHost(effect => effect.Temperature, start: 20);
        AvaPoint press = host.PointAt(70);
        host.Window.MouseMove(press);
        host.Window.MouseDown(press, MouseButton.Left);

        host.DragTo(press + new AvaPoint(4, 0));
        Assert.That(host.Property.Value, Is.EqualTo(20f), "It does not jump to the value under the pointer.");

        AvaPoint end = press + new AvaPoint(14, 0);
        host.DragTo(end);
        host.Window.MouseUp(end, MouseButton.Left);
        HeadlessTestHelpers.Render();
        Assert.That(host.Property.Value, Is.EqualTo(30f));
    }

    [AvaloniaTest]
    [TestCase(RawInputModifiers.None, 30, 30f)]
    [TestCase(RawInputModifiers.Shift, 3, 30f)]
    [TestCase(RawInputModifiers.Alt, 30, 3f)]
    public void A_drag_goes_at_the_speed_of_a_drag_of_the_header(RawInputModifiers modifier, int pixels, float expected)
    {
        using var host = new FieldHost(effect => effect.Temperature);
        AvaPoint press = host.PointAt(0);
        host.Window.MouseMove(press);
        host.Window.MouseDown(press, MouseButton.Left);
        AvaPoint started = press + new AvaPoint(4, 0);
        host.DragTo(started);

        AvaPoint end = started + new AvaPoint(pixels, 0);
        host.DragTo(end, modifier);
        host.Window.MouseUp(end, MouseButton.Left);
        HeadlessTestHelpers.Render();

        Assert.That(host.Property.Value, Is.EqualTo(expected));
    }

    [AvaloniaTest]
    public void A_drag_stops_at_the_end_of_the_range_and_comes_back_at_once()
    {
        using var host = new FieldHost(effect => effect.Temperature, start: 95);
        AvaPoint press = host.PointAt(95);
        host.Window.MouseMove(press);
        host.Window.MouseDown(press, MouseButton.Left);
        AvaPoint started = press + new AvaPoint(4, 0);
        host.DragTo(started);

        host.DragTo(started + new AvaPoint(40, 0));
        Assert.That(host.Property.Value, Is.EqualTo(100f));

        AvaPoint end = started + new AvaPoint(30, 0);
        host.DragTo(end);
        host.Window.MouseUp(end, MouseButton.Left);
        HeadlessTestHelpers.Render();
        Assert.That(host.Property.Value, Is.EqualTo(90f));
    }

    // A drag hides the cursor until it ends, so that it has to end however the release is lost.
    [AvaloniaTest]
    [TestCase(false, Description = "The release happened where the slider never heard of it.")]
    [TestCase(true, Description = "The editor went away, and the slider's capture with it.")]
    public void A_drag_that_loses_its_release_shows_the_cursor_again_and_confirms_once(bool removeTheEditor)
    {
        using var host = new FieldHost(effect => effect.Temperature);
        int scrubs = HeaderScrubGesture.ActiveCount;
        AvaPoint press = host.PointAt(0);
        host.Window.MouseMove(press);
        host.Window.MouseDown(press, MouseButton.Left);
        host.DragTo(press + new AvaPoint(4, 0));
        AvaPoint moved = press + new AvaPoint(24, 0);
        host.DragTo(moved);
        Assert.That(HeaderScrubGesture.ActiveCount, Is.EqualTo(scrubs + 1));

        if (removeTheEditor)
            ((Border)host.Window.Content!).Child = null;
        else
            host.Window.MouseMove(moved + new AvaPoint(10, 0));

        HeadlessTestHelpers.Render();
        Assert.Multiple(() =>
        {
            Assert.That(HeaderScrubGesture.ActiveCount, Is.EqualTo(scrubs));
            Assert.That(host.Property.Value, Is.EqualTo(20f));
            Assert.That(host.History.UndoCount, Is.EqualTo(1));
        });
    }

    [AvaloniaTest]
    public void Enter_confirms_the_typed_number_and_gives_the_box_back_to_the_slider()
    {
        using var host = new FieldHost(effect => effect.Temperature, start: 20);
        AvaPoint point = host.PointAt(-60);
        host.Click(point);

        host.Window.KeyTextInput("42");
        Assert.That(host.Property.Value, Is.EqualTo(42f), "The text replaced the selection and previews at once.");
        host.Window.KeyPressQwerty(PhysicalKey.Enter, RawInputModifiers.None);
        HeadlessTestHelpers.Render();

        Assert.Multiple(() =>
        {
            Assert.That(host.Property.Value, Is.EqualTo(42f));
            Assert.That(host.History.UndoCount, Is.EqualTo(1));
            Assert.That(host.Box.IsKeyboardFocusWithin, Is.False);
            Assert.That(host.Slider.IsHitTestVisible, Is.True);
        });
        TimelineTestHost.WaitForHitTest(host.Window, host.Slider, point);
    }

    // What was typed goes in an undo step of its own, also in a window with no focusable parent to take the focus, as a
    // floated property tab is.
    [AvaloniaTest]
    [TestCase(true)]
    [TestCase(false)]
    public void A_drag_ends_the_typing_in_another_box(bool focusableParent)
    {
        using var pointerLock = PointerLockScope.Off(TestShell.Configuration.EditorConfig);
        var effect = new ColorGrading();
        using var history = new HistoryScope(effect);
        (PropertyEditorViewModel firstModel, Control first) = CreateControl(
            new AnimatablePropertyAdapter<float>((AnimatableProperty<float>)effect.Temperature, effect));
        (PropertyEditorViewModel secondModel, Control second) = CreateControl(
            new AnimatablePropertyAdapter<float>((AnimatableProperty<float>)effect.Contrast, effect));
        firstModel.Accept(ServiceVisitor.For(history.History));
        secondModel.Accept(ServiceVisitor.For(history.History));
        var window = new Window
