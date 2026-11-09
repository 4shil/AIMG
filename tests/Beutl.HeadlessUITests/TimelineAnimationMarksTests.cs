using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.NUnit;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Styling;
using Avalonia.VisualTree;
using Beutl.Animation;
using Beutl.Animation.Easings;
using Beutl.Editor;
using Beutl.Editor.Components.GraphEditorTab.ViewModels;
using Beutl.Editor.Components.Helpers;
using Beutl.Editor.Components.PropertyEditors.ViewModels;
using Beutl.Editor.Components.TimelineTab.ViewModels;
using Beutl.Editor.Components.TimelineTab.Views;
using Beutl.Engine;
using Beutl.Engine.Expressions;
using Beutl.Extensibility;
using Beutl.Graphics.Shapes;
using Beutl.Graphics.Transformation;
using Beutl.Language;
using Beutl.Media;
using Beutl.NodeGraph;
using Beutl.NodeGraph.Nodes;
using Beutl.ProjectSystem;
using Beutl.PropertyAdapters;
using Beutl.Testing.Headless;
using FluentAvalonia.UI.Controls;
using Microsoft.Extensions.DependencyInjection;
using GraphicsPoint = Beutl.Graphics.Point;

namespace Beutl.HeadlessUITests;

// Keyframe marks on clips, the animation menu that opens their inline layers, and the values the layers draw.
[TestFixture]
public class TimelineAnimationMarksTests
{
    private static readonly MediaTime s_start = MediaTime.FromSeconds(1);

    private static KeyFrameAnimation<T> Animation<T>(params (double Seconds, T Value)[] keys)
    {
        var animation = new KeyFrameAnimation<T>();
        foreach ((double seconds, T value) in keys)
        {
            animation.KeyFrames.Add(new KeyFrame<T>
            {
                KeyTime = { Value = MediaTime.FromSeconds(seconds) },
                Value = { Value = value },
                Easing = { Value = new SplineEasing() }
            });
        }

        return animation;
    }

    // A rectangle whose width has keys at 0.5 s and 1.5 s of its own time, whose position, a pair of properties, has keys
    // at 1 s, and whose fill's opacity has a key on the scene's clock at 2.75 s, 1.75 s into a clip that starts at 1 s.
    private static RectShape CreateAnimatedShape()
    {
        var shape = new RectShape();
        shape.Width.SetKeyFrameAnimation(Animation((0.5, 100f), (1.5, 300f)));
        var translate = new TranslateTransform();
        translate.X.SetKeyFrameAnimation(Animation((1.0, 0f)));
        translate.Y.SetKeyFrameAnimation(Animation((1.0, 50f)));
        shape.Transform.Value = translate;
        var fill = new SolidColorBrush(Colors.Orange);
        KeyFrameAnimation<float> opacity = Animation((2.75, 40f));
        opacity.UseGlobalClock.Value = true;
        fill.Opacity.SetKeyFrameAnimation(opacity);
        shape.Fill.Value = fill;
        return shape;
    }

    private static ElementDescription Clip(Func<EngineObject> create, double startSeconds = 1, double lengthSeconds = 4, int layer = 0)
        => new(MediaTime.FromSeconds(startSeconds), MediaTime.FromSeconds(lengthSeconds), layer,
            new ElementSource.EngineObject(create));

    private static MediaTime[] Seconds(params double[] seconds) => [.. seconds.Select(MediaTime.FromSeconds)];

    private static HistoryManager History(TimelineTestHost host)
        => host.Model.EditorContext.GetRequiredService<HistoryManager>();

    private static ElementView ViewOf(TimelineTestHost host, Element element)
        => host.View.GetVisualDescendants().OfType<ElementView>()
            .Single(view => view.DataContext is ElementViewModel model && model.Model == element);

    [AvaloniaTest]
    public async Task The_marks_hold_each_key_time_of_the_objects_from_the_clip_start_once()
    {
        using TimelineTestHost host = await TimelineTestHost.CreateAsync(
            "animation-marks-times", MediaTime.FromSeconds(10), [Clip(CreateAnimatedShape)]);
        HeadlessTestHelpers.Render(5);
        Element element = host.Scene.Children.Single();
        ElementViewModel model = host.Model.FindViewModelFor(element)!;
        ElementView view = ViewOf(host, element);

        IReadOnlyList<MediaTime> times = model.KeyFrameMarkTimes.Value;
        var keyFrameMarks = view.FindControl<ElementKeyFrameMarks>("keyFrameMarks")!;
        Border clip = view.FindControl<Border>("border")!;
        var name = view.FindControl<Avalonia.Controls.TextBlock>("textBlock")!;
        var plate = view.FindControl<Border>("namePlate")!;
        Assert.Multiple(() =>
        {
            // The two keys of the position are at one time, and the fill's key on the scene's clock is 1.75 s into the clip.
            Assert.That(times, Is.EqualTo(Seconds(0.5, 1, 1.5, 1.75)));
            Assert.That(keyFrameMarks.Times, Is.SameAs(times));
            // The marks span the clip's border too, so a time is at the x it has on the clip, the clip's end included.
            Assert.That(keyFrameMarks.Bounds.Width, Is.EqualTo(clip.Bounds.Width).Within(0.01));
            Assert.That(keyFrameMarks.TranslatePoint(default, clip)!.Value.X, Is.EqualTo(0).Within(0.01));
            Assert.That(name.TranslatePoint(default, clip)!.Value.X,
                Is.EqualTo(clip.BorderThickness.Left + plate.Margin.Left + plate.Padding.Left).Within(0.01));
        });
    }

    [AvaloniaTest]
    public async Task The_marks_follow_keys_added_moved_and_removed_including_keys_under_expressions()
    {
        RectShape? shape = null;
        using TimelineTestHost host = await TimelineTestHost.CreateAsync(
            "animation-marks-edits", MediaTime.FromSeconds(10), [Clip(() => shape = CreateAnimatedShape())]);
        HeadlessTestHelpers.Render(5);
        Element element = host.Scene.Children.Single();
        ElementViewModel model = host.Model.FindViewModelFor(element)!;
        HistoryManager history = History(host);
        var width = (KeyFrameAnimation<float>)shape!.Width.GetKeyFrameAnimation()!;

        // An added key raises no Edited, only the list of keys changes.
        history.ExecuteInTransaction(() => width.KeyFrames.Add(new KeyFrame<float>
        {
            KeyTime = { Value = MediaTime.FromSeconds(3) },
            Value = { Value = 10 }
        }), "add");
        HeadlessTestHelpers.Settle();
        Assert.That(model.KeyFrameMarkTimes.Value, Is.EqualTo(Seconds(0.5, 1, 1.5, 1.75, 3)));

        history.ExecuteInTransaction(() => width.KeyFrames[0].KeyTime.Value = MediaTime.FromSeconds(0.25), "move");
        HeadlessTestHelpers.Settle();
        Assert.That(model.KeyFrameMarkTimes.Value, Is.EqualTo(Seconds(0.25, 1, 1.5, 1.75, 3)));

        history.ExecuteInTransaction(() => width.KeyFrames.RemoveAt(2), "remove a key");
        HeadlessTestHelpers.Settle();
        Assert.That(model.KeyFrameMarkTimes.Value, Is.EqualTo(Seconds(0.25, 1, 1.5, 1.75)));

        // Moving the clip moves keys on its own clock with it, and leaves a key on the scene's clock where it is.
        history.ExecuteInTransaction(() => element.Start.Value = MediaTime.FromSeconds(2), "move the clip");
        HeadlessTestHelpers.Settle();
        Assert.That(model.KeyFrameMarkTimes.Value, Is.EqualTo(Seconds(0.25, 0.75, 1, 1.5)));

        history.ExecuteInTransaction(() => shape.Width.SetKeyFrameAnimation(null), "remove the animation");
        history.ExecuteInTransaction(() => ((TranslateTransform)shape.Transform.Value!).X.SetKeyFrameAnimation(null), "x");
        history.ExecuteInTransaction(() => ((TranslateTransform)shape.Transform.Value!).Y.SetKeyFrameAnimation(null), "y");
        history.ExecuteInTransaction(() => ((SolidColorBrush)shape.Fill.Value!).Opacity.SetKeyFrameAnimation(null), "fill");
        HeadlessTestHelpers.Settle();
        Assert.That(model.KeyFrameMarkTimes.Value, Is.Empty);

        // Removing the last key leaves the animation in place, which counts for nothing until a key comes back.
        var empty = new KeyFrameAnimation<float>();
        history.ExecuteInTransaction(() => shape.Width.SetKeyFrameAnimation(empty), "empty");
        HeadlessTestHelpers.Settle();
        Assert.Multiple(() =>
        {
            Assert.That(model.KeyFrameMarkTimes.Value, Is.Empty);
            Assert.That(model.GetAnimationMenu(), Is.Empty);
        });
        history.ExecuteInTransaction(() => empty.KeyFrames.Add(new KeyFrame<float>
        {
            KeyTime = { Value = MediaTime.FromSeconds(0.5) },
            Value = { Value = 1 }
        }), "first key");
        HeadlessTestHelpers.Settle();
        Assert.Multiple(() =>
        {
            Assert.That(model.KeyFrameMarkTimes.Value, Is.EqualTo(Seconds(0.5)));
            Assert.That(model.GetAnimationMenu().Select(row => row.Adapter.GetEngineProperty()),
                Is.EqualTo(new[] { shape.Width }));
        });
        history.ExecuteInTransaction(() => shape.Width.SetKeyFrameAnimation(null), "remove it again");
        HeadlessTestHelpers.Settle();

        history.ExecuteInTransaction(() => shape.Opacity.Expression = Expression.Create<float>("50"), "expression");
        HeadlessTestHelpers.Settle();
        Assert.That(model.KeyFrameMarkTimes.Value, Is.Empty);

        // Keys added under the expression (#4458) show as keys too.
        history.ExecuteInTransaction(() => shape.Opacity.SetKeyFrameAnimation(Animation((2.0, 0f))), "keys under it");
        HeadlessTestHelpers.Settle();
        Assert.Multiple(() =>
        {
            Assert.That(model.KeyFrameMarkTimes.Value, Is.EqualTo(Seconds(2)));
            Assert.That(model.GetAnimationMenu().Select(row => row.Adapter.GetEngineProperty()),
                Is.EqualTo(new[] { shape.Opacity }));
        });
    }

    [AvaloniaTest]
    public async Task An_edit_reads_the_marks_of_its_own_clip_only_and_a_clip_off_screen_reads_none()
    {
        RectShape? first = null;
        RectShape? second = null;
        RectShape? far = null;
        using TimelineTestHost host = await TimelineTestHost.CreateAsync(
            "animation-marks-scope", MediaTime.FromSeconds(120),
            [
                Clip(() => first = CreateAnimatedShape(), layer: 0),
                Clip(() => second = CreateAnimatedShape(), layer: 1),
                Clip(() => far = CreateAnimatedShape(), startSeconds: 100, layer: 2),
            ]);
        HeadlessTestHelpers.Render(5);
        ElementViewModel firstModel = host.Model.FindViewModelFor((Element)first!.HierarchicalParent!)!;
        ElementViewModel secondModel = host.Model.FindViewModelFor((Element)second!.HierarchicalParent!)!;
        // Off screen it has a view model, but no clip to show marks on.
        ElementViewModel farModel = host.Model.GetViewModelFor((Element)far!.HierarchicalParent!)!;
        int firstReads = firstModel.AnimationMarksReadCount;
        int secondReads = secondModel.AnimationMarksReadCount;
        HistoryManager history = History(host);

        history.ExecuteInTransaction(() => first.Width.GetKeyFrameAnimation()!.KeyFrames[0].KeyTime.Value = MediaTime.FromSeconds(0.25), "first");
        history.ExecuteInTransaction(() => far.Width.GetKeyFrameAnimation()!.KeyFrames[0].KeyTime.Value = MediaTime.FromSeconds(0.25), "far");
        HeadlessTestHelpers.Settle();

        Assert.Multiple(() =>
        {
            Assert.That(firstReads, Is.GreaterThan(0));
            Assert.That(firstModel.AnimationMarksReadCount, Is.EqualTo(firstReads + 1));
            Assert.That(firstModel.KeyFrameMarkTimes.Value[0], Is.EqualTo(MediaTime.FromSeconds(0.25)));
            Assert.That(secondModel.AnimationMarksReadCount, Is.EqualTo(secondReads));
            Assert.That(farModel.AnimationMarksReadCount, Is.Zero);
        });
    }

    [AvaloniaTest]
    public async Task The_animation_menu_opens_and_closes_inline_layers_without_doubling_them()
    {
        RectShape? shape = null;
        using TimelineTestHost host = await TimelineTestHost.CreateAsync(
            "animation-marks-menu", MediaTime.FromSeconds(10), [Clip(() => shape = CreateAnimatedShape())]);
        HeadlessTestHelpers.Render(5);
        Element element = host.Scene.Children.Single();
        ElementView view = ViewOf(host, element);
        var translate = (TranslateTransform)shape!.Transform.Value!;
        var fill = (SolidColorBrush)shape.Fill.Value!;
        PropertyPair pair = PropertyPair.Find(translate.X)!;
        var widthAdapter = new AnimatablePropertyAdapter<float>((AnimatableProperty<float>)shape.Width, shape);
        var opacityAdapter = new AnimatablePropertyAdapter<float>((AnimatableProperty<float>)fill.Opacity, fill);

        (FAMenuFlyoutItem ShowAll, FAToggleMenuFlyoutItem[] Toggles) Open()
        {
            var flyout = (FAMenuFlyout)view.FindControl<Border>("border")!.ContextFlyout!;
            flyout.Hide();
            flyout.ShowAt(view);
            HeadlessTestHelpers.Render(3);
            var menu = view.FindControl<FAMenuFlyoutSubItem>("animationMenu")!;
            Assert.That(menu.Items.OfType<FAMenuFlyoutSubItem>(), Is.Empty);
            return (menu.Items.OfType<FAMenuFlyoutItem>().First(), menu.Items.OfType<FAToggleMenuFlyoutItem>().ToArray());
        }

        void Click(FAMenuFlyoutItem item)
        {
            item.RaiseEvent(new RoutedEventArgs(FAMenuFlyoutItem.ClickEvent));
            HeadlessTestHelpers.Settle();
        }

        string rect = TypeDisplayHelpers.GetLocalizedName(typeof(RectShape));
        string width = $"{rect} › {PropertyPair.Find(shape.Width)!.DisplayName} › {widthAdapter.DisplayName}";
        string fillPath = $"{rect} › {Property.GetLocalizedName(shape.Fill)}";
        string transformPath = $"{rect} › {Property.GetLocalizedName(shape.Transform)}";
        try
        {
            (FAMenuFlyoutItem showAll, FAToggleMenuFlyoutItem[] toggles) = Open();
            Assert.Multiple(() =>
            {
                Assert.That(showAll.Text, Is.EqualTo(Strings.ShowAllAnimations));
                Assert.That(showAll.IsEnabled, Is.True);
                Assert.That(toggles.Select(item => item.Text), Is.EqualTo(new[]
                {
                    width,
                    $"{fillPath} › {opacityAdapter.DisplayName}",
                    $"{transformPath} › {pair.DisplayName}",
                }));
                Assert.That(toggles.Select(item => item.IsChecked), Is.All.False);
            });

            Click(toggles[0]);
            InlineAnimationLayerViewModel widthLayer = host.Model.Inlines.Single();
            Assert.That(widthLayer.Property.GetEngineProperty(), Is.SameAs(shape.Width));
            // The property tab's menu makes an adapter of its own, which must find the layer already open.
            host.Model.AttachInline(widthAdapter, element);
            Assert.That(host.Model.Inlines, Has.Count.EqualTo(1));

            (showAll, toggles) = Open();
            Assert.That(toggles.Select(item => item.IsChecked), Is.EqualTo(new[] { true, false, false }));
            Click(showAll);
            Assert.Multiple(() =>
            {
                Assert.That(host.Model.Inlines, Has.Count.EqualTo(3));
                Assert.That(host.Model.Inlines.Any(layer => ReferenceEquals(layer.Property, pair)), Is.True,
                    "the position's two properties stand as one layer");
                // An adapter of one of the two, such as a node's port has, finds that layer, as AttachInline opens it.
                var xAdapter = new AnimatablePropertyAdapter<float>((AnimatableProperty<float>)translate.X, translate);
                Assert.That(host.Model.FindInline(element, xAdapter),
                    Is.SameAs(host.Model.Inlines.Single(layer => ReferenceEquals(layer.Property, pair))));
            });

            (showAll, toggles) = Open();
            Assert.Multiple(() =>
            {
                Assert.That(showAll.IsEnabled, Is.False, "every layer is open");
                Assert.That(toggles.Select(item => item.IsChecked), Is.All.True);
            });
            Click(toggles[0]);
            Assert.That(host.Model.Inlines.Select(layer => layer.Property.GetEngineProperty()), Has.None.SameAs(shape.Width));
            Assert.That(host.Model.Inlines, Has.Count.EqualTo(2));

            // Separating the position replaces the pair's row and layer with one per property.
            pair.SetKeepsSeparated(true);
            HeadlessTestHelpers.Settle();
            (_, toggles) = Open();
            Assert.Multiple(() =>
            {
                Assert.That(toggles.Select(item => item.Text), Is.EqualTo(new[]
                {
                    width,
                    $"{fillPath} › {opacityAdapter.DisplayName}",
                    $"{transformPath} › {pair.DisplayName} › {pair.Adapters[0].DisplayName}",
                    $"{transformPath} › {pair.DisplayName} › {pair.Adapters[1].DisplayName}",
                }));
                Assert.That(toggles.Select(item => item.IsChecked), Is.EqualTo(new[] { false, true, true, true }));
            });

            // A locked clip lists them, but opens none.
            History(host).ExecuteInTransaction(() => element.IsLocked.Value = true, "lock");
            HeadlessTestHelpers.Settle();
            (showAll, toggles) = Open();
            Assert.Multiple(() =>
            {
                Assert.That(showAll.IsEnabled, Is.False);
                Assert.That(toggles.Select(item => item.IsEnabled), Is.All.False);
            });
        }
        finally
        {
            ((FAMenuFlyout)view.FindControl<Border>("border")!.ContextFlyout!).Hide();
            foreach (InlineAnimationLayerViewModel layer in host.Model.Inlines.ToArray())
                host.Model.DetachInline(layer);
        }
    }

    [AvaloniaTest]
    public async Task A_clip_without_keys_says_so_in_its_animation_menu()
    {
        using TimelineTestHost host = await TimelineTestHost.CreateAsync(
            "animation-marks-none", MediaTime.FromSeconds(10), [Clip(() => new RectShape())]);
        HeadlessTestHelpers.Render(5);
        ElementView view = ViewOf(host, host.Scene.Children.Single());
        var flyout = (FAMenuFlyout)view.FindControl<Border>("border")!.ContextFlyout!;
