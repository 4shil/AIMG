using System.Numerics;
using System.Reactive.Linq;
using System.Reflection;
using System.Text.Json.Nodes;
using Avalonia.Controls;
using Avalonia.Headless.NUnit;
using Beutl.Animation;
using Beutl.Animation.Easings;
using Beutl.Editor;
using Beutl.Editor.Components.GraphEditorTab.ViewModels;
using Beutl.Editor.Components.GraphEditorTab.Views;
using Beutl.Editor.Components.Helpers;
using Beutl.Editor.Components.PropertyEditors.ViewModels;
using Beutl.Editor.Components.TimelineTab.ViewModels;
using Beutl.Editor.Services;
using Beutl.Engine;
using Beutl.Engine.Expressions;
using Beutl.Graphics;
using Beutl.Graphics.Shapes;
using Beutl.Graphics.Transformation;
using Beutl.Language;
using Beutl.ProjectSystem;
using Beutl.PropertyAdapters;
using Beutl.Testing.Headless;
using Beutl.ViewModels;
using Microsoft.Extensions.Logging.Abstractions;

namespace Beutl.HeadlessUITests;

// The keyframes of two or three properties that stand as one: one animation of their one value, which is only a view of
// the properties.
[TestFixture]
public sealed class PropertyPairAnimationTests
{
    private static KeyFrameAnimation<float> Keys(params (double Seconds, float Value)[] keys)
    {
        var animation = new KeyFrameAnimation<float>();
        foreach ((double seconds, float value) in keys)
        {
            animation.KeyFrames.Add(new KeyFrame<float>
            {
                KeyTime = { Value = MediaTime.FromSeconds(seconds) },
                Value = { Value = value },
                Easing = { Value = new SplineEasing(0.25f, 0.1f, 0.25f, 1f) }
            }, out _);
        }

        return animation;
    }

    private static async Task<(EditViewModel Editor, RectShape Shape, Element Element)> CreateAsync(bool animated = true)
    {
        await TestReset.ResetShellAsync();
        EditViewModel editor = await TestShell.OpenNewSceneEditorAsync($"property-pair-{Guid.NewGuid():N}");
        var shape = new RectShape();
        if (animated)
        {
            shape.Width.SetKeyFrameAnimation(Keys((0, 100), (2, 200)));
            shape.Height.SetKeyFrameAnimation(Keys((0, 50), (2, 150)));
        }

        await TestShell.AddElementAsync(editor, () => shape, MediaTime.Zero, MediaTime.FromSeconds(4));
        return (editor, shape, editor.Scene.Children.Single());
    }

    private static KeyFrameAnimation<Size> Joined(RectShape shape)
        => (KeyFrameAnimation<Size>)PropertyPair.Find(shape.Width)!.Animation!;

    private static double[] Times(IKeyFrameAnimation animation)
        => [.. animation.KeyFrames.Select(key => key.KeyTime.Value.ToSeconds())];

    private static IEnumerable<GraphEditorTreeItemViewModel> Flatten(IEnumerable<GraphEditorTreeItemViewModel> items)
        => items.SelectMany(item => Flatten(item.Children).Prepend(item));

    private static T PrivateField<T>(object target, string name)
        => (T)target.GetType().GetField(name, BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(target)!;

    private static GraphEditorTreeItemViewModel Row(GraphEditorTabViewModel tab, RectShape shape)
        => Flatten(tab.TreeItems).Single(item => ReferenceEquals(item.Adapter, PropertyPair.Find(shape.Width)));

    [AvaloniaTest]
    public async Task The_joined_keyframes_show_both_values()
    {
        (_, RectShape shape, _) = await CreateAsync();

        PropertyPair pair = PropertyPair.Find(shape.Width)!;
        KeyFrameAnimation<Size> joined = Joined(shape);
        Assert.Multiple(() =>
        {
            Assert.That(PropertyPair.Find(shape.Height), Is.SameAs(pair));
            Assert.That(PropertyPair.Find(shape.Opacity), Is.Null);
            Assert.That(pair.DisplayName, Is.EqualTo(Strings.Size));
            Assert.That(Times(joined), Is.EqualTo(new[] { 0d, 2d }));
            Assert.That(joined.KeyFrames.Select(key => key.Value), Is.EqualTo(new object[] { new Size(100, 50), new Size(200, 150) }));
            Assert.That(joined.Id.Value, Is.EqualTo(shape.Width.GetKeyFrameAnimation()!.Id.Value));
            Assert.That(((IHierarchical)shape).HierarchicalChildren, Does.Not.Contain(joined), "It is not part of the object.");
        });
    }

    // Undo takes the keyframes off the two one after the other, so they stand as one with none before the joined ones go.
    [AvaloniaTest]
    public async Task Undoing_the_keyframes_of_both_lets_the_joined_ones_go()
    {
        (EditViewModel editor, RectShape shape, _) = await CreateAsync(animated: false);
        HistoryManager history = editor.HistoryManager;
        history.Commit();
        PropertyPair pair = PropertyPair.Find(shape.Width)!;

        shape.Width.SetKeyFrameAnimation(Keys((0, 100), (2, 200)));
        shape.Height.SetKeyFrameAnimation(Keys((0, 50), (2, 150)));
        history.Commit();
        HeadlessTestHelpers.Settle();
        Assert.That(pair.Animation, Is.Not.Null);

        history.Undo();
        HeadlessTestHelpers.Settle();

        Assert.Multiple(() =>
        {
            Assert.That(shape.Width.GetKeyFrameAnimation(), Is.Null);
            Assert.That(shape.Height.GetKeyFrameAnimation(), Is.Null);
            Assert.That(pair.Animation, Is.Null);
        });
    }

    // The keyframes that stay below a link can differ, since each of the two was linked on its own.
    [AvaloniaTest]
    public async Task Links_of_both_to_another_pair_join_them_over_keyframes_that_differ()
    {
        (EditViewModel editor, RectShape shape, Element element) = await CreateAsync(animated: false);
        shape.Width.SetKeyFrameAnimation(Keys((0, 100), (2, 200)));
        shape.Height.SetKeyFrameAnimation(Keys((0, 50)));
        var other = new RectShape();
        element.AddObject(other);
        editor.HistoryManager.Commit();
        PropertyPair pair = PropertyPair.Find(shape.Width)!;
        HeadlessTestHelpers.Settle();
        Assert.That(pair.IsSeparated.Value, Is.True);

        shape.Width.Expression = new ReferenceExpression<float>(other.Id.Value, nameof(RectShape.Width));
        shape.Height.Expression = new ReferenceExpression<float>(other.Id.Value, nameof(RectShape.Height));
        HeadlessTestHelpers.Settle();
        Assert.Multiple(() =>
        {
            Assert.That(pair.IsSeparated.Value, Is.False);
            Assert.That(pair.Animation, Is.Null);
        });

        shape.Width.Expression = null;
        shape.Height.Expression = null;
        HeadlessTestHelpers.Settle();
        Assert.That(pair.IsSeparated.Value, Is.True);
    }

    [AvaloniaTest]
    public async Task Moving_a_joined_key_moves_both_as_one_history_entry_without_splitting_on_undo()
    {
        (EditViewModel editor, RectShape shape, _) = await CreateAsync();
        KeyFrameAnimation<Size> joined = Joined(shape);
        PropertyPair pair = PropertyPair.Find(shape.Width)!;
        HistoryManager history = editor.HistoryManager;
        history.Commit();
        int before = history.UndoCount;
        var separations = new List<bool>();
        using IDisposable subscription = pair.IsSeparated.Skip(1).Subscribe(separations.Add);

        joined.KeyFrames[1].KeyTime.Value = MediaTime.FromSeconds(1);
        history.Commit();

        Assert.That(Times(shape.Width.GetKeyFrameAnimation()!), Is.EqualTo(new[] { 0d, 1d }));
        Assert.That(Times(shape.Height.GetKeyFrameAnimation()!), Is.EqualTo(new[] { 0d, 1d }));
        Assert.That(history.UndoCount, Is.EqualTo(before + 1));

        history.Undo();
        HeadlessTestHelpers.Settle();

        Assert.Multiple(() =>
        {
            Assert.That(Times(shape.Width.GetKeyFrameAnimation()!), Is.EqualTo(new[] { 0d, 2d }));
            Assert.That(Times(shape.Height.GetKeyFrameAnimation()!), Is.EqualTo(new[] { 0d, 2d }));
            Assert.That(Times(joined), Is.EqualTo(new[] { 0d, 2d }));
            Assert.That(pair.Animation, Is.SameAs(joined));
            Assert.That(separations, Is.Empty, "The two pass through differing only while undo runs.");
        });
    }

    [AvaloniaTest]
    public async Task Adding_and_removing_a_joined_key_reaches_both()
    {
        (EditViewModel editor, RectShape shape, _) = await CreateAsync();
        KeyFrameAnimation<Size> joined = Joined(shape);
        KeyFrameAnimation<float> width = shape.Width.GetKeyFrameAnimation()!;
        KeyFrameAnimation<float> height = shape.Height.GetKeyFrameAnimation()!;
        HistoryManager history = editor.HistoryManager;
        history.Commit();
        float expectedWidth = width.Interpolate(MediaTime.FromSeconds(1));
        float expectedHeight = height.Interpolate(MediaTime.FromSeconds(1));

        AnimationOperations.InsertKeyFrame(joined, null, MediaTime.FromSeconds(1), NullLogger.Instance);
        history.Commit();

        Assert.Multiple(() =>
        {
            Assert.That(Times(width), Is.EqualTo(new[] { 0d, 1d, 2d }));
            Assert.That(Times(height), Is.EqualTo(new[] { 0d, 1d, 2d }));
            Assert.That(((KeyFrame<float>)width.KeyFrames[1]).Value.Value, Is.EqualTo(expectedWidth).Within(0.001));
            Assert.That(((KeyFrame<float>)height.KeyFrames[1]).Value.Value, Is.EqualTo(expectedHeight).Within(0.001));
            Assert.That(width.KeyFrames[1].Easing.Value, Is.Not.SameAs(height.KeyFrames[1].Easing.Value), "Each key has an easing of its own.");
            Assert.That(PropertyPair.Find(shape.Width)!.IsSeparated.Value, Is.False);
        });

        IKeyFrame key = joined.KeyFrames[1];
        AnimationOperations.RemoveKeyFrame(joined, key, NullLogger.Instance);
        history.Commit();
        Assert.That(Times(width), Is.EqualTo(new[] { 0d, 2d }));
        Assert.That(Times(height), Is.EqualTo(new[] { 0d, 2d }));

        history.Undo();
        HeadlessTestHelpers.Settle();
        Assert.That(Times(width), Is.EqualTo(new[] { 0d, 1d, 2d }));
        Assert.That(joined.KeyFrames[1], Is.SameAs(key), "What the graph editor's selection holds comes back with the key.");
    }

    [AvaloniaTest]
    public async Task A_joined_value_follows_the_range_of_each_property()
    {
        (_, RectShape shape, _) = await CreateAsync();
        KeyFrameAnimation<Size> joined = Joined(shape);

        joined.KeyFrames[1].Value = new Size(-5, 7);

        Assert.Multiple(() =>
        {
            Assert.That(((KeyFrame<float>)shape.Width.GetKeyFrameAnimation()!.KeyFrames[1]).Value.Value, Is.Zero);
            Assert.That(((KeyFrame<float>)shape.Height.GetKeyFrameAnimation()!.KeyFrames[1]).Value.Value, Is.EqualTo(7f));
            Assert.That(joined.KeyFrames[1].Value, Is.EqualTo(new Size(0, 7)));
        });
    }

    [AvaloniaTest]
    public async Task An_edit_of_either_property_comes_back_to_the_joined_keyframes()
    {
        (_, RectShape shape, _) = await CreateAsync();
        KeyFrameAnimation<Size> joined = Joined(shape);

        ((KeyFrame<float>)shape.Height.GetKeyFrameAnimation()!.KeyFrames[0]).Value.Value = 75;

        Assert.That(joined.KeyFrames[0].Value, Is.EqualTo(new Size(100, 75)));
    }

    [AvaloniaTest]
    public async Task Easings_reach_both_without_sharing_an_object()
    {
        (EditViewModel editor, RectShape shape, _) = await CreateAsync();
        KeyFrameAnimation<Size> joined = Joined(shape);
        IKeyFrame width = shape.Width.GetKeyFrameAnimation()!.KeyFrames[1];
        IKeyFrame height = shape.Height.GetKeyFrameAnimation()!.KeyFrames[1];
        HistoryManager history = editor.HistoryManager;
        history.Commit();

        // The graph editor moves a control point of the easing that it has.
        ((SplineEasing)joined.KeyFrames[1].Easing.Value).X1 = 0.5f;
        history.Commit();
        Assert.That(((SplineEasing)width.Easing.Value).X1, Is.EqualTo(0.5f));
        Assert.That(((SplineEasing)height.Easing.Value).X1, Is.EqualTo(0.5f));

        history.Undo();
        HeadlessTestHelpers.Settle();
        Assert.That(((SplineEasing)width.Easing.Value).X1, Is.EqualTo(0.25f));
        Assert.That(((SplineEasing)height.Easing.Value).X1, Is.EqualTo(0.25f));

        joined.KeyFrames[1].Easing.Value = new SplineEasing(0.1f, 0.2f, 0.3f, 0.4f);
        Assert.Multiple(() =>
        {
            Assert.That(height.Easing.Value, Is.Not.SameAs(width.Easing.Value));
            Assert.That(((SplineEasing)height.Easing.Value).Y2, Is.EqualTo(0.4f));
            Assert.That(PropertyPair.Find(shape.Width)!.IsSeparated.Value, Is.False);
        });

        joined.KeyFrames[1].Easing.Value = new LinearEasing();
        Assert.That(width.Easing.Value, Is.TypeOf<LinearEasing>());
        Assert.That(height.Easing.Value, Is.TypeOf<LinearEasing>());
    }

    [AvaloniaTest]
    public async Task Spring_easings_reach_both_without_sharing_an_object()
    {
        (EditViewModel editor, RectShape shape, _) = await CreateAsync();
        KeyFrameAnimation<Size> joined = Joined(shape);
        IKeyFrame width = shape.Width.GetKeyFrameAnimation()!.KeyFrames[1];
        IKeyFrame height = shape.Height.GetKeyFrameAnimation()!.KeyFrames[1];
        HistoryManager history = editor.HistoryManager;
        history.Commit();

        joined.KeyFrames[1].Easing.Value = new SpringEasing(1f, 100f, 10f, 0f);
        Assert.Multiple(() =>
        {
            Assert.That(height.Easing.Value, Is.Not.SameAs(width.Easing.Value));
            Assert.That(((SpringEasing)height.Easing.Value).Stiffness, Is.EqualTo(100f));
            Assert.That(PropertyPair.Find(shape.Width)!.IsSeparated.Value, Is.False);
        });

        history.Commit();
        ((SpringEasing)joined.KeyFrames[1].Easing.Value).Mass = 3f;
        history.Commit();
        Assert.Multiple(() =>
        {
            Assert.That(((SpringEasing)width.Easing.Value).Mass, Is.EqualTo(3f));
            Assert.That(((SpringEasing)height.Easing.Value).Mass, Is.EqualTo(3f));
        });

        history.Undo();
        HeadlessTestHelpers.Settle();
        Assert.Multiple(() =>
        {
            Assert.That(((SpringEasing)width.Easing.Value).Mass, Is.EqualTo(1f));
            Assert.That(((SpringEasing)height.Easing.Value).Mass, Is.EqualTo(1f));
        });

        Assert.That(history.Redo(), Is.True);
        Assert.Multiple(() =>
        {
            Assert.That(((SpringEasing)width.Easing.Value).Mass, Is.EqualTo(3f));
            Assert.That(((SpringEasing)height.Easing.Value).Mass, Is.EqualTo(3f));
        });
    }

    [AvaloniaTest]
    public async Task Keys_with_other_easings_stand_apart()
    {
        (_, RectShape shape, _) = await CreateAsync();
        PropertyPair pair = PropertyPair.Find(shape.Width)!;

        IKeyFrame key = shape.Height.GetKeyFrameAnimation()!.KeyFrames[1];
        key.Easing.Value = new SplineEasing(0.9f, 0.9f, 0.9f, 0.9f);
        HeadlessTestHelpers.Settle();
        Assert.Multiple(() =>
        {
            Assert.That(pair.IsSeparated.Value, Is.True);
            Assert.That(pair.CanStandAsOne.Value, Is.False);
            Assert.That(pair.Animation, Is.Null);
        });

        key.Easing.Value = new SplineEasing(0.25f, 0.1f, 0.25f, 1f);
        HeadlessTestHelpers.Settle();
        Assert.That(pair.IsSeparated.Value, Is.False);
        Assert.That(pair.Animation, Is.Not.Null);
    }

    // Moving a control point edits neither its key nor the property, so only the easing can tell.
    [AvaloniaTest]
    public async Task Moving_a_curve_until_the_two_match_joins_them_again()
    {
        (_, RectShape shape, _) = await CreateAsync();
        PropertyPair pair = PropertyPair.Find(shape.Width)!;
        var curve = (SplineEasing)shape.Height.GetKeyFrameAnimation()!.KeyFrames[0].Easing.Value;
        float x1 = curve.X1;

        curve.X1 = x1 / 2;
        HeadlessTestHelpers.Settle();
        Assert.That(pair.IsSeparated.Value, Is.True);
        Assert.That(pair.CanStandAsOne.Value, Is.False);

        curve.X1 = x1;
        HeadlessTestHelpers.Settle();
        Assert.That(pair.IsSeparated.Value, Is.False);
        Assert.That(pair.CanStandAsOne.Value, Is.True);
        Assert.That(pair.Animation, Is.Not.Null);
    }

    [AvaloniaTest]
    public async Task A_curve_moved_while_the_two_stand_apart_stays_its_own()
    {
        (_, RectShape shape, _) = await CreateAsync();
        PropertyPair pair = PropertyPair.Find(shape.Width)!;
        pair.SetKeepsSeparated(true);
        var first = (SplineEasing)shape.Width.GetKeyFrameAnimation()!.KeyFrames[0].Easing.Value;
        var second = (SplineEasing)shape.Height.GetKeyFrameAnimation()!.KeyFrames[0].Easing.Value;
        float x1 = second.X1;
