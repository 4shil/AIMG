using System.Globalization;
using Beutl.Audio;
using Beutl.Composition;
using Beutl.Configuration;
using Beutl.Editor;
using Beutl.Editor.Services;
using Beutl.Engine.Expressions;
using Beutl.Graphics;
using Beutl.Media;
using Beutl.Media.Decoding;
using Beutl.Media.Source;
using Beutl.ProjectSystem;
using Beutl.UnitTests.Engine.Graphics.Rendering;
using Beutl.UnitTests.TestInfrastructure;
using static Beutl.UnitTests.TestInfrastructure.TrimTestMedia;

namespace Beutl.UnitTests.Editor.Services;

[TestFixture]
public class ElementResizeServiceTests
{
    private readonly DecoderRegistry _decoders = TestMediaHelper.CreateRegistry();

    private GlobalConfiguration _testConfiguration = new();

    private SceneHistoryHarness _harness = null!;
    private Scene _scene = null!;
    private HistoryManager _history = null!;
    private ElementResizeService _service = null!;

    [SetUp]
    public void Setup()
    {
        _testConfiguration = new();
        _harness = new SceneHistoryHarness("beutl_resize", start: MediaTime.Zero, duration: MediaTime.FromSeconds(30));
        _scene = _harness.Scene;
        _history = _harness.History;
        _service = new ElementResizeService(_history, _testConfiguration.EditorConfig, decoders: _decoders);
    }

    [TearDown]
    public void TearDown()
    {
        _harness.Dispose();
    }

    // The delta window the timeline view reads for roll and slide drags.
    private (MediaTime Min, MediaTime Max) TrimDeltaBounds(params ElementTrimPair[] pairs)
    {
        var constraints = ElementResizeService.CreateTrimConstraints(_scene, pairs, _testConfiguration.EditorConfig, decoders: _decoders);
        return (constraints.Min, constraints.Max);
    }

    private Element AddElement(MediaTime start, MediaTime length, int zIndex = 0)
        => _harness.AddElement(start, length, zIndex);

    // Slides the middle element when there is one and rolls the cut between front and back otherwise.
    private bool RollOrSlide(Element front, Element? middle, Element back, MediaTime delta)
        => middle == null
            ? _service.Roll(_scene, [new ElementTrimPair(front, back)], delta)
            : _service.Slide(_scene, [new ElementSlideLane(front, [middle], back)], delta);

    [Test]
    public void Constructor_NullHistoryManager_Throws()
    {
        Assert.Throws<ArgumentNullException>(() => new ElementResizeService(null!, _testConfiguration.EditorConfig, decoders: _decoders));
    }

    [Test]
    public void Resize_NullScene_Throws()
    {
        Assert.Throws<ArgumentNullException>(() => _service.Resize(null!, []));
    }

    [Test]
    public void Resize_NullRequests_Throws()
    {
        Assert.Throws<ArgumentNullException>(() => _service.Resize(_scene, null!));
    }

    [Test]
    public void Resize_SingleElement_AppliesNewSizeAndCommitsOnce()
    {
        Element element = AddElement(MediaTime.FromSeconds(1), MediaTime.FromSeconds(2));
        int before = _history.UndoCount;

        _service.Resize(_scene, [new ElementResizeRequest(element, MediaTime.FromSeconds(1), MediaTime.FromSeconds(5), 0)]);

        Assert.Multiple(() =>
        {
            Assert.That(element.Start.Value, Is.EqualTo(MediaTime.FromSeconds(1)));
            Assert.That(element.Length.Value, Is.EqualTo(MediaTime.FromSeconds(5)));
            Assert.That(_history.UndoCount, Is.EqualTo(before + 1));
        });
    }

    [Test]
    public void Resize_MultipleElements_CommitsSingleHistoryEntry()
    {
        Element e1 = AddElement(MediaTime.FromSeconds(1), MediaTime.FromSeconds(2), 0);
        Element e2 = AddElement(MediaTime.FromSeconds(1), MediaTime.FromSeconds(2), 1);
        int before = _history.UndoCount;

        _service.Resize(_scene,
        [
            new ElementResizeRequest(e1, MediaTime.FromSeconds(1), MediaTime.FromSeconds(4), 0),
            new ElementResizeRequest(e2, MediaTime.FromSeconds(1), MediaTime.FromSeconds(6), 1),
        ]);

        Assert.Multiple(() =>
        {
            Assert.That(e1.Length.Value, Is.EqualTo(MediaTime.FromSeconds(4)));
            Assert.That(e2.Length.Value, Is.EqualTo(MediaTime.FromSeconds(6)));
            Assert.That(_history.UndoCount, Is.EqualTo(before + 1));
        });
    }

    [Test]
    public void Resize_EmptyList_DoesNotCommit()
    {
        int before = _history.UndoCount;

        _service.Resize(_scene, []);

        Assert.That(_history.UndoCount, Is.EqualTo(before));
    }

    [Test]
    public void Resize_ZIndexChange_AppliesAndCommits()
    {
        Element element = AddElement(MediaTime.FromSeconds(1), MediaTime.FromSeconds(2), 0);
        int before = _history.UndoCount;

        _service.Resize(_scene, [new ElementResizeRequest(element, MediaTime.FromSeconds(1), MediaTime.FromSeconds(2), 2)]);

        Assert.Multiple(() =>
        {
            Assert.That(element.ZIndex.Value, Is.EqualTo(2));
            Assert.That(_history.UndoCount, Is.EqualTo(before + 1));
        });
    }

    [Test]
    public void Resize_NonRipple_NegativeStart_ClampsToZeroInsteadOfThrowing()
    {
        Element element = AddElement(MediaTime.FromSeconds(1), MediaTime.FromSeconds(2));

        Assert.DoesNotThrow(() =>
            _service.Resize(_scene,
                [new ElementResizeRequest(element, MediaTime.FromSeconds(-2), MediaTime.FromSeconds(1), 0)]));

        Assert.Multiple(() =>
        {
            Assert.That(element.Start.Value, Is.EqualTo(MediaTime.Zero));
            Assert.That(element.Length.Value, Is.EqualTo(MediaTime.FromSeconds(1)));
        });
    }

    [Test]
    public void Resize_NullElementInRequest_Throws()
    {
        Assert.Throws<ArgumentNullException>(() =>
            _service.Resize(_scene,
                [new ElementResizeRequest(null!, MediaTime.Zero, MediaTime.FromSeconds(1), 0)]));
    }

    [TestCase("0", 23_520_000)]
    [TestCase("-1", 23_520_000)]
    [TestCase("30/0", 23_520_000)]
    [TestCase("24", 29_400_000)]
    [TestCase("30", 23_520_000)]
    [TestCase("60", 11_760_000)]
    [TestCase("2147483647", 1)]
    public void Resize_FrameRate_AlwaysProducesPositiveLength(string rate, long expectedFlicks)
    {
        _scene.FrameRate.Value = Rational.Parse(rate, CultureInfo.InvariantCulture);
        Element element = AddElement(MediaTime.FromSeconds(1), MediaTime.FromSeconds(2));

        _service.Resize(_scene, [new ElementResizeRequest(element, element.Start.Value, MediaTime.Zero, 0)]);

        Assert.That(element.Length.Value.Flicks, Is.EqualTo(expectedFlicks));
    }

    // A zero length once reached Scene.MoveChild and crashed the app (found by telemetry).
    [TestCase(false, 0)]
    [TestCase(false, -1)]
    [TestCase(false, 10)]
    [TestCase(true, 0)]
    [TestCase(true, -1)]
    [TestCase(true, 10)]
    public void Resize_ShortLength_ClampsAndCanBeUndone(bool ripple, int milliseconds)
    {
        _scene.Start.Value = MediaTime.FromSeconds(5);
        Element element = AddElement(MediaTime.FromSeconds(1), MediaTime.FromSeconds(2));

        _service.Resize(_scene,
            [new ElementResizeRequest(element, element.Start.Value, MediaTime.FromSeconds(milliseconds / 1000d), 0)], ripple);

        Assert.That(element.Start.Value, Is.EqualTo(MediaTime.FromSeconds(1)), "Scene.Start is not the timeline origin.");
        Assert.That(element.Length.Value, Is.EqualTo(MediaTime.FromFrames(1, new Rational(30))));
        _history.Undo();
        Assert.That(element.Length.Value, Is.EqualTo(MediaTime.FromSeconds(2)));
    }

    [Test]
    public void Resize_RippleOn_NegativeStart_ClampsToZeroAndApplies()
    {
        Element element = AddElement(MediaTime.FromSeconds(1), MediaTime.FromSeconds(2));
        int before = _history.UndoCount;

        Assert.DoesNotThrow(() =>
            _service.Resize(_scene,
                [new ElementResizeRequest(element, MediaTime.FromSeconds(-1), MediaTime.FromSeconds(3), 0)],
                ripple: true));

        Assert.Multiple(() =>
        {
            Assert.That(element.Start.Value, Is.EqualTo(MediaTime.Zero),
                "the service floors the start to the timeline start");
            Assert.That(element.Length.Value, Is.EqualTo(MediaTime.FromSeconds(2)));
            Assert.That(_history.UndoCount, Is.EqualTo(before + 1));
        });
    }

    [Test]
    public void Resize_RippleLeftEdgeCrossesOrigin_PreservesRightEdgeAndFollowers()
    {
        Element element = AddElement(MediaTime.FromSeconds(1), MediaTime.FromSeconds(2));
        Element follower = AddElement(MediaTime.FromSeconds(3), MediaTime.FromSeconds(2));
        MediaTime requestedStart = MediaTime.FromSeconds(-1);
        MediaTime fixedEnd = element.Range.End;

        _service.Resize(_scene,
            [new ElementResizeRequest(element, requestedStart, fixedEnd - requestedStart, 0)], ripple: true);

        Assert.Multiple(() =>
        {
            Assert.That(element.Start.Value, Is.EqualTo(MediaTime.Zero));
            Assert.That(element.Range.End, Is.EqualTo(fixedEnd));
            Assert.That(follower.Start.Value, Is.EqualTo(fixedEnd));
        });
        _history.Undo();
        Assert.That(element.Start.Value, Is.EqualTo(MediaTime.FromSeconds(1)));
        Assert.That(element.Length.Value, Is.EqualTo(MediaTime.FromSeconds(2)));
        Assert.That(follower.Start.Value, Is.EqualTo(fixedEnd));
    }

    [TestCase(false, 0)]
    [TestCase(false, 10)]
    [TestCase(true, 0)]
    [TestCase(true, 10)]
    public void Resize_LeftEdgeBelowMinimum_PreservesRightEdge(bool ripple, int milliseconds)
    {
        Element element = AddElement(MediaTime.FromSeconds(1), MediaTime.FromSeconds(2));
        Element follower = AddElement(MediaTime.FromSeconds(3), MediaTime.FromSeconds(2));
        MediaTime end = element.Range.End;
        MediaTime length = MediaTime.FromSeconds(milliseconds / 1000d);

        _service.Resize(_scene, [new ElementResizeRequest(element, end - length, length, 0)], ripple);

        Assert.That(element.Length.Value, Is.EqualTo(MediaTime.FromFrames(1, new Rational(30))));
        Assert.That(element.Range.End, Is.EqualTo(end));
        Assert.That(follower.Start.Value, Is.EqualTo(end));
        _history.Undo();
        Assert.That(element.Start.Value, Is.EqualTo(MediaTime.FromSeconds(1)));
        Assert.That(element.Length.Value, Is.EqualTo(MediaTime.FromSeconds(2)));
    }

    [TestCase(-2, 1)]
    [TestCase(0, 0.51)]
    public void Resize_RippleLockedBarrier_RetainsMinimumLength(double start, double length)
    {
        Element barrier = AddElement(MediaTime.Zero, MediaTime.FromSeconds(0.5));
        barrier.IsLocked.Value = true;
        Element element = AddElement(MediaTime.FromSeconds(1), MediaTime.FromSeconds(2));

        _service.Resize(_scene,
            [new ElementResizeRequest(element, MediaTime.FromSeconds(start), MediaTime.FromSeconds(length), 0)], ripple: true);

        Assert.That(element.Start.Value, Is.EqualTo(barrier.Range.End));
        Assert.That(element.Length.Value, Is.EqualTo(MediaTime.FromFrames(1, new Rational(30))));
        Assert.That(barrier.Start.Value, Is.EqualTo(MediaTime.Zero));
        Assert.That(barrier.Length.Value, Is.EqualTo(MediaTime.FromSeconds(0.5)));
        _history.Undo();
        Assert.That(element.Start.Value, Is.EqualTo(MediaTime.FromSeconds(1)));
        Assert.That(element.Length.Value, Is.EqualTo(MediaTime.FromSeconds(2)));
    }

    [TestCase(-2, 1)]
    [TestCase(-2, -1)]
    public void Resize_RippleRequestedEndBeforeOrigin_UsesMinimumLength(int start, int length)
    {
        Element element = AddElement(MediaTime.FromSeconds(1), MediaTime.FromSeconds(2));
        _service.Resize(_scene,
            [new ElementResizeRequest(element, MediaTime.FromSeconds(start), MediaTime.FromSeconds(length), 0)], ripple: true);

        Assert.That(element.Start.Value, Is.EqualTo(MediaTime.Zero));
        Assert.That(element.Length.Value, Is.EqualTo(MediaTime.FromFrames(1, new Rational(30))));
    }

    [Test]
    public void Resize_RippleOn_ZeroLengthSecondRequest_ClampsAndAppliesBoth()
    {
        Element valid = AddElement(MediaTime.FromSeconds(1), MediaTime.FromSeconds(2), zIndex: 0);
        Element invalid = AddElement(MediaTime.FromSeconds(4), MediaTime.FromSeconds(2), zIndex: 1);
        int before = _history.UndoCount;

        Assert.DoesNotThrow(() =>
            _service.Resize(_scene,
            [
                new ElementResizeRequest(valid, MediaTime.FromSeconds(1), MediaTime.FromSeconds(5), 0),
                new ElementResizeRequest(invalid, MediaTime.FromSeconds(4), MediaTime.Zero, 1),
            ],
            ripple: true));

        Assert.Multiple(() =>
        {
            Assert.That(valid.Start.Value, Is.EqualTo(MediaTime.FromSeconds(1)));
            Assert.That(valid.Length.Value, Is.EqualTo(MediaTime.FromSeconds(5)));
            Assert.That(invalid.Start.Value, Is.EqualTo(MediaTime.FromSeconds(4)));
            Assert.That(invalid.Length.Value, Is.EqualTo(MediaTime.FromFrames(1, new Rational(30))),
                "the zero length is floored to one frame instead of rejecting the batch");
            Assert.That(_history.UndoCount, Is.EqualTo(before + 1));
        });
    }

    [Test]
    public void Resize_RippleOn_AutoAdjustsSceneDurationAfterFollowerShift()
    {
        bool original = _testConfiguration.EditorConfig.AutoAdjustSceneDuration.Value;
        _testConfiguration.EditorConfig.AutoAdjustSceneDuration.Value = true;

        try
        {
            _scene.Duration.Value = MediaTime.FromSeconds(4);
            Element target = AddElement(MediaTime.Zero, MediaTime.FromSeconds(2), zIndex: 0);
            Element follower = AddElement(MediaTime.FromSeconds(2), MediaTime.FromSeconds(2), zIndex: 0);

            _service.Resize(_scene,
                [new ElementResizeRequest(target, MediaTime.Zero, MediaTime.FromSeconds(5), 0)],
                ripple: true);

            Assert.Multiple(() =>
            {
                Assert.That(target.Range.End, Is.EqualTo(MediaTime.FromSeconds(5)));
                Assert.That(follower.Range.End, Is.EqualTo(MediaTime.FromSeconds(7)));
                Assert.That(_scene.Duration.Value, Is.EqualTo(MediaTime.FromSeconds(7)));
            });
        }
        finally
        {
            _testConfiguration.EditorConfig.AutoAdjustSceneDuration.Value = original;
        }
    }

    [Test]
    public void Roll_NullArguments_Throw()
    {
        Element front = AddElement(MediaTime.Zero, MediaTime.FromSeconds(2));
        Element back = AddElement(MediaTime.FromSeconds(2), MediaTime.FromSeconds(2));

        Assert.Multiple(() =>
        {
            Assert.Throws<ArgumentNullException>(() => _service.Roll(null!, [new ElementTrimPair(front, back)], MediaTime.Zero));
            Assert.Throws<ArgumentNullException>(() => _service.Roll(_scene, [new ElementTrimPair(null!, back)], MediaTime.Zero));
            Assert.Throws<ArgumentNullException>(() => _service.Roll(_scene, [new ElementTrimPair(front, null!)], MediaTime.Zero));
        });
    }

    [Test]
    public void Roll_SameElement_NoCommit()
    {
        Element front = AddElement(MediaTime.Zero, MediaTime.FromSeconds(2));
        int before = _history.UndoCount;

        bool applied = _service.Roll(_scene, [new ElementTrimPair(front, front)], MediaTime.FromSeconds(1));

        Assert.Multiple(() =>
        {
            Assert.That(applied, Is.False);
            Assert.That(_history.UndoCount, Is.EqualTo(before));
        });
    }

    [Test]
    public void Roll_NotAdjacent_NoCommit()
    {
        Element front = AddElement(MediaTime.Zero, MediaTime.FromSeconds(2));
        // Gap of 1s between front.End (2s) and back.Start (4s).
        Element back = AddElement(MediaTime.FromSeconds(4), MediaTime.FromSeconds(2));
        int before = _history.UndoCount;

        bool applied = _service.Roll(_scene, [new ElementTrimPair(front, back)], MediaTime.FromSeconds(1));

        Assert.Multiple(() =>
        {
            Assert.That(applied, Is.False);
            Assert.That(front.Length.Value, Is.EqualTo(MediaTime.FromSeconds(2)));
            Assert.That(back.Start.Value, Is.EqualTo(MediaTime.FromSeconds(4)));
            Assert.That(back.Length.Value, Is.EqualTo(MediaTime.FromSeconds(2)));
            Assert.That(_history.UndoCount, Is.EqualTo(before));
        });
    }

    [Test]
    public void Roll_Adjacent_AppliesAndCommitsOnce()
    {
        Element front = AddElement(MediaTime.Zero, MediaTime.FromSeconds(2));
        Element back = AddElement(MediaTime.FromSeconds(2), MediaTime.FromSeconds(3));
        int before = _history.UndoCount;

        bool applied = _service.Roll(_scene, [new ElementTrimPair(front, back)], MediaTime.FromSeconds(1));

        Assert.Multiple(() =>
        {
            Assert.That(applied, Is.True);
            Assert.That(front.Length.Value, Is.EqualTo(MediaTime.FromSeconds(3)));
            Assert.That(back.Start.Value, Is.EqualTo(MediaTime.FromSeconds(3)));
            Assert.That(back.Length.Value, Is.EqualTo(MediaTime.FromSeconds(2)));
            Assert.That(front.Length.Value + back.Length.Value, Is.EqualTo(MediaTime.FromSeconds(5)));
            Assert.That(_history.UndoCount, Is.EqualTo(before + 1));
        });
    }

    [Test]
    public void Roll_LockedNeighbour_NoCommit()
    {
        Element front = AddElement(MediaTime.Zero, MediaTime.FromSeconds(2));
        Element back = AddElement(MediaTime.FromSeconds(2), MediaTime.FromSeconds(3));
        back.IsLocked.Value = true;
        int before = _history.UndoCount;

        bool applied = _service.Roll(_scene, [new ElementTrimPair(front, back)], MediaTime.FromSeconds(1));

        Assert.Multiple(() =>
        {
            Assert.That(applied, Is.False);
            Assert.That(front.Length.Value, Is.EqualTo(MediaTime.FromSeconds(2)));
            Assert.That(back.Start.Value, Is.EqualTo(MediaTime.FromSeconds(2)));
            Assert.That(back.Length.Value, Is.EqualTo(MediaTime.FromSeconds(3)));
            Assert.That(_history.UndoCount, Is.EqualTo(before));
        });
    }

    [Test]
    public void Roll_LockedLayer_NoCommit()
    {
        Element front = AddElement(MediaTime.Zero, MediaTime.FromSeconds(2), zIndex: 4);
        Element back = AddElement(MediaTime.FromSeconds(2), MediaTime.FromSeconds(3), zIndex: 4);
        _scene.Layers.Add(new TimelineLayer { ZIndex = { Value = 4 }, IsLocked = { Value = true } });
        int before = _history.UndoCount;

        bool applied = _service.Roll(_scene, [new ElementTrimPair(front, back)], MediaTime.FromSeconds(1));

        Assert.Multiple(() =>
        {
            Assert.That(applied, Is.False);
            Assert.That(front.Length.Value, Is.EqualTo(MediaTime.FromSeconds(2)));
            Assert.That(_history.UndoCount, Is.EqualTo(before));
        });
    }

    [Test]
    public void Roll_NegativeDelta_ShrinksFrontGrowsBack()
    {
        Element front = AddElement(MediaTime.Zero, MediaTime.FromSeconds(3));
        Element back = AddElement(MediaTime.FromSeconds(3), MediaTime.FromSeconds(2));

        _service.Roll(_scene, [new ElementTrimPair(front, back)], MediaTime.FromSeconds(-1));

        Assert.Multiple(() =>
        {
            Assert.That(front.Length.Value, Is.EqualTo(MediaTime.FromSeconds(2)));
            Assert.That(back.Start.Value, Is.EqualTo(MediaTime.FromSeconds(2)));
            Assert.That(back.Length.Value, Is.EqualTo(MediaTime.FromSeconds(3)));
        });
    }

    [Test]
    public void Roll_DeltaClampedToMinFrame_DoesNotUndersizeFront()
    {
        // 30fps default: 1 frame ~ 33.3ms. front is 1 frame; asking to roll -1s
        // would empty front — must clamp so front keeps >= 1 frame.
        Element front = AddElement(MediaTime.Zero, MediaTime.FromSeconds(1d / 30));
        Element back = AddElement(MediaTime.FromSeconds(1d / 30), MediaTime.FromSeconds(2));

        bool applied = _service.Roll(_scene, [new ElementTrimPair(front, back)], MediaTime.FromSeconds(-1));

        // Clamped to -(front.Length - 1 frame) = 0, so no effective delta.
        Assert.Multiple(() =>
        {
            Assert.That(applied, Is.False);
            Assert.That(front.Length.Value, Is.EqualTo(MediaTime.FromSeconds(1d / 30)));
            Assert.That(back.Length.Value, Is.EqualTo(MediaTime.FromSeconds(2)));
        });
    }

    [Test]
    public void Roll_DeltaClampedToMinFrame_DoesNotUndersizeBack()
    {
        Element front = AddElement(MediaTime.Zero, MediaTime.FromSeconds(2));
        Element back = AddElement(MediaTime.FromSeconds(2), MediaTime.FromSeconds(1d / 30));

        bool applied = _service.Roll(_scene, [new ElementTrimPair(front, back)], MediaTime.FromSeconds(1));

        // Clamped to back.Length - 1 frame = 0, so no effective delta.
        Assert.Multiple(() =>
        {
            Assert.That(applied, Is.False);
            Assert.That(front.Length.Value, Is.EqualTo(MediaTime.FromSeconds(2)));
            Assert.That(back.Length.Value, Is.EqualTo(MediaTime.FromSeconds(1d / 30)));
        });
    }

    [Test]
    public void Roll_AlreadyShorterThanMinFrame_DoesNotFlipDelta()
    {
        Element front = AddElement(MediaTime.Zero, MediaTime.FromSeconds(0.001));
        Element back = AddElement(MediaTime.FromSeconds(0.001), MediaTime.FromSeconds(2));
        int before = _history.UndoCount;

        bool applied = _service.Roll(_scene, [new ElementTrimPair(front, back)], MediaTime.FromSeconds(-1));

        Assert.Multiple(() =>
        {
            Assert.That(applied, Is.False);
            Assert.That(front.Length.Value, Is.EqualTo(MediaTime.FromSeconds(0.001)));
            Assert.That(back.Start.Value, Is.EqualTo(MediaTime.FromSeconds(0.001)));
            Assert.That(back.Length.Value, Is.EqualTo(MediaTime.FromSeconds(2)));
            Assert.That(_history.UndoCount, Is.EqualTo(before));
        });
    }

    [Test]
    public void Roll_UndoRestoresBothClips()
    {
        Element front = AddElement(MediaTime.Zero, MediaTime.FromSeconds(2));
        Element back = AddElement(MediaTime.FromSeconds(2), MediaTime.FromSeconds(3));
        _service.Roll(_scene, [new ElementTrimPair(front, back)], MediaTime.FromSeconds(1));
        Assert.Multiple(() =>
        {
            Assert.That(front.Length.Value, Is.EqualTo(MediaTime.FromSeconds(3)));
            Assert.That(back.Length.Value, Is.EqualTo(MediaTime.FromSeconds(2)));
        });

        _history.Undo();

        Assert.Multiple(() =>
        {
            Assert.That(front.Length.Value, Is.EqualTo(MediaTime.FromSeconds(2)));
            Assert.That(back.Start.Value, Is.EqualTo(MediaTime.FromSeconds(2)));
            Assert.That(back.Length.Value, Is.EqualTo(MediaTime.FromSeconds(3)));
        });
    }

    [Test]
    public void Roll_SourceBackedBack_AdvancesInPointByDelta()
    {
        Element front = AddElement(MediaTime.Zero, MediaTime.FromSeconds(2));
        Element back = AddElement(MediaTime.FromSeconds(2), MediaTime.FromSeconds(3));
        var video = new SourceVideo();
        back.Objects.Add(video);

        bool applied = _service.Roll(_scene, [new ElementTrimPair(front, back)], MediaTime.FromSeconds(1));

        Assert.Multiple(() =>
        {
            Assert.That(applied, Is.True);
            Assert.That(front.Length.Value, Is.EqualTo(MediaTime.FromSeconds(3)));
            Assert.That(back.Start.Value, Is.EqualTo(MediaTime.FromSeconds(3)));
            // Back in-point advances so its content stays anchored to the timeline.
            Assert.That(video.OffsetPosition.Value, Is.EqualTo(MediaTime.FromSeconds(1)));
        });
    }

    [Test]
    public void Roll_UndoRestoresBackInPoint()
    {
        Element front = AddElement(MediaTime.Zero, MediaTime.FromSeconds(2));
        Element back = AddElement(MediaTime.FromSeconds(2), MediaTime.FromSeconds(3));
        var video = new SourceVideo();
        back.Objects.Add(video);
        _service.Roll(_scene, [new ElementTrimPair(front, back)], MediaTime.FromSeconds(1));

        _history.Undo();

        Assert.That(video.OffsetPosition.Value, Is.EqualTo(MediaTime.Zero));
    }

    [Test]
    public void Roll_PositiveDelta_ClampedByFrontSourceTail()
    {
        // Front source is 3s; with a 2s element only 1s of tail remains, so a +5s roll that the
        // adjacent lengths would allow must clamp to +1s rather than extend past the media.
        var frontSource = CreateVideoSource(3);
        Element front = AddElement(MediaTime.Zero, MediaTime.FromSeconds(2));
        front.Objects.Add(new SourceVideo { Source = { Value = frontSource } });
        Element back = AddElement(MediaTime.FromSeconds(2), MediaTime.FromSeconds(10));

        bool applied = _service.Roll(_scene, [new ElementTrimPair(front, back)], MediaTime.FromSeconds(5));

        Assert.Multiple(() =>
        {
            Assert.That(applied, Is.True);
            Assert.That(front.Length.Value, Is.EqualTo(MediaTime.FromSeconds(3)));
            Assert.That(back.Start.Value, Is.EqualTo(MediaTime.FromSeconds(3)));
            Assert.That(back.Length.Value, Is.EqualTo(MediaTime.FromSeconds(9)));
        });
    }

    [Test]
    public void Roll_FixedNestedVideo_StillBoundsRenderedParentWindow()
    {
        Element front = AddElement(MediaTime.Zero, MediaTime.FromSeconds(2));
        Element back = AddElement(MediaTime.FromSeconds(2), MediaTime.FromSeconds(10));
        var source = CreateVideoSource(5);
        var video = new SourceVideo
        {
            Source = { Value = source },
            IsTimeAnchor = { Value = true },
            TimeRange = { Value = TimeRange.FromSeconds(2) }
        };
        var group = new DrawableGroup();
        group.Children.Add(video);
        front.Objects.Add(group);
        var backVideo = new SourceVideo();
        back.Objects.Add(backVideo);
        _history.Commit();
        int before = _history.UndoCount;

        var pair = new ElementTrimPair(front, back);
        (MediaTime _, MediaTime max) = TrimDeltaBounds(pair);
        bool applied = _service.Roll(_scene, [pair], MediaTime.FromSeconds(5));
        using var resource = (DrawableGroup.Resource)group.ToResource(
            new CompositionContext(front.Range.End - MediaTime.FromSeconds(0.1)) { Decoders = _decoders });
        var sampled = (SourceVideo.Resource)resource.Children.Single();

        Assert.Multiple(() =>
        {
            Assert.That(max, Is.EqualTo(MediaTime.FromSeconds(3)));
            Assert.That(applied, Is.True);
            Assert.That(front.Range, Is.EqualTo(TimeRange.FromSeconds(5)));
            Assert.That(back.Range, Is.EqualTo(TimeRange.FromSeconds(5, 7)));
            Assert.That(video.TimeRange.Value, Is.EqualTo(TimeRange.FromSeconds(2)));
            Assert.That(sampled.RequestedPosition + sampled.OffsetPosition, Is.LessThan(MediaTime.FromSeconds(5)));
            Assert.That(video.OffsetPosition.Value, Is.EqualTo(MediaTime.Zero));
            Assert.That(backVideo.OffsetPosition.Value, Is.EqualTo(MediaTime.FromSeconds(3)));
            Assert.That(_history.UndoCount, Is.EqualTo(before + 1));
        });

        _history.Undo();
        Assert.Multiple(() =>
        {
            Assert.That(front.Range, Is.EqualTo(TimeRange.FromSeconds(2)));
            Assert.That(back.Range, Is.EqualTo(TimeRange.FromSeconds(2, 10)));
            Assert.That(backVideo.OffsetPosition.Value, Is.EqualTo(MediaTime.Zero));
        });
    }

    [TestCase(false, 100f, 0, 7, 4)]
    [TestCase(false, 100f, 1, 1, 1)]
    [TestCase(false, 100f, 2, 0, 0)]
    [TestCase(true, 100f, 0, 7, 4)]
    [TestCase(true, 100f, 1, 1, 1)]
    [TestCase(true, 100f, 2, 0, 0)]
    [TestCase(false, 50f, 0.25, 1.5, 1.5)]
    [TestCase(true, 50f, 0.25, 1.5, 1.5)]
    [TestCase(false, 200f, 1, 1.5, 1.5)]
    [TestCase(true, 200f, 1, 1.5, 1.5)]
    public void Trim_VideoBeforeItsStart_StopsAtWrappedSourceBoundary(
        bool slide, float speed, double offset, double expectedRoom, double expectedDelta)
    {
        Element front = AddElement(MediaTime.Zero, MediaTime.FromSeconds(1));
        Element? middle = slide ? AddElement(MediaTime.FromSeconds(1), MediaTime.FromSeconds(1)) : null;
        MediaTime backStart = MediaTime.FromSeconds(slide ? 2 : 1);
        Element back = AddElement(backStart, MediaTime.FromSeconds(10));
        var source = CreateVideoSource(5);
        var video = new SourceVideo
        {
            Source = { Value = source },
            Speed = { Value = speed },
            OffsetPosition = { Value = MediaTime.FromSeconds(offset) },
            IsTimeAnchor = { Value = true },
            TimeRange = { Value = TimeRange.FromSeconds(3, 2) }
        };
        var group = new DrawableGroup();
        group.Children.Add(video);
        front.Objects.Add(group);
        _history.Commit();
        int before = _history.UndoCount;
        var pair = new ElementTrimPair(front, back);
        if (!slide)
        {
            (_, MediaTime max) = TrimDeltaBounds(pair);
            Assert.That(max, Is.EqualTo(MediaTime.FromSeconds(expectedRoom)));
        }

        bool applied = RollOrSlide(front, middle, back, MediaTime.FromSeconds(4));

        // The last frame alone can miss a bad interval just before local time reaches zero.
        MediaTime sampleTime = (front.Range.End < video.Start ? front.Range.End : video.Start)
                              - MediaTime.FromSeconds(0.1);
        using var resource = (DrawableGroup.Resource)group.ToResource(new CompositionContext(sampleTime) { Decoders = _decoders });
        var sampled = (SourceVideo.Resource)resource.Children.Single();
        Assert.Multiple(() =>
        {
            Assert.That(applied, Is.EqualTo(expectedDelta > 0));
            Assert.That(front.Length.Value, Is.EqualTo(MediaTime.FromSeconds(1 + expectedDelta)));
            Assert.That(back.Start.Value, Is.EqualTo(backStart + MediaTime.FromSeconds(expectedDelta)));
            Assert.That(back.Length.Value, Is.EqualTo(MediaTime.FromSeconds(10 - expectedDelta)));
            Assert.That(video.OffsetPosition.Value, Is.EqualTo(MediaTime.FromSeconds(offset)));
            Assert.That(sampled.RequestedPosition + sampled.OffsetPosition, Is.LessThan(MediaTime.FromSeconds(5)));
            Assert.That(_history.UndoCount, Is.EqualTo(before + (expectedDelta > 0 ? 1 : 0)));
            if (middle is not null)
                Assert.That(middle.Start.Value, Is.EqualTo(front.Range.End));
        });
    }

    [TestCase(false, 3, 1)]
    [TestCase(true, 3, 1)]
    [TestCase(false, 2, 0)]
    [TestCase(true, 2, 0)]
    [TestCase(false, 0, 3)]
    [TestCase(true, 0, 3)]
    public void RollOrSlide_AnchoredIdentityController_UsesMappedOutPoint(bool slide, int controllerStart, int expectedDelta)
    {
        Element front = AddElement(MediaTime.Zero, MediaTime.FromSeconds(1));
        Element? middle = slide ? AddElement(MediaTime.FromSeconds(1), MediaTime.FromSeconds(1)) : null;
        MediaTime backStart = MediaTime.FromSeconds(slide ? 2 : 1);
        Element back = AddElement(backStart, MediaTime.FromSeconds(10));
        var source = CreateVideoSource(5);
        var video = new SourceVideo
        {
            Source = { Value = source },
            OffsetPosition = { Value = MediaTime.FromSeconds(1) },
            IsTimeAnchor = { Value = true },
            TimeRange = { Value = TimeRange.FromSeconds(10, 2) }
        };
        var controller = new DrawableTimeController
        {
            Target = { Value = video },
            IsTimeAnchor = { Value = true },
            TimeRange = { Value = TimeRange.FromSeconds(controllerStart, 2) }
        };
        var group = new DrawableGroup();
        group.Children.Add(controller);
        front.Objects.Add(group);
        var linked = new SourceSound();
        back.Objects.Add(linked);
        _history.Commit();
        int before = _history.UndoCount;
        var pair = new ElementTrimPair(front, back);
        (_, MediaTime max) = TrimDeltaBounds(pair);

        bool applied = RollOrSlide(front, middle, back, MediaTime.FromSeconds(4));

        MediaTime sampleTime = controller.Start > MediaTime.Zero && controller.Start < front.Range.End
            ? controller.Start : front.Range.End;
        using var resource = (DrawableGroup.Resource)group.ToResource(
            new CompositionContext(sampleTime - MediaTime.FromSeconds(0.1)) { Decoders = _decoders });
        var controlled = (DrawableTimeController.Resource)resource.Children.Single();
        var sampled = (SourceVideo.Resource)controlled.Target!;
        Assert.Multiple(() =>
        {
            if (!slide) Assert.That(max, Is.EqualTo(MediaTime.FromSeconds(expectedDelta)));
            Assert.That(applied, Is.EqualTo(expectedDelta > 0));
            Assert.That(front.Length.Value, Is.EqualTo(MediaTime.FromSeconds(1 + expectedDelta)));
            Assert.That(back.Start.Value, Is.EqualTo(backStart + MediaTime.FromSeconds(expectedDelta)));
            Assert.That(back.Length.Value, Is.EqualTo(MediaTime.FromSeconds(10 - expectedDelta)));
            Assert.That(video.OffsetPosition.Value, Is.EqualTo(MediaTime.FromSeconds(1)));
            Assert.That(linked.OffsetPosition.Value, Is.EqualTo(MediaTime.FromSeconds(expectedDelta)));
            Assert.That(sampled.RequestedPosition + sampled.OffsetPosition, Is.LessThan(MediaTime.FromSeconds(5)));
            Assert.That(_history.UndoCount, Is.EqualTo(before + (expectedDelta > 0 ? 1 : 0)));
            if (middle != null) Assert.That(middle.Start.Value, Is.EqualTo(front.Range.End));
        });
    }

    [TestCase(false, 3, 0)]
    [TestCase(true, 3, 0)]
    [TestCase(false, 3, 1)]
    [TestCase(true, 3, 1)]
    [TestCase(false, 3, 2)]
    [TestCase(true, 3, 2)]
    [TestCase(false, 5, 0)]
    [TestCase(true, 5, 0)]
    [TestCase(false, 5, 1)]
    [TestCase(true, 5, 1)]
    [TestCase(false, 5, 2)]
    [TestCase(true, 5, 2)]
    public void Trim_LoopingVideo_IsNotLimitedByTheSourceEnd(bool slide, int videoStart, int offset)
    {
        Element front = AddElement(MediaTime.Zero, MediaTime.FromSeconds(1));
        Element? middle = slide ? AddElement(MediaTime.FromSeconds(1), MediaTime.FromSeconds(1)) : null;
        MediaTime backStart = MediaTime.FromSeconds(slide ? 2 : 1);
        Element back = AddElement(backStart, MediaTime.FromSeconds(10));
        var source = CreateVideoSource(5);
        var video = new SourceVideo
        {
            Source = { Value = source },
            IsLoop = { Value = true },
            OffsetPosition = { Value = MediaTime.FromSeconds(offset) },
            IsTimeAnchor = { Value = true },
            TimeRange = { Value = TimeRange.FromSeconds(videoStart, 2) }
        };
        var group = new DrawableGroup();
        group.Children.Add(video);
        front.Objects.Add(group);
        int before = _history.UndoCount;

        bool applied = RollOrSlide(front, middle, back, MediaTime.FromSeconds(7));

        Assert.Multiple(() =>
        {
            Assert.That(applied, Is.True);
            Assert.That(front.Length.Value, Is.EqualTo(MediaTime.FromSeconds(8)));
            Assert.That(back.Start.Value, Is.EqualTo(backStart + MediaTime.FromSeconds(7)));
            Assert.That(back.Length.Value, Is.EqualTo(MediaTime.FromSeconds(3)));
            Assert.That(_history.UndoCount, Is.EqualTo(before + 1));
            foreach (MediaTime time in new[]
                     {
                         front.Start.Value,
                         front.Range.End - MediaTime.FromSeconds(0.1),
                         video.Start - MediaTime.FromSeconds(0.1)
                     }.Where(front.Range.Contains))
            {
                using var resource = (DrawableGroup.Resource)group.ToResource(new CompositionContext(time) { Decoders = _decoders });
                var sampled = (SourceVideo.Resource)resource.Children.Single();
                Assert.That(sampled.RequestedPosition + sampled.OffsetPosition,
                    Is.GreaterThanOrEqualTo(MediaTime.Zero).And.LessThan(MediaTime.FromSeconds(5)));
            }
        });
    }

    [Test]
    public void Slide_FixedNestedSound_DoesNotConstrainParentOutPoint()
    {
        Element front = AddElement(MediaTime.Zero, MediaTime.FromSeconds(10));
        Element middle = AddElement(MediaTime.FromSeconds(10), MediaTime.FromSeconds(2));
        Element back = AddElement(MediaTime.FromSeconds(12), MediaTime.FromSeconds(10));
        var source = new SoundSource();
        source.ReadFrom(new Uri(TestMediaHelper.CreateTestAudioFile(durationSeconds: 5)));
        var sound = new SourceSound
        {
            Source = { Value = source },
            IsTimeAnchor = { Value = true },
            TimeRange = { Value = TimeRange.FromSeconds(2, 2) }
        };
        var group = new SoundGroup();
        group.Children.Add(sound);
        front.Objects.Add(group);
        var backSound = new SourceSound();
        back.Objects.Add(backSound);
        int before = _history.UndoCount;

        bool applied = _service.Slide(_scene, [new ElementSlideLane(front, [middle], back)], MediaTime.FromSeconds(5));

        Assert.Multiple(() =>
        {
            Assert.That(applied, Is.True);
            Assert.That(front.Range, Is.EqualTo(TimeRange.FromSeconds(15)));
            Assert.That(middle.Range, Is.EqualTo(TimeRange.FromSeconds(15, 2)));
            Assert.That(back.Range, Is.EqualTo(TimeRange.FromSeconds(17, 5)));
            Assert.That(sound.TimeRange.Value, Is.EqualTo(TimeRange.FromSeconds(2, 2)));
            Assert.That(sound.OffsetPosition.Value, Is.EqualTo(MediaTime.Zero));
            Assert.That(backSound.OffsetPosition.Value, Is.EqualTo(MediaTime.FromSeconds(5)));
            Assert.That(_history.UndoCount, Is.EqualTo(before + 1));
        });
    }

    [TestCase(false, 0, 10, 3)]
    [TestCase(true, 0, 10, 3)]
    [TestCase(false, 1, 10, 4)]
    [TestCase(true, 1, 10, 4)]
    [TestCase(false, 0, 4, 3)]
    [TestCase(true, 0, 4, 5)]
    public void Roll_PartiallyVisibleFixedMedia_OnlyBoundsNewlyExposedSource(
        bool audio, int sourceStart, int sourceLength, int expectedDelta)
    {
        Element front = AddElement(MediaTime.Zero, MediaTime.FromSeconds(2));
        Element back = AddElement(MediaTime.FromSeconds(2), MediaTime.FromSeconds(10));
        if (audio)
        {
            var source = new SoundSource();
            source.ReadFrom(new Uri(TestMediaHelper.CreateTestAudioFile(durationSeconds: 5)));
            var sound = new SourceSound
            {
                Source = { Value = source },
                IsTimeAnchor = { Value = true },
                TimeRange = { Value = TimeRange.FromSeconds(sourceStart, sourceLength) }
            };
            var group = new SoundGroup();
            group.Children.Add(sound);
            front.Objects.Add(group);
        }
        else
        {
            var source = CreateVideoSource(5);
            var video = new SourceVideo
            {
                Source = { Value = source },
                IsTimeAnchor = { Value = true },
                TimeRange = { Value = TimeRange.FromSeconds(sourceStart, sourceLength) }
            };
            var group = new DrawableGroup();
            group.Children.Add(video);
            front.Objects.Add(group);
        }

        bool applied = _service.Roll(_scene, [new ElementTrimPair(front, back)], MediaTime.FromSeconds(5));

        Assert.Multiple(() =>
        {
            Assert.That(applied, Is.True);
            Assert.That(front.Length.Value, Is.EqualTo(MediaTime.FromSeconds(2 + expectedDelta)));
            Assert.That(back.Start.Value, Is.EqualTo(front.Range.End));
            Assert.That(back.Range.End, Is.EqualTo(MediaTime.FromSeconds(12)));
        });
    }

    [TestCase(false)]
    [TestCase(true)]
    public void Roll_NestedVideo_BoundsParentEvenWhenItsTimeAnchorIsFixed(bool fixedInnerGroup)
    {
        var app = new BeutlApplication { Projects = { new Project() } };
        app.Projects[0].Items.Add(_scene);
        const int FrontLength = 2;
        Element front = AddElement(MediaTime.Zero, MediaTime.FromSeconds(FrontLength));
        Element back = AddElement(MediaTime.FromSeconds(FrontLength), MediaTime.FromSeconds(10));
        var source = CreateVideoSource(5);
        var video = new SourceVideo { Source = { Value = source } };
        var inner = new DrawableGroup
        {
            IsTimeAnchor = { Value = fixedInnerGroup },
            TimeRange = { Value = TimeRange.FromSeconds(1) }
        };
        inner.Children.Add(video);
        var outer = new DrawableGroup();
        outer.Children.Add(inner);
        front.Objects.Add(outer);
        Assert.That(video.TimeRange.Value, Is.EqualTo(TimeRange.FromSeconds(fixedInnerGroup ? 1 : 2)));

        Assert.That(_service.Roll(_scene, [new ElementTrimPair(front, back)], MediaTime.FromSeconds(5)), Is.True);
        Assert.That(front.Length.Value, Is.EqualTo(MediaTime.FromSeconds(5)));
        Assert.That(video.Duration, Is.EqualTo(MediaTime.FromSeconds(fixedInnerGroup ? 1 : 5)));
    }

    [Test]
    public void Roll_PositiveDelta_ClampDisabled_ExtendsPastFrontSource()
    {
        // With ClampResizeToOriginalLength off, Roll must not clamp the front out-point to its
        // source tail — the clip may run past its media, matching the normal edge-resize path.
        bool original = _testConfiguration.EditorConfig.ClampResizeToOriginalLength.Value;
        _testConfiguration.EditorConfig.ClampResizeToOriginalLength.Value = false;
        try
        {
            var frontSource = CreateVideoSource(3);
            Element front = AddElement(MediaTime.Zero, MediaTime.FromSeconds(2));
            front.Objects.Add(new SourceVideo { Source = { Value = frontSource } });
            Element back = AddElement(MediaTime.FromSeconds(2), MediaTime.FromSeconds(10));

            bool applied = _service.Roll(_scene, [new ElementTrimPair(front, back)], MediaTime.FromSeconds(5));

            Assert.Multiple(() =>
            {
                Assert.That(applied, Is.True);
                Assert.That(front.Length.Value, Is.EqualTo(MediaTime.FromSeconds(7)));
                Assert.That(back.Start.Value, Is.EqualTo(MediaTime.FromSeconds(7)));
                Assert.That(back.Length.Value, Is.EqualTo(MediaTime.FromSeconds(5)));
            });
        }
        finally
        {
            _testConfiguration.EditorConfig.ClampResizeToOriginalLength.Value = original;
        }
    }

    [Test]
    public void Roll_NegativeDelta_ClampedByBackSourceHead()
    {
        // Back source in-point sits at 0.5s, so a -5s roll can only pull it back to 0 (-0.5s).
        var backSource = CreateVideoSource(3);
        Element front = AddElement(MediaTime.Zero, MediaTime.FromSeconds(3));
        Element back = AddElement(MediaTime.FromSeconds(3), MediaTime.FromSeconds(2));
        var video = new SourceVideo { Source = { Value = backSource } };
        video.OffsetPosition.Value = MediaTime.FromSeconds(0.5);
        back.Objects.Add(video);

        bool applied = _service.Roll(_scene, [new ElementTrimPair(front, back)], MediaTime.FromSeconds(-5));

        Assert.Multiple(() =>
        {
            Assert.That(applied, Is.True);
            Assert.That(video.OffsetPosition.Value, Is.EqualTo(MediaTime.Zero));
            Assert.That(front.Length.Value, Is.EqualTo(MediaTime.FromSeconds(2.5)));
            Assert.That(back.Start.Value, Is.EqualTo(MediaTime.FromSeconds(2.5)));
            Assert.That(back.Length.Value, Is.EqualTo(MediaTime.FromSeconds(2.5)));
        });
    }

    [Test]
    public void Roll_NegativeDelta_UnknownDurationBack_ClampsInPointAtZero()
    {
        // Back media has no loadable source, so its duration is unknown. The in-point still cannot
        // go below zero, so a large negative roll must clamp the offset at 0, not drive it negative.
        Element front = AddElement(MediaTime.Zero, MediaTime.FromSeconds(3));
        Element back = AddElement(MediaTime.FromSeconds(3), MediaTime.FromSeconds(2));
        var video = new SourceVideo();
        video.OffsetPosition.Value = MediaTime.FromSeconds(0.5);
        back.Objects.Add(video);

        bool applied = _service.Roll(_scene, [new ElementTrimPair(front, back)], MediaTime.FromSeconds(-5));

        Assert.Multiple(() =>
        {
            Assert.That(applied, Is.True);
            Assert.That(video.OffsetPosition.Value, Is.EqualTo(MediaTime.Zero));
            Assert.That(front.Length.Value, Is.EqualTo(MediaTime.FromSeconds(2.5)));
            Assert.That(back.Start.Value, Is.EqualTo(MediaTime.FromSeconds(2.5)));
            Assert.That(back.Length.Value, Is.EqualTo(MediaTime.FromSeconds(2.5)));
        });
    }

    // --- Slide ---

    [Test]
    public void Slide_NullArguments_Throw()
    {
        Element front = AddElement(MediaTime.Zero, MediaTime.FromSeconds(2));
        Element middle = AddElement(MediaTime.FromSeconds(2), MediaTime.FromSeconds(2));
        Element back = AddElement(MediaTime.FromSeconds(4), MediaTime.FromSeconds(2));

        Assert.Multiple(() =>
        {
            Assert.Throws<ArgumentNullException>(() => _service.Slide(null!, [new ElementSlideLane(front, [middle], back)], MediaTime.Zero));
            Assert.Throws<ArgumentNullException>(() => _service.Slide(_scene, [new ElementSlideLane(null!, [middle], back)], MediaTime.Zero));
            Assert.Throws<ArgumentNullException>(() => _service.Slide(_scene, [new ElementSlideLane(front, [null!], back)], MediaTime.Zero));
            Assert.Throws<ArgumentNullException>(() => _service.Slide(_scene, [new ElementSlideLane(front, [middle], null!)], MediaTime.Zero));
        });
    }

    [Test]
    public void Slide_DuplicateElements_NoCommit()
    {
        Element front = AddElement(MediaTime.Zero, MediaTime.FromSeconds(2));
        Element middle = AddElement(MediaTime.FromSeconds(2), MediaTime.FromSeconds(2));
        int before = _history.UndoCount;

        bool applied = _service.Slide(_scene, [new ElementSlideLane(front, [middle], middle)], MediaTime.FromSeconds(1));

        Assert.Multiple(() =>
        {
            Assert.That(applied, Is.False);
            Assert.That(_history.UndoCount, Is.EqualTo(before));
        });
    }

    [Test]
    public void Slide_NotAdjacentFrontMiddle_NoCommit()
    {
        Element front = AddElement(MediaTime.Zero, MediaTime.FromSeconds(2));
        Element middle = AddElement(MediaTime.FromSeconds(3), MediaTime.FromSeconds(2)); // gap before
        Element back = AddElement(MediaTime.FromSeconds(5), MediaTime.FromSeconds(2));
        int before = _history.UndoCount;

        bool applied = _service.Slide(_scene, [new ElementSlideLane(front, [middle], back)], MediaTime.FromSeconds(1));
