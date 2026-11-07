using System.ComponentModel.DataAnnotations;
using System.Globalization;
using System.Numerics;
using System.Text.Json.Nodes;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.NUnit;
using Avalonia.Interactivity;
using Avalonia.Styling;
using Avalonia.VisualTree;
using Beutl.Animation;
using Beutl.Animation.Easings;
using Beutl.Controls;
using Beutl.Controls.PropertyEditors;
using Beutl.Editor;
using Beutl.Editor.Components.GraphEditorTab.ViewModels;
using Beutl.Editor.Components.PropertyEditors.ViewModels;
using Beutl.Editor.Components.PropertyEditors.Views;
using Beutl.Editor.Components.TimelineTab.ViewModels;
using Beutl.Editor.PropertyEditors;
using Beutl.Editor.Services;
using Beutl.Engine;
using Beutl.Engine.Expressions;
using Beutl.Extensibility;
using Beutl.Graphics;
using Beutl.Language;
using Beutl.Media;
using Beutl.ProjectSystem;
using Beutl.PropertyAdapters;
using Beutl.Serialization;
using Beutl.Testing.Headless;
using FluentAvalonia.UI.Controls;
using Moq;
using Reactive.Bindings;
using BColor = Beutl.Media.Color;
using GraphScope = Beutl.HeadlessUITests.GraphEditorContextMenuTests.GraphScope;

namespace Beutl.HeadlessUITests;

[TestFixture]
public class ComponentAnimationTests
{
    public static IEnumerable<TestCaseData> Values()
    {
        yield return new(new Vector2(1, 2), new Vector2(30, -8));
        yield return new(new Vector3(1, 2, 3), new Vector3(30, -8, 40));
        yield return new(new Vector4(1, 2, 3, 4), new Vector4(30, -8, 40, 9));
        yield return new(new Point(1, 2), new Point(30, -8));
        yield return new(new Size(1, 2), new Size(30, 80));
        yield return new(new Beutl.Graphics.Vector(1, 2), new Beutl.Graphics.Vector(30, -8));
        yield return new(new Rect(1, 2, 3, 4), new Rect(30, -8, 40, 9));
        yield return new(new Thickness(1, 2, 3, 4), new Thickness(30, 8, 40, 9));
        yield return new(new CornerRadius(1, 2, 3, 4), new CornerRadius(30, 8, 40, 9));
        yield return new(new PixelPoint(1, 2), new PixelPoint(30, -8));
        yield return new(new PixelSize(1, 2), new PixelSize(30, 80));
        yield return new(new PixelRect(1, 2, 3, 4), new PixelRect(30, -8, 40, 9));
        yield return new(BColor.FromArgb(40, 0, 100, 255), BColor.FromArgb(255, 255, 0, 100));
        yield return new(new GradingColor(-1, 0, 2), new GradingColor(3, -8, 4));
        yield return new(new RelativePoint(0.1f, 0.2f, RelativeUnit.Relative), new RelativePoint(0.8f, 0.9f, RelativeUnit.Relative));
        yield return new(new RelativePoint(0.1f, 0.2f, RelativeUnit.Relative), new RelativePoint(80, 90, RelativeUnit.Absolute));
        yield return new(new RelativeRect(new Rect(0, 0, 0.2f, 0.3f), RelativeUnit.Relative), new RelativeRect(new Rect(10, 20, 80, 90), RelativeUnit.Absolute));
    }

    [TestCaseSource(nameof(Values))]
    public void Separation_preserves_evaluation_and_serialization<T>(T first, T last)
    {
        var owner = new ComponentTestObject<T>();
        owner.Value.Value = first;
        var animation = new KeyFrameAnimation<T>();
        animation.KeyFrames.Add(new KeyFrame<T> { KeyTime = { Value = MediaTime.FromSeconds(1) }, Value = { Value = first } });
        animation.KeyFrames.Add(new KeyFrame<T> { KeyTime = { Value = MediaTime.FromSeconds(3) }, Value = { Value = last }, Easing = { Value = new SplineEasing(0.2f, 0, 0.8f, 1) } });
        owner.Value.SetKeyFrameAnimation(animation);
        double[] times = [-1, 0, 1, 1.25, 1.75, 2, 2.25, 2.75, 3, 4];
        T[] expected = times.Select(t => owner.Value.Evaluate(new EvaluationContext(MediaTime.FromSeconds(t)))).ToArray();
        var separated = ComponentAnimations.Separate(owner.Value);
        Assert.That(TypeFormat.ToType(TypeFormat.ToString(separated.GetType())), Is.EqualTo(separated.GetType()));
        Assert.That(owner.Value.HasExpression, Is.False);
        Assert.That(separated.Components.All(p => p.GetKeyFrameAnimation()?.KeyFrames.Count == 2), Is.True);
        AssertValues(owner, times, expected);
        object restored = CoreSerializer.DeserializeFromJsonObject(CoreSerializer.SerializeToJsonObject(owner), typeof(ComponentTestObject<T>));
        if (restored is IFallback fallback) Assert.Fail(fallback.ErrorMessage ?? "Deserialization returned a fallback.");
        var copy = (ComponentTestObject<T>)restored;
        Assert.That(copy.Value.GetPropertyAnimation(), Is.InstanceOf<IComponentAnimation>());
        AssertValues(copy, times, expected);
    }

    private static void AssertValues<T>(ComponentTestObject<T> owner, double[] times, T[] expected)
    {
        for (int i = 0; i < times.Length; i++)
            Assert.That(owner.Value.Evaluate(new EvaluationContext(MediaTime.FromSeconds(times[i]))), Is.EqualTo(expected[i]), $"at {times[i]}");
    }

    [TestCase("ja")]
    [TestCase("en")]
    public void Component_names_are_localized_without_changing_serialized_names(string language)
    {
        CultureInfo previousCulture = CultureInfo.CurrentUICulture;
        CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo(language);
        try
        {
            Check(new PixelRect(1, 2, 3, 4), ["X", "Y", "Width", "Height"], ["X", "Y", Strings.Width, Strings.Height]);
            Check(new Thickness(1, 2, 3, 4), ["Left", "Top", "Right", "Bottom"], [Strings.Left, Strings.Top, Strings.Right, Strings.Bottom]);
            Check(new CornerRadius(1, 2, 3, 4), ["TopLeft", "TopRight", "BottomRight", "BottomLeft"],
                [Strings.TopLeft, Strings.TopRight, Strings.BottomRight, Strings.BottomLeft]);
        }
        finally { CultureInfo.CurrentUICulture = previousCulture; }

        static void Check<T>(T value, string[] names, string[] labels)
        {
            var owner = new ComponentTestObject<T>();
            owner.Value.Value = value;
            ComponentAnimations.Separate(owner.Value);
            var copy = (ComponentTestObject<T>)CoreSerializer.DeserializeFromJsonObject(CoreSerializer.SerializeToJsonObject(owner), typeof(ComponentTestObject<T>));
            foreach (var item in new[] { owner, copy })
            {
                var split = (IComponentAnimation)item.Value.GetPropertyAnimation()!;
                Assert.That(split.Components.Select(p => p.Name), Is.EqualTo(names));
                Assert.That(split.Components.Select(p => PropertyAdapterFactory.CreateAdapter(p, (CoreObject)split).DisplayName), Is.EqualTo(labels));
            }
        }
    }

    [AvaloniaTest]
    public void Independent_keys_and_history_preserve_other_components()
    {
        var owner = new ComponentTestObject<Vector2>();
        owner.Value.Value = new Vector2(10, 20);
        using var history = new PropertyEditorTestHost.HistoryScope(owner);
        using var vm = VectorEditors.Vector2(new AnimatablePropertyAdapter<Vector2>(owner.Value, owner));
        vm.Accept(PropertyEditorTestHost.ServiceVisitor.For(history.History));
        vm.SeparateComponents();
        var separated = (IComponentAnimation<Vector2>)owner.Value.GetPropertyAnimation()!;
        var x = (AnimatableProperty<float>)separated.Components[0];
        using var xVm = new ValueEditorViewModel<float>(new AnimatablePropertyAdapter<float>(x, (CoreObject)separated));
        xVm.Accept(PropertyEditorTestHost.ServiceVisitor.For(history.History));
        xVm.PrepareToEditAnimation();
        var animation = x.GetKeyFrameAnimation()!;
        animation.KeyFrames.Add(new KeyFrame<float> { KeyTime = { Value = MediaTime.FromSeconds(2) }, Value = { Value = 50 } });
        history.History.Commit("Edit X");
        Assert.That(separated.EvaluateAt(MediaTime.FromSeconds(1)), Is.EqualTo(new Vector2(30, 20)));
        Assert.That(separated.Components[1].GetKeyFrameAnimation(), Is.Null);
        history.History.Undo();
        Assert.That(animation.KeyFrames.Count, Is.EqualTo(1));
        history.History.Undo();
        Assert.That(x.GetKeyFrameAnimation(), Is.Null);
        history.History.Undo();
        Assert.That(owner.Value.GetPropertyAnimation(), Is.Null);
        history.History.Redo();
        history.History.Redo();
        history.History.Redo();
        Assert.That(separated.EvaluateAt(MediaTime.FromSeconds(1)), Is.EqualTo(new Vector2(30, 20)));
    }

    [Test]
    public void Color_picker_changes_only_changed_channels_and_tracks_follow_owner_time()
    {
        var owner = new ComponentTestObject<BColor>();
        ((IModifiableHierarchical)new ComponentTestRoot()).AddChild(owner);
        owner.IsTimeAnchor.Value = true;
        owner.TimeRange.Value = new TimeRange(MediaTime.FromSeconds(5), MediaTime.FromSeconds(10));
        owner.Value.Value = BColor.FromArgb(255, 20, 40, 60);
        var separated = (IComponentAnimation<BColor>)ComponentAnimations.Separate(owner.Value);
        var r = (AnimatableProperty<byte>)separated.Components[0];
        var animation = new KeyFrameAnimation<byte>();
        animation.KeyFrames.Add(new KeyFrame<byte> { Value = { Value = 0 } });
        animation.KeyFrames.Add(new KeyFrame<byte> { Value = { Value = 255 }, KeyTime = { Value = MediaTime.FromSeconds(2) } });
        r.SetKeyFrameAnimation(animation);
        Assert.That(animation.ToScene(MediaTime.Zero), Is.EqualTo(MediaTime.FromSeconds(5)));
        Assert.That(separated.EvaluateAt(MediaTime.FromSeconds(6)).R, Is.EqualTo(188));
        separated.SetValue(BColor.FromArgb(255, 255, 90, 60), MediaTime.FromSeconds(6));
        Assert.That(animation.KeyFrames.Select(k => k.Value), Is.EqualTo(new object[] { (byte)0, (byte)255 }));
        Assert.That(separated.EvaluateAt(MediaTime.FromSeconds(6)).G, Is.EqualTo(90));
        owner.TimeRange.Value = new TimeRange(MediaTime.FromSeconds(8), MediaTime.FromSeconds(10));
        Assert.That(separated.EvaluateAt(MediaTime.FromSeconds(9)).R, Is.EqualTo(188));
        animation.UseGlobalClock.Value = true;
        Assert.That(separated.EvaluateAt(MediaTime.FromSeconds(1)).R, Is.EqualTo(188));
    }

    [Test]
    public void Canvas_offsets_preserve_independent_times_and_other_components()
    {
        var owner = new ComponentTestObject<Vector2>();
        var animation = new KeyFrameAnimation<Vector2>();
        animation.KeyFrames.Add(new KeyFrame<Vector2> { Value = { Value = new Vector2(10, 20) } });
        animation.KeyFrames.Add(new KeyFrame<Vector2> { KeyTime = { Value = MediaTime.FromSeconds(2) }, Value = { Value = new Vector2(30, 60) } });
        owner.Value.SetKeyFrameAnimation(animation);
        var split = (IComponentAnimation<Vector2>)ComponentAnimations.Separate(owner.Value);
        var x = split.Components[0].GetKeyFrameAnimation()!;
        var y = split.Components[1].GetKeyFrameAnimation()!;
        y.KeyFrames[1].KeyTime.Value = MediaTime.FromSeconds(4);
        split.TransformValues(v => v + new Vector2(5, 0), MediaTime.FromSeconds(1));
        Assert.That(split.EvaluateAt(MediaTime.FromSeconds(1)), Is.EqualTo(new Vector2(25, 30)));
        Assert.That(x.KeyFrames.Select(k => k.Value), Is.EqualTo(new object[] { 15f, 35f }));
        Assert.That(y.KeyFrames.Select(k => k.Value), Is.EqualTo(new object[] { 20f, 60f }));
        Assert.That(y.KeyFrames[1].KeyTime.Value, Is.EqualTo(MediaTime.FromSeconds(4)));
    }

    [Test]
    public void Component_values_and_keys_use_the_original_property_bounds()
    {
        var owner = new ComponentTestObject<Point>();
        owner.Value.SetValidator(owner.Value.CreateValidator([new System.ComponentModel.DataAnnotations.RangeAttribute(typeof(Point), "0, 0", "100, 100")]));
        owner.Value.Value = new Point(30, 40);
        Assert.That(owner.Value.Value, Is.EqualTo(new Point(30, 40)));
        var split = (IComponentAnimation<Point>)ComponentAnimations.Separate(owner.Value);
        var x = (IProperty<float>)split.Components[0];
        x.Value = 300;
        Assert.That(x.Value, Is.EqualTo(100));
        var animation = new KeyFrameAnimation<float>();
        var key = new KeyFrame<float>();
        animation.KeyFrames.Add(key);
        x.SetKeyFrameAnimation(animation);
        key.Value.Value = -20;
        Assert.That(key.Value.Value, Is.Zero);
        Assert.That(split.EvaluateAt(MediaTime.Zero), Is.EqualTo(new Point(0, 40)));
    }

    [AvaloniaTest]
    [TestCase(false)]
    [TestCase(true)]
    public void Reset_uses_original_defaults_for_components_and_the_combined_editor(bool roundTrip)
    {
        var brush = new SolidColorBrush();
        var split = ComponentAnimations.Separate(brush.Color);
        split.Components.Single(p => p.Name == "R").Value = (byte)32;
        split.Components.Single(p => p.Name == "A").Value = (byte)64;
        if (roundTrip)
        {
            brush = (SolidColorBrush)CoreSerializer.DeserializeFromJsonObject(CoreSerializer.SerializeToJsonObject(brush), typeof(SolidColorBrush));
            split = (IComponentAnimation)brush.Color.GetPropertyAnimation()!;
        }

        using var history = new PropertyEditorTestHost.HistoryScope(brush);
        var alpha = split.Components.Single(p => p.Name == "A");
        using var alphaVm = new ValueEditorViewModel<byte>((IPropertyAdapter<byte>)PropertyAdapterFactory.CreateAdapter(alpha, (CoreObject)split));
        using var combined = new ValueEditorViewModel<BColor>((IPropertyAdapter<BColor>)PropertyAdapterFactory.CreateAdapter(brush.Color, brush));
        alphaVm.Accept(PropertyEditorTestHost.ServiceVisitor.For(history.History));
        combined.Accept(PropertyEditorTestHost.ServiceVisitor.For(history.History));
        Assert.Multiple(() =>
        {
            alphaVm.Reset();
            Assert.That(alpha.Value, Is.EqualTo((byte)255));
            history.History.Undo();
            Assert.That(alpha.Value, Is.EqualTo((byte)64));
            combined.Reset();
            Assert.That(combined.Value.Value, Is.EqualTo(Colors.White));
            history.History.Undo();
            Assert.That(combined.Value.Value, Is.EqualTo(BColor.FromArgb(64, 32, 255, 255)));
        });
    }

    [AvaloniaTest]
    [TestCase(5, 10, 20)]
    [TestCase(6, 20, 30)]
    public async Task Separating_at_an_offset_refreshes_the_combined_editor(int time, float x, float y)
    {
        await TestReset.ResetShellAsync();
        using var scope = await GraphScope.CreateAsync();
        var owner = new ComponentTestObject<Vector2>();
        scope.Model.Element!.Objects.Add(owner);
        owner.IsTimeAnchor.Value = true;
        owner.TimeRange.Value = new TimeRange(MediaTime.FromSeconds(5), MediaTime.FromSeconds(10));
        var animation = new KeyFrameAnimation<Vector2>();
        for (int i = 0; i < 3; i++)
            animation.KeyFrames.Add(new KeyFrame<Vector2>
            {
                KeyTime = { Value = MediaTime.FromSeconds(i * 2) },
                Value = { Value = new Vector2(10 + i * 20, 20 + i * 20) }
            });
        owner.Value.SetKeyFrameAnimation(animation);
        var clock = (IEditorClock)scope.Model.EditorContext.GetService(typeof(IEditorClock))!;
        clock.Seek(MediaTime.FromSeconds(time));
        using var vm = new ValueEditorViewModel<Vector2>(new AnimatablePropertyAdapter<Vector2>(owner.Value, owner));
        vm.Accept(new PropertyEditorTestHost.ServiceVisitor((typeof(IEditorClock), clock), (typeof(HistoryManager), scope.Model.HistoryManager)));
        vm.SeparateComponents();
        Assert.That(vm.Value.Value, Is.EqualTo(new Vector2(x, y)));
        vm.SetValue(vm.Value.Value with { X = 75 });
        var split = (IComponentAnimation<Vector2>)owner.Value.GetPropertyAnimation()!;
        Assert.That(split.GetEditingValue(clock.CurrentTime.Value), Is.EqualTo(new Vector2(75, y)));
        Assert.That(split.Components[0].GetKeyFrameAnimation()!.KeyFrames.Select(key => key.Value),
            Is.EqualTo(time == 5 ? new object[] { 75f, 30f, 50f } : [10f, 75f, 30f, 50f]));
        Assert.That(split.Components[1].GetKeyFrameAnimation()!.KeyFrames.Select(key => key.Value),
            Is.EqualTo(new object[] { 20f, 40f, 60f }));
    }

    // The last two have the playhead between two frames, where the keyframe goes on the nearest.
    [AvaloniaTest]
    [TestCase(false, 1)]
    [TestCase(true, 1)]
    [TestCase(false, 1.01)]
    [TestCase(true, 1.01)]
    public void An_edit_between_keyframes_adds_one_to_the_component_it_changes_alone(bool endsAtStart, double playhead)
    {
        var owner = new ComponentTestObject<Vector2>();
        ((IModifiableHierarchical)new ComponentTestRoot()).AddChild(owner);
        var animation = new KeyFrameAnimation<Vector2>();
        animation.KeyFrames.Add(new KeyFrame<Vector2> { Value = { Value = new Vector2(0, 100) } });
        animation.KeyFrames.Add(new KeyFrame<Vector2>
        {
            KeyTime = { Value = MediaTime.FromSeconds(2) },
            Value = { Value = new Vector2(100, 200) },
            Easing = { Value = new SplineEasing(0.3f, 0.1f, 0.6f, 0.9f) }
        });
        owner.Value.SetKeyFrameAnimation(animation);
        var split = (IComponentAnimation<Vector2>)ComponentAnimations.Separate(owner.Value);
        IKeyFrameAnimation x = split.Components[0].GetKeyFrameAnimation()!;
        IKeyFrameAnimation y = split.Components[1].GetKeyFrameAnimation()!;
        Easing easing = x.KeyFrames[1].Easing.Value;
        using var history = new PropertyEditorTestHost.HistoryScope(owner);
        using var time = new ReactivePropertySlim<MediaTime>(MediaTime.FromSeconds(playhead));
        var clock = new Mock<IEditorClock>();
        clock.SetupGet(value => value.CurrentTime).Returns(time);
        using var vm = VectorEditors.Vector2(new AnimatablePropertyAdapter<Vector2>(owner.Value, owner));
        vm.Accept(new PropertyEditorTestHost.ServiceVisitor(
            (typeof(IEditorClock), clock.Object), (typeof(HistoryManager), history.History)));
        (float X, float Y) shown = default;
        using IDisposable subscription = vm.EditValue.Subscribe(value => shown = value);
        (float X, float Y) start = shown;
        Vector2 made = split.EvaluateAt(MediaTime.FromSeconds(1));
        Assert.That(start, Is.EqualTo((made.X, made.Y)));

        vm.PreviewEdit((75, start.Y), new ValueEditRequest { EditedComponents = 0b01 });
        time.Value = MediaTime.FromSeconds(1.5);
        Assert.That(shown, Is.EqualTo((75f, start.Y)), "The row stays at the frame the edit began at.");
        (float X, float Y) end = endsAtStart ? start : (80, start.Y);
        vm.PreviewEdit(end, new ValueEditRequest { EditedComponents = 0b01 });
        vm.ConfirmEdit(start, end);

        Assert.That(y.KeyFrames, Has.Count.EqualTo(2));
        if (!endsAtStart)
        {
            Assert.That(x.KeyFrames.Select(key => (key.KeyTime.Value.ToSeconds(), key.Value)),
                Is.EqualTo(new (double, object?)[] { (0, 0f), (1, 80f), (2, 100f) }));
            Assert.That(history.History.UndoCount, Is.EqualTo(1));
            history.History.Undo();
        }

        Assert.Multiple(() =>
        {
            Assert.That(x.KeyFrames.Select(key => key.Value), Is.EqualTo(new object[] { 0f, 100f }));
            Assert.That(x.KeyFrames[1].Easing.Value, Is.SameAs(easing));
            Assert.That(history.History.UndoCount, Is.Zero);
            Assert.That(history.History.HasPendingOperations, Is.False);
            made = split.EvaluateAt(MediaTime.FromSeconds(1.5));
            Assert.That(shown, Is.EqualTo((made.X, made.Y)), "The row follows the playhead again.");
        });
    }

    [AvaloniaTest]
    public async Task Unseparating_freezes_the_current_evaluation_and_undo_restores_tracks_and_expressions()
    {
        await TestReset.ResetShellAsync();
        using var scope = await GraphScope.CreateAsync();
        var owner = new ComponentTestObject<Vector3>();
        scope.Model.Element!.Objects.Add(owner);
        owner.IsTimeAnchor.Value = true;
        owner.TimeRange.Value = new TimeRange(MediaTime.FromSeconds(5), MediaTime.FromSeconds(10));
        owner.Value.Value = new Vector3(10, 20, 30);
        owner.Value.SetKeyFrameAnimation(new KeyFrameAnimation<Vector3>
        {
            KeyFrames =
            {
                new KeyFrame<Vector3> { Value = { Value = new Vector3(10, 20, 30) } },
                new KeyFrame<Vector3> { KeyTime = { Value = MediaTime.FromSeconds(2) }, Value = { Value = new Vector3(30, 60, 70) } }
            }
        });
        var split = ComponentAnimations.Separate(owner.Value);
        var y = split.Components[1].GetKeyFrameAnimation()!;
        y.KeyFrames[1].KeyTime.Value = MediaTime.FromSeconds(4);
        ((IExpressionProperty<float>)split.Components[2]).Expression = Expression.Create<float>("75");
        scope.Model.HistoryManager.Commit();
        var clock = (IEditorClock)scope.Model.EditorContext.GetService(typeof(IEditorClock))!;
        clock.Seek(MediaTime.FromSeconds(6));
        using var vm = new ValueEditorViewModel<Vector3>(new AnimatablePropertyAdapter<Vector3>(owner.Value, owner));
        vm.Accept(new PropertyEditorTestHost.ServiceVisitor((typeof(IEditorClock), clock), (typeof(HistoryManager), scope.Model.HistoryManager)));
        var expected = new Vector3(20, 30, 75);
        Assert.That(owner.Value.Evaluate(new EvaluationContext(clock.CurrentTime.Value)), Is.EqualTo(expected));
        Assert.That(vm.Value.Value, Is.EqualTo(expected), "the editor shows what the tracks make at the playhead");

        vm.UnseparateComponents();
        Assert.That(owner.Value.GetPropertyAnimation(), Is.Null);
        Assert.That(owner.Value.Value, Is.EqualTo(expected));
        Assert.That(vm.Value.Value, Is.EqualTo(expected));
        clock.Seek(MediaTime.FromSeconds(8));
        Assert.That(owner.Value.Evaluate(new EvaluationContext(clock.CurrentTime.Value)), Is.EqualTo(expected));

        scope.Model.HistoryManager.Undo();
        Assert.That(owner.Value.GetPropertyAnimation(), Is.SameAs(split));
        Assert.That(owner.Value.Value, Is.EqualTo(new Vector3(10, 20, 30)));
        Assert.That(y.KeyFrames[1].KeyTime.Value, Is.EqualTo(MediaTime.FromSeconds(4)));
        Assert.That(((IExpressionProperty<float>)split.Components[2]).HasExpression, Is.True);
        Assert.That(owner.Value.Evaluate(new EvaluationContext(clock.CurrentTime.Value)), Is.EqualTo(new Vector3(30, 50, 75)));
        scope.Model.HistoryManager.Redo();
        Assert.That(owner.Value.GetPropertyAnimation(), Is.Null);
        Assert.That(vm.Value.Value, Is.EqualTo(expected));
        var copy = (ComponentTestObject<Vector3>)CoreSerializer.DeserializeFromJsonObject(CoreSerializer.SerializeToJsonObject(owner), typeof(ComponentTestObject<Vector3>));
        Assert.That(copy.Value.GetPropertyAnimation(), Is.Null);
        Assert.That(copy.Value.Evaluate(new EvaluationContext(clock.CurrentTime.Value)), Is.EqualTo(expected));

        vm.SeparateComponents();
        var separatedAgain = (IComponentAnimation)owner.Value.GetPropertyAnimation()!;
        Assert.That(separatedAgain.Components.All(p => p.GetPropertyAnimation() == null && !((IExpressionProperty)p).HasExpression), Is.True);
        Assert.That(owner.Value.Evaluate(new EvaluationContext(clock.CurrentTime.Value)), Is.EqualTo(expected));
    }

    [AvaloniaTest]
    public void Unseparating_with_an_aggregate_expression_does_not_double_apply_it()
    {
        var owner = new ComponentTestObject<Vector3> { Value = { Value = new Vector3(10, 20, 30) } };
        owner.Value.Expression = Expression.Create<Vector3>("new System.Numerics.Vector3(Value.X + 50, Value.Y + 50, Value.Z)");
        ComponentAnimations.Separate(owner.Value);
        Assert.That(owner.Value.Evaluate(new EvaluationContext(MediaTime.Zero)), Is.EqualTo(new Vector3(60, 70, 30)));

        ComponentAnimations.Unseparate(owner.Value, MediaTime.Zero);

        Assert.Multiple(() =>
        {
            Assert.That(owner.Value.GetPropertyAnimation(), Is.Null);
            Assert.That(owner.Value.HasExpression, Is.True);
            Assert.That(owner.Value.Value, Is.EqualTo(new Vector3(10, 20, 30)));
            Assert.That(owner.Value.Evaluate(new EvaluationContext(MediaTime.Zero)), Is.EqualTo(new Vector3(60, 70, 30)));
        });
    }

    [AvaloniaTest]
    [TestCase(false)]
    [TestCase(true)]
    public void Combined_color_shows_component_expressions_and_keys_at_the_playhead(bool roundTrip)
    {
        var brush = new SolidColorBrush();
        var split = ComponentAnimations.Separate(brush.Color);
        var red = (AnimatableProperty<byte>)split.Components.Single(p => p.Name == "R");
        red.SetKeyFrameAnimation(new KeyFrameAnimation<byte>
        {
            KeyFrames =
            {
                new KeyFrame<byte> { Value = { Value = 100 } },
                new KeyFrame<byte> { KeyTime = { Value = MediaTime.FromSeconds(2) }, Value = { Value = 200 } }
            }
        });
        using var vm = new ValueEditorViewModel<BColor>((IPropertyAdapter<BColor>)PropertyAdapterFactory.CreateAdapter(brush.Color, brush));
        red.Expression = Expression.Create<byte>("(byte)(Time * 10)");
        Assert.That(vm.Value.Value, Is.EqualTo(Colors.Cyan), "an expression edit refreshes the existing picker");
        if (roundTrip)
            brush = (SolidColorBrush)CoreSerializer.DeserializeFromJsonObject(CoreSerializer.SerializeToJsonObject(brush), typeof(SolidColorBrush));
        split = (IComponentAnimation)brush.Color.GetPropertyAnimation()!;
        var components = (IComponentAnimation<BColor>)split;
        using var reopened = new ValueEditorViewModel<BColor>((IPropertyAdapter<BColor>)PropertyAdapterFactory.CreateAdapter(brush.Color, brush));
        Assert.That(reopened.Value.Value, Is.EqualTo(Colors.Cyan));
        Assert.That(components.GetEditingValue(MediaTime.FromSeconds(1)).R, Is.EqualTo(10));
        ((IExpressionProperty<byte>)split.Components.Single(p => p.Name == "R")).Expression = null;
        Assert.That(components.GetEditingValue(MediaTime.FromSeconds(1)).R,
            Is.EqualTo(brush.Color.Evaluate(new EvaluationContext(MediaTime.FromSeconds(1))).R).And.InRange(101, 199),
            "between ordinary keys the editor shows what they make");
        Assert.That(components.GetEditingValue(MediaTime.FromSeconds(2)).R, Is.EqualTo(200));
    }

    [AvaloniaTest]
    public async Task Combined_editor_tracks_owner_moves_without_seeking()
    {
        await TestReset.ResetShellAsync();
        using var scope = await GraphScope.CreateAsync();
        var owner = new ComponentTestObject<Vector2>();
        var animation = new KeyFrameAnimation<Vector2>();
        animation.KeyFrames.Add(new KeyFrame<Vector2> { Value = { Value = new Vector2(10, 20) } });
        animation.KeyFrames.Add(new KeyFrame<Vector2> { KeyTime = { Value = MediaTime.FromSeconds(2) }, Value = { Value = new Vector2(30, 40) } });
        owner.Value.SetKeyFrameAnimation(animation);
        scope.Model.Element!.Objects.Add(owner);
        owner.IsTimeAnchor.Value = true;
        owner.TimeRange.Value = new TimeRange(MediaTime.Zero, MediaTime.FromSeconds(10));
        ComponentAnimations.Separate(owner.Value);
        var editor = (Beutl.ViewModels.EditViewModel)scope.Model.EditorContext;
        var clock = (IEditorClock)editor.GetService(typeof(IEditorClock))!;
        using var vm = new ValueEditorViewModel<Vector2>(new AnimatablePropertyAdapter<Vector2>(owner.Value, owner));
        vm.Accept(new PropertyEditorTestHost.ServiceVisitor((typeof(IEditorClock), clock)));
        clock.Seek(MediaTime.FromSeconds(1));
        Assert.That(vm.Value.Value, Is.EqualTo(new Vector2(20, 30)));
        owner.TimeRange.Value = new TimeRange(MediaTime.FromSeconds(2), MediaTime.FromSeconds(10));
        Assert.That(vm.Value.Value, Is.EqualTo(new Vector2(10, 20)), "before the owner's time an edit changes the first keys");
        Assert.That(clock.CurrentTime.Value, Is.EqualTo(MediaTime.FromSeconds(1)));
    }

    [AvaloniaTest]
    public async Task Graph_and_inline_timeline_find_independent_tracks_and_restore_selection()
