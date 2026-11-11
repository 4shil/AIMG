using Beutl.Animation;
using Beutl.Animation.Easings;
using Beutl.Composition;
using Beutl.Configuration;
using Beutl.Editor.Services;
using Beutl.Engine;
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
[NonParallelizable]
public class TrimTimeControllerTests
{
    private readonly DecoderRegistry _decoders = TestMediaHelper.CreateRegistry();

    private GlobalConfiguration _testConfiguration = new();

    private SceneHistoryHarness _harness = null!;
    private ElementSlipService _slip = null!;
    private ClampResizeToOriginalLengthScope _clamp = null!;

    [SetUp]
    public void Setup()
    {
        _testConfiguration = new();
        _clamp = new ClampResizeToOriginalLengthScope(_testConfiguration.EditorConfig, true);
        _harness = new SceneHistoryHarness("beutl_trim_controller", start: MediaTime.Zero, duration: Seconds(30));
        _slip = new ElementSlipService(_harness.History, decoders: _decoders);
    }

    [TearDown]
    public void TearDown()
    {
        _clamp.Dispose();
        _harness.Dispose();
    }

    [Test]
    public void Slip_StaticControllerSpeedAndOffset_ClampsAndMatchesPlaybackWindow()
    {
        var video = CreateVideo(5);
        var controller = CreateController(video, speed: 200, offsetSeconds: 0.25);
        Element element = AddElement(5, 2, controller);
        var targets = SlippableMedia.Collect(element, decoders: _decoders);

        // Controller time consumes source 0.5..4.5, leaving 0.5s source / 0.25s timeline.
        double[] localSamples = [0, 0.5, 1.5];
        double[] shiftedPlayback = localSamples.Select(t => ReadPosition(controller, 5 + t + 0.25)).ToArray();
        MediaTime clamped = SlippableMedia.ClampSharedDelta(targets, Seconds(1));
        MediaTime? maximumDuration = SlippableMedia.CreateResizeConstraints(element, decoders: _decoders).GetMaximumDuration();

        Assert.Multiple(() =>
        {
            Assert.That(targets, Has.Count.EqualTo(1));
            Assert.That(ReadPosition(controller, 5), Is.EqualTo(0.5).Within(0.000001));
            Assert.That(ReadPosition(controller, 7), Is.EqualTo(4.5).Within(0.000001));
            Assert.That(clamped.ToSeconds(), Is.EqualTo(0.25).Within(0.000001));
            Assert.That(maximumDuration?.ToSeconds(), Is.EqualTo(2.25).Within(0.000001));
        });

        bool applied = _slip.Slip(_harness.Scene, [element], Seconds(1));

        Assert.Multiple(() =>
        {
            Assert.That(applied, Is.True);
            Assert.That(video.OffsetPosition.Value.ToSeconds(), Is.EqualTo(0.5).Within(0.000001));
            Assert.That(element.Start.Value, Is.EqualTo(Seconds(5)));
            Assert.That(element.Length.Value, Is.EqualTo(Seconds(2)));
            for (int i = 0; i < localSamples.Length; i++)
            {
                Assert.That(ReadPosition(controller, 5 + localSamples[i]),
                    Is.EqualTo(shiftedPlayback[i]).Within(0.000001), $"Playback at local {localSamples[i]}s");
            }
        });
    }

    [Test]
    public void Slip_GlobalAnimatedControllerWithOffset_IntegratesTheShiftedGlobalClock()
    {
        var video = CreateVideo(20);
        var controller = CreateController(video, speed: 50, offsetSeconds: 0.5);
        controller.Speed.SetKeyFrameAnimation(CreateSpeedRamp(useGlobalClock: true));
        Element element = AddElement(5, 2, controller);
        double beforeStart = ReadPosition(controller, 5);
        double beforeShiftedStart = ReadPosition(controller, 6);

        // At the original start the controller integrates global 5..5.5. A +1s slip
        // adds integral 5.5..6.5 of (1 + t/10), i.e. 1.6s, including its offset.
        Assert.Multiple(() =>
        {
            Assert.That(beforeStart, Is.EqualTo(0.7625).Within(0.005));
            Assert.That(beforeShiftedStart - beforeStart, Is.EqualTo(1.6).Within(0.005));
        });

        bool applied = _slip.Slip(_harness.Scene, [element], Seconds(1));

        Assert.Multiple(() =>
        {
            Assert.That(applied, Is.True);
            Assert.That(video.OffsetPosition.Value.ToSeconds(), Is.EqualTo(1.6).Within(0.005));
            Assert.That(ReadPosition(controller, 5), Is.EqualTo(beforeShiftedStart).Within(0.005));
            Assert.That(element.Start.Value, Is.EqualTo(Seconds(5)));
            Assert.That(element.Length.Value, Is.EqualTo(Seconds(2)));
        });
    }

    [Test]
    public void Slip_NestedControllers_UsesAnchoredTargetAndAdjustTimeRange()
    {
        var video = CreateVideo(20, speed: 200);
        video.IsTimeAnchor.Value = true;
        video.TimeRange.Value = new TimeRange(Seconds(1), Seconds(10));
        var inner = CreateController(video, speed: 50, offsetSeconds: 0.25);
        inner.IsTimeAnchor.Value = true;
        inner.TimeRange.Value = new TimeRange(Seconds(2), Seconds(4));
        inner.AdjustTimeRange.Value = true;
        var outer = CreateController(inner, speed: 200, offsetSeconds: 0.5);
        Element element = AddElement(5, 2, outer);

        // At scene 5s: outer requests 3s; inner adjusts against target start 1s,
        // requesting 1 + (3 - 1 + 0.25) * 0.5 = 2.125s; video speed gives 2.25s.
        double beforeShiftedStart = ReadPosition(outer, 5.5);
        Assert.Multiple(() =>
        {
            Assert.That(ReadPosition(outer, 5), Is.EqualTo(2.25).Within(0.000001));
            Assert.That(beforeShiftedStart, Is.EqualTo(3.25).Within(0.000001));
        });

        bool applied = _slip.Slip(_harness.Scene, [element], Seconds(0.5));

        Assert.Multiple(() =>
        {
            Assert.That(applied, Is.True);
            Assert.That(video.OffsetPosition.Value.ToSeconds(), Is.EqualTo(1).Within(0.000001));
            Assert.That(ReadPosition(outer, 5), Is.EqualTo(beforeShiftedStart).Within(0.000001));
            Assert.That(inner.TimeRange.Value, Is.EqualTo(new TimeRange(Seconds(2), Seconds(4))));
            Assert.That(video.TimeRange.Value, Is.EqualTo(new TimeRange(Seconds(1), Seconds(10))));
            Assert.That(element.Start.Value, Is.EqualTo(Seconds(5)));
        });
    }

    [Test]
    public void Slip_ReverseController_ClampsPositiveTimelineDeltaAtSourceInPoint()
    {
        var video = CreateVideo(8, offsetSeconds: 1);
        video.IsTimeAnchor.Value = true;
        video.TimeRange.Value = new TimeRange(MediaTime.Zero, Seconds(6));
        var controller = CreateController(video, speed: 200);
        controller.Reverse.Value = true;
        Element element = AddElement(5, 2, controller);
        double beforeShiftedStart = ReadPosition(controller, 5.5);

        // Reversed 200% playback needs -2s source per +1s timeline. The 1s source
        // offset therefore permits only +0.5s before the offset would become negative.
        MediaTime clamped = SlippableMedia.ClampSharedDelta(
            SlippableMedia.Collect(element, decoders: _decoders), Seconds(1));

        Assert.Multiple(() =>
        {
            Assert.That(ReadPosition(controller, 5), Is.EqualTo(7).Within(0.000001));
            Assert.That(beforeShiftedStart, Is.EqualTo(6).Within(0.000001));
            Assert.That(clamped.ToSeconds(), Is.EqualTo(0.5).Within(0.000001));
        });

        bool applied = _slip.Slip(_harness.Scene, [element], Seconds(1));

        Assert.Multiple(() =>
        {
            Assert.That(applied, Is.True);
            Assert.That(video.OffsetPosition.Value.ToSeconds(), Is.EqualTo(0).Within(0.000001));
            Assert.That(ReadPosition(controller, 5), Is.EqualTo(beforeShiftedStart).Within(0.000001));
        });
    }

    [Test]
    public void Slip_LoopingController_ClampsAgainstFramesInsideTheWindow()
    {
        var video = CreateVideo(5, offsetSeconds: 2);
        video.IsTimeAnchor.Value = true;
        video.TimeRange.Value = new TimeRange(MediaTime.Zero, Seconds(2));
        var controller = CreateController(video, speed: 200);
        controller.Loop.Value = true;
        Element element = AddElement(5, 2, controller);

        // Window endpoints both wrap to source 2s, but interior frames approach 4s.
        // Only +1s source remains, permitting +0.5s rather than the requested +0.75s.
        MediaTime clamped = SlippableMedia.ClampSharedDelta(
            SlippableMedia.Collect(element, decoders: _decoders), Seconds(0.75));

        Assert.Multiple(() =>
        {
            Assert.That(ReadPosition(controller, 5), Is.EqualTo(2).Within(0.000001));
            Assert.That(ReadPosition(controller, 7), Is.EqualTo(2).Within(0.000001));
            Assert.That(ReadPosition(controller, 5.75), Is.EqualTo(3.5).Within(0.000001));
            Assert.That(clamped.ToSeconds(), Is.EqualTo(0.5).Within(0.000001));
        });

        bool applied = _slip.Slip(_harness.Scene, [element], Seconds(0.75));

        Assert.Multiple(() =>
        {
            Assert.That(applied, Is.True);
            Assert.That(video.OffsetPosition.Value.ToSeconds(), Is.EqualTo(3).Within(0.000001));
            Assert.That(ReadPosition(controller, 5.75), Is.EqualTo(4.5).Within(0.000001));
        });
    }

    [TestCase(true, false, -1d, 1d)]
    [TestCase(false, true, 5d, 5d)]
    public void Slip_HeldControllerFrame_DoesNotChangeOffsetOrCommit(
        bool holdFirst, bool holdLast, double controllerOffset, double expectedPosition)
    {
        var video = CreateVideo(6, offsetSeconds: 1);
        video.IsTimeAnchor.Value = true;
        video.TimeRange.Value = new TimeRange(MediaTime.Zero, Seconds(4));
        var controller = CreateController(video, offsetSeconds: controllerOffset);
        controller.HoldFirstFrame.Value = holdFirst;
        controller.HoldLastFrame.Value = holdLast;
        Element element = AddElement(5, 2, controller);
        int before = _harness.History.UndoCount;

        Assert.Multiple(() =>
        {
            Assert.That(ReadPosition(controller, 5), Is.EqualTo(expectedPosition).Within(0.000001));
            Assert.That(ReadPosition(controller, 5.5), Is.EqualTo(expectedPosition).Within(0.000001));
        });

        bool applied = _slip.Slip(_harness.Scene, [element], Seconds(0.5));

        Assert.Multiple(() =>
        {
            Assert.That(applied, Is.False);
            Assert.That(video.OffsetPosition.Value, Is.EqualTo(Seconds(1)));
            Assert.That(ReadPosition(controller, 5), Is.EqualTo(expectedPosition).Within(0.000001));
            Assert.That(_harness.History.UndoCount, Is.EqualTo(before));
        });
    }

    [Test]
    public void MaximumDuration_NegativeControllerOffset_UsesActualAnimatedPlaybackWindow()
    {
        var video = CreateVideo(10, offsetSeconds: 1);
        video.IsTimeAnchor.Value = true;
        video.TimeRange.Value = new TimeRange(Seconds(5), Seconds(2));
        var animation = new KeyFrameAnimation<float> { UseGlobalClock = { Value = false } };
        animation.KeyFrames.Add(new KeyFrame<float>
        {
            KeyTime = { Value = MediaTime.Zero },
            Value = { Value = 100 },
            Easing = { Value = new LinearEasing() }
        });
        video.Speed.SetKeyFrameAnimation(animation);
        var controller = CreateController(video, offsetSeconds: -1.5);
        controller.TimeRange.Value = new TimeRange(Seconds(5), Seconds(2));
        Element element = AddElement(5, 2, controller);

        // The controller requests video-local -1.5..0.5s. Actual animated playback
        // holds negative time at zero, so adding the 1s source offset gives 1..1.5s.
        Assert.Multiple(() =>
        {
            Assert.That(ReadPosition(controller, 5), Is.EqualTo(1).Within(0.000001));
            Assert.That(ReadPosition(controller, 6.5), Is.EqualTo(1).Within(0.000001));
            Assert.That(ReadPosition(controller, 7), Is.EqualTo(1.5).Within(0.000001));
        });

        MediaTime? maximumDuration = SlippableMedia.CreateResizeConstraints(element, decoders: _decoders).GetMaximumDuration();

        Assert.Multiple(() =>
        {
            // 1.5s held at the source in-point plus 9s of remaining source gives 10.5s.
            Assert.That(maximumDuration?.ToSeconds(), Is.EqualTo(10.5).Within(0.000001));
            Assert.That(ReadPosition(controller, 15.5), Is.EqualTo(10).Within(0.000001));
            Assert.That(video.OffsetPosition.Value, Is.EqualTo(Seconds(1)));
            Assert.That(video.TimeRange.Value, Is.EqualTo(new TimeRange(Seconds(5), Seconds(2))));
            Assert.That(element.Length.Value, Is.EqualTo(Seconds(2)));
        });
    }

    [Test]
    public void Slip_QuantizedController_UsesPlaybackFrameStep()
    {
        var video = CreateVideo(10);
        var controller = CreateController(video, offsetSeconds: 0.25);
        controller.FrameRate.Value = 2;
        Element element = AddElement(5, 2, controller);
        double beforeShiftedStart = ReadPosition(controller, 5.3);

        Assert.Multiple(() =>
        {
            Assert.That(ReadPosition(controller, 5), Is.EqualTo(0).Within(0.000001));
            Assert.That(beforeShiftedStart, Is.EqualTo(0.5).Within(0.000001));
        });

        bool applied = _slip.Slip(_harness.Scene, [element], Seconds(0.3));

        Assert.Multiple(() =>
        {
            Assert.That(applied, Is.True);
            Assert.That(video.OffsetPosition.Value.ToSeconds(), Is.EqualTo(0.5).Within(0.000001));
            Assert.That(ReadPosition(controller, 5), Is.EqualTo(beforeShiftedStart).Within(0.000001));
        });
    }

    [Test]
    public void Slip_FlowControllerWithNullTarget_UsesConsumedVideoAndPlaybackBounds()
    {
        var video = CreateVideo(5);
        Element element = AddElement(5, 2, video);
        var controller = new DrawableTimeController
        {
            Speed = { Value = 200 },
            OffsetPosition = { Value = Seconds(0.25) }
        };
        element.Objects.Add(controller);
        using var compositor = CreateCompositor(_harness.Scene);

        double ReadFlowPosition(double localSeconds)
        {
            CompositionFrame frame = compositor.EvaluateGraphics(element.Start.Value + Seconds(localSeconds));
            Assert.That(frame.Objects, Has.Length.EqualTo(1));
            Assert.That(frame.Objects[0], Is.TypeOf<DrawableTimeController.Resource>());
            return ReadPosition(frame.Objects[0]);
        }

        var targets = SlippableMedia.Collect(element, decoders: _decoders);
        MediaTime clamped = SlippableMedia.ClampSharedDelta(targets, Seconds(1));
        MediaTime? maximumDuration = SlippableMedia.CreateResizeConstraints(element, decoders: _decoders).GetMaximumDuration();
        double beforeShiftedStart = ReadFlowPosition(0.25);

        Assert.Multiple(() =>
        {
            Assert.That(controller.Target.Value, Is.Null);
            Assert.That(targets, Has.Count.EqualTo(1), "The consumed video must not also be collected without its controller.");
            Assert.That(ReadFlowPosition(0), Is.EqualTo(0.5).Within(0.000001));
            Assert.That(beforeShiftedStart, Is.EqualTo(1).Within(0.000001));
            Assert.That(clamped.ToSeconds(), Is.EqualTo(0.25).Within(0.000001));
            Assert.That(maximumDuration?.ToSeconds(), Is.EqualTo(2.25).Within(0.000001));
        });

        bool applied = _slip.Slip(_harness.Scene, [element], Seconds(1));

        Assert.Multiple(() =>
        {
            Assert.That(applied, Is.True);
            Assert.That(video.OffsetPosition.Value.ToSeconds(), Is.EqualTo(0.5).Within(0.000001));
            Assert.That(ReadFlowPosition(0), Is.EqualTo(beforeShiftedStart).Within(0.000001));
            Assert.That(ReadFlowPosition(1.5), Is.EqualTo(4).Within(0.000001));
        });
    }

    [Test]
    public void Slip_ControllerAfterFlowGroup_AdvancesBothConsumedVideosAtControllerSpeed()
    {
        var first = CreateVideo(10);
        var second = CreateVideo(10);
        Element element = AddElement(5, 2, first);
        var group = new DrawableGroup();
        var controller = new DrawableTimeController { Speed = { Value = 200 } };
        element.Objects.Add(second);
        element.Objects.Add(group);
        element.Objects.Add(controller);
        int before = _harness.History.UndoCount;

        // The empty group consumes both preceding videos from flow. The following
        // controller retimes that entire group, so neither video keeps a 100% clock.
        var targets = SlippableMedia.Collect(element, decoders: _decoders);
        bool applied = _slip.Slip(_harness.Scene, [element], Seconds(1));

        Assert.Multiple(() =>
        {
            Assert.That(applied, Is.True);
            Assert.That(group.Children, Is.Empty);
            Assert.That(controller.Target.Value, Is.Null);
            Assert.That(targets, Has.Count.EqualTo(2));
            Assert.That(targets.Select(target => target.Offset),
                Is.EquivalentTo(new[] { first.OffsetPosition, second.OffsetPosition }));
            Assert.That(first.OffsetPosition.Value, Is.EqualTo(Seconds(2)));
            Assert.That(second.OffsetPosition.Value, Is.EqualTo(Seconds(2)));
            Assert.That(element.Start.Value, Is.EqualTo(Seconds(5)));
            Assert.That(element.Length.Value, Is.EqualTo(Seconds(2)));
            Assert.That(_harness.History.UndoCount, Is.EqualTo(before + 1));
        });
    }

    [Test]
    public void Slip_DisabledFlowController_ClampsToTheUnmodifiedVideoClock()
    {
        var video = CreateVideo(4);
        Element element = AddElement(5, 2, video);
        var controller = new DrawableTimeController
        {
            IsEnabled = { Value = false },
            Speed = { Value = 50 }
        };
        element.Objects.Add(controller);
        int before = _harness.History.UndoCount;
        var targets = SlippableMedia.Collect(element, decoders: _decoders);
        MediaTime clamped = SlippableMedia.ClampSharedDelta(targets, Seconds(5));

        bool applied = _slip.Slip(_harness.Scene, [element], Seconds(5));

        using var compositor = CreateCompositor(_harness.Scene);
        CompositionFrame frame = compositor.EvaluateGraphics(Seconds(6.5));
        Assert.That(frame.Objects, Has.Length.EqualTo(1));

        Assert.Multiple(() =>
        {
            Assert.That(applied, Is.True);
            Assert.That(controller.Target.Value, Is.Null);
            Assert.That(targets, Has.Count.EqualTo(1));
            Assert.That(clamped.ToSeconds(), Is.EqualTo(2).Within(0.000001));
            Assert.That(video.OffsetPosition.Value.ToSeconds(), Is.EqualTo(2).Within(0.000001));
            Assert.That(frame.Objects[0], Is.TypeOf<SourceVideo.Resource>(),
                "Playback skips the disabled controller and renders the video directly.");
            Assert.That(ReadPosition(frame.Objects[0]), Is.EqualTo(3.5).Within(0.000001));
            // The exact out-point is outside scene selection, so evaluate the same video resource path directly.
            Assert.That(ReadPosition(video, 7), Is.EqualTo(4).Within(0.000001),
                "Applying the disabled 50% clock would allow offset 2.5 and request source time 4.5.");
            Assert.That(element.Start.Value, Is.EqualTo(Seconds(5)));
            Assert.That(element.Length.Value, Is.EqualTo(Seconds(2)));
            Assert.That(_harness.History.UndoCount, Is.EqualTo(before + 1));
        });
    }

    [Test]
    public void Slip_LoopingSourceVideo_WrapsThePositionWithTheOffset()
    {
        var video = CreateVideo(5);
        video.IsLoop.Value = true;
        var controller = CreateController(video, offsetSeconds: 6);
        Element element = AddElement(5, 1, controller);

        // SourceVideo wraps controller time 6..7 with OffsetPosition added, so no offset leaves the source.
        MediaTime clamped = SlippableMedia.ClampSharedDelta(
            SlippableMedia.Collect(element, decoders: _decoders), Seconds(3.5));

        Assert.Multiple(() =>
        {
            Assert.That(ReadPosition(controller, 5), Is.EqualTo(1).Within(0.000001));
            Assert.That(ReadPosition(controller, 6), Is.EqualTo(2).Within(0.000001));
            Assert.That(clamped.ToSeconds(), Is.EqualTo(3.5).Within(0.000001));
        });

        bool applied = _slip.Slip(_harness.Scene, [element], Seconds(3.5));

        Assert.Multiple(() =>
        {
            Assert.That(applied, Is.True);
            Assert.That(video.OffsetPosition.Value.ToSeconds(), Is.EqualTo(3.5).Within(0.000001));
            Assert.That(ReadPosition(controller, 5), Is.EqualTo(4.5).Within(0.000001));
            Assert.That(ReadPosition(controller, 5.75), Is.EqualTo(0.25).Within(0.000001));
        });
    }

    // A window of a whole cycle plus any offset ran past the source end, so every slip was refused, though the loop
    // reads those positions wrapped into the source (#3835).
    [Test]
    public void Slip_LoopingVideoOfAWholeCycle_AcceptsAPositiveSlip()
    {
        var video = CreateVideo(5, offsetSeconds: 1);
        video.IsLoop.Value = true;
        Element element = AddElement(0, 10, video);

        bool applied = _slip.Slip(_harness.Scene, [element], Seconds(2));

        Assert.Multiple(() =>
        {
            Assert.That(applied, Is.True);
            Assert.That(video.OffsetPosition.Value, Is.EqualTo(Seconds(3)));
            Assert.That(ReadPosition(video, 1), Is.EqualTo(4).Within(0.000001));
            Assert.That(ReadPosition(video, 3), Is.EqualTo(1).Within(0.000001));
        });
    }

    // The search for the furthest slip prunes by source limits; a looping window, which stays in the source at any
    // offset, must not narrow them and stop the slip short of offset zero.
    [Test]
    public void Slip_LoopingVideo_GoesBackAllTheWayToOffsetZero()
    {
        var video = CreateVideo(5, offsetSeconds: 1.2);
        video.IsLoop.Value = true;
        Element element = AddElement(0, 10, video);

        bool applied = _slip.Slip(_harness.Scene, [element], Seconds(-3));

        Assert.Multiple(() =>
        {
            Assert.That(applied, Is.True);
            Assert.That(video.OffsetPosition.Value, Is.EqualTo(MediaTime.Zero));
        });
    }

    // Where the loop flag changes within the window, the looping part stays in the source but the plain part
    // still moves with the offset, so it alone sets how far the search goes.
    [Test]
    public void Slip_VideoThatStartsLoopingMidClip_GoesBackAllTheWayToOffsetZero()
    {
        var video = CreateVideo(5, offsetSeconds: 2);
        var animation = new KeyFrameAnimation<bool>();
        animation.KeyFrames.Add(new KeyFrame<bool> { KeyTime = { Value = MediaTime.Zero }, Value = { Value = false } });
        animation.KeyFrames.Add(new KeyFrame<bool> { KeyTime = { Value = Seconds(2) }, Value = { Value = true } });
        video.IsLoop.SetKeyFrameAnimation(animation);
        Element element = AddElement(0, 4, video);

        bool applied = _slip.Slip(_harness.Scene, [element], Seconds(-3));

        Assert.Multiple(() =>
        {
            Assert.That(applied, Is.True);
            Assert.That(video.OffsetPosition.Value, Is.EqualTo(MediaTime.Zero));
        });
    }

    [Test]
    public void Resize_LoopingVideoWithAnOffset_GrowsPastTheSourceEnd()
    {
        var video = CreateVideo(5, offsetSeconds: 1);
        video.IsLoop.Value = true;
        Element element = AddElement(0, 2, video);

        new ElementResizeService(_harness.History, _testConfiguration.EditorConfig, decoders: _decoders).Resize(_harness.Scene, [new(element, element.Start.Value, Seconds(12), 0)]);

        Assert.Multiple(() =>
        {
            Assert.That(element.Length.Value, Is.EqualTo(Seconds(12)));
            Assert.That(SlippableMedia.CreateResizeConstraints(element, decoders: _decoders).GetMaximumDuration(), Is.Null);
        });
    }

    [TestCase(false)]
    [TestCase(true)]
    public void Slip_LinkedLoopingVideo_TakesTheOtherStreamsBound(bool reverseOrder)
    {
        var video = CreateVideo(5, offsetSeconds: 1);
        video.IsLoop.Value = true;
        Element videoElement = AddElement(5, 1, video);
        Element audioElement = _harness.AddElement(Seconds(5), Seconds(1), zIndex: 1);
        var sound = new SceneSound
        {
            ReferencedScene = { Value = new Scene { Duration = { Value = Seconds(5) } } },
            Speed = { Value = 100 }
        };
        audioElement.Objects.Add(sound);
        Element[] elements = reverseOrder ? [audioElement, videoElement] : [videoElement, audioElement];
        int before = _harness.History.UndoCount;

        // The loop keeps the video in its source at any offset, so the audio's +4s
        // decides, yielding offsets 5 and 4 in either order.
        var targets = elements.SelectMany(element => SlippableMedia.Collect(element, decoders: _decoders)).ToArray();
        MediaTime clamped = SlippableMedia.ClampSharedDelta(targets, Seconds(6));

        bool applied = _slip.Slip(_harness.Scene, elements, Seconds(6));

        Assert.Multiple(() =>
        {
            Assert.That(applied, Is.True);
            Assert.That(clamped.ToSeconds(), Is.EqualTo(4).Within(0.000001));
            Assert.That(video.OffsetPosition.Value.ToSeconds(), Is.EqualTo(5).Within(0.000001));
            Assert.That(sound.OffsetPosition.Value.ToSeconds(), Is.EqualTo(4).Within(0.000001));
            // Offset 5 is one whole cycle of the source, so playback reads from its start.
            foreach (double localSeconds in new[] { 0d, 0.5d, 29d / 30 })
            {
                Assert.That(ReadPosition(video, 5 + localSeconds), Is.EqualTo(localSeconds).Within(0.000001));
            }
            Assert.That(sound.OffsetPosition.Value + audioElement.Length.Value, Is.LessThanOrEqualTo(Seconds(5)));
            foreach (Element element in elements)
            {
                Assert.That(element.Start.Value, Is.EqualTo(Seconds(5)));
                Assert.That(element.Length.Value, Is.EqualTo(Seconds(1)));
            }
            Assert.That(_harness.History.UndoCount, Is.EqualTo(before + 1));
        });
    }

    [TestCase(false)]
    [TestCase(true)]
    public void Slip_ZeroControllerSpeedOrEmptyAnimation_MatchesFrozenPlayback(bool emptyAnimation)
    {
        var video = CreateVideo(6, offsetSeconds: 1);
        var controller = CreateController(video, speed: emptyAnimation ? 200 : 0, offsetSeconds: 0.5);
        if (emptyAnimation)
            controller.Speed.SetKeyFrameAnimation(new KeyFrameAnimation<float>());
        Element element = AddElement(5, 2, controller);
        int before = _harness.History.UndoCount;

        Assert.Multiple(() =>
        {
            Assert.That(ReadPosition(controller, 5), Is.EqualTo(1).Within(0.000001));
            Assert.That(ReadPosition(controller, 6), Is.EqualTo(1).Within(0.000001));
        });

        bool applied = _slip.Slip(_harness.Scene, [element], Seconds(1));

        Assert.Multiple(() =>
        {
            Assert.That(applied, Is.False);
            Assert.That(video.OffsetPosition.Value, Is.EqualTo(Seconds(1)));
            Assert.That(ReadPosition(controller, 5), Is.EqualTo(1).Within(0.000001));
            Assert.That(_harness.History.UndoCount, Is.EqualTo(before));
        });
    }

    [TestCase(false)]
    [TestCase(true)]
    public void Resize_LoopPeriodDependsOnLength_ValidatesDurationBelowSafeMaximum(bool ripple)
    {
        var video = CreateVideo(1);
        Element element = AddElement(5, 1, video);
        element.Objects.Add(new DrawableTimeController
        {
            Speed = { Value = 50 },
            OffsetPosition = { Value = Seconds(4) },
            Loop = { Value = true }
        });
        var constraints = SlippableMedia.CreateResizeConstraints(element, decoders: _decoders);
        var service = new ElementResizeService(_harness.History, _testConfiguration.EditorConfig, decoders: _decoders);
        Assert.That(constraints.GetMaximumDuration()?.ToSeconds(), Is.EqualTo(2).Within(0.000001));
        // At length 1.5 the new loop period requests source 0.5..1.25, even
        // though both the original length 1 and the maximum length 2 are safe.
        MediaTime preview = constraints.ClampLength(Seconds(1.5));
        service.Resize(_harness.Scene, [new ElementResizeRequest(element, element.Start.Value, Seconds(1.5), 0)], ripple);
        Assert.Multiple(() =>
        {
            Assert.That(preview, Is.EqualTo(Seconds(1)));
            Assert.That(element.Length.Value, Is.EqualTo(preview));
            Assert.That(video.OffsetPosition.Value, Is.EqualTo(MediaTime.Zero));
        });

        service.Resize(_harness.Scene, [new ElementResizeRequest(element, element.Start.Value, Seconds(2), 0)], ripple);
        using var compositor = CreateCompositor(_harness.Scene);
        CompositionFrame frame = compositor.EvaluateGraphics(element.Range.End - MediaTime.FromTimeSpan(TimeSpan.FromTicks(1)));
        Assert.Multiple(() =>
        {
            Assert.That(element.Length.Value, Is.EqualTo(Seconds(2)));
            Assert.That(ReadPosition(frame.Objects.Single()), Is.LessThanOrEqualTo(1));
        });
    }

    [TestCase(false, 9.5, 9.5, 1, 0, 10.5, 9.5)]
    [TestCase(true, 9.5, 9.5, 1, 0, 10.5, 9.5)]
    [TestCase(false, -9.5, -4, 4, 15, 0, 11)]
    [TestCase(true, -9.5, -4, 4, 15, 0, 11)]
    public void Slip_LinkedLoopingSource_DoesNotWrapTheOffsetWrite(bool reverseOrder, double requested,
        double expectedDelta, double videoOffset, double audioOffset, double expectedVideo, double expectedAudio)
    {
        var video = CreateVideo(5, offsetSeconds: videoOffset);
        video.IsLoop.Value = true;
        Element videoElement = AddElement(0, 1, video);
        Element audioElement = _harness.AddElement(MediaTime.Zero, Seconds(1), 1);
        var audio = new SceneSound
        {
            ReferencedScene = { Value = new Scene { Duration = { Value = Seconds(30) } } },
            OffsetPosition = { Value = Seconds(audioOffset) }
        };
        audioElement.Objects.Add(audio);
        Element[] elements = reverseOrder ? [audioElement, videoElement] : [videoElement, audioElement];

        Assert.That(_slip.Slip(_harness.Scene, elements, Seconds(requested)), Is.True);
        Assert.Multiple(() =>
        {
            Assert.That(video.OffsetPosition.Value, Is.EqualTo(Seconds(expectedVideo)));
            Assert.That(audio.OffsetPosition.Value, Is.EqualTo(Seconds(expectedAudio)));
            Assert.That(audio.OffsetPosition.Value - Seconds(audioOffset), Is.EqualTo(Seconds(expectedDelta)));
        });
    }

    [TestCase(false)]
    [TestCase(true)]
    public void Trim_SharedFronts_GrowThePresentedOwnersClockTogether(bool slide)
    {
        var video = CreateVideo(5, offsetSeconds: 1);
        Element frontA = AddElement(0, 2, video);
        Element frontB = _harness.AddElement(MediaTime.Zero, Seconds(2), 1);
        var controller = CreateController(video);
        controller.Reverse.Value = true;
        frontB.Objects.Add(controller);
        Element? middleA = slide ? _harness.AddElement(Seconds(2), Seconds(1), 0) : null;
        Element? middleB = slide ? _harness.AddElement(Seconds(2), Seconds(1), 1) : null;
        Element backA = _harness.AddElement(Seconds(slide ? 3 : 2), Seconds(4), 0);
        Element backB = _harness.AddElement(Seconds(slide ? 3 : 2), Seconds(4), 1);
        var resize = new ElementResizeService(_harness.History, _testConfiguration.EditorConfig, decoders: _decoders);

        bool applied = slide
            ? resize.Slide(_harness.Scene,
                [new(frontA, [middleA!], backA), new(frontB, [middleB!], backB)], Seconds(1))
            : resize.Roll(_harness.Scene, [new(frontA, backA), new(frontB, backB)], Seconds(1));

        Assert.Multiple(() =>
        {
            Assert.That(applied, Is.True);
            Assert.That(frontA.Length.Value, Is.EqualTo(Seconds(3)));
            Assert.That(frontB.Length.Value, Is.EqualTo(Seconds(3)));
            Assert.That(ReadPosition(controller, 0), Is.EqualTo(4));
            Assert.That(video.OffsetPosition.Value, Is.EqualTo(Seconds(1)));
        });
    }

    [TestCase(100f, 5d)]
    [TestCase(200f, 2.5d)]
    [TestCase(0f, 5d)]
    public void OriginalDuration_LoopingVideo_OffersOneCycleOrFrozenSourceLength(float speed, double expected)
    {
        var video = CreateVideo(5, speed);
        video.IsLoop.Value = true;
        Element element = AddElement(0, 1, video);

        Assert.Multiple(() =>
        {
            Assert.That(SlippableMedia.CreateResizeConstraints(element, decoders: _decoders).GetMaximumDuration(), Is.Null);
            Assert.That(SlippableMedia.HasOriginalDuration(element, decoders: _decoders), Is.True);
            Assert.That(SlippableMedia.GetOriginalDuration(element, decoders: _decoders), Is.EqualTo(Seconds(expected)));
        });
    }

    // A slip can leave a looping video's offset past one cycle. Counted without the loop, it still starts where the
    // loop reads that offset, so the clip's original duration never comes out as zero.
    [TestCase(1d, 4d, false)]
    [TestCase(5d, 5d, false)]
    [TestCase(7d, 3d, false)]
    [TestCase(7d, 3d, true)]
    public void OriginalDuration_LoopingVideo_CountsFromWhereTheLoopReadsTheOffset(double offset, double expected, bool animated)
    {
        var video = CreateVideo(5, offsetSeconds: offset);
        if (animated)
        {
            var animation = new KeyFrameAnimation<bool>();
            animation.KeyFrames.Add(new KeyFrame<bool> { KeyTime = { Value = MediaTime.Zero }, Value = { Value = true } });
            video.IsLoop.SetKeyFrameAnimation(animation);
        }
        else
        {
            video.IsLoop.Value = true;
        }
        Element element = AddElement(0, 1, video);

        Assert.That(SlippableMedia.GetOriginalDuration(element, decoders: _decoders), Is.EqualTo(Seconds(expected)));
    }

    // A controller also moves where the loop starts reading: (6 + 7) % 5 = 3, which leaves 2s of the source.
    [Test]
    public void OriginalDuration_LoopingVideoUnderAController_CountsFromWhereTheLoopStarts()
    {
        var video = CreateVideo(5, offsetSeconds: 7);
        video.IsLoop.Value = true;
        var controller = CreateController(video, offsetSeconds: 6);
        Element element = AddElement(0, 1, controller);

        Assert.That(SlippableMedia.GetOriginalDuration(element, decoders: _decoders), Is.EqualTo(Seconds(2)));
    }

    [Test]
    public void OfflineVideo_DoesNotPinTheClipToItsUnknownDuration()
    {
        var video = new SourceVideo
        {
            Source =
            {
                Value = VideoSource.Open(Path.Combine(
                    Path.GetTempPath(), $"beutl-offline-{Guid.NewGuid():N}.mp4"))
            }
        };
        Element element = _harness.AddElement(MediaTime.Zero, Seconds(5));
        element.Objects.Add(video);

        Assert.Multiple(() =>
        {
            Assert.That(SlippableMedia.Collect(element, decoders: _decoders).Single().Total, Is.Null,
                "an offline source must not report a zero total duration");
            Assert.That(SlippableMedia.CreateResizeConstraints(element, decoders: _decoders).GetMaximumDuration(), Is.Null);
            Assert.That(SlippableMedia.CreateResizeConstraints(element, decoders: _decoders).ClampLength(Seconds(8)),
                Is.EqualTo(Seconds(8)));
            Assert.That(SlippableMedia.GetOriginalDuration(element, decoders: _decoders), Is.Null);
        });
    }

    [Test]
    public void Resize_RippleBarrier_RevalidatesTheFinalLoopPeriod()
    {
        var video = CreateVideo(1);
        Element element = AddElement(5, 1, video);
        element.Objects.Add(new DrawableTimeController
        {
            Speed = { Value = 50 },
            OffsetPosition = { Value = Seconds(4) },
            Loop = { Value = true }
        });
        Element locked = _harness.AddElement(Seconds(6.5), Seconds(1));
        locked.IsLocked.Value = true;
        var service = new ElementResizeService(_harness.History, _testConfiguration.EditorConfig, decoders: _decoders);
        service.Resize(_harness.Scene, [new(element, element.Start.Value, Seconds(2), 0)], ripple: true);

        Assert.Multiple(() =>
        {
            Assert.That(element.Length.Value, Is.EqualTo(Seconds(1)));
            Assert.That(locked.Start.Value, Is.EqualTo(Seconds(6.5)));
            Assert.That(element.Range.End, Is.LessThanOrEqualTo(locked.Start.Value));
        });
    }

    [Test]
    public void Resize_AnimatedLoopFalse_DoesNotUseTheStoredTrueValue()
    {
        var video = CreateVideo(5);
        video.IsLoop.Value = true;
        var animation = new KeyFrameAnimation<bool>();
        animation.KeyFrames.Add(new KeyFrame<bool> { KeyTime = { Value = MediaTime.Zero }, Value = { Value = false } });
        video.IsLoop.SetKeyFrameAnimation(animation);
        Element element = AddElement(0, 2, video);

        new ElementResizeService(_harness.History, _testConfiguration.EditorConfig, decoders: _decoders).Resize(_harness.Scene, [new(element, element.Start.Value, Seconds(10), 0)]);

        Assert.That(element.Length.Value, Is.EqualTo(Seconds(5)));
    }

    [Test]
    public void Slip_OvershootingSpeed_RejectsUnprovenMonotonicBounds()
    {
        var video = CreateVideo(1);
        var animation = new KeyFrameAnimation<float>();
        animation.KeyFrames.Add(new KeyFrame<float> { KeyTime = { Value = MediaTime.Zero }, Value = { Value = 20 } });
        animation.KeyFrames.Add(new KeyFrame<float> { KeyTime = { Value = Seconds(1) }, Value = { Value = 120 }, Easing = { Value = new BackEaseIn() } });
        video.Speed.SetKeyFrameAnimation(animation);
        Element element = AddElement(0, 1, video);
        int before = _harness.History.UndoCount;

        Assert.That(_slip.Slip(_harness.Scene, [element], Seconds(1)), Is.False);
        Assert.That(video.OffsetPosition.Value, Is.EqualTo(MediaTime.Zero));
        Assert.That(_harness.History.UndoCount, Is.EqualTo(before));
    }

    [Test]
    public void MaximumDuration_LaterLoopPhase_IsNotCappedByTheFirstFailure()
    {
        var video = CreateVideo(1);
        Element element = AddElement(0, 1, video);
        element.Objects.Add(new DrawableTimeController
        {
            Speed = { Value = 50 },
            OffsetPosition = { Value = Seconds(10) },
            Loop = { Value = true }
        });
        MediaTime? maximum = SlippableMedia.CreateResizeConstraints(element, decoders: _decoders).GetMaximumDuration();
        Assert.That(maximum?.ToSeconds(), Is.GreaterThanOrEqualTo(1.6));
        Assert.That(SlippableMedia.CreateResizeConstraints(element, decoders: _decoders).ClampLength(Seconds(1.6)), Is.EqualTo(Seconds(1.6)));
    }

    [TestCase("resize")]
    [TestCase("roll")]
    [TestCase("slide")]
    public void Trim_NearestLaterLoopLength_IsPreserved(string mode)
    {
        var video = CreateVideo(1);
        Element front = AddElement(0, 1, video);
        front.Objects.Add(new DrawableTimeController
        {
            Speed = { Value = 50 },
            OffsetPosition = { Value = Seconds(4) },
            Loop = { Value = true }
        });
        var service = new ElementResizeService(_harness.History, _testConfiguration.EditorConfig, decoders: _decoders);
        if (mode == "resize")
            service.Resize(_harness.Scene, [new(front, front.Start.Value, Seconds(2.8), 0)]);
        else if (mode == "roll")
        {
            Element back = _harness.AddElement(Seconds(1), Seconds(4));
            Assert.That(service.Roll(_harness.Scene, [new(front, back)], Seconds(1.8)), Is.True);
        }
        else
        {
            Element middle = _harness.AddElement(Seconds(1), Seconds(1));
            Element back = _harness.AddElement(Seconds(2), Seconds(4));
            Assert.That(service.Slide(_harness.Scene, [new(front, [middle], back)], Seconds(1.8)), Is.True);
        }
        Assert.That(front.Length.Value, Is.EqualTo(Seconds(2)));
    }

    [TestCase(false)]
    [TestCase(true)]
    public void Resize_LoopKeyBeyondWindow_DoesNotLimitCurrentLoop(bool globalClock)
    {
        var video = CreateVideo(1);
        var animation = new KeyFrameAnimation<bool> { UseGlobalClock = { Value = globalClock } };
