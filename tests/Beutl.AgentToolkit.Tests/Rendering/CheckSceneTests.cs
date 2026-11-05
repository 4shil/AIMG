using System.Text.Json;
using Beutl.AgentToolkit.Common;
using Beutl.AgentToolkit.Rendering;
using Beutl.AgentToolkit.Tests.Helpers;
using Beutl.AgentToolkit.Tools;
using Beutl.Audio;
using Beutl.Engine;
using Beutl.Graphics;
using Beutl.Graphics.Effects;
using Beutl.Graphics.Shapes;
using Beutl.Graphics.Transformation;
using Beutl.Graphics.Transitions;
using Beutl.Media;
using Beutl.Media.Decoding;
using Beutl.Media.Source;
using Beutl.Media.Wave;
using Beutl.ProjectSystem;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using NAudio.Wave;

namespace Beutl.AgentToolkit.Tests.Rendering;

[TestFixture]
public sealed class CheckSceneTests
{
    private const int SampleRate = 48000;

    private string _directory = null!;
    private DecoderRegistry _decoders = null!;

    [SetUp]
    public void SetUp()
    {
        _directory = TestWorkspace.CreateDirectory();
        _decoders = new DecoderRegistry(new());
        _decoders.Register(new WaveDecoderInfo());
    }

    [Test]
    public async Task Text_bounds_report_direct_and_nested_text_outside_frame_and_title_safe()
    {
        Scene scene = CreateScene(160, 90, 1);
        Element element = AddElement(scene, 0, 1);

        TextBlock outside = CreateText("MMMM", 32, AlignmentX.Left, AlignmentY.Top, 150, 0);
        TextBlock safe = CreateText("AB", 12, AlignmentX.Left, AlignmentY.Top, 2, 2);
        element.AddObject(outside);
        element.AddObject(safe);

        var nested = CreateText("MMMM", 32, AlignmentX.Left, AlignmentY.Top, 0, 0);
        var group = new DrawableGroup();
        group.Children.Add(nested);
        group.Transform.Value = new TranslateTransform(150, 0);
        Element groupElement = AddElement(scene, 0, 1);
        groupElement.AddObject(group);

        CheckSceneResponse response = await AnalyzeAsync(scene, new SceneCheckOptions
        {
            Checks = [SceneCheckCategories.TextBounds],
            SampleIntervalSeconds = 0.5
        });

        SceneCheckFinding[] outsideFrame = [.. response.Findings.Where(item => item.Code == SceneCheckCodes.TextOutsideFrame)];
        SceneCheckFinding[] outsideSafe = [.. response.Findings.Where(item => item.Code == SceneCheckCodes.TextOutsideTitleSafe)];
        Assert.Multiple(() =>
        {
            Assert.That(outsideFrame.Select(item => item.ObjectId), Does.Contain(outside.Id.Value.ToString()));
            Assert.That(outsideFrame.Select(item => item.ObjectId), Does.Contain(nested.Id.Value.ToString()));
            Assert.That(outsideSafe.Select(item => item.ObjectId), Does.Contain(safe.Id.Value.ToString()));
            Assert.That(outsideSafe.Select(item => item.ObjectId), Does.Not.Contain(outside.Id.Value.ToString()));
            Assert.That(outsideFrame.All(item => item.SampleCount is > 1 && !item.SingleSample), Is.True);
            Assert.That(response.UnmeasuredObjects, Is.Empty);
        });
    }

    [Test]
    public async Task Text_overlap_is_reported_only_while_both_text_bounds_intersect()
    {
        Scene scene = CreateScene(160, 90, 1);
        Element element = AddElement(scene, 0, 1);
        TextBlock first = CreateText("MMMM", 32);
        TextBlock second = CreateText("MMMM", 32, translateX: 4);
        element.AddObject(first);
        element.AddObject(second);

        CheckSceneResponse overlapping = await AnalyzeAsync(scene, new SceneCheckOptions
        {
            Checks = [SceneCheckCategories.TextOverlap],
            SampleIntervalSeconds = 0.5
        });

        SceneCheckFinding overlap = overlapping.Findings.Single(item => item.Code == SceneCheckCodes.TextOverlap);
        Assert.Multiple(() =>
        {
            Assert.That(
                new[] { overlap.ElementId, overlap.ObjectId, overlap.RelatedElementId, overlap.RelatedObjectId },
                Is.EquivalentTo(new[]
                {
                    element.Id.Value.ToString(),
                    element.Id.Value.ToString(),
                    first.Id.Value.ToString(),
                    second.Id.Value.ToString()
                }));
            Assert.That(overlap.SampleCount, Is.GreaterThan(1));
            Assert.That(overlap.SingleSample, Is.False);
            Assert.That(overlap.Bounds, Is.Not.Null);
        });

        TextBlock separated = CreateText("MMMM", 32, translateX: 200);
        element.AddObject(separated);

        CheckSceneResponse notOverlapping = await AnalyzeAsync(scene, new SceneCheckOptions
        {
            Checks = [SceneCheckCategories.TextOverlap],
            SampleIntervalSeconds = 0.5
        });

        Assert.That(
            notOverlapping.Findings.Any(item =>
                item.Code == SceneCheckCodes.TextOverlap
                && (item.ObjectId == separated.Id.Value.ToString()
                    || item.RelatedObjectId == separated.Id.Value.ToString())),
            Is.False);
    }

    [Test]
    public async Task Text_overlap_marks_a_single_sample_and_ignore_ids_remove_intended_overlaps()
    {
        Scene scene = CreateScene(160, 90, 1);
        Element element = AddElement(scene, 0, 1);
        TextBlock first = CreateText("MMMM", 32);
        TextBlock second = CreateText("MMMM", 32, translateX: 4);
        element.AddObject(first);
        element.AddObject(second);

        CheckSceneResponse single = await AnalyzeAsync(scene, new SceneCheckOptions
        {
            Checks = [SceneCheckCategories.TextOverlap],
            MaxSamples = 1
        });

        SceneCheckFinding finding = single.Findings.Single(item => item.Code == SceneCheckCodes.TextOverlap);
        Assert.Multiple(() =>
        {
            Assert.That(finding.SampleCount, Is.EqualTo(1));
            Assert.That(finding.SingleSample, Is.True);
        });

        CheckSceneResponse ignored = await AnalyzeAsync(scene, new SceneCheckOptions
        {
            Checks = [SceneCheckCategories.TextOverlap],
            IgnoreIds = new HashSet<Guid> { first.Id.Value }
        });

        Assert.That(ignored.Findings.Any(item => item.Code == SceneCheckCodes.TextOverlap), Is.False);
    }

    [Test]
    public async Task Text_an_effect_measures_as_the_whole_frame_is_left_unmeasured_instead_of_overlapping_everything()
    {
        Scene scene = CreateScene(160, 90, 1);
        Element element = AddElement(scene, 0, 1);
        TextBlock plain = CreateText("AB", 12, AlignmentX.Left, AlignmentY.Top, 20, 20);
        // A TransformEffect applied to its targets, the default, has no bounds before it draws, so the renderer
        // measures the text it moves as large as the whole frame.
        TextBlock targeted = CreateText("AB", 12, AlignmentX.Left, AlignmentY.Top, 100, 50);
        targeted.FilterEffect.Value = new TransformEffect { Transform = { Value = new TranslateTransform(4, 0) } };
        var grouped = CreateText("AB", 12, AlignmentX.Left, AlignmentY.Top, 60, 50);
        grouped.FilterEffect.Value = new TransformEffect { Transform = { Value = new TranslateTransform(0, 4) } };
        var group = new DrawableGroup();
        group.Children.Add(grouped);
        // The same effect applied to the content as a whole keeps the bounds, so moving that text past the frame
        // is still reported.
        TextBlock moved = CreateText("AB", 12, AlignmentX.Left, AlignmentY.Top, 20, 50);
        moved.FilterEffect.Value = new TransformEffect
        {
            Transform = { Value = new TranslateTransform(150, 0) },
            ApplyToTarget = { Value = false }
        };
        element.AddObject(plain);
        element.AddObject(targeted);
        element.AddObject(group);
        element.AddObject(moved);

        CheckSceneResponse response = await AnalyzeAsync(scene, new SceneCheckOptions
        {
            Checks = [SceneCheckCategories.TextBounds, SceneCheckCategories.TextOverlap],
            SampleIntervalSeconds = 0.5
        });

        string[] frameSized = [targeted.Id.Value.ToString(), grouped.Id.Value.ToString()];
        Assert.Multiple(() =>
        {
            Assert.That(
                response.Findings.Where(item =>
                    frameSized.Contains(item.ObjectId) || frameSized.Contains(item.RelatedObjectId)),
                Is.Empty);
            Assert.That(
                response.Findings.Select(item => (item.Code, item.ObjectId)),
                Does.Contain((SceneCheckCodes.TextOutsideFrame, moved.Id.Value.ToString())));
            Assert.That(response.UnmeasuredObjects.Select(item => item.ObjectId), Is.EquivalentTo(frameSized));
            Assert.That(
                response.UnmeasuredObjects.Select(item => item.Reason),
                Has.All.Contains("whole frame").And.All.Contains("TransformEffect"));
        });
    }

    [Test]
    public async Task Text_an_effect_measures_as_the_whole_frame_is_left_unmeasured_while_a_clip_transition_draws_it()
    {
        // The transition draws both sides itself from 0.5 s to the cut, so the texts have no entries of their own.
        Scene scene = CreateScene(160, 90, 2);
        Element outgoing = AddElement(scene, 0, 1);
        TextBlock targeted = CreateText("AB", 12, AlignmentX.Left, AlignmentY.Top, 100, 50);
        targeted.FilterEffect.Value = new TransformEffect { Transform = { Value = new TranslateTransform(4, 0) } };
        outgoing.AddObject(targeted);
        outgoing.ExitTransition.Value = new CrossDissolveTransition();
        Element incoming = AddElement(scene, 1, 1);
        incoming.AddObject(CreateText("CD", 12, AlignmentX.Left, AlignmentY.Top, 20, 20));

        CheckSceneResponse response = await AnalyzeAsync(scene, new SceneCheckOptions
        {
            Checks = [SceneCheckCategories.TextBounds, SceneCheckCategories.TextOverlap],
            SampleIntervalSeconds = 0.25
        });

        Assert.Multiple(() =>
        {
            Assert.That(response.Findings, Is.Empty);
            Assert.That(
                response.UnmeasuredObjects.Select(item => item.ObjectId),
                Is.EqualTo(new[] { targeted.Id.Value.ToString() }));
        });
    }

    [Test]
    public async Task Reading_time_compares_cjk_characters_and_words_with_the_elements_visible_duration()
    {
        Scene scene = CreateScene(160, 90, 5);
        Element japaneseShort = AddElement(scene, 0, 0.5);
        TextBlock japanese = CreateText("あいうえ", 32);
        japaneseShort.AddObject(japanese);

        Element englishShort = AddElement(scene, 0.5, 0.5);
        TextBlock english = CreateText("one two three", 24);
        englishShort.AddObject(english);

        Element longEnough = AddElement(scene, 1, 2);
        TextBlock longText = CreateText("十分な時間です", 24);
        longEnough.AddObject(longText);

        CheckSceneResponse response = await AnalyzeAsync(scene, new SceneCheckOptions
        {
            Checks = [SceneCheckCategories.ReadingTime]
        });

        string[] flagged = [.. response.Findings
            .Where(item => item.Code == SceneCheckCodes.TextReadingTime)
            .Select(item => item.ObjectId!)];
        Assert.Multiple(() =>
        {
            Assert.That(flagged, Does.Contain(japanese.Id.Value.ToString()));
            Assert.That(flagged, Does.Contain(english.Id.Value.ToString()));
            Assert.That(flagged, Does.Not.Contain(longText.Id.Value.ToString()));
            SceneCheckFinding japaneseFinding = response.Findings.Single(item => item.ObjectId == japanese.Id.Value.ToString());
            Assert.That(japaneseFinding.Reference, Does.Contain("4 CJK characters per second"));
            SceneCheckFinding englishFinding = response.Findings.Single(item => item.ObjectId == english.Id.Value.ToString());
            Assert.That(englishFinding.Reference, Does.Contain("0.3 s per word"));
        });
    }

    [Test]
    public async Task Reading_time_uses_the_elements_full_duration_when_checking_a_narrow_window()
    {
        Scene scene = CreateScene(160, 90, 5);
        Element element = AddElement(scene, 0, 5);
        TextBlock text = CreateText("あいうえ", 32);
        element.AddObject(text);

        CheckSceneResponse response = await AnalyzeAsync(scene, new SceneCheckOptions
        {
            Checks = [SceneCheckCategories.ReadingTime],
            DurationSeconds = 0.5
        });

        Assert.That(response.Findings.Any(item => item.Code == SceneCheckCodes.TextReadingTime), Is.False);
    }

    [Test]
    public async Task Blank_frames_report_an_empty_first_frame_and_a_short_gap_between_cuts()
    {
        Scene scene = CreateScene(160, 90, 3);
        Element first = AddElement(scene, 0.2, 1.2);
        first.AddObject(CreateFullFrameRect(160, 90, Colors.White));
        Element second = AddElement(scene, 1.5, 1.5);
        second.AddObject(CreateFullFrameRect(160, 90, Colors.White));

        // A full-length audio-only soundtrack must not hide the short visual gap between cuts.
        Element soundtrack = AddElement(scene, 0, 3);
        soundtrack.AddObject(new SourceSound());

        CheckSceneResponse response = await AnalyzeAsync(scene, new SceneCheckOptions
        {
            Checks = [SceneCheckCategories.BlankFrames],
            SampleIntervalSeconds = 0.25
        });

        SceneCheckFinding firstFrame = response.Findings.Single(item => item.Code == SceneCheckCodes.FirstFrameEmpty);
        SceneCheckFinding[] blanks = [.. response.Findings.Where(item => item.Code == SceneCheckCodes.BlankSpan)];
        Assert.Multiple(() =>
        {
            Assert.That(firstFrame.TimeRange, Is.EqualTo(new SceneCheckTimeRange(0, 0)));
            Assert.That(firstFrame.SingleSample, Is.True);
            // The 0.1 s gap between 1.4 s and 1.5 s falls between grid samples; its midpoint was added.
            Assert.That(blanks, Has.Length.EqualTo(1));
            Assert.That(blanks[0].TimeRange.StartSeconds, Is.EqualTo(1.45).Within(0.001));
            Assert.That(blanks[0].TimeRange.EndSeconds, Is.EqualTo(1.45).Within(0.001));
            Assert.That(blanks[0].SingleSample, Is.True);
        });
    }

    [Test]
    public async Task Static_stretches_are_reported_for_a_static_scene_but_not_for_animation_or_blank_frames()
    {
        Scene staticScene = CreateScene(160, 90, 4);
        Element staticElement = AddElement(staticScene, 0, 4);
        staticElement.AddObject(CreateFullFrameRect(160, 90, Colors.White));

        Scene animatedScene = CreateScene(160, 90, 4);
        for (int index = 0; index < 4; index++)
