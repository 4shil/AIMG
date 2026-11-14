using Beutl.Audio;
using Beutl.Audio.Composing;
using Beutl.Audio.Graph;
using Beutl.Composition;
using Beutl.Configuration;
using Beutl.Engine;
using Beutl.Graphics;
using Beutl.Graphics.Rendering;
using Beutl.Graphics.Shapes;
using Beutl.Media;
using Beutl.Media.Proxy;
using Beutl.ProjectSystem;
using Beutl.UnitTests.Engine.Audio;
using Beutl.UnitTests.TestInfrastructure;
using SkiaSharp;

namespace Beutl.UnitTests.ProjectSystem;

[TestFixture]
public class SceneCompositorTests
{
    private GlobalConfiguration _testConfiguration = new();

    private SceneRenderServices RenderServices
        => new(TestFonts.Manager, EditorConfig: _testConfiguration.EditorConfig, ProxyConfig: _testConfiguration.ProxyStoreConfig);

    [TestCase(2)]
    [TestCase(200)]
    [TestCase(20000)]
    public void TwentyThousandElements_QueryOnlyTheCurrentFrameAndReuseAudioEligibility(int layers)
    {
        var scene = new Scene();
        var sounds = new EligibilityCountingObject[20000];
        for (int i = 0; i < sounds.Length; i++)
        {
            var element = new Element
            {
                Start = { Value = MediaTime.FromSeconds(i / layers * 2) },
                Length = { Value = MediaTime.FromSeconds(1) },
                ZIndex = { Value = i % layers },
            };
            element.Objects.Add(new TestGraphicsObject());
            element.Objects.Add(sounds[i] = new EligibilityCountingObject());
            scene.Children.Add(element);
        }
        using var compositor = new SceneCompositor(scene, RenderServices);
        var watch = System.Diagnostics.Stopwatch.StartNew();
        compositor.EvaluateGraphics(MediaTime.Zero);
        CompositionFrame initial = compositor.EvaluateAudio(TimeRange.FromSeconds(0, 0.01));
        double cold = watch.Elapsed.TotalMilliseconds;
        int initialCalls = sounds[^1].TargetQueries;
        var graphicsTimes = new List<double>();
        var audioTimes = new List<double>();
        for (int i = 0; i < 12; i++)
        {
            MediaTime time = MediaTime.FromSeconds((i * 137 % (20000 / layers)) * 2 + 0.5);
            watch.Restart();
            CompositionFrame graphics = compositor.EvaluateGraphics(time);
            graphicsTimes.Add(watch.Elapsed.TotalMilliseconds);
            watch.Restart();
            CompositionFrame audio = compositor.EvaluateAudio(new TimeRange(time, MediaTime.FromSeconds(0.01)));
            audioTimes.Add(watch.Elapsed.TotalMilliseconds);
            Assert.That(graphics.Objects, Has.Length.EqualTo(layers));
            Assert.That(audio.Objects, Has.Length.EqualTo(layers));
            Assert.That(audio.Eligibility!.Value.Count, Is.EqualTo(20000));
        }
        if (layers < 20000)
            Assert.That(sounds[^1].TargetQueries, Is.EqualTo(initialCalls), "Inactive objects must not be visited every audio block.");
        Assert.That(initial.Eligibility!.Value.Count, Is.EqualTo(20000));
        TestContext.Out.WriteLine($"{layers} layers: first graphics+audio {cold:F1} ms; "
            + $"graphics median {graphicsTimes.Order().ElementAt(6):F2} ms, audio median {audioTimes.Order().ElementAt(6):F2} ms");
    }

    [Test]
    public void CachedAudioEligibilityTracksEditsLayerFlagsAndDetachmentWithoutMutatingPriorFrames()
    {
        var scene = new Scene();
        var layer = CreateLayer(0);
        scene.Layers.Add(layer);
        var sound = new TestAudioObject();
        var element = new Element { Length = { Value = MediaTime.FromSeconds(1) } };
        element.Objects.Add(sound);
        scene.Children.Add(element);
        using var compositor = new SceneCompositor(scene, RenderServices);
        var range = TimeRange.FromSeconds(5, 1);
        CompositionEligibility first = compositor.EvaluateAudio(range).Eligibility!.Value;
        bool Eligible() => compositor.EvaluateAudio(range).Eligibility!.Value.Contains(sound);
        Assert.That(first.Contains(sound), Is.True);
        sound.IsEnabled.Value = false;
        Assert.That(Eligible(), Is.False);
        sound.IsEnabled.Value = true;
        Assert.That(Eligible(), Is.True);
        layer.IsAudioMuted.Value = true;
        Assert.That(Eligible(), Is.False);
        layer.IsAudioMuted.Value = false;
        Assert.That(Eligible(), Is.True);
        var solo = CreateLayer(2, solo: true);
        scene.Layers.Add(solo);
        Assert.That(Eligible(), Is.False);
        element.ZIndex.Value = 2;
        Assert.That(Eligible(), Is.True);
        element.IsEnabled.Value = false;
        Assert.That(Eligible(), Is.False);
        element.IsEnabled.Value = true;
        Assert.That(Eligible(), Is.True);
        element.Objects.Remove(sound);
        Assert.That(Eligible(), Is.False);
        element.Objects.Add(sound);
        Assert.That(Eligible(), Is.True);
        scene.Children.Clear();
        Assert.That(Eligible(), Is.False);
        Assert.That(first.Contains(sound), Is.True, "Previously returned frames are immutable snapshots.");
    }

    [Beutl.Engine.SuppressResourceClassGeneration]
    private sealed class EligibilityCountingObject : EngineObject
    {
        public int TargetQueries { get; private set; }
        public override CompositionTarget GetCompositionTarget()
        {
            TargetQueries++;
            return CompositionTarget.Audio;
        }
    }

    private string _basePath = null!;

    [SetUp]
    public void SetUp()
    {
        _testConfiguration = new();
        _basePath = Path.Combine(Path.GetTempPath(), $"beutl_scene_compositor_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_basePath);
    }

    [TearDown]
    public void TearDown()
    {
        if (Directory.Exists(_basePath)) Directory.Delete(_basePath, recursive: true);
    }

    private static Scene CreateScene(string basePath)
    {
        var scene = new Scene(100, 100, string.Empty)
        {
            Uri = new Uri(Path.Combine(basePath, "test.scene"))
        };
        return scene;
    }

    private static Element CreateElement(string basePath, bool isEnabled, EngineObject obj)
    {
        var element = new Element
        {
            Start = { Value = MediaTime.Zero },
            Length = { Value = MediaTime.FromSeconds(1) },
            IsEnabled = { Value = isEnabled },
            Uri = new Uri(Path.Combine(basePath, $"{Guid.NewGuid():N}.layer"))
        };
        element.AddObject(obj);
        return element;
    }

    private static TimelineLayer CreateLayer(int zIndex, bool solo = false, bool audioMuted = false, bool videoMuted = false)
    {
        return new TimelineLayer
        {
            ZIndex = { Value = zIndex },
            IsSolo = { Value = solo },
            IsAudioMuted = { Value = audioMuted },
            IsVideoMuted = { Value = videoMuted },
        };
    }

    [TestCase(true, false, ExpectedResult = false)]
    [TestCase(false, true, ExpectedResult = false)]
    [TestCase(true, true, ExpectedResult = true)]
    public bool ALayerSkipsAnObjectOfNeitherTargetOnlyWhenBothAreMuted(bool videoMuted, bool audioMuted)
    {
        Scene scene = CreateScene(_basePath);
        scene.Layers.Add(CreateLayer(0, videoMuted: videoMuted, audioMuted: audioMuted));

        return SceneLayerSnapshot.Build(scene).ShouldSkip(0, CompositionTarget.Unknown);
    }

    [TestCase(false)]
    [TestCase(true)]
    public void DetachedGraphicsResource_KeepsItsPathAliveUntilTheNextEvaluation(bool reattach)
    {
        Scene scene = CreateScene(_basePath);
        var application = new BeutlApplication { Projects = { new Project() } };
        application.Projects[0].Items.Add(scene);
        var shape = new RectShape();
        Element element = CreateElement(_basePath, isEnabled: true, shape);
        scene.Children.Add(element);
        using var compositor = new SceneCompositor(scene, RenderServices);
        CompositionFrame frame = compositor.EvaluateGraphics(MediaTime.Zero);
        var resource = (RectShape.Resource)frame.Objects.Single();
        var geometry = resource.GetGeometry()!;
        SKPath path = geometry.GetCachedPath();

        // The UI can remove this object after the render thread obtains its native path.
        element.Objects.Clear();
        Assert.That(path.Handle, Is.Not.EqualTo(IntPtr.Zero),
            "Detaching must not release a path that the current frame is about to draw.");
        Assert.That(resource.IsDisposed, Is.False);
        using (var bitmap = new SKBitmap(100, 100))
        using (var canvas = new SKCanvas(bitmap))
        using (var paint = new SKPaint { Color = SKColors.Red })
        {
            canvas.Clear(SKColors.Transparent);
            canvas.DrawPath(path, paint);
            Assert.That(bitmap.GetPixel(50, 50), Is.EqualTo(SKColors.Red));
        }

        if (reattach)
            element.Objects.Add(shape);

        CompositionFrame next = compositor.EvaluateGraphics(MediaTime.Zero);
        Assert.That(resource.IsDisposed, Is.True);
        Assert.That(geometry.IsDisposed, Is.True);
        Assert.That(path.Handle, Is.EqualTo(IntPtr.Zero));
        if (reattach)
        {
            Assert.That(next.Objects.Single(), Is.Not.SameAs(resource));
            Assert.That(next.Objects.Single().IsDisposed, Is.False);
        }
        else
        {
            Assert.That(next.Objects, Is.Empty);
        }
    }

    [TestCase(false)]
    [TestCase(true)]
    public void DetachedAudioResource_IsReleasedByTheNextEvaluationOrDisposal(bool disposeCompositor)
    {
        Scene scene = CreateScene(_basePath);
        var application = new BeutlApplication { Projects = { new Project() } };
        application.Projects[0].Items.Add(scene);
        Element element = CreateElement(_basePath, isEnabled: true, new TestAudioObject());
        scene.Children.Add(element);
        using var compositor = new SceneCompositor(scene, RenderServices);
        var range = new TimeRange(MediaTime.Zero, MediaTime.FromSeconds(1));
        EngineObject.Resource resource = compositor.EvaluateAudio(range).Objects.Single();

        scene.Children.Remove(element);
        Assert.That(resource.IsDisposed, Is.False);

        if (disposeCompositor)
            compositor.Dispose();
        else
            Assert.That(compositor.EvaluateAudio(range).Objects, Is.Empty);

        Assert.That(resource.IsDisposed, Is.True);
    }

    [Test]
    public async Task DetachingDuringDisposal_ReleasesEveryCapturedResource()
    {
        for (int iteration = 0; iteration < 128; iteration++)
        {
            Scene scene = CreateScene(_basePath);
            var application = new BeutlApplication { Projects = { new Project() } };
            application.Projects[0].Items.Add(scene);
            Element element = CreateElement(_basePath, isEnabled: true, new TestGraphicsObject());
            for (int index = 0; index < 127; index++)
                element.Objects.Add(new TestGraphicsObject());
            scene.Children.Add(element);
            using var compositor = new SceneCompositor(scene, RenderServices);
            CompositionFrame frame = compositor.EvaluateGraphics(MediaTime.Zero);
            using var start = new Barrier(2);
            Task detach = Task.Run(() =>
            {
                if (!start.SignalAndWait(TimeSpan.FromSeconds(10)))
                    throw new TimeoutException("Disposal did not start.");
                element.Objects.Clear();
            });

            Assert.That(start.SignalAndWait(TimeSpan.FromSeconds(10)), Is.True);
            compositor.Dispose();
            await detach.WaitAsync(TimeSpan.FromSeconds(10));

            Assert.That(frame.Objects.All(resource => resource.IsDisposed), Is.True,
                $"Detachment left an undisposed resource at iteration {iteration}.");
        }
    }

    [Test]
    public void DisposalCallbacks_CanDetachObjectsOnAnotherThread()
    {
        Scene scene = CreateScene(_basePath);
        var application = new BeutlApplication { Projects = { new Project() } };
        application.Projects[0].Items.Add(scene);
        Element element = CreateElement(_basePath, isEnabled: true, new TestGraphicsObject());
        element.Objects.Add(new DisposalCallbackObject(() =>
            Task.Run(() => element.Objects.Clear()).WaitAsync(TimeSpan.FromSeconds(10)).GetAwaiter().GetResult()));
        scene.Children.Add(element);
        using var compositor = new SceneCompositor(scene, RenderServices);
        CompositionFrame frame = compositor.EvaluateGraphics(MediaTime.Zero);

        compositor.Dispose();

        Assert.That(frame.Objects.All(resource => resource.IsDisposed), Is.True);
        Assert.That(element.Objects, Is.Empty);
    }

    [Test]
    public void EvaluateGraphics_DisabledElement_IsExcluded()
    {
        Scene scene = CreateScene(_basePath);
        Element enabled = CreateElement(_basePath, isEnabled: true, new TestGraphicsObject());
        Element disabled = CreateElement(_basePath, isEnabled: false, new TestGraphicsObject());
        scene.Children.Add(enabled);
        scene.Children.Add(disabled);
        using var compositor = new SceneCompositor(scene, RenderServices);

        CompositionFrame frame = compositor.EvaluateGraphics(MediaTime.FromSeconds(0.5));

        Assert.That(frame.Objects.Length, Is.EqualTo(1));
        Assert.That(frame.Objects[0].GetOriginal(), Is.SameAs(enabled.Objects[0]));
    }

    [Test]
    public void EvaluateAudio_DisabledElement_IsExcluded()
    {
        Scene scene = CreateScene(_basePath);
        Element enabled = CreateElement(_basePath, isEnabled: true, new TestAudioObject());
        Element disabled = CreateElement(_basePath, isEnabled: false, new TestAudioObject());
        scene.Children.Add(enabled);
        scene.Children.Add(disabled);
        using var compositor = new SceneCompositor(scene, RenderServices);

        CompositionFrame frame = compositor.EvaluateAudio(
            new TimeRange(MediaTime.Zero, MediaTime.FromSeconds(1)));
        CompositionEligibility eligibility = frame.Eligibility
            ?? throw new AssertionException("Audio evaluation must capture eligibility.");

        Assert.That(frame.Objects.Length, Is.EqualTo(1));
        Assert.That(frame.Objects[0].GetOriginal(), Is.SameAs(enabled.Objects[0]));
        Assert.That(eligibility.Contains(enabled.Objects[0]), Is.True);
        Assert.That(eligibility.Contains(disabled.Objects[0]), Is.False);
    }

    [Test]
    public void EvaluateAudio_OutOfRangeElement_RemainsEligible()
    {
        Scene scene = CreateScene(_basePath);
        Element element = CreateElement(_basePath, isEnabled: true, new TestAudioObject());
        scene.Children.Add(element);
        using var compositor = new SceneCompositor(scene, RenderServices);

        CompositionFrame frame = compositor.EvaluateAudio(
            new TimeRange(MediaTime.FromSeconds(2), MediaTime.FromSeconds(1)));
        CompositionEligibility eligibility = frame.Eligibility
            ?? throw new AssertionException("Audio evaluation must capture eligibility.");

        Assert.That(frame.Objects, Is.Empty);
        Assert.That(eligibility.Contains(element.Objects[0]), Is.True,
            "Eligibility ignores time intersection so Composer can identify a natural clip end.");
    }

    [Test]
    public void EvaluateAudio_FlowConsumedSound_IsNotEligible()
    {
        Scene scene = CreateScene(_basePath);
        var group = new SoundGroup();
        Element groupElement = CreateElement(_basePath, isEnabled: true, group);
        groupElement.ZIndex.Value = 0;
        groupElement.Length.Value = MediaTime.FromSeconds(1);
        ((PortalObject)groupElement.Objects[0]).Count.Value = 1;

        var child = new LimiterTailSound();
        Element childElement = CreateElement(_basePath, isEnabled: true, child);
        childElement.ZIndex.Value = 1;
        childElement.Length.Value = MediaTime.FromSeconds(1);

        scene.Children.Add(groupElement);
        scene.Children.Add(childElement);
        using var compositor = new SceneCompositor(scene, RenderServices);

        CompositionFrame frame = compositor.EvaluateAudio(
            new TimeRange(MediaTime.Zero, MediaTime.FromSeconds(1)));
        CompositionEligibility eligibility = frame.Eligibility
            ?? throw new AssertionException("Audio evaluation must capture eligibility.");

        Assert.That(eligibility.Contains(group), Is.True);
        Assert.That(eligibility.Contains(child), Is.False,
            "A Sound consumed by SoundGroup flow must not remain eligible as a standalone tail entry.");
    }

    [Test]
    public void EvaluateAudio_FlowConsumedValueEqualSound_IsNotEligible()
    {
        Scene scene = CreateScene(_basePath);
        var group = new SoundGroup();
        var groupElement = new ValueEqualElement
        {
            Start = { Value = MediaTime.Zero },
            Length = { Value = MediaTime.FromSeconds(1) },
            ZIndex = { Value = 0 },
            Uri = new Uri(Path.Combine(_basePath, $"{Guid.NewGuid():N}.group.layer")),
        };
        groupElement.AddObject(group);
        ((PortalObject)groupElement.Objects[0]).Count.Value = 1;

        var child = new LimiterTailSound();
        var childElement = new ValueEqualElement
        {
            Start = { Value = MediaTime.Zero },
            Length = { Value = MediaTime.FromSeconds(1) },
            ZIndex = { Value = 1 },
            Uri = new Uri(Path.Combine(_basePath, $"{Guid.NewGuid():N}.child.layer")),
        };
        childElement.AddObject(child);

        scene.Children.Add(groupElement);
        scene.Children.Add(childElement);
        using var compositor = new SceneCompositor(scene, RenderServices);

        CompositionFrame frame = compositor.EvaluateAudio(
            new TimeRange(MediaTime.Zero, MediaTime.FromSeconds(1)));
        CompositionEligibility eligibility = frame.Eligibility
            ?? throw new AssertionException("Audio evaluation must capture eligibility.");

        Assert.That(eligibility.Contains(child), Is.False,
            "Reference-equal flow removal must still consume a value-equal standalone sound.");
    }

    [Test]
    public void EvaluateAudio_StandaloneClearPortal_ExcludesClearedSoundFromEligibility()
    {
        Scene scene = CreateScene(_basePath);
        var sound = new LimiterTailSound();
        Element element = CreateElement(_basePath, isEnabled: true, sound);
        var portal = new PortalObject();
        portal.Clear.Value = true;
        portal.Count.Value = 0;
        element.Objects.Add(portal);
        scene.Children.Add(element);
        using var compositor = new SceneCompositor(scene, RenderServices);

        CompositionFrame frame = compositor.EvaluateAudio(
            new TimeRange(MediaTime.Zero, MediaTime.FromSeconds(1)));
        CompositionEligibility eligibility = frame.Eligibility
            ?? throw new AssertionException("Audio evaluation must capture eligibility.");

        Assert.Multiple(() =>
        {
            Assert.That(frame.Objects.Select(resource => resource.GetOriginal()),
                Does.Not.Contain(sound),
                "A standalone clear portal removes the preceding sound from the evaluated flow.");
            Assert.That(eligibility.Contains(sound), Is.False,
                "Eligibility must mirror the portal's flow mutation so a cleared sound cannot flush a stale tail.");
        });
    }

    [Test]
    public void EvaluateAudio_InactiveFlowOperator_DoesNotConsumeEndedSound()
    {
        Scene scene = CreateScene(_basePath);
        var group = new SoundGroup();
        Element groupElement = CreateElement(_basePath, isEnabled: true, group);
        groupElement.Start.Value = MediaTime.FromSeconds(2);
        groupElement.ZIndex.Value = 0;
        groupElement.Length.Value = MediaTime.FromSeconds(1);
        ((PortalObject)groupElement.Objects[0]).Count.Value = 1;

        var child = new LimiterTailSound();
        Element childElement = CreateElement(_basePath, isEnabled: true, child);
        childElement.ZIndex.Value = 1;
        childElement.Length.Value = MediaTime.FromSeconds(1);

        scene.Children.Add(groupElement);
        scene.Children.Add(childElement);
        using var compositor = new SceneCompositor(scene, RenderServices);

        CompositionFrame frame = compositor.EvaluateAudio(
            new TimeRange(MediaTime.FromSeconds(1), MediaTime.FromSeconds(1)));
        CompositionEligibility eligibility = frame.Eligibility
            ?? throw new AssertionException("Audio evaluation must capture eligibility.");

        Assert.That(eligibility.Contains(child), Is.True,
            "An inactive flow operator must not consume an ended standalone Sound during eligibility evaluation.");
    }

    [Test]
    public void EvaluateAudio_ActiveFlowOperator_DoesNotConsumeEndedSoundOutsideRange()
    {
        const int sampleRate = 48000;
        const int clipSamples = 4096;
        const int lookaheadSamples = 240;
        var duration = AudioProcessContext.GetDurationForSampleCount(clipSamples, sampleRate);
        var lookahead = AudioProcessContext.GetDurationForSampleCount(lookaheadSamples, sampleRate);
        Scene scene = CreateScene(_basePath);
        var group = new SoundGroup();
        Element groupElement = CreateElement(_basePath, isEnabled: true, group);
        groupElement.Start.Value = duration;
        groupElement.Length.Value = MediaTime.FromSeconds(1);
        groupElement.ZIndex.Value = 0;
        ((PortalObject)groupElement.Objects[0]).Count.Value = 1;

        var child = new LimiterTailSound { LookaheadMs = 5f };
        Element childElement = CreateElement(_basePath, isEnabled: true, child);
        childElement.Length.Value = duration;
        childElement.ZIndex.Value = 1;

        scene.Children.Add(groupElement);
        scene.Children.Add(childElement);
        using var compositor = new SceneCompositor(scene, RenderServices);
        using var composer = new Composer { SampleRate = sampleRate };

        var firstRange = new TimeRange(MediaTime.Zero, duration);
        using AudioBuffer? first = composer.Compose(firstRange, compositor.EvaluateAudio(firstRange));

        var tailRange = new TimeRange(duration, lookahead);
        CompositionFrame tailFrame = compositor.EvaluateAudio(tailRange);
        CompositionEligibility eligibility = tailFrame.Eligibility
            ?? throw new AssertionException("Audio evaluation must capture eligibility.");
        using AudioBuffer? tail = composer.Compose(tailRange, tailFrame);

        Assert.Multiple(() =>
        {
            Assert.That(eligibility.Contains(child), Is.True,
                "An active portal must not consume an ended sound that is outside the evaluated range.");
            Assert.That(tail, Is.Not.Null);
            Assert.That(tail!.GetChannelData(0)[..lookaheadSamples].ToArray(), Has.Some.Not.EqualTo(0f),
                "Keeping the ended sound eligible must preserve its retained tail for the following range.");
        });
    }

    [Test]
    public void EvaluateAudio_DoesNotMaterializeOutOfRangeAudioObjectsForEligibility()
    {
        Scene scene = CreateScene(_basePath);
        var inactive = new CountingAudioObject();
        Element element = CreateElement(_basePath, isEnabled: true, inactive);
        element.Start.Value = MediaTime.FromSeconds(2);
        element.Length.Value = MediaTime.FromSeconds(1);
        scene.Children.Add(element);
        using var compositor = new SceneCompositor(scene, RenderServices);

        _ = compositor.EvaluateAudio(new TimeRange(MediaTime.Zero, MediaTime.FromSeconds(1)));

        Assert.That(inactive.UpdateCount, Is.EqualTo(0),
            "Eligibility collection must not materialize an out-of-range audio resource.");
    }

    [Test]
    public void EvaluateAudio_ActiveFlowResourceIsUpdatedOnce()
    {
        Scene scene = CreateScene(_basePath);
        var counting = new CountingAudioObject();
        scene.Children.Add(CreateElement(_basePath, isEnabled: true, counting));
        using var compositor = new SceneCompositor(scene, RenderServices);

        CompositionFrame frame = compositor.EvaluateAudio(
            new TimeRange(MediaTime.Zero, MediaTime.FromSeconds(1)));

        Assert.That(frame.Objects.Select(resource => resource.GetOriginal()), Has.Member(counting));
        Assert.That(counting.UpdateCount, Is.EqualTo(1),
            "An active flow object must be updated once while producing both the frame and its eligibility.");
    }

    [Test]
    public void EvaluateGraphics_TogglingIsEnabled_UpdatesFrameContents()
    {
        Scene scene = CreateScene(_basePath);
        Element element = CreateElement(_basePath, isEnabled: true, new TestGraphicsObject());
        scene.Children.Add(element);
        using var compositor = new SceneCompositor(scene, RenderServices);
        var time = MediaTime.FromSeconds(0.5);

        Assert.That(compositor.EvaluateGraphics(time).Objects.Length, Is.EqualTo(1));

        element.IsEnabled.Value = false;
        Assert.That(compositor.EvaluateGraphics(time).Objects.Length, Is.EqualTo(0));

        element.IsEnabled.Value = true;
        Assert.That(compositor.EvaluateGraphics(time).Objects.Length, Is.EqualTo(1));
    }

    [Test]
    public void EvaluateAudio_TogglingIsEnabled_UpdatesFrameContents()
    {
        // Graphics と Audio の両方が同じ SortLayers を経由するため、
        // 有効/無効切り替え時に音声側も一貫してフィルタされることを確認する。
        Scene scene = CreateScene(_basePath);
        Element element = CreateElement(_basePath, isEnabled: true, new TestAudioObject());
        scene.Children.Add(element);
        using var compositor = new SceneCompositor(scene, RenderServices);
        var range = new TimeRange(MediaTime.Zero, MediaTime.FromSeconds(1));

        Assert.That(compositor.EvaluateAudio(range).Objects.Length, Is.EqualTo(1));

        element.IsEnabled.Value = false;
        Assert.That(compositor.EvaluateAudio(range).Objects.Length, Is.EqualTo(0));
    }

    [Test]
    public void EvaluateGraphics_SoloedLayer_OnlySoloedContributes()
    {
        Scene scene = CreateScene(_basePath);
        Element layer0 = CreateElement(_basePath, isEnabled: true, new TestGraphicsObject());
        layer0.ZIndex.Value = 0;
