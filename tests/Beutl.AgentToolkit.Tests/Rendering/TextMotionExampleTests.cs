using System.Numerics;
using System.Text.Json.Nodes;
using Beutl.AgentToolkit.Common;
using Beutl.AgentToolkit.Reconciliation;
using Beutl.AgentToolkit.Rendering;
using Beutl.AgentToolkit.Schema;
using Beutl.AgentToolkit.Sessions;
using Beutl.AgentToolkit.Tests.Helpers;
using Beutl.AgentToolkit.Tools;
using Beutl.Animation;
using Beutl.Animation.Easings;
using Beutl.Graphics;
using Beutl.Graphics.Effects;
using Beutl.Graphics.Shapes;
using Beutl.Graphics.Transformation;
using Beutl.Graphics3D;
using Beutl.Graphics3D.Camera;
using Beutl.Media;
using Beutl.Media.Decoding;
using Beutl.ProjectSystem;
using Beutl.Services;
using Microsoft.Extensions.DependencyInjection;
using MergePatchApplier = Beutl.AgentToolkit.MergePatch.MergePatch;

namespace Beutl.AgentToolkit.Tests.Rendering;

[NonParallelizable]
public sealed class TextMotionExampleTests
{
    private LibraryService _library = null!;
    private readonly List<TestHierarchyRoot> _roots = [];

    [SetUp]
    public void SetUp() => _library = TypeRegistration.CreateLibraryService();

    [TearDown]
    public void TearDown() => _library.Dispose();

    [Test]
    public async Task Word_stagger_shows_first_word_before_last_and_settles_to_plain_text()
    {
        DeclarativeExample example = GetExample("insert-text-word-stagger");
        Scene scene = ApplyExample(example, "word-stagger");
        TextBlock text = scene.Children.Single().Objects.OfType<TextBlock>().Single();

        Frame settled = await RenderAsync(scene, 2.0);
        List<WordBox> words = FindWordBoxes(settled, expectedWords: 4);
        foreach (WordBox word in words)
        {
            Assert.That(CountVisible(settled, word), Is.GreaterThan(20), "all words settled");
        }

        Frame early = await RenderAsync(scene, 0.10);
        Assert.Multiple(() =>
        {
            Assert.That(CountVisible(early, words[0]), Is.GreaterThan(20), "first word visible");
            Assert.That(CountVisible(early, words[3]), Is.Zero, "last word not visible");
        });

        text.FilterEffect.Value = null;
        Frame plain = await RenderAsync(scene, 2.0);
        // Split text draws each part from a whole pixel, with or without an effect. That moves a part by up to half a
        // pixel (a little more after anti-aliasing on some platforms) and changes its edges, so compare the place and the ink.
        Assert.Multiple(() =>
        {
            foreach (WordBox word in words)
            {
                (double X, double Y, double Ink) actual = Measure(settled, word);
                (double X, double Y, double Ink) expected = Measure(plain, word);
                Assert.That(actual.X, Is.EqualTo(expected.X).Within(1.0));
                Assert.That(actual.Y, Is.EqualTo(expected.Y).Within(1.0));
                Assert.That(actual.Ink, Is.EqualTo(expected.Ink).Within(4).Percent);
            }
        });
    }

    [Test]
    public async Task Word_stagger_starts_lower_and_spring_overshoots_the_resting_position()
    {
        DeclarativeExample example = GetExample("insert-text-word-stagger");
        Scene scene = ApplyExample(example, "word-stagger-spring");

        Frame rest = await RenderAsync(scene, 2.0, renderScale: 1f);
        List<WordBox> words = FindWordBoxes(rest, expectedWords: 4, minimumGap: 20);
        WordBox first = words[0];
        float restCentroid = VerticalCentroid(rest, first.Left, first.Right);

        Frame early = await RenderAsync(scene, 0.05, renderScale: 1f);
        Frame peak = await RenderAsync(scene, 0.18, renderScale: 1f);
        float earlyCentroid = VerticalCentroid(early, first.Left, first.Right);
        float peakCentroid = VerticalCentroid(peak, first.Left, first.Right);

        Assert.Multiple(() =>
        {
            Assert.That(earlyCentroid, Is.GreaterThan(restCentroid + 15f), "lower shortly after its start");
            Assert.That(peakCentroid, Is.LessThan(restCentroid - 1f), "spring overshoots above the resting position");
        });
    }

    [Test]
    public async Task Word_stagger_with_element_at_three_seconds_matches_three_seconds_later()
    {
        DeclarativeExample example = GetExample("insert-text-word-stagger");
        Scene atZero = ApplyExample(example, "word-stagger-zero");
        Scene atThree = ApplyExample(example, "word-stagger-three");
        Element threeElement = atThree.Children.Single();
        var retimePatch = new JsonObject
        {
            ["Elements"] = new JsonArray(new JsonObject
            {
                [nameof(CoreObject.Id)] = threeElement.Id.Value.ToString(),
                [nameof(Element.Start)] = TimeSpan.FromSeconds(3).ToString("c")
            })
        };
        ApplyPatch(atThree, retimePatch);
        Assert.That(threeElement.Start.Value.ToSeconds(), Is.EqualTo(3));

        foreach (double seconds in new[] { 0.05, 0.18, 2.0 })
        {
            Frame zero = await RenderAsync(atZero, seconds);
            Frame three = await RenderAsync(atThree, seconds + 3);
            Assert.That(MaxDifference(zero, three), Is.LessThanOrEqualTo(2f / 255f),
                $"{seconds} s");
        }
    }

    [Test]
    public async Task Word_stagger_unit_characters_and_lines_cascade_in_each_unit()
    {
        DeclarativeExample example = GetExample("insert-text-word-stagger");
        JsonObject charactersPatch = BuildStaggerVariant(example, "A B\n        C D", TextAnimationUnit.Characters);
        JsonObject linesPatch = BuildStaggerVariant(example, "A B\n        C D", TextAnimationUnit.Lines);
        Scene charactersScene = CreateScene("word-stagger-characters");
        ApplyPatch(charactersScene, charactersPatch);
        Scene linesScene = CreateScene("word-stagger-lines");
        ApplyPatch(linesScene, linesPatch);

        Frame charactersRest = await RenderAsync(charactersScene, 2.0);
        List<WordBox> boxes = FindWordBoxes(charactersRest, expectedWords: 4);
        Frame charactersEarly = await RenderAsync(charactersScene, 0.05);
        Frame charactersMid = await RenderAsync(charactersScene, 0.13);
        Assert.Multiple(() =>
        {
            Assert.That(CountVisible(charactersEarly, boxes[0]), Is.GreaterThan(5), "character A visible");
            Assert.That(CountVisible(charactersEarly, boxes[1]), Is.Zero, "character b waits");
            Assert.That(CountVisible(charactersEarly, boxes[2]), Is.Zero, "character C waits");
            Assert.That(CountVisible(charactersEarly, boxes[3]), Is.Zero, "character D waits");
            Assert.That(CountVisible(charactersMid, boxes[0]), Is.GreaterThan(5), "A visible at 0.13 s");
            Assert.That(CountVisible(charactersMid, boxes[1]), Is.GreaterThan(5), "b visible at 0.13 s");
            Assert.That(CountVisible(charactersMid, boxes[2]), Is.Zero, "C waits at 0.13 s");
            Assert.That(CountVisible(charactersMid, boxes[3]), Is.Zero, "D waits at 0.13 s");
        });

        Frame linesEarly = await RenderAsync(linesScene, 0.05);
        Frame linesMid = await RenderAsync(linesScene, 0.13);
        Assert.Multiple(() =>
        {
            Assert.That(CountVisible(linesEarly, boxes[0]), Is.GreaterThan(5), "line 0 A visible");
            Assert.That(CountVisible(linesEarly, boxes[1]), Is.GreaterThan(5), "line 0 B visible");
            Assert.That(CountVisible(linesEarly, boxes[2]), Is.Zero, "line 1 C waits");
            Assert.That(CountVisible(linesEarly, boxes[3]), Is.Zero, "line 1 D waits");
            Assert.That(CountVisible(linesMid, boxes[2]), Is.GreaterThan(5), "line 1 C visible at 0.13 s");
            Assert.That(CountVisible(linesMid, boxes[3]), Is.GreaterThan(5), "line 1 D visible at 0.13 s");
        });
    }

    [Test]
    public async Task Caption_highlights_exactly_the_spoken_word_at_mid_time_and_at_word_start()
    {
        double[] starts = [0.20, 0.55, 0.80, 1.45];
        DeclarativeExample example = GetExample("insert-word-synced-caption");
        Scene scene = ApplyExample(example, "word-synced-caption");
        Frame plain = await RenderAsync(scene, 0.10);
        List<WordBox> boxes = FindWordBoxes(plain, expectedWords: 4);

        Assert.That(HighlightedWords(plain, boxes), Is.EqualTo(new[] { false, false, false, false }),
            "before the first word");

        for (int word = 0; word < starts.Length; word++)
        {
            bool[] expected = new bool[starts.Length];
            expected[word] = true;
            Frame atStart = await RenderAsync(scene, starts[word]);
            Assert.That(HighlightedWords(atStart, boxes), Is.EqualTo(expected), $"exactly at word {word} start");

            double end = word + 1 < starts.Length ? starts[word + 1] : 2.0;
            double mid = (starts[word] + end) / 2;
            Frame atMid = await RenderAsync(scene, mid);
            Assert.That(HighlightedWords(atMid, boxes), Is.EqualTo(expected), $"in the middle at {mid} s");
        }
    }

    [Test]
    public async Task Caption_highlights_exactly_one_word_across_two_lines()
    {
        double[] starts = [0.20, 0.55, 0.80, 1.45];
        DeclarativeExample example = GetExample("insert-word-synced-caption");
        Scene scene = ApplyCaptionVariant(example, "Highlight spoken\nwords now", starts, spokenSoFar: false);
        Frame plain = await RenderAsync(scene, 0.10);
        List<WordBox> boxes = FindWordBoxes(plain, expectedWords: 4);
        Assert.That(boxes.Select(box => box.Top).Distinct().Count(), Is.EqualTo(2), "two lines");

        Assert.That(HighlightedWords(plain, boxes), Is.EqualTo(new[] { false, false, false, false }),
            "before the first word");

        for (int word = 0; word < starts.Length; word++)
        {
            bool[] expected = new bool[starts.Length];
            expected[word] = true;
            Frame atStart = await RenderAsync(scene, starts[word]);
            Assert.That(HighlightedWords(atStart, boxes), Is.EqualTo(expected), $"at word {word} start");

            double end = word + 1 < starts.Length ? starts[word + 1] : 2.0;
            Frame atMid = await RenderAsync(scene, (starts[word] + end) / 2);
            Assert.That(HighlightedWords(atMid, boxes), Is.EqualTo(expected), $"in the middle of word {word}");
        }
    }

    [TestCase(3)]
    [TestCase(7)]
    public async Task Caption_selects_each_word_when_hundred_divided_by_n_is_not_exact(int wordCount)
    {
        string[] words = ["One", "two", "three", "four", "five", "six", "seven"];
        double[] starts = wordCount == 3
            ? [0.20, 0.65, 1.10]
            : [0.20, 0.45, 0.75, 1.05, 1.35, 1.70, 2.10];
        DeclarativeExample example = GetExample("insert-word-synced-caption");
        Scene scene = ApplyCaptionVariant(
            example, string.Join(' ', words.Take(wordCount)), starts, spokenSoFar: false);
        Frame plain = await RenderAsync(scene, 0.10);
        List<WordBox> boxes = FindWordBoxes(plain, expectedWords: wordCount);

        Assert.That(HighlightedWords(plain, boxes), Is.EqualTo(new bool[wordCount]), "before the first word");

        for (int word = 0; word < wordCount; word++)
        {
            bool[] expected = new bool[wordCount];
            expected[word] = true;
            Frame atStart = await RenderAsync(scene, starts[word]);
            Assert.That(HighlightedWords(atStart, boxes), Is.EqualTo(expected), $"word {word} start");

            double end = word + 1 < wordCount ? starts[word + 1] : starts[word] + 0.5;
            Frame atMid = await RenderAsync(scene, (starts[word] + end) / 2);
            Assert.That(HighlightedWords(atMid, boxes), Is.EqualTo(expected), $"word {word} middle");
        }
    }

    [Test]
    public async Task Caption_variant_highlights_all_spoken_words_so_far()
    {
        double[] starts = [0.20, 0.55, 0.80, 1.45];
        DeclarativeExample example = GetExample("insert-word-synced-caption");
        Scene scene = ApplyCaptionVariant(example, "Highlight spoken words now", starts, spokenSoFar: true);
        Frame plain = await RenderAsync(scene, 0.10);
        List<WordBox> boxes = FindWordBoxes(plain, expectedWords: 4);

        Assert.That(HighlightedWords(plain, boxes), Is.EqualTo(new[] { false, false, false, false }),
            "before the first word");

        for (int word = 0; word < starts.Length; word++)
        {
            bool[] expected = Enumerable.Range(0, 4).Select(index => index <= word).ToArray();
            Frame atStart = await RenderAsync(scene, starts[word]);
            Assert.That(HighlightedWords(atStart, boxes), Is.EqualTo(expected), $"at word {word} start");

            double end = word + 1 < starts.Length ? starts[word + 1] : 2.0;
            Frame atMid = await RenderAsync(scene, (starts[word] + end) / 2);
            Assert.That(HighlightedWords(atMid, boxes), Is.EqualTo(expected), $"after word {word}");
        }
    }

    [Test]
    public async Task Word_rule_counts_whitespace_separated_words_not_spaces_or_line_breaks()
    {
        const string Text = "  one  two\nthree   four  ";
        double[] starts = [0.20, 0.55, 0.80, 1.45];

        DeclarativeExample caption = GetExample("insert-word-synced-caption");
        Scene captionScene = ApplyCaptionVariant(caption, Text, starts, spokenSoFar: false);
        Frame plain = await RenderAsync(captionScene, 0.10);
        List<WordBox> boxes = FindWordBoxes(plain, expectedWords: 4);
        for (int word = 0; word < 4; word++)
        {
            bool[] expected = new bool[4];
            expected[word] = true;
            double end = word + 1 < 4 ? starts[word + 1] : 2.0;
            Frame atMid = await RenderAsync(captionScene, (starts[word] + end) / 2);
            Assert.That(HighlightedWords(atMid, boxes), Is.EqualTo(expected), $"caption word {word}");
        }

        DeclarativeExample stagger = GetExample("insert-text-word-stagger");
        JsonObject staggerPatch = BuildStaggerVariant(stagger, Text, TextAnimationUnit.Words);
        Scene staggerScene = CreateScene("word-rule-stagger");
        ApplyPatch(staggerScene, staggerPatch);
        Frame settled = await RenderAsync(staggerScene, 2.0);
        List<WordBox> staggerBoxes = FindWordBoxes(settled, expectedWords: 4);
        Frame cascade = await RenderAsync(staggerScene, 0.22);
        Assert.Multiple(() =>
        {
            Assert.That(CountVisible(cascade, staggerBoxes[0]), Is.GreaterThan(5), "word 0 started");
            Assert.That(CountVisible(cascade, staggerBoxes[1]), Is.GreaterThan(5), "word 1 started");
            Assert.That(CountVisible(cascade, staggerBoxes[2]), Is.GreaterThan(5), "word 2 started");
            Assert.That(CountVisible(cascade, staggerBoxes[3]), Is.Zero, "word 3 waits");
        });
    }

    [Test]
    public async Task Subtitle_cues_take_the_word_stagger_of_a_saved_template()
    {
        await using InProcessAgentToolkitServer server = await InProcessAgentToolkitServer.StartAsync(TestWorkspace.CreateDirectory());
        FileEditingSession session = await CreateProjectAsync(server);
        Scene scene = session.Scene;
        await CallAsync<ApplyEditResponse>(server, "apply_edit",
            ("patch", GetExample("insert-text-word-stagger").Patch), ("schemaVersion", SchemaVersion.Current));
        Element source = scene.Children.Single();
        ObjectTemplateSummary template = await CallAsync<ObjectTemplateSummary>(server, "save_object_template",
            ("objectId", source.Objects.OfType<TextBlock>().Single().Id.Value.ToString()), ("name", "Word stagger caption"));
        source.IsEnabled.Value = false;
        ImportSubtitlesResponse imported = await CallAsync<ImportSubtitlesResponse>(server, "import_subtitles",
            ("path", await WriteTwoCuesAsync()), ("templateId", template.TemplateId));
        Element[] cues = FindElements(scene, imported.CreatedElementIds);

        Assert.That(cues.Select(cue => cue.Objects.OfType<TextBlock>().Single().Text.Value),
            Is.EqualTo(new[] { "First caption here", "Another line lands after it" }));
        foreach ((Element cue, int count) in cues.Zip([3, 5]))
        {
            double start = cue.Start.Value.ToSeconds();
            Frame settled = await RenderAsync(scene, start + 1.5);
            List<WordBox> words = FindWordBoxes(settled, count);
            Frame early = await RenderAsync(scene, start + 0.1);
            Assert.Multiple(() =>
            {
                Assert.That(CountVisible(early, words[0]), Is.GreaterThan(5), $"first word of the cue at {start} s");
                Assert.That(CountVisible(early, words[^1]), Is.Zero, $"last word of the cue at {start} s");
            });
        }
    }

    [Test]
    public async Task An_imported_cue_takes_the_word_highlight_through_apply_edit()
    {
        await using InProcessAgentToolkitServer server = await InProcessAgentToolkitServer.StartAsync(TestWorkspace.CreateDirectory());
        FileEditingSession session = await CreateProjectAsync(server);
        Scene scene = session.Scene;
        ImportSubtitlesResponse imported = await CallAsync<ImportSubtitlesResponse>(server, "import_subtitles",
            ("path", await WriteTwoCuesAsync()));
        Element cue = FindElements(scene, imported.CreatedElementIds)[0];
        TextBlock text = cue.Objects.OfType<TextBlock>().Single();
        double[] starts = [0.1, 0.6, 1.2];
        JsonObject variant = BuildCaptionVariant(GetExample("insert-word-synced-caption"), text.Text.Value!, starts, spokenSoFar: false);
        JsonNode effect = variant["Elements"]![0]!["Objects"]![0]![nameof(Drawable.FilterEffect)]!;

        await CallAsync<ApplyEditResponse>(server, "apply_edit",
            ("patch", new JsonObject
            {
                ["Elements"] = new JsonArray(new JsonObject
                {
                    [nameof(CoreObject.Id)] = cue.Id.Value.ToString(),
                    [nameof(Element.Objects)] = new JsonArray(new JsonObject
                    {
                        [nameof(CoreObject.Id)] = text.Id.Value.ToString(),
                        [nameof(TextBlock.SplitByCharacters)] = true,
                        [nameof(Drawable.FilterEffect)] = effect.DeepClone()
                    })
                })
            }),
            ("schemaVersion", SchemaVersion.Current));

        double start = cue.Start.Value.ToSeconds();
        List<WordBox> boxes = FindWordBoxes(await RenderAsync(scene, start + 0.05, renderScale: 2), expectedWords: 3, minimumGap: 18);
        Assert.That(HighlightedWords(await RenderAsync(scene, start + 0.8, renderScale: 2), boxes), Is.EqualTo(new[] { false, true, false }));
    }

    [Test]
    public async Task Scene3D_text_cards_stay_visible_and_their_depth_changes_how_far_they_move()
    {
        TestGpu.RequireAnyDevice();
        DeclarativeExample example = GetExample("insert-scene3d-text-cards");
        Scene scene = ApplyExample(example, "scene3d-text-cards");

        Frame first = await RenderAsync(scene, 0.0);
        Frame last = await RenderAsync(scene, 6.0);
        PixelBounds backFirst = RequireBounds(first, "blue back card", ColorBounds(first, IsBlue));
        PixelBounds backLast = RequireBounds(last, "blue back card", ColorBounds(last, IsBlue));
        RequireBounds(first, "orange middle card", ColorBounds(first, IsOrange));
        RequireBounds(last, "orange middle card", ColorBounds(last, IsOrange));
        PixelBounds frontFirst = RequireBounds(first, "green front card", ColorBounds(first, IsGreen));
        PixelBounds frontLast = RequireBounds(last, "green front card", ColorBounds(last, IsGreen));

        // Cards off center move even without depth, so compare with the same cards on one plane.
        Scene flat = CreateScene("scene3d-text-cards-flat");
        ApplyPatch(flat, BuildFlatCardsVariant(example));
        Frame flatFirst = await RenderAsync(flat, 0.0);
        Frame flatLast = await RenderAsync(flat, 6.0);
        Vector2 flatBack = Movement(
            RequireBounds(flatFirst, "flat back card", ColorBounds(flatFirst, IsBlue)),
            RequireBounds(flatLast, "flat back card", ColorBounds(flatLast, IsBlue)));
        Vector2 flatFront = Movement(
            RequireBounds(flatFirst, "flat front card", ColorBounds(flatFirst, IsGreen)),
            RequireBounds(flatLast, "flat front card", ColorBounds(flatLast, IsGreen)));

        Assert.Multiple(() =>
        {
            Assert.That(Vector2.Distance(Movement(frontFirst, frontLast), flatFront), Is.GreaterThan(20), "front card");
            Assert.That(Vector2.Distance(Movement(backFirst, backLast), flatBack), Is.GreaterThan(20), "back card");
        });
    }

    [Test]
    public async Task Scene3D_text_cards_with_compensated_scale_match_two_dimensional_card_sizes()
    {
        TestGpu.RequireAnyDevice();
        DeclarativeExample example = GetExample("insert-scene3d-text-cards");
        JsonObject defaultCameraPatch = BuildDefaultCameraVariant(example);
        Scene scene = CreateScene("scene3d-text-cards-default-camera");
        ApplyPatch(scene, defaultCameraPatch);
        Scene twoDimensionalScene = CreateTwoDimensionalCardsScene();

        Frame scene3D = await RenderAsync(scene, 0.0);
        Frame twoDimensional = await RenderAsync(twoDimensionalScene, 0.0);

        PixelBounds back3D = RequireBounds(scene3D, "blue back card", ColorBounds(scene3D, IsBlue));
        PixelBounds back2D = RequireBounds(twoDimensional, "blue back card", ColorBounds(twoDimensional, IsBlue));
        PixelBounds middle3D = RequireBounds(scene3D, "orange middle card", ColorBounds(scene3D, IsOrange));
        PixelBounds middle2D = RequireBounds(twoDimensional, "orange middle card", ColorBounds(twoDimensional, IsOrange));
        PixelBounds front3D = RequireBounds(scene3D, "green front card", ColorBounds(scene3D, IsGreen));
        PixelBounds front2D = RequireBounds(twoDimensional, "green front card", ColorBounds(twoDimensional, IsGreen));

        using (Assert.EnterMultipleScope())
        {
            AssertSizeMatches("back card", back3D, back2D);
            AssertSizeMatches("middle card", middle3D, middle2D);
            AssertSizeMatches("front card", front3D, front2D);
        }
    }

    [Test]
    public void New_text_examples_are_discoverable_by_name_tag_and_type()
    {
        var generator = new SchemaGenerator(_library);

        Assert.Multiple(() =>
        {
            Assert.That(generator.GenerateExamples(nameFilter: "insert-text-word-stagger").Single().Name,
                Is.EqualTo("insert-text-word-stagger"));
            Assert.That(generator.GenerateExamples(nameFilter: "insert-word-synced-caption").Single().Name,
                Is.EqualTo("insert-word-synced-caption"));
            Assert.That(generator.GenerateExamples(nameFilter: "insert-scene3d-text-cards").Single().Name,
                Is.EqualTo("insert-scene3d-text-cards"));

            Assert.That(generator.ListExamples(categoryFilter: "stagger").Select(example => example.Name),
                Does.Contain("insert-text-word-stagger"));
            Assert.That(generator.ListExamples(categoryFilter: "karaoke").Select(example => example.Name),
                Does.Contain("insert-word-synced-caption"));
            Assert.That(generator.ListExamples(categoryFilter: "parallax").Select(example => example.Name),
                Does.Contain("insert-scene3d-text-cards"));
            Assert.That(generator.ListExamples(categoryFilter: "typography").Select(example => example.Name),
                Is.SupersetOf(new[] { "insert-text-word-stagger", "insert-word-synced-caption", "insert-scene3d-text-cards" }));

            Assert.That(generator.ListExamples(typeFilter: nameof(DelayAnimationEffect)).Select(example => example.Name),
                Does.Contain("insert-text-word-stagger"));
            Assert.That(generator.ListExamples(typeFilter: nameof(RangeAnimatorEffect)).Select(example => example.Name),
                Does.Contain("insert-word-synced-caption"));
            Assert.That(generator.ListExamples(typeFilter: nameof(DrawableObject3D)).Select(example => example.Name),
                Does.Contain("insert-scene3d-text-cards"));
            Assert.That(generator.ListExamples(typeFilter: nameof(SpringEasing)).Select(example => example.Name),
                Does.Contain("insert-text-word-stagger"));
        });
    }

    private static async Task<string> WriteTwoCuesAsync()
    {
        string path = Path.Combine(TestWorkspace.CreateDirectory(), "captions.srt");
        await File.WriteAllTextAsync(path, """
            1
            00:00:02,000 --> 00:00:04,000
            First caption here

            2
            00:00:05,000 --> 00:00:07,500
            Another line lands after it
            """);
        return path;
    }

    private static Element[] FindElements(Scene scene, IReadOnlyList<string> ids)
        => scene.Children.Where(element => ids.Contains(element.Id.Value.ToString())).OrderBy(element => element.Start.Value).ToArray();

    private static async Task<FileEditingSession> CreateProjectAsync(InProcessAgentToolkitServer server)
