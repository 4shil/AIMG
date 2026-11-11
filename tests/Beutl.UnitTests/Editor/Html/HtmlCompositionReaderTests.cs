using Beutl.Editor.Html;

namespace Beutl.UnitTests.Editor.Html;

[TestFixture]
public sealed class HtmlCompositionReaderTests
{
    private const string Sample = """
        <!doctype html>
        <html lang="en" data-composition-variables='[{"id":"title","type":"string","default":"Hello"}]'>
        <head>
        <style>
          body { margin: 0; }
          #root { position: relative; width: 1920px; height: 1080px; background: #0a0a0a; }
          .clip { position: absolute; inset: 0; }
          .over { z-index: 5; }
          /* #intro { z-index: 99 } */
        </style>
        <script>window.__hf = { duration: 10, seek(t) { if (t < 1) { document.write("<b data-start='9' id='fake'>"); } } };</script>
        </head>
        <body>
        <div id="root" data-composition-id="main" data-start="0" data-duration="10" data-width="1920" data-height="1080">
          <section id="intro" class="clip" data-start="0" data-duration="3" data-track-index="1">Intro</section>
          <section id="result" class="clip over" data-start="intro + 0.5" data-duration="3" data-track-index="2">R</section>
          <video id="demo" src="./a.mp4" data-start="result" data-has-audio="true" data-media-start="2" muted></video>
          <img id="logo" src="logo.png" data-start="1">
          <audio id="music" src="m.mp3" data-start="0" data-duration="8"></audio>
          <div id="card" data-composition-id="card" data-composition-src="compositions/card.html" data-start="6" data-duration="4"><span id="inner" data-start="0" data-duration="1"></span></div>
          <p id="plain">untimed</p>
        </div>
        <template><div id="templated" data-start="0" data-duration="1"></div></template>
        </body>
        </html>
        """;

    [Test]
    public void The_top_level_timed_clips_with_an_id_are_the_clips()
    {
        HtmlComposition composition = HtmlCompositionReader.Read(Sample, _ => 10);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(composition.Id, Is.EqualTo("main"));
            Assert.That(composition.Width, Is.EqualTo(1920));
            Assert.That(composition.Height, Is.EqualTo(1080));
            Assert.That(composition.RootDuration, Is.EqualTo(10));
            Assert.That(composition.Clips.Select(c => c.Id), Is.EqualTo(new[] { "intro", "result", "demo", "logo", "music", "card" }));
            Assert.That(composition.Clips.Select(c => c.Kind), Is.EqualTo(new[]
            {
                HtmlClipKind.Element, HtmlClipKind.Element, HtmlClipKind.Video, HtmlClipKind.Image, HtmlClipKind.Audio, HtmlClipKind.Composition,
            }));
        }
    }

    [Test]
    public void A_relative_start_follows_the_end_of_the_clip_it_names()
    {
        HtmlComposition composition = HtmlCompositionReader.Read(Sample, _ => 10);
        HtmlClipInfo result = composition.Clips.Single(c => c.Id == "result");
        HtmlClipInfo demo = composition.Clips.Single(c => c.Id == "demo");

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Start, Is.EqualTo(3.5).Within(1e-9));
            Assert.That(result.ReferenceId, Is.EqualTo("intro"));
            Assert.That(result.ReferenceOffset, Is.EqualTo(0.5));
            Assert.That(result.IsStartResolved, Is.True);
            Assert.That(demo.Start, Is.EqualTo(6.5).Within(1e-9));
            Assert.That(demo.ReferenceId, Is.EqualTo("result"));
        }
    }

    [Test]
    public void Media_say_how_long_they_play_from_the_file_when_the_markup_does_not()
    {
        HtmlComposition composition = HtmlCompositionReader.Read(Sample, src => src == "./a.mp4" ? 10 : null);
        HtmlClipInfo demo = composition.Clips.Single(c => c.Id == "demo");
        HtmlClipInfo logo = composition.Clips.Single(c => c.Id == "logo");
        HtmlClipInfo music = composition.Clips.Single(c => c.Id == "music");

        using (Assert.EnterMultipleScope())
        {
            Assert.That(demo.Duration, Is.EqualTo(8).Within(1e-9), "the file's length less where the clip starts in it");
            Assert.That(demo.IsDurationDeclared, Is.False);
            Assert.That(demo.MediaStart, Is.EqualTo(2));
            Assert.That(demo.HasAudio, Is.True);
            Assert.That(demo.Source, Is.EqualTo("./a.mp4"));
            Assert.That(logo.Duration, Is.EqualTo(HtmlCompositionReader.DefaultImageSeconds));
            Assert.That(music.Duration, Is.EqualTo(8));
            Assert.That(music.IsDurationDeclared, Is.True);
        }
    }

    // A page whose variables name files, and one clip of it.
    private static string BoundPage(string clip) => $$"""
        <html data-composition-variables='[
          {"id":"logo","type":"image","default":"bound.png"}, {"id":"clip","type":"string","default":"bound.mp4"},
          {"id":"voice","type":"string","default":"bound.mp3"}, {"id":"empty","type":"string","default":""},
          {"id":"count","type":"number","default":2}]'>
        <body><div data-composition-id="m">{{clip}}</div></body>
        </html>
        """;

    // The default of the variable that data-var-src names is the file, as the page gives it; with no text to give, the src is.
    [TestCase("""<img id="a" data-start="0" data-var-src="logo" src="a.png">""", "bound.png")]
    [TestCase("""<video id="a" data-start="0" data-var-src="clip"></video>""", "bound.mp4")]
    [TestCase("""<audio id="a" data-start="0" data-var-src="voice" src="a.mp3"></audio>""", "bound.mp3")]
    [TestCase("""<video id="a" data-start="0"><source data-var-src="clip" src="a.mp4"></video>""", "bound.mp4")]
    [TestCase("""<video id="a" data-start="0"><source src="a.mp4"><source data-var-src="clip" src="b.mp4"></video>""", "a.mp4")]
    [TestCase("""<img id="a" data-start="0" data-var-src="empty" src="a.png">""", "a.png")]
    [TestCase("""<img id="a" data-start="0" data-var-src="count" src="a.png">""", "a.png")]
    [TestCase("""<img id="a" data-start="0" data-var-src="undeclared" src="a.png">""", "a.png")]
    public void A_media_clip_takes_its_file_from_the_variable_of_its_data_var_src(string clip, string file)
    {
        HtmlComposition composition = HtmlCompositionReader.Read(BoundPage(clip));

        Assert.That(composition.Clips.Single().Source, Is.EqualTo(file));
    }

    [Test]
    public void The_declaration_that_is_read_is_the_one_that_a_changed_value_is_written_to()
    {
        // A declaration that the page does not have, being in a comment, is not the one.
        string html = "<!-- <html data-composition-variables='[{\"id\":\"logo\",\"default\":\"old.png\"}]'> -->\n"
            + BoundPage("""<img id="a" data-start="0" data-var-src="logo" src="a.png">""");

        Assert.That(HtmlCompositionReader.Read(html).Clips.Single().Source, Is.EqualTo("bound.png"));
    }

    [Test]
    public void A_video_that_does_not_say_how_long_it_plays_lasts_as_long_as_the_file_of_its_variable()
    {
        string html = BoundPage("""<video id="a" data-start="0" data-var-src="clip" src="a.mp4"></video>""");

        HtmlComposition composition = HtmlCompositionReader.Read(html, src => src == "bound.mp4" ? 5 : 3);

        Assert.That(composition.Clips.Single().Duration, Is.EqualTo(5));
    }

    [Test]
    public void A_clip_that_follows_a_clip_of_unknown_length_has_no_start()
    {
        HtmlComposition composition = HtmlCompositionReader.Read(Sample, _ => null);
        HtmlClipInfo demo = composition.Clips.Single(c => c.Id == "demo");

        using (Assert.EnterMultipleScope())
        {
            Assert.That(demo.Duration, Is.Null);
            Assert.That(demo.IsStartResolved, Is.True, "it follows 'result', which has a length");
        }

        const string html = """
            <div id="r" data-composition-id="c" data-start="0">
              <video id="v" src="v.mp4" data-start="0"></video>
              <div id="after" data-start="v" data-duration="1"></div>
            </div>
            """;
        HtmlClipInfo after = HtmlCompositionReader.Read(html, _ => null).Clips.Single(c => c.Id == "after");
        using (Assert.EnterMultipleScope())
        {
            Assert.That(after.IsStartResolved, Is.False);
            Assert.That(after.Start, Is.Zero);
        }
    }

    [Test]
    public void Clips_that_follow_each_other_in_a_circle_have_no_start_and_say_so()
    {
        const string html = """
            <div id="r" data-composition-id="c" data-start="0">
              <div id="a" data-start="b" data-duration="1"></div>
              <div id="b" data-start="a" data-duration="1"></div>
            </div>
            """;
        HtmlComposition composition = HtmlCompositionReader.Read(html);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(composition.Clips.Any(c => c.IsStartResolved), Is.False);
            Assert.That(composition.Notes, Is.Not.Empty);
        }
    }

    [Test]
    public void What_a_nested_composition_holds_and_what_a_template_holds_are_not_clips()
    {
        HtmlComposition composition = HtmlCompositionReader.Read(Sample, _ => 10);

        Assert.That(composition.Clips.Select(c => c.Id), Does.Not.Contain("inner").And.Not.Contain("templated").And.Not.Contain("fake"));
    }

    [Test]
    public void The_z_index_comes_from_the_rules_of_the_page_and_the_style_attribute()
    {
        const string html = """
            <style>
              .a { z-index: 2 }
              #b { z-index: 3 }
              .a.hot { z-index: 9 }
              div > #e { z-index: 4 }
              #g { z-index: 7 !important }
              @media (min-width: 10px) { #c { z-index: 50 } }
            </style>
            <div id="r" data-composition-id="c" data-start="0">
              <div id="a" class="a" data-start="0" data-duration="1"></div>
              <div id="b" class="a" data-start="0" data-duration="1"></div>
              <div id="c" data-start="0" data-duration="1" style="z-index: 12"></div>
              <div id="d" class="a hot" data-start="0" data-duration="1" style="z-index:auto"></div>
              <div id="e" data-start="0" data-duration="1"></div>
              <div id="f" data-start="0" data-duration="1" style="color: red; z-index: -1"></div>
              <div id="g" data-start="0" data-duration="1" style="z-index: 1"></div>
              <div id="h" data-start="0" data-duration="1"></div>
            </div>
            """;
        HtmlComposition composition = HtmlCompositionReader.Read(html);
        int? Z(string id) => composition.Clips.Single(c => c.Id == id).ZIndex;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(Z("a"), Is.EqualTo(2));
            Assert.That(Z("b"), Is.EqualTo(3), "an id outweighs a class");
            Assert.That(Z("c"), Is.EqualTo(12), "the style attribute, and not the media query that is not read");
            Assert.That(Z("d"), Is.Null, "z-index: auto in the style attribute");
            Assert.That(Z("e"), Is.EqualTo(4), "a child combinator");
            Assert.That(Z("f"), Is.EqualTo(-1));
            Assert.That(Z("g"), Is.EqualTo(7), "!important in a rule beats the style attribute");
            Assert.That(Z("h"), Is.Null);
        }
    }

    [Test]
    public void A_comment_mark_in_a_string_of_a_style_sheet_hides_no_rule()
    {
        const string html = """
            <style>
              .a::after { content: "/*" }
              #a { z-index: 5 } /* a real comment */
            </style>
            <div id="r" data-composition-id="c" data-start="0">
              <div id="a" data-start="0" data-duration="1"></div>
            </div>
            """;

        Assert.That(HtmlCompositionReader.Read(html).Clips.Single().ZIndex, Is.EqualTo(5));
    }

    [TestCase("12.5", null, 12.5)]
    [TestCase("  3 ", null, 3)]
    [TestCase("intro", "intro", 0)]
    [TestCase("intro + 2", "intro", 2)]
    [TestCase("intro - 0.5", "intro", -0.5)]
    [TestCase("intro+1", "intro", 1)]
    [TestCase("intro -1.25", "intro", -1.25)]
    [TestCase("scene-2", "scene-2", 0)]
    [TestCase("a.b:c - 1", "a.b:c", -1)]
    public void Data_start_is_read_as_HyperFrames_reads_it(string text, string? reference, double value)
    {
        Assert.That(HtmlCompositionReader.TryParseStart(text, out string? referenceId, out double parsed), Is.True);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(referenceId, Is.EqualTo(reference));
            Assert.That(parsed, Is.EqualTo(value));
        }
    }

    [TestCase("")]
    [TestCase("intro +")]
    [TestCase("intro * 2")]
    [TestCase("+ 2")]
    [TestCase("a b + 2")]
    public void A_data_start_that_is_not_in_the_grammar_is_refused(string text)
    {
        Assert.That(HtmlCompositionReader.TryParseStart(text, out _, out _), Is.False);
    }

    [Test]
    public void The_negative_start_of_an_absolute_clip_is_held_at_zero_as_HyperFrames_holds_it()
    {
        const string html = """<div id="r" data-composition-id="c" data-start="0"><div id="a" data-start="-2" data-duration="1"></div></div>""";

        Assert.That(HtmlCompositionReader.Read(html).Clips.Single().Start, Is.Zero);
    }

    [Test]
    public void Without_a_composition_id_the_body_is_the_root()
    {
        const string html = """<html><body><div id="a" data-start="1" data-duration="2"></div><div id="b" data-start="0" data-duration="1"></div></body></html>""";
        HtmlComposition composition = HtmlCompositionReader.Read(html);

        Assert.That(composition.Clips.Select(c => c.Id), Is.EqualTo(new[] { "a", "b" }));
        Assert.That(composition.Length, Is.EqualTo(3));
    }

    [Test]
