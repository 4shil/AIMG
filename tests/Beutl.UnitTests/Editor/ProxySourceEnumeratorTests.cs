using System.Reflection;
using Beutl.Animation;
using Beutl.Audio;
using Beutl.Composition;
using Beutl.Editor;
using Beutl.Engine;
using Beutl.Engine.Expressions;
using Beutl.Extensibility;
using Beutl.Graphics;
using Beutl.Graphics.AudioVisualizers;
using Beutl.Graphics.Effects;
using Beutl.Graphics3D.Materials;
using Beutl.Graphics3D.Primitives;
using Beutl.Graphics3D.Textures;
using Beutl.Media;
using Beutl.Media.Decoding;
using Beutl.Media.Source;
using Beutl.NodeGraph;
using Beutl.NodeGraph.Composition;
using Beutl.NodeGraph.Nodes;
using Beutl.NodeGraph.Nodes.Group;
using Beutl.ProjectSystem;
using Beutl.UnitTests.TestInfrastructure;

namespace Beutl.UnitTests.Editor;

[TestFixture]
public class ProxySourceEnumeratorTests
{
    [Test]
    public void EnumerateVideoSources_IncludesSourceVideoCurrentAndAnimatedValues()
    {
        var drawable = new SourceVideo();
        drawable.Source.Value = CreateVideoSource("current.mov");
        var animation = new KeyFrameAnimation<VideoSource?>();
        animation.KeyFrames.Add(new KeyFrame<VideoSource?>
        {
            KeyTime = { Value = MediaTime.FromSeconds(1) },
            Value = { Value = CreateVideoSource("animated.mov") },
        });
        drawable.Source.SetKeyFrameAnimation(animation);
        Element element = ElementWith(drawable);

        Assert.That(FileNames(element), Is.EquivalentTo(new[] { "current.mov", "animated.mov" }));
    }

    [Test]
    public void EnumerateVideoSources_IncludesVideoSourceNodeInputs()
    {
        var node = new VideoSourceNode();
        node.Source.Property!.SetValue(CreateVideoSource("node.mov"));
        var drawable = new NodeGraphDrawable();
        drawable.Model.Value!.Nodes.Add(node);
        Element element = ElementWith(drawable);

        Assert.That(FileNames(element), Is.EquivalentTo(new[] { "node.mov" }));
    }

    [Test]
    public void EnumerateVideoSources_IncludesNodeGraphFilterEffectInputs()
    {
        var node = new VideoSourceNode();
        node.Source.Property!.SetValue(CreateVideoSource("fx-node.mov"));
        var graphEffect = new NodeGraphFilterEffect();
        graphEffect.Model.Value!.Nodes.Add(node);

        var drawable = new SourceVideo();
        ((FilterEffectGroup)drawable.FilterEffect.Value!).Children.Add(graphEffect);
        Element element = ElementWith(drawable);

        Assert.That(FileNames(element), Does.Contain("fx-node.mov"));
    }

    [Test]
    public void EnumerateVideoSources_RecursesIntoReferencedScenes()
    {
        Scene childScene = CreateScene("child.scene");
        var childVideo = new SourceVideo();
        childVideo.Source.Value = CreateVideoSource("nested.mov");
        childScene.Children.Add(ElementWith(childVideo));

        var sceneDrawable = new SceneDrawable();
        Element element = ElementWith(sceneDrawable);
        Scene owner = CreateScene("owner.scene");
        owner.Children.Add(element);
        sceneDrawable.ReferencedScene.Expression = SceneReferenceTestHelper.Create(owner, childScene);

        Assert.That(FileNames(element), Is.EquivalentTo(new[] { "nested.mov" }));
    }

    [Test]
    public void EnumerateVideoSources_RecursesIntoDrawableGroupChildren()
    {
        var nested = new SourceVideo();
        nested.Source.Value = CreateVideoSource("grouped.mov");
        var group = new DrawableGroup();
        group.Children.Add(nested);
        Element element = ElementWith(group);

        Assert.That(FileNames(element), Does.Contain("grouped.mov"));
    }

    [Test]
    public void EnumerateVideoSources_RecursesIntoDrawableDecoratorChildren()
    {
        var nested = new SourceVideo();
        nested.Source.Value = CreateVideoSource("decorated.mov");
        var decorator = new DrawableDecorator();
        decorator.Children.Add(nested);
        Element element = ElementWith(decorator);

        Assert.That(FileNames(element), Does.Contain("decorated.mov"));
    }

    // A DrawableTextureSource on a 3D material (Object3D.Material.DiffuseMap) renders its nested Drawable
    // via GetTexture, opening that drawable's files; the media walk must reach a SourceVideo inside it.
    [Test]
    public void EnumerateVideoSources_RecursesIntoDrawableTextureSourceDrawable()
    {
        var video = new SourceVideo();
        video.Source.Value = CreateVideoSource("texture-drawable.mov");
        var textureSource = new DrawableTextureSource();
        textureSource.Drawable.Value = video;
        var material = new BasicMaterial();
        material.DiffuseMap.Value = textureSource;
        var cube = new Cube3D();
        cube.Material.Value = material;
        Element element = ElementWith(cube);

        Assert.That(FileNames(element), Does.Contain("texture-drawable.mov"));
    }

    [Test]
    public void EnumerateVideoSources_RecursesIntoDrawableTimeControllerTarget()
    {
        var nested = new SourceVideo();
        nested.Source.Value = CreateVideoSource("retimed.mov");
        var controller = new DrawableTimeController();
        controller.Target.Value = nested;
        Element element = ElementWith(controller);

        Assert.That(FileNames(element), Does.Contain("retimed.mov"));
    }

    [Test]
    public void EnumerateVideoSources_RecursesIntoDrawablePresenterTarget()
    {
        var nested = new SourceVideo();
        nested.Source.Value = CreateVideoSource("presented.mov");
        var presenter = new DrawablePresenter();
        presenter.Target.Value = nested;
        Element element = ElementWith(presenter);

        Assert.That(FileNames(element), Does.Contain("presented.mov"));
    }

    // The render path skips a disabled nested child (DrawableGroup.OnDraw -> DrawDrawable ->
    // Drawable.Render), so export preflight (skipDisabledElements) must not demand its file either.
    [Test]
    public void EnumerateFileSources_SkipDisabled_ExcludesDisabledDrawableGroupChild()
    {
        var enabled = new SourceVideo();
        enabled.Source.Value = CreateVideoSource("enabled-child.mov");
        var disabled = new SourceVideo { IsEnabled = { Value = false } };
        disabled.Source.Value = CreateVideoSource("disabled-child.mov");
        var group = new DrawableGroup();
        group.Children.Add(enabled);
        group.Children.Add(disabled);
        Element element = ElementWith(group);

        IEnumerable<string> preflight = ProxySourceEnumerator
            .EnumerateFileSources(element, skipDisabledElements: true)
            .OfType<VideoSource>().Select(FileName);
        IEnumerable<string> full = ProxySourceEnumerator
            .EnumerateFileSources(element)
            .OfType<VideoSource>().Select(FileName);

        Assert.Multiple(() =>
        {
            Assert.That(preflight, Does.Contain("enabled-child.mov"));
            Assert.That(preflight, Does.Not.Contain("disabled-child.mov"));
            Assert.That(full, Does.Contain("disabled-child.mov"),
                "without the skip flag a disabled child still contributes a source");
        });
    }

    // A disabled presenter target is not rendered either, so the same skip applies before descending
    // into a DrawablePresenter/DrawableTimeController target.
    [Test]
    public void EnumerateFileSources_SkipDisabled_ExcludesDisabledPresenterTarget()
    {
        var disabled = new SourceVideo { IsEnabled = { Value = false } };
        disabled.Source.Value = CreateVideoSource("disabled-target.mov");
        var presenter = new DrawablePresenter();
        presenter.Target.Value = disabled;
        Element element = ElementWith(presenter);

        Assert.Multiple(() =>
        {
            Assert.That(
                ProxySourceEnumerator.EnumerateFileSources(element, skipDisabledElements: true)
                    .OfType<VideoSource>().Select(FileName),
                Does.Not.Contain("disabled-target.mov"));
            Assert.That(
                ProxySourceEnumerator.EnumerateFileSources(element)
                    .OfType<VideoSource>().Select(FileName),
                Does.Contain("disabled-target.mov"));
        });
    }

    // FilterEffectRenderNode returns its input for a disabled effect, so a media source inside a
    // disabled filter effect never renders; export preflight must not demand its file either.
    [Test]
    public void EnumerateFileSources_SkipDisabled_ExcludesSourceInsideDisabledFilterEffect()
    {
        var node = new VideoSourceNode();
        node.Source.Property!.SetValue(CreateVideoSource("disabled-fx.mov"));
        var graphEffect = new NodeGraphFilterEffect { IsEnabled = { Value = false } };
        graphEffect.Model.Value!.Nodes.Add(node);
        var drawable = new SourceVideo();
        ((FilterEffectGroup)drawable.FilterEffect.Value!).Children.Add(graphEffect);
        Element element = ElementWith(drawable);

        Assert.Multiple(() =>
        {
            Assert.That(
                ProxySourceEnumerator.EnumerateFileSources(element, skipDisabledElements: true)
                    .OfType<VideoSource>().Select(FileName),
                Does.Not.Contain("disabled-fx.mov"));
            Assert.That(
                ProxySourceEnumerator.EnumerateFileSources(element)
                    .OfType<VideoSource>().Select(FileName),
                Does.Contain("disabled-fx.mov"),
                "without the skip flag a disabled filter-effect source still contributes");
        });
    }

    // A presenter can target its own ancestor, so the visited-target set must end the walk. Reflection
    // wires the cycle because the property setter overflows the stack in the Edited-forwarding chain.
    [Test]
    public void EnumerateVideoSources_TerminatesOnPresenterTargetCycle()
    {
        var video = new SourceVideo();
        video.Source.Value = CreateVideoSource("cycled.mov");
        var group = new DrawableGroup();
        group.Children.Add(video);
        var presenter = new DrawablePresenter();
        group.Children.Add(presenter);
        SetPropertyValueSilently(presenter.Target, group);
        Element element = ElementWith(group);

        Assert.That(FileNames(element), Does.Contain("cycled.mov"));
    }

    // A referenced scene is a hierarchical child, so mutually-referencing scenes form a cycle the broad
    // walk must end on. AddChild wires it because the property setter hits the same stack overflow.
    [Test]
    public void EnumerateFileSources_TerminatesOnMutuallyReferencingScenes()
    {
        Scene sceneA = CreateScene("mutual-a.scene");
        Scene sceneB = CreateScene("mutual-b.scene");

        var videoA = new SourceVideo();
        videoA.Source.Value = CreateVideoSource("in-a.mov");
        var referenceToB = new SceneDrawable();
        sceneA.Children.Add(ElementWith(videoA, referenceToB));

        var videoB = new SourceVideo();
        videoB.Source.Value = CreateVideoSource("in-b.mov");
        var referenceToA = new SceneDrawable();
        sceneB.Children.Add(ElementWith(videoB, referenceToA));

        ((IModifiableHierarchical)referenceToB).AddChild(sceneB);
        ((IModifiableHierarchical)referenceToA).AddChild(sceneA);

        IReadOnlySet<string> collected = ProxySourceEnumerator.EnumerateFileSources(sceneA);

        Assert.That(collected.Select(Path.GetFileName), Is.SupersetOf(new[] { "in-a.mov", "in-b.mov" }));
    }

    private static void SetPropertyValueSilently<T>(IProperty<T> property, T value)
    {
        property.GetType()
            .GetField("_currentValue", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(property, value);
    }

    [Test]
    public void EnumerateVideoSources_RecursesIntoFilterEffectPresenterTarget()
    {
        var node = new VideoSourceNode();
        node.Source.Property!.SetValue(CreateVideoSource("presented-fx.mov"));
        var graphEffect = new NodeGraphFilterEffect();
        graphEffect.Model.Value!.Nodes.Add(node);
        var presenter = new FilterEffectPresenter();
        presenter.Target.Value = graphEffect;

        var drawable = new SourceVideo();
        ((FilterEffectGroup)drawable.FilterEffect.Value!).Children.Add(presenter);
        Element element = ElementWith(drawable);

        Assert.That(FileNames(element), Does.Contain("presented-fx.mov"));
    }

    [Test]
    public void EnumerateVideoSources_RecursesIntoDelayAnimationEffectChild()
    {
        var node = new VideoSourceNode();
        node.Source.Property!.SetValue(CreateVideoSource("delayed-fx.mov"));
        var graphEffect = new NodeGraphFilterEffect();
        graphEffect.Model.Value!.Nodes.Add(node);
        var delay = new DelayAnimationEffect();
        ((FilterEffectGroup)delay.Effect.Value!).Children.Add(graphEffect);

        var drawable = new SourceVideo();
        ((FilterEffectGroup)drawable.FilterEffect.Value!).Children.Add(delay);
        Element element = ElementWith(drawable);

        Assert.That(FileNames(element), Does.Contain("delayed-fx.mov"));
    }

    // A windowed presenter visit must not dedupe the shared target for the delay's full walk, which
    // surfaces the overridden base.
    [Test]
    public void EnumerateFileSources_WindowedPresenterDoesNotSuppressDelayFullWalkOfSharedTarget()
    {
        var node = new VideoSourceNode();
        node.Source.Property!.SetValue(CreateVideoSource("full-walk-base.mov"));
        var animation = new KeyFrameAnimation<VideoSource?>();
        animation.KeyFrames.Add(new KeyFrame<VideoSource?>
        {
            KeyTime = { Value = MediaTime.FromSeconds(0.5) },
            Value = { Value = CreateVideoSource("windowed-anim.mov") },
        });
        ((IAnimatablePropertyAdapter<VideoSource?>)node.Source.Property!).Animation = animation;

        var graphEffect = new NodeGraphFilterEffect();
        graphEffect.Model.Value!.Nodes.Add(node);

        // The presenter (windowed, threads localRange) is visited before the delay (remapped full walk),
        // both pointing at the same graphEffect.
        var presenter = new FilterEffectPresenter();
        presenter.Target.Value = graphEffect;
        var delay = new DelayAnimationEffect();
        ((FilterEffectGroup)delay.Effect.Value!).Children.Add(graphEffect);

        var drawable = new SourceVideo();
        var chain = (FilterEffectGroup)drawable.FilterEffect.Value!;
        chain.Children.Add(presenter);
        chain.Children.Add(delay);
        Element element = ElementWith(drawable);

        var window = new TimeRange(MediaTime.Zero, MediaTime.FromSeconds(1));
        IEnumerable<string> names = ProxySourceEnumerator
            .EnumerateFileSources(element, localRange: window)
            .OfType<VideoSource>()
            .Select(FileName);

        // The windowed presenter visit drops the overridden base; only the delay's full walk surfaces it.
        Assert.That(names, Does.Contain("full-walk-base.mov"));
    }

    // Same windowed-then-full-walk hazard as above, but the shared target is a FilterEffectGroup. The
    // group traversal must not be gated by an identity-only visited set: a windowed presenter visit of
    // the group would otherwise suppress the delay's full walk of the same group's children.
    [Test]
    public void EnumerateFileSources_WindowedPresenterDoesNotSuppressDelayFullWalkOfSharedGroup()
    {
        var node = new VideoSourceNode();
        node.Source.Property!.SetValue(CreateVideoSource("group-full-walk-base.mov"));
        var animation = new KeyFrameAnimation<VideoSource?>();
        animation.KeyFrames.Add(new KeyFrame<VideoSource?>
        {
            KeyTime = { Value = MediaTime.FromSeconds(0.5) },
            Value = { Value = CreateVideoSource("group-windowed-anim.mov") },
        });
        ((IAnimatablePropertyAdapter<VideoSource?>)node.Source.Property!).Animation = animation;

        var graphEffect = new NodeGraphFilterEffect();
        graphEffect.Model.Value!.Nodes.Add(node);
        var shared = new FilterEffectGroup();
        shared.Children.Add(graphEffect);

        var presenter = new FilterEffectPresenter();
        presenter.Target.Value = shared;
        var delay = new DelayAnimationEffect();
        delay.Effect.Value = shared;

        var drawable = new SourceVideo();
        var chain = (FilterEffectGroup)drawable.FilterEffect.Value!;
        chain.Children.Add(presenter);
        chain.Children.Add(delay);
        Element element = ElementWith(drawable);

        var window = new TimeRange(MediaTime.Zero, MediaTime.FromSeconds(1));
        IEnumerable<string> names = ProxySourceEnumerator
            .EnumerateFileSources(element, localRange: window)
            .OfType<VideoSource>()
            .Select(FileName);

        Assert.That(names, Does.Contain("group-full-walk-base.mov"));
    }

    [Test]
    public void EnumerateVideoSources_RecursesIntoGroupNodeSubgraph()
    {
        var node = new VideoSourceNode();
        node.Source.Property!.SetValue(CreateVideoSource("group-node.mov"));
        var groupNode = new GroupNode();
        groupNode.Group.Value.Nodes.Add(node);
        var drawable = new NodeGraphDrawable();
        drawable.Model.Value!.Nodes.Add(groupNode);
        Element element = ElementWith(drawable);

        Assert.That(FileNames(element), Does.Contain("group-node.mov"));
    }

    // The video walk must cover all three proxy-aware holders in a single element: a top-level
    // SourceVideo, a VideoSourceNode inside a NodeGraphDrawable, and a SourceVideo inside a
    // referenced scene (with the cycle guard letting the referenced scene's own sources resolve).
    [Test]
    public void EnumerateVideoSources_CoversSourceVideo_AndNodeGraph_AndReferencedScene()
    {
        var video = new SourceVideo();
        video.Source.Value = CreateVideoSource("direct.mov");

        var graphNode = new VideoSourceNode();
        graphNode.Source.Property!.SetValue(CreateVideoSource("graph.mov"));
        var graphDrawable = new NodeGraphDrawable();
        graphDrawable.Model.Value!.Nodes.Add(graphNode);

        Scene referenced = CreateScene("referenced.scene");
        var nestedVideo = new SourceVideo();
        nestedVideo.Source.Value = CreateVideoSource("nested.mov");
        referenced.Children.Add(ElementWith(nestedVideo));

        var sceneDrawable = new SceneDrawable();
        Element element = ElementWith(video, graphDrawable, sceneDrawable);
        Scene owner = CreateScene("owner.scene");
        owner.Children.Add(element);
        sceneDrawable.ReferencedScene.Expression = SceneReferenceTestHelper.Create(owner, referenced);

        Assert.That(
            FileNames(element),
            Is.EquivalentTo(new[] { "direct.mov", "graph.mov", "nested.mov" }));
    }

    // One walk must yield the video, audio, image and node-graph video sources, deduped.
    [Test]
    public void EnumerateFileSources_CoversAllIFileSourceProperties_AndNodeGraphVideo()
    {
        var video = new SourceVideo();
        video.Source.Value = CreateVideoSource("video.mov");

        var sound = new SourceSound();
        sound.Source.Value = CreateSoundSource("audio.mp3");

        var image = new SourceImage();
        image.Source.Value = CreateImageSource("image.png");

        var graphNode = new VideoSourceNode();
        graphNode.Source.Property!.SetValue(CreateVideoSource("graph.mov"));
        var graphDrawable = new NodeGraphDrawable();
        graphDrawable.Model.Value!.Nodes.Add(graphNode);

        // Scene.Children_CollectionChanged dereferences Scene.Uri and Element.Uri, so both must be set.
        Scene scene = CreateScene("covers.scene");
        scene.Children.Add(ElementWith(video, sound, image, graphDrawable));

        IReadOnlySet<string> collected = ProxySourceEnumerator.EnumerateFileSources(scene);

        Assert.That(
            collected.Select(Path.GetFileName),
            Is.SupersetOf(new[] { "video.mov", "audio.mp3", "image.png", "graph.mov" }));
    }

    // The referenced scene stays outside the hierarchy; each reference contributes its render facet.
    [Test]
    public void EnumerateFileSources_CoversImageAndSoundInsideReferencedScene()
    {
        Scene childScene = CreateScene("child.scene");
        var childImage = new SourceImage();
        childImage.Source.Value = CreateImageSource("nested-image.png");
        var childSound = new SourceSound();
        childSound.Source.Value = CreateSoundSource("nested-audio.mp3");
        childScene.Children.Add(ElementWith(childImage, childSound));

        var sceneDrawable = new SceneDrawable();
        var sceneSound = new SceneSound();
        Scene root = CreateScene("root.scene");
        root.Children.Add(ElementWith(sceneDrawable, sceneSound));
        sceneDrawable.ReferencedScene.Expression = SceneReferenceTestHelper.Create(root, childScene);
        sceneSound.ReferencedScene.Expression = SceneReferenceTestHelper.Create(root, childScene);

        IReadOnlySet<string> collected = ProxySourceEnumerator.EnumerateFileSources(root);

        Assert.That(
            collected.Select(Path.GetFileName),
            Is.SupersetOf(new[] { "nested-image.png", "nested-audio.mp3" }));
    }

    // A SceneSound (a Sound, not a Drawable) referencing a scene must also have its nested media
    // enumerated; the deep walk descends Sound references, not just SceneDrawable.
    [Test]
    public void EnumerateFileSources_CoversMediaInsideSceneSoundReference()
    {
        Scene childScene = CreateScene("sound-child.scene");
        var childSound = new SourceSound();
        childSound.Source.Value = CreateSoundSource("scene-sound.mp3");
        childScene.Children.Add(ElementWith(childSound));

        var sceneSound = new SceneSound();
        Scene root = CreateScene("sound-root.scene");
        sceneSound.ReferencedScene.Expression = SceneReferenceTestHelper.Create(root, childScene);
        root.Children.Add(ElementWith(sceneSound));

        IReadOnlySet<string> collected = ProxySourceEnumerator.EnumerateFileSources(root);

        Assert.That(collected.Select(Path.GetFileName), Does.Contain("scene-sound.mp3"));
    }

    // A non-video graph input (ImageSourceNode.Source) is an IPropertyAdapter port, invisible to the
    // broad property walk; the export preflight must still enumerate it.
    [Test]
    public void EnumerateFileSources_CoversImageSourceNodeGraphInput()
    {
        var node = new ImageSourceNode();
        node.Source.Property!.SetValue(CreateImageSource("graph-image.png"));
        var drawable = new NodeGraphDrawable();
        drawable.Model.Value!.Nodes.Add(node);
        Scene root = CreateScene("graph-image.scene");
        root.Children.Add(ElementWith(drawable));

        IReadOnlySet<string> collected = ProxySourceEnumerator.EnumerateFileSources(root);

        Assert.That(collected.Select(Path.GetFileName), Does.Contain("graph-image.png"));
    }

    // EnumerateVideoSources stays video-only: an ImageSourceNode input must not leak into the
    // proxy-eligible video set.
    [Test]
    public void EnumerateVideoSources_ExcludesNonVideoGraphInputs()
    {
        var imageNode = new ImageSourceNode();
        imageNode.Source.Property!.SetValue(CreateImageSource("image.png"));
        var videoNode = new VideoSourceNode();
        videoNode.Source.Property!.SetValue(CreateVideoSource("video.mov"));
        var drawable = new NodeGraphDrawable();
        drawable.Model.Value!.Nodes.Add(imageNode);
        drawable.Model.Value!.Nodes.Add(videoNode);
        Element element = ElementWith(drawable);

        Assert.That(FileNames(element), Is.EquivalentTo(new[] { "video.mov" }));
    }

    // AudioVisualizerDrawable.Source can be a SoundGroup; the graphics render composes the group and
    // its child Sounds, so a nested audio file must be enumerated.
    [Test]
    public void EnumerateFileSources_CoversSoundGroupInsideAudioVisualizer()
    {
        var nestedSound = new SourceSound();
        nestedSound.Source.Value = CreateSoundSource("visualized.mp3");
        var group = new SoundGroup();
        group.Children.Add(nestedSound);
        var visualizer = new AudioSpectrogramDrawable();
        visualizer.Source.Value = group;
        Scene root = CreateScene("visualizer.scene");
        root.Children.Add(ElementWith(visualizer));

        IReadOnlySet<string> collected = ProxySourceEnumerator.EnumerateFileSources(root);

        Assert.That(collected.Select(Path.GetFileName), Does.Contain("visualized.mp3"));
    }

    // A node input whose current value is an EngineObject holding a file source (GeometryShapeNode.Fill
    // set to an ImageBrush) is opened by ToResource at render, so preflight must recurse the value, not
    // only report values that are themselves IFileSource.
    [Test]
    public void EnumerateFileSources_CoversObjectValuedNodeInput()
    {
        var brush = new ImageBrush();
        brush.Source.Value = CreateImageSource("node-fill.png");
        var node = new GeometryShapeNode();
        node.Fill.Property!.SetValue(brush);
        var drawable = new NodeGraphDrawable();
        drawable.Model.Value!.Nodes.Add(node);
        Scene root = CreateScene("node-fill.scene");
        root.Children.Add(ElementWith(drawable));

        IReadOnlySet<string> collected = ProxySourceEnumerator.EnumerateFileSources(root);

        Assert.That(collected.Select(Path.GetFileName), Does.Contain("node-fill.png"));
    }

    [TestCase(false)]
    [TestCase(true)]
    public void LayerOutputAnimationsRespectNodeAndGlobalClocks(bool globalClock)
    {
        var node = new VideoSourceNode();
        node.Source.Property!.SetValue(CreateVideoSource("layer-base.mov"));
        var layer = new LayerInputNode
        {
            IsTimeAnchor = { Value = true },
            TimeRange = { Value = new TimeRange(MediaTime.FromSeconds(5), MediaTime.FromSeconds(10)) }
        };
        var drawable = new NodeGraphDrawable();
        GraphModel graph = drawable.Model.Value!;
        graph.Nodes.AddRange([node, layer]);
        Assert.That(layer.AddNodePort(node.Source, out _), Is.True);
        var output = layer.Items.OfType<LayerInputNode.ILayerInputPort>().Single();
        var animation = new KeyFrameAnimation<VideoSource?> { UseGlobalClock = { Value = globalClock } };
        animation.KeyFrames.Add(new KeyFrame<VideoSource?> { KeyTime = { Value = MediaTime.FromSeconds(1) }, Value = { Value = CreateVideoSource("local-clock.mov") } });
        animation.KeyFrames.Add(new KeyFrame<VideoSource?> { KeyTime = { Value = MediaTime.FromSeconds(6) }, Value = { Value = CreateVideoSource("global-clock.mov") } });
        ((IAnimatablePropertyAdapter<VideoSource?>)output.Property!).Animation = animation;
        Element element = ElementWith(drawable);
        element.Length.Value = MediaTime.FromSeconds(10);
        Scene scene = CreateScene("layer-animation.scene");
        scene.Children.Add(element);
        var window = new TimeRange(MediaTime.FromSeconds(6), MediaTime.Zero);
        string expected = globalClock ? "global-clock.mov" : "local-clock.mov";

        var files = ProxySourceEnumerator.EnumerateFileSources(element, localRange: window, sceneWindow: window)
            .Select(source => Path.GetFileName(source.Uri.LocalPath)).ToArray();
        var missing = Missing(scene, window.Start);

        Assert.Multiple(() =>
        {
            Assert.That(files, Is.EqualTo(new[] { expected }));
            Assert.That(missing.Select(Path.GetFileName), Is.EqualTo(new[] { expected }));
            Assert.That(FileNames(element), Is.EquivalentTo(new[] { "layer-base.mov", "local-clock.mov", "global-clock.mov" }));
        });
    }

    [Test]
    public void LayerObjectOutputsReportTheirNestedMedia()
    {
        var brush = new ImageBrush { Source = { Value = CreateImageSource("layer-object.png") } };
        var node = new GeometryShapeNode();
        node.Fill.Property!.SetValue(brush);
        var layer = new LayerInputNode();
        var drawable = new NodeGraphDrawable();
        GraphModel graph = drawable.Model.Value!;
        graph.Nodes.AddRange([node, layer]);
        Assert.That(layer.AddNodePort(node.Fill, out _), Is.True);
        node.Fill.Property.SetValue(new ImageBrush { Source = { Value = CreateImageSource("stale-object.png") } });
        Element element = ElementWith(drawable);
        Scene scene = CreateScene("layer-object.scene");
        scene.Children.Add(element);

        var files = Files(element);
        var missing = Missing(scene, MediaTime.Zero);

        Assert.That(files, Is.EqualTo(new[] { "layer-object.png" }));
        Assert.That(missing.Select(Path.GetFileName), Is.EqualTo(new[] { "layer-object.png" }));
    }

    [Test]
    public void LayerOutputRemainsDiscoveredUntilItsLastConsumerDisconnects()
    {
        var first = new VideoSourceNode();
        var second = new VideoSourceNode();
        first.Source.Property!.SetValue(CreateVideoSource("shared-layer.mov"));
        second.Source.Property!.SetValue(CreateVideoSource("second-local.mov"));
        var layer = new LayerInputNode();
