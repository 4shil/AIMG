using Beutl.Animation;
using Beutl.Audio;
using Beutl.Composition;
using Beutl.Editor;
using Beutl.Editor.Services;
using Beutl.Engine;
using Beutl.Engine.Expressions;
using Beutl.Graphics;
using Beutl.Graphics3D;
using Beutl.Media;
using Beutl.Media.Decoding;
using Beutl.Media.Source;
using Beutl.ProjectSystem;
using Beutl.UnitTests.Engine.Graphics.Rendering;
using Beutl.UnitTests.TestInfrastructure;
using static Beutl.UnitTests.TestInfrastructure.TrimTestMedia;

namespace Beutl.UnitTests.Editor.Services;

[TestFixture]
public class ElementSlipServiceTests
{
    private readonly DecoderRegistry _decoders = TestMediaHelper.CreateRegistry();

    private SceneHistoryHarness _harness = null!;
    private Scene _scene = null!;
    private HistoryManager _history = null!;
    private ElementSlipService _service = null!;

    [SetUp]
    public void Setup()
    {
        _harness = new SceneHistoryHarness("beutl_slip", start: MediaTime.Zero, duration: MediaTime.FromSeconds(30));
        _scene = _harness.Scene;
        _history = _harness.History;
        _service = new ElementSlipService(_history, decoders: _decoders);
    }

    [TearDown]
    public void TearDown()
    {
        _harness.Dispose();
    }

    private Element AddElement(MediaTime start, MediaTime length, int zIndex = 0)
        => _harness.AddElement(start, length, zIndex);

    // Adds the SourceVideo, SourceSound or SceneSound that mediaType names without a source, so its length is unknown.
    private static IProperty<MediaTime> AddMediaWithoutSource(Element element, string mediaType)
    {
        if (mediaType == nameof(SourceVideo))
        {
            var video = new SourceVideo();
            element.Objects.Add(video);
            return video.OffsetPosition;
        }

        Sound sound = mediaType == nameof(SourceSound) ? new SourceSound() : new SceneSound();
        element.Objects.Add(sound);
        return sound.OffsetPosition;
    }

    [Test]
    public void Constructor_NullHistoryManager_Throws()
    {
        Assert.Throws<ArgumentNullException>(() => new ElementSlipService(null!, decoders: _decoders));
    }

    [Test]
    public void Slip_NullScene_Throws()
    {
        Element element = AddElement(MediaTime.FromSeconds(1), MediaTime.FromSeconds(2));
        Assert.Throws<ArgumentNullException>(() => _service.Slip(null!, [element], MediaTime.FromSeconds(1)));
    }

    [Test]
    public void Slip_NullElements_Throws()
    {
        Assert.Throws<ArgumentNullException>(() => _service.Slip(_scene, null!, MediaTime.FromSeconds(1)));
    }

    [Test]
    public void Slip_ElementsContainingNull_Throws()
    {
        Element element = AddElement(MediaTime.FromSeconds(1), MediaTime.FromSeconds(2));
        Assert.Throws<ArgumentNullException>(() => _service.Slip(_scene, [element, null!], MediaTime.FromSeconds(1)));
    }

    [Test]
    public void Slip_LockedElement_NoCommit()
    {
        Element element = AddElement(MediaTime.FromSeconds(1), MediaTime.FromSeconds(2));
        element.Objects.Add(new SourceVideo());
        element.IsLocked.Value = true;
        int before = _history.UndoCount;

        bool applied = _service.Slip(_scene, [element], MediaTime.FromSeconds(1));

        Assert.Multiple(() =>
        {
            Assert.That(applied, Is.False);
            Assert.That(_history.UndoCount, Is.EqualTo(before));
        });
    }

    [Test]
    public void Slip_LockedLayer_NoCommit()
    {
        Element element = AddElement(MediaTime.FromSeconds(1), MediaTime.FromSeconds(2), zIndex: 3);
        element.Objects.Add(new SourceVideo());
        _scene.Layers.Add(new TimelineLayer { ZIndex = { Value = 3 }, IsLocked = { Value = true } });
        int before = _history.UndoCount;

        bool applied = _service.Slip(_scene, [element], MediaTime.FromSeconds(1));

        Assert.Multiple(() =>
        {
            Assert.That(applied, Is.False);
            Assert.That(_history.UndoCount, Is.EqualTo(before));
        });
    }

    [Test]
    public void Slip_ElementNotInScene_NoCommit()
    {
        var element = new Element { Start = { Value = MediaTime.FromSeconds(1) }, Length = { Value = MediaTime.FromSeconds(2) } };
        element.Objects.Add(new SourceVideo());
        int before = _history.UndoCount;

        bool applied = _service.Slip(_scene, [element], MediaTime.FromSeconds(1));

        Assert.Multiple(() =>
        {
            Assert.That(applied, Is.False);
            Assert.That(_history.UndoCount, Is.EqualTo(before));
        });
    }

    [Test]
    public void Slip_ZeroDelta_NoCommit()
    {
        Element element = AddElement(MediaTime.FromSeconds(1), MediaTime.FromSeconds(2));
        element.Objects.Add(new SourceVideo());
        int before = _history.UndoCount;

        bool applied = _service.Slip(_scene, [element], MediaTime.Zero);

        Assert.Multiple(() =>
        {
            Assert.That(applied, Is.False);
            Assert.That(_history.UndoCount, Is.EqualTo(before));
        });
    }

    [Test]
    public void Slip_NoSplittableMedia_NoCommit()
    {
        Element element = AddElement(MediaTime.FromSeconds(1), MediaTime.FromSeconds(2));
        int before = _history.UndoCount;

        bool applied = _service.Slip(_scene, [element], MediaTime.FromSeconds(1));

        Assert.Multiple(() =>
        {
            Assert.That(applied, Is.False);
            Assert.That(_history.UndoCount, Is.EqualTo(before));
        });
    }

    [TestCase(nameof(SourceVideo), 1.0)]
    [TestCase(nameof(SourceSound), 0.5)]
    [TestCase(nameof(SceneSound), 1.0)]
    public void Slip_MediaWithoutSource_ShiftsOffsetPositionAndCommits(string mediaType, double delta)
    {
        Element element = AddElement(MediaTime.FromSeconds(1), MediaTime.FromSeconds(2));
        IProperty<MediaTime> offset = AddMediaWithoutSource(element, mediaType);
        int before = _history.UndoCount;

        bool applied = _service.Slip(_scene, [element], MediaTime.FromSeconds(delta));

        Assert.Multiple(() =>
        {
            Assert.That(applied, Is.True);
            Assert.That(offset.Value, Is.EqualTo(MediaTime.FromSeconds(delta)));
            Assert.That(element.Start.Value, Is.EqualTo(MediaTime.FromSeconds(1)));
            Assert.That(element.Length.Value, Is.EqualTo(MediaTime.FromSeconds(2)));
            Assert.That(_history.UndoCount, Is.EqualTo(before + 1));
        });
    }

    [TestCase(nameof(SourceVideo))]
    [TestCase(nameof(SourceSound))]
    [TestCase(nameof(SceneSound))]
    public void Slip_ClampsToUsableSourceDuration(string mediaType)
    {
        // A 3s source with a 2s clip leaves 1s of headroom.
        Element element = AddElement(MediaTime.FromSeconds(1), MediaTime.FromSeconds(2));
        var media = AddMedia(element, mediaType, 100, durationSeconds: 3);

        bool applied = _service.Slip(_scene, [element], MediaTime.FromSeconds(5));

        Assert.Multiple(() =>
        {
            Assert.That(applied, Is.True);
            Assert.That(media.Offset.Value, Is.EqualTo(MediaTime.FromSeconds(1)));
        });
    }

    [TestCase(2, 1, false)]
    [TestCase(3, 1, false)]
    [TestCase(2, -1, true)]
    [TestCase(3, -1, true)]
    public void Slip_ExhaustedVideo_PreservesKnownSourceBounds(int offset, int delta, bool expectedApplied)
    {
        Element element = AddElement(MediaTime.Zero, MediaTime.FromSeconds(1));
        var source = CreateVideoSource(2);
        var video = new SourceVideo
        {
            Source = { Value = source },
            OffsetPosition = { Value = MediaTime.FromSeconds(offset) }
        };
        element.Objects.Add(video);
        int before = _history.UndoCount;
        Assert.That(video.TryGetOriginalDuration(out _, decoders: _decoders), Is.False);

        bool applied = _service.Slip(_scene, [element], MediaTime.FromSeconds(delta));

        Assert.Multiple(() =>
        {
            Assert.That(applied, Is.EqualTo(expectedApplied));
            Assert.That(video.OffsetPosition.Value,
                Is.EqualTo(MediaTime.FromSeconds(expectedApplied ? offset + delta : offset)));
            Assert.That(_history.UndoCount, Is.EqualTo(before + (expectedApplied ? 1 : 0)));
        });
    }

    [Test]
    public void Slip_SubFrameSourceTail_ClampsToWholeSourceFlicks()
    {
        // At half speed an odd length of flicks uses a source span that ends half a flick past a whole one.
        Element element = AddElement(MediaTime.Zero, new MediaTime(23_519_977));
        var source = new SoundSource();
        source.ReadFrom(new Uri(TestMediaHelper.CreateTestAudioFile(durationSeconds: 0.05)));
        var sound = new SourceSound { Source = { Value = source }, Speed = { Value = 50 } };
        var linked = new SourceSound();
        element.Objects.Add(sound);
        element.Objects.Add(linked);

        bool applied = _service.Slip(_scene, [element], MediaTime.FromSeconds(1));

        Assert.Multiple(() =>
        {
            Assert.That(applied, Is.True);
            Assert.That(sound.OffsetPosition.Value, Is.EqualTo(new MediaTime(23_520_011)));
            Assert.That(linked.OffsetPosition.Value, Is.EqualTo(new MediaTime(47_040_022)));
        });
    }

    [Test]
    public void Slip_FallbackSound_NoCommit()
    {
        Element element = AddElement(MediaTime.FromSeconds(1), MediaTime.FromSeconds(2));
        element.Objects.Add(new FallbackSound());
        int before = _history.UndoCount;

        bool applied = _service.Slip(_scene, [element], MediaTime.FromSeconds(1));

        Assert.Multiple(() =>
        {
            Assert.That(applied, Is.False);
            Assert.That(_history.UndoCount, Is.EqualTo(before));
        });
    }

    [Test]
    public void Slip_SoundGroup_ShiftsSourceChildrenAndCommitsOnce()
    {
        Element element = AddElement(MediaTime.FromSeconds(1), MediaTime.FromSeconds(2));
        var source = new SourceSound();
        var group = new SoundGroup();
        group.Children.Add(source);
        element.Objects.Add(group);
        int before = _history.UndoCount;

        bool applied = _service.Slip(_scene, [element], MediaTime.FromSeconds(0.5));

        Assert.Multiple(() =>
        {
            Assert.That(applied, Is.True);
            Assert.That(source.OffsetPosition.Value, Is.EqualTo(MediaTime.FromSeconds(0.5)));
            Assert.That(group.OffsetPosition.Value, Is.EqualTo(MediaTime.Zero));
            Assert.That(_history.UndoCount, Is.EqualTo(before + 1));
        });
    }

    [Test]
    public void Slip_MultipleMedia_ShiftsAllAndCommitsOnce()
    {
        Element element = AddElement(MediaTime.FromSeconds(1), MediaTime.FromSeconds(2));
        var video = new SourceVideo();
        var sound = new SourceSound();
        element.Objects.Add(video);
        element.Objects.Add(sound);
        int before = _history.UndoCount;

        bool applied = _service.Slip(_scene, [element], MediaTime.FromSeconds(2));

        Assert.Multiple(() =>
        {
            Assert.That(applied, Is.True);
            Assert.That(video.OffsetPosition.Value, Is.EqualTo(MediaTime.FromSeconds(2)));
            Assert.That(sound.OffsetPosition.Value, Is.EqualTo(MediaTime.FromSeconds(2)));
            Assert.That(_history.UndoCount, Is.EqualTo(before + 1));
        });
    }

    [Test]
    public void Slip_NegativeDelta_ShiftsBackward()
    {
        Element element = AddElement(MediaTime.FromSeconds(1), MediaTime.FromSeconds(2));
        var video = new SourceVideo();
        video.OffsetPosition.Value = MediaTime.FromSeconds(3);
        element.Objects.Add(video);

        _service.Slip(_scene, [element], MediaTime.FromSeconds(-1));

        Assert.That(video.OffsetPosition.Value, Is.EqualTo(MediaTime.FromSeconds(2)));
    }

    [Test]
    public void Slip_NegativeDeltaAtZero_NoCommit()
    {
        Element element = AddElement(MediaTime.FromSeconds(1), MediaTime.FromSeconds(2));
        var video = new SourceVideo();
        element.Objects.Add(video);
        int before = _history.UndoCount;

        bool applied = _service.Slip(_scene, [element], MediaTime.FromSeconds(-1));

        Assert.Multiple(() =>
        {
            Assert.That(applied, Is.False);
            Assert.That(video.OffsetPosition.Value, Is.EqualTo(MediaTime.Zero));
            Assert.That(_history.UndoCount, Is.EqualTo(before));
        });
    }

    [Test]
    public void Slip_NegativeDeltaPastZero_ClampsAndCommitsOnce()
    {
        Element element = AddElement(MediaTime.FromSeconds(1), MediaTime.FromSeconds(2));
        var video = new SourceVideo();
        video.OffsetPosition.Value = MediaTime.FromSeconds(0.5);
        element.Objects.Add(video);
        int before = _history.UndoCount;

        bool applied = _service.Slip(_scene, [element], MediaTime.FromSeconds(-1));

        Assert.Multiple(() =>
        {
            Assert.That(applied, Is.True);
            Assert.That(video.OffsetPosition.Value, Is.EqualTo(MediaTime.Zero));
            Assert.That(_history.UndoCount, Is.EqualTo(before + 1));
        });
    }

    [Test]
    public void Slip_UndoRestoresOffsetPosition()
    {
        Element element = AddElement(MediaTime.FromSeconds(1), MediaTime.FromSeconds(2));
        var video = new SourceVideo();
        element.Objects.Add(video);
        _service.Slip(_scene, [element], MediaTime.FromSeconds(1));
        Assert.That(video.OffsetPosition.Value, Is.EqualTo(MediaTime.FromSeconds(1)));

        _history.Undo();

        Assert.That(video.OffsetPosition.Value, Is.EqualTo(MediaTime.Zero));
    }

    [Test]
    public void Slip_LinkedStreamsWithDifferentBounds_ShiftsAllByTheTighterDelta()
    {
        // Video source allows a 1s offset (3s source - 2s element); audio source allows 3s
        // (5s - 2s). A +5s request must land both at the tighter 1s so the streams stay in sync.
        Element element = AddElement(MediaTime.FromSeconds(1), MediaTime.FromSeconds(2));
        var videoSource = CreateVideoSource(3);
        var video = new SourceVideo { Source = { Value = videoSource } };
        var soundSource = new SoundSource();
        soundSource.ReadFrom(new Uri(TestMediaHelper.CreateTestAudioFile(durationSeconds: 5)));
        var sound = new SourceSound { Source = { Value = soundSource } };
        element.Objects.Add(video);
        element.Objects.Add(sound);

        bool applied = _service.Slip(_scene, [element], MediaTime.FromSeconds(5));

        Assert.Multiple(() =>
        {
            Assert.That(applied, Is.True);
            Assert.That(video.OffsetPosition.Value, Is.EqualTo(MediaTime.FromSeconds(1)));
            Assert.That(sound.OffsetPosition.Value, Is.EqualTo(MediaTime.FromSeconds(1)));
        });
    }

    [TestCase(nameof(DrawableGroup))]
    [TestCase(nameof(DrawablePresenter))]
    [TestCase(nameof(DrawableTimeController))]
    public void Slip_VideoNestedInContainer_ShiftsOffsetPositionAndCommits(string container)
    {
        Element element = AddElement(MediaTime.FromSeconds(1), MediaTime.FromSeconds(2));
        var video = new SourceVideo();
        Drawable holder;
        switch (container)
        {
            case nameof(DrawableGroup):
                var group = new DrawableGroup();
                group.Children.Add(video);
                holder = group;
                break;
            case nameof(DrawablePresenter):
                AddElement(element.Start.Value, element.Length.Value).Objects.Add(new DrawableGroup { Children = { video } });
                holder = new DrawablePresenter { Target = { Value = video } };
                break;
            default:
                AddElement(element.Start.Value, element.Length.Value).Objects.Add(new DrawableGroup { Children = { video } });
                holder = new DrawableTimeController { Target = { Value = video } };
                break;
        }

        element.Objects.Add(holder);
        _history.Commit();
        int before = _history.UndoCount;

        bool applied = _service.Slip(_scene, [element], MediaTime.FromSeconds(1));

        Assert.Multiple(() =>
        {
            Assert.That(applied, Is.True);
            Assert.That(video.OffsetPosition.Value, Is.EqualTo(MediaTime.FromSeconds(1)));
            Assert.That(_history.UndoCount, Is.EqualTo(before + 1));
        });
    }

    [TestCase(nameof(DrawableObject3D))]
    [TestCase(nameof(Scene3D))]
    [TestCase(nameof(Group3D))]
    [TestCase(nameof(Extrusion3D))]
    public void Slip_VideoOn3DCard_ShiftsOffsetPositionAndCommits(string outermost)
    {
        Element element = AddElement(MediaTime.FromSeconds(1), MediaTime.FromSeconds(2));
        SourceVideo video = CreateVideo(durationSeconds: 5);
        var card = new DrawableObject3D();
        if (outermost != nameof(Extrusion3D)) card.Children.Add(video);
        element.Objects.Add(outermost switch
        {
            nameof(DrawableObject3D) => card,
            nameof(Scene3D) => new Scene3D { Objects = { card } },
            nameof(Extrusion3D) => new Scene3D { Objects = { new Extrusion3D { Children = { new DrawableGroup { Children = { video } } } } } },
            _ => new Scene3D { Objects = { new Group3D { Children = { card } } } },
        });
        _history.Commit();
        int before = _history.UndoCount;
        MediaTime? longest = SlippableMedia.GetOriginalDuration(element, _decoders);

        bool applied = _service.Slip(_scene, [element], MediaTime.FromSeconds(10));

        Assert.Multiple(() =>
        {
            // The clip starts at 1 s, so it can grow until the 5 s source ends.
            Assert.That(longest, Is.EqualTo(MediaTime.FromSeconds(4)));
            Assert.That(applied, Is.True);
            // A nested video runs on the scene clock, so the clip reaches 3 s of the 5 s source.
            Assert.That(video.OffsetPosition.Value, Is.EqualTo(MediaTime.FromSeconds(2)));
            Assert.That(_history.UndoCount, Is.EqualTo(before + 1));
        });
    }

    [TestCase(false, 100f, 1, 1)]
    [TestCase(false, 100f, 5, 1)]
    [TestCase(true, 100f, 5, 1)]
    [TestCase(false, 50f, 20, 3)]
    [TestCase(true, 50f, 20, 3)]
    public void Slip_NestedVideo_ClampsToRenderedParentWindow(bool presenter, float speed, double delta, double expectedOffset)
    {
        Element element = AddElement(MediaTime.Zero, MediaTime.FromSeconds(4));
        var source = CreateVideoSource(5);
        var video = new SourceVideo
        {
            Source = { Value = source },
            Speed = { Value = speed },
            IsTimeAnchor = { Value = true },
            TimeRange = { Value = TimeRange.FromSeconds(2) }
        };
        Drawable container;
        if (presenter)
        {
            AddElement(element.Start.Value, element.Length.Value).Objects.Add(new DrawableGroup { Children = { video } });
            container = new DrawablePresenter { Target = { Value = video } };
        }
        else
        {
            var group = new DrawableGroup();
            group.Children.Add(video);
            container = group;
        }
        element.Objects.Add(container);
        _history.Commit();
        int before = _history.UndoCount;

        bool applied = _service.Slip(_scene, [element], MediaTime.FromSeconds(delta));
        using var resource = container.ToResource(new CompositionContext(MediaTime.FromSeconds(3.9)) { Decoders = _decoders });
        var sampled = resource switch
        {
            DrawableGroup.Resource group => (SourceVideo.Resource)group.Children.Single(),
            DrawablePresenter.Resource wrapper => (SourceVideo.Resource)wrapper.Target!,
            _ => throw new InvalidOperationException()
        };

        Assert.Multiple(() =>
        {
            Assert.That(applied, Is.True);
            Assert.That(video.OffsetPosition.Value, Is.EqualTo(MediaTime.FromSeconds(expectedOffset)));
            Assert.That(sampled.RequestedPosition + sampled.OffsetPosition, Is.LessThan(MediaTime.FromSeconds(5)));
            Assert.That(video.TimeRange.Value, Is.EqualTo(TimeRange.FromSeconds(2)));
            Assert.That(element.Range, Is.EqualTo(TimeRange.FromSeconds(4)));
            Assert.That(_history.UndoCount, Is.EqualTo(before + 1));
        });

        _history.Undo();
        Assert.That(video.OffsetPosition.Value, Is.EqualTo(MediaTime.Zero));
        _history.Redo();
        Assert.That(video.OffsetPosition.Value, Is.EqualTo(MediaTime.FromSeconds(expectedOffset)));
    }

    [TestCase(100f, 1, 1)]
    [TestCase(100f, 5, 3)]
    [TestCase(50f, 20, 4)]
    [TestCase(200f, 20, 1)]
    public void Slip_NestedSound_ClampsToOwnVisibleDuration(float speed, double delta, double expectedOffset)
    {
        Element element = AddElement(MediaTime.Zero, MediaTime.FromSeconds(10));
        var source = new SoundSource();
        source.ReadFrom(new Uri(TestMediaHelper.CreateTestAudioFile(durationSeconds: 5)));
        var sound = new SourceSound
        {
            Source = { Value = source },
            Speed = { Value = speed },
            IsTimeAnchor = { Value = true },
            TimeRange = { Value = TimeRange.FromSeconds(2, 2) }
        };
        var group = new SoundGroup();
        group.Children.Add(sound);
        element.Objects.Add(group);

        bool applied = _service.Slip(_scene, [element], MediaTime.FromSeconds(delta));

        Assert.Multiple(() =>
        {
            Assert.That(applied, Is.True);
            Assert.That(sound.OffsetPosition.Value, Is.EqualTo(MediaTime.FromSeconds(expectedOffset)));
            Assert.That(sound.TimeRange.Value, Is.EqualTo(TimeRange.FromSeconds(2, 2)));
            Assert.That(element.Range, Is.EqualTo(TimeRange.FromSeconds(10)));
        });
    }

    [TestCase(50f, 4)]
    [TestCase(100f, 3)]
    [TestCase(200f, 1)]
    public void Slip_NestedSceneSound_ClampsToOwnVisibleDuration(float speed, double expectedOffset)
    {
        Element element = AddElement(MediaTime.Zero, MediaTime.FromSeconds(10));
        var sound = new SceneSound
        {
            ReferencedScene = { Value = new Scene { Duration = { Value = MediaTime.FromSeconds(5) } } },
            Speed = { Value = speed },
            IsTimeAnchor = { Value = true },
            TimeRange = { Value = TimeRange.FromSeconds(2, 2) }
        };
        var group = new SoundGroup();
        group.Children.Add(sound);
        element.Objects.Add(group);

        bool applied = _service.Slip(_scene, [element], MediaTime.FromSeconds(20));

        Assert.Multiple(() =>
        {
            Assert.That(applied, Is.True);
            Assert.That(sound.OffsetPosition.Value, Is.EqualTo(MediaTime.FromSeconds(expectedOffset)));
            Assert.That(sound.TimeRange.Value, Is.EqualTo(TimeRange.FromSeconds(2, 2)));
        });
    }

    [TestCase("video", 0, 0, 10, 3)]
    [TestCase("sound", 0, 0, 10, 3)]
    [TestCase("scene", 0, 0, 10, 3)]
    [TestCase("video", 2, 1, 10, 2)]
    [TestCase("sound", 2, 1, 10, 2)]
    [TestCase("scene", 2, 1, 10, 2)]
    [TestCase("video", 2, 3, 10, 0)]
    [TestCase("video", 0, 3, 10, 1)]
    [TestCase("sound", 2, 3, 10, 4)]
    [TestCase("scene", 2, 3, 10, 4)]
    public void Slip_PartiallyVisibleNestedMedia_ClampsToVisibleSourceEnd(
        string kind, int elementStart, int sourceStart, int sourceLength, int expectedOffset)
    {
        Element element = AddElement(MediaTime.FromSeconds(elementStart), MediaTime.FromSeconds(2));
        EngineObject media;
        IProperty<MediaTime> offset;
        if (kind == "video")
        {
            var source = CreateVideoSource(5);
            var video = new SourceVideo { Source = { Value = source } };
            var group = new DrawableGroup();
            group.Children.Add(video);
            element.Objects.Add(group);
            media = video;
            offset = video.OffsetPosition;
        }
        else
        {
            Sound sound;
            if (kind == "sound")
            {
                var source = new SoundSource();
                source.ReadFrom(new Uri(TestMediaHelper.CreateTestAudioFile(durationSeconds: 5)));
                sound = new SourceSound { Source = { Value = source } };
            }
            else
            {
                sound = new SceneSound
                {
                    ReferencedScene = { Value = new Scene { Duration = { Value = MediaTime.FromSeconds(5) } } }
                };
            }

            var group = new SoundGroup();
            group.Children.Add(sound);
            element.Objects.Add(group);
            media = sound;
            offset = sound.OffsetPosition;
        }

        media.IsTimeAnchor.Value = true;
        media.TimeRange.Value = TimeRange.FromSeconds(sourceStart, sourceLength);

        Assert.That(_service.Slip(_scene, [element], MediaTime.FromSeconds(5)), Is.EqualTo(expectedOffset > 0));
        Assert.That(offset.Value, Is.EqualTo(MediaTime.FromSeconds(expectedOffset)));
        if (media is SourceVideo sampledVideo)
        {
            using var lastFrame = (SourceVideo.Resource)sampledVideo.ToResource(
                new CompositionContext(element.Range.End - MediaTime.FromSeconds(0.1)) { Decoders = _decoders });
            Assert.That(lastFrame.RequestedPosition + lastFrame.OffsetPosition, Is.LessThan(MediaTime.FromSeconds(5)));
            if (element.Range.Start < media.Start && media.Start < element.Range.End)
            {
                using var beforeStart = (SourceVideo.Resource)sampledVideo.ToResource(
                    new CompositionContext(media.Start - MediaTime.FromSeconds(0.1)) { Decoders = _decoders });
                Assert.That(beforeStart.RequestedPosition + beforeStart.OffsetPosition, Is.LessThan(MediaTime.FromSeconds(5)));
            }
        }
    }

    [TestCase(false)]
    [TestCase(true)]
    public void Slip_TimeController_DoesNotRestrictIndependentSound(bool sceneAudio)
    {
        Element element = AddElement(MediaTime.Zero, MediaTime.FromSeconds(10));
        // The unsupported controller rejects the whole edit when video takes part, so this case is audio only.
        element.Objects.Add(new DrawableTimeController
        {
            Target = { Value = new DrawableGroup() },
            Speed = { Value = 50f }
        });
        Sound sound;
        if (sceneAudio)
        {
            sound = new SceneSound
            {
                ReferencedScene = { Value = new Scene { Duration = { Value = MediaTime.FromSeconds(5) } } }
            };
        }
        else
        {
            var soundSource = new SoundSource();
            soundSource.ReadFrom(new Uri(TestMediaHelper.CreateTestAudioFile(durationSeconds: 5)));
            sound = new SourceSound { Source = { Value = soundSource } };
        }
        sound.IsTimeAnchor.Value = true;
        sound.TimeRange.Value = TimeRange.FromSeconds(2);
        var group = new SoundGroup();
        group.Children.Add(sound);
        element.Objects.Add(group);

        Assert.That(_service.Slip(_scene, [element], MediaTime.FromSeconds(3)), Is.True);
        Assert.Multiple(() =>
        {
            Assert.That(sound.OffsetPosition.Value, Is.EqualTo(MediaTime.FromSeconds(3)));
        });
    }

    [TestCase(false, false)]
    [TestCase(true, false)]
    [TestCase(false, true)]
    [TestCase(true, true)]
    public void Slip_ControllerPreservesPlainVideoBoundsInEitherTraversalOrder(bool controllerFirst, bool sharedTarget)
    {
        Element element = AddElement(MediaTime.Zero, MediaTime.FromSeconds(4));
        var source = CreateVideoSource(5);
        var video = new SourceVideo
        {
            Source = { Value = source },
            IsTimeAnchor = { Value = true },
            TimeRange = { Value = TimeRange.FromSeconds(2, 2) }
        };
        var plain = new DrawablePresenter { Target = { Value = video } };
        var controlledVideo = sharedTarget ? video : new SourceVideo
        {
            Source = { Value = source },
            IsTimeAnchor = { Value = true },
            TimeRange = { Value = TimeRange.FromSeconds(2) }
        };
        var controller = new DrawableTimeController
        {
            Target = { Value = controlledVideo },
            Speed = { Value = 100f }
        };
        element.Objects.Add(controllerFirst ? controller : plain);
        element.Objects.Add(controllerFirst ? plain : controller);
        int before = _history.UndoCount;

        bool applied = _service.Slip(_scene, [element], MediaTime.FromSeconds(1));
        using var resource = (DrawablePresenter.Resource)plain.ToResource(
            new CompositionContext(MediaTime.FromSeconds(1.9)) { Decoders = _decoders });
        var sampled = (SourceVideo.Resource)resource.Target!;

        Assert.Multiple(() =>
        {
            Assert.That(applied, Is.False);
            Assert.That(video.OffsetPosition.Value, Is.EqualTo(MediaTime.Zero));
            Assert.That(controlledVideo.OffsetPosition.Value, Is.EqualTo(MediaTime.Zero));
            Assert.That(sampled.RequestedPosition + sampled.OffsetPosition, Is.LessThan(MediaTime.FromSeconds(5)));
            Assert.That(_history.UndoCount, Is.EqualTo(before));
        });
    }

    [TestCase(false)]
    [TestCase(true)]
    public void Slip_IdentityControllerOnlyTarget_UsesControllerWindowThroughNestedPresenter(bool nestedPresenter)
    {
        Element element = AddElement(MediaTime.Zero, MediaTime.FromSeconds(4));
        var source = CreateVideoSource(5);
        var video = new SourceVideo
        {
            Source = { Value = source },
            IsTimeAnchor = { Value = true },
