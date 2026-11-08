using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Headless.NUnit;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Styling;
using Avalonia.VisualTree;
using Beutl.Animation;
using Beutl.Animation.Easings;
using Beutl.Controls.PropertyEditors;
using Beutl.Editor;
using Beutl.Editor.Components.ElementPropertyTab.ViewModels;
using Beutl.Editor.Components.ElementPropertyTab.Views;
using Beutl.Editor.Components.Helpers;
using Beutl.Editor.Components.PropertyEditors.Views;
using Beutl.Editor.Components.SceneSettingsTab.ViewModels;
using Beutl.Editor.Components.SceneSettingsTab.Views;
using Beutl.Editor.Components.TransitionTab.ViewModels;
using Beutl.Editor.Services;
using Beutl.Engine;
using Beutl.Graphics.Shapes;
using Beutl.Graphics.Transformation;
using Beutl.Graphics.Transitions;
using Beutl.Language;
using Beutl.Media;
using Beutl.Media.Source;
using Beutl.ProjectSystem;
using Beutl.Serialization;
using Beutl.Testing.Headless;
using Beutl.ViewModels;
using FluentAvalonia.UI.Controls;
using Microsoft.Extensions.DependencyInjection;
using static Beutl.HeadlessUITests.PropertyLinkTestSupport;
using PixelSize = Beutl.Media.PixelSize;
using TextBlock = Avalonia.Controls.TextBlock;

namespace Beutl.HeadlessUITests;

[TestFixture]
[NonParallelizable]
public sealed class SceneInputListTests
{
    [AvaloniaTest]
    public async Task The_list_shows_an_editor_for_each_input_and_editing_the_number_changes_the_follower_in_one_step()
    {
        (Project project, Scene scene, EditViewModel editor) =
            await TestShell.OpenNewSceneAsync("scene-input-list-editors", duration: MediaTime.FromSeconds(6));
        var holder = new SceneInputListHolder();
        Element element = (await TestShell.AddElementAsync(editor, () => holder, MediaTime.Zero, MediaTime.FromSeconds(5)))
            .Elements.Single();
        element.Name.Value = "Box";
        SceneInput numberInput = SceneInputOperations.Create(scene, [holder.Number], MediaTime.Zero);
        numberInput.Name.Value = "My Number";
        SceneInputOperations.Link(numberInput, [holder.Number]);
        SceneInput colorInput = SceneInputOperations.Create(scene, [holder.Color], MediaTime.Zero);
        colorInput.Name.Value = "My Color";
        SceneInputOperations.Link(colorInput, [holder.Color]);
        SceneInput sizeInput = SceneInputOperations.Create(scene, [holder.Width, holder.Height], MediaTime.Zero);
        sizeInput.Name.Value = "My Size";
        SceneInputOperations.Link(sizeInput, [holder.Width, holder.Height]);
        SceneInput imageInput = SceneInputOperations.Create(scene, [holder.Image], MediaTime.Zero);
        imageInput.Name.Value = "My Image";
        SceneInputOperations.Link(imageInput, [holder.Image]);
        editor.HistoryManager.Commit("test setup");

        using TabHost host = await TabHost.AttachAsync(project, scene, editor, width: 560, height: 1000);
        await RevealHostTests.UntilSettled(host.View);
        SceneInput[] inputs = [numberInput, colorInput, sizeInput, imageInput];
        foreach (SceneInput input in inputs)
        {
            SceneInputItemView row = await RowOfAsync(host, input);
            var item = (SceneInputItemViewModel)row.DataContext!;
            Assert.Multiple(() =>
            {
                Assert.That(item.Name, Is.EqualTo(input.Name.Value));
                Assert.That(item.Editor, Is.Not.Null);
            });
            PropertyEditor[] editors = row.GetVisualDescendants().OfType<PropertyEditor>()
                .Where(control => ReferenceEquals(control.DataContext, item.Editor))
                .ToArray();
            Assert.That(editors, Is.Not.Empty, $"The editor of {input.Name.Value} was not made.");
            Assert.That(editors.Select(control => control.Header), Has.Some.EqualTo(input.Name.Value));
        }

        SceneInputItemView numberRow = await RowOfAsync(host, numberInput);
        SceneInputItemView colorRow = await RowOfAsync(host, colorInput);
        SceneInputItemView sizeRow = await RowOfAsync(host, sizeInput);
        SceneInputItemView imageRow = await RowOfAsync(host, imageInput);
        NumberEditor<float> numberEditor = numberRow.GetVisualDescendants().OfType<NumberEditor<float>>()
            .Single(control => ReferenceEquals(control.DataContext, ((SceneInputItemViewModel)numberRow.DataContext!).Editor));
        Assert.Multiple(() =>
        {
            Assert.That(colorRow.GetVisualDescendants().OfType<ColorEditor>(), Is.Not.Empty);
            Assert.That(sizeRow.GetVisualDescendants().OfType<Vector2Editor<float>>(), Is.Not.Empty);
            Assert.That(imageRow.GetVisualDescendants().OfType<StorageFileEditor>(), Is.Not.Empty);
            Assert.That(numberRow.GetVisualDescendants().OfType<StorageFileEditor>(), Is.Empty);
        });

        int before = editor.HistoryManager.UndoCount;
        await TypeNumberAsync(host.Window, numberEditor, "42");
        var inputHolder = (SceneInputListHolder)numberInput.Holder.Value!;
        Assert.Multiple(() =>
        {
            Assert.That(inputHolder.Number.Value, Is.EqualTo(42f));
            Assert.That(holder.Number.Evaluate(new EvaluationContext(MediaTime.Zero)), Is.EqualTo(42f));
            Assert.That(editor.HistoryManager.UndoCount, Is.EqualTo(before + 1));
        });

        Assert.That(editor.HistoryManager.Undo(), Is.True);
        HeadlessTestHelpers.Settle();
        Assert.That(holder.Number.Evaluate(new EvaluationContext(MediaTime.Zero)), Is.EqualTo(10f));
    }

    [AvaloniaTest]
    public async Task Creating_an_input_from_a_row_menu_appends_a_row_and_undo_and_redo_remove_and_restore_it()
    {
        (Project project, Scene scene, EditViewModel editor) =
            await TestShell.OpenNewSceneAsync("scene-input-list-create", duration: MediaTime.FromSeconds(6));
        var shape = new RectShape();
        Element element = (await TestShell.AddElementAsync(editor, () => shape, MediaTime.Zero, MediaTime.FromSeconds(5)))
            .Elements.Single();
        SceneInput existing = SceneInputOperations.Create(scene, [shape.Width], MediaTime.Zero);
        SceneInputOperations.Link(existing, [shape.Width]);
        editor.HistoryManager.Commit("test setup");
        using TabHost host = await TabHost.AttachAsync(project, scene, editor, width: 560, height: 1000);
        using PropertyTabHost propertyTab = await PropertyTabHost.OpenAsync(editor, element);
        await RevealHostTests.UntilSettled(host.View);
        await RowOfAsync(host, existing);
        int before = editor.HistoryManager.UndoCount;

        Control displayed = await ScrollToEditorAsync(propertyTab.View, shape.Opacity);
        FAMenuFlyout flyout = OpenMenu(MenuOf(displayed));
        FAMenuFlyoutSubItem submenu = flyout.Items.OfType<FAMenuFlyoutSubItem>()
            .Single(item => item.Name == "linkToSceneInputMenu");
        FAMenuFlyoutItem newItem = submenu.Items.OfType<FAMenuFlyoutItem>()
            .Single(item => item.Name == "newSceneInputItem");
        newItem.RaiseEvent(new RoutedEventArgs(FAMenuFlyoutItem.ClickEvent));
        flyout.Hide();
        HeadlessTestHelpers.Settle();
        await RevealHostTests.UntilSettled(host.View);

        SceneInput created = scene.Inputs[^1];
        Assert.Multiple(() =>
        {
            Assert.That(scene.Inputs, Has.Count.EqualTo(2));
            Assert.That(scene.Inputs[0], Is.SameAs(existing));
            Assert.That(editor.HistoryManager.UndoCount, Is.EqualTo(before + 1));
        });
        await RowOfAsync(host, created);

        Assert.That(editor.HistoryManager.Undo(), Is.True);
        HeadlessTestHelpers.Settle();
        await RevealHostTests.UntilSettled(host.View);
        Assert.Multiple(() =>
        {
            Assert.That(scene.Inputs, Is.EqualTo(new[] { existing }));
            Assert.That(host.View.GetVisualDescendants().OfType<SceneInputItemView>()
                .Any(row => row.DataContext is SceneInputItemViewModel item && ReferenceEquals(item.Input, created)), Is.False);
        });
        await RowOfAsync(host, existing);

        Assert.That(editor.HistoryManager.Redo(), Is.True);
        HeadlessTestHelpers.Settle();
        await RevealHostTests.UntilSettled(host.View);
        Assert.That(scene.Inputs, Has.Count.EqualTo(2));
        await RowOfAsync(host, created);
    }

    [AvaloniaTest]
    public async Task Renaming_through_the_menu_updates_the_header_and_the_checked_item_and_an_empty_name_changes_nothing()
    {
        (Project project, Scene scene, EditViewModel editor) =
            await TestShell.OpenNewSceneAsync("scene-input-list-rename", duration: MediaTime.FromSeconds(6));
        var shape = new RectShape { Opacity = { Value = 50 } };
        Element element = (await TestShell.AddElementAsync(editor, () => shape, MediaTime.Zero, MediaTime.FromSeconds(5)))
            .Elements.Single();
        element.Name.Value = "Source";
        SceneInput input = SceneInputOperations.Create(scene, [shape.Opacity], MediaTime.Zero);
        input.Name.Value = "Opacity Input";
        SceneInputOperations.Link(input, [shape.Opacity]);
        editor.HistoryManager.Commit("test setup");
        using TabHost host = await TabHost.AttachAsync(project, scene, editor, width: 560, height: 1000);
        using PropertyTabHost propertyTab = await PropertyTabHost.OpenAsync(editor, element);
        await RevealHostTests.UntilSettled(host.View);
        await RowOfAsync(host, input);
        AssertEditorHeader(host, input, "Opacity Input (%)");
        await AssertCheckedLinkedItemAsync(propertyTab, shape.Opacity, input, "Opacity Input");

        int before = editor.HistoryManager.UndoCount;
        await RenameThroughMenuAsync(host, input, "");
        Assert.Multiple(() =>
        {
            Assert.That(input.Name.Value, Is.EqualTo("Opacity Input"));
            Assert.That(editor.HistoryManager.UndoCount, Is.EqualTo(before));
        });

        await RenameThroughMenuAsync(host, input, "Renamed Input");
        Assert.Multiple(() =>
        {
            Assert.That(input.Name.Value, Is.EqualTo("Renamed Input"));
            Assert.That(editor.HistoryManager.UndoCount, Is.EqualTo(before + 1));
        });
        await WaitUntilHeaderAsync(host, input, "Renamed Input (%)");
        await AssertCheckedLinkedItemAsync(propertyTab, shape.Opacity, input, "Renamed Input");
    }

    [AvaloniaTest]
    public async Task Deleting_through_the_menu_keeps_the_picture_and_a_locked_element_warns_without_deleting()
    {
        (Project project, Scene scene, EditViewModel editor) =
            await TestShell.OpenNewSceneAsync("scene-input-list-delete", duration: MediaTime.FromSeconds(6));
        var shape = new RectShape();
        Element element = (await TestShell.AddElementAsync(editor, () => shape, MediaTime.Zero, MediaTime.FromSeconds(5)))
            .Elements.Single();
        element.Name.Value = "Locked Element";
        shape.Opacity.SetKeyFrameAnimation(Animation(0, 10, 1, 90));
        SceneInput input = SceneInputOperations.Create(scene, [shape.Opacity], MediaTime.Zero);
        SceneInputOperations.Link(input, [shape.Opacity]);
        // The keyframes to keep are the input's, not those the property had before.
        input.GetValueProperties().Single().SetPropertyAnimation(Animation(0, 20, 1, 60));
        float[] beforeValues = [.. new[] { 0.0, 0.5, 1.0 }.Select(second => Evaluate(shape.Opacity, second))];
        Assert.That(beforeValues, Is.EqualTo(new[] { 20f, 40f, 60f }));
        element.IsLocked.Value = true;
        editor.HistoryManager.Commit("test setup");

        using TabHost host = await TabHost.AttachAsync(project, scene, editor, width: 560, height: 1000);
        using var notifications = new NotificationCapture(TestShell.Notifications);
        await RevealHostTests.UntilSettled(host.View);
        await RowOfAsync(host, input);
        int before = editor.HistoryManager.UndoCount;

        await DeleteThroughMenuAsync(host, input);
        await HeadlessTestHelpers.WaitUntilAsync(
            () => notifications.All.Any(notification => notification.Message.Contains("Locked Element")),
            message: "The locked element warning was not shown.");
        string expected = string.Format(
            CultureInfo.CurrentCulture, MessageStrings.SceneInput_LockedConnections, "Locked Element");
        Assert.Multiple(() =>
        {
            Assert.That(notifications.All.Any(notification => notification.Message == expected), Is.True);
            Assert.That(scene.Inputs, Does.Contain(input));
            Assert.That(shape.Opacity.HasExpression, Is.True);
            Assert.That(editor.HistoryManager.UndoCount, Is.EqualTo(before));
        });

        element.IsLocked.Value = false;
        editor.HistoryManager.Commit("unlock");
        before = editor.HistoryManager.UndoCount;
        await DeleteThroughMenuAsync(host, input);
        await HeadlessTestHelpers.WaitUntilAsync(
            () => !scene.Inputs.Contains(input),
            message: "The input was not deleted.");
        float[] afterValues = [.. new[] { 0.0, 0.5, 1.0 }.Select(second => Evaluate(shape.Opacity, second))];
        Assert.Multiple(() =>
        {
            Assert.That(scene.Inputs, Is.Empty);
            Assert.That(shape.Opacity.HasExpression, Is.False);
            Assert.That(afterValues, Is.EqualTo(beforeValues));
            Assert.That(editor.HistoryManager.UndoCount, Is.EqualTo(before + 1));
        });

        Assert.That(editor.HistoryManager.Undo(), Is.True);
        HeadlessTestHelpers.Settle();
        await RevealHostTests.UntilSettled(host.View);
        Assert.That(scene.Inputs, Does.Contain(input));
        await RowOfAsync(host, input);
    }

    [AvaloniaTest]
    public async Task Dragging_the_second_handle_above_the_first_reorders_the_inputs_in_one_undo_step()
    {
        (Project project, Scene scene, EditViewModel editor) =
            await TestShell.OpenNewSceneAsync("scene-input-list-move", duration: MediaTime.FromSeconds(6));
        var holder = new SceneInputListHolder();
        Element element = (await TestShell.AddElementAsync(editor, () => holder, MediaTime.Zero, MediaTime.FromSeconds(5)))
            .Elements.Single();
        SceneInput first = SceneInputOperations.Create(scene, [holder.Number], MediaTime.Zero);
        first.Name.Value = "First";
        SceneInputOperations.Link(first, [holder.Number]);
        SceneInput second = SceneInputOperations.Create(scene, [holder.Color], MediaTime.Zero);
        second.Name.Value = "Second";
        SceneInputOperations.Link(second, [holder.Color]);
        editor.HistoryManager.Commit("test setup");

        using TabHost host = await TabHost.AttachAsync(project, scene, editor, width: 560, height: 1000);
        await RevealHostTests.UntilSettled(host.View);
        SceneInputItemView firstRow = await RowOfAsync(host, first);
        SceneInputItemView secondRow = await RowOfAsync(host, second);
        SceneInputItemViewModel firstItem = (SceneInputItemViewModel)firstRow.DataContext!;
        SceneInputItemViewModel secondItem = (SceneInputItemViewModel)secondRow.DataContext!;
        HeadlessTestHelpers.Render(3);
        int undoBefore = editor.HistoryManager.UndoCount;

        Border firstHandle = firstRow.FindControl<Border>("dragBorder")!;
        Border secondHandle = secondRow.FindControl<Border>("dragBorder")!;
        Point start = secondHandle.TranslatePoint(
            new Point(secondHandle.Bounds.Width / 2, secondHandle.Bounds.Height / 2), host.Window)!.Value;
        Point firstCenter = firstHandle.TranslatePoint(
            new Point(firstHandle.Bounds.Width / 2, firstHandle.Bounds.Height / 2), host.Window)!.Value;
        TimelineTestHost.WaitForHitTest(host.Window, secondHandle, start);
        Point end = firstCenter - new Vector(0, 6);
        host.Window.MouseMove(start);
        host.Window.MouseDown(start, MouseButton.Left);
        host.Window.MouseMove(start - new Vector(0, 8), RawInputModifiers.LeftMouseButton);
        host.Window.MouseMove(end, RawInputModifiers.LeftMouseButton);
        host.Window.MouseUp(end, MouseButton.Left);
        HeadlessTestHelpers.Settle();
        await RevealHostTests.UntilSettled(host.View);

        Assert.Multiple(() =>
        {
            Assert.That(scene.Inputs, Is.EqualTo(new[] { second, first }));
            Assert.That(host.Tab.Inputs.Items, Is.EqualTo(new[] { secondItem, firstItem }));
            Assert.That(editor.HistoryManager.UndoCount, Is.EqualTo(undoBefore + 1));
        });

        editor.HistoryManager.Undo();
        HeadlessTestHelpers.Settle();
        await RevealHostTests.UntilSettled(host.View);
        Assert.Multiple(() =>
        {
            Assert.That(scene.Inputs, Is.EqualTo(new[] { first, second }));
            Assert.That(host.Tab.Inputs.Items, Is.EqualTo(new[] { firstItem, secondItem }));
        });
    }

    [AvaloniaTest]
    public async Task The_connections_popup_lists_texts_unlinks_one_entry_and_selects_an_element_on_click()
    {
        (Project project, Scene scene, EditViewModel editor) =
            await TestShell.OpenNewSceneAsync("scene-input-list-popup", duration: MediaTime.FromSeconds(6));
        var titleShape = new RectShape { Fill = { Value = new SolidColorBrush(Colors.White) } };
        var titleBrush = (SolidColorBrush)titleShape.Fill.Value!;
        Element titleElement = (await TestShell.AddElementAsync(
            editor, () => titleShape, MediaTime.Zero, MediaTime.FromSeconds(5), layer: 0)).Elements.Single();
        titleElement.Name.Value = "Title";
        var pen = new Pen { Brush = { Value = new SolidColorBrush(Colors.Yellow) } };
        var frameBrush = (SolidColorBrush)pen.Brush.Value!;
        var frameShape = new RectShape { Pen = { Value = pen } };
        Element frameElement = (await TestShell.AddElementAsync(
            editor, () => frameShape, MediaTime.Zero, MediaTime.FromSeconds(5), layer: 1)).Elements.Single();
        frameElement.Name.Value = "Frame";
        var boxShape = new RectShape { Fill = { Value = new SolidColorBrush(Colors.Blue) } };
        var boxBrush = (SolidColorBrush)boxShape.Fill.Value!;
        Element boxElement = (await TestShell.AddElementAsync(
            editor, () => boxShape, MediaTime.Zero, MediaTime.FromSeconds(5), layer: 2)).Elements.Single();
        boxElement.Name.Value = "Box";

        SceneInput colorInput = SceneInputOperations.Create(scene, [titleBrush.Color], MediaTime.Zero);
        colorInput.Name.Value = "Title Color";
        SceneInputOperations.Link(colorInput, [titleBrush.Color]);
        SceneInputOperations.Link(colorInput, [frameBrush.Color]);
        SceneInputOperations.Link(colorInput, [boxBrush.Color]);
        editor.HistoryManager.Commit("test setup");

        using TabHost host = await TabHost.AttachAsync(project, scene, editor, width: 560, height: 1000);
        await RevealHostTests.UntilSettled(host.View);
        Popup popup = await OpenConnectionsPopupAsync(host, colorInput);
        SceneInputConnectionsView connectionsView = popup.Child!.GetVisualDescendants()
            .OfType<SceneInputConnectionsView>().Single();
        var connections = (SceneInputConnectionsViewModel)connectionsView.DataContext!;
        HeadlessTestHelpers.Render(3);
        string colorName = Property.GetLocalizedName(titleBrush.Color);
        string fillPath = $"{Property.GetLocalizedName(titleShape.Fill)} › {colorName}";
        string penPath = $"{Property.GetLocalizedName(frameShape.Pen)} › {Property.GetLocalizedName(pen.Brush)} › {colorName}";
        Assert.Multiple(() =>
        {
            Assert.That(popup.IsOpen, Is.True);
            Assert.That(connections.Name, Is.EqualTo("Title Color"));
            Assert.That(connections.Entries.Select(entry => entry.ElementLabel), Is.EqualTo(new[] { "Title", "Frame", "Box" }));
            Assert.That(connections.Entries.Select(entry => entry.PropertyPath), Is.EqualTo(new[] { fillPath, penPath, fillPath }));
            Assert.That(connections.IsEmpty.Value, Is.False);
            Assert.That(connectionsView.GetVisualDescendants().OfType<TextBlock>().Select(text => text.Text),
                Has.Some.EqualTo("Frame").And.Some.EqualTo(penPath));
            Assert.That(connectionsView.GetVisualDescendants().OfType<ScrollViewer>(), Is.Not.Empty);
            Assert.That(connectionsView.Bounds.Width, Is.LessThanOrEqualTo(320.01));
        });

        SceneInputConnectionViewModel frameEntry = connections.Entries.Single(entry => entry.ElementLabel == "Frame");
        Button unlinkButton = connectionsView.GetVisualDescendants().OfType<Button>()
            .Single(button => button.Name == "unlinkButton" && ReferenceEquals(button.DataContext, frameEntry));
        frameElement.IsLocked.Value = true;
        HeadlessTestHelpers.Render(2);
        Assert.Multiple(() =>
        {
            Assert.That(frameEntry.CanUnlink, Is.False);
            Assert.That(unlinkButton.IsEffectivelyEnabled, Is.False);
        });
        frameElement.IsLocked.Value = false;
        HeadlessTestHelpers.Render(2);
        Assert.Multiple(() =>
        {
            Assert.That(frameEntry.CanUnlink, Is.True);
            Assert.That(unlinkButton.IsEffectivelyEnabled, Is.True);
        });
        editor.HistoryManager.Commit("lock check");
        int before = editor.HistoryManager.UndoCount;
        HeadlessTestHelpers.Click(unlinkButton);
        HeadlessTestHelpers.Settle();
        HeadlessTestHelpers.Render(2);
        Assert.Multiple(() =>
        {
            Assert.That(popup.IsOpen, Is.True);
            Assert.That(scene.Inputs, Does.Contain(colorInput));
            Assert.That(frameBrush.Color.HasExpression, Is.False);
            Assert.That(frameBrush.Color.Value, Is.EqualTo(titleBrush.Color.Value));
            Assert.That(titleBrush.Color.HasExpression, Is.True);
            Assert.That(boxBrush.Color.HasExpression, Is.True);
            Assert.That(connections.Entries.Select(entry => entry.ElementLabel), Is.EqualTo(new[] { "Title", "Box" }));
            Assert.That(SceneInputOperations.FindFollowers(scene, colorInput), Has.Count.EqualTo(2));
            Assert.That(editor.HistoryManager.UndoCount, Is.EqualTo(before + 1));
        });

        await RevealHostTests.UntilSettled(connectionsView);
        SceneInputConnectionViewModel titleEntry = connections.Entries.Single(entry => entry.ElementLabel == "Title");
        await HeadlessTestHelpers.WaitUntilAsync(() =>
        {
            HeadlessTestHelpers.Render();
            return connectionsView.GetVisualDescendants().OfType<Button>()
                .Any(button => button.Name == "entryButton" && ReferenceEquals(button.DataContext, titleEntry));
        }, message: "The remaining connection entry did not appear.");
        Button entryButton = connectionsView.GetVisualDescendants().OfType<Button>()
            .Single(button => button.Name == "entryButton" && ReferenceEquals(button.DataContext, titleEntry));
        HeadlessTestHelpers.Click(entryButton);
        await HeadlessTestHelpers.WaitUntilAsync(
            () => ReferenceEquals(editor.GetRequiredService<IEditorSelection>().SelectedObject.Value, titleElement),
            message: "The click on the entry did not select the element.");
        Assert.That(popup.IsOpen, Is.False, "The popup stayed in front of the property it showed.");
    }

    [AvaloniaTest]
    public async Task A_connection_names_an_item_of_a_list_by_its_own_name_or_its_type()
    {
        (_, Scene scene, EditViewModel editor) =
            await TestShell.OpenNewSceneAsync("scene-input-list-path", duration: MediaTime.FromSeconds(6));
        var plain = new TranslateTransform();
        var named = new TranslateTransform { Name = { Value = "Slide" } };
        var shape = new RectShape { Transform = { Value = new TransformGroup { Children = { plain, named } } } };
        await TestShell.AddElementAsync(editor, () => shape, MediaTime.Zero, MediaTime.FromSeconds(5));
        SceneInput input = SceneInputOperations.Create(scene, [plain.X], MediaTime.Zero);
        SceneInputOperations.Link(input, [plain.X]);
        SceneInputOperations.Link(input, [named.X]);
        SceneInput other = SceneInputOperations.Create(scene, [plain.X], MediaTime.Zero);
        other.Name.Value = "Other Input";
        SceneInputOperations.Link(input, [((TranslateTransform)other.Holder.Value!).X]);
        editor.HistoryManager.Commit("test setup");

        using var connections = new SceneInputConnectionsViewModel(editor, scene, input);

        string transform = Property.GetLocalizedName(shape.Transform);
        string x = Property.GetLocalizedName(plain.X);
        Assert.Multiple(() =>
        {
            Assert.That(connections.Entries.Select(entry => entry.PropertyPath), Is.EqualTo(new[]
            {
                $"{transform} › {TypeDisplayHelpers.GetLocalizedName(typeof(TranslateTransform))} › {x}",
                $"{transform} › Slide › {x}",
                x,
            }));
            Assert.That(connections.Entries[^1].ElementLabel, Is.EqualTo("Other Input"), "Another input can follow this one.");
        });
    }

    [AvaloniaTest]
    public async Task Revealing_a_property_of_a_transition_opens_the_transition()
    {
        (_, Scene scene, EditViewModel editor) =
            await TestShell.OpenNewSceneAsync("scene-input-list-transition", duration: MediaTime.FromSeconds(6));
        Element element = (await TestShell.AddElementAsync(
            editor, () => new RectShape(), MediaTime.Zero, MediaTime.FromSeconds(5))).Elements.Single();
        var transition = new DipToColorTransition();
        element.ExitTransition.Value = transition;
        SceneInput input = SceneInputOperations.Create(scene, [transition.Color], MediaTime.Zero);
        SceneInputOperations.Link(input, [transition.Color]);
        editor.HistoryManager.Commit("test setup");
        using var connections = new SceneInputConnectionsViewModel(editor, scene, input);

        connections.Entries.Single().Reveal();
        HeadlessTestHelpers.Settle();

        Assert.That(editor.FindToolTab<TransitionTabViewModel>()?.Transition.Value, Is.SameAs(transition));
    }

    [AvaloniaTest]
    public async Task A_separated_input_keeps_its_name_and_commands_above_the_rows_of_its_properties()
    {
        (Project project, Scene scene, EditViewModel editor) =
            await TestShell.OpenNewSceneAsync("scene-input-list-separated", duration: MediaTime.FromSeconds(6));
        var shape = new RectShape();
        await TestShell.AddElementAsync(editor, () => shape, MediaTime.Zero, MediaTime.FromSeconds(5));
        SceneInput input = SceneInputOperations.Create(scene, [shape.Width, shape.Height], MediaTime.Zero);
        input.Name.Value = "Card Size";
        SceneInputOperations.Link(input, [shape.Width, shape.Height]);
        editor.HistoryManager.Commit("test setup");
        using TabHost host = await TabHost.AttachAsync(project, scene, editor, width: 560, height: 1000);
        await RevealHostTests.UntilSettled(host.View);

        FAMenuFlyout flyout = await OpenRowMenuAsync(host, input);
        flyout.Items.OfType<FAMenuFlyoutItem>().Single(item => item.Name == "separateComponentsItem")
            .RaiseEvent(new RoutedEventArgs(FAMenuFlyoutItem.ClickEvent));
        flyout.Hide();
        SceneInputItemView row = await RowOfAsync(host, input);
        await HeadlessTestHelpers.WaitUntilAsync(() =>
        {
            HeadlessTestHelpers.Render();
            return row.GetVisualDescendants().OfType<PropertyEditorMenu>().Count(menu => menu.IsEffectivelyVisible) == 3;
        }, message: "The input did not separate into a header and two rows.");
        HeadlessCapture.SaveIfRequested(host.Window, nameof(SceneInputListTests), "separated");

        PropertyEditorMenu[] menus = [.. row.GetVisualDescendants().OfType<PropertyEditorMenu>().Where(menu => menu.IsEffectivelyVisible)];
        bool[] hasCommands = [.. menus.Select(menu =>
        {
            FAMenuFlyout menuFlyout = OpenMenu(menu);
            bool shows = menuFlyout.Items.OfType<FAMenuFlyoutItem>().Single(item => item.Name == "deleteSceneInputItem").IsVisible;
            bool links = menuFlyout.Items.OfType<FAMenuFlyoutItem>().Single(item => item.Name == "linkToAnotherPropertyItem").IsVisible;
            menuFlyout.Hide();
            Assert.That(links, Is.False, "The value of an input does not link elsewhere.");
            return shows;
        })];
        Assert.Multiple(() =>
        {
            Assert.That(row.GetVisualDescendants().OfType<TextBlock>().Where(text => text.IsEffectivelyVisible).Select(text => text.Text),
                Has.Some.EqualTo("Card Size"));
            Assert.That(hasCommands, Is.EqualTo(new[] { true, false, false }), "The commands are on the input's own row.");
        });
    }

    [AvaloniaTest]
    public async Task The_row_menu_has_the_input_commands_and_not_the_link_or_marker_items()
    {
        (Project project, Scene scene, EditViewModel editor) =
            await TestShell.OpenNewSceneAsync("scene-input-list-menu", duration: MediaTime.FromSeconds(6));
        var holder = new SceneInputListHolder();
        Element element = (await TestShell.AddElementAsync(editor, () => holder, MediaTime.Zero, MediaTime.FromSeconds(5)))
            .Elements.Single();
        SceneInput input = SceneInputOperations.Create(scene, [holder.Number], MediaTime.Zero);
        SceneInputOperations.Link(input, [holder.Number]);
        editor.HistoryManager.Commit("test setup");
        using TabHost host = await TabHost.AttachAsync(project, scene, editor, width: 560, height: 1000);
        await RevealHostTests.UntilSettled(host.View);
        FAMenuFlyout flyout = await OpenRowMenuAsync(host, input);

        FAMenuFlyoutItem connected = flyout.Items.OfType<FAMenuFlyoutItem>()
            .Single(item => item.Name == "showConnectedPropertiesItem");
        FAMenuFlyoutItem rename = flyout.Items.OfType<FAMenuFlyoutItem>()
            .Single(item => item.Name == "renameSceneInputItem");
        FAMenuFlyoutItem delete = flyout.Items.OfType<FAMenuFlyoutItem>()
            .Single(item => item.Name == "deleteSceneInputItem");
        FAMenuFlyoutItem link = flyout.Items.OfType<FAMenuFlyoutItem>()
            .Single(item => item.Name == "linkToAnotherPropertyItem");
        FAMenuFlyoutSubItem sceneInputs = flyout.Items.OfType<FAMenuFlyoutSubItem>()
