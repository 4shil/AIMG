using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Headless.NUnit;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Styling;
using Avalonia.VisualTree;
using Beutl.Animation;
using Beutl.Audio;
using Beutl.Composition;
using Beutl.Configuration;
using Beutl.Editor;
using Beutl.Editor.Components.MissingMediaTab.ViewModels;
using Beutl.Editor.Components.MissingMediaTab.Views;
using Beutl.Engine;
using Beutl.Graphics;
using Beutl.Graphics.Rendering;
using Beutl.Graphics.Shapes;
using Beutl.Graphics3D.Models;
using Beutl.IO;
using Beutl.Media;
using Beutl.Media.Decoding;
using Beutl.Media.Source;
using Beutl.ProjectSystem;
using Beutl.Serialization;
using Beutl.Services;
using Beutl.Testing.Headless;
using Beutl.ViewModels;
using Beutl.Views;
using FluentAvalonia.UI.Controls;

namespace Beutl.HeadlessUITests;

public partial class MissingMediaTests
{
    [AvaloniaTest]
    public async Task Opening_missing_media_shows_a_persistent_notification_that_opens_one_repair_tab()
    {
        await TestReset.ResetShellAsync();
        var editor = await CreateEditorAsync();
        string directory = NewDirectory();
        string original = Path.Combine(directory, "image.png");
        File.WriteAllBytes(original, s_png);
        using (editor.HistoryManager.SuppressRecording()) AddImage(editor.Scene, original);
        await editor.SaveAsync();
        await editor.WaitForMediaFingerprintsAsync();
        string projectPath = editor.Scene.FindHierarchicalParent<Project>()!.Uri!.LocalPath;
        string moved = Path.Combine(directory, "renamed.png");
        File.Move(original, moved);
        var handler = new CaptureNotificationHandler();

        using var notifications = new NotificationCapture(TestShell.Notifications, handler.Show);
        try
        {
            editor = await TestShell.ReopenAsync(projectPath);
            editor.NotifyMissingMedia();
            await editor.WaitForMissingMediaAsync();
            Notification notification = handler.Notifications.Single();
            Assert.Multiple(() =>
            {
                Assert.That(notification.Expiration, Is.EqualTo(Timeout.InfiniteTimeSpan));
                Assert.That(notification.Type, Is.EqualTo(NotificationType.Warning));
                Assert.That(notification.Message, Does.Contain(editor.Scene.Name.Value));
                Assert.That(notification.Actions, Has.Count.EqualTo(1));
                Assert.That(editor.FindToolTab<MissingMediaViewModel>(), Is.Null);
            });
            notification.Actions![0].Callback();
            await HeadlessTestHelpers.WaitUntilAsync(() => editor.FindToolTab<MissingMediaViewModel>() != null, pump: false);
            var tool = editor.FindToolTab<MissingMediaViewModel>()!;
            Assert.That(tool, Is.Not.Null);
            notification.Actions[0].Callback();
            Assert.That(editor.FindToolTab<MissingMediaViewModel>(), Is.SameAs(tool));
            Assert.That(editor.DockHost.Factory.EnumerateTools().Count(item => item.ToolContext is MissingMediaViewModel), Is.EqualTo(1));
            Assert.That(editor.DockHost.Factory.EnumerateTools().Single(item => item.ToolContext == tool).Owner,
                Is.SameAs(editor.DockHost.Factory.GetAnchoredDock(Beutl.Extensibility.DockAnchor.Right)));
            Assert.That(notification.Actions[0].DismissOnInvoke, Is.False);
            Assert.That(notification.CancellationToken.IsCancellationRequested, Is.False);
            var editView = new EditView { DataContext = editor };
            var window = new Window { Content = editView, Width = 1280, Height = 900 };
            try
            {
                window.Show();
                HeadlessTestHelpers.Render(3);
                var toolView = editView.GetVisualDescendants().OfType<MissingMediaView>().Single();
                Assert.That(toolView.DataContext, Is.SameAs(tool));
                Assert.That(window.OwnedWindows, Is.Empty);
            }
            finally { window.Close(); }
            await tool.SetReplacementAsync(tool.Rows.Single(), moved);
            await tool.WaitForCandidatesAsync();
            Assert.That(await tool.ApplyAsync(), Is.True, tool.Error.Value);
            Assert.That(tool.Rows, Is.Empty);
            Assert.That(notification.CancellationToken.IsCancellationRequested, Is.True);
            var saved = CoreSerializer.RestoreFromUri<Scene>(editor.Scene.Uri!);
            Assert.That(((SourceImage)saved.Children.Single().Objects.Single()).Source.Value!.Uri.LocalPath, Is.EqualTo(moved));
        }
        finally
        {
            await TestReset.ResetShellAsync();

        }
    }

    [AvaloniaTest]
    public async Task Repair_tab_keeps_unresolved_rows_and_notifications_until_the_editor_closes()
    {
        await TestReset.ResetShellAsync();

        var handler = new CaptureNotificationHandler();
        using var notifications = new NotificationCapture(TestShell.Notifications, handler.Show);
        try
        {
            var editor = await CreateEditorAsync();
            string directory = NewDirectory();
            using (editor.HistoryManager.SuppressRecording())
            {
                AddImage(editor.Scene, Path.Combine(directory, "old", "first.png"));
                AddImage(editor.Scene, Path.Combine(directory, "old", "second.png"));
            }
            editor.NotifyMissingMedia();
            await editor.WaitForMissingMediaAsync();
            Notification notification = handler.Notifications.Single();
            await editor.OpenMissingMediaAsync();
            var tool = editor.FindToolTab<MissingMediaViewModel>()!;
            tool.Rows.Single(row => row.Name == "second.png").IsOffline.Value = true;
            string replacement = Path.Combine(directory, "first.png");
            File.WriteAllBytes(replacement, s_png);
            await tool.SetReplacementAsync(tool.Rows.Single(row => row.Name == "first.png"), replacement);
            await tool.WaitForCandidatesAsync();
            Assert.That(await tool.ApplyAsync(), Is.True, tool.Error.Value);
            Assert.That(tool.Rows.Single().Name, Is.EqualTo("second.png"));
            Assert.That(tool.Rows.Single().IsOffline.Value, Is.True);
            Assert.That(notification.CancellationToken.IsCancellationRequested, Is.False);
            editor.CloseToolTab(tool);
            Assert.That(editor.FindToolTab<MissingMediaViewModel>(), Is.Null);
            await editor.OpenMissingMediaAsync();
            Assert.That(editor.FindToolTab<MissingMediaViewModel>(), Is.Not.SameAs(tool));
            await TestReset.ResetShellAsync();
            Assert.That(notification.CancellationToken.IsCancellationRequested, Is.True);
            notification.Actions![0].Callback();
            Assert.That(TestShell.Editor.TabItems, Is.Empty);
        }
        finally
        {
            await TestReset.ResetShellAsync();

        }
    }

    private sealed class CaptureNotificationHandler : INotificationServiceHandler
    {
        public List<Notification> Notifications { get; } = [];
        public void Show(Notification notification) => Notifications.Add(notification);
    }

    [AvaloniaTest]
    public async Task A_repair_uses_the_current_scene_references_after_edits_with_the_tab_open()
    {
        await TestReset.ResetShellAsync();
        var editor = await CreateEditorAsync();
        string directory = NewDirectory();
        string original = Path.Combine(directory, "missing.png");
        string replacement = Path.Combine(directory, "replacement.png");
        File.WriteAllBytes(replacement, s_png);
        Element removed;
        using (editor.HistoryManager.SuppressRecording()) removed = AddImage(editor.Scene, original);
        try
        {
            await editor.OpenMissingMediaAsync();
            var tool = editor.FindToolTab<MissingMediaViewModel>()!;
            await tool.SetReplacementAsync(tool.Rows.Single(), replacement);
            await tool.WaitForCandidatesAsync();
            using (editor.HistoryManager.SuppressRecording())
            {
                editor.Scene.Children.Remove(removed);
                AddImage(editor.Scene, original, "First new reference");
                AddImage(editor.Scene, original, "Second new reference");
            }
            Assert.That(await tool.ApplyAsync(), Is.True, tool.Error.Value);
            Assert.That(tool.Rows, Is.Empty);
            Assert.That(editor.Scene.Children.Select(element => ((SourceImage)element.Objects.Single()).Source.Value!.Uri.LocalPath),
                Is.All.EqualTo(replacement));
            Assert.That(((SourceImage)removed.Objects.Single()).Source.Value!.Uri.LocalPath, Is.EqualTo(original));
        }
        finally { await TestReset.ResetShellAsync(); }
    }

    private static readonly byte[] s_png = Convert.FromBase64String(
        "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+ip1sAAAAASUVORK5CYII=");

    [AvaloniaTest]
    public async Task Repair_targets_do_not_follow_uri_changes_from_earlier_rows()
    {
        await TestReset.ResetShellAsync();
        var editor = await CreateEditorAsync();
        string directory = NewDirectory();
        string firstPath = Path.Combine(directory, "first.png");
        string secondPath = Path.Combine(directory, "second.png");
        string replacement = Path.Combine(directory, "replacement.png");
        using (editor.HistoryManager.SuppressRecording())
        {
            AddImage(editor.Scene, firstPath, "First");
            AddImage(editor.Scene, secondPath, "Second");
        }
        try
        {
            using var tool = new MissingMediaViewModel(editor);
            File.WriteAllBytes(secondPath, s_png);
            File.WriteAllBytes(replacement, s_png);
            await tool.SetReplacementAsync(tool.Rows.Single(row => row.Name == "first.png"), secondPath);
            await tool.WaitForCandidatesAsync();
            await tool.SetReplacementAsync(tool.Rows.Single(row => row.Name == "second.png"), replacement);
            await tool.WaitForCandidatesAsync();
            Assert.That(await tool.ApplyAsync(), Is.True, tool.Error.Value);
            Assert.That(((SourceImage)editor.Scene.Children[0].Objects.Single()).Source.Value!.Uri.LocalPath, Is.EqualTo(secondPath));
            Assert.That(((SourceImage)editor.Scene.Children[1].Objects.Single()).Source.Value!.Uri.LocalPath, Is.EqualTo(replacement));
        }
        finally { await TestReset.ResetShellAsync(); }
    }

    private static string NewDirectory() => Directory.CreateDirectory(
        Path.Combine(BeutlHomeIsolation.CurrentHome!, "relink-" + Guid.NewGuid().ToString("N"))).FullName;

    private static Element AddImage(Scene scene, string path, string name = "Clip")
    {
        var element = new Element { Name = { Value = name }, Length = { Value = MediaTime.FromSeconds(3) } };
        if (scene.Uri != null) element.Uri = new Uri(Path.Combine(Path.GetDirectoryName(scene.Uri.LocalPath)!, $"{element.Id.Value}.belm"));
        element.Objects.Add(new SourceImage { Source = { Value = ImageSource.Open(path) } });
        scene.Children.Add(element);
        return element;
    }

    [AvaloniaTest]
    public void Detection_groups_references_and_finds_animated_and_font_sources()
    {
        string directory = NewDirectory();
        var scene = new Scene();
        string imagePath = Path.Combine(directory, "missing.png");
        Element first = AddImage(scene, imagePath, "First");
        Element second = AddImage(scene, imagePath, "Second");
        var video = new SourceVideo();
        var animation = new KeyFrameAnimation<VideoSource?>();
        animation.KeyFrames.Add(new KeyFrame<VideoSource?> { KeyTime = { Value = MediaTime.Zero }, Value = { Value = VideoSource.Open(Path.Combine(directory, "missing.mp4")) } });
        video.Source.SetKeyFrameAnimation(animation);
        first.Objects.Add(video);
        first.Objects.Add(new SourceSound { Source = { Value = SoundSource.Open(Path.Combine(directory, "missing.wav")) } });
        ((SourceImage)first.Objects[0]).FilterEffect.Value = new Beutl.Graphics.Effects.LutEffect
        { Source = { Value = CubeSource.Open(Path.Combine(directory, "missing.cube")) } };
        first.Objects.Add(new Beutl.Graphics.Shapes.TextBlock { FontFamily = { Value = new Beutl.Media.FontFamily("Absent Test Font") } });

        var missing = new MissingMediaService(_ => false, TestShell.Decoders).FindMissing(scene);
        Assert.Multiple(() =>
        {
            Assert.That(missing.Select(item => item.Kind), Is.EquivalentTo(new[]
                { MissingMediaKind.Image, MissingMediaKind.Video, MissingMediaKind.Sound, MissingMediaKind.Cube, MissingMediaKind.Font }));
            Assert.That(missing.Single(item => item.Kind == MissingMediaKind.Image).References.Select(reference => reference.Element),
                Is.EquivalentTo(new[] { first, second }));
            Assert.That(missing.Single(item => item.Kind == MissingMediaKind.Video).References.Single().Element, Is.SameAs(first));
        });
    }

    [AvaloniaTest]
    [TestCase("asset.png")]
    [TestCase("asset one.png")]
    [TestCase("素材 一.png")]
    public async Task Ambiguous_names_are_skipped_and_saved_hashes_find_renamed_files(string fileName)
    {
        string directory = NewDirectory();
        string original = Path.Combine(directory, fileName);
        File.WriteAllText(original, "original");
        var scene = new Scene { Uri = new Uri(Path.Combine(directory, "scene.scene")) };
        AddImage(scene, original);
        var service = new MissingMediaService(_ => true, TestShell.Decoders);
        await service.UpdateFingerprintsAsync(scene);
        CoreSerializer.StoreToUri(scene, scene.Uri);
        string search = Path.Combine(directory, "moved");
        Directory.CreateDirectory(Path.Combine(search, "a"));
        Directory.CreateDirectory(Path.Combine(search, "b"));
        File.WriteAllText(Path.Combine(search, "a", fileName), "wrongone");
        File.WriteAllText(Path.Combine(search, "b", fileName), "alsowrng");
        string renamed = Path.Combine(search, "renamed.png");
        File.Move(original, renamed);
        var restored = CoreSerializer.RestoreFromUri<Scene>(scene.Uri);
        var item = service.FindMissing(restored).Single();
        Assert.That(item.Fingerprint, Is.Not.Null);
        Assert.That((await service.FindMatchesAsync([item], search))[item].Single(), Is.EqualTo(renamed));
        restored.SetMediaFingerprints([]);
        Assert.That(await service.FindMatchesAsync(service.FindMissing(restored), search), Is.Empty);
    }

    [AvaloniaTest]
    public async Task Invalid_candidate_does_not_change_the_original_reference()
    {
        string directory = NewDirectory();
        var scene = new Scene();
        string original = Path.Combine(directory, "missing.png");
        AddImage(scene, original);
        string invalid = Path.Combine(directory, "invalid.png");
        File.WriteAllText(invalid, "not an image");
        var service = new MissingMediaService(_ => true, TestShell.Decoders);
        MissingMedia item = service.FindMissing(scene).Single();
        await Assert.ThrowsAsync<InvalidOperationException>(async () => await service.ValidateAsync(item, invalid));
        Assert.That(item.References.Single().Source!.Uri.LocalPath, Is.EqualTo(original));
    }

    [AvaloniaTest]
    public async Task Malformed_luts_are_rejected_and_relinked_luts_discard_the_old_cache()
    {
        string directory = NewDirectory();
        string first = Path.Combine(directory, "first.cube");
        string second = Path.Combine(directory, "second.cube");
        File.WriteAllText(first, "LUT_1D_SIZE 2\n0 0 0\n1 1 1\n");
        File.WriteAllText(second, "LUT_1D_SIZE 2\n1 0 0\n0 1 1\n");
        var source = CubeSource.Open(first);
        using var resource = source.ToResource(new CompositionContext(MediaTime.Zero) { Fonts = TestShell.FontManager, Decoders = TestShell.Decoders });
        CubeFile original = resource.Cube!;
        Assert.That(original, Is.Not.Null);
        ResourceRelocationService.RelinkFileSource(source, new Uri(second));
        bool versionBumped = false;
        resource.Reconcile(source, new CompositionContext(MediaTime.Zero) { Fonts = TestShell.FontManager, Decoders = TestShell.Decoders }, ref versionBumped);
        Assert.That(resource.Cube, Is.Not.SameAs(original));
        Assert.That(resource.Cube!.Data[0].X, Is.EqualTo(1));
        string invalid = Path.Combine(directory, "truncated.cube");
        File.WriteAllText(invalid, "LUT_1D_SIZE 2\n0 0 0\n");
        var missing = new MissingMedia(MissingMediaKind.Cube, new Uri(Path.Combine(directory, "missing.cube")), null, [], null);
        await Assert.ThrowsAsync<InvalidDataException>(async () =>
            await new MissingMediaService(TestShell.FontManager, TestShell.Decoders).ValidateAsync(missing, invalid).WaitAsync(TimeSpan.FromSeconds(3)));
    }

    [AvaloniaTest]
    public void Relinking_updates_an_already_open_property_editor_without_replacing_the_source()
    {
        string directory = NewDirectory();
        string oldPath = Path.Combine(directory, "missing.png");
        string newPath = Path.Combine(directory, "replacement.png");
        File.WriteAllBytes(newPath, s_png);
        var image = new SourceImage { Source = { Value = ImageSource.Open(oldPath) } };
        using var vm = new Beutl.Editor.Components.PropertyEditors.ViewModels.ImageSourceEditorViewModel(
            new Beutl.PropertyAdapters.EnginePropertyAdapter<ImageSource?>(image.Source, image));
        ImageSource original = image.Source.Value!;
        ResourceRelocationService.RelinkFileSource(original, new Uri(newPath));
        Assert.That(vm.FileInfo.Value!.FullName, Is.EqualTo(newPath));
        Assert.That(image.Source.Value, Is.SameAs(original));
    }

    [AvaloniaTest]
    public async Task Font_matches_are_bundled_and_available_after_reopening_the_project()
    {
        await TestReset.ResetShellAsync();
        EditViewModel editor = await CreateEditorAsync();
        string directory = NewDirectory();
        string fontPath = Path.Combine(directory, "renamed-font.ttf");
        using (var input = typeof(MissingMediaTests).Assembly.GetManifestResourceStream("ProjectFontFixture.ttf")!)
        using (var output = File.Create(fontPath)) input.CopyTo(output);
        var family = new Beutl.Media.FontFamily("Beutl Test Variable");
        var text = new Beutl.Graphics.Shapes.TextBlock { Text = { Value = "Relink test" }, FontFamily = { Value = family } };
        using (editor.HistoryManager.SuppressRecording())
        {
            Element element = AddImage(editor.Scene, Path.Combine(directory, "missing.png"));
            element.Objects.Clear();
            element.Objects.Add(text);
        }
        using var textResource = text.ToResource(new CompositionContext(MediaTime.Zero) { Fonts = ((FontManager)editor.GetService(typeof(FontManager))!), Decoders = TestShell.Decoders });
        var fallbackText = textResource.GetTextElements();
        using var vm = new MissingMediaViewModel(editor);
        Assert.That(vm.Rows.Single().Media.Kind, Is.EqualTo(MissingMediaKind.Font));
        await vm.SetReplacementAsync(vm.Rows.Single(), fontPath);
        await vm.WaitForCandidatesAsync();
        Assert.That(await vm.ApplyAsync(), Is.True, vm.Error.Value);
        bool versionBumped = false;
        textResource.Reconcile(text, new CompositionContext(MediaTime.Zero) { Fonts = ((FontManager)editor.GetService(typeof(FontManager))!), Decoders = TestShell.Decoders }, ref versionBumped);
        Assert.That(textResource.GetTextElements(), Is.Not.SameAs(fallbackText), "Relinking refreshes a cached fallback font without changing the text.");
        string projectPath = editor.Scene.FindHierarchicalParent<Project>()!.Uri!.LocalPath;
        Assert.That(File.Exists(Path.Combine(Path.GetDirectoryName(projectPath)!, "resources", "fonts", "renamed-font.ttf")), Is.True);
        await TestReset.ResetShellAsync();
        await TestShell.Project.OpenProject(projectPath);
        Assert.That(TestShell.Project.ProjectFonts!.IsRegistered(family), Is.True);
        Assert.That(new MissingMediaService(TestShell.Project.ProjectFonts!, TestShell.Decoders).FindMissing(BeutlApplication.Current.ActiveProject.Value!.Items.OfType<Scene>().Single()), Is.Empty);
        await TestReset.ResetShellAsync();
    }

    [AvaloniaTest]
    public async Task One_folder_repairs_300_assets_and_persists_their_references()
    {
        await TestReset.ResetShellAsync();
        EditViewModel editor = await CreateEditorAsync();
        string directory = NewDirectory();
        string projectPath = editor.Scene.FindHierarchicalParent<Project>()!.Uri!.LocalPath;
        Guid sceneId = editor.Scene.Id.Value;
        using (editor.HistoryManager.SuppressRecording())
        {
            for (int i = 0; i < 300; i++)
            {
                string name = $"image-{i:D3}.png";
                AddImage(editor.Scene, Path.Combine(directory, "old", name), name);
                File.WriteAllBytes(Path.Combine(directory, name), s_png);
            }
        }
        using var vm = new MissingMediaViewModel(editor);
        Assert.That(vm.Rows, Has.Count.EqualTo(300));
        await vm.SetReplacementAsync(vm.Rows[0], Path.Combine(directory, vm.Rows[0].Name));
        await vm.WaitForCandidatesAsync();
        Assert.That(vm.Rows.Skip(1).All(row => row.CandidatePath.Value != null && row.ReplacementPath.Value == null), Is.True, vm.Error.Value);
        vm.UseAllCandidates();
        Assert.That(vm.Rows.All(row => row.ReplacementPath.Value != null), Is.True, vm.Error.Value);
        Assert.That(await vm.ApplyAsync(), Is.True, vm.Error.Value);
        Assert.That(editor.HistoryManager.UndoCount, Is.Zero, "Repairs are separate from editing history.");
        Assert.That(TestShell.Configuration.EditorConfig.LastMediaDirectory.Value, Is.EqualTo(directory));
        await editor.WaitForMediaFingerprintsAsync();
        // The repair saved the scene before the replacements were hashed, so the next save writes their fingerprints.
        Assert.That(editor.Scene.MediaFingerprints, Has.Count.EqualTo(300));
        Assert.That(await editor.SaveAsync(), Is.True);
        await editor.WaitForMediaFingerprintsAsync();
        await TestReset.ResetShellAsync();
        await TestShell.Project.OpenProject(projectPath);
        Scene reopened = BeutlApplication.Current.ActiveProject.Value!.Items.OfType<Scene>().Single(scene => scene.Id.Value == sceneId);
        Assert.That(new MissingMediaService(TestShell.FontManager, TestShell.Decoders).FindMissing(reopened), Is.Empty);
        Assert.That(reopened.Children, Has.Count.EqualTo(300));
        Assert.That(reopened.MediaFingerprints, Has.Count.EqualTo(300));
        await TestReset.ResetShellAsync();
    }

    [AvaloniaTest]
    public void Missing_image_and_video_resources_have_a_visible_offline_frame()
    {
        string directory = NewDirectory();
        var image = ImageSource.Open(Path.Combine(directory, "absent.png"));
        using var imageResource = image.ToResource(new CompositionContext(MediaTime.Zero) { Fonts = TestShell.FontManager, Decoders = TestShell.Decoders });
        var video = VideoSource.Open(Path.Combine(directory, "absent.mp4"));
        using var videoResource = video.ToResource(new CompositionContext(MediaTime.Zero) { Fonts = TestShell.FontManager, Decoders = TestShell.Decoders });
        Assert.Multiple(() =>
        {
            Assert.That(imageResource.IsOffline, Is.True);
            Assert.That(imageResource.Bitmap, Is.Not.Null);
            Assert.That(imageResource.FrameSize, Is.EqualTo(new Beutl.Media.PixelSize(320, 180)));
            Assert.That(videoResource.IsOffline, Is.True);
            Assert.That(videoResource.Read(0, out var frame), Is.True);
            frame?.Dispose();
        });
        File.WriteAllBytes(Path.Combine(directory, "restored.png"), s_png);
        ResourceRelocationService.RelinkFileSource(image, new Uri(Path.Combine(directory, "restored.png")));
        bool versionBumped = false;
        imageResource.Reconcile(image, new CompositionContext(MediaTime.Zero) { Fonts = TestShell.FontManager, Decoders = TestShell.Decoders }, ref versionBumped);
        Assert.That(imageResource.IsOffline, Is.False);
        Assert.That(imageResource.FrameSize.Width, Is.EqualTo(1));
    }

    [AvaloniaTest]
    public void A_missing_model_survives_deserialization_and_relink_preserves_mesh_edits()
    {
        string directory = NewDirectory();
        string path = Path.Combine(directory, "triangle.obj");
        File.WriteAllText(path, "v 0 0 0\nv 1 0 0\nv 0 1 0\nf 1 2 3\n");
        var source = new ModelSource();
        source.ReadFrom(new Uri(path));
        var model = new Model3D { Source = { Value = source } };
        model.Children.Single().Name.Value = "Edited mesh";
        var scene = new Scene { Uri = new Uri(Path.Combine(directory, "model.scene")) };
        var element = AddImage(scene, Path.Combine(directory, "offline.png"));
        element.Objects.Clear();
        element.Objects.Add(model);
        CoreSerializer.StoreToUri(scene, scene.Uri);
        string moved = Path.Combine(directory, "moved.obj");
        File.Move(path, moved);
        var restored = CoreSerializer.RestoreFromUri<Scene>(scene.Uri);
        var restoredModel = (Model3D)restored.Children.Single().Objects.Single();
        var child = restoredModel.Children.Single();
        var missing = new MissingMediaService(_ => true, TestShell.Decoders).FindMissing(restored).Single();
        Assert.That(missing.Kind, Is.EqualTo(MissingMediaKind.Model));
        ResourceRelocationService.RelinkFileSource(restoredModel.Source.Value!, new Uri(moved));
        Assert.That(restoredModel.Children.Single(), Is.SameAs(child));
        Assert.That(child.Name.Value, Is.EqualTo("Edited mesh"));
    }

    [AvaloniaTest]
    public async Task Same_uri_image_relink_recovers_the_existing_preview_resource_through_the_repair_tool()
    {
        await TestReset.ResetShellAsync();
        EditViewModel editor = await CreateEditorAsync();
        string path = Path.Combine(NewDirectory(), "restored.png");
        Element element;
        using (editor.HistoryManager.SuppressRecording()) element = AddImage(editor.Scene, path);
        var drawable = (SourceImage)element.Objects.Single();
        ImageSource source = drawable.Source.Value!;
        var compositor = editor.Renderer.Value.Compositor;
        // The app evaluates this compositor only on the render thread, so the preview cannot redraw at the same time.
        var initial = await RenderThread.Dispatcher.InvokeAsync(
            () => (SourceImage.Resource)compositor.EvaluateGraphics(MediaTime.Zero).Objects.Single());
        Assert.That(initial.Source!.IsOffline, Is.True);
        using var vm = new MissingMediaViewModel(editor);
        File.WriteAllBytes(path, s_png);
        // A second consumer can populate the shared cache before the relink is applied.
        using var shared = source.ToResource(new CompositionContext(MediaTime.Zero) { Fonts = TestShell.FontManager, Decoders = TestShell.Decoders });
        Assert.That(shared.IsOffline, Is.False);
        await vm.SetReplacementAsync(vm.Rows.Single(), path);
        await vm.WaitForCandidatesAsync();
        Assert.That(await vm.ApplyAsync(), Is.True, vm.Error.Value);
        // After the redraw that the relink queues, read what the evaluation leaves before another one can change it.
        RenderThreadDrain.Drain(TimeSpan.FromSeconds(120));
        var (repaired, offline, bitmap, width) = await RenderThread.Dispatcher.InvokeAsync(() =>
        {
            var resource = (SourceImage.Resource)compositor.EvaluateGraphics(MediaTime.Zero).Objects.Single();
            return (resource, resource.Source!.IsOffline, resource.Source.Bitmap, resource.Source.FrameSize.Width);
        });
        Assert.That(repaired, Is.SameAs(initial));
        Assert.That(offline, Is.False);
        Assert.That(bitmap, Is.Not.SameAs(shared.Bitmap), "Relinking must discard a live shared decode at the same URI.");
        Assert.That(width, Is.EqualTo(1));
        Assert.That(drawable.Source.Value, Is.SameAs(source));
        await TestReset.ResetShellAsync();
    }

    [AvaloniaTest]
    public void Same_uri_lut_relink_recovers_existing_resources_and_discards_shared_data()
    {
        string path = Path.Combine(NewDirectory(), "restored.cube");
        var source = CubeSource.Open(path);
        using var existing = source.ToResource(new CompositionContext(MediaTime.Zero) { Fonts = TestShell.FontManager, Decoders = TestShell.Decoders });
        Assert.That(existing.Cube, Is.Null);
        File.WriteAllText(path, "LUT_1D_SIZE 2\n0 0 0\n1 1 1\n");
        using var shared = source.ToResource(new CompositionContext(MediaTime.Zero) { Fonts = TestShell.FontManager, Decoders = TestShell.Decoders });
        Assert.That(shared.Cube, Is.Not.Null);
        ResourceRelocationService.RelinkFileSource(source, source.Uri);
        bool versionBumped = false;
        existing.Reconcile(source, new CompositionContext(MediaTime.Zero) { Fonts = TestShell.FontManager, Decoders = TestShell.Decoders }, ref versionBumped);
        Assert.That(existing.Cube, Is.Not.Null);
        Assert.That(existing.Cube, Is.Not.SameAs(shared.Cube));
        CubeFile recovered = existing.Cube!;
        existing.Reconcile(source, new CompositionContext(MediaTime.Zero) { Fonts = TestShell.FontManager, Decoders = TestShell.Decoders }, ref versionBumped);
        Assert.That(existing.Cube, Is.SameAs(recovered), "An unchanged source should not reopen on every frame.");
    }

    [AvaloniaTest]
    [TestCase(true)]
    [TestCase(false)]
    public void Same_uri_video_and_audio_relink_reopens_existing_readers_once(bool video)
    {
        string path = Path.Combine(NewDirectory(), video ? "restored.relink-video" : "restored.relink-audio");
        var decoder = new RestoredMediaDecoder();
        TestShell.Decoders.Register(decoder);
        try
        {
            MediaSource source = video ? VideoSource.Open(path) : SoundSource.Open(path);
            using var existing = source.ToResource(new CompositionContext(MediaTime.Zero) { Fonts = TestShell.FontManager, Decoders = TestShell.Decoders });
            using var second = source.ToResource(new CompositionContext(MediaTime.Zero) { Fonts = TestShell.FontManager, Decoders = TestShell.Decoders });
            static MediaReader? Reader(EngineObject.Resource resource) => resource switch
            {
                VideoSource.Resource v => v.MediaReader,
                SoundSource.Resource s => s.MediaReader,
                _ => null
            };
            // Each resource reads through its own handle; every opened reader reports its own stream info.
            object? Opened(EngineObject.Resource resource)
                => video ? Reader(resource)?.VideoInfo : Reader(resource)?.AudioInfo;
            Assert.That(Reader(existing), Is.Null);
            File.WriteAllBytes(path, [1]);
            ResourceRelocationService.RelinkFileSource(source, source.Uri);
            bool versionBumped = false;
            existing.Reconcile(source, new CompositionContext(MediaTime.Zero) { Fonts = TestShell.FontManager, Decoders = TestShell.Decoders }, ref versionBumped);
            second.Reconcile(source, new CompositionContext(MediaTime.Zero) { Fonts = TestShell.FontManager, Decoders = TestShell.Decoders }, ref versionBumped);
            Assert.That(Reader(existing), Is.Not.Null);
            Assert.That(Opened(second), Is.SameAs(Opened(existing)));
            Assert.That(decoder.OpenCount, Is.EqualTo(1));
            using var shared = source.ToResource(new CompositionContext(MediaTime.Zero) { Fonts = TestShell.FontManager, Decoders = TestShell.Decoders });
            object previous = Opened(shared)!;
            ResourceRelocationService.RelinkFileSource(source, source.Uri);
            existing.Reconcile(source, new CompositionContext(MediaTime.Zero) { Fonts = TestShell.FontManager, Decoders = TestShell.Decoders }, ref versionBumped);
            second.Reconcile(source, new CompositionContext(MediaTime.Zero) { Fonts = TestShell.FontManager, Decoders = TestShell.Decoders }, ref versionBumped);
            Assert.That(Opened(existing), Is.Not.SameAs(previous));
            Assert.That(decoder.OpenCount, Is.EqualTo(2));
            existing.Reconcile(source, new CompositionContext(MediaTime.Zero) { Fonts = TestShell.FontManager, Decoders = TestShell.Decoders }, ref versionBumped);
            second.Reconcile(source, new CompositionContext(MediaTime.Zero) { Fonts = TestShell.FontManager, Decoders = TestShell.Decoders }, ref versionBumped);
            Assert.That(decoder.OpenCount, Is.EqualTo(2), "The relink should cause a single shared reopen, not repeated opens per frame.");
        }
        finally { TestShell.Decoders.Unregister(decoder); }
    }

    private sealed class RestoredMediaDecoder : IDecoderInfo
    {
        public string Name => "Restored media test decoder";
        public int OpenCount { get; private set; }
        public bool VideoOnly { get; init; }
        public IEnumerable<string> VideoExtensions() => [".relink-video"];
        public IEnumerable<string> AudioExtensions() => [".relink-audio"];

        public MediaReader Open(string file, MediaOptions options)
        {
            OpenCount++;
            var reader = new Moq.Mock<MediaReader>();
            reader.SetupGet(value => value.HasVideo).Returns(options.StreamsToLoad == MediaMode.Video);
            reader.SetupGet(value => value.HasAudio).Returns(options.StreamsToLoad == MediaMode.Audio && !VideoOnly);
            reader.SetupGet(value => value.VideoInfo).Returns(new VideoStreamInfo("test", new Rational(2, 1),
                new Beutl.Media.PixelSize(2, 2), new Rational(30, 1)));
            reader.SetupGet(value => value.AudioInfo).Returns(new AudioStreamInfo("test", new Rational(2, 1), 44100, 2));
            return reader.Object;
        }
    }

    [AvaloniaTest]
    [TestCase(320, 540, "en")]
    [TestCase(320, 540, "ja")]
    [TestCase(280, 540, "ja")]
    [TestCase(360, 680, "en")]
    [TestCase(400, 680, "ja")]
    [TestCase(760, 440, "en")]
    public async Task Tool_renders_grouped_rows_with_aligned_actions_and_allows_invalid_files_to_stay_offline(int width, int height, string culture)
    {
        await TestReset.ResetShellAsync();
        EditViewModel editor = await CreateEditorAsync();
        string directory = NewDirectory();
        using (editor.HistoryManager.SuppressRecording())
        {
            for (int i = 0; i < 350; i++)
                AddImage(editor.Scene, Path.Combine(directory, "previous-media-folder", $"footage-{i:D3}.png"), $"Shot {i:D3}");
        }
        var previousCulture = System.Globalization.CultureInfo.CurrentUICulture;
        System.Globalization.CultureInfo.CurrentUICulture = new System.Globalization.CultureInfo(culture);
        using var vm = new MissingMediaViewModel(editor);
        var view = new MissingMediaView { DataContext = vm };
        var dialog = new Window
        { Content = view, Width = width, Height = height, RequestedThemeVariant = ThemeVariant.Light };
        try
        {
            dialog.Show();
            HeadlessTestHelpers.Render(3);
            var rows = view.FindControl<ItemsRepeater>("MissingMediaItems")!.GetVisualDescendants()
                .OfType<Border>().Where(border => border.Name == "MediaRow").ToArray();
            Assert.That(rows.Length, Is.InRange(1, 20), "Only rows near the viewport are realized for the 350-item list.");
            Assert.That(view.GetVisualDescendants().OfType<ListBox>(), Is.Empty);
            var firstRow = rows[0];
            var texts = firstRow.GetVisualDescendants().OfType<Avalonia.Controls.TextBlock>().ToArray();
            var kindText = texts.Single(text => text.Name == "MediaKindText");
            var nameText = texts.Single(text => text.Name == "MediaNameText");
            Assert.That(nameText.TranslatePoint(default, firstRow)!.Value.Y,
                Is.LessThan(kindText.TranslatePoint(default, firstRow)!.Value.Y));
            Assert.That(firstRow.Bounds.Height, Is.LessThan(100), "Hidden candidate and detail panels leave no empty row space.");
            double actionBottom = firstRow.GetVisualDescendants().OfType<Button>()
                .Max(button => button.TranslatePoint(default, firstRow)!.Value.Y + button.Bounds.Height);
            Assert.That(firstRow.Bounds.Height - actionBottom, Is.InRange(8, 12), "Only the row padding remains below its actions.");
            Assert.That(view.FindControl<Button>("ApplyButton")!.IsEnabled, Is.False);
            var mediaGroup = view.FindControl<Border>("MediaGroup")!;
            var applyButton = view.FindControl<Button>("ApplyButton")!;
            Assert.That(mediaGroup.TranslatePoint(default, view)!.Value.X, Is.EqualTo(8).Within(1), "Match the Proxies tab's horizontal content margin.");
            var footerBorder = view.FindControl<Border>("FooterBorder")!;
            Assert.That(footerBorder.TranslatePoint(default, view)!.Value.X, Is.Zero);
            Assert.That(footerBorder.Bounds.Width, Is.EqualTo(view.Bounds.Width), "The footer separator spans the entire tab.");
            Assert.That(applyButton.TranslatePoint(default, view)!.Value.X,
                Is.EqualTo(mediaGroup.TranslatePoint(default, view)!.Value.X).Within(1), "Panel controls share the same left edge.");
            Assert.That(applyButton.Bounds.Width, Is.EqualTo(mediaGroup.Bounds.Width).Within(1), "Rows and primary actions share a width.");
            var replaceText = firstRow.GetVisualDescendants().OfType<Avalonia.Controls.TextBlock>().Single(text => text.Name == "ReplaceButtonText");
            Assert.That(replaceText.Text, Is.EqualTo(Beutl.Language.MissingMediaStrings.ReplaceAction));
            Assert.That(replaceText.Text, Does.Not.Contain("…"));
            Assert.That(replaceText.TextTrimming, Is.EqualTo(Avalonia.Media.TextTrimming.None));
            foreach (var button in firstRow.GetVisualDescendants().OfType<Button>())
            {
                var position = button.TranslatePoint(default, firstRow)!.Value;
                Assert.That(position.X + button.Bounds.Width, Is.LessThanOrEqualTo(firstRow.Bounds.Width + 1));
            }
            string invalid = Path.Combine(directory, "unknown.png");
            File.WriteAllText(invalid, "not an image");
            await vm.SetReplacementAsync(vm.Rows[0], invalid);
            await vm.WaitForCandidatesAsync();
            vm.Rows[0].IsOffline.Value = true;
            HeadlessTestHelpers.Render(3);
            Assert.That(vm.Rows[0].ReplacementPath.Value, Is.Null);
            Assert.That(vm.Error.Value, Is.Not.Null);
            Assert.That(view.FindControl<Border>("ErrorBanner")!.IsVisible, Is.True);
            var detailsToggle = firstRow.GetVisualDescendants().OfType<ToggleButton>().Single(button => button.Name == "DetailsToggle");
            detailsToggle.IsChecked = true;
            HeadlessTestHelpers.Render(3);
            Assert.That(vm.Rows[0].IsExpanded.Value, Is.True);
            Assert.That(firstRow.GetVisualDescendants().OfType<Border>().Single(border => border.Name == "DetailsPanel").IsVisible, Is.True);
            Assert.That(view.FindControl<Button>("ApplyButton")!.IsEnabled, Is.False);
        }
        finally
        {
            dialog.Close();
            System.Globalization.CultureInfo.CurrentUICulture = previousCulture;
            await TestReset.ResetShellAsync();
        }
    }

    [AvaloniaTest]
    [TestCase(false, "en")]
    [TestCase(true, "ja")]
    public async Task Repair_row_menu_preserves_offline_choices_and_the_empty_state_shows_completion(bool dark, string culture)
    {
        await TestReset.ResetShellAsync();
        var editor = await CreateEditorAsync();
        string directory = NewDirectory();
        string replacement = Path.Combine(directory, "replacement.png");
        File.WriteAllBytes(replacement, s_png);
        using (editor.HistoryManager.SuppressRecording()) AddImage(editor.Scene, Path.Combine(directory, "missing.png"));
        var previousCulture = System.Globalization.CultureInfo.CurrentUICulture;
        System.Globalization.CultureInfo.CurrentUICulture = new System.Globalization.CultureInfo(culture);
        using var vm = new MissingMediaViewModel(editor);
        var view = new MissingMediaView { DataContext = vm };
        var window = new Window { Content = view, Width = 320, Height = 460, RequestedThemeVariant = dark ? ThemeVariant.Dark : ThemeVariant.Light };
        try
        {
            window.Show();
            HeadlessTestHelpers.Render(3);
            var row = vm.Rows.Single();
            var moreButton = view.GetVisualDescendants().OfType<Button>().Single(button => button.Name == "MoreButton");
            var flyout = (FAMenuFlyout)moreButton.Flyout!;
            flyout.ShowAt(moreButton);
            HeadlessTestHelpers.Render(3);
            var offlineItem = (FAToggleMenuFlyoutItem)flyout.Items.Cast<object>().Single();
            Assert.That(offlineItem.DataContext, Is.SameAs(row));
            Assert.That(offlineItem.Text, Is.EqualTo(Beutl.Language.MissingMediaStrings.KeepOffline));
            Assert.That(row.IsOffline.Value, Is.False);
            Assert.That(flyout.IsOpen, Is.True);

            Assert.That(offlineItem.Focus(NavigationMethod.Directional), Is.True);
            TopLevel menuRoot = TopLevel.GetTopLevel(offlineItem)!;
            menuRoot.KeyPress(Key.Enter, RawInputModifiers.None, PhysicalKey.Enter, null);
            menuRoot.KeyRelease(Key.Enter, RawInputModifiers.None, PhysicalKey.Enter, null);
            HeadlessTestHelpers.Render(3);
            Assert.That(row.IsOffline.Value, Is.True);
            Assert.That(row.StateText.Value, Is.EqualTo(Beutl.Language.MissingMediaStrings.Offline));
            Assert.That(row.StateKind.Value, Is.EqualTo(Beutl.Controls.StatusLabelKind.Neutral));
            Assert.That(flyout.IsOpen, Is.False);

            flyout.ShowAt(moreButton);
            HeadlessTestHelpers.Render(3);
            Assert.That(offlineItem.IsChecked, Is.True);
            HeadlessTestHelpers.Click(offlineItem, move: true);
            Assert.That(row.IsOffline.Value, Is.False);
            Assert.That(flyout.IsOpen, Is.False);
            await vm.SetReplacementAsync(row, replacement);
            await vm.WaitForCandidatesAsync();
            HeadlessTestHelpers.Render(3);
            Assert.That(row.IsReady.Value, Is.True);
            Assert.That(row.StateText.Value, Is.EqualTo(Beutl.Language.MissingMediaStrings.Ready));
            Assert.That(row.StateKind.Value, Is.EqualTo(Beutl.Controls.StatusLabelKind.Success));
            Assert.That(view.FindControl<Button>("ApplyButton")!.IsEnabled, Is.True);
            Assert.That(await vm.ApplyAsync(), Is.True, vm.Error.Value);
            HeadlessTestHelpers.Render(3);
            Assert.That(view.FindControl<Beutl.Controls.EmptyState>("EmptyState")!.IsEffectivelyVisible, Is.True);
            Assert.That(view.FindControl<Button>("ApplyButton")!.IsEffectivelyVisible, Is.False);
        }
        finally
        {
            window.Close();
            System.Globalization.CultureInfo.CurrentUICulture = previousCulture;
            await TestReset.ResetShellAsync();
        }
    }

    [AvaloniaTest]
    public async Task A_failed_selection_clears_the_previous_ready_replacement()
    {
        await TestReset.ResetShellAsync();
        var editor = await CreateEditorAsync();
        string directory = NewDirectory();
        using (editor.HistoryManager.SuppressRecording()) AddImage(editor.Scene, Path.Combine(directory, "missing.png"));
        string valid = Path.Combine(directory, "valid.png");
        string invalid = Path.Combine(directory, "invalid.png");
        File.WriteAllBytes(valid, s_png);
        File.WriteAllText(invalid, "not an image");
        using var vm = new MissingMediaViewModel(editor);
        await vm.SetReplacementAsync(vm.Rows.Single(), valid);
        await vm.WaitForCandidatesAsync();
        Assert.That(vm.CanApply.Value, Is.True);
        await vm.SetReplacementAsync(vm.Rows.Single(), invalid);
        await vm.WaitForCandidatesAsync();
        Assert.That(vm.Rows.Single().ReplacementPath.Value, Is.Null);
        Assert.That(vm.CanApply.Value, Is.False);
        await TestReset.ResetShellAsync();
    }
