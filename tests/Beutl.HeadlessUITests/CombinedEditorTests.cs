using System.ComponentModel.DataAnnotations;
using System.Reflection;
using System.Text.Json.Nodes;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Headless.NUnit;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using Beutl.Animation;
using Beutl.Animation.Easings;
using Beutl.Composition;
using Beutl.Controls;
using Beutl.Controls.PropertyEditors;
using Beutl.Editor;
using Beutl.Editor.Components.ElementPropertyTab.ViewModels;
using Beutl.Editor.Components.PropertyEditors.Services;
using Beutl.Editor.Components.PropertyEditors.ViewModels;
using Beutl.Editor.Components.PropertyEditors.Views;
using Beutl.Editor.Components.TimelineTab.ViewModels;
using Beutl.Editor.PropertyEditors;
using Beutl.Editor.Services;
using Beutl.Engine;
using Beutl.Engine.Expressions;
using Beutl.Extensibility;
using Beutl.Graphics.Shapes;
using Beutl.Graphics.Transformation;
using Beutl.Language;
using Beutl.ProjectSystem;
using Beutl.PropertyAdapters;
using Beutl.Serialization;
using Beutl.Testing.Headless;
using Beutl.ViewModels;
using FluentAvalonia.UI.Controls;
using FluentIcons.Common;
using Moq;
using Reactive.Bindings;
using FluentIcon = FluentIcons.Avalonia.Fluent.FluentIcon;
using PointRow = Beutl.Editor.Components.PropertyEditors.ViewModels.CombinedEditorViewModel<float, Beutl.Graphics.Point, (float, float)>;
using SizeRow = Beutl.Editor.Components.PropertyEditors.ViewModels.CombinedEditorViewModel<float, Beutl.Graphics.Size, (float, float)>;
using TextBlock = Avalonia.Controls.TextBlock;
using Vector3Row = Beutl.Editor.Components.PropertyEditors.ViewModels.CombinedEditorViewModel<float, System.Numerics.Vector3, (float, float, float)>;

namespace Beutl.HeadlessUITests;

// Two or three properties that one vector editor shows while they share their timing, and that take a row each otherwise.
[TestFixture]
public sealed class CombinedEditorTests
{
    private static IPropertyEditorContext[] CreateContexts(EngineObject owner)
    {
        var contexts = new List<IPropertyEditorContext>();
        PropertyEditorResolver.CreateContexts(
            PropertyAdapterFactory.CreateAdapters(owner), [PropertyEditorExtension.Instance], PropertyEditorSurface.Panel, contexts.Add);
        return [.. contexts];
    }

    private static PointRow CreateCombined(Beutl.Graphics.Transformation.Transform transform)
        => CreateCombined<PointRow>(transform);

    private static SizeRow CreateCombined(Beutl.Graphics.Shapes.Shape shape) => CreateCombined<SizeRow>(shape);

    // The first row of the owner that is a TRow.
    private static TRow CreateCombined<TRow>(EngineObject owner)
        where TRow : PropertyEditorViewModel
    {
        IPropertyEditorContext[] contexts = CreateContexts(owner);
        var combined = contexts.OfType<TRow>().First();
        foreach (IPropertyEditorContext context in contexts)
        {
            if (!ReferenceEquals(context, combined)) context.Dispose();
        }

        return combined;
    }

    private static Control CreateControl(PropertyEditorViewModel context)
    {
        Assert.That(PropertyEditorHost.TryCreateControl(context, PropertyEditorSurface.Panel, out Control? control), Is.True);
        control!.DataContext = context;
        return control;
    }

    private static KeyFrameAnimation<float> Animation(params double[] seconds)
    {
        var animation = new KeyFrameAnimation<float>();
        foreach (double time in seconds)
            animation.KeyFrames.Add(new KeyFrame<float> { KeyTime = { Value = MediaTime.FromSeconds(time) }, Value = { Value = (float)time } });
        return animation;
    }

    private static PropertyEditorTestHost.ServiceVisitor Services(
        HistoryManager history, IReadOnlyReactiveProperty<MediaTime>? time = null, Element? element = null)
    {
        var clock = new Mock<IEditorClock>();
        clock.SetupGet(value => value.CurrentTime).Returns(time ?? new ReactivePropertySlim<MediaTime>());
        return new PropertyEditorTestHost.ServiceVisitor(
            (typeof(HistoryManager), history), (typeof(IEditorClock), clock.Object), (typeof(Element), element));
    }

    private static bool IsSeparated(IPropertyEditorContext context)
    {
        HeadlessTestHelpers.Settle();
        bool separated = false;
        using IDisposable _ = ((PropertyEditorViewModel)context).SeparatedProperties.Subscribe(value => separated = value != null);
        return separated;
    }

    [AvaloniaTest]
    public void Two_properties_take_one_row_in_place_of_the_first()
    {
        using var scale = new DisposableContexts(CreateContexts(new ScaleTransform()));
        Assert.That(scale.Contexts, Has.Length.EqualTo(2));
        Assert.That(scale.Contexts[0], Is.TypeOf<NumberEditorViewModel<float>>(), "The scale before the pair stays first.");
        var combined = (PointRow)scale.Contexts[1];
        Assert.That(combined.EditedProperties.Select(p => p.GetEngineProperty()!.Name), Is.EqualTo(new[] { "ScaleX", "ScaleY" }));
        Assert.That(combined.Header, Is.EqualTo($"{GraphicsStrings.ScaleTransform_ScaleXY} (%)"));

        using var shape = new DisposableContexts(CreateContexts(new RectShape()));
        Assert.That(shape.Contexts[0], Is.TypeOf<SizeRow>());
        Assert.That(((PropertyEditorViewModel)shape.Contexts[0]).Header, Is.EqualTo(Strings.Size));
    }

    private sealed class DisposableContexts(IPropertyEditorContext[] contexts) : IDisposable
    {
        public IPropertyEditorContext[] Contexts { get; } = contexts;

        public void Dispose()
        {
            foreach (IPropertyEditorContext context in Contexts) context.Dispose();
        }
    }

    // A row that names a missing property, mixes value types or cannot animate would silently keep a row for each.
    [AvaloniaTest]
    public void Every_marked_property_makes_a_row_with_the_property_it_names()
    {
        Type[] types = typeof(EngineObject).Assembly.GetTypes()
            .Where(type => type is { IsAbstract: false, ContainsGenericParameters: false }
                && typeof(EngineObject).IsAssignableFrom(type)
                && type.GetConstructor(Type.EmptyTypes) != null
                && type.GetProperties().Any(property => property.GetCustomAttribute<CombinedEditorAttribute>() != null))
            .ToArray();
        Assert.That(types, Has.Length.GreaterThan(10));

        foreach (Type type in types)
        {
            var owner = (EngineObject)Activator.CreateInstance(type)!;
            IProperty[] marked = owner.GetDisplayProperties()
                .Where(property => property.GetAttributes()?.OfType<CombinedEditorAttribute>().Any() == true)
                .ToArray();
            Assert.That(marked, Is.Not.Empty, type.FullName);
            using var contexts = new DisposableContexts(CreateContexts(owner));
            foreach (IProperty property in marked)
            {
                CombinedEditorAttribute attribute = property.GetAttributes()!.OfType<CombinedEditorAttribute>().Single();
                Assert.That(attribute.GetName(), Is.Not.Null.And.Not.Empty, $"{type.Name}.{property.Name}");
                var row = contexts.Contexts.OfType<PropertyEditorViewModel>()
                    .SingleOrDefault(context => context.EditedProperties.Any(p => ReferenceEquals(p.GetEngineProperty(), property)));
                string[] names = attribute.Third is { } third
                    ? [property.Name, attribute.Second, third]
                    : [property.Name, attribute.Second];
                Assert.That(row?.EditedProperties.Select(p => p.GetEngineProperty()!.Name), Is.EqualTo(names), $"{type.Name}.{property.Name}");
            }
        }
    }

    // An extension may leave the row unnamed. The panel, the graph editor and the inline view then all name it after
    // the first property, as the panel names a row of its own.
    [AvaloniaTest]
    public void A_row_the_attribute_does_not_name_takes_the_first_property_s_name_everywhere()
    {
        var owner = new UnnamedPairOwner();
        using var contexts = new DisposableContexts(CreateContexts(owner));
        var row = contexts.Contexts.OfType<PointRow>().Single();

        Assert.That(row.Header, Is.EqualTo("Offset X"));
        // The graph editor's tree and the inline view show the pair under its own name.
        Assert.That(PropertyPair.Find(owner.OffsetX)!.DisplayName, Is.EqualTo("Offset X"));
    }

    // An extension's properties may belong to an object that is not an engine object, whose properties never stand as
    // one. An editor that took them as a pair would fail to show them, and the panel would report that as Beutl's own
    // failure.
    [AvaloniaTest]
    public void The_pair_of_an_owner_that_is_not_an_engine_object_takes_a_row_each()
    {
        var owner = new NonEnginePairOwner();
        IPropertyAdapter[] adapters = [PropertyAdapterFactory.CreateAdapter(owner.X, owner), PropertyAdapterFactory.CreateAdapter(owner.Y, owner)];

        foreach (PropertyEditorRegistration registration in PropertyEditorResolver.RegistrationsOf(PropertyEditorExtension.Instance))
        {
            if (registration.Tier != PropertyEditorTier.Match || registration.Match!(adapters) is not { Count: > 0 } taken) continue;
            Assert.DoesNotThrow(() => registration.CreateContext(taken)?.Dispose());
        }

        var contexts = new List<IPropertyEditorContext>();
        PropertyEditorResolver.CreateContexts([.. adapters], [PropertyEditorExtension.Instance], PropertyEditorSurface.Panel, contexts.Add);
        using var rows = new DisposableContexts([.. contexts]);
        Assert.That(rows.Contexts, Has.Length.EqualTo(2).And.All.TypeOf<NumberEditorViewModel<float>>());
    }

    // A row is a view of its first property's pair, so it joins only what that pair joins. Here B carries the attribute
    // but belongs to A's pair, which the attribute on A forms first: shown without A, B and C take a row each instead of
    // a row whose pair is another; shown with A, A and B form the row as before.
    [AvaloniaTest]
    public void A_row_joins_only_the_properties_its_first_property_s_pair_joins()
    {
        var owner = new OverlappingPairOwner();
        IPropertyAdapter Adapter(AnimatableProperty<float> property) => PropertyAdapterFactory.CreateAdapter(property, owner);

        var withoutA = new List<IPropertyEditorContext>();
        PropertyEditorResolver.CreateContexts([Adapter(owner.B), Adapter(owner.C)], [PropertyEditorExtension.Instance],
            PropertyEditorSurface.Panel, withoutA.Add);
        using var rowsWithoutA = new DisposableContexts([.. withoutA]);
        Assert.That(rowsWithoutA.Contexts, Has.Length.EqualTo(2).And.All.TypeOf<NumberEditorViewModel<float>>());

        var all = new List<IPropertyEditorContext>();
        PropertyEditorResolver.CreateContexts([Adapter(owner.A), Adapter(owner.B), Adapter(owner.C)],
            [PropertyEditorExtension.Instance], PropertyEditorSurface.Panel, all.Add);
        using var rows = new DisposableContexts([.. all]);
        var row = rows.Contexts.OfType<PointRow>().Single();
        Assert.Multiple(() =>
        {
            Assert.That(row.EditedProperties.Select(p => p.GetEngineProperty()), Is.EqualTo(new IProperty[] { owner.A, owner.B }));
            Assert.That(row.Header, Is.EqualTo("A"));
            Assert.That(rows.Contexts, Has.Length.EqualTo(2));
        });
    }

    // The first attribute that names a property decides its group; one that names a missing property leaves it alone.
    [AvaloniaTest]
    public void A_group_with_a_missing_property_is_no_pair_and_no_later_group_takes_its_place()
    {
        var owner = new MissingMemberOwner();

        Assert.Multiple(() =>
        {
            Assert.That(PropertyPair.Find(owner.A), Is.Null);
            Assert.That(PropertyPair.Find(owner.B), Is.Null);
        });
    }

    [AvaloniaTest]
    public void The_values_show_with_the_names_of_their_axes()
    {
        var transform = new ScaleTransform(30, 40);
        using PropertyEditorTestHost.HistoryScope history = new(transform);
        using var combined = CreateCombined(transform);
        combined.Accept(Services(history.History));
        var editor = (Vector2Editor<float>)((PropertyLinkRow)((StackPanel)CreateControl(combined)).Children[0]).Editor;

        Assert.Multiple(() =>
        {
            Assert.That(editor.FirstValue, Is.EqualTo(30));
            Assert.That(editor.SecondValue, Is.EqualTo(40));
            Assert.That(editor.FirstHeader, Is.EqualTo("X"));
            Assert.That(editor.SecondHeader, Is.EqualTo("Y"));
        });

        transform.ScaleY.Value = 75;
        Assert.That(editor.SecondValue, Is.EqualTo(75), "An edit made elsewhere shows.");
    }

    [AvaloniaTest]
    public void Width_and_height_keep_their_own_names()
    {
        var shape = new RectShape();
        using PropertyEditorTestHost.HistoryScope history = new(shape);
        using var combined = CreateCombined(shape);
        combined.Accept(Services(history.History));
        var editor = (Vector2Editor<float>)((PropertyLinkRow)((StackPanel)CreateControl(combined)).Children[0]).Editor;

        Assert.That(editor.FirstHeader, Is.EqualTo(Strings.Width));
        Assert.That(editor.SecondHeader, Is.EqualTo(Strings.Height));
    }

    [AvaloniaTest]
    public void An_edit_writes_the_values_of_both_as_one_history_entry()
    {
        var transform = new TranslateTransform(1, 2);
        using PropertyEditorTestHost.HistoryScope history = new(transform);
        using var combined = CreateCombined(transform);
        combined.Accept(Services(history.History));
        history.History.Commit();
        int before = history.History.UndoCount;

        Assert.That(combined.PreviewEdit((10, 20), new ValueEditRequest { Relative = true }), Is.EqualTo((10f, 20f)));
        combined.ConfirmEdit((1, 2), (10, 20));

        Assert.That((transform.X.Value, transform.Y.Value), Is.EqualTo((10f, 20f)));
        Assert.That(history.History.UndoCount, Is.EqualTo(before + 1));
        history.History.Undo();
        Assert.That((transform.X.Value, transform.Y.Value), Is.EqualTo((1f, 2f)));
    }

    [AvaloniaTest]
    public void Typing_in_a_box_changes_only_its_property()
    {
        var transform = new TranslateTransform(1, 2);
        using PropertyEditorTestHost.HistoryScope history = new(transform);
        using var combined = CreateCombined(transform);
        combined.Accept(Services(history.History));
        history.History.Commit();
        int before = history.History.UndoCount;
        var window = new Window { Width = 480, Height = 200, Content = CreateControl(combined) };
        try
        {
            window.Show();
            HeadlessTestHelpers.Render(3);
            TextBox[] boxes = window.GetVisualDescendants().OfType<TextBox>().ToArray();
            boxes[0].Focus();
            boxes[0].SelectAll();
            window.KeyTextInput("75");
            boxes[1].Focus();
            HeadlessTestHelpers.Render(3);

            Assert.That((transform.X.Value, transform.Y.Value), Is.EqualTo((75f, 2f)));
            Assert.That(history.History.UndoCount, Is.EqualTo(before + 1));
            history.History.Undo();
            Assert.That(transform.X.Value, Is.EqualTo(1));
        }
        finally { window.Close(); }
    }

    [AvaloniaTest]
    public void Each_value_follows_its_own_range()
    {
        var shape = new RectShape();
        using PropertyEditorTestHost.HistoryScope history = new(shape);
        using var combined = CreateCombined(shape);
        combined.Accept(Services(history.History));

        Assert.That(combined.PreviewEdit((-5, 7), new ValueEditRequest { Relative = true }), Is.EqualTo((0f, 7f)));
        Assert.That((shape.Width.Value, shape.Height.Value), Is.EqualTo((0f, 7f)));
    }

    [AvaloniaTest]
    public void Reset_returns_both_to_their_defaults_as_one_history_entry()
    {
        var shape = new RectShape { Width = { Value = 5 }, Height = { Value = 6 } };
        using PropertyEditorTestHost.HistoryScope history = new(shape);
        using var combined = CreateCombined(shape);
        combined.Accept(Services(history.History));
        history.History.Commit();
        int before = history.History.UndoCount;

        combined.Reset();

        Assert.That((shape.Width.Value, shape.Height.Value), Is.EqualTo((100f, 100f)));
        Assert.That(history.History.UndoCount, Is.EqualTo(before + 1));
    }

    [AvaloniaTest]
    public void Keyframe_commands_run_on_both_as_one_history_entry()
    {
        var transform = new TranslateTransform(1, 2);
        using var scope = new AnimatedScope(transform);
        using var combined = CreateCombined(transform);
        combined.Accept(Services(scope.History.History, scope.Time));
        scope.History.History.Commit();
        int before = scope.History.History.UndoCount;

        combined.PrepareToEditAnimation();
        Assert.Multiple(() =>
        {
            Assert.That(transform.X.GetKeyFrameAnimation()!.KeyFrames.Select(k => k.Value), Is.EqualTo(new[] { 1f }));
            Assert.That(transform.Y.GetKeyFrameAnimation()!.KeyFrames.Select(k => k.Value), Is.EqualTo(new[] { 2f }));
            Assert.That(scope.History.History.UndoCount, Is.EqualTo(before + 1));
            Assert.That(combined.HasAnimation.Value, Is.True);
            Assert.That(IsSeparated(combined), Is.False, "The row stays: both have one keyframe at the same time.");
        });

        combined.InsertKeyFrame(MediaTime.FromSeconds(1));
        Assert.Multiple(() =>
        {
            Assert.That(transform.X.GetKeyFrameAnimation()!.KeyFrames, Has.Count.EqualTo(2));
            Assert.That(transform.Y.GetKeyFrameAnimation()!.KeyFrames, Has.Count.EqualTo(2));
            Assert.That(scope.History.History.UndoCount, Is.EqualTo(before + 2));
            Assert.That(IsSeparated(combined), Is.False);
        });

        combined.RemoveKeyFrame(MediaTime.FromSeconds(1));
        Assert.Multiple(() =>
        {
            Assert.That(transform.X.GetKeyFrameAnimation()!.KeyFrames, Has.Count.EqualTo(1));
            Assert.That(transform.Y.GetKeyFrameAnimation()!.KeyFrames, Has.Count.EqualTo(1));
            Assert.That(scope.History.History.UndoCount, Is.EqualTo(before + 3));
        });

        combined.RemoveAnimation();
        Assert.Multiple(() =>
        {
            Assert.That(transform.X.GetKeyFrameAnimation(), Is.Null);
            Assert.That(transform.Y.GetKeyFrameAnimation(), Is.Null);
            Assert.That(combined.HasAnimation.Value, Is.False);
            Assert.That(scope.History.History.UndoCount, Is.EqualTo(before + 4));
        });

        scope.History.History.Undo();
        Assert.That(transform.X.GetKeyFrameAnimation(), Is.Not.Null);
        Assert.That(transform.Y.GetKeyFrameAnimation(), Is.Not.Null);
        Assert.That(IsSeparated(combined), Is.False);
    }

    [AvaloniaTest]
    public void The_diamond_adds_and_removes_the_keyframe_of_both()
    {
        var transform = new TranslateTransform();
        transform.X.SetKeyFrameAnimation(Animation(0, 2));
        transform.Y.SetKeyFrameAnimation(Animation(0, 2));
        using var scope = new AnimatedScope(transform);
        using var combined = CreateCombined(transform);
        combined.Accept(Services(scope.History.History, scope.Time));
        scope.History.History.Commit();
        int before = scope.History.History.UndoCount;
        var window = new Window { Width = 480, Height = 200, Content = CreateControl(combined) };
        try
        {
            window.Show();
            scope.Time.Value = MediaTime.FromSeconds(1);
            HeadlessTestHelpers.Render(3);
            var editor = window.GetVisualDescendants().OfType<Vector2Editor<float>>().Single();
            Button diamond = ((Control)editor.MenuContent!).GetVisualDescendants().OfType<Button>().First();

            diamond.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            HeadlessTestHelpers.Render(3);
            Assert.That(transform.X.GetKeyFrameAnimation()!.KeyFrames, Has.Count.EqualTo(3));
            Assert.That(transform.Y.GetKeyFrameAnimation()!.KeyFrames, Has.Count.EqualTo(3));
            Assert.That(combined.IsAtKeyFrame.Value, Is.True);
            Assert.That(editor.IsEffectivelyVisible, Is.True);
            Assert.That(scope.History.History.UndoCount, Is.EqualTo(before + 1));

            diamond.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            HeadlessTestHelpers.Render(3);
            Assert.That(transform.X.GetKeyFrameAnimation()!.KeyFrames, Has.Count.EqualTo(2));
            Assert.That(transform.Y.GetKeyFrameAnimation()!.KeyFrames, Has.Count.EqualTo(2));
            Assert.That(combined.IsAtKeyFrame.Value, Is.False);
            Assert.That(scope.History.History.UndoCount, Is.EqualTo(before + 2));
        }
        finally { window.Close(); }
    }

    [AvaloniaTest]
    public void An_edit_at_a_keyframe_writes_that_keyframe_of_each_property()
    {
        var transform = new TranslateTransform();
        transform.X.SetKeyFrameAnimation(Animation(0, 2));
        transform.Y.SetKeyFrameAnimation(Animation(0, 2));
        using var scope = new AnimatedScope(transform);
        using var combined = CreateCombined(transform);
        combined.Accept(Services(scope.History.History, scope.Time));

        scope.Time.Value = MediaTime.FromSeconds(2);
        Assert.That(combined.IsAtKeyFrame.Value, Is.True);
        combined.PreviewEdit((7, 8), new ValueEditRequest { Relative = true });

        Assert.That(transform.X.GetKeyFrameAnimation()!.KeyFrames.Select(k => k.Value), Is.EqualTo(new[] { 0f, 7f }));
        Assert.That(transform.Y.GetKeyFrameAnimation()!.KeyFrames.Select(k => k.Value), Is.EqualTo(new[] { 0f, 8f }));
    }

    // The row needs the keyframes of its properties at the same times, so an edit of one adds a keyframe to each.
    [AvaloniaTest]
    [TestCase(false)]
    [TestCase(true)]
    public void An_edit_of_one_property_between_keyframes_adds_one_to_each_unless_it_changes_nothing(bool endsAtStart)
    {
        var transform = new TranslateTransform();
        transform.X.SetKeyFrameAnimation(Animation(0, 2));
        transform.Y.SetKeyFrameAnimation(Animation(0, 2));
        foreach (IKeyFrame last in new[] { Keys(transform.X).Last(), Keys(transform.Y).Last() })
            last.Easing.Value = new SplineEasing(0.3f, 0.1f, 0.6f, 0.9f);
        Easing[] easings = [.. Keys(transform.X).Concat(Keys(transform.Y)).Select(key => key.Easing.Value)];
        float At(double seconds) => transform.X.GetKeyFrameAnimation()!.Interpolate(MediaTime.FromSeconds(seconds));
        float start = At(1);
        using var scope = new AnimatedScope(transform);
        using var combined = CreateCombined(transform);
        combined.Accept(Services(scope.History.History, scope.Time));
        scope.Time.Value = MediaTime.FromSeconds(1);
        (float, float) shown = default;
        using IDisposable subscription = combined.EditValue.Subscribe(value => shown = value);
        Assert.That(shown, Is.EqualTo((start, start)));

        var first = new ValueEditRequest { EditedComponents = 0b01 };
        combined.PreviewEdit((7, start), first);
        Assert.That(IsSeparated(combined), Is.False, "The row stays while the edit goes on.");
        scope.Time.Value = MediaTime.FromSeconds(1.5);
        Assert.That(shown, Is.EqualTo((7f, start)), "The row stays at the frame the edit began at.");
        (float, float) end = (endsAtStart ? start : 8, start);
        combined.PreviewEdit(end, first);
        combined.ConfirmEdit((start, start), end);

        Assert.Multiple(() =>
        {
            Assert.That(Keys(transform.X).Select(key => key.Value), Is.EqualTo(endsAtStart ? new object[] { 0f, 2f } : [0f, 8f, 2f]));
            Assert.That(Keys(transform.Y).Select(key => key.Value), Is.EqualTo(endsAtStart ? new object[] { 0f, 2f } : [0f, start, 2f]));
            Assert.That(scope.History.History.UndoCount, Is.EqualTo(endsAtStart ? 0 : 1));
            Assert.That(scope.History.History.HasPendingOperations, Is.False);
            Assert.That(IsSeparated(combined), Is.False);
        });

        if (!endsAtStart) scope.History.History.Undo();
        Assert.Multiple(() =>
        {
            Assert.That(Keys(transform.X).Concat(Keys(transform.Y)).Select(key => key.Easing.Value), Is.EqualTo(easings));
            Assert.That(IsSeparated(combined), Is.False);
            Assert.That(shown, Is.EqualTo((At(1.5), At(1.5))), "The row follows the playhead again.");
        });

        static IEnumerable<IKeyFrame> Keys(IProperty<float> property) => property.GetKeyFrameAnimation()!.KeyFrames;
    }

    [AvaloniaTest]
    public void Removing_the_only_keyframe_of_the_row_ends_the_animation_of_each_property()
    {
        var transform = new TranslateTransform(1, 2);
        transform.X.SetKeyFrameAnimation(new KeyFrameAnimation<float> { KeyFrames = { new KeyFrame<float> { Value = { Value = 5 } } } });
        transform.Y.SetKeyFrameAnimation(new KeyFrameAnimation<float> { KeyFrames = { new KeyFrame<float> { Value = { Value = 6 } } } });
        using var scope = new AnimatedScope(transform);
        using var combined = CreateCombined(transform);
        combined.Accept(Services(scope.History.History, scope.Time));

        combined.RemoveKeyFrame(MediaTime.Zero);
        Assert.Multiple(() =>
        {
            Assert.That(transform.X.GetKeyFrameAnimation(), Is.Null);
            Assert.That(transform.Y.GetKeyFrameAnimation(), Is.Null);
            Assert.That((transform.X.Value, transform.Y.Value), Is.EqualTo((5f, 6f)));
            Assert.That(IsSeparated(combined), Is.False);
            Assert.That(scope.History.History.UndoCount, Is.EqualTo(1));
        });

        scope.History.History.Undo();
        Assert.That(transform.X.GetKeyFrameAnimation()!.KeyFrames.Concat(transform.Y.GetKeyFrameAnimation()!.KeyFrames)
            .Select(key => key.Value), Is.EqualTo(new object[] { 5f, 6f }));
        Assert.That((transform.X.Value, transform.Y.Value), Is.EqualTo((1f, 2f)));
    }

    [AvaloniaTest]
    public void The_keyframe_arrows_seek_with_the_first_property_s_keyframes()
    {
        var transform = new TranslateTransform();
        transform.X.SetKeyFrameAnimation(Animation(0, 2));
        transform.Y.SetKeyFrameAnimation(Animation(0, 2));
        using var scope = new AnimatedScope(transform);
        var clock = new Mock<IEditorClock>();
        clock.SetupGet(value => value.CurrentTime).Returns(scope.Time);
        clock.Setup(value => value.Seek(It.IsAny<MediaTime>())).Callback<MediaTime>(time => scope.Time.Value = time);
        using var combined = CreateCombined(transform);
        combined.Accept(new PropertyEditorTestHost.ServiceVisitor(
            (typeof(HistoryManager), scope.History.History), (typeof(IEditorClock), clock.Object)));

        Assert.That(combined.KeyFrameCount.Value, Is.EqualTo(2));
        combined.KeyFrameIndex.Value = 1;

        Assert.That(scope.Time.Value, Is.EqualTo(MediaTime.FromSeconds(2)));
        Assert.That(combined.IsAtKeyFrame.Value, Is.True);
        combined.PreviewEdit((7, 8), new ValueEditRequest { Relative = true });
        Assert.That(transform.Y.GetKeyFrameAnimation()!.KeyFrames.Select(k => k.Value), Is.EqualTo(new[] { 0f, 8f }));
    }

    public static IEnumerable<TestCaseData> Differences()
    {
        yield return new TestCaseData(new Action<TranslateTransform>(t => t.X.SetKeyFrameAnimation(Animation(0, 1))))
            .SetArgDisplayNames("One_has_keyframes");
        yield return new TestCaseData(new Action<TranslateTransform>(t => t.Y.Expression = Expression.Create<float>("1f")))
            .SetArgDisplayNames("One_has_an_expression");
        yield return new TestCaseData(new Action<TranslateTransform>(t =>
        {
            t.X.SetKeyFrameAnimation(Animation(0, 1));
            t.Y.SetKeyFrameAnimation(Animation(0, 2));
        })).SetArgDisplayNames("Keyframes_at_other_times");
        yield return new TestCaseData(new Action<TranslateTransform>(t =>
        {
            t.X.SetKeyFrameAnimation(Animation(0, 1));
            t.Y.SetKeyFrameAnimation(Animation(0, 1));
            t.Y.GetKeyFrameAnimation()!.UseGlobalClock.Value = true;
        })).SetArgDisplayNames("Another_clock");
    }

    [AvaloniaTest]
    [TestCaseSource(nameof(Differences))]
    public void A_row_for_each_shows_while_the_two_differ(Action<TranslateTransform> differ)
    {
        var transform = new TranslateTransform();
        using PropertyEditorTestHost.HistoryScope history = new(transform);
        using var combined = CreateCombined(transform);
        combined.Accept(Services(history.History));
        var window = new Window { Width = 480, Height = 300, Content = CreateControl(combined) };
        try
        {
            window.Show();
            HeadlessTestHelpers.Render(3);
            var editor = window.GetVisualDescendants().OfType<Vector2Editor<float>>().Single();
            Assert.That(editor.IsEffectivelyVisible, Is.True);
            Assert.That(window.GetVisualDescendants().OfType<NumberEditor<float>>(), Is.Empty);

            differ(transform);
            HeadlessTestHelpers.Render(3);

            Assert.That(editor.IsEffectivelyVisible, Is.False);
            NumberEditor<float>[] rows = window.GetVisualDescendants().OfType<NumberEditor<float>>().ToArray();
            Assert.That(rows.Select(row => row.Header), Is.EqualTo(new[] { "X", "Y" }));
            Assert.That(rows.All(row => row.IsEffectivelyVisible && row.MenuContent != null), Is.True);
            Assert.That(combined.HasAnimation.Value, Is.False, "No keyframes stand for both.");
            Assert.That(combined.CanUnseparateComponents.Value, Is.False);

            transform.X.Expression = null;
            transform.Y.Expression = null;
            transform.X.SetKeyFrameAnimation(null);
            transform.Y.SetKeyFrameAnimation(null);
            HeadlessTestHelpers.Render(3);

            Assert.That(editor.IsEffectivelyVisible, Is.True, "The row returns once they match.");
            Assert.That(window.GetVisualDescendants().OfType<NumberEditor<float>>(), Is.Empty);
        }
        finally { window.Close(); }
    }

    [AvaloniaTest]
    public void Moving_one_keyframe_splits_the_row_and_moving_it_back_rejoins_it()
    {
        var transform = new TranslateTransform();
        transform.X.SetKeyFrameAnimation(Animation(0, 1));
        transform.Y.SetKeyFrameAnimation(Animation(0, 1));
        using PropertyEditorTestHost.HistoryScope history = new(transform);
        using var combined = CreateCombined(transform);
        combined.Accept(Services(history.History));
        Assert.That(IsSeparated(combined), Is.False);

        IKeyFrame key = transform.Y.GetKeyFrameAnimation()!.KeyFrames[1];
        key.KeyTime.Value = MediaTime.FromSeconds(3);
        Assert.That(IsSeparated(combined), Is.True);

        key.KeyTime.Value = MediaTime.FromSeconds(1);
        Assert.That(IsSeparated(combined), Is.False);

        transform.X.GetKeyFrameAnimation()!.KeyFrames.Add(new KeyFrame<float> { KeyTime = { Value = MediaTime.FromSeconds(4) } });
        Assert.That(IsSeparated(combined), Is.True, "Adding a keyframe to one differs too.");
    }

    // The edit that makes the two match runs in the row's own editor, which rejoining the rows disposes.
    [AvaloniaTest]
    public void A_row_s_own_edit_can_rejoin_the_rows()
    {
        var transform = new TranslateTransform();
        transform.X.SetKeyFrameAnimation(Animation(0, 1));
        using PropertyEditorTestHost.HistoryScope history = new(transform);
        using var combined = CreateCombined(transform);
        combined.Accept(Services(history.History));
        history.History.Commit();
        int before = history.History.UndoCount;
        var window = new Window { Width = 480, Height = 300, Content = CreateControl(combined) };
        try
        {
            window.Show();
            HeadlessTestHelpers.Render(3);
            var row = (PropertyEditorViewModel)window.GetVisualDescendants().OfType<NumberEditor<float>>().First().DataContext!;

            row.RemoveAnimation();
            HeadlessTestHelpers.Render(3);

            Assert.That(transform.X.GetKeyFrameAnimation(), Is.Null);
            Assert.That(history.History.UndoCount, Is.EqualTo(before + 1));
            Assert.That(window.GetVisualDescendants().OfType<Vector2Editor<float>>().Single().IsEffectivelyVisible, Is.True);
            Assert.That(window.GetVisualDescendants().OfType<NumberEditor<float>>(), Is.Empty);
            Assert.That(row.IsDisposed, Is.True);

            history.History.Undo();
            HeadlessTestHelpers.Render(3);
            Assert.That(transform.X.GetKeyFrameAnimation(), Is.Not.Null);
            Assert.That(window.GetVisualDescendants().OfType<NumberEditor<float>>().Count(e => e.IsEffectivelyVisible), Is.EqualTo(2));
        }
        finally { window.Close(); }
    }

    // Typing in one field of the row carries the other field's shown result, which must not replace its own value.
    [AvaloniaTest]
    public void Typing_one_field_under_an_expression_keeps_the_other_property()
    {
        var transform = new TranslateTransform();
        transform.X.Value = 100;
        transform.Y.Value = 200;
        using PropertyEditorTestHost.HistoryScope history = new(transform);
        using var combined = CreateCombined(transform);
        combined.Accept(Services(history.History));
        Assert.That(combined.SetExpression("new Point(150, 250)", out string? error), Is.True, error);

        combined.SetCurrentValueAndGetCoerced(new Beutl.Graphics.Point(120f, 250f), relative: false);
        combined.SetValue(new Beutl.Graphics.Point(150f, 250f), new Beutl.Graphics.Point(120f, 250f));

        Assert.That((transform.X.Value, transform.Y.Value), Is.EqualTo((120f, 200f)));
    }

    [AvaloniaTest]
    public void One_expression_reaches_both_as_one_history_entry()
    {
        var transform = new TranslateTransform();
        using PropertyEditorTestHost.HistoryScope history = new(transform);
        using var combined = CreateCombined(transform);
        combined.Accept(Services(history.History));
        history.History.Commit();
        int before = history.History.UndoCount;

        Assert.That(combined.SetExpression("new Point(Time + 10, 20)", out string? error), Is.True, error);

        var context = new EvaluationContext(MediaTime.FromSeconds(2));
        Assert.Multiple(() =>
        {
            Assert.That(transform.X.Evaluate(context), Is.EqualTo(12f));
            Assert.That(transform.Y.Evaluate(context), Is.EqualTo(20f));
            Assert.That(history.History.UndoCount, Is.EqualTo(before + 1));
            Assert.That(IsSeparated(combined), Is.False);
            Assert.That(combined.HasExpression.Value, Is.True);
            Assert.That(combined.CanEdit.Value, Is.True);
            Assert.That(combined.GetExpressionString(), Is.EqualTo("new Point(Time + 10, 20)"));
        });

        history.History.Undo();
        Assert.Multiple(() =>
        {
            Assert.That(transform.X.HasExpression, Is.False);
            Assert.That(transform.Y.HasExpression, Is.False);
            Assert.That(combined.HasExpression.Value, Is.False);
            Assert.That(combined.CanEdit.Value, Is.True);
        });
    }

    [AvaloniaTest]
    public void A_width_and_a_height_take_a_size_and_nothing_else()
    {
        var shape = new RectShape();
        using PropertyEditorTestHost.HistoryScope history = new(shape);
        using var combined = CreateCombined(shape);
        combined.Accept(Services(history.History));
        history.History.Commit();
        int before = history.History.UndoCount;

        foreach (string wrong in new[] { "new Point(1, 2)", "1f", "not an expression" })
        {
            Assert.That(combined.SetExpression(wrong, out string? problem), Is.False, wrong);
            Assert.That(problem, Is.Not.Empty);
        }
        Assert.That(shape.Width.HasExpression, Is.False);
        Assert.That(history.History.UndoCount, Is.EqualTo(before));

        Assert.That(combined.SetExpression("new Size(Sin(Time) * 100, 50)", out string? error), Is.True, error);
        var context = new EvaluationContext(MediaTime.Zero);
        Assert.That(shape.Width.Evaluate(context), Is.EqualTo(0f));
        Assert.That(shape.Height.Evaluate(context), Is.EqualTo(50f));
    }

    [AvaloniaTest]
    public void Removing_the_expression_removes_it_from_both_as_one_history_entry()
    {
        var transform = new TranslateTransform();
        using PropertyEditorTestHost.HistoryScope history = new(transform);
        using var combined = CreateCombined(transform);
        combined.Accept(Services(history.History));
        Assert.That(combined.SetExpression("new Point(1, 2)", out string? error), Is.True, error);
        int before = history.History.UndoCount;

        combined.RemoveExpression();

        Assert.Multiple(() =>
        {
            Assert.That(transform.X.HasExpression, Is.False);
            Assert.That(transform.Y.HasExpression, Is.False);
            Assert.That(history.History.UndoCount, Is.EqualTo(before + 1));
            Assert.That(IsSeparated(combined), Is.False);
        });
    }

    [AvaloniaTest]
    public void An_expression_keeps_both_animations_and_undo_removes_only_the_expression()
    {
        var transform = new TranslateTransform();
        var xAnimation = Animation(0, 1);
        var yAnimation = Animation(0, 1);
        transform.X.SetKeyFrameAnimation(xAnimation);
        transform.Y.SetKeyFrameAnimation(yAnimation);
        using PropertyEditorTestHost.HistoryScope history = new(transform);
        using var combined = CreateCombined(transform);
        combined.Accept(Services(history.History));
        history.History.Commit();

        Assert.That(combined.SetExpression("new Point(1, 2)", out string? error), Is.True, error);
        Assert.Multiple(() =>
        {
            Assert.That(transform.X.GetKeyFrameAnimation(), Is.SameAs(xAnimation));
            Assert.That(transform.Y.GetKeyFrameAnimation(), Is.SameAs(yAnimation));
            Assert.That(transform.X.HasExpression, Is.True);
            Assert.That(transform.Y.HasExpression, Is.True);
            Assert.That(combined.HasAnimation.Value, Is.True);
            Assert.That(combined.HasExpression.Value, Is.True);
            Assert.That(IsSeparated(combined), Is.False);
        });

        history.History.Undo();
        Assert.Multiple(() =>
        {
            Assert.That(transform.X.GetKeyFrameAnimation(), Is.SameAs(xAnimation));
            Assert.That(transform.Y.GetKeyFrameAnimation(), Is.SameAs(yAnimation));
            Assert.That(transform.X.HasExpression, Is.False);
            Assert.That(transform.Y.HasExpression, Is.False);
            Assert.That(IsSeparated(combined), Is.False);
