using System.Globalization;
using System.Text.Json.Nodes;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Headless.NUnit;
using Avalonia.Input;
using Avalonia.Styling;
using Avalonia.VisualTree;
using Beutl.Animation;
using Beutl.Audio;
using Beutl.Controls;
using Beutl.Controls.PropertyEditors;
using Beutl.Editor;
using Beutl.Editor.Components.ChannelMapProperties.ViewModels;
using Beutl.Editor.Components.ChannelMapProperties.Views;
using Beutl.Editor.Components.ElementPropertyTab.ViewModels;
using Beutl.Editor.Components.ElementPropertyTab.Views;
using Beutl.Editor.Components.PropertyEditors.Services;
using Beutl.Editor.Components.PropertyEditors.Views;
using Beutl.Editor.Components.SoundPannerProperties;
using Beutl.Editor.Components.SoundPannerProperties.ViewModels;
using Beutl.Editor.Components.SoundPannerProperties.Views;
using Beutl.Editor.PropertyEditors;
using Beutl.Editor.Services;
using Beutl.Engine;
using Beutl.Engine.Expressions;
using Beutl.Extensibility;
using Beutl.Language;
using Beutl.Media.Decoding;
using Beutl.Media.Source;
using Beutl.Media.Wave;
using Beutl.ProjectSystem;
using Beutl.PropertyAdapters;
using Beutl.Services.StartupTasks;
using Beutl.Testing.Headless;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Reactive.Bindings;

namespace Beutl.HeadlessUITests;

[TestFixture]
public class SoundPannerEditorTests
{
    private static PropertyEditorExtension[] Extensions => LoadPrimitiveExtensionTask.PrimitiveExtensions
        .OfType<PropertyEditorExtension>().ToArray();

    [AvaloniaTest]
    public async Task CollapsedByDefaultAndToggleExpandsAndCollapsesContent()
    {
        using var host = new PannerHost(SpeakerLayout.Stereo, 2, expand: false);
        var toggle = host.Editor.FindControl<ToggleButton>("expandToggle")!;
        var content = host.Editor.FindControl<Panel>("content")!;
        Assert.That(host.ViewModel.IsExpanded.Value, Is.False);
        Assert.That(toggle.IsChecked, Is.False);
        await WaitForExpansionState(host.Editor, false);
        Assert.That(content.IsEffectivelyVisible, Is.False);
        Assert.That(host.Panner.IsEffectivelyVisible, Is.False);

        HeadlessTestHelpers.Click(toggle);
        await WaitForExpansionState(host.Editor);
        Assert.That(host.ViewModel.IsExpanded.Value, Is.True);
        Assert.That(toggle.IsChecked, Is.True);
        Assert.That(content.IsEffectivelyVisible, Is.True);

        HeadlessTestHelpers.Click(toggle);
        Assert.That(host.ViewModel.IsExpanded.Value, Is.False);
        await WaitForExpansionState(host.Editor, false);
        Assert.That(host.Panner.IsEffectivelyVisible, Is.False);

        HeadlessTestHelpers.Click(toggle);
        Assert.That(host.ViewModel.IsExpanded.Value, Is.True);
        await WaitForExpansionState(host.Editor);
        Assert.That(host.Panner.IsEffectivelyVisible, Is.True);
        Assert.That(host.History.UndoCount, Is.Zero, "Expansion is editor state, not an audio edit.");
    }

    [AvaloniaTest]
    public void IsExpandedRoundTripsThroughJson([Values] bool expanded)
    {
        using var original = new SoundPannerViewModel(PannerAdapters(new SourceSound()));
        original.IsExpanded.Value = expanded;
        var json = new JsonObject();
        original.WriteToJson(json);
        using var restored = new SoundPannerViewModel(PannerAdapters(new SourceSound()));
        restored.IsExpanded.Value = !expanded;
        restored.ReadFromJson(JsonNode.Parse(json.ToJsonString())!.AsObject());
        Assert.That((bool)json[nameof(SoundPannerViewModel.IsExpanded)]!, Is.EqualTo(expanded));
        Assert.That(restored.IsExpanded.Value, Is.EqualTo(expanded));
    }

    [AvaloniaTest]
    public void MissingOrInvalidExpansionStateIsIgnored([Values] bool expanded)
    {
        using var vm = new SoundPannerViewModel(PannerAdapters(new SourceSound()));
        vm.IsExpanded.Value = expanded;
        foreach (string json in new[] { "{}", "{\"IsExpanded\":null}", "{\"IsExpanded\":1}", "{\"IsExpanded\":\"false\"}", "{\"IsExpanded\":{}}" })
        {
            vm.ReadFromJson(JsonNode.Parse(json)!.AsObject());
            Assert.That(vm.IsExpanded.Value, Is.EqualTo(expanded), json);
        }
    }

    [AvaloniaTest]
    [TestCase(280)]
    [TestCase(480)]
    [TestCase(760)]
    public void NestedNumberEditorsAlignWithOtherExpandedProperties(int width)
    {
        using var host = new PannerHost(SpeakerLayout.Stereo, 2, width: width);
        var referenceMenu = new PropertyEditorMenu { DataContext = host.ViewModel.PanEditor.Value };
        var reference = new NumberEditor<float> { Header = "Reference", MenuContent = referenceMenu };
        var border = (Border)host.Window.Content!;
        border.Child = null;
        var rows = new StackPanel
        {
            Children = { host.Editor, new TreeLineDecorator { Child = reference } }
        };
        PropertyEditorGrid.SetIsAlignmentScope(host.Editor, false);
        PropertyEditorGrid.SetIsAlignmentScope(rows, true);
        border.Child = rows;
        HeadlessTestHelpers.Render(3);
        TextBox expected = reference.GetVisualDescendants().OfType<TextBox>().Single();
        foreach (var number in host.Editor.GetVisualDescendants().OfType<NumberEditor<float>>())
        {
            var input = number.GetVisualDescendants().OfType<TextBox>().Single();
            var menu = number.GetVisualDescendants().OfType<PropertyEditorMenu>().Single();
            Assert.That(input.TranslatePoint(default, rows)!.Value.X,
                Is.EqualTo(expected.TranslatePoint(default, rows)!.Value.X).Within(0.01));
            Assert.That(input.Bounds.Width, Is.EqualTo(expected.Bounds.Width).Within(0.01));
            Assert.That(menu.TranslatePoint(default, rows)!.Value.X,
                Is.EqualTo(referenceMenu.TranslatePoint(default, rows)!.Value.X).Within(0.01));
        }
    }

    [AvaloniaTest]
    [TestCase(280)]
    [TestCase(480)]
    [TestCase(760)]
    public void ChannelMapRowsAlignWithNestedPannerEditors(int width)
    {
        using var host = new PannerHost(SpeakerLayout.Surround51, 6,
            sound => sound.ChannelMap.Value = AudioChannelMap.CreateDefault(AudioChannelFormat.Surround51, AudioChannelLayout.Surround51), width);
        var adapter = PropertyAdapterFactory.CreateAdapter(host.Sound.ChannelMap, host.Sound);
        using var map = (ChannelMapEditorViewModel)PropertyEditorResolver.CreateContext(adapter, Extensions, PropertyEditorSurface.Panel)!;
        map.Accept(PropertyEditorTestHost.ServiceVisitor.For(host.History));
        map.IsExpanded.Value = true;
        Assert.That(PropertyEditorHost.TryCreateControl(map, PropertyEditorSurface.Panel, out var control), Is.True);
        control!.DataContext = map;
        var border = (Border)host.Window.Content!;
        border.Child = null;
        var rows = new StackPanel { Children = { control, host.Editor } };
        PropertyEditorGrid.SetIsAlignmentScope(host.Editor, false);
        PropertyEditorGrid.SetIsAlignmentScope(rows, true);
        border.Child = rows;
        host.Window.Height = 900;
        HeadlessTestHelpers.Render(3);
        var inputs = host.Editor.GetVisualDescendants().OfType<NumberEditor<float>>()
            .Select(number => number.GetVisualDescendants().OfType<TextBox>().Single()).ToArray();
        var boxes = control.GetVisualDescendants().OfType<ComboBox>().ToArray();
        Assert.That(boxes, Has.Length.EqualTo(7));
        foreach (Control input in inputs.Cast<Control>().Concat(boxes))
        {
            Assert.That(input.TranslatePoint(default, rows)!.Value.X,
                Is.EqualTo(inputs[0].TranslatePoint(default, rows)!.Value.X).Within(0.01));
            Assert.That(input.Bounds.Width, Is.EqualTo(inputs[0].Bounds.Width).Within(0.01));
        }
    }

    [AvaloniaTest]
    [TestCase(typeof(SourceSound))]
    [TestCase(typeof(SoundGroup))]
    [TestCase(typeof(SceneSound))]
    public void Volume_and_speed_follow_the_source_and_the_panner_the_effects(Type soundType)
    {
        var sound = (Sound)Activator.CreateInstance(soundType)!;
        var contexts = new List<IPropertyEditorContext>();
        PropertyEditorResolver.CreateContexts(PropertyAdapterFactory.CreateAdapters(sound), Extensions, PropertyEditorSurface.Panel, contexts.Add);
        try
        {
            string[] expected = sound switch
            {
                SourceSound => [nameof(SourceSound.Source), nameof(Sound.Gain), nameof(Sound.Speed),
                    nameof(Sound.OffsetPosition), nameof(Sound.Effect), "Panner", nameof(SourceSound.ChannelMap)],
                SoundGroup => [nameof(SoundGroup.Children), nameof(Sound.Gain), nameof(Sound.Effect), "Panner"],
                SceneSound => [nameof(SceneSound.ReferencedScene), nameof(Sound.Gain), nameof(Sound.Speed),
                    nameof(Sound.OffsetPosition), nameof(Sound.Effect), "Panner"],
                _ => throw new ArgumentOutOfRangeException(nameof(soundType))
            };
            Assert.That(contexts.Select(context => context is SoundPannerViewModel
                ? "Panner" : ((PropertyEditorViewModel)context).PropertyAdapter.GetEngineProperty()!.Name), Is.EqualTo(expected));
            Assert.That(contexts.OfType<SoundPannerViewModel>().Single().Sound, Is.SameAs(sound));
        }
        finally { foreach (var context in contexts) context.Dispose(); }
    }

    [AvaloniaTest]
    public void RegistrationReplacesExactlyTheFourSoundEditorsAndRequiresOneCompleteOwner()
    {
        var sound = new SourceSound();
        List<IPropertyAdapter> adapters = [.. PropertyAdapterFactory.CreateAdapters(sound)];
        var contexts = new List<IPropertyEditorContext>();
        PropertyEditorResolver.CreateContexts(adapters, Extensions, PropertyEditorSurface.Panel, contexts.Add);
        try
        {
            Assert.That(contexts.OfType<SoundPannerViewModel>().Count(), Is.EqualTo(1));
            Assert.That(contexts.OfType<PropertyEditorViewModel>().Any(c => IsPannerProperty(c.PropertyAdapter)), Is.False);
            Assert.That(contexts.OfType<PropertyEditorViewModel>().Any(c => ReferenceEquals(c.PropertyAdapter.GetEngineProperty(), sound.Gain)), Is.True);
        }
        finally { foreach (var context in contexts) context.Dispose(); }

        var registration = PropertyEditorResolver.RegistrationsOf(SoundPannerPropertiesExtension.Instance).Single();
        IPropertyAdapter[] first = PannerAdapters(sound);
        IPropertyAdapter[] second = PannerAdapters(new SourceSound());
        Assert.That(registration.Match!([.. first.Take(3), second[3]]), Is.Empty);
        var listItem = new Mock<IPropertyAdapter>();
        listItem.SetupGet(x => x.ImplementedType).Throws<NotSupportedException>();
        Assert.That(registration.Match!([]), Is.Empty);
        Assert.That(registration.Match!([listItem.Object, .. first]), Is.Empty);
        Assert.That(registration.Match!([PropertyAdapterFactory.CreateAdapter(sound.Effect, sound), .. first]), Is.Empty);
        Assert.That(registration.Match!([first[0], listItem.Object, .. first.Skip(1)]), Is.EquivalentTo(first));
    }

    [AvaloniaTest]
    [TestCase(SpeakerLayout.Surround51, 2, 75f)]
    [TestCase(SpeakerLayout.Surround71, 1, 75f)]
    [TestCase(SpeakerLayout.Stereo, 2, 20f)]
    [TestCase(SpeakerLayout.Surround51, 6, 20f)]
    public void DragCommitsBothAxesOnceOrOnlyPanForHorizontalLayouts(SpeakerLayout layout, int channels, float expectedBack)
    {
        using var host = new PannerHost(layout, channels, sound => sound.SurroundPan.Value = 20);
        host.BeginDrag();
        host.Move(25, 40);
        host.Move(60, 75);
        Assert.That(host.History.UndoCount, Is.Zero, "A drag stays pending until release.");
        Assert.That(host.Sound.Pan.Value, Is.EqualTo(60).Within(0.01));
        Assert.That(host.Sound.SurroundPan.Value, Is.EqualTo(expectedBack).Within(0.01));
        host.Release();
        Assert.That(host.History.UndoCount, Is.EqualTo(1));
        Assert.That(host.History.HasPendingOperations, Is.False);
        Assert.That(host.History.PeekUndo()!.DisplayName, Is.EqualTo(CommandNames.EditProperty));
        host.History.Undo();
        Assert.That(host.Sound.Pan.Value, Is.Zero);
        Assert.That(host.Sound.SurroundPan.Value, Is.EqualTo(20));
        host.History.Redo();
        Assert.That(host.Sound.Pan.Value, Is.EqualTo(60).Within(0.01));
        Assert.That(host.Sound.SurroundPan.Value, Is.EqualTo(expectedBack).Within(0.01));
    }

    // The sound plays from 3 to 13 seconds.
    [AvaloniaTest]
    [TestCase(false, -1, 0)]
    [TestCase(true, -1, 0)]
    [TestCase(true, 1, 0)]
    [TestCase(false, 11, 1)]
    [TestCase(true, 14, 1)]
    public void DragOutsideTheSoundsTimeEditsAndDisplaysTheNearestKey(bool global, int seconds, int index)
    {
        using var host = new PannerHost(SpeakerLayout.Surround51, 2, sound =>
        {
            AddKeys(sound.Pan, global, -40, 40);
            AddKeys(sound.SurroundPan, global, 20, 80);
        });
        double origin = global ? 0 : 3;
        host.Time.Value = MediaTime.FromSeconds(origin + seconds);
        HeadlessTestHelpers.Render();
        Assert.That(host.ViewModel.CanDrag.Value, Is.True);
        float expectedPan = index == 0 ? -40 : 40;
        float expectedBack = index == 0 ? 20 : 80;
        Assert.That(host.ViewModel.Pan.Value, Is.EqualTo(expectedPan));
        Assert.That(host.ViewModel.SurroundPan.Value, Is.EqualTo(expectedBack));
        Rect area = host.Panner.PanningBounds;
        Assert.That(host.Panner.PuckCenter.X, Is.EqualTo(area.X + (expectedPan + 100) / 200 * area.Width).Within(0.01));
        Assert.That(host.Panner.PuckCenter.Y, Is.EqualTo(area.Y + expectedBack / 100 * area.Height).Within(0.01));
        var numbers = host.Editor.GetVisualDescendants().OfType<NumberEditor<float>>().ToArray();
        Assert.That(numbers.Single(n => ReferenceEquals(n.DataContext, host.ViewModel.PanEditor.Value)).Value, Is.EqualTo(expectedPan));
        Assert.That(numbers.Single(n => ReferenceEquals(n.DataContext, host.ViewModel.SurroundPanEditor.Value)).Value, Is.EqualTo(expectedBack));
        host.Drag(-60, 35);
        Assert.That(GetKey(host.Sound.Pan, index).Value.Value, Is.EqualTo(-60).Within(0.01));
        Assert.That(GetKey(host.Sound.SurroundPan, index).Value.Value, Is.EqualTo(35).Within(0.01));
        Assert.That(GetKey(host.Sound.Pan, 1 - index).Value.Value, Is.EqualTo(index == 0 ? 40 : -40));
        Assert.That(GetKey(host.Sound.SurroundPan, 1 - index).Value.Value, Is.EqualTo(index == 0 ? 80 : 20));
        Assert.That(host.Sound.Pan.Value, Is.Zero);
        Assert.That(host.Sound.SurroundPan.Value, Is.Zero);
        Assert.That(host.History.UndoCount, Is.EqualTo(1));
        host.History.Undo();
        Assert.That(GetKey(host.Sound.Pan, index).Value.Value, Is.EqualTo(expectedPan));
        Assert.That(GetKey(host.Sound.SurroundPan, index).Value.Value, Is.EqualTo(expectedBack));
        host.Time.Value = MediaTime.FromSeconds(origin);
        HeadlessTestHelpers.Render();
        Assert.That(host.ViewModel.CanDrag.Value, Is.True);
    }

    [AvaloniaTest]
    [TestCase(false, 1, 0f, 50f, 1)]
    [TestCase(false, 3, 40f, 80f, 2)]
    [TestCase(true, 3, 40f, 80f, 2)]
    public void DragBetweenOrAfterTheKeysAddsOneAtThePlayhead(
        bool global, int seconds, float expectedPan, float expectedBack, int index)
    {
        using var host = new PannerHost(SpeakerLayout.Surround51, 2, sound =>
        {
            AddKeys(sound.Pan, global, -40, 40);
            AddKeys(sound.SurroundPan, global, 20, 80);
        });
        host.Time.Value = MediaTime.FromSeconds((global ? 0 : 3) + seconds);
        HeadlessTestHelpers.Render();
        Assert.That(host.ViewModel.Pan.Value, Is.EqualTo(expectedPan).Within(0.01));
        Assert.That(host.ViewModel.SurroundPan.Value, Is.EqualTo(expectedBack).Within(0.01));

        host.Drag(-60, 35);

        foreach ((IExpressionProperty<float> property, float value, float[] others) in new[]
                 {
                     (host.Sound.Pan, -60f, new[] { -40f, 40f }), (host.Sound.SurroundPan, 35f, [20f, 80f])
                 })
        {
            KeyFrame<float> added = GetKey(property, index);
            Assert.That(property.GetKeyFrameAnimation()!.KeyFrames, Has.Count.EqualTo(3));
            Assert.That(added.KeyTime.Value, Is.EqualTo(MediaTime.FromSeconds(seconds)));
            Assert.That(added.Value.Value, Is.EqualTo(value).Within(0.01));
            Assert.That(property.GetKeyFrameAnimation()!.KeyFrames.Where(key => key != added).Select(key => key.Value),
                Is.EqualTo(others));
        }

        Assert.That(host.History.UndoCount, Is.EqualTo(1));
        host.History.Undo();
        Assert.That(host.Sound.Pan.GetKeyFrameAnimation()!.KeyFrames, Has.Count.EqualTo(2));
        Assert.That(host.ViewModel.Pan.Value, Is.EqualTo(expectedPan).Within(0.01));
        Assert.That(host.ViewModel.SurroundPan.Value, Is.EqualTo(expectedBack).Within(0.01));
    }

    [AvaloniaTest]
    public void APlayheadWithinAKeysFrameEditsThatKey()
    {
        using var host = new PannerHost(SpeakerLayout.Surround51, 2, sound =>
        {
            AddKeys(sound.Pan, global: false, -40, 40);
            AddKeys(sound.SurroundPan, global: false, 20, 80);
        });

        // A millisecond past the first key, which lies at the element's start, is still its frame.
        host.Time.Value = MediaTime.FromSeconds(3.001);
        HeadlessTestHelpers.Render();

        Assert.That(host.ViewModel.Pan.Value, Is.EqualTo(-40));
        host.Drag(-60, 35);
        Assert.That(GetKey(host.Sound.Pan, 0).Value.Value, Is.EqualTo(-60).Within(0.01));
        Assert.That(GetKey(host.Sound.Pan, 1).Value.Value, Is.EqualTo(40));
    }

    [AvaloniaTest]
    public void KeyFrameCollectionChangesRefreshThePuckWithoutSeeking([Values] bool surround, [Values] bool last)
    {
        using var host = new PannerHost(SpeakerLayout.Surround51, 2,
            sound => AddKeys(surround ? sound.SurroundPan : sound.Pan, false, 10, 90));
        var property = surround ? host.Sound.SurroundPan : host.Sound.Pan;
        var animation = property.GetKeyFrameAnimation()!;
        var time = MediaTime.FromSeconds(last ? 5 : 3);
        host.Time.Value = time;
        AssertDisplayed(last ? 90 : 10);

        AnimationOperations.RemoveKeyFrame(animation, animation.KeyFrames[last ? 1 : 0], NullLogger.Instance);
        AssertDisplayed(last ? 10 : 90);

        var added = new KeyFrame<float>
        {
            KeyTime = { Value = animation.ToLocal(time) },
            Value = { Value = 45 }
        };
        animation.KeyFrames.Add(added, out _);
        AssertDisplayed(45);
        host.Drag(60, 65);
        Assert.That(added.Value.Value, Is.EqualTo(surround ? 65 : 60).Within(0.01));
        Assert.That(animation.KeyFrames.Single(k => !ReferenceEquals(k, added)).Value, Is.EqualTo(last ? 10f : 90f));

        void AssertDisplayed(float value)
        {
            HeadlessTestHelpers.Render();
            Assert.That(host.Time.Value, Is.EqualTo(time));
            Assert.That(surround ? host.ViewModel.SurroundPan.Value : host.ViewModel.Pan.Value, Is.EqualTo(value));
            Rect area = host.Panner.PanningBounds;
            Assert.That(surround ? host.Panner.PuckCenter.Y : host.Panner.PuckCenter.X,
                Is.EqualTo(surround ? area.Y + value / 100 * area.Height : area.X + (value + 100) / 200 * area.Width).Within(0.01));
        }
    }

    [AvaloniaTest]
    public void KeyFrameCollectionSubscriptionsFollowAnimationReplacementAndRemoval([Values] bool surround)
    {
        using var host = new PannerHost(SpeakerLayout.Surround51, 2, sound =>
        {
            var property = surround ? sound.SurroundPan : sound.Pan;
            property.Value = 7;
            AddKeys(property, false, 10, 90);
        });
        var property = surround ? host.Sound.SurroundPan : host.Sound.Pan;
        var displayed = surround ? host.ViewModel.SurroundPan : host.ViewModel.Pan;
        AddKeys(property, false, 30, 70);
        Assert.That(displayed.Value, Is.EqualTo(30));
        var replacement = property.GetKeyFrameAnimation()!;
        AnimationOperations.RemoveKeyFrame(replacement, replacement.KeyFrames[0], NullLogger.Instance);
        Assert.That(displayed.Value, Is.EqualTo(70));

        property.SetKeyFrameAnimation(null);
        Assert.That(displayed.Value, Is.EqualTo(7));
        AddKeys(property, false, 20, 80);
        var reattached = property.GetKeyFrameAnimation()!;
        AnimationOperations.RemoveKeyFrame(reattached, reattached.KeyFrames[0], NullLogger.Instance);
        Assert.That(displayed.Value, Is.EqualTo(80));
        Assert.That(host.Time.Value, Is.EqualTo(MediaTime.FromSeconds(3)));
    }

    [AvaloniaTest]
    [TestCase(false)]
    [TestCase(true)]
    public void AnExpressionDisablesDraggingAndShowsItsEvaluatedValue(bool surround)
    {
        using var host = new PannerHost(SpeakerLayout.Surround51, 2, sound =>
        {
            var property = surround ? sound.SurroundPan : sound.Pan;
            AddKeys(property, false, 10, 90);
            property.Value = 7;
            property.Expression = new StringExpression<float>("(float)Time * 10");
        });
        Assert.That(host.ViewModel.CanDrag.Value, Is.False);
        // Expression time is local to the element, which starts at 3s.
        Assert.That(surround ? host.ViewModel.SurroundPan.Value : host.ViewModel.Pan.Value, Is.Zero);
        host.Time.Value = MediaTime.FromSeconds(4);
        HeadlessTestHelpers.Render();
        Assert.That(surround ? host.ViewModel.SurroundPan.Value : host.ViewModel.Pan.Value, Is.EqualTo(10));
        host.Drag(70, 90);
        var editedProperty = surround ? host.Sound.SurroundPan : host.Sound.Pan;
        Assert.That(editedProperty.Value, Is.EqualTo(7));
        Assert.That(GetKey(editedProperty, 0).Value.Value, Is.EqualTo(10));
        Assert.That(GetKey(editedProperty, 1).Value.Value, Is.EqualTo(90));
        Assert.That(host.History.UndoCount, Is.Zero);
        Assert.That(host.History.HasPendingOperations, Is.False);
    }

    [AvaloniaTest]
    [TestCase(SpeakerLayout.Surround51)]
    [TestCase(SpeakerLayout.Surround71)]
    public void GainEditsAndSeekingDoNotReadTheClipLayout(SpeakerLayout layout)
    {
        int calls = 0;
        var probe = new Mock<Sound> { CallBase = true };
        probe.Setup(s => s.GetClipLayout(It.IsAny<AudioChannelLayout>(), It.IsAny<MediaTime>(), It.IsAny<DecoderRegistry>())).Returns(() =>
        {
            calls++;
            return AudioChannelLayout.Stereo;
        });
        Sound sound = probe.Object;
        var project = new Project();
        var scene = new Scene { ChannelLayout = { Value = layout } };
        var element = new Element { Objects = { sound } };
        scene.Children.Add(element);
        project.Items.Add(scene);
        ((IModifiableHierarchical)new ComponentTestRoot()).AddChild(project);
        using var vm = new SoundPannerViewModel(PannerAdapters(sound));
        int initialCalls = calls;
        Assert.That(initialCalls, Is.GreaterThan(0));

        for (int i = 0; i < 10; i++) sound.Gain.Value = 50 + i;
        sound.Pan.Value = 20;
        sound.SurroundPan.Value = 30;
        element.Start.Value = MediaTime.FromSeconds(3);
        for (int i = 0; i < 10; i++) vm.CurrentTime.Value = MediaTime.FromSeconds(i);
        element.IsLocked.Value = true;
        element.IsLocked.Value = false;
        Assert.That(calls, Is.EqualTo(initialCalls));
        Assert.That(vm.Pan.Value, Is.EqualTo(20));
        Assert.That(vm.SurroundPan.Value, Is.EqualTo(30));

        scene.ChannelLayout.Value = layout == SpeakerLayout.Surround51 ? SpeakerLayout.Surround71 : SpeakerLayout.Surround51;
        Assert.That(calls, Is.EqualTo(initialCalls + 1));
    }

    [AvaloniaTest]
    [TestCase(SpeakerLayout.Surround51, 2, false)]
    [TestCase(SpeakerLayout.Stereo, 2, false)]
    [TestCase(SpeakerLayout.Surround51, 6, false)]
    [TestCase(SpeakerLayout.Surround51, 2, true)]
    public void DoubleClickResetsBothAxesInOneUndoStep(SpeakerLayout layout, int channels, bool animated)
    {
        using var host = new PannerHost(layout, channels, sound =>
        {
            if (animated)
            {
                AddKeys(sound.Pan, false, 45, 80);
                AddKeys(sound.SurroundPan, false, 65, 90);
            }
            else
            {
                sound.Pan.Value = 45;
                sound.SurroundPan.Value = 65;
            }
        });
        Point point = host.Panner.TranslatePoint(host.Panner.PuckCenter, host.Window)!.Value;
        host.Window.MouseMove(point);
        for (int i = 0; i < 2; i++)
        {
            host.Window.MouseDown(point, MouseButton.Left);
            host.Window.MouseUp(point, MouseButton.Left);
            if (i == 0) Assert.That(host.History.UndoCount, Is.Zero);
        }
        Assert.That(host.ViewModel.Pan.Value, Is.Zero);
        Assert.That(host.ViewModel.SurroundPan.Value, Is.Zero);
        Assert.That(host.History.UndoCount, Is.EqualTo(1));
        host.History.Undo();
        Assert.That(host.ViewModel.Pan.Value, Is.EqualTo(45));
        Assert.That(host.ViewModel.SurroundPan.Value, Is.EqualTo(65));
        if (animated)
        {
            Assert.That(GetKey(host.Sound.Pan, 1).Value.Value, Is.EqualTo(80));
