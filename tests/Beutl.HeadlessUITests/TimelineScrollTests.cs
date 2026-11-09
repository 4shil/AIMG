using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.NUnit;
using Avalonia.Input;
using Avalonia.Input.Raw;
using Avalonia.VisualTree;
using Beutl.Configuration;
using Beutl.Editor;
using Beutl.Editor.Components.Helpers;
using Beutl.Editor.Components.TimelineTab.ViewModels;
using Beutl.Editor.Components.TimelineTab.Views;
using Beutl.Editor.Services;
using Beutl.Extensibility;
using Beutl.Graphics.Shapes;
using Beutl.Media;
using Beutl.ProjectSystem;
using Beutl.Testing.Headless;
using Microsoft.Extensions.DependencyInjection;
using Vector2 = System.Numerics.Vector2;

namespace Beutl.HeadlessUITests;

[TestFixture]
public class TimelineScrollTests
{
    [AvaloniaTest]
    public async Task Adding_an_element_at_the_end_scrolls_it_to_the_left_margin_on_a_wide_view()
    {
        using TimelineTestHost host = await TimelineTestHost.CreateAsync("timeline-scroll-wide", MediaTime.FromSeconds(5),
            width: 740);
        Assert.That(host.Timeline.Bounds.Width, Is.EqualTo(MediaTime.FromSeconds(5).TimeToPixel(1) + 500));

        host.Window.Width = 1881;
        HeadlessTestHelpers.Render();
        MediaTime start = MediaTime.FromSeconds(20);
        var clip = new ElementDescription(start, MediaTime.FromSeconds(0.5), 0,
            new ElementSource.EngineObject(() => new RectShape()));
        Assert.That((await host.Model.AddElementWithResultAsync(clip)).IsSuccess, Is.True);

        double expectedOffset = start.TimeToPixel(1) - 40;
        await HeadlessTestHelpers.WaitUntilAsync(() =>
        {
            HeadlessTestHelpers.Render();
            return Math.Abs(host.Content.Offset.X - expectedOffset) < 0.5;
        }, TimeSpan.FromSeconds(3), "The added element did not reach the 40 px left margin.");
        Assert.That(host.Model.Options.Value.Offset.X, Is.EqualTo(expectedOffset).Within(0.5));
    }

    [AvaloniaTest]
    [TestCase(false, false)]
    [TestCase(false, true)]
    [TestCase(true, false)]
    [TestCase(true, true)]
    public async Task Touchpad_preserves_gesture_axes_and_direction(bool swap, bool ruler)
    {
        using TimelineSession session = await TimelineSession.CreateAsync(_ => true, swap);
        foreach (RawInputModifiers modifiers in new[] { RawInputModifiers.None, RawInputModifiers.Shift })
        {
            foreach (Vector delta in new[] { new Vector(0, -1), new Vector(-1, 0), new Vector(-0.4, -0.7), new Vector(0.25, 0.5) })
            {
                session.ResetOffset();
                session.Scroll(delta, ruler, modifiers);
                Assert.Multiple(() =>
                {
                    Assert.That(session.Content.Offset.X, Is.EqualTo(300 - delta.X * 50).Within(0.001));
                    Assert.That(session.Content.Offset.Y, Is.EqualTo(200 - delta.Y * 50).Within(0.001));
                    Assert.That(session.Pane.Offset.Y, Is.EqualTo(session.Content.Offset.Y).Within(0.001));
                    Assert.That(session.Model.Options.Value.Scale, Is.EqualTo(1));
                });
            }
        }
    }

    [AvaloniaTest]
    [TestCase(false)]
    [TestCase(true)]
    public async Task Mouse_keeps_scroll_setting_and_shift_behavior(bool swap)
    {
        // The public constructor also exercises the native detector's headless fallback.
        using TimelineSession session = await TimelineSession.CreateAsync(null, swap);
        foreach (RawInputModifiers modifiers in new[] { RawInputModifiers.None, RawInputModifiers.Shift })
        {
            session.ResetOffset();
            session.Scroll(new Vector(0, -0.25), false, modifiers);
            bool vertical = swap ^ (OperatingSystem.IsWindows() && modifiers == RawInputModifiers.Shift);
            Assert.Multiple(() =>
            {
                Assert.That(session.Content.Offset.X, Is.EqualTo(vertical ? 300 : 312.5).Within(0.001));
                Assert.That(session.Content.Offset.Y, Is.EqualTo(vertical ? 212.5 : 200).Within(0.001));
            });
        }
    }

    [AvaloniaTest]
    [TestCase(false, false)]
    [TestCase(false, true)]
    [TestCase(true, false)]
    [TestCase(true, true)]
    public async Task Precise_mouse_wheel_respects_axis_setting_in_content_and_ruler(bool swap, bool ruler)
    {
        using TimelineSession session = await TimelineSession.CreateAsync(null, swap);
        session.ScrollWithPlatformInfo(new Vector(0, -0.2), ruler,
            new PointerWheelPlatformDeltaInfo(KnownPointerWheelPlatformDeltaFormats.MacOS, new Vector(0, -2), PointerWheelPlatformDeltaUnit.Pixels));
        Assert.Multiple(() =>
        {
            Assert.That(session.Content.Offset.X, Is.EqualTo(swap ? 300 : 310).Within(0.001));
            Assert.That(session.Content.Offset.Y, Is.EqualTo(swap ? 210 : 200).Within(0.001));
            Assert.That(session.Pane.Offset.Y, Is.EqualTo(session.Content.Offset.Y).Within(0.001));
        });
    }

    [AvaloniaTest]
    [TestCase(false)]
    [TestCase(true)]
    public async Task Wheel_gesture_events_and_inertia_drive_timeline_axes_with_production_detector(bool ruler)
    {
        using TimelineSession session = await TimelineSession.CreateAsync(null, swap: false);
        using var pointer = new Pointer(Pointer.GetNextFreeId(), PointerType.Mouse, true);
        (IInputElement source, Point point) = session.HitTarget(ruler);

        source.RaiseEvent(new PointerTouchPadWheelGestureStartedEventArgs(
            source, pointer, session.Window, point, 1, PointerPointProperties.None, KeyModifiers.None, isInertial: false));
        source.RaiseEvent(new PointerWheelEventArgs(
            source, pointer, session.Window, point, 2, PointerPointProperties.None, KeyModifiers.None, new Vector(-0.4, -0.7)));
        HeadlessTestHelpers.Render();
        Assert.Multiple(() =>
        {
            Assert.That(session.Content.Offset.X, Is.EqualTo(320).Within(0.001));
            Assert.That(session.Content.Offset.Y, Is.EqualTo(235).Within(0.001));
        });

        source.RaiseEvent(new PointerTouchPadWheelGestureEndedEventArgs(
            source, pointer, session.Window, point, 3, PointerPointProperties.None, KeyModifiers.None));

        session.ResetOffset();
        source.RaiseEvent(new PointerTouchPadWheelGestureStartedEventArgs(
            source, pointer, session.Window, point, 4, PointerPointProperties.None, KeyModifiers.None, isInertial: true));
        source.RaiseEvent(new PointerWheelEventArgs(
            source, pointer, session.Window, point, 5, PointerPointProperties.None, KeyModifiers.None, new Vector(-0.4, -0.7))
        {
            IsInertial = true
        });
        HeadlessTestHelpers.Render();
        Assert.Multiple(() =>
        {
            Assert.That(session.Content.Offset.X, Is.EqualTo(320).Within(0.001));
            Assert.That(session.Content.Offset.Y, Is.EqualTo(235).Within(0.001));
        });
        source.RaiseEvent(new PointerTouchPadWheelGestureEndedEventArgs(
            source, pointer, session.Window, point, 6, PointerPointProperties.None, KeyModifiers.None)
        {
            IsInertial = true
        });

        // After the gesture ends, a regular wheel event follows the timeline's horizontal-scroll default.
        session.ResetOffset();
        source.RaiseEvent(new PointerWheelEventArgs(
            source, pointer, session.Window, point, 7, PointerPointProperties.None, KeyModifiers.None, new Vector(0, -0.5)));
        HeadlessTestHelpers.Render();
        Assert.Multiple(() =>
        {
            Assert.That(session.Content.Offset.X, Is.EqualTo(325).Within(0.001));
            Assert.That(session.Content.Offset.Y, Is.EqualTo(200).Within(0.001));
        });
    }

    [AvaloniaTest]
    [TestCase(KnownPointerWheelPlatformDeltaFormats.X11, PointerWheelPlatformDeltaUnit.DeviceUnits, true)]
    [TestCase(KnownPointerWheelPlatformDeltaFormats.X11, PointerWheelPlatformDeltaUnit.Detents, false)]
    [TestCase(KnownPointerWheelPlatformDeltaFormats.Wayland, PointerWheelPlatformDeltaUnit.Pixels, true)]
    [TestCase(KnownPointerWheelPlatformDeltaFormats.Wayland, PointerWheelPlatformDeltaUnit.Value120, false)]
    public async Task Linux_continuous_scroll_preserves_axes_while_discrete_wheel_follows_setting(
        string format, PointerWheelPlatformDeltaUnit unit, bool expectedGesture)
    {
        using TimelineSession session = await TimelineSession.CreateAsync(null, swap: false);
        session.ScrollWithPlatformInfo(new Vector(-0.4, -0.7), ruler: false,
            new PointerWheelPlatformDeltaInfo(format, new Vector(-4, -7), unit));
        Assert.Multiple(() =>
        {
            Assert.That(session.Content.Offset.X, Is.EqualTo(expectedGesture ? 320 : 335).Within(0.001));
            Assert.That(session.Content.Offset.Y, Is.EqualTo(expectedGesture ? 235 : 220).Within(0.001));
        });
    }

    [AvaloniaTest]
    public async Task Input_source_is_checked_for_each_scroll()
    {
        bool touchpad = true;
        using TimelineSession session = await TimelineSession.CreateAsync(_ => touchpad, false);
        session.Scroll(new Vector(0, -1), false);
        Assert.That(session.Content.Offset, Is.EqualTo(new Vector(300, 250)));
        touchpad = false;
        session.Scroll(new Vector(0, -1), false);
        Assert.That(session.Content.Offset, Is.EqualTo(new Vector(350, 250)));
        touchpad = true;
        session.Scroll(new Vector(-1, 0), true);
        Assert.That(session.Content.Offset, Is.EqualTo(new Vector(400, 250)));
    }

    [AvaloniaTest]
    [TestCase(false)]
    [TestCase(true)]
    public async Task Command_scroll_keeps_zoom_anchored_to_pointer(bool ruler)
    {
        using TimelineSession session = await TimelineSession.CreateAsync(
            _ => throw new AssertionException("Zoom must not depend on the scroll device."), false);
        session.Scroll(new Vector(0, 1), ruler, TimelineTestHost.CommandModifier);
        Assert.Multiple(() =>
        {
            Assert.That(session.Model.Options.Value.Scale, Is.EqualTo(1.2f).Within(0.0001));
            Assert.That((session.Content.Offset.X + 100) / session.Model.Options.Value.Scale,
                Is.EqualTo(400).Within(0.001));
            Assert.That(session.Content.Offset.Y, Is.EqualTo(200));
        });
    }

    [AvaloniaTest]
    [TestCase(false)]
    [TestCase(true)]
    public async Task Touchpad_pinch_keeps_zoom_anchored_to_pointer(bool ruler)
    {
        using TimelineSession session = await TimelineSession.CreateAsync(null, false);
        double scale = 1;
        foreach (double delta in new[] { 0.2, -0.1, 0.001 })
        {
            PointerDeltaEventArgs args = session.Pinch(delta, ruler);
            scale *= 1 + delta;
            Assert.Multiple(() =>
            {
                Assert.That(args.Handled, Is.True);
                Assert.That(session.Model.Options.Value.Scale, Is.EqualTo(scale).Within(0.0001));
                Assert.That((session.Content.Offset.X + 100) / session.Model.Options.Value.Scale,
                    Is.EqualTo(400).Within(0.001));
                Assert.That(session.Content.Offset.Y, Is.EqualTo(200));
            });
        }
    }

    [AvaloniaTest]
    [TestCase(false)]
    [TestCase(true)]
    public async Task Windows_touchpad_zoom_zooms_like_a_pinch(bool ruler)
    {
        using TimelineSession session = await TimelineSession.CreateAsync(null, false);
        double scale = 1;
        // Both steps start from a whole offset: from a fractional one the view zooms around the panel's
        // pixel-rounded position, a few thousandths of a pixel away, whatever the input.
        foreach (int delta in new[] { 120, -60 })
        {
            double x = session.WindowsTouchpadZoom(delta, ruler);
            scale *= Math.Pow(1.2, delta / 120.0);
            Assert.Multiple(() =>
            {
                Assert.That(session.Model.Options.Value.Scale, Is.EqualTo(scale).Within(0.0001));
                Assert.That((session.Content.Offset.X + x) / session.Model.Options.Value.Scale,
                    Is.EqualTo(300 + x).Within(0.001));
                Assert.That(session.Content.Offset.Y, Is.EqualTo(200));
            });
        }
    }

    [AvaloniaTest]
    public async Task Touchpad_pinch_clamps_and_ignores_invalid_magnification()
    {
        using TimelineSession session = await TimelineSession.CreateAsync(null, false);
        session.Pinch(1000, ruler: false);
        Assert.That(session.Model.Options.Value.Scale, Is.EqualTo(TimelineOptions.MaxScale));

        for (int i = 0; i < 10 && session.Model.Options.Value.Scale > TimelineOptions.MinScale; i++)
        {
            session.Pinch(-0.99, ruler: false);
        }
        Assert.That(session.Model.Options.Value.Scale, Is.EqualTo(TimelineOptions.MinScale));

        session.ResetOffset();
        foreach (double delta in new[] { -1, -2, double.NaN })
        {
            PointerDeltaEventArgs args = session.Pinch(delta, ruler: false);
            Assert.Multiple(() =>
            {
                Assert.That(args.Handled, Is.True);
                Assert.That(session.Model.Options.Value.Scale, Is.EqualTo(1));
                Assert.That(session.Content.Offset, Is.EqualTo(new Vector(300, 200)));
            });
        }
    }

    [AvaloniaTest]
    [TestCase(false, true)]
    [TestCase(false, false)]
    [TestCase(true, true)]
    [TestCase(true, false)]
    public async Task Touch_pinch_zooms_in_and_out_around_the_fingers(bool ruler, bool zoomIn)
    {
        using TimelineSession session = await TimelineSession.CreateAsync(null, false);
        double initial = zoomIn ? 60 : 100;
        double final = zoomIn ? 100 : 60;
        Point firstStart = PinchPoint(ruler, 100 - initial / 2);
        Point secondStart = PinchPoint(ruler, 100 + initial / 2);
        Point firstEnd = PinchPoint(ruler, 100 - final / 2);
        Point secondEnd = PinchPoint(ruler, 100 + final / 2);
        (IHeadlessTouchPointer first, IHeadlessTouchPointer second) =
            session.BeginTouch(ruler, firstStart, secondStart);

        // The recognizer reports a cumulative scale, so one finger moving already scales by the distance it reached.
        session.MoveTouch(ruler, first, firstEnd);
        AssertTimelineZoom(session, Math.Abs(secondStart.X - firstEnd.X) / initial);

        session.MoveTouch(ruler, second, secondEnd);
        AssertTimelineZoom(session, final / initial);

        session.EndTouch(ruler, first, firstEnd);
        session.EndTouch(ruler, second, secondEnd);
    }

    [AvaloniaTest]
    [TestCase(false)]
    [TestCase(true)]
    public async Task Pinch_ended_starts_the_next_touch_gesture_from_scale_one(bool ruler)
    {
        using TimelineSession session = await TimelineSession.CreateAsync(null, false);
        (IHeadlessTouchPointer first, IHeadlessTouchPointer second) =
            session.BeginTouch(ruler, PinchPoint(ruler, 70), PinchPoint(ruler, 130));
        session.MoveTouch(ruler, first, PinchPoint(ruler, 50));
        session.MoveTouch(ruler, second, PinchPoint(ruler, 150));
        AssertTimelineZoom(session, 100d / 60d);
        session.EndTouch(ruler, first, PinchPoint(ruler, 50));
        session.EndTouch(ruler, second, PinchPoint(ruler, 150));

        session.ResetOffset();
        // A new gesture pinching to half the distance scales by 1/2, not by 1/2 of the last cumulative scale.
        (first, second) = session.BeginTouch(ruler, PinchPoint(ruler, 50), PinchPoint(ruler, 150));
        session.MoveTouch(ruler, first, PinchPoint(ruler, 75));
        session.MoveTouch(ruler, second, PinchPoint(ruler, 125));
        AssertTimelineZoom(session, 0.5);

        session.EndTouch(ruler, first, PinchPoint(ruler, 75));
        session.EndTouch(ruler, second, PinchPoint(ruler, 125));
    }

    [AvaloniaTest]
    [TestCase(false)]
    [TestCase(true)]
    public async Task Pinch_clamps_scale_and_ignores_invalid_scale_values(bool ruler)
    {
        using TimelineSession session = await TimelineSession.CreateAsync(null, false);
        Point origin = PinchPoint(ruler, 100);

        foreach (double invalid in new[] { 0d, -1d, double.NaN, double.PositiveInfinity, double.NegativeInfinity })
        {
            PinchEventArgs args = session.RaisePinch(ruler, invalid, origin);
            Assert.Multiple(() =>
            {
                Assert.That(args.Handled, Is.True);
                Assert.That(session.Model.Options.Value.Scale, Is.EqualTo(1));
                Assert.That(session.Content.Offset, Is.EqualTo(new Vector(300, 200)));
            });
        }

        session.RaisePinch(ruler, 1.5, origin);
