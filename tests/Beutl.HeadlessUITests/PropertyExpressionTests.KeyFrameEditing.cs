using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.NUnit;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Styling;
using Avalonia.VisualTree;
using Beutl.Animation;
using Beutl.Animation.Easings;
using Beutl.Controls.PropertyEditors;
using Beutl.Editor;
using Beutl.Editor.Components.PropertyEditors.Services;
using Beutl.Editor.Components.PropertyEditors.ViewModels;
using Beutl.Editor.Components.PropertyEditors.Views;
using Beutl.Editor.Services;
using Beutl.Engine;
using Beutl.Engine.Expressions;
using Beutl.Extensibility;
using Beutl.Graphics.Shapes;
using Beutl.Language;
using Beutl.Media;
using Beutl.PropertyAdapters;
using Beutl.Testing.Headless;
using FluentAvalonia.UI.Controls;
using FluentIcons.Common;
using Moq;
using Reactive.Bindings;
using FluentIcon = FluentIcons.Avalonia.Fluent.FluentIcon;
using Point = Avalonia.Point;
using SizeRow = Beutl.Editor.Components.PropertyEditors.ViewModels.CombinedEditorViewModel<float, Beutl.Graphics.Size, (float, float)>;
using TextBlock = Avalonia.Controls.TextBlock;

namespace Beutl.HeadlessUITests;

public partial class PropertyExpressionTests
{
    [AvaloniaTest]
    [TestCase(0)]
    [TestCase(5)]
    public void Typing_and_dragging_show_the_expression_at_the_keyframe_being_edited(double start)
    {
        using var scope = new KeyFrameEditScope(start, localTime: 2);
        using var pointerLock = PointerLockScope.Off(TestShell.Configuration.EditorConfig);
        using var host = scope.Show();
        var key = (KeyFrame<float>)scope.WidthAnimation.KeyFrames[1];
        Assert.Multiple(() =>
        {
            Assert.That(scope.WidthModel.EditingKeyFrame.Value, Is.SameAs(key));
            Assert.That(scope.WidthEditor.Value, Is.EqualTo(450));
            Assert.That(scope.HeightEditor.Value, Is.EqualTo(300));
            Assert.That(scope.WidthModel.IsAtKeyFrame.Value, Is.True);
        });

        TextBox box = scope.WidthEditor.GetVisualDescendants().OfType<TextBox>().Single(x => x.Name == "PART_InnerTextBox");
        Assert.That(box.Text, Is.EqualTo("450"));
        box.Focus();
        Assert.That(box.Text, Is.EqualTo("400"), "Focusing shows the keyframe value before the expression.");
        box.SelectAll();
        host.Window.KeyTextInput("300");
        host.Window.KeyPressQwerty(PhysicalKey.Enter, RawInputModifiers.None);
        HeadlessTestHelpers.Render();
        Assert.That(key.Value.Value, Is.EqualTo(300));
        Assert.That(scope.WidthEditor.Value, Is.EqualTo(350));
        Assert.That(box.Text, Is.EqualTo("350"));
        Assert.That(scope.History.UndoCount, Is.EqualTo(1));
        scope.History.Undo();
        Assert.That(scope.WidthEditor.Value, Is.EqualTo(450));

        var slider = scope.WidthEditor.GetVisualDescendants().OfType<ValueSliderField>().Single();
        Point press = HeadlessTestHelpers.Center(slider, host.Window);
        TimelineTestHost.WaitForHitTest(host.Window, slider, press);
        host.Window.MouseMove(press);
        host.Window.MouseDown(press, MouseButton.Left);
        host.Window.MouseMove(press + new Point(4, 0), RawInputModifiers.LeftMouseButton);
        Assert.That(scope.WidthEditor.Value, Is.EqualTo(450));
        host.Window.MouseMove(press + new Point(9, 0), RawInputModifiers.LeftMouseButton);
        Assert.That(scope.WidthEditor.Value, Is.EqualTo(455));
        Point end = press + new Point(14, 0);
        host.Window.MouseMove(end, RawInputModifiers.LeftMouseButton);
        host.Window.MouseUp(end, MouseButton.Left);
        HeadlessTestHelpers.Render();
        Assert.Multiple(() =>
        {
            Assert.That(key.Value.Value, Is.EqualTo(410));
            Assert.That(scope.WidthEditor.Value, Is.EqualTo(460));
            Assert.That(scope.Shape.Width.Value, Is.EqualTo(200), "The stored value stays below the animation.");
            Assert.That(scope.Shape.Width.Expression!.ExpressionString, Is.EqualTo("Value + 50"));
            Assert.That(scope.History.UndoCount, Is.EqualTo(1));
        });
        HeadlessCapture.SaveIfRequested(host.Window, nameof(PropertyExpressionTests), $"keyframe-drag-{start}");
        scope.History.Undo();
        Assert.That(key.Value.Value, Is.EqualTo(400));
        Assert.That(scope.WidthEditor.Value, Is.EqualTo(450));
    }

    [AvaloniaTest]
    [TestCase(0)]
    [TestCase(5)]
    public void Typing_and_dragging_between_keyframes_add_one_below_the_expression(double start)
    {
        using var scope = new KeyFrameEditScope(start, localTime: 1);
        using var pointerLock = PointerLockScope.Off(TestShell.Configuration.EditorConfig);
        using var host = scope.Show();
        TextBox box = scope.WidthEditor.GetVisualDescendants().OfType<TextBox>().Single(x => x.Name == "PART_InnerTextBox");
        Assert.Multiple(() =>
        {
            Assert.That(scope.WidthModel.EditingKeyFrame.Value, Is.Null);
            Assert.That(scope.WidthModel.IsAtKeyFrame.Value, Is.False);
            Assert.That(box.Text, Is.EqualTo("350"));
            Assert.That(scope.HeightEditor.Value, Is.EqualTo(200));
        });

        box.Focus();
        Assert.That(box.Text, Is.EqualTo("300"), "Focusing shows what the keyframes make before the expression.");
        box.SelectAll();
        host.Window.KeyTextInput("320");
        host.Window.KeyPressQwerty(PhysicalKey.Enter, RawInputModifiers.None);
        HeadlessTestHelpers.Render();
        Assert.That(Keys(), Is.EqualTo(new[] { (0.0, 200f), (1.0, 320f), (2.0, 400f), (4.0, 600f) }));
        Assert.That(box.Text, Is.EqualTo("370"));
        Assert.That(scope.History.UndoCount, Is.EqualTo(1));
        scope.History.Undo();
        Assert.That(Keys(), Is.EqualTo(new[] { (0.0, 200f), (2.0, 400f), (4.0, 600f) }));
        Assert.That(box.Text, Is.EqualTo("350"));

        var slider = scope.WidthEditor.GetVisualDescendants().OfType<ValueSliderField>().Single();
        Point press = HeadlessTestHelpers.Center(slider, host.Window);
        TimelineTestHost.WaitForHitTest(host.Window, slider, press);
        host.Window.MouseMove(press);
        host.Window.MouseDown(press, MouseButton.Left);
        foreach (int distance in new[] { 4, 9, 14 })
            host.Window.MouseMove(press + new Point(distance, 0), RawInputModifiers.LeftMouseButton);
        Assert.That(scope.WidthEditor.Value, Is.EqualTo(360));
        host.Window.MouseUp(press + new Point(14, 0), MouseButton.Left);
        HeadlessTestHelpers.Render();
        Assert.Multiple(() =>
        {
            Assert.That(Keys(), Is.EqualTo(new[] { (0.0, 200f), (1.0, 310f), (2.0, 400f), (4.0, 600f) }));
            Assert.That(scope.Shape.Width.Expression!.ExpressionString, Is.EqualTo("Value + 50"));
            Assert.That(scope.History.UndoCount, Is.EqualTo(1));
        });

        (double, float)[] Keys() => [.. scope.WidthAnimation.KeyFrames
            .Select(key => (key.KeyTime.Value.ToSeconds(), ((KeyFrame<float>)key).Value.Value))];
    }

    [AvaloniaTest]
    [TestCase(-2, 0, 200f)]
    [TestCase(12, 2, 640f)]
    public void Outside_the_shapes_time_the_expression_is_shown_and_edited_at_the_nearest_keyframe(
        double localTime, int index, float expected)
    {
        using var scope = new KeyFrameEditScope(5, localTime, "Value + (float)Time * 10");
        Assert.That(scope.WidthEditor.Value, Is.EqualTo(expected));

        scope.WidthModel.SetValue(expected, 500);

        Assert.That(scope.WidthAnimation.KeyFrames, Has.Count.EqualTo(3));
        Assert.That(scope.WidthAnimation.KeyFrames[index].Value, Is.EqualTo(500f));
        Assert.That(scope.WidthEditor.Value, Is.EqualTo(index == 0 ? 500 : 540));
    }

    [AvaloniaTest]
    public void The_shown_expression_follows_new_keyframes_and_the_control_points_of_an_easing()
    {
        using var scope = new KeyFrameEditScope(5, 1);
        var easing = new SplineEasing(0.3f, 0.1f, 0.6f, 0.9f);
        scope.WidthAnimation.KeyFrames[1].Easing.Value = easing;
        AssertShown();
        easing.Y1 = 0.8f;
        AssertShown();
        scope.WidthAnimation.KeyFrames.Add(
            new KeyFrame<float> { KeyTime = { Value = MediaTime.FromSeconds(1.5) }, Value = { Value = 1000 } }, out _);
        AssertShown();

        void AssertShown()
            => Assert.That(scope.WidthEditor.Value, Is.EqualTo(scope.WidthAnimation.Interpolate(MediaTime.FromSeconds(1)) + 50));
    }

    [AvaloniaTest]
    public void Moving_the_playhead_updates_the_expression_to_the_value_there()
    {
        using var scope = new KeyFrameEditScope(5, 1);
        Assert.That(scope.WidthEditor.Value, Is.EqualTo(350));
        Assert.That(scope.WidthModel.EditingKeyFrame.Value, Is.Null);
        scope.Time.Value = MediaTime.FromSeconds(8);
        Assert.That(scope.WidthEditor.Value, Is.EqualTo(550));
        Assert.That(scope.WidthModel.EditingKeyFrame.Value, Is.Null);
        scope.Time.Value = MediaTime.FromSeconds(5);
        Assert.That(scope.WidthEditor.Value, Is.EqualTo(250));
        Assert.That(scope.WidthModel.EditingKeyFrame.Value, Is.SameAs(scope.WidthAnimation.KeyFrames[0]));
        scope.Time.Value = MediaTime.FromSeconds(6);
        Assert.That(scope.WidthEditor.Value, Is.EqualTo(350));
        Assert.That(scope.History.UndoCount, Is.Zero);
    }

    [AvaloniaTest]
    public void The_shown_expression_follows_edits_to_the_key_time_and_value()
    {
        using var scope = new KeyFrameEditScope(5, 1, "Value + (float)Time * 10");
        var key = (KeyFrame<float>)scope.WidthAnimation.KeyFrames[1];
        Assert.That(scope.WidthEditor.Value, Is.EqualTo(310));
        key.KeyTime.Value = MediaTime.FromSeconds(3);
        Assert.That(scope.WidthEditor.Value, Is.EqualTo(276.667f).Within(0.001));
        key.Value.Value = 500;
        Assert.That(scope.WidthEditor.Value, Is.EqualTo(310).Within(0.001));
    }

    [AvaloniaTest]
    public void Owner_moves_and_clock_mode_changes_update_the_keyframes_scene_time()
    {
        using var scope = new KeyFrameEditScope(5, 3, "Value + (float)Time * 10");
        Assert.That(scope.WidthEditor.Value, Is.EqualTo(530));
        scope.Shape.TimeRange.Value = new TimeRange(MediaTime.FromSeconds(7), MediaTime.FromSeconds(10));
        Assert.That(scope.WidthEditor.Value, Is.EqualTo(310));
        scope.WidthAnimation.UseGlobalClock.Value = true;
        Assert.That(scope.WidthEditor.Value, Is.EqualTo(610));
        scope.Shape.TimeRange.Value = new TimeRange(MediaTime.FromSeconds(8), MediaTime.FromSeconds(10));
        Assert.That(scope.WidthEditor.Value, Is.EqualTo(600), "The owner's start changes Time even with global key times.");
        Assert.That(scope.Time.Value, Is.EqualTo(MediaTime.FromSeconds(8)));
    }

    [AvaloniaTest]
    public void Removing_all_keys_returns_the_expression_display_to_the_playhead()
    {
        using var scope = new KeyFrameEditScope(5, 11, "(float)Time * 10");
        Assert.That(scope.WidthModel.EditingKeyFrame.Value, Is.SameAs(scope.WidthAnimation.KeyFrames[2]));
        Assert.That(scope.WidthEditor.Value, Is.EqualTo(40), "After the shape's end the last keyframe is edited.");
        scope.WidthAnimation.KeyFrames.Clear();
        Assert.That(scope.WidthModel.EditingKeyFrame.Value, Is.Null);
        Assert.That(scope.WidthEditor.Value, Is.EqualTo(110));
        scope.Time.Value = MediaTime.FromSeconds(8);
        Assert.That(scope.WidthEditor.Value, Is.EqualTo(30));
    }

    [AvaloniaTest]
    public void An_expression_over_separated_components_still_uses_the_playhead()
    {
        var owner = new ComponentTestObject<Beutl.Graphics.Point>();
        ((IModifiableHierarchical)new ComponentTestRoot()).AddChild(owner);
        var animation = new KeyFrameAnimation<Beutl.Graphics.Point>();
        animation.KeyFrames.Add(new KeyFrame<Beutl.Graphics.Point> { Value = { Value = new(100, 200) } });
        animation.KeyFrames.Add(new KeyFrame<Beutl.Graphics.Point>
        {
            KeyTime = { Value = MediaTime.FromSeconds(2) },
            Value = { Value = new(300, 400) },
            Easing = { Value = new LinearEasing() }
        });
        owner.Value.SetKeyFrameAnimation(animation);
        ComponentAnimations.Separate(owner.Value);
        owner.Value.Expression = new StringExpression<Beutl.Graphics.Point>("new Point(Value.X + 50, Value.Y + 50)");
        using var time = new ReactivePropertySlim<MediaTime>(MediaTime.FromSeconds(1));
        var clock = new Mock<IEditorClock>();
        clock.SetupGet(x => x.CurrentTime).Returns(time);
        using var model = VectorEditors.Point(new AnimatablePropertyAdapter<Beutl.Graphics.Point>(owner.Value, owner));
        model.Accept(new PropertyEditorTestHost.ServiceVisitor((typeof(IEditorClock), clock.Object)));
        (float, float) shown = default;
        using IDisposable subscription = model.EditValue.Subscribe(value => shown = value);
        Assert.That(shown, Is.EqualTo((250f, 350f)));
        time.Value = MediaTime.FromSeconds(1.5);
        Assert.That(shown, Is.EqualTo((300f, 400f)));
    }

    [AvaloniaTest]
    [TestCase(false)]
    [TestCase(true)]
    public void Menu_icons_show_animation_and_expression_together_without_growing_the_button(bool light)
    {
        (bool Animation, bool Expression, bool OnKey)[] states =
            [(true, true, false), (true, true, true), (false, true, false), (true, false, false), (true, false, true), (false, false, false)];
        var scopes = new List<KeyFrameEditScope>();
        var menus = new List<PropertyEditorMenu>();
        var rows = new StackPanel { Spacing = 8, Margin = new Thickness(16) };
        try
