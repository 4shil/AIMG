using Beutl.Composition;
using Beutl.Configuration;
using Beutl.Engine;
using Beutl.Graphics;
using Beutl.Graphics.Effects;
using Beutl.Graphics.Rendering;
using Beutl.Graphics.Shapes;
using Beutl.Graphics.Transformation;
using Beutl.Media;
using Beutl.Media.Decoding;
using Beutl.Media.Html;
using Beutl.Media.Pixel;
using Beutl.Media.Source;
using Beutl.ProjectSystem;
using Beutl.UnitTests.Engine.Graphics.Backend;

namespace Beutl.UnitTests.Engine.Html;

/// <summary>
/// The clips of a composition that sit next to each other on the timeline are drawn in one render of the page, and are split where
/// something of Beutl's goes between them or changes one of them. The browser is a fake that draws the clips as boxes, so the
/// tests count what the page was asked for and look at what the scene shows.
/// </summary>
/// <remarks>
/// The page is 64 by 48 pixels: a blue bar along the bottom; <c>a</c> (red, 0 to 30), <c>b</c> (green, 20 to 50) painted over it
/// and <c>c</c> (white, at the top right). The page paints them in that order, a under b under c.
/// </remarks>
[TestFixture]
public sealed class HtmlClipGroupTests
{
    private const int FrameWidth = 64;
    private const int FrameHeight = 48;

    private const uint Red = 0xFFFF0000;
    private const uint Green = 0xFF00FF00;
    private const uint White = 0xFFFFFFFF;
    private const uint Blue = 0xFF0000FF;

    private string _folder = null!;

    [SetUp]
    public void SetUp()
    {
        _folder = Path.Combine(Path.GetTempPath(), "beutl-html-group-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_folder);
        File.WriteAllText(Path.Combine(_folder, "index.html"), "<html></html>");
    }

    [TearDown]
    public void TearDown() => Directory.Delete(_folder, recursive: true);

    [Test]
    public void Clips_next_to_each_other_are_one_render_of_the_page()
    {
        FakeHtmlPageProvider provider = CreateProvider();

        WithScene(provider, (scene, renderer) =>
        {
            AddClips(scene, ("", 0), ("a", 1), ("b", 2), ("c", 3));
            using Bitmap frame = RenderFrame(renderer, 1);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(provider.RenderedParts, Has.Count.EqualTo(1), "one render for the page and its three clips");
                Assert.That(provider.RenderedParts[0].Parts, Is.EqualTo(HtmlClipSet.Create(includesPage: true, ["a", "b", "c"])));
                Assert.That(provider.Opened, Has.Count.EqualTo(1));
                // The picture is the page's own: b is over a, and the bar is under the rest.
                AssertNear(Pixel(frame, 5, 5), Red);
                AssertNear(Pixel(frame, 25, 25), Green);
                AssertNear(Pixel(frame, 55, 5), White);
                AssertNear(Pixel(frame, 5, 44), Blue);
            }
        });
    }

    [Test]
    public void A_provider_that_draws_one_clip_at_a_time_is_asked_for_each_clip_as_before()
    {
        FakeHtmlPageProvider provider = CreateProvider();
        provider.SupportsClipSets = false;

        WithScene(provider, (scene, renderer) =>
        {
            AddClips(scene, ("", 0), ("a", 1), ("b", 2), ("c", 3));
            using Bitmap frame = RenderFrame(renderer, 1);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(
                    provider.RenderedParts.Select(r => r.Parts?.ToString()),
                    Is.EquivalentTo(new[] { "page", "a", "b", "c" }),
                    "the page and each clip, on their own");
                AssertNear(Pixel(frame, 5, 5), Red);
                AssertNear(Pixel(frame, 25, 25), Green);
                AssertNear(Pixel(frame, 55, 5), White);
            }
        });
    }

    [Test]
    public void A_beutl_element_between_two_clips_splits_them_into_two_groups_and_shows_between_them()
    {
        FakeHtmlPageProvider provider = CreateProvider();

        WithScene(provider, (scene, renderer) =>
        {
            AddClips(scene, ("", 0), ("a", 1));
            AddElement(scene, new RectShape
            {
                Width = { Value = 30 },
                Height = { Value = 30 },
                AlignmentX = { Value = AlignmentX.Left },
                AlignmentY = { Value = AlignmentY.Top },
                Fill = { Value = new SolidColorBrush(Color.FromRgb(128, 128, 128)) },
            }, 2);
            AddClips(scene, ("b", 3), ("c", 4));
            using Bitmap frame = RenderFrame(renderer, 1);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(
                    provider.RenderedParts.Select(r => r.Parts?.ToString()),
                    Is.EquivalentTo(new[] { "page+a", "b+c" }),
                    "the clips below the element are one render and the clips above it another");
                // The element is over a and under b.
                AssertNear(Pixel(frame, 10, 10), Color.FromRgb(128, 128, 128));
                AssertNear(Pixel(frame, 25, 25), Green);
                AssertNear(Pixel(frame, 55, 5), White);
                AssertNear(Pixel(frame, 5, 44), Blue);
            }
        });
    }

    [Test]
    public void A_beutl_element_that_is_not_there_at_the_time_does_not_cut_in()
    {
        FakeHtmlPageProvider provider = CreateProvider();

        WithScene(provider, (scene, renderer) =>
        {
            AddClips(scene, ("", 0), ("a", 1));
            AddElement(scene, new RectShape { Width = { Value = 8 }, Height = { Value = 8 } }, 2, start: 2, length: 1);
            AddClips(scene, ("b", 3));

            RenderFrame(renderer, 1).Dispose();
            int whileAbsent = provider.RenderedParts.Count;
            RenderFrame(renderer, 2.5).Dispose();
            int whilePresent = provider.RenderedParts.Count - whileAbsent;
            RenderFrame(renderer, 3.5).Dispose();
            int afterwards = provider.RenderedParts.Count - whileAbsent - whilePresent;

            using (Assert.EnterMultipleScope())
            {
                Assert.That(whileAbsent, Is.EqualTo(1), "the clips are next to each other while the element is not there");
                Assert.That(whilePresent, Is.EqualTo(2), "the element splits them while it is there");
                Assert.That(afterwards, Is.EqualTo(1), "and they join again after it");
            }
        });
    }

    [Test]
    public void An_element_that_is_hidden_from_the_output_or_has_nothing_to_draw_does_not_cut_in()
    {
        FakeHtmlPageProvider provider = CreateProvider();

        WithScene(provider, (scene, renderer) =>
        {
            AddClips(scene, ("", 0), ("a", 1));
            Element hidden = AddElement(scene, new RectShape(), 2);
            hidden.IsVisibleInOutput.Value = false;
            Element audio = AddElement(scene, new Beutl.Audio.SourceSound(), 3);
            audio.ZIndex.Value = 3;
            AddClips(scene, ("b", 4));

            using Bitmap frame = RenderFrame(renderer, 1);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(provider.RenderedParts, Has.Count.EqualTo(1));
                Assert.That(provider.RenderedParts[0].Parts, Is.EqualTo(HtmlClipSet.Create(true, ["a", "b"])));
            }
        });
    }

    [Test]
    public void An_effect_on_one_clip_makes_it_a_group_of_its_own_and_applies_to_it_alone()
    {
        FakeHtmlPageProvider provider = CreateProvider();

        WithScene(provider, (scene, renderer) =>
        {
            AddClips(scene, ("", 0), ("a", 1));
            HtmlClip b = AddClips(scene, ("b", 2))[0];
            ((FilterEffectGroup)b.FilterEffect.Value!).Children.Add(new Brightness { Amount = { Value = 50 } });
            AddClips(scene, ("c", 3));

            using Bitmap frame = RenderFrame(renderer, 1);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(
                    provider.RenderedParts.Select(r => r.Parts?.ToString()),
                    Is.EquivalentTo(new[] { "page+a", "b", "c" }),
                    "b is drawn alone, and so is c, which has no neighbour that can share a render with it");
                // The effect is on b, and on nothing else.
                Color onB = Pixel(frame, 30, 30);
                Assert.That(onB.G, Is.InRange(60, 235), $"b is dimmed: {onB}");
                AssertNear(Pixel(frame, 5, 5), Red);
                AssertNear(Pixel(frame, 55, 5), White);
            }
        });
    }

    [TestCase("opacity")]
    [TestCase("blend")]
    [TestCase("transform")]
    public void A_change_beutl_makes_to_a_clip_makes_it_a_group_of_its_own(string change)
    {
        FakeHtmlPageProvider provider = CreateProvider();

        WithScene(provider, (scene, renderer) =>
        {
            HtmlClip[] clips = AddClips(scene, ("", 0), ("a", 1), ("b", 2), ("c", 3));
            HtmlClip b = clips[2];
            switch (change)
            {
                case "opacity":
                    b.Opacity.Value = 50;
                    break;
                case "blend":
                    b.BlendMode.Value = BlendMode.Multiply;
                    break;
                case "transform":
                    ((TransformGroup)b.Transform.Value!).Children.Add(new TranslateTransform { X = { Value = 4 } });
                    break;
            }

            RenderFrame(renderer, 1).Dispose();

            Assert.That(
                provider.RenderedParts.Select(r => r.Parts?.ToString()),
                Is.EquivalentTo(new[] { "page+a", "b", "c" }));
        });
    }

    [Test]
    public void A_change_that_is_the_default_again_joins_the_clip_to_its_neighbours_again()
    {
        FakeHtmlPageProvider provider = CreateProvider();

        WithScene(provider, (scene, renderer) =>
        {
            HtmlClip[] clips = AddClips(scene, ("", 0), ("a", 1), ("b", 2));
            clips[2].Opacity.Value = 50;
            RenderFrame(renderer, 1).Dispose();
            int alone = provider.RenderedParts.Count;
            clips[2].Opacity.Value = 100;
            RenderFrame(renderer, 1).Dispose();

            using (Assert.EnterMultipleScope())
            {
                Assert.That(alone, Is.EqualTo(2), "page+a, and b alone");
                Assert.That(provider.RenderedParts.Skip(alone).Select(r => r.Parts?.ToString()), Is.EqualTo(new[] { "page+a+b" }));
            }
        });
    }

    [Test]
    public void A_clip_that_the_timeline_puts_above_a_clip_that_the_page_paints_above_it_does_not_join_it()
    {
        FakeHtmlPageProvider provider = CreateProvider();

        WithScene(provider, (scene, renderer) =>
        {
            // The page paints a under b under c; the timeline has been changed so that a is over b.
            AddClips(scene, ("", 0), ("b", 1), ("a", 2), ("c", 3));
            using Bitmap frame = RenderFrame(renderer, 1);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(
                    provider.RenderedParts.Select(r => r.Parts?.ToString()),
                    Is.EquivalentTo(new[] { "page+b", "a+c" }));
                // What is in front is what the timeline says.
                AssertNear(Pixel(frame, 25, 25), Red, "a is over b where they meet");
            }
        });
    }

    [Test]
    public void A_layer_that_the_timeline_swaps_after_a_frame_was_drawn_is_in_front_in_the_next_frame()
    {
        FakeHtmlPageProvider provider = CreateProvider();

        WithScene(provider, (scene, renderer) =>
        {
            HtmlClip[] clips = AddClips(scene, ("", 0), ("a", 1), ("b", 2), ("c", 3));
            using Bitmap together = RenderFrame(renderer, 1);
            Element a = scene.Children.Single(e => e.Objects.Contains(clips[1]));
            Element b = scene.Children.Single(e => e.Objects.Contains(clips[2]));
            (a.ZIndex.Value, b.ZIndex.Value) = (b.ZIndex.Value, a.ZIndex.Value);
            using Bitmap swapped = RenderFrame(renderer, 1);

            using (Assert.EnterMultipleScope())
            {
                AssertNear(Pixel(together, 25, 25), Green, "b is over a, as the page paints them");
                Assert.That(
                    provider.RenderedParts.Select(r => r.Parts?.ToString()),
                    Is.EqualTo(new[] { "page+a+b+c", "page+b", "a+c" }));
                AssertNear(Pixel(swapped, 25, 25), Red, "a is over b, as the timeline says");
            }
        });
    }

    [Test]
    public void Only_the_lowest_clip_of_a_group_draws_its_picture()
    {
        FakeHtmlPageProvider provider = CreateProvider();
        // Half of the box is there, so a picture that is drawn twice shows.
        provider.DrawParts = (request, seconds, parts) =>
        {
            var bitmap = new Bitmap(request.Width, request.Height, BitmapColorType.Bgra8888, BitmapAlphaType.Premul, BitmapColorSpace.Srgb);
            bitmap.GetPixelSpan<uint>().Fill(0x80808080);
            return bitmap;
        };

        WithScene(provider, (scene, renderer) =>
        {
            AddClips(scene, ("", 0), ("a", 1), ("b", 2), ("c", 3));
            using Bitmap frame = RenderFrame(renderer, 1);

            Assert.That(Pixel(frame, 20, 20).A, Is.InRange(124, 132), "four elements, and the picture is drawn once");
        });
    }

    [Test]
    public void A_page_that_cannot_say_how_it_paints_keeps_its_clips_apart()
    {
        FakeHtmlPageProvider provider = CreateProvider();
        provider.PaintOrder = null;

        WithScene(provider, (scene, renderer) =>
        {
            AddClips(scene, ("", 0), ("a", 1), ("b", 2));
            RenderFrame(renderer, 1).Dispose();

            Assert.That(
                provider.RenderedParts.Select(r => r.Parts?.ToString()),
                Is.EquivalentTo(new[] { "page+a", "b" }),
                "the page goes with the clip above it, and the two clips cannot be ordered");
        });
    }

    [Test]
    public void A_clip_that_the_page_has_and_does_not_paint_is_where_the_order_does_not_matter()
    {
        FakeHtmlPageProvider provider = CreateProvider();
        // The page paints a under c, and has b, which it does not paint: 0.
        provider.PaintOrder = new Dictionary<string, int> { ["a"] = 1, ["b"] = 0, ["c"] = 2 };

        WithScene(provider, (scene, renderer) =>
        {
            AddClips(scene, ("", 0), ("a", 1), ("b", 2), ("c", 3));
            RenderFrame(renderer, 1).Dispose();

            Assert.That(
                provider.RenderedParts.Select(r => r.Parts?.ToString()),
                Is.EquivalentTo(new[] { "page+a+b+c" }));
        });
    }

    [Test]
    public void A_clip_that_the_page_says_nothing_of_is_drawn_apart_from_the_clips_around_it()
    {
        FakeHtmlPageProvider provider = CreateProvider();
        // The page says where it paints a and c, and does not have b in its answer: it may paint it where the timeline does not expect it.
        provider.PaintOrder = new Dictionary<string, int> { ["a"] = 1, ["c"] = 2 };

        WithScene(provider, (scene, renderer) =>
        {
            AddClips(scene, ("", 0), ("a", 1), ("b", 2), ("c", 3));
            RenderFrame(renderer, 1).Dispose();

            Assert.That(
                provider.RenderedParts.Select(r => r.Parts?.ToString()),
                Is.EquivalentTo(new[] { "page+a", "b", "c" }),
                "b is neither with a nor with c, whichever side of it they are");
