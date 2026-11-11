using Beutl.Audio;
using Beutl.Editor.Html;
using Beutl.Editor.Services;
using Beutl.Graphics;
using Beutl.ProjectSystem;

namespace Beutl.UnitTests.Editor.Html;

[TestFixture]
public sealed class HtmlCompositionImporterTests
{
    private const string Composition = """
        <!doctype html>
        <html>
        <head>
        <style>
          #root { position: relative; width: 1920px; height: 1080px; background: #101010; }
          .clip { position: absolute; inset: 0; }
          #title { z-index: 5; }
        </style>
        </head>
        <body>
        <div id="root" data-composition-id="main" data-start="0" data-duration="10" data-width="1280" data-height="720">
          <section id="intro" class="clip" data-start="0" data-duration="3" data-track-index="1">Intro</section>
          <section id="result" class="clip" data-start="intro + 0.5" data-duration="3" data-track-index="1">Result</section>
          <section id="title" class="clip" data-start="1" data-duration="4" data-track-index="2">Title</section>
          <video id="demo" src="./media/demo.mp4" data-start="result" data-duration="2" data-has-audio="true" data-media-start="1.5" data-playback-rate="2"></video>
          <img id="logo" src="logo.png" data-start="0">
          <audio id="music" src="m.mp3" data-start="0" data-duration="8" data-volume="0.5"></audio>
          <div id="card" data-composition-id="card" data-composition-src="compositions/card.html" data-start="7" data-duration="3"></div>
        </div>
        </body>
        </html>
        """;

    private string _folder = null!;
    private string _file = null!;

    [SetUp]
    public void SetUp()
    {
        _folder = Directory.CreateTempSubdirectory("html-import-").FullName;
        _file = Path.Combine(_folder, "index.html");
        File.WriteAllText(_file, Composition);
    }

    [TearDown]
    public void TearDown() => Directory.Delete(_folder, recursive: true);

    [Test]
    public void Each_clip_is_an_element_with_its_own_start_length_and_layer_and_the_page_is_under_them()
    {
        HtmlCompositionImport import = HtmlCompositionImporter.Prepare(_file);

        Element At(string name) => import.Elements.Single(e => e.Name.Value == name);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(import.Elements.Select(e => e.Name.Value), Is.EqualTo(new[]
            {
                "index", "intro", "result", "title", "demo", "demo (audio)", "logo", "music", "card",
            }));
            Assert.That(At("index").ZIndex.Value, Is.Zero);
            Assert.That(At("index").Start.Value, Is.EqualTo(MediaTime.Zero));
            Assert.That(At("index").Length.Value, Is.EqualTo(MediaTime.FromSeconds(10)));

            Assert.That(At("intro").Start.Value, Is.EqualTo(MediaTime.Zero));
            Assert.That(At("intro").Length.Value, Is.EqualTo(MediaTime.FromSeconds(3)));
            Assert.That(At("result").Start.Value, Is.EqualTo(MediaTime.FromSeconds(3.5)), "it follows the end of 'intro' by half a second");
            Assert.That(At("demo").Start.Value, Is.EqualTo(MediaTime.FromSeconds(6.5)));
            Assert.That(At("card").Start.Value, Is.EqualTo(MediaTime.FromSeconds(7)));

            // Lane 1 is layer 2, over the page's layer 0 and its own lane 0; 'title' paints above the clips it plays with.
            Assert.That(At("intro").ZIndex.Value, Is.EqualTo(2));
            Assert.That(At("result").ZIndex.Value, Is.EqualTo(2), "it plays after 'intro', so its lane is its layer");
            Assert.That(At("demo").ZIndex.Value, Is.EqualTo(1), "it asks for no lane and plays with nothing under it");
            Assert.That(At("demo (audio)").ZIndex.Value, Is.EqualTo(At("demo").ZIndex.Value + 1), "the sound of a video is under its picture");
            Assert.That(At("logo").ZIndex.Value, Is.EqualTo(3), "it paints above 'intro', which it plays with");
            Assert.That(At("title").ZIndex.Value, Is.EqualTo(5), "z-index 5 paints above all that it plays with, and lane 2 is not that high");
        }
    }

    [Test]
    public void A_clip_the_page_draws_holds_a_page_that_draws_that_clip_and_the_page_holds_the_page_without_clips()
    {
        HtmlCompositionImport import = HtmlCompositionImporter.Prepare(_file);
        Element intro = import.Elements.Single(e => e.Name.Value == "intro");
        Element page = import.Elements.Single(e => e.Name.Value == "index");

        var introClip = (HtmlClip)intro.Objects.Single();
        var pageClip = (HtmlClip)page.Objects.Single();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(introClip.ClipId.Value, Is.EqualTo("intro"));
            Assert.That(introClip.IsEnabled.Value, Is.True);
            Assert.That(introClip.Source.Value!.Uri.LocalPath, Is.EqualTo(_file));
            Assert.That(introClip.Width.Value, Is.EqualTo(1280), "the size the composition says it has");
            Assert.That(introClip.Height.Value, Is.EqualTo(720));
            Assert.That(pageClip.ClipId.Value, Is.Empty);
            Assert.That(HtmlCompositionElements.FindTie(intro), Is.SameAs(introClip));
        }
    }

    [Test]
    public void The_elements_that_draw_the_page_hold_the_variables_it_declares_at_their_defaults_and_media_elements_hold_none()
    {
        File.WriteAllText(_file, Composition.Replace(
            "<html>", """<html data-composition-variables='[{"id":"title","type":"string","default":"Hello"},{"id":"size","type":"number","default":48}]'>"""));

        HtmlCompositionImport import = HtmlCompositionImporter.Prepare(_file, InPlaceBrowser.Services);

        var drawing = import.Elements.Select(e => (Element: e, Clips: e.Objects.OfType<HtmlClip>().Where(c => c.IsEnabled.Value).ToList())).ToList();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(drawing.Where(d => d.Clips.Count == 1).Select(d => d.Element.Name.Value), Is.EqualTo(new[] { "index", "intro", "result", "title", "card" }));
            foreach ((Element element, List<HtmlClip> clips) in drawing.Where(d => d.Clips.Count == 1))
            {
                Assert.That(clips[0].Variables.Select(v => v.Name.Value), Is.EqualTo(new[] { "title", "size" }), element.Name.Value);
                Assert.That(((HtmlTextVariable)clips[0].Variables[0]).Value.Value, Is.EqualTo("Hello"), element.Name.Value);
                Assert.That(((HtmlNumberVariable)clips[0].Variables[1]).Value.Value, Is.EqualTo(48f), element.Name.Value);
            }

            Assert.That(import.Elements.SelectMany(e => e.Objects.OfType<HtmlClip>().Where(c => !c.IsEnabled.Value)).SelectMany(c => c.Variables), Is.Empty);
        }
    }

    [Test]
    public void A_lane_far_beyond_what_a_timeline_shows_is_bounded_and_adding_the_composition_returns()
    {
        File.WriteAllText(_file, Composition.Replace(
            """data-start="1" data-duration="4" data-track-index="2">Title""", """data-start="1" data-duration="4" data-track-index="1000000000">Title"""));

        HtmlCompositionImport import = HtmlCompositionImporter.Prepare(_file);
        Element title = import.Elements.Single(e => e.Name.Value == "title");

        // The lane is what the timeline draws, and not what decides the picture; the layers are walked one by one on the way in.
        Assert.That(title.ZIndex.Value, Is.LessThanOrEqualTo(HtmlClipLayers.MaxLane + 1));
        Assert.That(import.Plan.Notes, Has.Some.Contain("title").And.Some.Contain("data-track-index"));

        var scene = new Scene(1920, 1080, "s");
        Task adding = Task.Run(() => HtmlCompositionImporter.Add(
            scene, import, e => new Uri(Path.Combine(_folder, e.Id.Value.ToString("N") + ".belm")), autoAdjustDuration: true));
        Assert.That(adding.Wait(TimeSpan.FromSeconds(30)), Is.True);
        Assert.That(scene.Children.Max(e => e.ZIndex.Value), Is.LessThanOrEqualTo(HtmlClipLayers.MaxLane + 1));
    }

    [Test]
    public void A_file_larger_than_a_composition_can_be_is_a_page_and_is_not_read_to_find_out()
    {
        string large = Path.Combine(_folder, "large.html");
        using (FileStream stream = File.Create(large))
        {
            stream.Write(System.Text.Encoding.UTF8.GetBytes(Composition));
            // What follows the markup is not text, and the clips are all at the start, where reading would find them.
            stream.SetLength(HtmlCompositionPlanner.MaxFileBytes + 1);
        }

        Assert.That(SceneFileImporter.HasClips(_file), Is.True);
        Assert.That(SceneFileImporter.HasClips(large), Is.False);
    }

    [Test]
    public void A_length_that_is_only_a_guess_does_not_decide_how_long_the_page_is()
    {
        const string Page = """
            <!doctype html>
            <html>
            <body>
            <div id="root" data-composition-id="main" data-start="0" data-duration="10" data-width="1280" data-height="720">
              <video id="demo" src="a.mp4" data-start="8" data-track-index="1"></video>
            </div>
            </body>
            </html>
            """;
        File.WriteAllBytes(Path.Combine(_folder, "a.mp4"), []);
        string file = Path.Combine(_folder, "guess.html");

        // Where the media cannot be measured, the clip lasts the default, which ends after the composition does.
        HtmlCompositionPlan guessed = HtmlCompositionPlanner.Plan(file, Page);
        HtmlCompositionPlan measured = HtmlCompositionPlanner.Plan(file, Page, _ => 6);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(guessed.Elements.Single(e => e.ClipId == "demo").LengthIsGuess, Is.True);
            Assert.That(guessed.Elements[0].Length, Is.EqualTo(MediaTime.FromSeconds(10)), "a guess does not make the page longer");
            Assert.That(measured.Elements[0].Length, Is.EqualTo(MediaTime.FromSeconds(14)), "a length that is known does");
        }
    }

    [Test]
    public void A_composition_that_says_no_length_lasts_as_long_as_its_clips_do_even_when_the_length_of_one_is_a_guess()
    {
        const string Page = """
            <!doctype html>
            <html>
            <body>
            <div id="root" data-composition-id="main" data-start="0" data-width="1280" data-height="720">
              <section id="known" data-start="0" data-duration="KNOWN"></section>
              <video id="demo" src="a.mp4" data-start="START" data-track-index="1"></video>
            </div>
            </body>
            </html>
            """;
        File.WriteAllBytes(Path.Combine(_folder, "a.mp4"), []);
        string file = Path.Combine(_folder, "nolength.html");
        string With(string known, string start) => Page.Replace("KNOWN", known).Replace("START", start);

        HtmlCompositionPlan atZero = HtmlCompositionPlanner.Plan(file, With("0.5", "0"));
        HtmlCompositionPlan later = HtmlCompositionPlanner.Plan(file, With("0.5", "3"));
        HtmlCompositionPlan beyond = HtmlCompositionPlanner.Plan(file, With("9", "0"));
        HtmlCompositionPlan measured = HtmlCompositionPlanner.Plan(file, With("0.5", "3"), _ => 6);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(atZero.Elements[0].Length, Is.EqualTo(MediaTime.FromSeconds(5)), "the page is not shorter than the clip that plays on");
            Assert.That(atZero.Elements[0].LengthIsGuess, Is.True, "and it is said that it is a guess");
            Assert.That(later.Elements[0].Length, Is.EqualTo(MediaTime.FromSeconds(8)));
            Assert.That(beyond.Elements[0].Length, Is.EqualTo(MediaTime.FromSeconds(9)), "a length that is known is longer than the guess");
            Assert.That(beyond.Elements[0].LengthIsGuess, Is.False);
            Assert.That(measured.Elements[0].Length, Is.EqualTo(MediaTime.FromSeconds(9)));
            Assert.That(measured.Elements[0].LengthIsGuess, Is.False, "a length that is measured is not a guess");
        }
    }

    [Test]
    public void A_video_whose_file_is_not_local_has_no_element_for_its_sound()
    {
        File.WriteAllText(_file, """
            <div id="r" data-composition-id="c" data-start="0" data-duration="4">
              <video id="web" src="https://example.com/a.mp4" data-start="0" data-duration="2" data-has-audio="true"></video>
              <video id="here" src="a.mp4" data-start="0" data-duration="2" data-has-audio="true"></video>
            </div>
            """);

        HtmlCompositionPlan plan = HtmlCompositionPlanner.PlanFile(_file);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(plan.Elements.Where(e => e.Role == HtmlElementRole.Audio).Select(e => e.ClipId), Is.EqualTo(new[] { "here" }),
                "the page draws the video that it can load, and has no sound of it to give");
            Assert.That(plan.Elements.Where(e => e.Role == HtmlElementRole.Clip).Select(e => e.ClipId), Is.EqualTo(new[] { "web", "here" }));
        }
    }

    [Test]
    public void The_variables_of_a_page_larger_than_a_composition_can_be_are_not_read_to_find_them()
    {
        const string Markup = """<html data-composition-variables='[{"id":"title","type":"string","default":"Hello"}]'><body></body></html>""";
        string small = Path.Combine(_folder, "small.html");
        File.WriteAllText(small, Markup);
        string large = Path.Combine(_folder, "large-variables.html");
        using (FileStream stream = File.Create(large))
        {
            stream.Write(System.Text.Encoding.UTF8.GetBytes(Markup));
            // What follows the markup is not text, and the declaration is at the start, where reading would find it.
            stream.SetLength(HtmlCompositionPlanner.MaxFileBytes + 1);
        }

        using (Assert.EnterMultipleScope())
        {
            Assert.That(SceneFileImporter.CreatePageClip(small).Variables.Select(v => v.Name.Value), Is.EqualTo(new[] { "title" }));
            Assert.That(SceneFileImporter.CreatePageClip(large).Variables, Is.Empty);
        }
    }

    [Test]
    public void Media_clips_are_elements_of_Beutls_own_media_with_the_clip_tied_beside_them_and_switched_off()
    {
        HtmlCompositionImport import = HtmlCompositionImporter.Prepare(_file, InPlaceBrowser.Services);
