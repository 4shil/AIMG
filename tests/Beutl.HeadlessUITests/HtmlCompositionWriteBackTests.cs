using Avalonia.Controls;
using Avalonia.Headless.NUnit;
using Avalonia.VisualTree;
using Beutl.Editor;
using Beutl.Editor.Components.TimelineTab.ViewModels;
using Beutl.Editor.Components.TimelineTab.Views;
using Beutl.Editor.Html;
using Beutl.Editor.Services;
using Beutl.Graphics;
using Beutl.Graphics.Effects;
using Beutl.Graphics.Transformation;
using Beutl.Media.Html;
using Beutl.Media.Source;
using Beutl.Models;
using Beutl.ProjectSystem;
using Beutl.Serialization;
using Beutl.Services;
using Beutl.Testing.Headless;
using Beutl.ViewModels;
using Microsoft.Extensions.DependencyInjection;
using SkiaSharp;
using Bitmap = Beutl.Media.Bitmap;

namespace Beutl.HeadlessUITests;

/// <summary>What is done to the elements of an HTML composition is written to its file, and what is done to its file is read into them.</summary>
[TestFixture]
[NonParallelizable]
public sealed class HtmlCompositionWriteBackTests
{
    private const string Composition = """
        <!doctype html>
        <html data-composition-variables='[{"id":"title","type":"string","default":"Hello"}]'>
        <head>
        <style>
          #root { position: relative; width: 640px; height: 480px; background: #101820; }
          .clip { position: absolute; inset: 0; }
        </style>
        <script>window.__hf = { duration: 10, seek: function (t) { } };</script>
        </head>
        <body>
        <div id="root" data-composition-id="main" data-start="0" data-duration="10" data-width="640" data-height="480">
          <section id="intro" class="clip" data-start="0" data-duration="3" data-track-index="1">Intro</section>
          <section id="scene-2" class="clip" data-start="intro + 0.5" data-duration="3.5" data-track-index="1">Scene 2</section>
          <section id="title" class="clip" data-start="1" data-duration="4" data-track-index="2">Title</section>
        </div>
        </body>
        </html>
        """;

    private string _folder = null!;
    private string _file = null!;

    [SetUp]
    public void SetUp()
    {
        _folder = Directory.CreateTempSubdirectory("html-writeback-").FullName;
        _file = Path.Combine(_folder, "film.html");
        File.WriteAllText(_file, Composition);
    }

    [TearDown]
    public async Task TearDown()
    {
        // The editors go first: they follow the file, and what they write or read must not meet the folder as it is deleted.
        await TestReset.ResetShellAsync();
        Directory.Delete(_folder, recursive: true);
    }

    private async Task<EditViewModel> OpenAsync(string name)
    {
        await TestReset.ResetShellAsync();
        EditViewModel editor = await TestShell.OpenNewSceneEditorAsync(name);
        editor.Scene.Duration.Value = MediaTime.FromSeconds(10);
        editor.HistoryManager.Commit();
        await editor.GetRequiredService<SceneFileImporter>().AddAsync(editor.Scene, [_file], MediaTime.Zero, 0);
        HeadlessTestHelpers.Settle();
        // The first reading of a composition, which the editor does a moment after it is added, is not a change of the file.
        editor.HtmlCompositions!.ReconcileAll();
        editor.HistoryManager.Commit();
        return editor;
    }

    private static Element Named(EditViewModel editor, string name) => editor.Scene.Children.Single(e => e.Name.Value == name);

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        var stopwatch = System.Diagnostics.Stopwatch.StartNew();
        while (!condition())
        {
            if (stopwatch.Elapsed > TimeSpan.FromSeconds(30))
            {
                Assert.Fail("The condition was not met within 30 seconds.");
            }

            await Task.Delay(20);
            HeadlessTestHelpers.Settle();
        }
    }

    [AvaloniaTest]
    public async Task What_is_done_on_the_timeline_is_written_to_the_html_and_undo_writes_it_back()
    {
        EditViewModel editor = await OpenAsync("html-writeback");
        HtmlCompositionSync sync = editor.HtmlCompositions!;
        int undoCount = editor.HistoryManager.UndoCount;

        // What a person does: trim one element, move another, put a third on a layer of its own, and change a variable.
        Named(editor, "intro").Length.Value = MediaTime.FromSeconds(2);
        editor.HistoryManager.Commit();
        Named(editor, "title").Start.Value = MediaTime.FromSeconds(1.5);
        editor.HistoryManager.Commit();
        Named(editor, "title").ZIndex.Value = Named(editor, "film").ZIndex.Value + 5;
        editor.HistoryManager.Commit();
        ((HtmlTextVariable)Named(editor, "film").Objects.OfType<HtmlClip>().Single().Variables.Single()).Value.Value = "Goodbye";
        editor.HistoryManager.Commit();
        int steps = editor.HistoryManager.UndoCount - undoCount;
        sync.Flush();

        string written = File.ReadAllText(_file);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(steps, Is.EqualTo(4));
            Assert.That(editor.HistoryManager.UndoCount - undoCount, Is.EqualTo(4), "what the sync does itself is no step of history");
            Assert.That(editor.HistoryManager.HasPendingOperations, Is.False, "and it leaves nothing pending for the next step");
            Assert.That(written, Does.Contain("""<section id="intro" class="clip" data-start="0" data-duration="2" data-track-index="1">Intro</section>"""));
            Assert.That(written, Does.Contain("""<section id="title" class="clip" data-start="1.5" data-duration="4" data-track-index="4">Title</section>"""));
            Assert.That(written, Does.Contain("\"default\":\"Goodbye\""));
            Assert.That(Named(editor, "scene-2").Start.Value, Is.EqualTo(MediaTime.FromSeconds(2.5)), "it follows the end of the clip that was trimmed");
            Assert.That(written, Does.Contain("data-start=\"intro + 0.5\" data-duration=\"3.5\""));
        }

        // Undoing every step brings the file back as it was, to the byte.
        for (int i = 0; i < steps; i++)
        {
            editor.HistoryManager.Undo();
        }

        sync.Flush();
        Assert.That(File.ReadAllText(_file), Is.EqualTo(Composition));
        Assert.That(Named(editor, "scene-2").Start.Value, Is.EqualTo(MediaTime.FromSeconds(3.5)));
    }

    [AvaloniaTest]
    public async Task Going_back_over_several_steps_at_once_brings_the_html_back_as_it_was_and_saves_once()
    {
        EditViewModel editor = await OpenAsync("html-jump");
        int start = editor.HistoryManager.UndoCount;
        // "scene-2" moves with the end of "intro", and is moved by hand after that.
        Named(editor, "intro").Length.Value = MediaTime.FromSeconds(2);
        editor.HistoryManager.Commit();
        Named(editor, "scene-2").Start.Value = MediaTime.FromSeconds(5);
        editor.HistoryManager.Commit();
        await TestShell.WaitForAutoSavesAsync(editor);

        await editor.JumpToHistoryAsync(start);
        int saves = editor.Workspace.Activity.CountOf(SessionActivityKind.AutoSave);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(saves, Is.EqualTo(1));
            Assert.That(Named(editor, "scene-2").Start.Value, Is.EqualTo(MediaTime.FromSeconds(3.5)));
            Assert.That(File.ReadAllText(_file), Is.EqualTo(Composition));
        }
    }

    [AvaloniaTest]
    public async Task What_follows_from_an_edit_is_there_and_saved_with_it_as_soon_as_the_edit_is_committed()
    {
        EditViewModel editor = await OpenAsync("html-commit");
        await TestShell.WaitForAutoSavesAsync(editor);

        Named(editor, "intro").Length.Value = MediaTime.FromSeconds(2);
        editor.HistoryManager.Commit();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(editor.Workspace.Activity.CountOf(SessionActivityKind.AutoSave), Is.EqualTo(1));
            Assert.That(Named(editor, "scene-2").Start.Value, Is.EqualTo(MediaTime.FromSeconds(2.5)));
            Assert.That(File.ReadAllText(_file), Is.EqualTo(Composition.Replace(
                "id=\"intro\" class=\"clip\" data-start=\"0\" data-duration=\"3\"", "id=\"intro\" class=\"clip\" data-start=\"0\" data-duration=\"2\"")));
        }

        await TestShell.WaitForAutoSavesAsync(editor);
        Assert.That(Saved(Named(editor, "scene-2")).Start.Value, Is.EqualTo(MediaTime.FromSeconds(2.5)));
    }

    [AvaloniaTest]
    public async Task A_drag_that_is_going_on_is_not_written_because_another_edit_is_committed()
    {
        EditViewModel editor = await OpenAsync("html-open-gesture");
        using EditSession drag = editor.HistoryManager.BeginEdit("drag");
        using (drag.Enter())
        {
            Named(editor, "intro").Length.Value = MediaTime.FromSeconds(2);
        }

        Named(editor, "title").Start.Value = MediaTime.FromSeconds(2);
        editor.HistoryManager.Commit();
        Assert.That(File.ReadAllText(_file), Is.EqualTo(Composition));

        drag.Complete();
        Assert.That(Named(editor, "scene-2").Start.Value, Is.EqualTo(MediaTime.FromSeconds(2.5)));
    }

    [AvaloniaTest]
    public async Task An_edit_that_is_left_alone_is_written_by_itself_after_a_moment()
    {
        EditViewModel editor = await OpenAsync("html-writeback-timer");

        Named(editor, "title").Length.Value = MediaTime.FromSeconds(2.5);

        await WaitUntilAsync(() => File.ReadAllText(_file).Contains("data-duration=\"2.5\"", StringComparison.Ordinal));
    }

    // The element as its own file has it.
    private static Element Saved(Element element) => CoreSerializer.RestoreFromUri<Element>(element.Uri!);

    [AvaloniaTest]
    public async Task A_clip_that_moves_with_a_trimmed_one_is_saved_and_its_old_frames_are_dropped()
    {
        EditViewModel editor = await OpenAsync("html-follower");
        FrameCacheManager cache = editor.FrameCacheManager.Value;
        bool enabled = cache.IsEnabled;
        cache.IsEnabled = true;
        try
        {
            // "scene-2" is drawn here until it moves half a second behind the new end of "intro".
            int frame = (int)MediaTime.FromSeconds(6.5).ToFrame(editor.Player.GetFrameRate(), MidpointRounding.AwayFromZero);
            using (Ref<Bitmap> drawn = Ref<Bitmap>.Create(new Bitmap(16, 16)))
            {
                cache.Add(frame, drawn);
            }

            Named(editor, "intro").Length.Value = MediaTime.FromSeconds(2);
            editor.HistoryManager.Commit();

            bool isCached = cache.TryGet(frame, out Ref<Bitmap>? cached);
            cached?.Dispose();
            Assert.That(isCached, Is.False);
        }
        finally
        {
            cache.Clear();
            cache.IsEnabled = enabled;
        }

        await TestShell.WaitForAutoSavesAsync(editor);
        Assert.That(Saved(Named(editor, "scene-2")).Start.Value, Is.EqualTo(MediaTime.FromSeconds(2.5)));
    }

    // The picture takes its file at once, and its place when the browser has said where that is, which can be after the next edit.
    [AvaloniaTest]
    public async Task The_place_that_a_picture_takes_a_moment_after_its_file_is_saved()
    {
        void WritePicture(string name, int scale)
        {
            using var bitmap = new SKBitmap(
                HtmlCompositionTimelineTests.InPlaceBrowser.PictureWidth * scale, HtmlCompositionTimelineTests.InPlaceBrowser.PictureHeight * scale);
            using SKData data = bitmap.Encode(SKEncodedImageFormat.Png, 100);
            File.WriteAllBytes(Path.Combine(_folder, name), data.ToArray());
        }

        static string Describe(Element element)
        {
            SourceImage image = element.Objects.OfType<SourceImage>().Single();
            float scale = ((TransformGroup)image.Transform.Value!).Children.OfType<ScaleTransform>().SingleOrDefault()?.ScaleX.Value ?? 100;
            return FormattableString.Invariant($"{Path.GetFileName(image.Source.Value!.Uri.LocalPath)} at {scale:0.##} %");
        }

        WritePicture("photo.png", 1);
        WritePicture("large.png", 2);
        File.WriteAllText(_file, Composition
            .Replace("\"default\":\"Hello\"}", "\"default\":\"Hello\"},{\"id\":\"picture\",\"type\":\"image\",\"default\":\"photo.png\"}")
            .Replace("</div>", """<img id="photo" data-var-src="picture" data-start="0" data-duration="8" data-track-index="3"></div>"""));
        IHtmlPageProvider? previous = TestShell.Decoders.HtmlPages;
        TestShell.Decoders.HtmlPages = new HtmlCompositionTimelineTests.InPlaceBrowser();
        try
        {
            EditViewModel editor = await OpenAsync("html-late-place");
            HtmlClip page = Named(editor, "film").Objects.OfType<HtmlClip>().Single();
            ((HtmlTextVariable)page.Variables.Single(v => v.Name.Value == "picture")).Value.Value = "large.png";
            editor.HistoryManager.Commit();
            Named(editor, "title").Start.Value = MediaTime.FromSeconds(2);
            editor.HistoryManager.Commit();
            Assert.That(Describe(Named(editor, "photo")), Is.EqualTo("large.png at 100 %"), "the browser has not been asked yet");

            await WaitUntilAsync(() => Describe(Named(editor, "photo")) == "large.png at 50 %");
            await TestShell.WaitForAutoSavesAsync(editor);

            Assert.That(Describe(Saved(Named(editor, "photo"))), Is.EqualTo("large.png at 50 %"));
        }
        finally
        {
            TestShell.Decoders.HtmlPages = previous;
        }
    }

    [AvaloniaTest]
    public async Task An_edit_that_is_going_on_is_not_saved_by_what_a_composition_changes_meanwhile()
    {
        EditViewModel editor = await OpenAsync("html-gesture");
        await TestShell.WaitForAutoSavesAsync(editor);
        // As in a drag that is held still for a moment: it is written, what follows from it is there, and it is not over.
        Named(editor, "intro").Length.Value = MediaTime.FromSeconds(2);
        editor.HtmlCompositions!.Flush();
        Assert.That(Named(editor, "scene-2").Start.Value, Is.EqualTo(MediaTime.FromSeconds(2.5)));
        await TestShell.WaitForAutoSavesAsync(editor);
        Assert.That(Saved(Named(editor, "intro")).Length.Value, Is.EqualTo(MediaTime.FromSeconds(3)));

        editor.HistoryManager.Commit();
        await TestShell.WaitForAutoSavesAsync(editor);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(Saved(Named(editor, "intro")).Length.Value, Is.EqualTo(MediaTime.FromSeconds(2)));
            Assert.That(Saved(Named(editor, "scene-2")).Start.Value, Is.EqualTo(MediaTime.FromSeconds(2.5)));
        }
    }

    [AvaloniaTest]
    public async Task A_copy_of_a_clip_is_left_alone_by_a_reload_and_the_person_is_told_once()
    {
        EditViewModel editor = await OpenAsync("html-copy");
        using var notifications = new NotificationCapture(TestShell.Notifications);
        // What duplicating or pasting the element of a clip makes: another element tied to the same clip.
        HtmlCompositionPlan plan = HtmlCompositionPlanner.Plan(_file, File.ReadAllText(_file));
        Element copy = HtmlCompositionElements.Create(plan, plan.Elements.Single(e => e.ClipId == "intro" && e.Role == HtmlElementRole.Clip));
        copy.Name.Value = "intro copy";
        editor.Scene.Children.Add(copy);
        editor.HistoryManager.Commit();

        File.WriteAllText(_file, Composition.Replace("</div>", """<section id="outro" class="clip" data-start="6" data-duration="2" data-track-index="1">Outro</section></div>"""));
        await WaitUntilAsync(() => editor.Scene.Children.Any(e => e.Name.Value == "outro"));
        File.WriteAllText(_file, File.ReadAllText(_file).Replace("data-duration=\"2\" data-track-index=\"1\">Outro", "data-duration=\"3\" data-track-index=\"1\">Outro"));
        await WaitUntilAsync(() => editor.Scene.Children.Single(e => e.Name.Value == "outro").Length.Value == MediaTime.FromSeconds(3));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(editor.Scene.Children, Does.Contain(copy), "the copy is not taken away with what was added to it");
            Notification told = notifications.All.Single(n => n.Title == "film.html");
            Assert.That(told.Message, Does.Contain("intro"), "and the person is told once that it does not follow the file");
        }
    }

    [AvaloniaTest]
    public async Task Undo_goes_back_through_what_an_agent_wrote_while_an_edit_waited_to_be_written()
    {
        EditViewModel editor = await OpenAsync("html-undo-meanwhile");
        string[] Described() =>
        [
            .. editor.Scene.Children.Select(e =>
                $"{e.Name.Value}: {e.Start.Value}, {((HtmlTextVariable)e.Objects.OfType<HtmlClip>().Single().Variables.Single()).Value.Value}").Order(),
        ];
        void Write(string before, string after) => File.WriteAllText(_file, File.ReadAllText(_file).Replace(before, after, StringComparison.Ordinal));
        string[] start = Described();
        int undoCount = editor.HistoryManager.UndoCount;
        Write("\"Hello\"", "\"Hi\"");
        await WaitUntilAsync(() => Described().All(e => e.EndsWith("Hi", StringComparison.Ordinal)));
        // An edit that was not committed waits.
        Named(editor, "title").Start.Value = MediaTime.FromSeconds(1.5);

        Write("\"Hi\"", "\"Hey\"");
        editor.HtmlCompositions!.Flush();
        await WaitUntilAsync(() => Described().All(e => e.EndsWith("Hey", StringComparison.Ordinal)));
        Assert.That(editor.HistoryManager.UndoCount - undoCount, Is.EqualTo(3), "each change of the file is a step, and so is the move");
        while (editor.HistoryManager.UndoCount > undoCount)
        {
            editor.HistoryManager.Undo();
        }

        Assert.That(Described(), Is.EqualTo(start));
    }

    [AvaloniaTest]
    public async Task What_was_done_a_moment_before_the_scene_is_saved_is_written_to_the_html_by_the_save()
    {
        EditViewModel editor = await OpenAsync("html-save");

        Named(editor, "intro").Start.Value = MediaTime.FromSeconds(1.5);
        // Saved before the edit is committed, and before the moment that the sync waits to write has passed.
        Assert.That(await editor.SaveAsync(), Is.True);

        Assert.That(File.ReadAllText(_file), Does.Contain("""<section id="intro" class="clip" data-start="1.5" data-duration="3" data-track-index="1">"""));
    }

    [AvaloniaTest]
    public async Task A_saved_project_opens_with_its_clips_on_their_layers_after_the_page_element_was_moved()
    {
        EditViewModel editor = await OpenAsync("html-reopen");
        Dictionary<string, int> Layers(EditViewModel of) => of.Scene.Children.ToDictionary(e => e.Name.Value, e => e.ZIndex.Value);
        // A move of the page element writes nothing to the file, so the lanes of the clips are the ones from before it.
        Named(editor, "film").ZIndex.Value++;
        editor.HistoryManager.Commit();
        Dictionary<string, int> saved = Layers(editor);
        Assert.That(await editor.SaveAsync(), Is.True);

