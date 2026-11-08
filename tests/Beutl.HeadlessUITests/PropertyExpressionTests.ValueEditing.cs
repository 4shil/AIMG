using System.Diagnostics.CodeAnalysis;
using System.Reactive.Linq;
using System.Text.Json.Nodes;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.NUnit;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using Beutl.Animation;
using Beutl.Controls.PropertyEditors;
using Beutl.Editor;
using Beutl.Editor.Components.PropertyEditors.Services;
using Beutl.Editor.Components.PropertyEditors.ViewModels;
using Beutl.Editor.PropertyEditors;
using Beutl.Editor.Services;
using Beutl.Engine;
using Beutl.Engine.Expressions;
using Beutl.Extensibility;
using Beutl.Graphics;
using Beutl.Graphics.Shapes;
using Beutl.Graphics.Transformation;
using Beutl.Media;
using Beutl.ProjectSystem;
using Beutl.PropertyAdapters;
using Beutl.Testing.Headless;
using Moq;
using Reactive.Bindings;
using AvaPoint = Avalonia.Point;
using Point = Beutl.Graphics.Point;
using PointRow = Beutl.Editor.Components.PropertyEditors.ViewModels.CombinedEditorViewModel<float, Beutl.Graphics.Point, (float, float)>;
using RelativePoint = Beutl.Graphics.RelativePoint;
using RelativeRect = Beutl.Graphics.RelativeRect;
using RelativeUnit = Beutl.Graphics.RelativeUnit;

namespace Beutl.HeadlessUITests;

public partial class PropertyExpressionTests
{
    [AvaloniaTest]
    [TestCase(false)]
    [TestCase(true)]
    public void A_number_edit_replaces_the_value_under_the_expression(bool animated)
    {
        using var scope = new ValueEditScope<float>(100, "Value + 50", animated);
        var editor = (NumberSliderEditor<float>)scope.Control;
        Assert.Multiple(() =>
        {
            Assert.That(scope.Model.CanEdit.Value, Is.True);
            Assert.That(editor.IsReadOnly, Is.False);
            Assert.That(editor.Value, Is.EqualTo(150));
        });

        scope.Model.SetValue(editor.Value, 120);

        Assert.Multiple(() =>
        {
            Assert.That(scope.Property.Value, Is.EqualTo(animated ? 100 : 120));
            Assert.That(scope.Model.GetEditingValue(), Is.EqualTo(120));
            Assert.That(editor.Value, Is.EqualTo(170));
            Assert.That(scope.Property.Expression, Is.SameAs(scope.Expression));
            Assert.That(scope.History.UndoCount, Is.EqualTo(1));
        });
        scope.History.Undo();
        Assert.That(scope.Model.GetEditingValue(), Is.EqualTo(100));
    }

    [AvaloniaTest]
    public void A_float_drag_offsets_the_underlying_value_and_undoes_as_one_edit()
    {
        using var scope = new ValueEditScope<float>(100, "Value + 50");
        Assert.That(scope.Model.SetCurrentValueAndGetCoerced(150), Is.EqualTo(150));
        Assert.That(scope.Model.SetCurrentValueAndGetCoerced(155), Is.EqualTo(155));
        Assert.That(scope.Model.SetCurrentValueAndGetCoerced(160), Is.EqualTo(160));
        Assert.That(scope.History.UndoCount, Is.Zero);
        scope.Model.SetValue(150, 160);

        Assert.Multiple(() =>
        {
            Assert.That(scope.Property.Value, Is.EqualTo(110));
            Assert.That(scope.Property.Expression, Is.SameAs(scope.Expression));
            Assert.That(scope.History.UndoCount, Is.EqualTo(1));
        });
        scope.History.Undo();
        Assert.That(scope.Property.Value, Is.EqualTo(100));
        scope.History.Redo();
        Assert.That(scope.Property.Value, Is.EqualTo(110));

        scope.Model.SetValue(160, 125);
        Assert.That(scope.Property.Value, Is.EqualTo(125), "The next direct edit is absolute.");
    }

    // A typed component comes with the other fields' shown results, which must not replace their values below.
    [AvaloniaTest]
    public void Typing_one_component_keeps_the_others_under_the_expression()
    {
        using var scope = new ValueEditScope<Point>(new(100, 200), "new Point(Value.X * 2, Value.Y * 2)");
        scope.Model.SetCurrentValueAndGetCoerced(new Point(1, 400), relative: false);
        scope.Model.SetCurrentValueAndGetCoerced(new Point(12, 400), relative: false);
        scope.Model.SetCurrentValueAndGetCoerced(new Point(120, 400), relative: false);
        scope.Model.SetValue(new Point(200, 400), new Point(120, 400));

        Assert.Multiple(() =>
        {
            Assert.That(scope.Property.Value, Is.EqualTo(new Point(120, 200)));
            Assert.That(scope.History.UndoCount, Is.EqualTo(1));
        });
        scope.History.Undo();
        Assert.That(scope.Property.Value, Is.EqualTo(new Point(100, 200)));
    }

    // Each keystroke comes with the other fields as the last one left them, which an expression mixing components changes.
    [AvaloniaTest]
    public void Typing_keeps_untouched_components_when_the_expression_mixes_them()
    {
        using var scope = new ValueEditScope<Point>(new(100, 200), "new Point(Value.X * 2, Value.X + Value.Y)");
        scope.Model.SetCurrentValueAndGetCoerced(new Point(1, 300), relative: false);
        Assert.That(scope.Property.Value, Is.EqualTo(new Point(1, 200)));
        scope.Model.SetCurrentValueAndGetCoerced(new Point(12, 201), relative: false);
        scope.Model.SetValue(new Point(200, 300), new Point(12, 201));

        Assert.That(scope.Property.Value, Is.EqualTo(new Point(12, 200)));
    }

    [AvaloniaTest]
    public void A_masked_preview_writes_a_point_component_equal_to_the_shown_result()
    {
        using var scope = new ValueEditScope<Point>(new(100, 200), "new Point(Value.X * 12, Value.Y)");
        var context = (IValueEditorContext<(float, float)>)scope.Model;

        Assert.That(context.PreviewEdit((1, 200), new ValueEditRequest { EditedComponents = 0b01 }), Is.EqualTo((12f, 200f)));
        Assert.That(scope.Property.Value, Is.EqualTo(new Point(1, 200)));
        var shown = context.PreviewEdit((12, 200), new ValueEditRequest { EditedComponents = 0b01 });
        Assert.That(shown, Is.EqualTo((144f, 200f)));
        Assert.That(scope.Property.Value, Is.EqualTo(new Point(12, 200)));
        Assert.That(scope.History.UndoCount, Is.Zero);

        context.ConfirmEdit((1200, 200), shown);
        Assert.That(scope.History.UndoCount, Is.EqualTo(1));
        scope.History.Undo();
        Assert.That(scope.Property.Value, Is.EqualTo(new Point(100, 200)));
    }

    [AvaloniaTest]
    [TestCase(true)]
    [TestCase(false)]
    public void Typing_the_current_expression_result_still_edits_the_point(bool showUnderlying)
    {
        using var scope = new ValueEditScope<Point>(new(100, 200), "new Point(Value.X * 12, Value.Y)");
        using var host = scope.Show();
        var editor = scope.Control.GetVisualDescendants().OfType<Vector2Editor<float>>().Single();
        if (!showUnderlying)
            editor.Connect(ShowExpressionWhileFocused((IValueEditorContext<(float, float)>)scope.Model));

        TextBox box = ComponentBox(editor, "First");
        box.Focus();
        Assert.That(box.Text, Is.EqualTo(showUnderlying ? "100" : "1200"));
        box.SelectAll();
        host.Window.KeyTextInput("1");
        Assert.That(scope.Property.Value, Is.EqualTo(new Point(1, 200)));
        Assert.That(editor.FirstValue, Is.EqualTo(12));
        host.Window.KeyTextInput("2");
        Assert.That(scope.Property.Value, Is.EqualTo(new Point(12, 200)));
        Assert.That(scope.History.UndoCount, Is.Zero);

        ((Border)host.Window.Content!).Focus();
        Assert.That(box.Text, Is.EqualTo("144"));
        Assert.That(scope.History.UndoCount, Is.EqualTo(1));
        scope.History.Undo();
        Assert.That(scope.Property.Value, Is.EqualTo(new Point(100, 200)));
    }

    [AvaloniaTest]
    [TestCase(true)]
    [TestCase(false)]
    public void A_uniform_point_edit_writes_both_components_under_an_expression(bool showUnderlying)
    {
        using var scope = new ValueEditScope<Point>(new(100, 200), "new Point(150, 250)");
        ((IConfigureUniformEditor)scope.Model).IsUniformEditorEnabled.Value = true;
        using var host = scope.Show();
        var editor = scope.Control.GetVisualDescendants().OfType<Vector2Editor<float>>().Single();
        Assert.That(editor.IsUniform, Is.True);
        if (!showUnderlying)
            editor.Connect(ShowExpressionWhileFocused((IValueEditorContext<(float, float)>)scope.Model));

        TextBox box = ComponentBox(editor, "First");
        box.Focus();
        Assert.That(box.Text, Is.EqualTo(showUnderlying ? "100" : "150"));
        box.SelectAll();
        host.Window.KeyTextInput("250");
        Assert.That(scope.Property.Value, Is.EqualTo(new Point(250, 250)));

        ((Border)host.Window.Content!).Focus();
        Assert.That(box.Text, Is.EqualTo("150"));
        Assert.That(scope.History.UndoCount, Is.EqualTo(1));
        scope.History.Undo();
        Assert.That(scope.Property.Value, Is.EqualTo(new Point(100, 200)));
    }

    [AvaloniaTest]
    [TestCase(true)]
    [TestCase(false)]
    public void A_uniform_relative_point_edit_writes_both_components_under_an_expression(bool showUnderlying)
        => AssertUniformRelativeEdit(new RelativePoint(100, 200, RelativeUnit.Absolute),
            "new RelativePoint(150, 250, RelativeUnit.Absolute)", new RelativePoint(250, 250, RelativeUnit.Absolute), showUnderlying);

    [AvaloniaTest]
    [TestCase(true)]
    [TestCase(false)]
    public void A_uniform_relative_rect_edit_writes_all_components_under_an_expression(bool showUnderlying)
        => AssertUniformRelativeEdit(new RelativeRect(100, 200, 300, 400, RelativeUnit.Absolute),
            "new RelativeRect(150, 250, 350, 450, RelativeUnit.Absolute)",
            new RelativeRect(250, 250, 250, 250, RelativeUnit.Absolute), showUnderlying);

    private static void AssertUniformRelativeEdit<T>(T initial, string expression, T edited, bool showUnderlying)
    {
        using var scope = new ValueEditScope<T>(initial, expression);
        ((IConfigureUniformEditor)scope.Model).IsUniformEditorEnabled.Value = true;
        using var host = scope.Show();
        var editor = scope.Control.GetVisualDescendants().OfType<VectorEditorBase>().Single();
        Assert.That(editor.IsUniformValue, Is.True);
        if (!showUnderlying)
            ((IValueEditorControl<T>)editor).Connect(ShowExpressionWhileFocused((IValueEditorContext<T>)scope.Model));

        TextBox box = ComponentBox(editor, "First");
        box.Focus();
        Assert.That(box.Text, Is.EqualTo(showUnderlying ? "100" : "150"));
        box.SelectAll();
        host.Window.KeyTextInput("250");
        Assert.That(scope.Property.Value, Is.EqualTo(edited));

        ((Border)host.Window.Content!).Focus();
        Assert.That(box.Text, Is.EqualTo("150"));
        Assert.That(scope.History.UndoCount, Is.EqualTo(1));
        scope.History.Undo();
        Assert.That(scope.Property.Value, Is.EqualTo(initial));
    }

    [AvaloniaTest]
    [TestCase(RelativeUnit.Absolute)]
    [TestCase(RelativeUnit.Relative)]
    public void A_masked_relative_point_preview_takes_the_input_unit_and_keeps_the_unedited_component(RelativeUnit unit)
    {
        var initial = new RelativePoint(100, 200, RelativeUnit.Absolute);
        using var scope = new ValueEditScope<RelativePoint>(initial, "new RelativePoint(150, 250, RelativeUnit.Absolute)");
        var context = (IValueEditorContext<RelativePoint>)scope.Model;

        var shown = context.PreviewEdit(new(150, 250, unit), new ValueEditRequest { EditedComponents = 0b01 });
        Assert.That(scope.Property.Value, Is.EqualTo(new RelativePoint(150, 200, unit)));
        context.ConfirmEdit(shown, shown);
        Assert.That(scope.History.UndoCount, Is.EqualTo(1));
        scope.History.Undo();
        Assert.That(scope.Property.Value, Is.EqualTo(initial));
    }

    [AvaloniaTest]
    [TestCase(RelativeUnit.Absolute)]
    [TestCase(RelativeUnit.Relative)]
    public void A_masked_relative_rect_preview_takes_the_input_unit_and_keeps_the_unedited_components(RelativeUnit unit)
    {
        var initial = new RelativeRect(100, 200, 300, 400, RelativeUnit.Absolute);
        using var scope = new ValueEditScope<RelativeRect>(initial, "new RelativeRect(150, 250, 350, 450, RelativeUnit.Absolute)");
        var context = (IValueEditorContext<RelativeRect>)scope.Model;

        var shown = context.PreviewEdit(new(150, 250, 350, 450, unit), new ValueEditRequest { EditedComponents = 0b1010 });
        Assert.That(scope.Property.Value, Is.EqualTo(new RelativeRect(100, 250, 300, 450, unit)));
        context.ConfirmEdit(shown, shown);
        Assert.That(scope.History.UndoCount, Is.EqualTo(1));
        scope.History.Undo();
        Assert.That(scope.Property.Value, Is.EqualTo(initial));
    }

    // A picked color replaces the whole value below, even in the channels where it matches the expression's result.
    [AvaloniaTest]
    [TestCase(false)]
    [TestCase(true)]
    public void A_picked_color_replaces_every_channel_under_the_expression(bool previewed)
    {
        using var scope = new ValueEditScope<Color>(Colors.Blue, "Colors.Red");
        if (previewed)
            scope.Model.SetCurrentValueAndGetCoerced(Colors.Yellow, relative: false);
        scope.Model.SetValue(Colors.Red, Colors.Yellow);

        Assert.That(scope.Property.Value, Is.EqualTo(Colors.Yellow));
    }

    // A double click on the slider puts the default below the expression instead of offsetting by it.
    [AvaloniaTest]
    public void Resetting_the_slider_to_its_default_is_absolute_under_the_expression()
    {
        using var scope = new ValueEditScope<float>(100, "Value + 50");
        using var host = scope.Show();
        var editor = (NumberSliderEditor<float>)scope.Control;
        float before = editor.Value;

        editor.ApplyAbsoluteValue(20);
        editor.ConfirmValue(before);

        Assert.Multiple(() =>
        {
            Assert.That(scope.Property.Value, Is.EqualTo(20));
            Assert.That(scope.History.UndoCount, Is.EqualTo(1));
        });
    }

    // The expression can already show the default while the value below differs; the reset still writes it there.
    [AvaloniaTest]
    public void Resetting_the_slider_writes_the_default_even_when_the_expression_shows_it()
    {
        using var scope = new ValueEditScope<float>(50, "Value + 50");
        using var host = scope.Show();
        var editor = (NumberSliderEditor<float>)scope.Control;
        Assert.That(editor.Value, Is.EqualTo(100));

        editor.ApplyAbsoluteValue(100);
        editor.ConfirmValue(100);

        Assert.Multiple(() =>
        {
            Assert.That(scope.Property.Value, Is.EqualTo(100));
            Assert.That(scope.History.UndoCount, Is.EqualTo(1));
        });
    }

    // Typing after a wheel step replaces the value, and a wheel step after typing offsets from what was typed.
    [AvaloniaTest]
    [TestCase(true)]
    [TestCase(false)]
    public void Switching_between_wheel_and_typing_keeps_each_inputs_meaning(bool wheelFirst)
    {
        using var scope = new ValueEditScope<float>(100, "Value + 50");
        if (wheelFirst)
        {
            scope.Model.SetCurrentValueAndGetCoerced(151, relative: true);
            Assert.That(scope.Property.Value, Is.EqualTo(101));
            scope.Model.SetCurrentValueAndGetCoerced(120, relative: false);
            Assert.That(scope.Property.Value, Is.EqualTo(120));
        }
        else
        {
            scope.Model.SetCurrentValueAndGetCoerced(120, relative: false);
            Assert.That(scope.Property.Value, Is.EqualTo(120));
            scope.Model.SetCurrentValueAndGetCoerced(171, relative: true);
            Assert.That(scope.Property.Value, Is.EqualTo(121));
        }
        scope.Model.SetValue(150, wheelFirst ? 170 : 171);

        Assert.That(scope.History.UndoCount, Is.EqualTo(1));
        scope.History.Undo();
        Assert.That(scope.Property.Value, Is.EqualTo(100), "Undo goes back to the value before the first input.");
    }

    [AvaloniaTest]
    public void Rational_and_time_drags_offset_the_value_under_the_expression()
    {
        using (var scope = new ValueEditScope<Rational>(new Rational(1), "Value + Value"))
        {
            Assert.That(scope.Model, Is.InstanceOf<RationalEditorViewModel>());
            scope.Model.SetCurrentValueAndGetCoerced(new Rational(3));
            scope.Model.SetValue(new Rational(2), new Rational(3));
            Assert.That(scope.Property.Value, Is.EqualTo(new Rational(2)));
        }

        using (var scope = new ValueEditScope<MediaTime>(MediaTime.FromSeconds(10), "Value + Value"))
        {
            Assert.That(scope.Model, Is.InstanceOf<MediaTimeEditorViewModel>());
            scope.Model.SetCurrentValueAndGetCoerced(MediaTime.FromSeconds(30));
            scope.Model.SetValue(MediaTime.FromSeconds(20), MediaTime.FromSeconds(30));
            Assert.That(scope.Property.Value, Is.EqualTo(MediaTime.FromSeconds(20)));
        }
    }

    [AvaloniaTest]
    [TestCase(false)]
    [TestCase(true)]
    public void A_point_drag_offsets_each_component_including_separated_keyframes(bool separated)
    {
        using var scope = new ValueEditScope<Point>(new(100, 200), "new Point(Value.X + 50, Value.Y - 20)", animated: separated, separated: separated);
        Assert.That(scope.Model.SetCurrentValueAndGetCoerced(new(155, 190)), Is.EqualTo(new Point(155, 190)));
        Assert.That(scope.Model.SetCurrentValueAndGetCoerced(new(160, 185)), Is.EqualTo(new Point(160, 185)));
        scope.Model.SetValue(new(150, 180), new(160, 185));

        Assert.Multiple(() =>
        {
            Assert.That(scope.Model.GetEditingValue(), Is.EqualTo(new Point(110, 205)));
            Assert.That(scope.Property.Expression, Is.SameAs(scope.Expression));
            Assert.That(scope.History.UndoCount, Is.EqualTo(1));
        });
        scope.History.Undo();
        Assert.That(scope.Model.GetEditingValue(), Is.EqualTo(new Point(100, 200)));
    }

    [AvaloniaTest]
    public void Changing_relative_units_during_a_drag_uses_the_absolute_input()
    {
        using var scope = new ValueEditScope<RelativePoint>(new(0.1f, 0.2f, RelativeUnit.Relative),
            "new RelativePoint(Value.Point.X + 0.5f, Value.Point.Y + 0.5f, Value.Unit)");
        var input = new RelativePoint(80, 90, RelativeUnit.Absolute);
        scope.Model.SetCurrentValueAndGetCoerced(input);
        scope.Model.SetValue(new(0.6f, 0.7f, RelativeUnit.Relative), input);
        Assert.That(scope.Property.Value, Is.EqualTo(input));
        scope.History.Undo();
        Assert.That(scope.Property.Value, Is.EqualTo(new RelativePoint(0.1f, 0.2f, RelativeUnit.Relative)));
    }

    [AvaloniaTest]
    public void Escape_cancels_a_relative_point_drag()
        => AssertRelativeDragCanBeCancelled(new RelativePoint(0.1f, 0.2f, RelativeUnit.Relative));

    [AvaloniaTest]
    public void Escape_cancels_a_relative_rectangle_drag()
        => AssertRelativeDragCanBeCancelled(new RelativeRect(10, 20, 30, 40, RelativeUnit.Absolute));

    [AvaloniaTest]
    public void A_color_drag_can_decrease_unsigned_components_without_wrapping()
    {
        using var scope = new ValueEditScope<Color>(Color.FromArgb(255, 100, 200, 30),
            "Color.FromArgb(Value.A, (byte)(Value.R + 50), Value.G, Value.B)");
        Color shown = Color.FromArgb(255, 150, 200, 30);
        Color input = Color.FromArgb(245, 140, 210, 20);
        scope.Model.SetCurrentValueAndGetCoerced(input);
        scope.Model.SetValue(shown, input);
        Assert.That(scope.Property.Value, Is.EqualTo(Color.FromArgb(245, 90, 210, 20)));
        scope.History.Undo();
        Assert.That(scope.Property.Value, Is.EqualTo(Color.FromArgb(255, 100, 200, 30)));
    }

    [AvaloniaTest]
    public void Opening_and_closing_a_color_picker_does_not_replace_the_underlying_value()
    {
        using var scope = new ValueEditScope<Color>(Colors.Blue, "Colors.Red");
        using var host = scope.Show();
        Button button = scope.Control.GetVisualDescendants().OfType<Button>().Single(x => x.Name == "PART_ColorPickerButton");
        button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        HeadlessTestHelpers.Render();
        Assert.That(scope.Property.Value, Is.EqualTo(Colors.Blue));
        button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        HeadlessTestHelpers.Render();
        Assert.That(scope.Property.Value, Is.EqualTo(Colors.Blue));
        Assert.That(scope.Property.Expression, Is.SameAs(scope.Expression));
        Assert.That(scope.History.UndoCount, Is.Zero);
    }

    [AvaloniaTest]
    public void Refreshing_an_open_grading_picker_does_not_write_the_expression_result_back()
    {
        using var scope = new ValueEditScope<GradingColor>(GradingColor.Zero, "Value + new GradingColor(0.5f, 0.5f, 0.5f)");
        using var host = scope.Show();
        Button button = scope.Control.GetVisualDescendants().OfType<Button>().Single(x => x.Name == "PART_ColorPickerButton");
        button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        HeadlessTestHelpers.Render();
        scope.Property.Value = GradingColor.One;
        Assert.That(scope.Property.Value, Is.EqualTo(GradingColor.One));
        button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        HeadlessTestHelpers.Render();
        Assert.That(scope.Property.Value, Is.EqualTo(GradingColor.One));
        Assert.That(scope.History.UndoCount, Is.Zero, "A display refresh must not commit an edit.");
    }

    [AvaloniaTest]
    public void A_non_arithmetic_edit_is_absolute_even_when_the_input_equals_the_shown_value()
    {
        using var scope = new ValueEditScope<bool>(false, "!Value");
        scope.Model.SetValue(true, true);
        Assert.That(scope.Property.Value, Is.True);
        Assert.That(scope.Property.Expression, Is.SameAs(scope.Expression));
        Assert.That(scope.History.UndoCount, Is.EqualTo(1));
        scope.History.Undo();
        Assert.That(scope.Property.Value, Is.False);
    }

    [AvaloniaTest]
    public void An_object_editor_stays_disabled_under_an_expression()
    {
        var shape = new RectShape();
        shape.Fill.Value = new SolidColorBrush(Colors.Red);
        shape.Fill.Expression = new StringExpression<Brush?>("Value");
        var adapter = PropertyAdapterFactory.CreateAdapter(shape.Fill, shape);
        (PropertyEditorViewModel model, _) = PropertyEditorTestHost.CreateControl(adapter);
        using (model)
        {
            Assert.That(model, Is.InstanceOf<BrushEditorViewModel>());
            Assert.That(model.CanEdit.Value, Is.False);
        }
    }

    [AvaloniaTest]
    public void A_locked_element_still_blocks_an_expression_value_edit()
    {
        var element = new Element { IsLocked = { Value = true } };
        using var scope = new ValueEditScope<float>(100, "Value + 50", element: element);
        Assert.That(scope.Model.CanEdit.Value, Is.False);
        Assert.That(((NumberSliderEditor<float>)scope.Control).IsReadOnly, Is.True);
        scope.Model.SetValue(150, 120);
        Assert.That(scope.Model.SetCurrentValueAndGetCoerced(160), Is.EqualTo(150));
        Assert.That(scope.Property.Value, Is.EqualTo(100));
        Assert.That(scope.History.UndoCount, Is.Zero);
    }

    [AvaloniaTest]
    [TestCase("Value + 50", 160)]
    [TestCase("Value * 2", 220)]
    [TestCase("150f", 150)]
    public void The_number_field_keeps_drag_input_separate_from_the_expression_result(string expression, float expected)
    {
        using var scope = new ValueEditScope<float>(100, expression);
        using var pointerLock = PointerLockScope.Off(TestShell.Configuration.EditorConfig);
        using var host = scope.Show();
        var slider = scope.Control.GetVisualDescendants().OfType<ValueSliderField>().Single();
        var editor = (NumberSliderEditor<float>)scope.Control;
        AvaPoint press = HeadlessTestHelpers.Center(slider, host.Window);
        TimelineTestHost.WaitForHitTest(host.Window, slider, press);
        host.Window.MouseMove(press);
        host.Window.MouseDown(press, MouseButton.Left);
        host.Window.MouseMove(press + new AvaPoint(4, 0), RawInputModifiers.LeftMouseButton);
        Assert.That(scope.Property.Value, Is.EqualTo(100), "Crossing the drag threshold must not jump.");
        host.Window.MouseMove(press + new AvaPoint(9, 0), RawInputModifiers.LeftMouseButton);
        Assert.That(scope.Property.Value, Is.EqualTo(105));
        AvaPoint end = press + new AvaPoint(14, 0);
        host.Window.MouseMove(end, RawInputModifiers.LeftMouseButton);
        Assert.That(scope.Property.Value, Is.EqualTo(110));
        Assert.That(editor.Value, Is.EqualTo(expected));
        host.Window.MouseUp(end, MouseButton.Left);
        HeadlessTestHelpers.Render();
        HeadlessCapture.SaveIfRequested(host.Window, nameof(PropertyExpressionTests), $"number-result-{expected}");
        Assert.That(editor.Value, Is.EqualTo(expected));
        Assert.That(scope.Property.Expression, Is.SameAs(scope.Expression));
        Assert.That(scope.History.UndoCount, Is.EqualTo(1));
        scope.History.Undo();
        Assert.That(scope.Property.Value, Is.EqualTo(100));
    }

    [AvaloniaTest]
    public void Typing_in_the_number_field_is_absolute_and_then_shows_the_expression_result()
    {
        using var scope = new ValueEditScope<float>(100, "Value + 50");
        using var host = scope.Show();
        var box = scope.Control.GetVisualDescendants().OfType<TextBox>().Single(x => x.Name == "PART_InnerTextBox");
        Assert.That(box.Text, Is.EqualTo("150"));
        box.Focus();
        Assert.That(box.Text, Is.EqualTo("100"), "Focusing shows the underlying value before the expression.");
        box.SelectAll();
        host.Window.KeyTextInput("120");
        ((Border)host.Window.Content!).Focus();
        HeadlessTestHelpers.Render();
        Assert.Multiple(() =>
        {
            Assert.That(scope.Property.Value, Is.EqualTo(120));
            Assert.That(((NumberSliderEditor<float>)scope.Control).Value, Is.EqualTo(170));
            Assert.That(box.Text, Is.EqualTo("170"));
            Assert.That(scope.Property.Expression, Is.SameAs(scope.Expression));
            Assert.That(scope.History.UndoCount, Is.EqualTo(1));
        });
        scope.History.Undo();
        Assert.That(scope.Property.Value, Is.EqualTo(100));
    }

    [AvaloniaTest]
    [TestCase(false)]
    [TestCase(true)]
    public void Focusing_the_number_field_shows_the_underlying_value_without_committing_on_blur(bool animated)
    {
        using var scope = new ValueEditScope<float>(100, "Value + 50", animated);
        using var host = scope.Show();
        var box = scope.Control.GetVisualDescendants().OfType<TextBox>().Single(x => x.Name == "PART_InnerTextBox");
        Assert.That(box.Text, Is.EqualTo("150"));

        box.Focus();
        HeadlessTestHelpers.Render();
        Assert.Multiple(() =>
        {
            Assert.That(box.Text, Is.EqualTo("100"));
            Assert.That(scope.History.UndoCount, Is.Zero);
        });

        ((Border)host.Window.Content!).Focus();
        HeadlessTestHelpers.Render();
        Assert.Multiple(() =>
        {
