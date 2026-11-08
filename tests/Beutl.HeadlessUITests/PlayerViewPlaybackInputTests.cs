using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.NUnit;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media.Imaging;

using Beutl.Editor;
using Beutl.Editor.Services;
using Beutl.Extensibility;
using Beutl.Graphics.Rendering;
using Beutl.Graphics.Shapes;
using Beutl.Graphics.Transformation;
using Beutl.Graphics3D;
using Beutl.Graphics3D.Camera;
using Beutl.Graphics3D.Gizmo;
using Beutl.Graphics3D.Primitives;
using Beutl.Media;
using Beutl.Media.Source;
using Beutl.Models;
using Beutl.ProjectSystem;
using Beutl.Serialization;
using Beutl.Testing.Headless;
using Beutl.ViewModels;
using Beutl.Views;

using Microsoft.Extensions.DependencyInjection;

using Bitmap = Beutl.Media.Bitmap;
using Vector3 = System.Numerics.Vector3;

namespace Beutl.HeadlessUITests;

[NonParallelizable]
[TestFixture]
public partial class PlayerViewPlaybackInputTests
{
    [AvaloniaTest]
    [TestCase(MouseButton.Left, false)]
    [TestCase(MouseButton.Left, true)]
    [TestCase(MouseButton.Middle, false)]
    public async Task Preview_input_during_playback_does_not_wait_for_the_render_thread(MouseButton button, bool handMode)
    {
        EditViewModel editor = await OpenEditor();
        var view = new PlayerView { DataContext = editor.Player };
        var window = new Window { Content = view, Width = 800, Height = 600 };
        using var release = new CancellationTokenSource();
        Task? render = null;
        try
        {
            await PreparePreview(view, window);

            editor.Player.IsMoveMode.Value = !handMode;
            editor.Player.IsHandMode.Value = handMode;
            editor.Player.IsPlaying.Value = true;
            HeadlessTestHelpers.Render();
            var selection = editor.GetRequiredService<IEditorSelection>();
            object? selected = selection.SelectedObject.Value;
            var startMatrix = editor.Player.FrameMatrix.Value;
            Point point = PreviewCenter(view, window);

            // Playback occupies the render dispatcher until its producer exits. Keep it busy in the
            // same way, with an independent deadline so a synchronous hit-test fails without hanging.
            render = await BlockRenderThreadAsync(release);
            release.CancelAfter(TimeSpan.FromSeconds(2));

            window.MouseDown(point, button);
            bool returnedWhileRendering = !release.IsCancellationRequested;
            if (handMode || button == MouseButton.Middle)
                window.MouseMove(point + new Vector(20, 10), button == MouseButton.Middle
                    ? RawInputModifiers.MiddleMouseButton : RawInputModifiers.LeftMouseButton);
            window.MouseUp(point + new Vector(20, 10), button);

            Assert.Multiple(() =>
            {
                Assert.That(returnedWhileRendering, Is.True, "Preview input must return while the playback producer still owns the render thread.");
                Assert.That(editor.Player.IsPlaying.Value, Is.True);
                Assert.That(selection.SelectedObject.Value, Is.SameAs(selected));
                if (handMode || button == MouseButton.Middle)
                    Assert.That(editor.Player.FrameMatrix.Value, Is.Not.EqualTo(startMatrix), "Panning must remain available during playback.");
            });
            Capture(window, $"playing-{button}-{handMode}");
        }
        finally
        {
            release.Cancel();
            if (render is not null)
                await render.WaitAsync(TimeSpan.FromSeconds(5));
            await editor.Player.Pause();
            window.Close();
        }
    }

    [AvaloniaTest]
    [TestCase(MouseButton.Left, false)]
    [TestCase(MouseButton.Right, false)]
    [TestCase(MouseButton.Left, true)]
    [TestCase(MouseButton.Right, true)]
    public async Task Camera_input_during_playback_does_not_wait_for_the_render_thread(MouseButton button, bool selectedScene)
    {
        EditViewModel editor = await OpenEditor();
        Scene3D? scene = selectedScene ? await Add3DScene(editor) : null;
        var selection = editor.GetRequiredService<IEditorSelection>();
        selection.Select(selectedScene ? editor.Scene.Children.Single() : null);
        if (scene != null)
        {
            scene.GizmoTarget.Value = scene.Objects.Single().Id.Value;
            scene.GizmoMode.Value = GizmoMode.Translate;
        }
        var view = new PlayerView { DataContext = editor.Player };
        var window = new Window { Content = view, Width = 800, Height = 600 };
        using var release = new CancellationTokenSource();
        Task? render = null;
        try
        {
            await PreparePreview(view, window);
            editor.Player.IsMoveMode.Value = false;
            editor.Player.IsCameraMode.Value = true;
            editor.Player.IsPlaying.Value = true;
            HeadlessTestHelpers.Render();
            object? selected = selection.SelectedObject.Value;
            Vector3? target = scene?.Camera.Value?.Target.Value;
            Vector3? position = scene?.Objects.Single().Position.Value;
            Point point = PreviewCenter(view, window);

            render = await BlockRenderThreadAsync(release);
            release.CancelAfter(TimeSpan.FromSeconds(2));

            window.MouseDown(point, button);
            bool returnedWhileRendering = !release.IsCancellationRequested;
            window.MouseMove(point + new Vector(20, 10), HeldButton(button));
            window.MouseUp(point, button);

            Assert.Multiple(() =>
            {
                Assert.That(returnedWhileRendering, Is.True, "Camera input must not wait for playback to release the render thread.");
                Assert.That(selection.SelectedObject.Value, Is.SameAs(selected));
                Assert.That(editor.Player.IsPlaying.Value, Is.True);
                if (scene != null)
                {
                    Assert.That(scene.Camera.Value!.Target.Value, Is.EqualTo(target!.Value));
                    Assert.That(scene.Objects.Single().Position.Value, Is.EqualTo(position!.Value));
                }
            });
            Capture(window, $"camera-playing-{button}-{selectedScene}");
        }
        finally
        {
            release.Cancel();
            if (render is not null) await render.WaitAsync(TimeSpan.FromSeconds(5));
            await editor.Player.Pause();
            window.Close();
        }
    }

    [AvaloniaTest]
    [TestCase(MouseButton.Left)]
    [TestCase(MouseButton.Right)]
    public async Task Playback_start_finishes_an_active_camera_drag(MouseButton button)
    {
        EditViewModel editor = await OpenEditor();
        Scene3D scene = await Add3DScene(editor);
        Object3D cube = scene.Objects.Single();
        var camera = scene.Camera.Value!;
        editor.GetRequiredService<IEditorSelection>().Select(editor.Scene.Children.Single());
        var view = new PlayerView { DataContext = editor.Player };
        var window = new Window { Content = view, Width = 800, Height = 600 };
        using var release = new CancellationTokenSource();
        Task? render = null;
        Point point = default;
        RawInputModifiers modifiers = HeldButton(button);
        try
        {
            await PreparePreview(view, window);
            editor.Player.IsMoveMode.Value = false;
            editor.Player.IsCameraMode.Value = true;
            point = PreviewCenter(view, window);
            Vector3 originalPosition = cube.Position.Value;
            Vector3 originalTarget = camera.Target.Value;

            window.MouseDown(point, button);
            window.MouseMove(point + new Vector(12, 8), modifiers);
            Vector3 position = cube.Position.Value;
            Vector3 target = camera.Target.Value;
            Assert.That(button == MouseButton.Left ? position != originalPosition : target != originalTarget,
                Is.True, "The drag must actually edit the object or camera before playback starts.");

            editor.Player.IsPlaying.Value = true;
            HeadlessTestHelpers.Settle();
            render = await BlockRenderThreadAsync(release);
            release.CancelAfter(TimeSpan.FromSeconds(2));

            window.MouseMove(point + new Vector(40, 25), modifiers);
            bool returnedWhileRendering = !release.IsCancellationRequested;
            Assert.Multiple(() =>
            {
                Assert.That(returnedWhileRendering, Is.True, "An existing drag must not query the renderer during playback.");
                Assert.That(cube.Position.Value, Is.EqualTo(position));
                Assert.That(camera.Target.Value, Is.EqualTo(target));
            });

            release.Cancel();
            await render.WaitAsync(TimeSpan.FromSeconds(5));
            editor.Player.IsPlaying.Value = false;
            HeadlessTestHelpers.Settle();
            window.MouseMove(point + new Vector(60, 35), modifiers);
            window.MouseUp(point, button);
            Assert.Multiple(() =>
            {
                Assert.That(cube.Position.Value, Is.EqualTo(position), "The old drag must not resume after playback stops.");
                Assert.That(camera.Target.Value, Is.EqualTo(target));
            });

            editor.HistoryManager.Undo();
            Assert.Multiple(() =>
            {
                Assert.That(cube.Position.Value, Is.EqualTo(originalPosition));
                Assert.That(camera.Target.Value, Is.EqualTo(originalTarget), "Playback must finish the edit as one undoable gesture.");
            });
        }
        finally
        {
            release.Cancel();
            if (render is not null) await render.WaitAsync(TimeSpan.FromSeconds(5));
            window.MouseUp(point, button);
            await editor.Player.Pause();
            window.Close();
        }
    }

    [AvaloniaTest]
    [TestCase(PhysicalKey.W)]
    [TestCase(PhysicalKey.A)]
    [TestCase(PhysicalKey.S)]
    [TestCase(PhysicalKey.D)]
    [TestCase(PhysicalKey.Q)]
    [TestCase(PhysicalKey.E)]
    public async Task Playback_start_stops_camera_key_movement(PhysicalKey key)
    {
        EditViewModel editor = await OpenEditor();
        Scene3D scene = await Add3DScene(editor);
        var camera = scene.Camera.Value!;
        editor.GetRequiredService<IEditorSelection>().Select(editor.Scene.Children.Single());
        var view = new PlayerView { DataContext = editor.Player };
        var window = new Window { Content = view, Width = 800, Height = 600 };
        Point point = default;
        try
        {
            await PreparePreview(view, window);
            editor.Player.IsMoveMode.Value = false;
            editor.Player.IsCameraMode.Value = true;
            point = PreviewCenter(view, window);
            Vector3 originalPosition = camera.Position.Value;
            window.MouseDown(point, MouseButton.Right);
            window.KeyPressQwerty(key, RawInputModifiers.None);
            for (int i = 0; i < 40 && camera.Position.Value == originalPosition; i++)
            {
                await Task.Delay(25);
                HeadlessTestHelpers.Settle();
            }
            Assert.That(camera.Position.Value, Is.Not.EqualTo(originalPosition), "The movement timer must be running before playback.");

            editor.Player.IsPlaying.Value = true;
            HeadlessTestHelpers.Settle();
            Vector3 position = camera.Position.Value;
            await Task.Delay(80);
            HeadlessTestHelpers.Settle();
            Assert.That(camera.Position.Value, Is.EqualTo(position));

            editor.Player.IsPlaying.Value = false;
            HeadlessTestHelpers.Settle();
            await Task.Delay(80);
            HeadlessTestHelpers.Settle();
            Assert.That(camera.Position.Value, Is.EqualTo(position), "Held movement keys must not restart the old session after playback stops.");
        }
        finally
        {
            window.KeyReleaseQwerty(key, RawInputModifiers.None);
            window.MouseUp(point, MouseButton.Right);
            await editor.Player.Pause();
            window.Close();
        }
    }

    [AvaloniaTest]
    [TestCase(MouseButton.Left)]
    [TestCase(MouseButton.Right)]
    public async Task Camera_drag_is_available_after_playback_stops(MouseButton button)
    {
        EditViewModel editor = await OpenEditor();
        Scene3D scene = await Add3DScene(editor);
        Object3D cube = scene.Objects.Single();
        var camera = scene.Camera.Value!;
        editor.GetRequiredService<IEditorSelection>().Select(editor.Scene.Children.Single());
        var view = new PlayerView { DataContext = editor.Player };
        var window = new Window { Content = view, Width = 800, Height = 600 };
        Point point = default;
        try
        {
            await PreparePreview(view, window);
            editor.Player.IsMoveMode.Value = false;
            editor.Player.IsCameraMode.Value = true;
            editor.Player.IsPlaying.Value = true;
            HeadlessTestHelpers.Settle();
            editor.Player.IsPlaying.Value = false;
            HeadlessTestHelpers.Settle();
            point = PreviewCenter(view, window);
            Vector3 position = cube.Position.Value;
            Vector3 target = camera.Target.Value;
            window.MouseDown(point, button);
            window.MouseMove(point + new Vector(20, 10), HeldButton(button));
            window.MouseUp(point, button);

            Assert.That(button == MouseButton.Left ? cube.Position.Value != position : camera.Target.Value != target,
                Is.True, "Object selection and camera control must be available while paused.");
            Capture(window, $"camera-stopped-{button}");
        }
        finally
        {
            window.MouseUp(point, button);
            window.Close();
        }
    }

    [AvaloniaTest]
    [TestCase(true)]
    [TestCase(false)]
    public async Task The_wheel_dollies_the_camera(bool selectedScene)
    {
        EditViewModel editor = await OpenEditor();
        Scene3D scene = await Add3DScene(editor);
        var camera = scene.Camera.Value!;
        editor.GetRequiredService<IEditorSelection>().Select(
            selectedScene ? editor.Scene.Children.Single() : null);
        var view = new PlayerView { DataContext = editor.Player };
        var window = new Window { Content = view, Width = 800, Height = 600 };
        try
        {
            await PreparePreview(view, window);
            editor.Player.IsMoveMode.Value = false;
            editor.Player.IsCameraMode.Value = true;
            Vector3 position = camera.Position.Value;
            Vector3 target = camera.Target.Value;

            window.MouseWheel(PreviewCenter(view, window), new Vector(0, 1));

            Vector3 movement = camera.Position.Value - position;
            Assert.Multiple(() =>
            {
                Assert.That(movement, Is.Not.EqualTo(Vector3.Zero), "The wheel must move the camera.");
                Assert.That(Vector3.Distance(camera.Target.Value - target, movement), Is.LessThan(1e-3f),
                    "The target moves with the camera.");
            });

            editor.HistoryManager.Undo();
            Assert.Multiple(() =>
            {
                Assert.That(camera.Position.Value, Is.EqualTo(position));
                Assert.That(camera.Target.Value, Is.EqualTo(target));
            });
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaTest]
    public async Task Wheel_steps_close_together_are_one_history_entry()
    {
        EditViewModel editor = await OpenEditor();
        Scene3D scene = await Add3DScene(editor);
        var camera = scene.Camera.Value!;
        editor.GetRequiredService<IEditorSelection>().Select(editor.Scene.Children.Single());
        var view = new PlayerView { DataContext = editor.Player };
        var window = new Window { Content = view, Width = 800, Height = 600 };
        try
        {
            await PreparePreview(view, window);
            editor.Player.IsMoveMode.Value = false;
            editor.Player.IsCameraMode.Value = true;
            editor.HistoryManager.Commit();
            int entries = editor.HistoryManager.UndoCount;
            Vector3 position = camera.Position.Value;
            Point point = PreviewCenter(view, window);

            window.MouseWheel(point, new Vector(0, 1));
            window.MouseWheel(point, new Vector(0, 1));
            window.MouseWheel(point, new Vector(0, 1));
            await HeadlessTestHelpers.WaitUntilAsync(() => editor.HistoryManager.UndoCount > entries);

            Assert.That(editor.HistoryManager.UndoCount, Is.EqualTo(entries + 1));
            Assert.That(camera.Position.Value, Is.Not.EqualTo(position));
            editor.HistoryManager.Undo();
            Assert.That(camera.Position.Value, Is.EqualTo(position));
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaTest]
    [TestCase(false)]
    [TestCase(true)]
    public async Task A_wheel_step_drops_cached_frames_before_it_is_recorded(bool orthographic)
    {
        EditViewModel editor = await OpenEditor();
        Scene3D scene = await Add3DScene(editor);
        if (orthographic)
            scene.Camera.Value = new OrthographicCamera();
        editor.GetRequiredService<IEditorSelection>().Select(editor.Scene.Children.Single());
        var view = new PlayerView { DataContext = editor.Player };
        var window = new Window { Content = view, Width = 800, Height = 600 };
        try
        {
            await PreparePreview(view, window);
            editor.Player.IsMoveMode.Value = false;
            editor.Player.IsCameraMode.Value = true;
            editor.HistoryManager.Commit();
            int entries = editor.HistoryManager.UndoCount;
            FrameCacheManager cache = editor.FrameCacheManager.Value;
            cache.IsEnabled = true;
            cache.Clear();
            // The playhead is at 0; the frame at 30 is one the preview does not render again during the test.
            using (Ref<Bitmap> stale = Ref<Bitmap>.Create(new Bitmap(16, 16)))
            {
                cache.Add(0, stale);
                cache.Add(30, stale);
            }

            window.MouseWheel(PreviewCenter(view, window), new Vector(0, 1));

            Assert.Multiple(() =>
            {
                Assert.That(editor.HistoryManager.UndoCount, Is.EqualTo(entries), "The step is not recorded yet.");
                Assert.That(HoldsStaleFrame(cache, 0), Is.False);
                Assert.That(HoldsStaleFrame(cache, 30), Is.False);
            });
        }
        finally
        {
            window.Close();
        }
    }

    private static bool HoldsStaleFrame(FrameCacheManager cache, int frame)
    {
        if (!cache.TryGet(frame, out Ref<Bitmap>? cached))
            return false;

        using (cached)
            return cached.Value.Width == 16;
    }

    [AvaloniaTest]
    public async Task Closing_the_preview_records_the_last_wheel_step()
    {
        EditViewModel editor = await OpenEditor();
        await Add3DScene(editor);
        editor.GetRequiredService<IEditorSelection>().Select(editor.Scene.Children.Single());
        var view = new PlayerView { DataContext = editor.Player };
        var window = new Window { Content = view, Width = 800, Height = 600 };
        int entries;
        try
