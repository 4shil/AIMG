using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Headless.NUnit;
using Avalonia.Interactivity;
using Avalonia.Styling;
using Avalonia.VisualTree;
using Beutl.Controls.PropertyEditors;
using Beutl.Editor;
using Beutl.Editor.Components.ElementPropertyTab.ViewModels;
using Beutl.Editor.Components.ElementPropertyTab.Views;
using Beutl.Editor.Components.PropertyEditors.ViewModels;
using Beutl.Editor.Components.PropertyEditors.Views;
using Beutl.Editor.PropertyEditors;
using Beutl.Editor.Services;
using Beutl.Engine;
using Beutl.Engine.Expressions;
using Beutl.Extensibility;
using Beutl.Graphics.Shapes;
using Beutl.Language;
using Beutl.ProjectSystem;
using Beutl.PropertyAdapters;
using Beutl.Testing.Headless;
using Beutl.ViewModels;
using FluentAvalonia.UI.Controls;
using Microsoft.Extensions.DependencyInjection;
using static Beutl.HeadlessUITests.PropertyLinkTestSupport;
using FluentIcon = FluentIcons.Avalonia.Fluent.FluentIcon;

namespace Beutl.HeadlessUITests;

[TestFixture]
[NonParallelizable]
public sealed class SceneInputRowTests
{
    [AvaloniaTest]
    public async Task Choosing_New_Input_creates_and_links_the_input_and_two_undos_restore_it()
    {
        using CrossElementHost host = await CrossElementHost.OpenAsync();
        var (window, editor, sourceElement, source, _, _, _, view) = host;
        sourceElement.Name.Value = "Source";
        editor.HistoryManager.Commit("test setup");
        HeadlessTestHelpers.Settle();
        int count = editor.HistoryManager.UndoCount;

        Control displayed = await ScrollToEditorAsync(view, source.Opacity);
        FAMenuFlyout flyout = OpenMenu(MenuOf(displayed));
        FAMenuFlyoutSubItem submenu = SceneInputMenu(flyout);
        Assert.Multiple(() =>
        {
            Assert.That(submenu.IsVisible, Is.True);
            Assert.That(InputItems(submenu), Is.Empty);
            Assert.That(submenu.Items.OfType<FAMenuFlyoutSeparator>(), Is.Empty);
            Assert.That(NewInputItem(submenu).Text, Is.EqualTo(Strings.NewSceneInput));
        });
        NewInputItem(submenu).RaiseEvent(new RoutedEventArgs(FAMenuFlyoutItem.ClickEvent));
        flyout.Hide();
        HeadlessTestHelpers.Settle();

        SceneInput input = editor.Scene.Inputs.Single();
        string propertyName = Property.GetLocalizedName(source.Opacity);
        Assert.Multiple(() =>
        {
            Assert.That(input.Name.Value, Is.EqualTo($"Source {propertyName}"));
            Assert.That(input.PropertyNames, Is.EqualTo(new[] { nameof(RectShape.Opacity) }));
            Assert.That(input.Holder.Value, Is.InstanceOf<RectShape>());
            Assert.That(editor.HistoryManager.UndoCount, Is.EqualTo(count + 1));
        });

        Control linkedControl = await ScrollToEditorAsync(view, source.Opacity);
        PropertyEditorMenu linkedMenu = MenuOf(linkedControl);
        FluentIcon icon = linkedMenu.GetVisualDescendants().OfType<FluentIcon>()
            .Single(candidate => candidate.Name == "symbolIcon");
        string expectedTip = string.Format(CultureInfo.CurrentCulture, MessageStrings.LinkedToSceneInput, input.Name.Value);
        Assert.Multiple(() =>
        {
            Assert.That(icon.Classes.Contains("linked"), Is.True);
            Assert.That(ToolTip.GetTip(linkedMenu) as string, Does.Contain(expectedTip));
        });

        input.Name.Value = "Renamed input";
        HeadlessTestHelpers.Settle();
        Control renamedControl = await ScrollToEditorAsync(view, source.Opacity);
        Assert.That(ToolTip.GetTip(MenuOf(renamedControl)) as string, Does.Contain(string.Format(
            CultureInfo.CurrentCulture, MessageStrings.LinkedToSceneInput, "Renamed input")));

        var holder = (RectShape)input.Holder.Value!;
        await TypeNumberAsync(window, (PropertyEditor)renamedControl, "42");
        Assert.That(holder.Opacity.Value, Is.EqualTo(42f));

        Assert.That(editor.HistoryManager.Undo(), Is.True);
        HeadlessTestHelpers.Settle();
        Assert.That(editor.HistoryManager.Undo(), Is.True);
        HeadlessTestHelpers.Settle();
        Assert.Multiple(() =>
        {
            Assert.That(editor.Scene.Inputs, Is.Empty);
            Assert.That(source.Opacity.HasExpression, Is.False);
            Assert.That(source.Opacity.Value, Is.EqualTo(100f));
        });
        Control own = await ScrollToEditorAsync(view, source.Opacity);
        Assert.That(((PropertyEditorViewModel)own.DataContext!).LinkedFrom, Is.Null);
    }

    [AvaloniaTest]
    public async Task Another_elements_row_lists_links_and_shares_the_input_and_a_checked_item_does_nothing()
    {
        using CrossElementHost host = await CrossElementHost.OpenAsync();
        var (window, editor, _, source, targetElement, target, _, view) = host;
        SceneInput input = await CreateInputFromRowAsync(editor, view, source.Opacity);

        editor.GetRequiredService<IEditorSelection>().Select(targetElement);
        HeadlessTestHelpers.Settle();
        Control targetControl = await ScrollToEditorAsync(view, target.Opacity);
        FAMenuFlyout flyout = OpenMenu(MenuOf(targetControl));
        FAMenuFlyoutSubItem submenu = SceneInputMenu(flyout);
        FARadioMenuFlyoutItem item = InputItems(submenu).Single();
        Assert.Multiple(() =>
        {
            Assert.That(item.Text, Is.EqualTo(input.Name.Value));
            Assert.That(item.IsChecked, Is.False);
        });
        item.RaiseEvent(new RoutedEventArgs(FAMenuFlyoutItem.ClickEvent));
        flyout.Hide();
        HeadlessTestHelpers.Settle();
        Assert.That(((IReferenceExpression)target.Opacity.Expression!).ObjectId,
            Is.EqualTo(input.Holder.Value!.Id.Value));

        var holder = (RectShape)input.Holder.Value!;
        editor.GetRequiredService<IEditorSelection>().Select(host.SourceElement);
        HeadlessTestHelpers.Settle();
        Control sourceRow = await ScrollToEditorAsync(view, source.Opacity);
        await TypeNumberAsync(window, (PropertyEditor)sourceRow, "36");
        Assert.That(holder.Opacity.Value, Is.EqualTo(36f));

        editor.GetRequiredService<IEditorSelection>().Select(targetElement);
        HeadlessTestHelpers.Settle();
        Control targetRow = await ScrollToEditorAsync(view, target.Opacity);
        await TypeNumberAsync(window, (PropertyEditor)targetRow, "57");
        Assert.Multiple(() =>
        {
            Assert.That(holder.Opacity.Value, Is.EqualTo(57f));
            Assert.That(source.Opacity.Evaluate(new EvaluationContext(MediaTime.Zero)), Is.EqualTo(57f));
            Assert.That(target.Opacity.Evaluate(new EvaluationContext(MediaTime.Zero)), Is.EqualTo(57f));
        });

        targetRow = await ScrollToEditorAsync(view, target.Opacity);
        flyout = OpenMenu(MenuOf(targetRow));
        submenu = SceneInputMenu(flyout);
        item = InputItems(submenu).Single();
        Assert.That(item.IsChecked, Is.True);
        int before = editor.HistoryManager.UndoCount;
        item.RaiseEvent(new RoutedEventArgs(FAMenuFlyoutItem.ClickEvent));
        flyout.Hide();
        HeadlessTestHelpers.Settle();
        Assert.Multiple(() =>
        {
            Assert.That(editor.HistoryManager.UndoCount, Is.EqualTo(before));
            Assert.That(((IReferenceExpression)target.Opacity.Expression!).ObjectId,
                Is.EqualTo(input.Holder.Value!.Id.Value));
        });
    }

    [AvaloniaTest]
    public async Task A_linked_row_hides_the_expression_items_and_Unlink_keeps_the_shown_value()
    {
        using CrossElementHost host = await CrossElementHost.OpenAsync();
        var (_, editor, _, source, _, _, _, view) = host;
        SceneInput input = await CreateInputFromRowAsync(editor, view, source.Opacity);
        var holder = (RectShape)input.Holder.Value!;
        holder.Opacity.Value = 65;
        editor.HistoryManager.Commit("holder value");
        HeadlessTestHelpers.Settle();

        Control displayed = await ScrollToEditorAsync(view, source.Opacity);
        FAMenuFlyout flyout = OpenMenu(MenuOf(displayed));
        FAMenuFlyoutItem edit = flyout.Items.OfType<FAMenuFlyoutItem>()
            .Single(item => item.Name == "editExpressionItem");
        FAMenuFlyoutItem remove = flyout.Items.OfType<FAMenuFlyoutItem>()
            .Single(item => item.Name == "removeExpressionItem");
        FAMenuFlyoutItem unlink = UnlinkItem(flyout);
        Assert.Multiple(() =>
        {
            Assert.That(edit.IsVisible, Is.False);
            Assert.That(remove.IsVisible, Is.False);
            Assert.That(unlink.IsVisible, Is.True);
        });
        unlink.RaiseEvent(new RoutedEventArgs(FAMenuFlyoutItem.ClickEvent));
        flyout.Hide();
        HeadlessTestHelpers.Settle();

        Assert.Multiple(() =>
        {
            Assert.That(source.Opacity.HasExpression, Is.False);
            Assert.That(source.Opacity.Value, Is.EqualTo(65f));
            Assert.That(editor.Scene.Inputs, Does.Contain(input));
        });
        Control own = await ScrollToEditorAsync(view, source.Opacity);
        Assert.That(((PropertyEditorViewModel)own.DataContext!).LinkedFrom, Is.Null);
    }

    [AvaloniaTest]
    public async Task A_joined_row_creates_links_and_unlinks_one_input()
    {
        using CrossElementHost host = await CrossElementHost.OpenAsync();
        var (window, editor, sourceElement, source, targetElement, target, _, view) = host;
        sourceElement.Name.Value = "Source";
        editor.HistoryManager.Commit("test setup");
        HeadlessTestHelpers.Settle();

        Control sizeRow = await ScrollToEditorAsync(view, source.Width);
        Assert.That(sizeRow, Is.InstanceOf<Vector2Editor<float>>());
        FAMenuFlyout flyout = OpenMenu(MenuOf(sizeRow));
        FAMenuFlyoutSubItem submenu = SceneInputMenu(flyout);
        Assert.That(submenu.IsVisible, Is.True);
        NewInputItem(submenu).RaiseEvent(new RoutedEventArgs(FAMenuFlyoutItem.ClickEvent));
        flyout.Hide();
        HeadlessTestHelpers.Settle();

        SceneInput input = editor.Scene.Inputs.Single();
        var holder = (RectShape)input.Holder.Value!;
        Assert.Multiple(() =>
        {
            Assert.That(input.PropertyNames, Is.EqualTo(new[] { nameof(RectShape.Width), nameof(RectShape.Height) }));
            Assert.That(input.Name.Value, Is.EqualTo($"Source {Strings.Size}"));
        });

        Control linkedSize = await ScrollToEditorAsync(view, source.Width);
        Vector2Editor<float> linkedVector = linkedSize.GetVisualDescendants().OfType<Vector2Editor<float>>().Single();
        Assert.Multiple(() =>
        {
            Assert.That(linkedVector.IsEffectivelyVisible, Is.True, "It stays one row.");
            Assert.That(view.GetVisualDescendants().OfType<Vector2Editor<float>>()
                .Count(editor => editor.IsEffectivelyVisible), Is.EqualTo(1));
        });
        await TypeComponentAsync(window, linkedVector, "PART_InnerFirstTextBox", "42");
        Assert.That(holder.Width.Value, Is.EqualTo(42f));

        editor.GetRequiredService<IEditorSelection>().Select(targetElement);
        HeadlessTestHelpers.Settle();
        Control targetSize = await ScrollToEditorAsync(view, target.Width);
        Assert.That(targetSize, Is.InstanceOf<Vector2Editor<float>>());
        flyout = OpenMenu(MenuOf(targetSize));
        submenu = SceneInputMenu(flyout);
        FARadioMenuFlyoutItem item = InputItems(submenu).Single();
        Assert.Multiple(() =>
        {
            Assert.That(item.Text, Is.EqualTo(input.Name.Value));
            Assert.That(item.IsChecked, Is.False);
        });
        item.RaiseEvent(new RoutedEventArgs(FAMenuFlyoutItem.ClickEvent));
        flyout.Hide();
        HeadlessTestHelpers.Settle();
        Assert.That(((IReferenceExpression)target.Width.Expression!).ObjectId,
            Is.EqualTo(input.Holder.Value!.Id.Value));

        Control targetLinkedSize = await ScrollToEditorAsync(view, target.Width);
        Vector2Editor<float> targetVector = targetLinkedSize.GetVisualDescendants()
            .OfType<Vector2Editor<float>>().Single();
        await TypeComponentAsync(window, targetVector, "PART_InnerFirstTextBox", "55");
        Assert.That(holder.Width.Value, Is.EqualTo(55f));

        editor.GetRequiredService<IEditorSelection>().Select(sourceElement);
        HeadlessTestHelpers.Settle();
        Control opacityRow = await ScrollToEditorAsync(view, source.Opacity);
        flyout = OpenMenu(MenuOf(opacityRow));
        submenu = SceneInputMenu(flyout);
        Assert.That(InputItems(submenu), Is.Empty, "A single number row does not list a joined input.");
        flyout.Hide();
        HeadlessTestHelpers.Settle();

        editor.GetRequiredService<IEditorSelection>().Select(targetElement);
        HeadlessTestHelpers.Settle();
        targetLinkedSize = await ScrollToEditorAsync(view, target.Width);
        flyout = OpenMenu(MenuOf(targetLinkedSize));
        FAMenuFlyoutItem unlink = UnlinkItem(flyout);
        Assert.That(unlink.IsVisible, Is.True);
        unlink.RaiseEvent(new RoutedEventArgs(FAMenuFlyoutItem.ClickEvent));
        flyout.Hide();
        HeadlessTestHelpers.Settle();
        Assert.Multiple(() =>
        {
            Assert.That(target.Width.HasExpression, Is.False);
            Assert.That(target.Height.HasExpression, Is.False);
            Assert.That(target.Width.Value, Is.EqualTo(holder.Width.Value));
            Assert.That(target.Height.Value, Is.EqualTo(holder.Height.Value));
            Assert.That(editor.Scene.Inputs, Does.Contain(input));
        });
    }

    [AvaloniaTest]
    public async Task A_joined_row_separates_and_joins_with_the_input_pair()
    {
        using CrossElementHost host = await CrossElementHost.OpenAsync();
        var (_, editor, _, source, targetElement, target, _, view) = host;
        SceneInput input = await CreateInputFromRowAsync(editor, view, source.Width);
        editor.GetRequiredService<IEditorSelection>().Select(targetElement);
