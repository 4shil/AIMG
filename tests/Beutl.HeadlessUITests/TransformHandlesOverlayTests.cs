using System.Reactive.Linq;

using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.NUnit;
using Avalonia.Input;

using Beutl.Controls;
using Beutl.Editor.Services;
using Beutl.Extensibility;
using Beutl.Graphics;
using Beutl.Graphics.Effects;
using Beutl.Graphics.Rendering;
using Beutl.Graphics.Shapes;
using Beutl.Graphics.Transformation;
using Beutl.Graphics.Transitions;
using Beutl.Media;
using Beutl.ProjectSystem;
using Beutl.Testing.Headless;
using Beutl.ViewModels;
using Beutl.Views;

using Microsoft.Extensions.DependencyInjection;

using AvaPoint = Avalonia.Point;
using BtlPoint = Beutl.Graphics.Point;
using BtlRect = Beutl.Graphics.Rect;
using BtlSize = Beutl.Graphics.Size;
using TextBlock = Beutl.Graphics.Shapes.TextBlock;

namespace Beutl.HeadlessUITests;

// The preview's blue transform box sits on what the selected drawable draws, which is also what the white
// boundary outlines, rather than on its layout box.
[NonParallelizable]
[TestFixture]
public class TransformHandlesOverlayTests
{
    public enum Content
    {
        // A drop shadow extends what the ellipse draws to the bottom right of its layout box.
        ShadowedEllipse,
        // A blur extends what the rectangle draws on every side, and the rectangle is turned.
        TurnedBlurredRect,
        // Glyphs fill less than the text's line box.
        Text,
        // The transform is a lone TranslateTransform rather than a group, which the first drag wraps.
        LoneTranslate,
        // The group scales after it translates, with a uniform Scale of its own, as projects written by hand or
        // by an agent can lay it out: [Scale, Translate] rather than the handles' own [Translate, Rotation, Scale].
        ScaledAfterTranslate,
        // A box a couple of pixels tall, whose corner handles overlap.
        Thin,
        // Turned and drawn at twice its size, in the handles' own [Translate, Rotation, Scale] layout.
        ScaledAndTurned,
        // A transform effect applied to its target has no bounds of its own, so its boundary is the whole frame.
        FillsTheFrame,
    }

    [AvaloniaTest]
    public async Task Rotation_feedback_tracks_snap_targets_and_is_silent_for_free_rotation_and_undo()
    {
        TestGpu.RequireAnyDevice();
        await TestReset.ResetShellAsync();
        (EditViewModel editor, PlayerView view, Window window, Drawable drawable) = await OpenPreview(Content.TurnedBlurredRect);
        try
        {
            using var feedback = new HapticFeedbackRecorder();
            TransformHandlesOverlay overlay = view.transformHandlesOverlay;
            AvaPoint pivot = overlay.PivotImage;
            AvaPoint corner = Corners(overlay)[0];
            Avalonia.Vector radial = corner - pivot;
            AvaPoint start = corner + radial / radial.Length * 12;
            Assert.That(overlay.HitTest(start), Is.EqualTo(TransformHandlesOverlay.HandleKind.Rotate));
            RotationTransform rotation = ((TransformGroup)drawable.Transform.Value!).Children.OfType<RotationTransform>().Single();
            window.MouseMove(ToWindow(view, window, start));
            window.MouseDown(ToWindow(view, window, start), MouseButton.Left, RawInputModifiers.Shift);

            Move(1, true, -30, 0);
            Move(3, true, -30, 0);
            Move(16, true, -15, 1);
            Move(18, true, -15, 1);
            Move(1, true, -30, 2); // Returning to the starting step after leaving it should pulse.
            Move(29, true, 0, 3);
            Move(32, false, 2, 3);
            Move(32, true, 0, 4);
            window.MouseUp(ToWindow(view, window, At(32)), MouseButton.Left);
            await RenderPreview(editor);
            HeadlessCapture.SaveIfRequested(window, nameof(TransformHandlesOverlayTests), "rotation-haptic");
            Assert.That(feedback.Pulses, Is.EqualTo(Enumerable.Repeat(HapticFeedbackKind.Alignment, 4)));
            editor.HistoryManager.Undo();
            Assert.That(rotation.Rotation.Value, Is.EqualTo(-30).Within(0.01));
            editor.HistoryManager.Redo();
            Assert.That(rotation.Rotation.Value, Is.EqualTo(0).Within(0.01));
            Assert.That(feedback.Pulses, Has.Count.EqualTo(4));

            AvaPoint At(double degrees)
            {
                double radians = degrees * Math.PI / 180;
                Avalonia.Vector v = start - pivot;
                return pivot + new Avalonia.Vector(v.X * Math.Cos(radians) - v.Y * Math.Sin(radians),
                    v.X * Math.Sin(radians) + v.Y * Math.Cos(radians));
            }

            void Move(double degrees, bool shift, float expected, int pulses)
            {
                window.MouseMove(ToWindow(view, window, At(degrees)), RawInputModifiers.LeftMouseButton
                    | (shift ? RawInputModifiers.Shift : RawInputModifiers.None));
                Assert.That(rotation.Rotation.Value, Is.EqualTo(expected).Within(0.01));
                Assert.That(feedback.Pulses, Has.Count.EqualTo(pulses));
            }
        }
        finally { window.Close(); }
    }

    [AvaloniaTest]
    [TestCase(Content.ShadowedEllipse)]
    [TestCase(Content.TurnedBlurredRect)]
    [TestCase(Content.Text)]
    public async Task Transform_box_spans_what_the_drawable_draws(Content content)
    {
        TestGpu.RequireAnyDevice();
        (EditViewModel editor, PlayerView view, Window window, Drawable drawable) = await OpenPreview(content);
        try
        {
            TransformHandlesOverlay overlay = view.transformHandlesOverlay;
            BtlRect boundary = await GetBoundary(editor, drawable);

            Assert.That(overlay.Drawable, Is.SameAs(drawable));
            AvaPoint[] corners = Corners(overlay);
            Assert.Multiple(() =>
            {
                // The box's axis-aligned extent is the boundary, in the preview image's coordinates.
                Assert.That(corners.Min(p => p.X), Is.EqualTo(boundary.Left * overlay.FrameScale).Within(0.05));
                Assert.That(corners.Min(p => p.Y), Is.EqualTo(boundary.Top * overlay.FrameScale).Within(0.05));
                Assert.That(corners.Max(p => p.X), Is.EqualTo(boundary.Right * overlay.FrameScale).Within(0.05));
                Assert.That(corners.Max(p => p.Y), Is.EqualTo(boundary.Bottom * overlay.FrameScale).Within(0.05));
                if (content == Content.TurnedBlurredRect)
                {
                    Avalonia.Vector top = corners[1] - corners[0];
                    Assert.That(Math.Atan2(top.Y, top.X) * 180 / Math.PI, Is.EqualTo(-30).Within(0.01),
                        "The box turns with the drawable instead of standing upright like the boundary.");
                }
            });
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaTest]
    [TestCase(Content.ShadowedEllipse, 2, 40.0, 24.0)]
    [TestCase(Content.TurnedBlurredRect, 0, -30.0, -20.0)]
    [TestCase(Content.ScaledAfterTranslate, 2, 40.0, 24.0)]
    [TestCase(Content.FillsTheFrame, 2, 40.0, 24.0)]
    public async Task Dragging_a_corner_takes_it_to_the_pointer_and_keeps_the_opposite_corner(
        Content content, int grabbed, double dx, double dy)
    {
        TestGpu.RequireAnyDevice();
        (EditViewModel editor, PlayerView view, Window window, _) = await OpenPreview(content);
        try
        {
            TransformHandlesOverlay overlay = view.transformHandlesOverlay;
            AvaPoint[] before = Corners(overlay);
            int opposite = (grabbed + 2) % 4;
            AvaPoint from = before[grabbed];
            AvaPoint to = from + new Avalonia.Vector(dx, dy);
            Assert.That(overlay.HitTest(from), Is.EqualTo(grabbed == 0
                ? TransformHandlesOverlay.HandleKind.TopLeft
                : TransformHandlesOverlay.HandleKind.BottomRight));

            window.MouseDown(ToWindow(view, window, from), MouseButton.Left);
            window.MouseMove(ToWindow(view, window, to), RawInputModifiers.LeftMouseButton);
            window.MouseUp(ToWindow(view, window, to), MouseButton.Left);
            await RenderPreview(editor);

            AvaPoint[] after = Corners(overlay);
            Assert.Multiple(() =>
            {
                Assert.That(after[grabbed].X, Is.EqualTo(to.X).Within(0.5), "grabbed corner X");
                Assert.That(after[grabbed].Y, Is.EqualTo(to.Y).Within(0.5), "grabbed corner Y");
                Assert.That(after[opposite].X, Is.EqualTo(before[opposite].X).Within(0.5), "opposite corner X");
                Assert.That(after[opposite].Y, Is.EqualTo(before[opposite].Y).Within(0.5), "opposite corner Y");
            });
        }
        finally
        {
            window.Close();
        }
    }

    // The turned rectangle's box starts at (-24, -24) in its own space, so the opposite edge is not where an
    // anchor taken from the origin would put it.
    [AvaloniaTest]
    [TestCase(false)]
    [TestCase(true)]
    public async Task Dragging_an_edge_takes_it_to_the_pointer_and_keeps_the_opposite_edge(bool shift)
    {
        TestGpu.RequireAnyDevice();
        (EditViewModel editor, PlayerView view, Window window, _) = await OpenPreview(Content.TurnedBlurredRect);
        try
        {
            TransformHandlesOverlay overlay = view.transformHandlesOverlay;
            AvaPoint[] before = Corners(overlay);
            // Pull the right edge 30 px outward along the turned box's width.
            Avalonia.Vector across = before[1] - before[0];
            AvaPoint from = Midpoint(before[1], before[2]);
            AvaPoint to = from + (across / across.Length * 30);
            Assert.That(overlay.HitTest(from), Is.EqualTo(TransformHandlesOverlay.HandleKind.Right));

            RawInputModifiers modifiers = shift ? RawInputModifiers.Shift : RawInputModifiers.None;
            window.MouseDown(ToWindow(view, window, from), MouseButton.Left, modifiers);
            window.MouseMove(ToWindow(view, window, to), RawInputModifiers.LeftMouseButton | modifiers);
            window.MouseUp(ToWindow(view, window, to), MouseButton.Left, modifiers);
            await RenderPreview(editor);

            AvaPoint[] after = Corners(overlay);
            AvaPoint grabbed = Midpoint(after[1], after[2]);
            AvaPoint opposite = Midpoint(after[3], after[0]);
            AvaPoint oppositeBefore = Midpoint(before[3], before[0]);
            double widthRatio = AvaPoint.Distance(after[0], after[1]) / across.Length;
            double heightRatio = AvaPoint.Distance(after[0], after[3]) / AvaPoint.Distance(before[0], before[3]);
            Assert.Multiple(() =>
            {
                Assert.That(grabbed.X, Is.EqualTo(to.X).Within(0.5), "grabbed edge X");
                Assert.That(grabbed.Y, Is.EqualTo(to.Y).Within(0.5), "grabbed edge Y");
                Assert.That(opposite.X, Is.EqualTo(oppositeBefore.X).Within(0.5), "opposite edge X");
                Assert.That(opposite.Y, Is.EqualTo(oppositeBefore.Y).Within(0.5), "opposite edge Y");
                // Shift scales the height by the width's ratio; without it only the width changes.
                Assert.That(heightRatio, Is.EqualTo(shift ? widthRatio : 1).Within(0.005), "height ratio");
            });
        }
        finally
        {
            window.Close();
        }
    }

    // Pressing a corner of a box too thin to keep its handles apart takes the corner pressed, not the first one
    // listed: a bottom handle taken for a top one flips the box.
    [AvaloniaTest]
    public async Task Pressing_a_handle_of_a_thin_box_takes_the_nearest_handle()
    {
        TestGpu.RequireAnyDevice();
        (_, PlayerView view, Window window, _) = await OpenPreview(Content.Thin);
        try
        {
            TransformHandlesOverlay overlay = view.transformHandlesOverlay;
            AvaPoint[] corners = Corners(overlay);
            Assert.That(AvaPoint.Distance(corners[1], corners[2]), Is.LessThan(6),
                "The top and bottom handles have to overlap for this test to mean anything.");
            Assert.Multiple(() =>
            {
                Assert.That(overlay.HitTest(corners[0]), Is.EqualTo(TransformHandlesOverlay.HandleKind.TopLeft));
                Assert.That(overlay.HitTest(corners[1]), Is.EqualTo(TransformHandlesOverlay.HandleKind.TopRight));
                Assert.That(overlay.HitTest(corners[2]), Is.EqualTo(TransformHandlesOverlay.HandleKind.BottomRight));
                Assert.That(overlay.HitTest(corners[3]), Is.EqualTo(TransformHandlesOverlay.HandleKind.BottomLeft));
            });
        }
        finally
        {
            window.Close();
        }
    }

    // The wrapping group goes into the document, so undo restores the lone transform.
    [AvaloniaTest]
    public async Task Dragging_a_corner_of_a_drawable_with_a_lone_transform_wraps_it_and_undo_restores_it()
    {
        TestGpu.RequireAnyDevice();
        (EditViewModel editor, PlayerView view, Window window, Drawable drawable) = await OpenPreview(Content.LoneTranslate);
        try
        {
            Transform lone = drawable.Transform.Value!;
            TransformHandlesOverlay overlay = view.transformHandlesOverlay;
            AvaPoint[] before = Corners(overlay);
            AvaPoint to = before[2] + new Avalonia.Vector(30, 20);

            window.MouseDown(ToWindow(view, window, before[2]), MouseButton.Left);
            window.MouseMove(ToWindow(view, window, to), RawInputModifiers.LeftMouseButton);
            window.MouseUp(ToWindow(view, window, to), MouseButton.Left);
            await RenderPreview(editor);
