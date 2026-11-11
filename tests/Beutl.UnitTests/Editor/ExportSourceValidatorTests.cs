using Beutl.Animation;
using Beutl.Audio;
using Beutl.Composition;
using Beutl.Editor;
using Beutl.Engine.Expressions;
using Beutl.Extensibility;
using Beutl.Graphics;
using Beutl.Graphics.Effects;
using Beutl.Graphics.Shapes;
using Beutl.Graphics.Transitions;
using Beutl.Media;
using Beutl.Media.Source;
using Beutl.NodeGraph;
using Beutl.NodeGraph.Nodes;
using Beutl.ProjectSystem;
using Beutl.UnitTests.TestInfrastructure;

namespace Beutl.UnitTests.Editor;

[TestFixture]
public sealed class ExportSourceValidatorTests
{
    private static readonly TimeRange s_wholeScene = new(MediaTime.Zero, MediaTime.FromSeconds(10));

    private string _root = null!;

    [SetUp]
    public void SetUp()
    {
        _root = Path.Combine(TestContext.CurrentContext.WorkDirectory, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_root);
    }

    [TearDown]
    public void TearDown()
    {
        Directory.Delete(_root, recursive: true);
    }

    [Test]
    public void GetMissingPaths_ReturnsMissingSourcesReferencedByScene()
    {
        string existingPath = Path.Combine(_root, "existing.mov");
        string missingPath = Path.Combine(_root, "missing.mov");
        File.WriteAllBytes(existingPath, [1]);

        var scene = new Scene(1920, 1080, string.Empty)
        {
            Uri = new Uri(Path.Combine(_root, "test.scene")),
        };
        scene.Children.Add(CreateVideoElement(_root, existingPath));
        scene.Children.Add(CreateVideoElement(_root, missingPath));

        IReadOnlySet<string> referenced = ExportSourceValidator.CollectRenderableSources(scene, s_wholeScene);
        IReadOnlyList<string> missing = ExportSourceValidator.GetMissingPaths(referenced);

        Assert.That(missing, Is.EqualTo(new[] { missingPath }));
    }

    [TestCase(true, true)]
    [TestCase(true, false)]
    [TestCase(false, true)]
    [TestCase(false, false)]
    public void CollectRenderableSources_OnlyChecksEnabledExportPasses(bool video, bool audio)
    {
        string missingVideo = Path.Combine(_root, "missing.mov");
        string missingSound = Path.Combine(_root, "missing.wav");
        var scene = new Scene(1920, 1080, string.Empty);
        scene.Children.Add(CreateVideoElement(_root, missingVideo));
        scene.Children.Add(CreateSoundElement(_root, missingSound));

        var paths = ExportSourceValidator.CollectRenderableSources(scene, s_wholeScene, video, audio);

        Assert.Multiple(() =>
        {
            Assert.That(paths.Contains(missingVideo), Is.EqualTo(video));
            Assert.That(paths.Contains(missingSound), Is.EqualTo(audio));
        });
    }

    [TestCase(0, 1)]
    [TestCase(-4, 1)]
    [TestCase(4, -1)]
    [TestCase(1, 0)]
    [TestCase(0, 0)]
    public void CollectRenderableSources_RejectsInvalidVideoRatesBeforeWalkingSources(long numerator, long denominator)
    {
        var scene = new Scene(64, 32, string.Empty);
        var rate = new Rational(numerator, denominator);
        // Even an empty scene must reject an invalid video rate before portal sampling can begin.
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            ExportSourceValidator.CollectRenderableSources(scene, s_wholeScene, true, false, rate));

        string path = Path.Combine(_root, "audio-only.wav");
        scene.Children.Add(CreateSoundElement(_root, path));
        Assert.That(ExportSourceValidator.CollectRenderableSources(scene, s_wholeScene, false, true, rate),
            Is.EquivalentTo(new[] { path }), "an unused video setting must not block audio-only output");
    }

    [TestCase(4, 1)]
    [TestCase(-4, -1)]
    [TestCase(24000, 1001)]
    public void CollectRenderableSources_AcceptsPositiveFiniteVideoRates(long numerator, long denominator)
    {
        var (scene, portal, path) = CreateMattePortalScene();
        portal.Count.Expression = new StringExpression<int>("1");

        Assert.That(ExportSourceValidator.CollectRenderableSources(
            scene, s_wholeScene, true, false, new Rational(numerator, denominator)), Is.EquivalentTo(new[] { path }));
    }

    [TestCase(false, false, MatteSourceKind.Layer)]
    [TestCase(false, true, MatteSourceKind.Layer)]
    [TestCase(true, false, MatteSourceKind.Layer)]
    [TestCase(true, true, MatteSourceKind.Layer)]
    [TestCase(false, false, MatteSourceKind.Above)]
    [TestCase(false, true, MatteSourceKind.Below)]
    [TestCase(true, false, MatteSourceKind.Below)]
    [TestCase(true, true, MatteSourceKind.Above)]
    public void MatteSources_FollowSoloTargets_AndSkipUnusedHiddenGraphics(bool nested, bool singleFrame, MatteSourceKind kind)
    {
        string required = Path.Combine(_root, "matte.png");
        string unused = Path.Combine(_root, "unused.png");
        var scene = new Scene(64, 32, string.Empty);
        Element matte = CreateImageElement(_root, required);
        matte.ZIndex.Value = kind == MatteSourceKind.Below ? 2 : 0;
        matte.IsVisibleInOutput.Value = false;
        Element hidden = CreateImageElement(_root, unused);
        hidden.ZIndex.Value = 3;
        hidden.IsVisibleInOutput.Value = false;
        Element target = ElementWith(_root, new RectShape());
        target.ZIndex.Value = 1;
        target.MatteSourceKind.Value = kind;
        target.MatteSourceZIndex.Value = 0;
        target.MatteMode.Value = MatteMode.Alpha;
        scene.Children.AddRange([matte, target, hidden]);
        scene.Layers.Add(new TimelineLayer { ZIndex = { Value = 1 }, IsSolo = { Value = true } });
        Scene root = scene;
        if (nested)
        {
            root = new Scene(64, 32, string.Empty);
            var embedded = new SceneDrawable();
            embedded.ReferencedScene.Expression = SceneReferenceTestHelper.Create(root, scene);
            root.Children.Add(ElementWith(_root, embedded));
        }

        IReadOnlySet<string> Collect() => singleFrame
            ? ExportSourceValidator.CollectRenderableSources(root, MediaTime.Zero)
            : ExportSourceValidator.CollectRenderableSources(root, s_wholeScene);

        Assert.That(Collect(), Is.EquivalentTo(new[] { required }));
        scene.Layers[0].IsSolo.Value = false;
        target.MatteMode.Value = MatteMode.None;
        Assert.That(Collect(), Is.Empty, "unused hidden graphics do not block export or Save Frame");
        target.MatteMode.Value = MatteMode.Alpha;
        scene.Layers.Add(new TimelineLayer { ZIndex = { Value = matte.ZIndex.Value }, IsVideoMuted = { Value = true } });
        Assert.That(Collect(), Is.Empty, "matte sources still obey video mute");
    }

    [TestCase(MatteSourceKind.Above, false)]
    [TestCase(MatteSourceKind.Below, true)]
    public void RelativeMatteSources_FollowTimeWindowsAndTheOutputFrameGrid(MatteSourceKind kind, bool nested)
    {
        var scene = new Scene(64, 32, string.Empty);
        int direction = kind == MatteSourceKind.Above ? -1 : 1;
        string nearPath = Path.Combine(_root, "nearest.png");
        string farPath = Path.Combine(_root, "farther.png");
        Element near = CreateImageElement(_root, nearPath);
        near.ZIndex.Value = 6 + direction * 2;
        near.Start.Value = MediaTime.FromSeconds(1);
        Element far = CreateImageElement(_root, farPath);
        far.ZIndex.Value = 6 + direction * 5;
        far.Length.Value = MediaTime.FromSeconds(4);
        Element unused = CreateImageElement(_root, Path.Combine(_root, "never-selected.png"));
        unused.ZIndex.Value = 6 + direction * 8;
        unused.Length.Value = MediaTime.FromSeconds(4);
        near.IsVisibleInOutput.Value = far.IsVisibleInOutput.Value = unused.IsVisibleInOutput.Value = false;
        Element target = ElementWith(_root, new RectShape(), length: MediaTime.FromSeconds(4));
        target.ZIndex.Value = 6;
        target.MatteSourceKind.Value = kind;
        target.MatteMode.Value = MatteMode.Alpha;
        scene.Children.AddRange([target, near, far, unused]);
        Scene root = nested ? EmbedScene(scene) : scene;

        foreach (double time in new[] { 0, 1, 2 })
            Assert.That(ExportSourceValidator.CollectRenderableSources(root, MediaTime.FromSeconds(time)),
                Is.EquivalentTo(new[] { time == 1 ? nearPath : farPath }));
        Assert.That(ExportSourceValidator.CollectRenderableSources(root, TimeRange.FromSeconds(1, 1)),
            Is.EquivalentTo(new[] { nearPath }));
        Assert.That(ExportSourceValidator.CollectRenderableSources(root, TimeRange.FromSeconds(0, 3)),
            Is.EquivalentTo(new[] { nearPath, farPath }));

        near.Start.Value = MediaTime.FromSeconds(0.125);
        near.Length.Value = MediaTime.FromSeconds(0.075);
        Assert.That(ExportSourceValidator.CollectRenderableSources(root, MediaTime.FromSeconds(0.125)),
            Is.EquivalentTo(new[] { nearPath }));
        Assert.That(ExportSourceValidator.CollectRenderableSources(root, TimeRange.FromSeconds(0, 1), true, false, new Rational(4)),
            Is.EquivalentTo(new[] { farPath }), "the nearest clip exists only between output frames");

        if (nested)
        {
            var embedded = (SceneDrawable)root.Children[0].Objects[0];
            root.Children[0].Objects.Add(new DrawableTimeController
            {
                Target = { Value = embedded },
                OffsetPosition = { Value = MediaTime.FromSeconds(0.125) },
            });
            Assert.That(ExportSourceValidator.CollectRenderableSources(root, TimeRange.FromSeconds(0, 1), true, false, new Rational(4)),
                Is.EquivalentTo(new[] { nearPath, farPath }), "a remapped full walk retains every reachable source interval");
        }
    }

    [TestCase(false, false)]
    [TestCase(false, true)]
    [TestCase(true, false)]
    [TestCase(true, true)]
    public void MattePortals_FollowHiddenInputsWithinTheConsumerWindow(bool nested, bool singleFrame)
    {
        string required = Path.Combine(_root, "portal-matte.mov");
        var scene = new Scene(64, 32, string.Empty);
        Element target = ElementWith(_root, new RectShape());
        target.MatteSourceKind.Value = MatteSourceKind.Layer;
        target.MatteSourceZIndex.Value = 1;
        target.MatteMode.Value = MatteMode.Alpha;
        var portal = new PortalObject { Count = { Value = 1 } };
        Element matte = ElementWith(_root, portal);
        matte.ZIndex.Value = 1;
        matte.IsVisibleInOutput.Value = false;
        Element video = CreateVideoElement(_root, required);
        video.ZIndex.Value = 2;
        video.IsVisibleInOutput.Value = false;
        Element late = CreateVideoElement(_root, Path.Combine(_root, "late.mov"));
        late.ZIndex.Value = 2;
        late.Start.Value = MediaTime.FromSeconds(3);
        late.IsVisibleInOutput.Value = false;
        Element unused = CreateVideoElement(_root, Path.Combine(_root, "outside-portal.mov"));
        unused.ZIndex.Value = 4;
        unused.IsVisibleInOutput.Value = false;
        scene.Children.AddRange([target, matte, video, late, unused]);
        var solo = new TimelineLayer { ZIndex = { Value = 0 }, IsSolo = { Value = true } };
        scene.Layers.Add(solo);
        Scene root = scene;
        if (nested)
        {
            root = new Scene(64, 32, string.Empty);
            var embedded = new SceneDrawable();
            embedded.ReferencedScene.Expression = SceneReferenceTestHelper.Create(root, scene);
            root.Children.Add(ElementWith(_root, embedded));
        }

        IReadOnlySet<string> Collect() => singleFrame
            ? ExportSourceValidator.CollectRenderableSources(root, MediaTime.Zero)
            : ExportSourceValidator.CollectRenderableSources(root, s_wholeScene);

        Assert.That(ExportSourceValidator.GetMissingPaths(Collect()), Is.EqualTo(new[] { required }));
        portal.Count.Value = 0;
        Assert.That(Collect(), Is.Empty);
        portal.Count.Value = 1;
        portal.IsEnabled.Value = false;
        Assert.That(Collect(), Is.Empty);
        portal.IsEnabled.Value = true;
        var muted = new TimelineLayer { ZIndex = { Value = 2 }, IsVideoMuted = { Value = true } };
        scene.Layers.Add(muted);
        Assert.That(Collect(), Is.Empty);
        muted.IsVideoMuted.Value = false;

        Element inner = ElementWith(_root, new PortalObject { Count = { Value = 1 } });
        inner.ZIndex.Value = 2;
        inner.IsVisibleInOutput.Value = false;
        video.ZIndex.Value = 3;
        scene.Children.Add(inner);
        Assert.That(Collect(), Is.EquivalentTo(new[] { required }), "nested portals retain the matte context");

        target.MatteMode.Value = MatteMode.None;
        solo.IsSolo.Value = false;
        matte.IsVisibleInOutput.Value = true;
        Assert.That(Collect(), Is.Empty, "output portals still skip hidden inputs");
    }

    [TestCase(0, 1, false)]
    [TestCase(1, 0, false)]
    [TestCase(0, 1, true)]
    [TestCase(1, 0, true)]
    public void MattePortalCount_UsesTheExpressionInsteadOfTheStoredValue(int stored, int effective, bool nested)
    {
        var (scene, portal, path) = CreateMattePortalScene();
        portal.Count.Value = stored;
        portal.Count.Expression = new StringExpression<int>(effective.ToString(System.Globalization.CultureInfo.InvariantCulture));
        Scene root = nested ? EmbedScene(scene) : scene;
        string[] expected = effective == 0 ? [] : [path];

        Assert.That(ExportSourceValidator.CollectRenderableSources(root, MediaTime.FromSeconds(0.25)),
            Is.EquivalentTo(expected));
        Assert.That(ExportSourceValidator.CollectRenderableSources(root, TimeRange.FromSeconds(0, 1)),
            Is.EquivalentTo(expected));
    }

    [TestCase(false, false)]
    [TestCase(false, true)]
    [TestCase(true, false)]
    [TestCase(true, true)]
    public void HeldTransitionSides_UseFrameTimeForMatteDependencies(bool incomingHeld, bool nested)
    {
        string path = Path.Combine(_root, "transition-matte.mov");
        var scene = new Scene(64, 32, string.Empty);
        Element outgoing = ElementWith(_root, new RectShape(), length: MediaTime.FromSeconds(2));
        Element incoming = ElementWith(_root, new RectShape(), MediaTime.FromSeconds(2), MediaTime.FromSeconds(2));
        Element consumer = incomingHeld ? incoming : outgoing;
        consumer.MatteSourceKind.Value = MatteSourceKind.Layer;
        consumer.MatteSourceZIndex.Value = 1;
        consumer.MatteMode.Value = MatteMode.Alpha;
        var transition = new CrossDissolveTransition { Duration = { Value = MediaTime.FromSeconds(1) } };
        if (incomingHeld) outgoing.ExitTransition.Value = transition;
        else incoming.EnterTransition.Value = transition;
        Element matte = CreateVideoElement(_root, path);
        matte.ZIndex.Value = 1;
        matte.Start.Value = MediaTime.FromSeconds(incomingHeld ? 0 : 2);
        matte.Length.Value = MediaTime.FromSeconds(2);
        matte.IsVisibleInOutput.Value = false;
        scene.Children.AddRange([outgoing, incoming, matte]);
        scene.Layers.Add(new TimelineLayer { ZIndex = { Value = 0 }, IsSolo = { Value = true } });
        Scene root = nested ? EmbedScene(scene) : scene;
        double time = incomingHeld ? 1.75 : 2.25;

        Assert.That(ExportSourceValidator.CollectRenderableSources(root, MediaTime.FromSeconds(time)), Is.EquivalentTo(new[] { path }));
        Assert.That(ExportSourceValidator.CollectRenderableSources(root, TimeRange.FromSeconds(time, 0.25)), Is.EquivalentTo(new[] { path }));
        Assert.That(ExportSourceValidator.CollectRenderableSources(root, MediaTime.FromSeconds(incomingHeld ? 0.75 : 3)), Is.Empty);
        consumer.IsVisibleInOutput.Value = false;
        Assert.That(ExportSourceValidator.CollectRenderableSources(root, MediaTime.FromSeconds(time)), Is.Empty);
    }

    [TestCase(false, 0)]
    [TestCase(true, 0)]
    [TestCase(true, 0.125)]
    public void MattePortalCount_UsesTheExportFrameGridAcrossClippedAndReferencedWindows(bool nested, double offset)
    {
        var (scene, portal, path) = CreateMattePortalScene();
        double start = nested ? 3 : 1;
        scene.Start.Value = MediaTime.FromSeconds(start);
        foreach (Element element in scene.Children) element.Start.Value = MediaTime.FromSeconds(start + offset + 0.01);
        portal.Count.Expression = new StringExpression<int>(nested
            ? "Time >= 0.10 && Time < 0.20 ? 1 : 0" : "Time >= 0.20 && Time < 0.30 ? 1 : 0");
        scene.Children[2].Start.Value = MediaTime.FromSeconds(start + offset + (nested ? 0.15 : 0.25));
        scene.Children[2].Length.Value = MediaTime.FromSeconds(0.01);
        Scene root = nested ? EmbedScene(scene) : scene;
        if (nested)
        {
            root.Children[0].Start.Value = MediaTime.FromSeconds(0.1);
            ((SceneDrawable)root.Children[0].Objects[0]).OffsetPosition.Value = MediaTime.FromSeconds(offset);
        }
        TimeRange range = TimeRange.FromSeconds(nested ? 0 : 1, 1);

        Assert.That(ExportSourceValidator.CollectRenderableSources(root, range, true, false, new Rational(4, 1)),
            Is.EquivalentTo(new[] { path }), "the source is needed by the interior frame, not either range endpoint");
        Assert.That(ExportSourceValidator.CollectRenderableSources(root, range, true, false, new Rational(2, 1)),
            Is.Empty, "the lower export rate never samples the portal's active input");
        Assert.That(ExportSourceValidator.CollectRenderableSources(root, MediaTime.FromSeconds(nested ? 0.25 : 1.25)),
            Is.EquivalentTo(new[] { path }));
        Assert.That(ExportSourceValidator.CollectRenderableSources(root, MediaTime.FromSeconds(nested ? 0.5 : 1.5)), Is.Empty);

        portal.Count.Expression = new StringExpression<int>("1");
        scene.Children[2].Start.Value = MediaTime.FromSeconds(start + offset + (nested ? 0.18 : 0.30));
        Assert.That(ExportSourceValidator.CollectRenderableSources(root, range, true, false, new Rational(4, 1)), Is.Empty,
            "a missing input active only between output frames is unused even when successive counts are equal");
    }

    [TestCase(false)]
    [TestCase(true)]
    public void RemappedMattePortals_KeepInputsBetweenUnmappedFrames(bool nested)
    {
        var (scene, portal, path) = CreateMattePortalScene();
        portal.Count.Expression = new StringExpression<int>("Time >= 0.125 && Time < 0.2 ? 1 : 0");
        Scene root = EmbedScene(scene);
        root.FrameRate.Value = new Rational(4);
        var embedded = (SceneDrawable)root.Children[0].Objects[0];
        if (nested)
        {
            var middle = new Scene(64, 32, string.Empty);
            var child = new SceneDrawable();
            child.ReferencedScene.Expression = SceneReferenceTestHelper.Create(root, scene);
            middle.Children.Add(ElementWith(_root, child));
            embedded.ReferencedScene.Expression = SceneReferenceTestHelper.Create(root, middle);
        }

        var controller = new DrawableTimeController
        {
            Target = { Value = embedded },
            OffsetPosition = { Value = MediaTime.FromSeconds(0.125) }
        };
        root.Children[0].Objects.Add(controller);
        TimeRange range = TimeRange.FromSeconds(0, 1);

        Assert.Multiple(() =>
        {
            Assert.That(ExportSourceValidator.CollectRenderableSources(root, MediaTime.Zero), Is.EquivalentTo(new[] { path }));
            Assert.That(ExportSourceValidator.CollectRenderableSources(root, range), Is.EquivalentTo(new[] { path }));
        });

        controller.IsEnabled.Value = false;
        Assert.That(ExportSourceValidator.CollectRenderableSources(root, range), Is.Empty,
            "without the remap, the output's known frame grid never uses the input");
        controller.IsEnabled.Value = true;
        portal.Count.Expression = null;
        portal.Count.Value = 0;
        Assert.That(ExportSourceValidator.CollectRenderableSources(root, range), Is.Empty,
            "a stored count of zero imports nothing, including during a full walk");
        portal.Count.Value = 1;
        Assert.That(ExportSourceValidator.CollectRenderableSources(root, range), Is.EquivalentTo(new[] { path }));
        scene.Layers.Add(new TimelineLayer { ZIndex = { Value = 2 }, IsVideoMuted = { Value = true } });
        Assert.That(ExportSourceValidator.CollectRenderableSources(root, range), Is.Empty);
    }

    [TestCase(MatteSourceKind.Layer, false)]
    [TestCase(MatteSourceKind.Above, false)]
    [TestCase(MatteSourceKind.Below, true)]
    public void RemappedPortalInputs_FollowMatteMediaOutsideTheOriginalWindow(MatteSourceKind kind, bool nested)
    {
        string existing = Path.Combine(_root, "initial.mov");
        string missing = Path.Combine(_root, "remapped.mov");
        File.WriteAllBytes(existing, [1]);
        var scene = new Scene(64, 32, string.Empty);
        Element far = CreateVideoElement(_root, existing);
        far.ZIndex.Value = kind == MatteSourceKind.Below ? 10 : 0;
        far.IsVisibleInOutput.Value = false;
        Element near = CreateVideoElement(_root, missing);
        near.ZIndex.Value = kind == MatteSourceKind.Below ? 8 : 2;
        near.Start.Value = MediaTime.FromSeconds(1);
        near.Length.Value = MediaTime.FromSeconds(1);
        near.IsVisibleInOutput.Value = false;
        if (kind == MatteSourceKind.Layer)
        {
            var animation = new KeyFrameAnimation<VideoSource?>();
            foreach ((double time, string path) in new[] { (0.0, existing), (0.5, existing), (1.0, missing) })
                animation.KeyFrames.Add(new KeyFrame<VideoSource?> { KeyTime = { Value = MediaTime.FromSeconds(time) }, Value = { Value = MakeVideoSource(path) } });
            ((SourceVideo)far.Objects[0]).Source.SetKeyFrameAnimation(animation);
        }
        Element target = ElementWith(_root, new RectShape());
        target.ZIndex.Value = 5;
        target.MatteSourceKind.Value = kind;
        target.MatteSourceZIndex.Value = far.ZIndex.Value;
        target.MatteMode.Value = MatteMode.Alpha;
        var portal = new PortalObject { Count = { Value = 6 } };
        Element output = ElementWith(_root, portal);
        output.ZIndex.Value = -1;
        var controller = new DrawableTimeController { OffsetPosition = { Value = MediaTime.FromSeconds(1) } };
        output.Objects.Add(controller);
        scene.Children.AddRange([output, far, near, target]);
        Scene root = nested ? EmbedScene(scene) : scene;
        TimeRange range = TimeRange.FromSeconds(0, 0.25);

        Assert.That(ExportSourceValidator.GetMissingPaths(ExportSourceValidator.CollectRenderableSources(root, MediaTime.Zero)), Is.EqualTo(new[] { missing }));
        Assert.That(ExportSourceValidator.GetMissingPaths(ExportSourceValidator.CollectRenderableSources(root, range)), Is.EqualTo(new[] { missing }));
        controller.IsEnabled.Value = false;
        Assert.That(ExportSourceValidator.GetMissingPaths(ExportSourceValidator.CollectRenderableSources(root, range)), Is.Empty);
        controller.IsEnabled.Value = true;
        portal.Count.Value = 0;
        Assert.That(ExportSourceValidator.GetMissingPaths(ExportSourceValidator.CollectRenderableSources(root, range)), Is.Empty);
    }

    // The matte layer cuts at two seconds, and its outgoing side holds its last frame through the
    // transition. Its portal counts at that held time and imports only what that time covers: an input
    // that spans the cut plays at the frame's time, while one that starts at the cut belongs to the next side.
    [Test]
    public void HeldMattePortal_CountsAtItsHeldTimeAndImportsOnlyWhatThatTimeCovers()
    {
        var (scene, portal, path) = CreateMattePortalScene();
        scene.Children[0].Length.Value = MediaTime.FromSeconds(4);
        scene.Children[1].Length.Value = MediaTime.FromSeconds(2);
        scene.Children[2].Start.Value = MediaTime.FromSeconds(1);
        scene.Children[2].Length.Value = MediaTime.FromSeconds(3);
        Element next = CreateVideoElement(_root, Path.Combine(_root, "next-matte.mov"));
        next.ZIndex.Value = 3;
        next.Start.Value = MediaTime.FromSeconds(2);
        next.Length.Value = MediaTime.FromSeconds(2);
        next.IsVisibleInOutput.Value = false;
        scene.Children.Add(next);
        portal.Count.Expression = new StringExpression<int>("Time < 2 ? 2 : 0");
        Element incoming = ElementWith(_root, new RectShape(), MediaTime.FromSeconds(2), MediaTime.FromSeconds(2));
        incoming.ZIndex.Value = 1;
        incoming.IsVisibleInOutput.Value = false;
        incoming.EnterTransition.Value = new CrossDissolveTransition { Duration = { Value = MediaTime.FromSeconds(1) } };
        scene.Children.Add(incoming);

        Assert.That(ExportSourceValidator.CollectRenderableSources(scene, MediaTime.FromSeconds(2.25)), Is.EquivalentTo(new[] { path }));
        Assert.That(ExportSourceValidator.CollectRenderableSources(scene, TimeRange.FromSeconds(2.25, 0.25)), Is.EquivalentTo(new[] { path }));
        Assert.That(ExportSourceValidator.CollectRenderableSources(scene, MediaTime.FromSeconds(3)), Is.Empty);
    }

    // The outgoing group holds its last frame past the cut while its portal still draws two inputs: one
    // that ended with it, held at the group's time, and one that spans the cut, drawn at the frame's time.
    // The renderer resolves both mattes at the frame's time, so only the files the mattes switch to at the
    // cut are required.
    [Test]
    public void HeldPortalInputs_ResolveTheirMattesAtTheFramesTime()
    {
        var scene = new Scene(64, 32, string.Empty);
        Element outgoing = ElementWith(_root, new PortalObject { Count = { Value = 2 } }, length: MediaTime.FromSeconds(2));
        Element incoming = ElementWith(_root, new RectShape(), MediaTime.FromSeconds(2), MediaTime.FromSeconds(2));
        incoming.EnterTransition.Value = new CrossDissolveTransition { Duration = { Value = MediaTime.FromSeconds(1) } };
        scene.Children.AddRange([outgoing, incoming]);
        string[] required = [];
        foreach ((string name, MediaTime length, int zIndex) in new[]
                 {
                     ("ended", MediaTime.FromSeconds(2), 1),
                     ("spanning", MediaTime.FromSeconds(4), 2),
                 })
        {
            Element input = ElementWith(_root, new RectShape(), length: length);
            input.ZIndex.Value = zIndex;
            input.MatteSourceKind.Value = MatteSourceKind.Layer;
            input.MatteSourceZIndex.Value = zIndex + 4;
            input.MatteMode.Value = MatteMode.Alpha;
            scene.Children.Add(input);
            foreach ((string clip, MediaTime start) in new[] { ("old", MediaTime.Zero), ("new", MediaTime.FromSeconds(2)) })
            {
                string path = Path.Combine(_root, $"{name}-{clip}-matte.mov");
                Element matte = CreateVideoElement(_root, path);
                matte.ZIndex.Value = zIndex + 4;
                matte.Start.Value = start;
                matte.Length.Value = MediaTime.FromSeconds(2);
                matte.IsVisibleInOutput.Value = false;
                scene.Children.Add(matte);
                if (clip == "new") required = [.. required, path];
            }
        }

        Assert.That(ExportSourceValidator.CollectRenderableSources(scene, MediaTime.FromSeconds(2.25)), Is.EquivalentTo(required));
        Assert.That(ExportSourceValidator.CollectRenderableSources(scene, TimeRange.FromSeconds(2.25, 0.25)), Is.EquivalentTo(required));
    }

    // Two backdrops meet at the cut over a layer that cuts with them, so each side takes that layer at its own
    // time: before the cut the incoming side holds the next shot's first frame, and past it the outgoing side
    // holds the previous shot's last frame. A boundary between a backdrop and anything else takes nothing.
    [Test]
    public void ABackdropPair_RequiresTheShotEachHeldSideTakes()
    {
        string previous = Path.Combine(_root, "previous-shot.mov");
        string next = Path.Combine(_root, "next-shot.mov");
        var scene = new Scene(64, 32, string.Empty);
        Element previousShot = CreateVideoElement(_root, previous);
        previousShot.Length.Value = MediaTime.FromSeconds(2);
        Element nextShot = CreateVideoElement(_root, next);
        nextShot.Start.Value = MediaTime.FromSeconds(2);
        nextShot.Length.Value = MediaTime.FromSeconds(2);
        Element outgoing = ElementWith(_root, new SourceBackdrop(), length: MediaTime.FromSeconds(2));
        outgoing.ZIndex.Value = 1;
        outgoing.ExitTransition.Value = new CrossDissolveTransition { Duration = { Value = MediaTime.FromSeconds(0.5) } };
        Element incoming = ElementWith(_root, new SourceBackdrop(), MediaTime.FromSeconds(2), MediaTime.FromSeconds(2));
        incoming.ZIndex.Value = 1;
        incoming.EnterTransition.Value = new CrossDissolveTransition { Duration = { Value = MediaTime.FromSeconds(0.5) } };
        scene.Children.AddRange([previousShot, nextShot, outgoing, incoming]);

        Assert.Multiple(() =>
        {
            Assert.That(ExportSourceValidator.CollectRenderableSources(scene, MediaTime.FromSeconds(1.9)), Is.EquivalentTo(new[] { previous, next }));
            Assert.That(ExportSourceValidator.CollectRenderableSources(scene, TimeRange.FromSeconds(1.75, 0.25)), Is.EquivalentTo(new[] { previous, next }));
            Assert.That(ExportSourceValidator.CollectRenderableSources(scene, TimeRange.FromSeconds(2, 0.25)), Is.EquivalentTo(new[] { previous, next }));
            Assert.That(ExportSourceValidator.CollectRenderableSources(scene, MediaTime.FromSeconds(2.5)), Is.EquivalentTo(new[] { next }));
        });

        incoming.Objects[0].IsEnabled.Value = false;
        Assert.That(ExportSourceValidator.CollectRenderableSources(scene, MediaTime.FromSeconds(1.9)), Is.EquivalentTo(new[] { previous }));

        // Hidden from the output, the incoming backdrop draws nothing either, so past the cut the outgoing side
        // holds no shot of its own.
        incoming.Objects[0].IsEnabled.Value = true;
        incoming.IsVisibleInOutput.Value = false;
        Assert.That(ExportSourceValidator.CollectRenderableSources(scene, TimeRange.FromSeconds(2, 0.25)), Is.EquivalentTo(new[] { next }));
    }

    [Test]
    public void MattePortalCount_FollowsAnAnimatedPropertyReference()
    {
        var (scene, portal, path) = CreateMattePortalScene();
        var shape = (RectShape)scene.Children[0].Objects[0];
        var animation = new KeyFrameAnimation<float>();
        animation.KeyFrames.Add(new KeyFrame<float> { KeyTime = { Value = MediaTime.Zero }, Value = { Value = 0 } });
        animation.KeyFrames.Add(new KeyFrame<float> { KeyTime = { Value = MediaTime.FromSeconds(0.5) }, Value = { Value = 1 } });
        animation.KeyFrames.Add(new KeyFrame<float> { KeyTime = { Value = MediaTime.FromSeconds(1) }, Value = { Value = 0 } });
        shape.Width.SetKeyFrameAnimation(animation);
        portal.Count.Expression = new StringExpression<int>($"(int)GetProperty<float>(\"{shape.Id.Value}.Width\")");

        Assert.That(ExportSourceValidator.CollectRenderableSources(scene, MediaTime.FromSeconds(0.25)), Is.Empty);
        Assert.That(ExportSourceValidator.CollectRenderableSources(scene, MediaTime.FromSeconds(0.5)), Is.EquivalentTo(new[] { path }));
        Assert.That(ExportSourceValidator.CollectRenderableSources(scene, TimeRange.FromSeconds(0, 1)), Is.EquivalentTo(new[] { path }));
    }

    private (Scene Scene, PortalObject Portal, string Path) CreateMattePortalScene()
    {
        string path = Path.Combine(_root, "expression-matte.mov");
        var scene = new Scene(64, 32, string.Empty);
        Element target = ElementWith(_root, new RectShape());
        target.MatteSourceKind.Value = MatteSourceKind.Layer;
        target.MatteSourceZIndex.Value = 1;
        target.MatteMode.Value = MatteMode.Alpha;
        var portal = new PortalObject();
        Element matte = ElementWith(_root, portal);
        matte.ZIndex.Value = 1;
        matte.IsVisibleInOutput.Value = false;
        Element video = CreateVideoElement(_root, path);
        video.ZIndex.Value = 2;
        video.IsVisibleInOutput.Value = false;
        scene.Children.AddRange([target, matte, video]);
        return (scene, portal, path);
    }

    private Scene EmbedScene(Scene child)
    {
        var root = new Scene(64, 32, string.Empty);
        var drawable = new SceneDrawable();
        drawable.ReferencedScene.Expression = SceneReferenceTestHelper.Create(root, child);
        root.Children.Add(ElementWith(_root, drawable, length: MediaTime.FromSeconds(10)));
        return root;
    }

    // A SceneDrawable renders only the referenced scene's graphics (SceneDrawable.EvaluateGraphics), so
    // a missing image inside it blocks export, but an audio-only Sound the video render never opens must
    // not — even for a full export. A SceneSound (below) is what pulls that scene's audio.
    [Test]
    public void GetMissingPaths_GraphicallyEmbeddedScene_ReportsImageButNotAudioOnlySound()
    {
        string missingImage = Path.Combine(_root, "missing.png");
        string missingSound = Path.Combine(_root, "missing.mp3");

        var childScene = new Scene(1920, 1080, string.Empty)
        {
            Uri = new Uri(Path.Combine(_root, "child.scene")),
        };
        childScene.Children.Add(CreateImageElement(_root, missingImage));
        childScene.Children.Add(CreateSoundElement(_root, missingSound));

        var sceneDrawable = new SceneDrawable();
        var scene = new Scene(1920, 1080, string.Empty)
        {
            Uri = new Uri(Path.Combine(_root, "root.scene")),
        };
        sceneDrawable.ReferencedScene.Expression = SceneReferenceTestHelper.Create(scene, childScene);
        scene.Children.Add(ElementWith(_root, sceneDrawable));

        IReadOnlySet<string> referenced = ExportSourceValidator.CollectRenderableSources(scene, s_wholeScene);
        IReadOnlyList<string> missing = ExportSourceValidator.GetMissingPaths(referenced);

        Assert.That(missing, Is.EqualTo(new[] { missingImage }));
    }

    [TestCase(false)]
    [TestCase(true)]
    public void MatteSources_UseTheConsumerWindow_WithoutHidingAudioOrRecursingCycles(bool cyclic)
    {
        string required = Path.Combine(_root, "early.png");
        string audio = Path.Combine(_root, "hidden.wav");
        var scene = new Scene(64, 32, string.Empty);
        Element early = CreateImageElement(_root, required);
        early.Length.Value = MediaTime.FromSeconds(1);
        early.IsVisibleInOutput.Value = false;
        Element late = CreateImageElement(_root, Path.Combine(_root, "late.png"));
        late.Start.Value = MediaTime.FromSeconds(3);
        late.IsVisibleInOutput.Value = false;
        Element target = ElementWith(_root, new RectShape(), length: MediaTime.FromSeconds(1));
        target.ZIndex.Value = 1;
        target.MatteSourceKind.Value = MatteSourceKind.Layer;
        target.MatteSourceZIndex.Value = 0;
        target.MatteMode.Value = MatteMode.Alpha;
        if (cyclic)
        {
            early.MatteSourceKind.Value = MatteSourceKind.Layer;
            early.MatteSourceZIndex.Value = 1;
            early.MatteMode.Value = MatteMode.Alpha;
        }
        Element sound = CreateSoundElement(_root, audio);
        sound.ZIndex.Value = 2;
        sound.IsVisibleInOutput.Value = false;
        scene.Children.AddRange([early, late, target, sound]);
        Assert.That(ExportSourceValidator.CollectRenderableSources(scene, s_wholeScene),
            Is.EquivalentTo(new[] { required, audio }));
    }

    // An embed renders the referenced scene from its own window start, so a clip before that window is
    // never composed and its missing file must not block export.
    [Test]
    public void CollectRenderableSources_GraphicallyEmbeddedSceneWithStart_ExcludesPreWindowClips()
    {
        string beforeWindow = Path.Combine(_root, "before.png");
        string insideWindow = Path.Combine(_root, "inside.png");

        var childScene = new Scene(1920, 1080, string.Empty)
        {
            Uri = new Uri(Path.Combine(_root, "child.scene")),
            Start = { Value = MediaTime.FromSeconds(5) },
        };
        childScene.Children.Add(CreateImageElement(_root, beforeWindow));
        Element inside = CreateImageElement(_root, insideWindow);
        inside.Start.Value = MediaTime.FromSeconds(5);
        childScene.Children.Add(inside);

        var sceneDrawable = new SceneDrawable();
        var scene = new Scene(1920, 1080, string.Empty)
        {
            Uri = new Uri(Path.Combine(_root, "root.scene")),
        };
        sceneDrawable.ReferencedScene.Expression = SceneReferenceTestHelper.Create(scene, childScene);
        scene.Children.Add(ElementWith(_root, sceneDrawable, length: MediaTime.FromSeconds(10)));

        IReadOnlyList<string> missing = ExportSourceValidator.GetMissingPaths(
            ExportSourceValidator.CollectRenderableSources(scene, s_wholeScene));

        Assert.That(missing, Is.EqualTo(new[] { insideWindow }));
    }

    // A SceneSound renders only the referenced scene's audio (SceneSound.EvaluateAudio), so its missing
    // sound blocks export while the scene's graphics-only image, which this embed never renders, does not.
    [Test]
    public void GetMissingPaths_AudiallyEmbeddedScene_ReportsSoundButNotGraphicsOnlyImage()
    {
        string missingImage = Path.Combine(_root, "missing.png");
        string missingSound = Path.Combine(_root, "missing.mp3");

        var childScene = new Scene(1920, 1080, string.Empty)
        {
            Uri = new Uri(Path.Combine(_root, "child.scene")),
        };
        childScene.Children.Add(CreateImageElement(_root, missingImage));
        childScene.Children.Add(CreateSoundElement(_root, missingSound));

        var sceneSound = new SceneSound();
        var scene = new Scene(1920, 1080, string.Empty)
        {
            Uri = new Uri(Path.Combine(_root, "root.scene")),
        };
        sceneSound.ReferencedScene.Expression = SceneReferenceTestHelper.Create(scene, childScene);
        scene.Children.Add(ElementWith(_root, sceneSound));

        IReadOnlySet<string> referenced = ExportSourceValidator.CollectRenderableSources(scene, s_wholeScene);
        IReadOnlyList<string> missing = ExportSourceValidator.GetMissingPaths(referenced);

        Assert.That(missing, Is.EqualTo(new[] { missingSound }));
    }

    // Same as the graphics case: an audio embed composes the referenced scene from its own window
    // start, so a sound clip before it must not be preflighted.
    [Test]
    public void CollectRenderableSources_AudiallyEmbeddedSceneWithStart_ExcludesPreWindowClips()
    {
        string beforeWindow = Path.Combine(_root, "before.mp3");
        string insideWindow = Path.Combine(_root, "inside.mp3");

        var childScene = new Scene(1920, 1080, string.Empty)
        {
            Uri = new Uri(Path.Combine(_root, "child.scene")),
            Start = { Value = MediaTime.FromSeconds(5) },
        };
        childScene.Children.Add(CreateSoundElement(_root, beforeWindow));
        Element inside = CreateSoundElement(_root, insideWindow);
        inside.Start.Value = MediaTime.FromSeconds(5);
        childScene.Children.Add(inside);

        var sceneSound = new SceneSound();
        var scene = new Scene(1920, 1080, string.Empty)
        {
            Uri = new Uri(Path.Combine(_root, "root.scene")),
        };
        sceneSound.ReferencedScene.Expression = SceneReferenceTestHelper.Create(scene, childScene);
        scene.Children.Add(ElementWith(_root, sceneSound, length: MediaTime.FromSeconds(10)));

        IReadOnlyList<string> missing = ExportSourceValidator.GetMissingPaths(
            ExportSourceValidator.CollectRenderableSources(scene, s_wholeScene));

        Assert.That(missing, Is.EqualTo(new[] { insideWindow }));
    }

    // A disabled element never renders (SceneCompositor.SortLayers gates on IsEnabled), so its missing
    // original must not block export of the rest of the scene.
    [Test]
    public void CollectRenderableSources_SkipsDisabledElement()
    {
        string missingPath = Path.Combine(_root, "missing.mov");

        var scene = new Scene(1920, 1080, string.Empty)
        {
            Uri = new Uri(Path.Combine(_root, "test.scene")),
        };
        Element disabled = CreateVideoElement(_root, missingPath);
        disabled.IsEnabled.Value = false;
        scene.Children.Add(disabled);

        IReadOnlySet<string> referenced = ExportSourceValidator.CollectRenderableSources(scene, s_wholeScene);
        IReadOnlyList<string> missing = ExportSourceValidator.GetMissingPaths(referenced);

        Assert.That(missing, Is.Empty);
    }

    // An element whose time range does not intersect the exported range never renders, so its missing
    // original must not block export.
    [Test]
    public void CollectRenderableSources_SkipsOutOfRangeElement()
    {
        string missingPath = Path.Combine(_root, "missing.mov");

        var scene = new Scene(1920, 1080, string.Empty)
        {
            Uri = new Uri(Path.Combine(_root, "test.scene")),
        };
        Element outOfRange = CreateVideoElement(_root, missingPath);
        outOfRange.Start.Value = MediaTime.FromSeconds(20);
        scene.Children.Add(outOfRange);

        IReadOnlySet<string> referenced = ExportSourceValidator.CollectRenderableSources(scene, s_wholeScene);
        IReadOnlyList<string> missing = ExportSourceValidator.GetMissingPaths(referenced);

        Assert.That(missing, Is.Empty);
    }

    // The single-frame overload includes only elements whose range contains the frame time — the
    // save-frame preflight must not block on sources that are absent at the current frame.
    [Test]
    public void CollectRenderableSources_SingleFrame_OnlyIncludesElementsAtThatTime()
    {
        string atFrame = Path.Combine(_root, "at-frame.mov");
        string laterOnly = Path.Combine(_root, "later-only.mov");

        var scene = new Scene(1920, 1080, string.Empty)
        {
            Uri = new Uri(Path.Combine(_root, "test.scene")),
        };
        Element visible = CreateVideoElement(_root, atFrame);
        visible.Start.Value = MediaTime.Zero;
        visible.Length.Value = MediaTime.FromSeconds(2);
        scene.Children.Add(visible);

        Element later = CreateVideoElement(_root, laterOnly);
        later.Start.Value = MediaTime.FromSeconds(5);
        later.Length.Value = MediaTime.FromSeconds(2);
        scene.Children.Add(later);

        IReadOnlySet<string> referenced =
            ExportSourceValidator.CollectRenderableSources(scene, MediaTime.FromSeconds(1));

        Assert.That(referenced, Is.EquivalentTo(new[] { atFrame }));
    }

    // A disabled clip inside a referenced scene never renders (SceneCompositor.SortLayers gates
    // on IsEnabled within the referenced scene too), so its missing original must not block export while
    // an enabled sibling's missing original still does.
    [Test]
    public void CollectRenderableSources_SkipsDisabledElementInReferencedScene()
    {
        string missingEnabled = Path.Combine(_root, "enabled.png");
        string missingDisabled = Path.Combine(_root, "disabled.png");

        var childScene = new Scene(1920, 1080, string.Empty)
        {
            Uri = new Uri(Path.Combine(_root, "child.scene")),
        };
        childScene.Children.Add(CreateImageElement(_root, missingEnabled));
        Element disabled = CreateImageElement(_root, missingDisabled);
        disabled.IsEnabled.Value = false;
        childScene.Children.Add(disabled);

        var sceneDrawable = new SceneDrawable();
        var scene = new Scene(1920, 1080, string.Empty)
        {
            Uri = new Uri(Path.Combine(_root, "root.scene")),
        };
        sceneDrawable.ReferencedScene.Expression = SceneReferenceTestHelper.Create(scene, childScene);
        scene.Children.Add(ElementWith(_root, sceneDrawable));

        IReadOnlySet<string> referenced = ExportSourceValidator.CollectRenderableSources(scene, s_wholeScene);
        IReadOnlyList<string> missing = ExportSourceValidator.GetMissingPaths(referenced);

        Assert.That(missing, Is.EqualTo(new[] { missingEnabled }));
    }

    // An enabled element can hold a disabled object; the render path (Element.CollectObjects)
    // skips disabled objects before opening media, so a missing file on a disabled object must not
    // block export even though its owning element renders.
    [Test]
    public void CollectRenderableSources_SkipsDisabledObjectInEnabledElement()
    {
        string enabledMissing = Path.Combine(_root, "enabled.mov");
        string disabledMissing = Path.Combine(_root, "disabled.mov");

        SourceVideo enabled = VideoDrawable(enabledMissing);
        SourceVideo disabled = VideoDrawable(disabledMissing);
        disabled.IsEnabled.Value = false;
        Element element = ElementWith(_root, enabled);
        element.AddObject(disabled);
        var scene = new Scene(1920, 1080, string.Empty) { Uri = new Uri(Path.Combine(_root, "test.scene")) };
        scene.Children.Add(element);

        IReadOnlySet<string> referenced = ExportSourceValidator.CollectRenderableSources(scene, s_wholeScene);
        IReadOnlyList<string> missing = ExportSourceValidator.GetMissingPaths(referenced);

        Assert.That(missing, Is.EqualTo(new[] { enabledMissing }));
    }

    // Save-frame renders graphics only (EvaluateGraphics filters CompositionTarget.Audio via
    // Element.CollectObjects), so a missing audio original must not block a still image; a full export
    // (which composes audio) still requires it.
    [Test]
    public void CollectRenderableSources_SingleFrame_ExcludesAudioSourcesButExportIncludesThem()
    {
        string missingVideo = Path.Combine(_root, "missing.mov");
        string missingSound = Path.Combine(_root, "missing.mp3");

        var scene = new Scene(1920, 1080, string.Empty) { Uri = new Uri(Path.Combine(_root, "test.scene")) };
        scene.Children.Add(CreateVideoElement(_root, missingVideo));
        scene.Children.Add(CreateSoundElement(_root, missingSound));

        IReadOnlyList<string> frame = ExportSourceValidator.GetMissingPaths(
            ExportSourceValidator.CollectRenderableSources(scene, MediaTime.Zero));
        IReadOnlyList<string> export = ExportSourceValidator.GetMissingPaths(
            ExportSourceValidator.CollectRenderableSources(scene, s_wholeScene));

        Assert.Multiple(() =>
        {
            Assert.That(frame, Is.EqualTo(new[] { missingVideo }));
            Assert.That(export, Is.EquivalentTo(new[] { missingVideo, missingSound }));
        });
    }

    // Export renders [Scene.Start, Scene.Start + Duration); a preflight range that starts at
    // Scene.Start includes clips in the exported segment and excludes ones entirely before it.
    [Test]
    public void CollectRenderableSources_RangeStartingAtSceneStart_TracksExportedSegment()
    {
        string beforeStart = Path.Combine(_root, "before.mov");
        string inSegment = Path.Combine(_root, "in-segment.mov");

        var scene = new Scene(1920, 1080, string.Empty) { Uri = new Uri(Path.Combine(_root, "test.scene")) };
        Element before = CreateVideoElement(_root, beforeStart);
        before.Start.Value = MediaTime.Zero;
        before.Length.Value = MediaTime.FromSeconds(2);
        scene.Children.Add(before);
        Element inside = CreateVideoElement(_root, inSegment);
        inside.Start.Value = MediaTime.FromSeconds(5);
        inside.Length.Value = MediaTime.FromSeconds(2);
        scene.Children.Add(inside);

        IReadOnlyList<string> missing = ExportSourceValidator.GetMissingPaths(
            ExportSourceValidator.CollectRenderableSources(
                scene, new TimeRange(MediaTime.FromSeconds(5), MediaTime.FromSeconds(5))));

        Assert.That(missing, Is.EqualTo(new[] { inSegment }));
    }

    // An animated Source keyframe is filtered to the render window. For an object value the animator
    // samples the NEXT keyframe's value, so the middle key (missing) governs (0s, 5s]: a window inside
    // that span requires it, while a window entirely after it (sampling the later key) must not.
    [Test]
    public void CollectRenderableSources_FiltersAnimatedSourceKeyframesToRenderWindow()
    {
        string startExisting = Path.Combine(_root, "start.mov");
        string midMissing = Path.Combine(_root, "mid.mov");
        string endExisting = Path.Combine(_root, "end.mov");
        File.WriteAllBytes(startExisting, [1]);
        File.WriteAllBytes(endExisting, [1]);

        var drawable = new SourceVideo();
        var animation = new KeyFrameAnimation<VideoSource?>();
        animation.KeyFrames.Add(new KeyFrame<VideoSource?> { KeyTime = { Value = MediaTime.Zero }, Value = { Value = MakeVideoSource(startExisting) } });
        animation.KeyFrames.Add(new KeyFrame<VideoSource?> { KeyTime = { Value = MediaTime.FromSeconds(5) }, Value = { Value = MakeVideoSource(midMissing) } });
        animation.KeyFrames.Add(new KeyFrame<VideoSource?> { KeyTime = { Value = MediaTime.FromSeconds(10) }, Value = { Value = MakeVideoSource(endExisting) } });
        drawable.Source.SetKeyFrameAnimation(animation);

        Element element = ElementWith(_root, drawable, length: MediaTime.FromSeconds(15));
        var scene = new Scene(1920, 1080, string.Empty) { Uri = new Uri(Path.Combine(_root, "test.scene")) };
        scene.Children.Add(element);

        // [0s, 3s) is inside the mid key's [0s, 5s) span → the missing mid file is required.
        IReadOnlyList<string> inMidSpan = ExportSourceValidator.GetMissingPaths(
            ExportSourceValidator.CollectRenderableSources(scene, new TimeRange(MediaTime.Zero, MediaTime.FromSeconds(3))));
        // [6s, 10s) samples only the end key → the mid file is not required.
        IReadOnlyList<string> afterMid = ExportSourceValidator.GetMissingPaths(
            ExportSourceValidator.CollectRenderableSources(scene, new TimeRange(MediaTime.FromSeconds(6), MediaTime.FromSeconds(4))));

        Assert.Multiple(() =>
        {
            Assert.That(inMidSpan, Is.EqualTo(new[] { midMissing }));
            Assert.That(afterMid, Is.Empty);
        });
    }

    // The visited-scene set is keyed by (scene, target): the same scene embedded once as a
    // SceneDrawable (Graphics) and once as a SceneSound (Audio) must have BOTH facets preflighted, so
    // a Graphics visit must not suppress the Audio one (or vice versa).
    [Test]
    public void GetMissingPaths_SameSceneAsDrawableAndSound_ReportsBothFacets()
    {
        string missingImage = Path.Combine(_root, "missing.png");
        string missingSound = Path.Combine(_root, "missing.mp3");

        var childScene = new Scene(1920, 1080, string.Empty) { Uri = new Uri(Path.Combine(_root, "child.scene")) };
        childScene.Children.Add(CreateImageElement(_root, missingImage));
        childScene.Children.Add(CreateSoundElement(_root, missingSound));

        var sceneDrawable = new SceneDrawable();
        var sceneSound = new SceneSound();
        var scene = new Scene(1920, 1080, string.Empty) { Uri = new Uri(Path.Combine(_root, "root.scene")) };
        sceneSound.ReferencedScene.Expression = SceneReferenceTestHelper.Create(scene, childScene);
        sceneDrawable.ReferencedScene.Expression = SceneReferenceTestHelper.Create(scene, childScene);
        scene.Children.Add(ElementWith(_root, sceneDrawable));
        scene.Children.Add(ElementWith(_root, sceneSound));

        IReadOnlyList<string> missing = ExportSourceValidator.GetMissingPaths(
            ExportSourceValidator.CollectRenderableSources(scene, s_wholeScene));

        Assert.That(missing, Is.EquivalentTo(new[] { missingImage, missingSound }));
    }

    // A SoundGroup renders its child Sounds through SoundGroup.Compose (the audio analogue of a
    // DrawableGroup), so a missing original nested in one must be preflighted, not surface at encode.
    [Test]
    public void GetMissingPaths_ReportsMissingSoundNestedInSoundGroup()
    {
        string missingSound = Path.Combine(_root, "missing.mp3");

        var group = new SoundGroup();
        group.Children.Add(SoundDrawable(missingSound));
        var scene = new Scene(1920, 1080, string.Empty) { Uri = new Uri(Path.Combine(_root, "test.scene")) };
        scene.Children.Add(ElementWith(_root, group));

        IReadOnlyList<string> missing = ExportSourceValidator.GetMissingPaths(
            ExportSourceValidator.CollectRenderableSources(scene, s_wholeScene));

        Assert.That(missing, Is.EqualTo(new[] { missingSound }));
    }

    // Global-clock keyframes use scene time, not element-local time, so a source key sampled inside the
    // exported interval must not be dropped by subtracting the element start; it must still block export.
    [Test]
    public void CollectRenderableSources_GlobalClockAnimatedSource_NotDroppedByLocalWindow()
    {
        string existing = Path.Combine(_root, "existing.mov");
        string missingAtGlobal12 = Path.Combine(_root, "missing.mov");
        File.WriteAllBytes(existing, [1]);

        var drawable = new SourceVideo();
        var animation = new KeyFrameAnimation<VideoSource?> { UseGlobalClock = { Value = true } };
        animation.KeyFrames.Add(new KeyFrame<VideoSource?> { KeyTime = { Value = MediaTime.FromSeconds(11) }, Value = { Value = MakeVideoSource(existing) } });
        animation.KeyFrames.Add(new KeyFrame<VideoSource?> { KeyTime = { Value = MediaTime.FromSeconds(12) }, Value = { Value = MakeVideoSource(missingAtGlobal12) } });
        animation.KeyFrames.Add(new KeyFrame<VideoSource?> { KeyTime = { Value = MediaTime.FromSeconds(13) }, Value = { Value = MakeVideoSource(existing) } });
        drawable.Source.SetKeyFrameAnimation(animation);

        Element element = ElementWith(_root, drawable, MediaTime.FromSeconds(10), MediaTime.FromSeconds(10));
        var scene = new Scene(1920, 1080, string.Empty) { Uri = new Uri(Path.Combine(_root, "test.scene")) };
        scene.Children.Add(element);

        IReadOnlyList<string> missing = ExportSourceValidator.GetMissingPaths(
            ExportSourceValidator.CollectRenderableSources(scene, new TimeRange(MediaTime.FromSeconds(10), MediaTime.FromSeconds(10))));

        Assert.That(missing, Is.EqualTo(new[] { missingAtGlobal12 }));
    }

    // When a property is animated by keyframes, the render samples the animation, not the base
    // Value, so a stale missing base must not block export while the keyframed values exist.
    [Test]
    public void CollectRenderableSources_AnimatedProperty_DoesNotReportOverriddenBaseValue()
    {
        string missingBase = Path.Combine(_root, "old-base.mov");
        string keyframed = Path.Combine(_root, "keyframed.mov");
        File.WriteAllBytes(keyframed, [1]);

        var drawable = new SourceVideo();
        drawable.Source.Value = MakeVideoSource(missingBase);
        var animation = new KeyFrameAnimation<VideoSource?>();
        animation.KeyFrames.Add(new KeyFrame<VideoSource?> { KeyTime = { Value = MediaTime.Zero }, Value = { Value = MakeVideoSource(keyframed) } });
        drawable.Source.SetKeyFrameAnimation(animation);
        Element element = ElementWith(_root, drawable);
        element.Length.Value = MediaTime.FromSeconds(10);
        var scene = new Scene(1920, 1080, string.Empty) { Uri = new Uri(Path.Combine(_root, "test.scene")) };
        scene.Children.Add(element);

