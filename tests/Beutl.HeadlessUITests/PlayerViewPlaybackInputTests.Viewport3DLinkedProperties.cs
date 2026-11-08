using System.Numerics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.NUnit;
using Avalonia.Input;
using Beutl.Animation;
using Beutl.Composition;
using Beutl.Editor.PropertyEditors;
using Beutl.Editor.Services;
using Beutl.Engine.Expressions;
using Beutl.Graphics3D;
using Beutl.Graphics3D.Camera;
using Beutl.Graphics3D.Gizmo;
using Beutl.Graphics3D.Lighting;
using Beutl.Graphics3D.Primitives;
using Beutl.Language;
using Beutl.ProjectSystem;
using Beutl.Services;
using Beutl.Testing.Headless;
using Beutl.ViewModels;
using Beutl.Views;
using Microsoft.Extensions.DependencyInjection;
using Vector = Avalonia.Vector;

namespace Beutl.HeadlessUITests;

public partial class PlayerViewPlaybackInputTests
{
    [AvaloniaTest]
    public async Task Translate_drag_of_a_linked_cube_moves_the_followed_position()
    {
        EditViewModel editor = await OpenEditor();
        Scene3D scene = await Add3DScene(editor);
        (Cube3D a, Cube3D b, string link) = AddLinkedCubes(
            scene, "Position", new Vector3(-150, 0, 0), new Vector3(150, 0, 0));
        editor.HistoryManager.Commit("test setup");
        editor.HistoryManager.Clear();

        var (view, window) = await OpenCameraPreviewAsync(editor);
        try
        {
            editor.Player.SelectGizmoMode(GizmoMode.Translate);
            editor.Player.Set3DSelection(scene, [a], primary: a);
            await PreparePreview(view, window);

            Vector3 aStored = a.Position.Value;
            Vector3 start = b.Position.Value;
            int beforeUndo = editor.HistoryManager.UndoCount;
            Point point = ProjectCubePoint(editor, scene, a, view, window, new Vector3(60, 60, 0));

            DragWithMoves(window, point, new Vector(60, 0));

            Assert.Multiple(() =>
            {
                Assert.That(b.Position.Value.X, Is.GreaterThan(start.X));
                Assert.That(b.Position.Value.Y, Is.EqualTo(start.Y));
                Assert.That(b.Position.Value.Z, Is.EqualTo(start.Z));
                Assert.That(a.Position.Value, Is.EqualTo(aStored), "The source keeps its stored value.");
                Assert.That(a.Position.Expression?.ExpressionString, Is.EqualTo(link));
                Assert.That(a.Position.Evaluate(new EvaluationContext(MediaTime.Zero)),
                    Is.EqualTo(b.Position.Value));
                Assert.That(editor.HistoryManager.UndoCount, Is.EqualTo(beforeUndo + 1));
            });

            editor.HistoryManager.Undo();
            HeadlessTestHelpers.Settle();
            Assert.Multiple(() =>
            {
                Assert.That(b.Position.Value, Is.EqualTo(start));
                Assert.That(a.Position.Value, Is.EqualTo(aStored));
            });
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaTest]
    public async Task Hud_on_a_linked_cube_sets_the_followed_position_once()
    {
        EditViewModel editor = await OpenEditor();
        Scene3D scene = await Add3DScene(editor);
        (Cube3D a, Cube3D b, string link) = AddLinkedCubes(
            scene, "Position", new Vector3(-150, 0, 0), new Vector3(150, 0, 0));
        editor.HistoryManager.Commit("test setup");
        editor.HistoryManager.Clear();

        var (view, window) = await OpenCameraPreviewAsync(editor);
        try
        {
            editor.Player.SelectGizmoMode(GizmoMode.Translate);
            editor.Player.Set3DSelection(scene, [a], primary: a);
            await PreparePreview(view, window);

            Vector3 aStored = a.Position.Value;
            int beforeUndo = editor.HistoryManager.UndoCount;
            Vector3 input = new(40, 50, 60);

            bool previewed = editor.Player.PreviewGizmoHudValues(input.X, input.Y, input.Z);
            bool confirmed = editor.Player.ConfirmGizmoHudValues(input.X, input.Y, input.Z);

            Assert.Multiple(() =>
            {
                Assert.That(previewed, Is.True);
                Assert.That(confirmed, Is.True);
                Assert.That(b.Position.Value, Is.EqualTo(input));
                Assert.That(a.Position.Value, Is.EqualTo(aStored), "The source keeps its stored value.");
                Assert.That(a.Position.Expression?.ExpressionString, Is.EqualTo(link));
                Assert.That(editor.HistoryManager.UndoCount, Is.EqualTo(beforeUndo + 1));
            });
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaTest]
    public async Task Hud_on_two_linked_cubes_sets_the_shared_followed_position_once()
    {
        EditViewModel editor = await OpenEditor();
        Scene3D scene = await Add3DScene(editor);
        (Cube3D a, Cube3D c, Cube3D b, string link) = AddTwoLinkedCubes(
            scene, new Vector3(-150, 0, 0), new Vector3(300, 0, 0), new Vector3(150, 0, 0));
        editor.HistoryManager.Commit("test setup");
        editor.HistoryManager.Clear();

        var (view, window) = await OpenCameraPreviewAsync(editor);
        try
        {
            editor.Player.SelectGizmoMode(GizmoMode.Translate);
            editor.Player.Set3DSelection(scene, [a, c], primary: a);
            await PreparePreview(view, window);

            Vector3 aStored = a.Position.Value;
            Vector3 cStored = c.Position.Value;
            int beforeUndo = editor.HistoryManager.UndoCount;
            Vector3 input = new(40, 50, 60);

            bool previewed = editor.Player.PreviewGizmoHudValues(input.X, input.Y, input.Z);
            bool confirmed = editor.Player.ConfirmGizmoHudValues(input.X, input.Y, input.Z);

            Assert.Multiple(() =>
            {
                Assert.That(previewed, Is.True);
                Assert.That(confirmed, Is.True);
                Assert.That(b.Position.Value, Is.EqualTo(input));
                Assert.That(a.Position.Value, Is.EqualTo(aStored));
                Assert.That(c.Position.Value, Is.EqualTo(cStored));
                Assert.That(a.Position.Expression?.ExpressionString, Is.EqualTo(link));
                Assert.That(c.Position.Expression?.ExpressionString, Is.EqualTo(link));
                Assert.That(editor.HistoryManager.UndoCount, Is.EqualTo(beforeUndo + 1));
            });
        }
        finally
        {
            window.Close();
        }
    }

    // Confirming repeats the preview. The first item has nothing left to change then, but it still owns the shared
    // followed position, so a second item under a scaled group must not write its own, different value.
    [AvaloniaTest]
    public async Task Hud_confirm_keeps_the_value_the_first_item_gave_a_shared_followed_position()
    {
        EditViewModel editor = await OpenEditor();
        Scene3D scene = await Add3DScene(editor);
        (Cube3D a, Cube3D c, Cube3D b, _) = AddTwoLinkedCubes(
            scene, new Vector3(-150, 0, 0), new Vector3(300, 0, 0), new Vector3(100, 0, 0));
        var group = new Group3D { Scale = { Value = new Vector3(2, 2, 2) } };
        scene.Objects.Remove(c);
        group.Children.Add(c);
        scene.Objects.Add(group);
        editor.HistoryManager.Commit("test setup");
        editor.HistoryManager.Clear();

        var (view, window) = await OpenCameraPreviewAsync(editor);
        try
        {
            editor.Player.SelectGizmoMode(GizmoMode.Translate);
            editor.Player.Set3DSelection(scene, [a, c], primary: a);
            await PreparePreview(view, window);

            Vector3 start = b.Position.Value;
            Vector3 input = new(250, 0, 0);
            Assert.That(editor.Player.PreviewGizmoHudValues(input.X, input.Y, input.Z), Is.True);
            Vector3 previewed = b.Position.Value;
            editor.Player.ConfirmGizmoHudValues(input.X, input.Y, input.Z);

            Assert.Multiple(() =>
            {
                Assert.That(previewed, Is.Not.EqualTo(start));
                Assert.That(b.Position.Value, Is.EqualTo(previewed));
            });
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaTest]
    [TestCase("Rotation")]
    [TestCase("Scale")]
    public async Task Rotate_or_scale_drag_of_a_linked_cube_moves_the_followed_property(string propertyName)
    {
        EditViewModel editor = await OpenEditor();
        Scene3D scene = await Add3DScene(editor);
        Vector3 aStored = propertyName == "Rotation" ? new Vector3(0, 0, 0) : new Vector3(2, 2, 2);
        Vector3 bValue = propertyName == "Rotation" ? new Vector3(10, 20, 30) : new Vector3(1, 1, 1);
        (Cube3D a, Cube3D b, string link) = AddLinkedCubes(scene, propertyName, aStored, bValue);
        editor.HistoryManager.Commit("test setup");
        editor.HistoryManager.Clear();

        var (view, window) = await OpenCameraPreviewAsync(editor);
        try
        {
            editor.Player.SelectGizmoMode(propertyName == "Rotation" ? GizmoMode.Rotate : GizmoMode.Scale);
            editor.Player.Set3DSelection(scene, [a], primary: a);
            await PreparePreview(view, window);

            IExpressionProperty<Vector3> aProperty = Vector3Property(a, propertyName);
            IExpressionProperty<Vector3> bProperty = Vector3Property(b, propertyName);
            Vector3 bStart = bProperty.Value;
            int beforeUndo = editor.HistoryManager.UndoCount;
            Point point = ProjectCubePoint(editor, scene, a, view, window);

            DragWithMoves(window, point, propertyName == "Rotation" ? new Vector(40, 25) : new Vector(0, 40));

            Assert.Multiple(() =>
            {
                Assert.That(bProperty.Value, Is.Not.EqualTo(bStart), $"Expected {propertyName} to change.");
                Assert.That(aProperty.Value, Is.EqualTo(aStored), "The source keeps its stored value.");
                Assert.That(aProperty.Expression?.ExpressionString, Is.EqualTo(link));
                Assert.That(aProperty.Evaluate(new EvaluationContext(MediaTime.Zero)),
                    Is.EqualTo(bProperty.Value));
                Assert.That(editor.HistoryManager.UndoCount, Is.EqualTo(beforeUndo + 1));
            });

            editor.HistoryManager.Undo();
            HeadlessTestHelpers.Settle();
            Assert.Multiple(() =>
            {
                Assert.That(bProperty.Value, Is.EqualTo(bStart));
                Assert.That(aProperty.Value, Is.EqualTo(aStored));
            });
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaTest]
    public async Task Translate_drag_of_a_cube_linked_to_an_animated_position_changes_the_key_frames()
    {
        EditViewModel editor = await OpenEditor();
        Scene3D scene = await Add3DScene(editor);
        var a = (Cube3D)scene.Objects.Single();
        var b = new Cube3D();
        scene.Objects.Add(b);
        var firstKey = new KeyFrame<Vector3>
        {
            KeyTime = { Value = MediaTime.Zero },
            Value = { Value = new Vector3(-100, 0, 0) },
        };
        var secondKey = new KeyFrame<Vector3>
        {
            KeyTime = { Value = MediaTime.FromSeconds(2) },
            Value = { Value = new Vector3(100, 0, 0) },
        };
        b.Position.SetKeyFrameAnimation(new KeyFrameAnimation<Vector3> { KeyFrames = { firstKey, secondKey } });
        a.Position.Value = new Vector3(-150, 0, 0);
        string link = PropertyPaths.GetPropertyCode(b, b.Position);
        a.Position.Expression = new StringExpression<Vector3>(link);
        IEditorClock clock = editor.GetRequiredService<IEditorClock>();
        clock.Seek(MediaTime.FromSeconds(1));
        editor.HistoryManager.Commit("test setup");
        editor.HistoryManager.Clear();

        var (view, window) = await OpenCameraPreviewAsync(editor);
        try
        {
            editor.Player.SelectGizmoMode(GizmoMode.Translate);
            editor.Player.Set3DSelection(scene, [a], primary: a);
            await PreparePreview(view, window);

            Vector3 aStored = a.Position.Value;
            Vector3 before0 = firstKey.Value.Value;
            Vector3 before1 = secondKey.Value.Value;
            int beforeUndo = editor.HistoryManager.UndoCount;
            Point point = ProjectCubePoint(editor, scene, a, view, window, new Vector3(60, 60, 0));

            DragWithMoves(window, point, new Vector(60, 0));

            Vector3 delta0 = firstKey.Value.Value - before0;
            Vector3 delta1 = secondKey.Value.Value - before1;
            var context = new EvaluationContext(clock.CurrentTime.Value);
            Assert.Multiple(() =>
            {
                Assert.That(delta0.Length(), Is.GreaterThan(1e-3f));
                Assert.That(delta1.Length(), Is.GreaterThan(1e-3f));
                Assert.That(Vector3.Distance(delta0, delta1), Is.LessThan(1e-3f));
                Assert.That(a.Position.Value, Is.EqualTo(aStored), "The source keeps its stored value.");
                Assert.That(a.Position.Expression?.ExpressionString, Is.EqualTo(link));
                Assert.That(a.Position.Evaluate(context), Is.EqualTo(b.Position.Evaluate(context)));
                Assert.That(editor.HistoryManager.UndoCount, Is.EqualTo(beforeUndo + 1));
            });

            editor.HistoryManager.Undo();
            HeadlessTestHelpers.Settle();
            Assert.Multiple(() =>
            {
                Assert.That(firstKey.Value.Value, Is.EqualTo(before0));
                Assert.That(secondKey.Value.Value, Is.EqualTo(before1));
            });
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaTest]
    public async Task Translate_drag_of_a_cube_linked_to_a_removed_object_changes_nothing()
    {
        EditViewModel editor = await OpenEditor();
        Scene3D scene = await Add3DScene(editor);
        var a = (Cube3D)scene.Objects.Single();
        var b = new Cube3D { Position = { Value = new Vector3(120, 0, 0) } };
        scene.Objects.Add(b);
        a.Position.Value = new Vector3(-150, 0, 0);
        string link = PropertyPaths.GetPropertyCode(b, b.Position);
        a.Position.Expression = new StringExpression<Vector3>(link);
        scene.Objects.Remove(b);
        editor.HistoryManager.Commit("test setup");
