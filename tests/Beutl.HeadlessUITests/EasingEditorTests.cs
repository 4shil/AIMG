using System.ComponentModel.DataAnnotations;
using System.Globalization;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Automation.Peers;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.NUnit;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.VisualTree;
using Beutl.Animation.Easings;
using Beutl.Controls.PropertyEditors;
using Beutl.Editor;
using Beutl.Editor.Components.Helpers;
using Beutl.Editor.Components.PropertyEditors.ViewModels;
using Beutl.Editor.PropertyEditors;
using Beutl.Engine;
using Beutl.Language;
using Beutl.PropertyAdapters;
using Beutl.Services;
using Beutl.Testing.Headless;
using static Beutl.HeadlessUITests.PropertyEditorTestHost;

namespace Beutl.HeadlessUITests;

[TestFixture]
public sealed class EasingEditorTests
{
    // EasingCurveEditor insets its plot so handles on the corners stay inside the bounds.
    private const double PlotInset = 12;

    [AvaloniaTest]
    [TestCase(EditorSurface.Property)]
    [TestCase(EditorSurface.Node)]
    [TestCase(EditorSurface.Settings)]
    [TestCase(EditorSurface.ListItem)]
    public void Easing_property_uses_the_easing_editor_in_every_context(EditorSurface surface)
    {
        var holder = new EasingHolder();
        var (vm, control) = CreateControl(new EnginePropertyAdapter<Easing>(holder.Curve, holder), surface);
        using var _ = vm;

        Assert.That(vm, Is.TypeOf<EasingEditorViewModel<Easing>>());
        Assert.That(vm.GetService(typeof(LibraryService)), Is.SameAs(TestShell.Library));
        Assert.That(control, Is.TypeOf<EasingEditor>());
        var editor = (EasingEditor)control;
        Assert.Multiple(() =>
        {
            Assert.That(editor.Value, Is.SameAs(holder.Curve.Value));
            Assert.That(editor.Items!.Select(item => item.Type),
                Does.Contain(typeof(LinearEasing)).And.Contain(typeof(SplineEasing)).And.Contain(typeof(BounceEaseInOut)));
        });
    }

    [AvaloniaTest]
    public void Derived_easing_property_offers_only_assignable_easings()
    {
        var holder = new EasingHolder();
        var (vm, control) = CreateControl(new EnginePropertyAdapter<SplineEasing>(holder.Spline, holder));
        using var _ = vm;

        Assert.That(vm, Is.TypeOf<EasingEditorViewModel<SplineEasing>>());
        Assert.That(((EasingEditor)control).Items!.Select(item => item.Type), Is.EqualTo(new[] { typeof(SplineEasing) }));
    }

    [Test]
    public void Registered_easings_follow_the_built_in_ones_with_their_display_names()
    {
        EasingItem[] items = EasingItems.CreateEditorItems(
            typeof(Easing),
            [typeof(DisplayedEasing), typeof(AbstractEasing), typeof(ParameterizedEasing), typeof(ThrowingEasing), typeof(LinearEasing)],
            _ => null);
        EasingItem[] splines = EasingItems.CreateEditorItems(
            typeof(SplineEasing), [typeof(DisplayedEasing), typeof(DerivedSpline)], _ => null);

        Assert.Multiple(() =>
        {
            Assert.That(items[^1].Type, Is.EqualTo(typeof(DisplayedEasing)));
            Assert.That(items[^1].DisplayName, Is.EqualTo("Custom wave"));
            Assert.That(items[^1].Description, Is.EqualTo("A registered test easing"));
            Assert.That(items.Count(item => item.Type == typeof(LinearEasing)), Is.EqualTo(1));
            Assert.That(items.Select(item => item.Type),
                Has.None.EqualTo(typeof(AbstractEasing))
                    .And.None.EqualTo(typeof(ParameterizedEasing))
                    .And.None.EqualTo(typeof(ThrowingEasing)));
            Assert.That(splines.Select(item => item.Type), Is.EqualTo(new[] { typeof(SplineEasing), typeof(DerivedSpline) }));
        });
    }

    [Test]
    public void Configured_easing_presets_each_get_a_choice_beside_the_type_based_fallback()
    {
        using var library = new LibraryService();
        const string firstId = "Beutl.HeadlessUITests.Easing.First";
        const string secondId = "Beutl.HeadlessUITests.Easing.Second";
        var first = new SingleTypeLibraryItem(
            KnownLibraryItemFormats.Easing,
            typeof(SplineEasing),
            "First spline preset",
            null,
            firstId,
            () => new SplineEasing(0.2f, 0f, 0.4f, 1f));
        var second = new SingleTypeLibraryItem(
            KnownLibraryItemFormats.Easing,
            typeof(SplineEasing),
            "Second spline preset",
            null,
            secondId,
            () => new SplineEasing(0.8f, 0f, 0.9f, 1f));
        using var registration = library.RegisterItems([first, second]);

        EasingItem[] items = EasingItems.CreateEditorItems(typeof(Easing), library);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(items.Count(item => item.DisplayName == "First spline preset"), Is.EqualTo(1));
            Assert.That(items.Count(item => item.DisplayName == "Second spline preset"), Is.EqualTo(1));
            Assert.That(items.Count(item => item.Type == typeof(SplineEasing)
                                             && item.DisplayName is not ("First spline preset" or "Second spline preset")),
                Is.EqualTo(1), "The built-in SplineEasing type choice stays once beside the configured presets.");
        }
    }

    [Test]
    public void Library_registered_names_take_precedence_over_display_attributes()
    {
        var registration = new SingleTypeLibraryItem(
            KnownLibraryItemFormats.Easing, typeof(DisplayedEasing), "Library wave", "Registered description");
        EasingItem item = EasingItems.CreateEditorItems(
                typeof(Easing), [typeof(DisplayedEasing)], type => type == typeof(DisplayedEasing) ? registration : null)
            .Single(item => item.Type == typeof(DisplayedEasing));

        Assert.Multiple(() =>
        {
            Assert.That(item.DisplayName, Is.EqualTo("Library wave"));
            Assert.That(item.Description, Is.EqualTo("Registered description"));
        });
    }

    [Test]
    public void A_multiple_format_easing_registration_keeps_its_name_and_description()
    {
        using var library = new LibraryService();
        var item = new MultipleTypeLibraryItem("Shared easing", "Registered for several formats")
            .Bind<DisplayedEasing>(KnownLibraryItemFormats.Easing);
        using var registration = library.RegisterItems([item]);

        EasingItem registered = EasingItems.CreateEditorItems(typeof(Easing), library)
            .Single(easing => easing.Type == typeof(DisplayedEasing));

        Assert.Multiple(() =>
        {
            Assert.That(registered.DisplayName, Is.EqualTo("Shared easing"));
            Assert.That(registered.Description, Is.EqualTo("Registered for several formats"));
        });
    }

    [AvaloniaTest]
    public void Switching_between_two_presets_of_the_same_type_updates_the_value()
    {
        var firstRegistration = new SingleTypeLibraryItem(
            KnownLibraryItemFormats.Easing,
            typeof(SplineEasing),
            "First configured spline",
            null,
            "Beutl.Tests.Switch.First",
            () => new SplineEasing(0.1f, 0f, 0.2f, 1f));
        var secondRegistration = new SingleTypeLibraryItem(
            KnownLibraryItemFormats.Easing,
            typeof(SplineEasing),
            "Second configured spline",
            null,
            "Beutl.Tests.Switch.Second",
            () => new SplineEasing(0.8f, 0f, 0.9f, 1f));
        using var registration = TestShell.Library.RegisterItems([firstRegistration, secondRegistration]);
        var holder = new EasingHolder();
        holder.Curve.Value = new SplineEasing(0.5f, 0.1f, 0.7f, 0.9f);
        using var scope = new CurveEditorScope(holder, holder.Curve, height: 320);
        Window window = scope.Window;
        try
        {
            window.Show();
            HeadlessTestHelpers.Render(3);
            ComboBox comboBox = scope.Editor.GetVisualDescendants().OfType<ComboBox>().Single();
            EasingItem first = scope.Editor.Items!.Single(item => item.DisplayName == "First configured spline");
            EasingItem second = scope.Editor.Items!.Single(item => item.DisplayName == "Second configured spline");

            comboBox.SelectedItem = first;
            HeadlessTestHelpers.Render();
            Easing? firstValue = holder.Curve.Value;
            comboBox.SelectedItem = second;
            HeadlessTestHelpers.Render();

            Assert.Multiple(() =>
            {
                Assert.That(firstValue, Is.TypeOf<SplineEasing>());
                Assert.That(holder.Curve.Value, Is.Not.SameAs(firstValue));
                Assert.That(comboBox.SelectedItem, Is.SameAs(second));
            });
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaTest]
    public void The_preset_list_shows_the_readable_localized_name()
    {
        var holder = new EasingHolder();
        holder.Curve.Value = new CircularEaseInOut();
        using var scope = new CurveEditorScope(holder, holder.Curve, height: 320);
        Window window = scope.Window;
        try
        {
            window.Show();
            HeadlessTestHelpers.Render(3);
            ComboBox comboBox = scope.Editor.GetVisualDescendants().OfType<ComboBox>().Single();
            EasingItem circular = scope.Editor.Items!.Single(item => item.Type == typeof(CircularEaseInOut));

            Assert.Multiple(() =>
            {
                Assert.That(circular.DisplayName, Is.EqualTo(GraphicsStrings.CircularEaseInOut));
                Assert.That(circular.DisplayName, Is.Not.EqualTo(nameof(CircularEaseInOut)));
                Assert.That(circular.DisplayName, Does.Contain("·"));
                Assert.That(((EasingItem)comboBox.SelectedItem!).DisplayName, Is.EqualTo(circular.DisplayName));
            });

            comboBox.IsDropDownOpen = true;
            HeadlessTestHelpers.Render(3);
            string[] rendered = [.. comboBox.GetVisualDescendants().OfType<TextBlock>().Select(text => text.Text ?? "")];
            Assert.Multiple(() =>
            {
                Assert.That(rendered, Does.Contain(GraphicsStrings.CircularEaseInOut),
                    "The ComboBox renders the readable display name.");
                Assert.That(rendered, Does.Not.Contain(nameof(CircularEaseInOut)),
                    "The ComboBox does not fall back to the class name.");
            });
            HeadlessCapture.SaveIfRequested(window, nameof(EasingEditorTests), "localized-preset-names");
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaTest]
    public void Choosing_an_easing_writes_a_new_instance_as_one_history_entry()
    {
        var holder = new EasingHolder();
        Easing original = holder.Curve.Value;
        using var scope = new CurveEditorScope(holder, holder.Curve, height: 320);
        EasingEditor editor = scope.Editor;
        Window window = scope.Window;
        try
        {
            window.Show();
            HeadlessTestHelpers.Render(3);
            ComboBox comboBox = editor.GetVisualDescendants().OfType<ComboBox>().Single();
            Assert.That(SelectedType(comboBox), Is.EqualTo(typeof(LinearEasing)));
            EasingItem back = editor.Items!.Single(item => item.Type == typeof(BackEaseOut));

            comboBox.SelectedItem = back;
            HeadlessTestHelpers.Settle();

            Assert.Multiple(() =>
            {
                Assert.That(holder.Curve.Value, Is.TypeOf<BackEaseOut>());
                Assert.That(holder.Curve.Value, Is.Not.SameAs(back.Preview),
                    "The item preview must not be shared with the property.");
                Assert.That(scope.History.UndoCount, Is.EqualTo(1));
            });

            Assert.That(scope.History.Undo(), Is.True);
            HeadlessTestHelpers.Settle();
            Assert.Multiple(() =>
            {
                Assert.That(holder.Curve.Value, Is.SameAs(original));
                Assert.That(SelectedType(comboBox), Is.EqualTo(typeof(LinearEasing)));
                Assert.That(scope.History.UndoCount, Is.EqualTo(0), "Following an undo must not record an edit.");
                Assert.That(scope.History.RedoCount, Is.EqualTo(1));
            });

            Assert.That(scope.History.Redo(), Is.True);
            HeadlessTestHelpers.Settle();
            Assert.That(SelectedType(comboBox), Is.EqualTo(typeof(BackEaseOut)));
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaTest]
    public void Dragging_a_spline_control_point_replaces_the_spline_as_one_history_entry()
    {
        var holder = new EasingHolder();
        var original = new SplineEasing(0.25f, 0.1f, 0.25f, 1f);
        holder.Curve.Value = original;
        using var scope = new CurveEditorScope(holder, holder.Curve, height: 400);
        EasingEditor editor = scope.Editor;
        Window window = scope.Window;
        try
        {
            window.Show();
            EasingCurveEditor curve = editor.GetVisualDescendants().OfType<EasingCurveEditor>().Single();
            Point start = ToWindow(window, curve, 0.25, 0.1);
            TimelineTestHost.WaitForHitTest(window, curve, start);

            window.MouseMove(start);
            window.MouseDown(start, MouseButton.Left);
            window.MouseMove(ToWindow(window, curve, 0.4, 0.3));

            var dragging = (SplineEasing)holder.Curve.Value;
            Assert.Multiple(() =>
            {
                Assert.That(dragging, Is.Not.SameAs(original));
                Assert.That(dragging.X1, Is.EqualTo(0.4).Within(0.01));
                Assert.That(dragging.Y1, Is.EqualTo(0.3).Within(0.01));
                Assert.That(curve.Easing, Is.SameAs(dragging));
                Assert.That(original.X1, Is.EqualTo(0.25f), "The displayed spline must not be mutated.");
            });

            Point end = ToWindow(window, curve, 0.5, 0.6);
            window.MouseMove(end);
            window.MouseUp(end, MouseButton.Left);
            HeadlessTestHelpers.Settle();

            var edited = (SplineEasing)holder.Curve.Value;
            Assert.Multiple(() =>
            {
                Assert.That(edited.X1, Is.EqualTo(0.5).Within(0.01));
                Assert.That(edited.Y1, Is.EqualTo(0.6).Within(0.01));
                Assert.That(edited.X2, Is.EqualTo(0.25f));
                Assert.That(edited.Y2, Is.EqualTo(1f));
                Assert.That(scope.History.UndoCount, Is.EqualTo(1));
            });

            Assert.That(scope.History.Undo(), Is.True);
            HeadlessTestHelpers.Settle();
            Assert.Multiple(() =>
            {
                Assert.That(holder.Curve.Value, Is.SameAs(original));
                Assert.That(curve.Easing, Is.SameAs(original));
                Assert.That(original.X1, Is.EqualTo(0.25f));
            });
            Assert.That(scope.History.Redo(), Is.True);
            Assert.That(holder.Curve.Value, Is.SameAs(edited));
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaTest]
    public void Spring_panel_appears_only_for_a_spring()
    {
        var holder = new EasingHolder();
        holder.Curve.Value = new SplineEasing(0.25f, 0.1f, 0.25f, 1f);
        using var scope = new CurveEditorScope(holder, holder.Curve, height: 400);
        EasingEditor editor = scope.Editor;
        Window window = scope.Window;
        try
        {
            window.Show();
            HeadlessTestHelpers.Render(2);
            Panel panel = editor.GetVisualDescendants().OfType<Panel>()
                .Single(candidate => candidate.Name == "PART_SpringPanel");
            Assert.That(panel.IsVisible, Is.False, "A spline has no spring parameters to show.");

            holder.Curve.Value = new SpringEasing(1f, 100f, 10f, 0f);
            HeadlessTestHelpers.Settle();
            NumberEditor<float> massEditor = editor.GetVisualDescendants().OfType<NumberEditor<float>>()
                .Single(candidate => candidate.Name == "PART_SpringMassEditor");
            NumberEditor<float> stiffnessEditor = editor.GetVisualDescendants().OfType<NumberEditor<float>>()
                .Single(candidate => candidate.Name == "PART_SpringStiffnessEditor");
            Assert.Multiple(() =>
            {
                Assert.That(panel.IsVisible, Is.True);
                Assert.That(massEditor.Value, Is.EqualTo(1f));
                Assert.That(stiffnessEditor.Value, Is.EqualTo(100f));
            });
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaTest]
    public void Spring_parameters_are_editable_from_the_easing_editor_and_undo_as_one_entry()
    {
        var holder = new EasingHolder();
        var original = new SpringEasing(1f, 100f, 10f, 0f);
        holder.Curve.Value = original;
        using var scope = new CurveEditorScope(holder, holder.Curve, height: 400);
        EasingEditor editor = scope.Editor;
        Window window = scope.Window;
        try
        {
            window.Show();
            HeadlessTestHelpers.Render(2);
            Panel panel = editor.GetVisualDescendants().OfType<Panel>()
                .Single(candidate => candidate.Name == "PART_SpringPanel");
            NumberEditor<float> massEditor = editor.GetVisualDescendants().OfType<NumberEditor<float>>()
                .Single(candidate => candidate.Name == "PART_SpringMassEditor");
            NumberEditor<float> stiffnessEditor = editor.GetVisualDescendants().OfType<NumberEditor<float>>()
                .Single(candidate => candidate.Name == "PART_SpringStiffnessEditor");
            Assert.Multiple(() =>
            {
                Assert.That(panel.IsVisible, Is.True);
                Assert.That(massEditor.Value, Is.EqualTo(1f));
                Assert.That(stiffnessEditor.Value, Is.EqualTo(100f));
            });
            HeadlessCapture.SaveIfRequested(window, nameof(EasingEditorTests), "spring-parameters");

            // An out-of-range edit (a mass of 0) is not written and leaves no history.
            massEditor.Value = 0f;
            massEditor.RaiseEvent(new PropertyEditorValueChangedEventArgs<float>(0f, 1f, PropertyEditor.ValueChangedEvent));
            HeadlessTestHelpers.Settle();
            Assert.Multiple(() =>
            {
                Assert.That(holder.Curve.Value, Is.SameAs(original));
                Assert.That(massEditor.Value, Is.EqualTo(1f));
                Assert.That(scope.History.UndoCount, Is.Zero);
            });

            massEditor.RaiseEvent(new PropertyEditorValueChangedEventArgs<float>(2f, 1f, PropertyEditor.ValueChangedEvent));
            var preview = (SpringEasing)holder.Curve.Value!;
            Assert.Multiple(() =>
            {
                Assert.That(preview, Is.Not.SameAs(original));
                Assert.That(preview.Mass, Is.EqualTo(2f));
                Assert.That(original.Mass, Is.EqualTo(1f), "The displayed spring must not be mutated.");
                Assert.That(editor.GetVisualDescendants().OfType<EasingCurveEditor>().Single().Easing, Is.SameAs(preview));
            });

            stiffnessEditor.RaiseEvent(new PropertyEditorValueChangedEventArgs<float>(250f, 100f, PropertyEditor.ValueChangedEvent));
            var edited = (SpringEasing)holder.Curve.Value!;
            massEditor.RaiseEvent(new PropertyEditorValueChangedEventArgs<float>(2f, 1f, PropertyEditor.ValueConfirmedEvent));
            HeadlessTestHelpers.Settle();
            Assert.Multiple(() =>
            {
                Assert.That(edited.Mass, Is.EqualTo(2f));
                Assert.That(edited.Stiffness, Is.EqualTo(250f));
                Assert.That(scope.History.UndoCount, Is.EqualTo(1));
            });

            Assert.That(scope.History.Undo(), Is.True);
            HeadlessTestHelpers.Settle();
            Assert.That(holder.Curve.Value, Is.SameAs(original));
            Assert.That(scope.History.Redo(), Is.True);
            Assert.That(holder.Curve.Value, Is.SameAs(edited));
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaTest]
    public void Returning_a_spring_parameter_to_its_start_value_discards_the_preview()
    {
        var holder = new EasingHolder();
        var original = new SpringEasing(1f, 100f, 10f, 0f);
        holder.Curve.Value = original;
        using var scope = new CurveEditorScope(holder, holder.Curve, height: 400);
        EasingEditor editor = scope.Editor;
        Window window = scope.Window;
        try
        {
            window.Show();
            HeadlessTestHelpers.Render(2);
            NumberEditor<float> massEditor = editor.GetVisualDescendants().OfType<NumberEditor<float>>()
                .Single(candidate => candidate.Name == "PART_SpringMassEditor");
            NumberEditor<float> stiffnessEditor = editor.GetVisualDescendants().OfType<NumberEditor<float>>()
                .Single(candidate => candidate.Name == "PART_SpringStiffnessEditor");
            TextBox massBox = massEditor.GetVisualDescendants().OfType<TextBox>().Single();
            TextBox stiffnessBox = stiffnessEditor.GetVisualDescendants().OfType<TextBox>().Single();

            massBox.Focus();
            massBox.SelectAll();
            window.KeyTextInput("2");
            HeadlessTestHelpers.Settle();
            Assert.Multiple(() =>
            {
                Assert.That(editor.Value, Is.Not.SameAs(original));
                Assert.That(((SpringEasing)editor.Value!).Mass, Is.EqualTo(2f));
            });

            massBox.SelectAll();
            window.KeyTextInput("1");
            HeadlessTestHelpers.Settle();
            stiffnessBox.Focus();
            HeadlessTestHelpers.Settle();

            Assert.Multiple(() =>
            {
                Assert.That(holder.Curve.Value, Is.SameAs(original));
                Assert.That(editor.Value, Is.SameAs(original));
                Assert.That(massEditor.Value, Is.EqualTo(1f));
                Assert.That(scope.History.UndoCount, Is.Zero);
                Assert.That(scope.History.RedoCount, Is.Zero);
            });
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaTest]
    public void Returning_a_spring_parameter_to_its_start_value_by_scrubbing_discards_the_preview()
    {
        using var pointerLock = PointerLockScope.Off(TestShell.Configuration.EditorConfig);
        var holder = new EasingHolder();
        var original = new SpringEasing(1f, 100f, 10f, 0f);
        holder.Curve.Value = original;
        using var scope = new CurveEditorScope(holder, holder.Curve, height: 400);
        EasingEditor editor = scope.Editor;
        Window window = scope.Window;
        Beutl.Controls.ControlConfiguration.SetConfiguration(window, TestShell.Configuration);
        try
        {
            window.Show();
            HeadlessTestHelpers.Render(2);
            NumberEditor<float> stiffnessEditor = editor.GetVisualDescendants().OfType<NumberEditor<float>>()
                .Single(candidate => candidate.Name == "PART_SpringStiffnessEditor");
            TextBlock header = stiffnessEditor.GetVisualDescendants().OfType<TextBlock>()
                .Single(candidate => candidate.Name == "PART_HeaderTextBlock");
            Point start = HeadlessTestHelpers.Center(header, window);
            TimelineTestHost.WaitForHitTest(window, header, start);

            window.MouseMove(start);
            window.MouseDown(start, MouseButton.Left);
            HeadlessTestHelpers.Settle();
            window.MouseMove(start + new Vector(6, 0), RawInputModifiers.LeftMouseButton);
            HeadlessTestHelpers.Settle();
            Assert.Multiple(() =>
            {
                Assert.That(editor.Value, Is.Not.SameAs(original));
                Assert.That(((SpringEasing)editor.Value!).Stiffness, Is.GreaterThan(100f));
            });

            window.MouseMove(start, RawInputModifiers.LeftMouseButton);
            HeadlessTestHelpers.Settle();
            window.MouseUp(start, MouseButton.Left);
            HeadlessTestHelpers.Render();

            Assert.Multiple(() =>
            {
                Assert.That(holder.Curve.Value, Is.SameAs(original));
                Assert.That(editor.Value, Is.SameAs(original));
                Assert.That(stiffnessEditor.Value, Is.EqualTo(100f));
                Assert.That(scope.History.UndoCount, Is.Zero);
            });
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaTest]
    public void Editing_a_replacement_spring_commits_after_an_abandoned_invalid_preview()
    {
        var holder = new EasingHolder();
        var original = new SpringEasing(5f, 100f, 10f, 0f);
        holder.Curve.Value = original;
        using var scope = new CurveEditorScope(holder, holder.Curve, height: 400);
        EasingEditor editor = scope.Editor;
        Window window = scope.Window;
        try
        {
            window.Show();
            HeadlessTestHelpers.Render(2);
            ComboBox comboBox = editor.GetVisualDescendants().OfType<ComboBox>().Single();
            NumberEditor<float> massEditor = editor.GetVisualDescendants().OfType<NumberEditor<float>>()
                .Single(candidate => candidate.Name == "PART_SpringMassEditor");
            NumberEditor<float> stiffnessEditor = editor.GetVisualDescendants().OfType<NumberEditor<float>>()
                .Single(candidate => candidate.Name == "PART_SpringStiffnessEditor");
            TextBox massBox = massEditor.GetVisualDescendants().OfType<TextBox>().Single();
            TextBox stiffnessBox = stiffnessEditor.GetVisualDescendants().OfType<TextBox>().Single();

            massBox.Focus();
            massBox.SelectAll();
            window.KeyTextInput("6");
            HeadlessTestHelpers.Settle();
            Assert.That(((SpringEasing)editor.Value!).Mass, Is.EqualTo(6f));

            massBox.SelectAll();
            window.KeyTextInput("x");
            HeadlessTestHelpers.Settle();
            // The invalid text leaves the preview pending without a confirmation.
            comboBox.Focus();
            HeadlessTestHelpers.Settle();

            comboBox.SelectedItem = editor.Items!.Single(item => item.Type == typeof(LinearEasing));
            HeadlessTestHelpers.Settle();
            comboBox.SelectedItem = editor.Items!.Single(item => item.Type == typeof(SpringEasing));
            HeadlessTestHelpers.Settle();
            Assert.Multiple(() =>
            {
                Assert.That(holder.Curve.Value, Is.TypeOf<SpringEasing>());
                Assert.That(((SpringEasing)holder.Curve.Value!).Mass, Is.EqualTo(1f));
                Assert.That(massEditor.Value, Is.EqualTo(1f));
            });

            int undoBeforeEdit = scope.History.UndoCount;
            massBox.Focus();
            massBox.SelectAll();
            window.KeyTextInput("5");
            HeadlessTestHelpers.Settle();
            stiffnessBox.Focus();
            HeadlessTestHelpers.Settle();

            Assert.Multiple(() =>
            {
                Assert.That(holder.Curve.Value, Is.TypeOf<SpringEasing>());
                Assert.That(((SpringEasing)holder.Curve.Value!).Mass, Is.EqualTo(5f));
                Assert.That(scope.History.UndoCount, Is.EqualTo(undoBeforeEdit + 1));
            });
        }
        finally
        {
            window.Close();
        }
    }

    // The spring rows are ordinary NumberEditors, so they carry their own inset and height: the panel
    // around them cancels their default horizontal margin and adds no spacing of its own, so the rows
    // line up with the curve and stack exactly as property editors do in the inspector.
    [AvaloniaTest]
    public void Spring_parameter_rows_align_with_the_curve_without_extra_spacing()
    {
        var holder = new EasingHolder();
        holder.Curve.Value = new SpringEasing(1f, 100f, 10f, 0f);
        using var scope = new CurveEditorScope(holder, holder.Curve, height: 400);
        EasingEditor editor = scope.Editor;
        Window window = scope.Window;
        try
        {
            window.Show();
            HeadlessTestHelpers.Render(2);
            var panel = editor.GetVisualDescendants().OfType<StackPanel>()
                .Single(candidate => candidate.Name == "PART_SpringPanel");
            NumberEditor<float>[] springEditors = editor.GetVisualDescendants().OfType<NumberEditor<float>>()
                .Where(candidate => candidate.Name?.StartsWith("PART_Spring", StringComparison.Ordinal) == true)
                .ToArray();
            EasingCurveEditor curve = editor.GetVisualDescendants().OfType<EasingCurveEditor>().Single();
            NumberEditor<float> massEditor = springEditors.Single(x => x.Name == "PART_SpringMassEditor");
            TextBlock massHeader = massEditor.GetVisualDescendants().OfType<TextBlock>()
                .Single(text => text.Text == GraphicsStrings.SpringEasing_Mass);

            Assert.Multiple(() =>
            {
                Assert.That(panel.Margin, Is.EqualTo(new Thickness(-4, 0, -4, 0)));
                Assert.That(panel.Spacing, Is.Zero);
                Assert.That(springEditors, Has.Length.EqualTo(4));
                Assert.That(springEditors.Select(x => x.Margin),
                    Is.All.EqualTo(new Thickness(4, 0, 4, 0)),
                    "Each spring row keeps the standard PropertyEditor margin the panel cancels.");
                double Left(Control control) => control.TranslatePoint(default, window)!.Value.X;
                Assert.That(Left(massHeader), Is.EqualTo(Left(curve)).Within(0.5),
                    "The first spring header starts where the curve starts.");
                for (int i = 1; i < springEditors.Length; i++)
                {
                    Assert.That(springEditors[i].Bounds.Y - springEditors[i - 1].Bounds.Y,
                        Is.EqualTo(springEditors[i - 1].Bounds.Height).Within(0.5),
                        "Rows stack back to back, as property editors do.");
                }
            });
            HeadlessCapture.SaveIfRequested(window, nameof(EasingEditorTests), "spring-parameters");
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaTest]
    public void Rejected_drag_steps_keep_showing_the_property_value()
    {
        var holder = new EasingHolder();
        Easing original = holder.Bounded.Value;
        using var scope = new CurveEditorScope(holder, holder.Bounded, height: 400);
        EasingEditor editor = scope.Editor;
        Window window = scope.Window;
        try
        {
            window.Show();
            EasingCurveEditor curve = editor.GetVisualDescendants().OfType<EasingCurveEditor>().Single();
            Point start = ToWindow(window, curve, 0.25, 0.1);
            TimelineTestHost.WaitForHitTest(window, curve, start);

            window.MouseMove(start);
            window.MouseDown(start, MouseButton.Left);
            // The validator rejects overshoot, so the property keeps its value and raises no change.
            window.MouseMove(ToWindow(window, curve, 0.25, 1.4));
            Assert.Multiple(() =>
            {
                Assert.That(holder.Bounded.Value, Is.SameAs(original));
                Assert.That(editor.Value, Is.SameAs(original));
                Assert.That(curve.Easing, Is.SameAs(original));
            });

            Point end = ToWindow(window, curve, 0.4, 0.6);
            window.MouseMove(end);
            window.MouseUp(end, MouseButton.Left);
            HeadlessTestHelpers.Settle();
            Assert.Multiple(() =>
            {
                Assert.That(((SplineEasing)holder.Bounded.Value).Y1, Is.EqualTo(0.6).Within(0.01));
                Assert.That(curve.Easing, Is.SameAs(holder.Bounded.Value));
                Assert.That(scope.History.UndoCount, Is.EqualTo(1));
            });
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaTest]
    public void Curve_editor_holds_its_vertical_range_while_a_handle_leaves_the_unit_square()
    {
        var spline = new SplineEasing(0.25f, 0.1f, 0.25f, 1f);
        var curve = new EasingCurveEditor { Easing = spline };
        var edits = new List<EasingCurveEditedEventArgs>();
        var commits = new List<EasingCurveEditedEventArgs>();
        curve.Editing += (_, e) =>
        {
            edits.Add(e);
            curve.Easing = e.NewValue;
        };
        curve.Edited += (_, e) => commits.Add(e);
        var window = new Window { Content = curve, Width = 300, Height = 200 };
        try
        {
            window.Show();
            Point start = ToWindow(window, curve, 0.25, 0.1);
            TimelineTestHost.WaitForHitTest(window, curve, start);

            window.MouseMove(start);
            window.MouseDown(start, MouseButton.Left);
            // Positions are computed in the [0, 1] range that was shown when the drag began.
            window.MouseMove(ToWindow(window, curve, 0.3, 1.4));
            window.MouseMove(ToWindow(window, curve, 0.3, 1.2));
            Point end = ToWindow(window, curve, 0.3, 1.5);
            window.MouseMove(end);
            window.MouseUp(end, MouseButton.Left);

            var edited = (SplineEasing)curve.Easing!;
            Assert.Multiple(() =>
            {
                Assert.That(edits, Has.Count.EqualTo(3));
                Assert.That(edits[1].NewValue.Y1, Is.EqualTo(1.2).Within(0.01));
                Assert.That(edited.Y1, Is.EqualTo(1.5).Within(0.01));
                Assert.That(commits, Has.Count.EqualTo(1));
                Assert.That(commits[0].OldValue, Is.SameAs(spline));
                Assert.That(commits[0].NewValue, Is.SameAs(edited));
                Assert.That(spline.Y1, Is.EqualTo(0.1f));
            });
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaTest]
    public void A_drag_back_to_the_press_position_restores_the_original_without_an_edit()
    {
        var spline = new SplineEasing(0.25f, 0.1f, 0.25f, 1f);
        var curve = new EasingCurveEditor { Easing = spline };
        var commits = new List<EasingCurveEditedEventArgs>();
        curve.Editing += (_, e) => curve.Easing = e.NewValue;
        curve.Edited += (_, e) =>
        {
            commits.Add(e);
            curve.Easing = e.NewValue;
        };
        var window = new Window { Content = curve, Width = 300, Height = 200 };
        try
        {
            window.Show();
            // Off-centre on the handle: the press alone must not move the control point.
            Point press = ToWindow(window, curve, 0.25, 0.1) + new Vector(3, -2);
            TimelineTestHost.WaitForHitTest(window, curve, press);

            window.MouseMove(press);
            window.MouseDown(press, MouseButton.Left);
            window.MouseMove(ToWindow(window, curve, 0.6, 0.6));
            Assert.That(curve.Easing, Is.Not.SameAs(spline));
            window.MouseMove(press);
            window.MouseUp(press, MouseButton.Left);

            Assert.Multiple(() =>
            {
                Assert.That(commits, Has.Count.EqualTo(1));
