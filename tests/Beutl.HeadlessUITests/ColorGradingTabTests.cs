using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.NUnit;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Styling;
using Avalonia.VisualTree;
using Beutl.Animation;
using Beutl.Controls.PropertyEditors;
using Beutl.Editor;
using Beutl.Editor.Components.ColorGradingTab.ViewModels;
using Beutl.Editor.Components.ColorGradingTab.Views;
using Beutl.Editor.Components.PropertyEditors.Services;
using Beutl.Editor.Components.PropertyEditors.ViewModels;
using Beutl.Editor.Services;
using Beutl.Engine;
using Beutl.Engine.Expressions;
using Beutl.Graphics.Effects;
using Beutl.Graphics.Shapes;
using Beutl.Media;
using Beutl.PropertyAdapters;
using Beutl.Testing.Headless;
using Beutl.ViewModels;
using Moq;
using Reactive.Bindings;
using static Beutl.HeadlessUITests.PropertyEditorTestHost;
using AvaPoint = Avalonia.Point;
using AvaTextBlock = Avalonia.Controls.TextBlock;

namespace Beutl.HeadlessUITests;

[TestFixture]
public sealed class ColorGradingTabTests
{
    public enum DragEnd { CaptureLoss, Playback, Escape, Undo }

    private const string OffsetColorExpression = "Value + new GradingColor(0.5f, 0.5f, 0.5f)";
    private static readonly GradingColor s_expressionOffset = new(0.5f, 0.5f, 0.5f);

    // Cb and Cr as the vectorscope plots them (BT.709).
    private static Vector ScopeChroma(GradingColor c)
        => new((-0.11457 * c.R) - (0.38543 * c.G) + (0.5 * c.B), (0.5 * c.R) - (0.45415 * c.G) - (0.04585 * c.B));

    [Test]
    [TestCase(1f, 0f, 0f)]
    [TestCase(0f, 1f, 0f)]
    [TestCase(0f, 0f, 1f)]
    [TestCase(0.05f, 0f, -0.05f)]
    [TestCase(-0.2f, 0.3f, 0.1f)]
    public void The_chroma_follows_the_vectorscope_axes(float r, float g, float b)
    {
        var offset = new GradingColor(r, g, b);
        Vector chroma = ColorBalance.GetChroma(offset + GradingColor.One, GradingColor.One);
        Vector expected = ScopeChroma(offset);
        Assert.Multiple(() =>
        {
            Assert.That(chroma.X, Is.EqualTo(expected.X).Within(1e-4));
            Assert.That(chroma.Y, Is.EqualTo(expected.Y).Within(1e-4));
        });
    }

    [Test]
    public void A_chroma_shift_keeps_the_luma_and_splitting_a_color_loses_nothing()
    {
        var random = new Random(4242);
        for (int i = 0; i < 200; i++)
        {
            var neutral = new GradingColor(Next(), Next(), Next());
            var color = new GradingColor(Next(), Next(), Next());
            Vector chroma = ColorBalance.GetChroma(color, neutral);
            GradingColor gray = ColorBalance.WithoutChroma(color, neutral);
            GradingColor rebuilt = gray + ColorBalance.ChromaOffset(chroma);
            GradingColor grayOffset = gray - neutral;
            Assert.Multiple(() =>
            {
                Assert.That(ColorBalance.Luma(ColorBalance.ChromaOffset(chroma)), Is.EqualTo(0).Within(1e-5));
                Assert.That(rebuilt.R, Is.EqualTo(color.R).Within(1e-5));
                Assert.That(rebuilt.G, Is.EqualTo(color.G).Within(1e-5));
                Assert.That(rebuilt.B, Is.EqualTo(color.B).Within(1e-5));
                Assert.That(grayOffset.G, Is.EqualTo(grayOffset.R).Within(1e-5));
                Assert.That(grayOffset.B, Is.EqualTo(grayOffset.R).Within(1e-5));
            });
        }

        float Next() => (float)((random.NextDouble() * 2) - 1);
    }

    [AvaloniaTest]
    public void Dragging_the_puck_right_pushes_gain_toward_blue_and_up_toward_red_keeping_the_luma()
    {
        using var host = new WheelHost(effect => effect.Gain);
        AvaPoint start = host.PadCenter();
        host.Drag(start, start + new Vector(30, 0));
        GradingColor right = host.Property.Value;
        Vector chroma = ColorBalance.GetChroma(right, GradingColor.One);
        Assert.Multiple(() =>
        {
            Assert.That(right.B, Is.GreaterThan(1f));
            Assert.That(chroma.X, Is.GreaterThan(0.01));
            Assert.That(chroma.Y, Is.EqualTo(0).Within(1e-6));
            Assert.That(ColorBalance.Luma(right - GradingColor.One), Is.EqualTo(0).Within(1e-6));
            Assert.That(host.History.UndoCount, Is.EqualTo(1));
        });

        // Start a little off the last press, which would otherwise count as a double click.
        AvaPoint next = host.PadCenter() + new Vector(6, 0);
        host.Drag(next, next + new Vector(0, -30));
        GradingColor up = host.Property.Value;
        Assert.Multiple(() =>
        {
            Assert.That(up.R, Is.GreaterThan(right.R));
            Assert.That(ColorBalance.GetChroma(up, GradingColor.One).Y, Is.GreaterThan(0.01));
            Assert.That(ColorBalance.Luma(up - GradingColor.One), Is.EqualTo(0).Within(1e-6));
            Assert.That(host.History.UndoCount, Is.EqualTo(2));
        });
    }

    // Without live preview the puck moves alone until the drag ends, and the drag ends the same ways.
    [AvaloniaTest]
    [TestCase(DragEnd.CaptureLoss, true)]
    [TestCase(DragEnd.Playback, true)]
    [TestCase(DragEnd.Escape, true)]
    [TestCase(DragEnd.Undo, true)]
    [TestCase(DragEnd.CaptureLoss, false)]
    [TestCase(DragEnd.Playback, false)]
    [TestCase(DragEnd.Escape, false)]
    [TestCase(DragEnd.Undo, false)]
    public void A_puck_drag_keeps_on_capture_loss_and_playback_and_reverts_on_Escape_and_Undo(DragEnd end, bool live)
    {
        using var host = new WheelHost(effect => effect.Lift);
        host.IsLivePreviewEnabled.Value = live;
        IPointer? pointer = null;
        host.Pad.AddHandler(InputElement.PointerPressedEvent, (_, e) => pointer = e.Pointer,
            RoutingStrategies.Tunnel, handledEventsToo: true);
        AvaPoint start = host.PadCenter();
        host.Window.MouseMove(start);
        host.Window.MouseDown(start, MouseButton.Left);
        host.Window.MouseMove(start + new Vector(30, 0), RawInputModifiers.LeftMouseButton);
        HeadlessTestHelpers.Render();
        GradingColor reached = host.Wheel.Color;
        Assert.That(reached, Is.Not.EqualTo(GradingColor.Zero));
        Assert.That(host.Property.Value, Is.EqualTo(live ? reached : GradingColor.Zero));
        Assert.That(host.History.IsEditing, Is.True, "The drag must hold an edit session.");

        InterruptDrag(end, host.Window, host.History, host.Playing, pointer);

        HeadlessTestHelpers.Render();
        Assert.That(host.History.IsEditing, Is.False, "The end closes the session before any release.");
        Assert.That(host.Pad.IsDragging, Is.False, "The pad's drag, and the cursor it hid, end before the release.");
        host.Window.MouseMove(start + new Vector(60, 0), RawInputModifiers.LeftMouseButton);
        host.Window.MouseUp(start + new Vector(60, 0), MouseButton.Left);
        HeadlessTestHelpers.Render();

        bool kept = end is DragEnd.CaptureLoss or DragEnd.Playback;
        Assert.Multiple(() =>
        {
            Assert.That(host.Property.Value, Is.EqualTo(kept ? reached : GradingColor.Zero));
            Assert.That(host.Wheel.Color, Is.EqualTo(host.Property.Value), "The puck shows what the effect holds.");
            Assert.That(host.History.UndoCount, Is.EqualTo(kept ? 1 : 0));
            Assert.That(host.History.IsEditing, Is.False);
        });
    }

    [AvaloniaTest]
    [TestCase(DragEnd.Escape, true)]
    [TestCase(DragEnd.Undo, true)]
    [TestCase(DragEnd.Playback, true)]
    [TestCase(DragEnd.Escape, false)]
    [TestCase(DragEnd.Playback, false)]
    public void The_blue_field_ends_its_scrub_with_the_same_history_as_the_wheel(DragEnd end, bool live)
    {
        var initial = new GradingColor(0.11f, -0.897f, 0.2f);
        using var host = new WheelHost(effect => effect.Lift, initial, "Value * 2f");
        host.IsLivePreviewEnabled.Value = live;
        TextBox box = host.Boxes()[2];
        AvaPoint start = HeadlessTestHelpers.Center(box, host.Window);
        TimelineTestHost.WaitForHitTest(host.Window, box, start);
        int scrubs = HeaderScrubGesture.ActiveCount;
        host.Window.MouseMove(start);
        host.Window.MouseDown(start, MouseButton.Left);
        host.Window.MouseMove(start + new Vector(4, 0), RawInputModifiers.LeftMouseButton);
        host.Window.MouseMove(start + new Vector(14, 0), RawInputModifiers.LeftMouseButton);
        var reached = new GradingColor(initial.R, initial.G, 0.3f);
        Assert.That(host.Property.Value, Is.EqualTo(live ? reached : initial));
        Assert.That(host.History.IsEditing, Is.True);

        InterruptDrag(end, host.Window, host.History, host.Playing);
        Assert.That(HeaderScrubGesture.ActiveCount, Is.EqualTo(scrubs));
        host.Window.MouseMove(start + new Vector(30, 0), RawInputModifiers.LeftMouseButton);
        host.Window.MouseUp(start + new Vector(30, 0), MouseButton.Left);
        HeadlessTestHelpers.Render();

        GradingColor expected = end == DragEnd.Playback ? reached : initial;
        Assert.Multiple(() =>
        {
            Assert.That(host.Property.Value, Is.EqualTo(expected));
            Assert.That(host.Wheel.Color, Is.EqualTo(expected * 2f));
            Assert.That(host.History.IsEditing, Is.False);
            Assert.That(host.History.UndoCount, Is.EqualTo(end == DragEnd.Playback ? 1 : 0));
        });
    }

    [AvaloniaTest]
    public void Seeking_during_a_deferred_rgb_drag_preserves_both_keyframes()
    {
        using var host = new WheelHost(effect => effect.Lift);
        host.IsLivePreviewEnabled.Value = false;
        var firstColor = new GradingColor(0.1f, 0.2f, 0.3f);
        var secondColor = new GradingColor(0.4f, 0.5f, 0.6f);
        MediaTime secondTime = MediaTime.FromSeconds(1);
        var first = new KeyFrame<GradingColor> { Value = { Value = firstColor } };
        var second = new KeyFrame<GradingColor> { KeyTime = { Value = secondTime }, Value = { Value = secondColor } };
        var animation = new KeyFrameAnimation<GradingColor>();
        animation.KeyFrames.Add(first);
        animation.KeyFrames.Add(second);
        host.History.ExecuteInTransaction(() => host.Property.SetKeyFrameAnimation(animation), "Setup");
        int before = host.History.UndoCount;
        Assert.That(host.Wheel.Color, Is.EqualTo(firstColor));

        TextBox box = host.Boxes()[2];
        AvaPoint start = HeadlessTestHelpers.Center(box, host.Window);
        TimelineTestHost.WaitForHitTest(host.Window, box, start);
        host.Window.MouseDown(start, MouseButton.Left);
        host.Window.MouseMove(start + new Vector(4, 0), RawInputModifiers.LeftMouseButton);
        AvaPoint end = start + new Vector(14, 0);
        host.Window.MouseMove(end, RawInputModifiers.LeftMouseButton);
        Assert.That(host.Wheel.Color, Is.Not.EqualTo(firstColor));
        Assert.That(host.History.IsEditing, Is.True);

        host.CurrentTime.Value = secondTime;
        bool endedOnSeek = !host.History.IsEditing && !host.Wheel.IsComponentDragging;
        host.Window.MouseUp(end, MouseButton.Left);
        HeadlessTestHelpers.Render();
        Assert.Multiple(() =>
        {
            Assert.That(first.Value.Value, Is.EqualTo(firstColor));
            Assert.That(second.Value.Value, Is.EqualTo(secondColor));
            Assert.That(endedOnSeek, Is.True);
            Assert.That(host.Wheel.Color, Is.EqualTo(secondColor));
            Assert.That(host.History.UndoCount, Is.EqualTo(before));
        });
        HeadlessCapture.SaveIfRequested(host.Window, nameof(ColorGradingTabTests), "rgb-drag-after-seek");
    }

    [AvaloniaTest]
    [TestCase(DragEnd.Escape, true)]
    [TestCase(DragEnd.Undo, true)]
    [TestCase(DragEnd.Playback, true)]
    [TestCase(DragEnd.Escape, false)]
    [TestCase(DragEnd.Undo, false)]
    [TestCase(DragEnd.Playback, false)]
    public void A_number_header_or_rail_drag_stops_while_the_button_is_still_down(DragEnd end, bool header)
    {
        using var host = new SliderHost(effect => effect.Temperature, start: 20);
        using var pointerLock = PointerLockScope.Off(TestShell.Configuration.EditorConfig);
        Visual part = header
            ? host.Editor.GetVisualDescendants().OfType<AvaTextBlock>().Single(text => text.Name == "PART_HeaderTextBlock")
            : host.Slider;
        AvaPoint start = header ? HeadlessTestHelpers.Center(part, host.Window) : host.PointAt(20);
        int scrubs = HeaderScrubGesture.ActiveCount;
        host.Window.MouseMove(start);
        host.Window.MouseDown(start, MouseButton.Left);
        host.Window.MouseMove(start + new Vector(24, 0), RawInputModifiers.LeftMouseButton);
        float reached = host.Property.Value;
        Assert.That(reached, Is.GreaterThan(20f));
        Assert.That(host.History.IsEditing, Is.True);

        InterruptDrag(end, host.Window, host.History, host.Playing);
        Assert.That(HeaderScrubGesture.ActiveCount, Is.EqualTo(scrubs));
        Assert.That(host.Editor.Classes, Does.Not.Contain(":sliding"));
        host.Window.MouseMove(start + new Vector(48, 0), RawInputModifiers.LeftMouseButton);
        host.Window.MouseUp(start + new Vector(48, 0), MouseButton.Left);
        HeadlessTestHelpers.Render();

        float expected = end == DragEnd.Playback ? reached : 20f;
        Assert.Multiple(() =>
        {
            Assert.That(host.Property.Value, Is.EqualTo(expected));
            Assert.That(host.Editor.Value, Is.EqualTo(expected));
            Assert.That(host.History.IsEditing, Is.False);
            Assert.That(host.History.UndoCount, Is.EqualTo(end == DragEnd.Playback ? 1 : 0));
        });
    }

    // The wheel's menu offers the live preview setting; with it off, the puck follows a drag but the effect takes
    // the color only on release, as one undo step.
    [AvaloniaTest]
    public void Without_live_preview_a_puck_drag_applies_on_release()
    {
        using var host = new WheelHost(effect => effect.Lift);
        host.IsLivePreviewEnabled.Value = false;
        AvaPoint start = host.PadCenter();
        AvaPoint end = start + new Vector(30, 0);
        host.Window.MouseMove(start);
        host.Window.MouseDown(start, MouseButton.Left);
        host.Window.MouseMove(end, RawInputModifiers.LeftMouseButton);
        HeadlessTestHelpers.Render();
        Assert.Multiple(() =>
        {
            Assert.That(host.Wheel.Color, Is.Not.EqualTo(GradingColor.Zero), "The puck follows the drag.");
            Assert.That(host.Property.Value, Is.EqualTo(GradingColor.Zero));
        });

        host.Window.MouseUp(end, MouseButton.Left);
        HeadlessTestHelpers.Render();
        Assert.Multiple(() =>
        {
            Assert.That(host.Property.Value, Is.Not.EqualTo(GradingColor.Zero));
            Assert.That(host.Property.Value, Is.EqualTo(host.Wheel.Color));
            Assert.That(host.History.UndoCount, Is.EqualTo(1));
        });
        Assert.That(host.History.Undo(), Is.True);
        Assert.That(host.Property.Value, Is.EqualTo(GradingColor.Zero));
    }

    // The old wheel turned a color into hue, saturation and value, which made every channel negative when one was.
    [AvaloniaTest]
    public void The_jog_moves_r_g_and_b_alike_and_keeps_a_color_of_mixed_signs()
    {
        using var host = new WheelHost(effect => effect.Shadows, new GradingColor(0.05f, 0f, -0.05f));
        GradingWheel jog = host.Wheel.GetVisualDescendants().OfType<GradingWheel>().Single();
        AvaPoint start = HeadlessTestHelpers.Center(jog, host.Window);
        host.Drag(start, start + new Vector(40, 0));
        GradingColor value = host.Property.Value;
        float delta = value.R - 0.05f;
        Assert.Multiple(() =>
        {
            Assert.That(delta, Is.EqualTo(40 / jog.Bounds.Width).Within(1e-4), "A drag across the whole jog adds 1.");
            Assert.That(value.G, Is.EqualTo(delta).Within(1e-6));
            Assert.That(value.B, Is.EqualTo(-0.05f + delta).Within(1e-6));
            Assert.That(host.History.UndoCount, Is.EqualTo(1));
        });
    }

    [AvaloniaTest]
    public void The_reset_button_returns_gain_to_one_in_one_step()
    {
        using var host = new WheelHost(effect => effect.Gain, new GradingColor(1.1f, 1.02f, 0.95f));
        Button reset = host.Wheel.GetVisualDescendants().OfType<Button>().Single(button => button.Name == "PART_ResetButton");
        Assert.That(reset.IsEnabled, Is.True);
        HeadlessTestHelpers.Click(reset);
        Assert.Multiple(() =>
        {
            Assert.That(host.Property.Value, Is.EqualTo(GradingColor.One));
            Assert.That(host.History.UndoCount, Is.EqualTo(1));
            Assert.That(reset.IsEnabled, Is.False, "Nothing is left to reset.");
        });
    }

    [AvaloniaTest]
    [TestCase(0, false)]
    [TestCase(0, true)]
    [TestCase(1, false)]
    [TestCase(1, true)]
    [TestCase(2, false)]
    [TestCase(2, true)]
    public void A_wheel_field_edits_only_its_underlying_channel(int channel, bool live)
    {
        using var host = new WheelHost(effect => effect.Lift, expression: OffsetColorExpression);
        host.IsLivePreviewEnabled.Value = live;
        TextBox[] boxes = host.Boxes();
        TextBox box = boxes[channel];
        GradingColor shown = s_expressionOffset;
        var expected = new GradingColor(channel == 0 ? 0.8f : 0, channel == 1 ? 0.8f : 0, channel == 2 ? 0.8f : 0);

        Assert.That(boxes.Select(b => b.Text), Is.All.EqualTo("50"));
        box.Focus();
        HeadlessTestHelpers.Render();
        HeadlessCapture.SaveIfRequested(host.Window, nameof(ColorGradingTabTests), $"wheel-field-{channel}-{live}-focused");
        Assert.That(box.Text, Is.EqualTo("0"));
        host.Blur();
        Assert.That(box.Text, Is.EqualTo("50"));
        Assert.That(host.History.UndoCount, Is.Zero);

        box.Focus();
        box.SelectAll();
        host.Window.KeyTextInput("80");
        HeadlessTestHelpers.Render();
        Assert.Multiple(() =>
        {
            Assert.That(box.Text, Is.EqualTo("80"));
            Assert.That(boxes.Where(b => b != box).Select(b => b.Text), Is.All.EqualTo("50"));
            Assert.That(host.Property.Value, Is.EqualTo(live ? expected : GradingColor.Zero));
            Assert.That(host.History.UndoCount, Is.Zero);
        });

        host.Blur();
        HeadlessCapture.SaveIfRequested(host.Window, nameof(ColorGradingTabTests), $"wheel-field-{channel}-{live}-confirmed");
        Assert.Multiple(() =>
        {
            Assert.That(box.Text, Is.EqualTo("130"));
            Assert.That(boxes.Where(b => b != box).Select(b => b.Text), Is.All.EqualTo("50"));
            Assert.That(host.Wheel.Color, Is.EqualTo(expected + shown));
            Assert.That(host.Property.Value, Is.EqualTo(expected));
            Assert.That(host.History.UndoCount, Is.EqualTo(1));
        });
        Assert.That(host.History.Undo(), Is.True);
        Assert.That(host.Property.Value, Is.EqualTo(GradingColor.Zero));
        Assert.That(host.Wheel.Color, Is.EqualTo(shown));
        Assert.That(host.History.Redo(), Is.True);
        Assert.That(host.Property.Value, Is.EqualTo(expected));
        Assert.That(host.Wheel.Color, Is.EqualTo(expected + shown));
    }

    [AvaloniaTest]
    [TestCase(false)]
    [TestCase(true)]
    public void A_wheel_field_confirms_even_if_the_expression_result_stays_the_same(bool live)
    {
        var initial = new GradingColor(0.11f, -0.897f, 0.843f);
        using var host = new WheelHost(effect => effect.Lift, initial, "new GradingColor(0.5f, 0.5f, 0.5f)");
        host.IsLivePreviewEnabled.Value = live;
        TextBox box = host.Boxes()[0];
        box.Focus();
        box.SelectAll();
        host.Window.KeyTextInput("50");
        host.Blur();

        // G and B do not round-trip through the editor's percentage units exactly.
        var expected = new GradingColor(0.5f, initial.G, initial.B);
        Assert.That(host.History.UndoCount, Is.EqualTo(1));
        Assert.That(host.Property.Value, Is.EqualTo(expected));
        Assert.That(host.Wheel.Color, Is.EqualTo(s_expressionOffset));
        Assert.That(host.History.Undo(), Is.True);
        Assert.That(host.Property.Value, Is.EqualTo(initial));
        Assert.That(host.History.Redo(), Is.True);
        Assert.That(host.Property.Value, Is.EqualTo(expected));
    }

    [AvaloniaTest]
    public void Blurring_an_unedited_wheel_field_does_not_commit_a_new_expression_result()
    {
        const string expression = "Value + new GradingColor((float)Time, (float)Time, (float)Time)";
        using var host = new WheelHost(effect => effect.Lift, expression: expression);
        TextBox box = host.Boxes()[0];
        box.Focus();
        host.CurrentTime.Value = MediaTime.FromSeconds(1);
        Assert.That(host.Wheel.Color, Is.EqualTo(GradingColor.One));
        Assert.That(box.Text, Is.EqualTo("0"));

        host.Blur();
        Assert.That(host.Property.Value, Is.EqualTo(GradingColor.Zero));
        Assert.That(box.Text, Is.EqualTo("100"));
        Assert.That(host.History.UndoCount, Is.Zero);
    }

    [AvaloniaTest]
    [TestCase(false)]
    [TestCase(true)]
    public void Scrolling_a_focused_wheel_field_steps_the_underlying_channel(bool live)
    {
        using var host = new WheelHost(effect => effect.Lift, expression: OffsetColorExpression);
        host.IsLivePreviewEnabled.Value = live;
        TextBox box = host.Boxes()[1];
        box.Focus();
        AvaPoint point = HeadlessTestHelpers.Center(box, host.Window);
        host.Window.MouseWheel(point, new Vector(0, 1));
        host.Window.MouseWheel(point, new Vector(0, 1));
        HeadlessTestHelpers.Render();
        var expected = new GradingColor(0, 0.2f, 0);
        Assert.That(box.Text, Is.EqualTo("20"));
        Assert.That(host.Property.Value, Is.EqualTo(live ? expected : GradingColor.Zero));

        host.Blur();
        Assert.That(host.Property.Value, Is.EqualTo(expected));
        Assert.That(box.Text, Is.EqualTo("70"));
        Assert.That(host.History.UndoCount, Is.EqualTo(1));
    }

    [AvaloniaTest]
    [TestCase(false)]
    [TestCase(true)]
    public void Scrubbing_an_unfocused_wheel_field_offsets_only_its_underlying_channel(bool live)
    {
        var initial = new GradingColor(0.11f, -0.897f, 0.2f);
        using var host = new WheelHost(effect => effect.Lift, initial, "Value * 2f");
        host.IsLivePreviewEnabled.Value = live;
        TextBox box = host.Boxes()[2];
        AvaPoint press = HeadlessTestHelpers.Center(box, host.Window);
        TimelineTestHost.WaitForHitTest(host.Window, box, press);
        host.Window.MouseMove(press);
        host.Window.MouseDown(press, MouseButton.Left);
        host.Window.MouseMove(press + new Vector(4, 0), RawInputModifiers.LeftMouseButton);
        host.Window.MouseMove(press + new Vector(9, 0), RawInputModifiers.LeftMouseButton);
        AvaPoint end = press + new Vector(14, 0);
        host.Window.MouseMove(end, RawInputModifiers.LeftMouseButton);
        var expected = new GradingColor(initial.R, initial.G, 0.3f);
        Assert.That(host.Property.Value, Is.EqualTo(live ? expected : initial));
        Assert.That(host.Wheel.Color.B, Is.EqualTo(live ? 0.6f : 0.5f).Within(1e-6));
        host.Window.MouseUp(end, MouseButton.Left);
        HeadlessTestHelpers.Render();

        Assert.That(host.Property.Value, Is.EqualTo(expected));
        Assert.That(host.Wheel.Color, Is.EqualTo(expected * 2f));
        Assert.That(host.History.UndoCount, Is.EqualTo(1));
        Assert.That(host.History.Undo(), Is.True);
        Assert.That(host.Property.Value, Is.EqualTo(initial));
    }

    [AvaloniaTest]
    [TestCase(false, false)]
    [TestCase(false, true)]
    [TestCase(true, false)]
    [TestCase(true, true)]
    public void Dragging_the_pad_or_jog_offsets_the_value_under_an_expression(bool pad, bool live)
    {
        var initial = new GradingColor(0.05f, 0, -0.05f);
        using var host = new WheelHost(effect => effect.Lift, initial, OffsetColorExpression);
        host.IsLivePreviewEnabled.Value = live;
        GradingWheel jog = host.Wheel.GetVisualDescendants().OfType<GradingWheel>().Single();
        AvaPoint start = pad ? host.PadCenter() : HeadlessTestHelpers.Center(jog, host.Window);
        host.Drag(start, start + new Vector(40, 0));

        GradingColor changed = host.Property.Value - initial;
        Assert.That(changed, Is.Not.EqualTo(GradingColor.Zero));
        if (pad)
        {
            Assert.That(ColorBalance.Luma(changed), Is.EqualTo(0).Within(1e-6));
        }
        else
        {
            float delta = 40f / (float)jog.Bounds.Width;
            Assert.That(changed.R, Is.EqualTo(delta).Within(1e-6));
            Assert.That(changed.G, Is.EqualTo(delta).Within(1e-6));
            Assert.That(changed.B, Is.EqualTo(delta).Within(1e-6));
        }

        Assert.That(host.Wheel.Color, Is.EqualTo(host.Property.Value + s_expressionOffset));
        Assert.That(host.History.UndoCount, Is.EqualTo(1));
        Assert.That(host.History.Undo(), Is.True);
        Assert.That(host.Property.Value, Is.EqualTo(initial));
    }

    [AvaloniaTest]
    [TestCase(false, false)]
    [TestCase(false, true)]
    [TestCase(true, false)]
    [TestCase(true, true)]
    public void Resetting_the_pad_or_wheel_replaces_the_whole_value_under_an_expression(bool pad, bool live)
    {
        var initial = new GradingColor(0.05f, 0, -0.05f);
        using var host = new WheelHost(effect => effect.Lift, initial, OffsetColorExpression);
        host.IsLivePreviewEnabled.Value = live;
        GradingColor expected = pad ? ColorBalance.WithoutChroma(initial + s_expressionOffset, GradingColor.Zero) : GradingColor.Zero;
        if (pad)
        {
            AvaPoint center = host.PadCenter();
            host.Window.MouseDown(center, MouseButton.Left);
            host.Window.MouseUp(center, MouseButton.Left);
            host.Window.MouseDown(center, MouseButton.Left);
            host.Window.MouseUp(center, MouseButton.Left);
        }
        else
        {
            Button reset = host.Wheel.GetVisualDescendants().OfType<Button>().Single(button => button.Name == "PART_ResetButton");
            HeadlessTestHelpers.Click(reset);
        }

        HeadlessTestHelpers.Render();
        Assert.That(host.Property.Value, Is.EqualTo(expected));
        Assert.That(host.Wheel.Color, Is.EqualTo(expected + s_expressionOffset));
        Assert.That(host.History.UndoCount, Is.EqualTo(1));
        Assert.That(host.History.Undo(), Is.True);
        Assert.That(host.Property.Value, Is.EqualTo(initial));
    }

    // A click leaves the cursor alone, as on a number box: the drag and the pointer lock that hides the cursor wait
    // for the press to travel, along either axis, and the travel still moves the puck.
    [AvaloniaTest]
    public void A_press_on_the_pad_hides_the_cursor_only_once_it_travels()
    {
        using var host = new WheelHost(effect => effect.Lift);
        int scrubs = HeaderScrubGesture.ActiveCount;
        AvaPoint click = host.PadCenter() - new Vector(20, 0);
        host.Window.MouseMove(click);
        host.Window.MouseDown(click, MouseButton.Left);
        host.Window.MouseMove(click + new Vector(2, 2), RawInputModifiers.LeftMouseButton);
        HeadlessTestHelpers.Render();
        Assert.Multiple(() =>
        {
            Assert.That(host.Pad.IsDragging, Is.False);
            Assert.That(HeaderScrubGesture.ActiveCount, Is.EqualTo(scrubs), "A press that has not travelled keeps the cursor.");
            Assert.That(host.History.IsEditing, Is.False);
        });

        host.Window.MouseUp(click + new Vector(2, 2), MouseButton.Left);
        HeadlessTestHelpers.Render();
        Assert.Multiple(() =>
        {
            Assert.That(host.Property.Value, Is.EqualTo(GradingColor.Zero), "A click moves nothing.");
            Assert.That(host.History.UndoCount, Is.Zero);
        });

        AvaPoint start = host.PadCenter() + new Vector(20, 0);
        host.Window.MouseMove(start);
        host.Window.MouseDown(start, MouseButton.Left);
        host.Window.MouseMove(start + new Vector(0, 12), RawInputModifiers.LeftMouseButton);
        HeadlessTestHelpers.Render();
        Assert.Multiple(() =>
        {
            Assert.That(host.Pad.IsDragging, Is.True, "A vertical travel begins the drag.");
            Assert.That(HeaderScrubGesture.ActiveCount, Is.EqualTo(scrubs + 1), "The drag hides the cursor.");
            Assert.That(host.Wheel.Color, Is.Not.EqualTo(GradingColor.Zero), "The travel moves the puck.");
        });

        host.Window.MouseUp(start + new Vector(0, 12), MouseButton.Left);
        HeadlessTestHelpers.Render();
        Assert.Multiple(() =>
        {
            Assert.That(HeaderScrubGesture.ActiveCount, Is.EqualTo(scrubs), "The release shows the cursor again.");
            Assert.That(host.History.UndoCount, Is.EqualTo(1));
        });
    }

    // The drag begins where the press has travelled to, as a locked pointer on macOS reports only the moves after the
    // lock, and its first move adds that travel.
    [AvaloniaTest]
    public void The_travel_that_begins_a_pad_drag_counts_once()
    {
        GradingColor Drag(params Vector[] steps)
        {
            using var host = new WheelHost(effect => effect.Lift);
            AvaPoint start = host.PadCenter() + new Vector(20, 0);
            host.Window.MouseMove(start);
            host.Window.MouseDown(start, MouseButton.Left);
            foreach (Vector step in steps)
                host.Window.MouseMove(start + step, RawInputModifiers.LeftMouseButton);

            host.Window.MouseUp(start + steps[^1], MouseButton.Left);
            HeadlessTestHelpers.Render();
            return host.Property.Value;
        }

        GradingColor inOneMove = Drag(new Vector(0, 12));
        GradingColor inTwo = Drag(new Vector(0, 4), new Vector(0, 12));
        Assert.Multiple(() =>
        {
            Assert.That(inOneMove, Is.Not.EqualTo(GradingColor.Zero));
            Assert.That(inOneMove.R, Is.EqualTo(inTwo.R).Within(1e-5));
