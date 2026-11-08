using System.Reactive.Linq;

using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.NUnit;
using Avalonia.Input;
using Avalonia.Media.Imaging;
using Avalonia.VisualTree;
using Beutl.Animation;
using Beutl.Controls;
using Beutl.Editor.Components.ElementPropertyTab.ViewModels;
using Beutl.Editor.Components.ElementPropertyTab.Views;
using Beutl.Editor.Components.PropertyEditors.ViewModels;
using Beutl.Editor.Components.PropertyEditors.Views;
using Beutl.Editor.Services;
using Beutl.Engine;
using Beutl.Graphics;
using Beutl.Graphics.Effects;
using Beutl.Graphics.Shapes;
using Beutl.Graphics.Transformation;
using Beutl.Language;
using Beutl.Media.Source;
using Beutl.ProjectSystem;
using Beutl.Testing.Headless;
using Beutl.ViewModels;
using Beutl.Views;
using Microsoft.Extensions.DependencyInjection;
using static Beutl.HeadlessUITests.PropertyEditorTestHost;
using AvaPoint = Avalonia.Point;
using Point = Beutl.Graphics.Point;
using Rgb = (int R, int G, int B);

namespace Beutl.HeadlessUITests;

[TestFixture]
[NonParallelizable]
public sealed class MeshWarpEditingHandleTests
{
    private const int Width = 320;
    private const int Height = 240;

    [AvaloniaTest]
    public async Task CrosshairShowsTheGridAndTheMeshEditorResetsItInOneEdit()
    {
        var effect = new MeshWarp();
        MeshWarpGrid before = effect.Mesh.Value.WithPoint(2, 2, new Point(0.61f, 0.42f))
            .WithPoint(0, 2, new Point(0.5f, 0.10f));
        effect.Mesh.Value = before;

        using var preview = await Open(effect, showInspector: true);
        FilterEffectEditorViewModel group = Flatten(preview.Inspector!.Items.Single().Properties, includeGroups: false)
            .OfType<FilterEffectEditorViewModel>().Single();
        group.IsExpanded.Value = true;
        await Task.Delay(350);
        HeadlessTestHelpers.Render(3);
        var row = preview.Window.GetVisualDescendants().OfType<FilterEffectListItemEditor>()
            .Single(row => ReferenceEquals(((FilterEffectEditorViewModel)row.DataContext!).Value.Value, effect));
        row.BringIntoView();
        HeadlessTestHelpers.Render(3);

        Click(preview.Window, row.FindControl<Button>("selectEffectButton")!);
        Assert.That(preview.Editor.GetRequiredService<IEditorSelection>().SelectedObject.Value, Is.SameAs(effect));
        preview.Window.MouseMove(new AvaPoint(5, 5));
        await preview.Render();

        IReadOnlyList<EditingHandle> handles = effect.GetEditingHandles(new(MediaTime.Zero));
        IReadOnlyList<EditingGuideLine> guides = effect.GetEditingGuides(new(MediaTime.Zero));
        Assert.That(handles, Has.Count.EqualTo(25));
        Assert.That(guides, Has.Count.EqualTo(40));
        foreach (EditingHandle handle in handles)
        {
            var hit = preview.Player.transformHandlesOverlay.HitTestEditingHandle(preview.ToPreview(handle.Position));
            Assert.That(hit?.Handle.Id, Is.EqualTo(handle.Id));
        }

        ((FilterEffectEditorViewModel)row.DataContext!).IsExpanded.Value = true;
        await Task.Delay(350);
        HeadlessTestHelpers.Render(3);
        var meshEditor = preview.Window.GetVisualDescendants().OfType<MeshWarpGridEditor>().Single();
        var vm = (MeshWarpGridEditorViewModel)meshEditor.DataContext!;
        Assert.That(vm.Summary.Value, Is.EqualTo("4 × 4"));
        Assert.That(meshEditor.GetVisualDescendants().OfType<PropertyEditorMenu>().Count(), Is.EqualTo(1));

        using WriteableBitmap frame = preview.Window.CaptureRenderedFrame()!;
        Point midpoint = (handles[6].Position + handles[7].Position) * 0.5f;
        Rgb guideColor = StrongestBlue(frame, preview.ToWindow(midpoint));
        Rgb cornerColor = Pixel(frame, preview.ToWindow(handles[0].Position));
        Rgb interiorColor = Pixel(frame, preview.ToWindow(handles[12].Position));
        Assert.Multiple(() =>
        {
            Assert.That(guideColor.B - guideColor.R, Is.GreaterThan(60));
            Assert.That(cornerColor.R - cornerColor.B, Is.GreaterThan(100));
            Assert.That(interiorColor.B - interiorColor.R, Is.GreaterThan(100));
        });

        if (Environment.GetEnvironmentVariable("BEUTL_MESH_WARP_CAPTURE") is { Length: > 0 } capture)
        {
            Directory.CreateDirectory(capture);
            frame.Save(Path.Combine(capture, "mesh-warp-editor.png"), PngBitmapEncoderOptions.Default);
        }

        int undoCount = preview.Editor.HistoryManager.UndoCount;
        Button reset = meshEditor.FindControl<Button>("resetMeshButton")!;
        reset.BringIntoView();
        HeadlessTestHelpers.Render(3);
        Click(preview.Window, reset);
        Assert.That(effect.Mesh.Value.IsIdentity(), Is.True);
        Assert.That(preview.Editor.HistoryManager.UndoCount, Is.EqualTo(undoCount + 1));
        preview.Editor.HistoryManager.Undo();
        Assert.That(effect.Mesh.Value, Is.EqualTo(before));

        vm.PrepareToEditAnimation();
        var animation = (KeyFrameAnimation<MeshWarpGrid>)effect.Mesh.GetKeyFrameAnimation()!;
        Assert.That(vm.InlineProperty?.Animation, Is.SameAs(animation));
        Assert.That(animation.KeyFrames.Single().Value, Is.EqualTo(before));

        var time = MediaTime.FromSeconds(1);
        preview.Editor.GetRequiredService<IEditorClock>().Seek(time);
        await preview.Render();
        undoCount = preview.Editor.HistoryManager.UndoCount;
        Click(preview.Window, reset);
        Assert.That(animation.KeyFrames.Select(key => key.KeyTime.Value), Is.EqualTo(new[] { MediaTime.Zero, time }));
        Assert.That(animation.KeyFrames[1].Value, Is.EqualTo(MeshWarpGrid.Default));
        Assert.That(effect.Mesh.Value, Is.EqualTo(before));
        Assert.That(preview.Editor.HistoryManager.UndoCount, Is.EqualTo(undoCount + 1));
        preview.Editor.HistoryManager.Undo();
        Assert.That(animation.KeyFrames.Single().Value, Is.EqualTo(before));
    }

    [AvaloniaTest]
    public async Task UnanimatedHandleDragSupportsUndoRedoAndEscape()
    {
        var effect = new MeshWarp { Rows = { Value = 2 }, Columns = { Value = 2 } };
        using var preview = await Open(effect);
        MeshWarpGrid before = effect.Mesh.Value;
        int undoCount = preview.Editor.HistoryManager.UndoCount;
        Point from = new(Width / 2, Height / 2);
        Point to = new(Width * 0.62f, Height * 0.43f);
        preview.Press(from);
        preview.Move((from + to) * 0.5f);
        preview.Move(to);
        preview.Release(to);

        MeshWarpGrid after = effect.Mesh.Value;
        AssertPoint(after.Points[4], new Point(0.62f, 0.43f));
        Assert.That(preview.Editor.HistoryManager.UndoCount, Is.EqualTo(undoCount + 1));
        preview.Editor.HistoryManager.Undo();
        Assert.That(effect.Mesh.Value, Is.EqualTo(before));
        preview.Editor.HistoryManager.Redo();
        Assert.That(effect.Mesh.Value, Is.EqualTo(after));

        await preview.Render();
        preview.Press(to);
        preview.Move(from);
        AssertPoint(effect.Mesh.Value.Points[4], new Point(0.5f, 0.5f));
        preview.Escape();
        preview.Release(from);
        Assert.That(effect.Mesh.Value, Is.EqualTo(after));
        Assert.That(preview.Editor.HistoryManager.UndoCount, Is.EqualTo(undoCount + 1));
    }

    [AvaloniaTest]
    [TestCase(false)]
    [TestCase(true)]
    public async Task AnimatedDragEditsTheCurrentFrameAndOneUndoRestoresTheTrack(bool insert)
    {
        var effect = new MeshWarp { Rows = { Value = 2 }, Columns = { Value = 2 }, Strength = { Value = 0 } };
        MeshWarpGrid baseGrid = effect.Mesh.Value;
        MeshWarpGrid start = baseGrid.WithPoint(0, new Point(-0.12f, 0)).WithPoint(4, new Point(0.42f, 0.46f));
        MeshWarpGrid end = baseGrid.WithPoint(0, new Point(-0.44f, 0)).WithPoint(4, new Point(0.54f, 0.54f));
        MediaTime firstTime = MediaTime.FromTimeSpan(TimeSpan.FromTicks(1));
        var first = new KeyFrame<MeshWarpGrid> { KeyTime = { Value = firstTime }, Value = { Value = start } };
        var last = new KeyFrame<MeshWarpGrid> { KeyTime = { Value = MediaTime.FromSeconds(2) }, Value = { Value = end } };
        var animation = new KeyFrameAnimation<MeshWarpGrid> { KeyFrames = { first, last } };
        effect.Mesh.SetKeyFrameAnimation(animation);

        MediaTime elementStart = MediaTime.FromSeconds(1);
        MediaTime sceneTime = insert ? elementStart + MediaTime.FromFrames(23, new Rational(24)) : elementStart;
        using var preview = await Open(effect, start: elementStart, time: sceneTime);
        Assert.That(animation.ToLocal(sceneTime), Is.EqualTo(sceneTime - elementStart));
        MeshWarpGrid sampled = effect.Mesh.Evaluate(new EvaluationContext(sceneTime));
        Point from = effect.GetEditingHandles(new(sceneTime))[4].Position;
        Point to = new(Width * 0.66f, Height * 0.40f);
        int undoCount = preview.Editor.HistoryManager.UndoCount;
        preview.Press(from);
        preview.Move((from + to) * 0.5f);
        preview.Move(to);
        preview.Release(to);

        var written = (KeyFrame<MeshWarpGrid>)animation.KeyFrames[insert ? 1 : 0];
        Assert.Multiple(() =>
        {
            Assert.That(animation.KeyFrames.Count, Is.EqualTo(insert ? 3 : 2));
            Assert.That(written.KeyTime.Value, Is.EqualTo(insert ? sceneTime - elementStart : firstTime));
            AssertPoint(written.Value.Value!.Points[4], new Point(0.66f, 0.4f));
            Assert.That(written.Value.Value.Points[0], Is.EqualTo(sampled.Points[0]));
            Assert.That(last.Value.Value, Is.EqualTo(end));
            Assert.That(effect.Mesh.Value, Is.EqualTo(baseGrid));
            Assert.That(preview.Editor.HistoryManager.UndoCount, Is.EqualTo(undoCount + 1));
        });

        preview.Editor.HistoryManager.Undo();
        Assert.That(animation.KeyFrames, Is.EqualTo(new IKeyFrame[] { first, last }));
        Assert.That(first.Value.Value, Is.EqualTo(start));
        Assert.That(last.Value.Value, Is.EqualTo(end));

        await preview.Render();
        preview.Press(from);
        preview.Move(to);
        Assert.That(animation.KeyFrames.Count, Is.EqualTo(insert ? 3 : 2));
        preview.Escape();
        preview.Release(to);
        Assert.That(animation.KeyFrames, Is.EqualTo(new IKeyFrame[] { first, last }));
        Assert.That(first.Value.Value, Is.EqualTo(start));
        Assert.That(preview.Editor.HistoryManager.UndoCount, Is.EqualTo(undoCount));
    }

    [AvaloniaTest]
    public async Task OutsideCornerTracksThePreWarpInputDuringAndAfterARenderUnderRotation()
    {
        var effect = new MeshWarp { Rows = { Value = 2 }, Columns = { Value = 2 } };
        var prefix = new TransformEffect
        {
            ApplyToTarget = { Value = false },
            Transform = { Value = new TranslateTransform(22, 15) },
        };
        using var preview = await Open(effect, rotate: true, beforeWarp: prefix);
        Point from = effect.GetEditingHandles(new(MediaTime.Zero))[0].Position;
        AssertPoint(from, new Point(22, 15));
        Point first = from - new Point(40, 20);
        Point second = from - new Point(80, 36);
        preview.Press(from);
        preview.Move(first);
        AssertPoint(effect.Mesh.Value.Points[0], new Point(-40f / Width, -20f / Height));

        await preview.Render();
        Assert.That(preview.Player.transformHandlesOverlay.LocalBounds.X, Is.LessThan(from.X - 20));
        AssertPoint(effect.GetEditingHandles(new(MediaTime.Zero))[0].Position, first);
        preview.Move(second);
        preview.Release(second);
        AssertPoint(effect.Mesh.Value.Points[0], new Point(-80f / Width, -36f / Height));

        await preview.Render();
        AssertPoint(effect.GetEditingHandles(new(MediaTime.Zero))[0].Position, second);
        preview.Press(second);
        preview.Move(first);
        preview.Release(first);
        AssertPoint(effect.Mesh.Value.Points[0], new Point(-40f / Width, -20f / Height));
    }

    [AvaloniaTest]
    public async Task SymbolicUpstreamEffectDoesNotJumpHandlesOnFirstDrag()
    {
        var effect = new MeshWarp { Rows = { Value = 2 }, Columns = { Value = 2 } };
        // ApplyToTarget=true (the default) produces symbolic bounds (Rect.Invalid) during recording.
        var prefix = new TransformEffect
        {
            ApplyToTarget = { Value = true },
            Transform = { Value = new TranslateTransform(22, 15) },
        };
        using var preview = await Open(effect, beforeWarp: prefix);
        Beutl.Graphics.Rect localBounds = preview.Player.transformHandlesOverlay.LocalBounds;
        Point from = effect.GetEditingHandles(new(MediaTime.Zero) { FallbackBounds = localBounds })[0].Position;
        AssertPoint(from, new Point(22, 15));

        Point to = from - new Point(30, 12);
        preview.Press(from);
        preview.Move(to);
        preview.Release(to);
        AssertPoint(effect.Mesh.Value.Points[0], new Point(-30f / Width, -12f / Height));

        await preview.Render();
        localBounds = preview.Player.transformHandlesOverlay.LocalBounds;
        AssertPoint(effect.GetEditingHandles(new(MediaTime.Zero) { FallbackBounds = localBounds })[0].Position, to);
    }

    [AvaloniaTest]
    public async Task WhileSelectedTheWarpHidesTheEffectsAfterItSoItsHandlesSitOnThePicture()
    {
        var effect = new MeshWarp { Rows = { Value = 1 }, Columns = { Value = 1 } };
        var shift = new TransformEffect { Transform = { Value = new TranslateTransform(80, 0) } };
        using var preview = await Open(effect, afterWarp: shift);
        IEditorSelection selection = preview.Editor.GetRequiredService<IEditorSelection>();
        Element element = preview.Editor.Scene.Children.Single();
        var hint = preview.Player.FindControl<Border>("puppetPlacementHint")!;
        var message = preview.Player.FindControl<Avalonia.Controls.TextBlock>("puppetPlacementMessage")!;
        // Nothing here changes the drawable's own transform, so its local points keep their frame pixels.
        var toFrame = preview.Player.transformHandlesOverlay.UserMatrix;
        // The shift moves the picture off the first point and onto the second.
        Point[] probes = [Frame(new(20, Height / 2f)), Frame(new(Width + 40, Height / 2f))];
        await AssertStage();

        // Deselecting the warp renders the shift again. The stage neither reads the frame cache nor fills it.
        var cache = preview.Editor.FrameCacheManager.Value;
        cache.IsEnabled = true;
        selection.Select(element);
        await preview.Render();
        await AssertFullChain();
        selection.Select(effect);
        await preview.Render();
        await AssertStage();
        Assert.That(cache.TryGet(0, out var cached), Is.True, "the full chain fills the frame cache");
        using (cached)
        {
            byte[] alpha = preview.AlphaAt(cached!.Value, probes);
            Assert.Multiple(() =>
            {
                Assert.That(alpha[0], Is.Zero, "the frame cache keeps the full chain");
                Assert.That(alpha[1], Is.GreaterThan(200), "the frame cache keeps the full chain");
            });
        }

        selection.Select(element);
        await preview.Render();
        await AssertFullChain();

        // A corner dragged to the pointer brings the shown picture's corner under it.
        selection.Select(effect);
        await preview.Render();
        Point from = effect.GetEditingHandles(new(MediaTime.Zero))[0].Position;
        AssertPoint(from, new Point(0, 0));
        var to = new Point(-40, -30);
        preview.Press(from);
        preview.Move((from + to) * 0.5f);
        preview.Move(to);
        preview.Release(to);
        AssertPoint(effect.Mesh.Value.Points[0], new Point(-40f / Width, -30f / Height));
        await preview.Render();
        byte[] corner = await preview.ShownAlpha(Frame(to + new Point(10, 10)), Frame(to - new Point(8, 8)));
        Assert.Multiple(() =>
        {
            Assert.That(corner[0], Is.GreaterThan(200), "the picture reaches the pointer");
            Assert.That(corner[1], Is.Zero, "the picture ends at the pointer");
            Assert.That(preview.Player.transformHandlesOverlay.HitTestEditingHandle(preview.ToPreview(to))?.Handle.Id,
                Is.EqualTo("0"));
        });

        Point Frame(Point local) => toFrame.Transform(local);

        async Task AssertStage()
        {
            byte[] alpha = await preview.ShownAlpha(probes);
            Assert.Multiple(() =>
            {
                Assert.That(preview.Editor.Player.ShownEditingStage.Value, Is.SameAs(effect));
                Assert.That(alpha[0], Is.GreaterThan(200), "the picture stays where the warp leaves it");
                Assert.That(alpha[1], Is.Zero, "the shift after the warp is hidden");
                Assert.That(hint.IsVisible, Is.True);
                Assert.That(message.Text, Is.EqualTo(GraphicsStrings.MeshWarp_EditingPreviewHint));
                Assert.That(shift.IsEnabled.Value, Is.True);
            });
        }

        async Task AssertFullChain()
        {
            byte[] alpha = await preview.ShownAlpha(probes);
            Assert.Multiple(() =>
            {
                Assert.That(preview.Editor.Player.ShownEditingStage.Value, Is.Null);
                Assert.That(alpha[0], Is.Zero, "the shift moves the picture off the first point");
