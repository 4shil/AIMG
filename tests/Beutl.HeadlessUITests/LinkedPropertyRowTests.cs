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
using Beutl.Controls;
using Beutl.Controls.PropertyEditors;
using Beutl.Editor;
using Beutl.Editor.Components.ElementPropertyTab.ViewModels;
using Beutl.Editor.Components.ElementPropertyTab.Views;
using Beutl.Editor.Components.Helpers;
using Beutl.Editor.Components.PropertyEditors.ViewModels;
using Beutl.Editor.Components.PropertyEditors.Views;
using Beutl.Editor.PropertyEditors;
using Beutl.Editor.Services;
using Beutl.Engine;
using Beutl.Engine.Expressions;
using Beutl.Language;
using Beutl.Media;
using Beutl.Media.Source;
using Beutl.ProjectSystem;
using Beutl.Testing.Headless;
using Beutl.ViewModels;
using FluentAvalonia.UI.Controls;
using FluentIcons.Avalonia.Fluent;
using FluentIcons.Common;
using Microsoft.Extensions.DependencyInjection;
using static Beutl.HeadlessUITests.PropertyLinkTestSupport;
using AColor = Avalonia.Media.Color;
using FluentIcon = FluentIcons.Avalonia.Fluent.FluentIcon;

namespace Beutl.HeadlessUITests;

// Editing the property a linked row follows, in the row itself.
[TestFixture]
[NonParallelizable]
public sealed class LinkedPropertyRowTests
{
    private static readonly byte[] s_png = Convert.FromBase64String(
        "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mP8z8BQDwAEhQGAhKmMIQAAAABJRU5ErkJggg==");

    [AvaloniaTest]
    public async Task Typing_in_a_linked_number_row_edits_the_target_in_one_undo_step()
    {
        using RowHost host = await RowHost.OpenAsync();
        var (window, editor, _, a, b, _, _, view) = host;
        await LinkAsync(view, a.Number, b.Number);
        await LinkAsync(view, a.OtherNumber, b.Number);
        int before = editor.HistoryManager.UndoCount;

        Control displayed = await ScrollToEditorAsync(view, a.Number);
        var linked = (PropertyEditorViewModel)displayed.DataContext!;
        Assert.Multiple(() =>
        {
            Assert.That(linked.LinkedFrom, Is.Not.Null);
            Assert.That(linked.LinkedFrom!.PropertyAdapter.GetEngineProperty(), Is.SameAs(a.Number));
            Assert.That(linked.PropertyAdapter.GetEngineProperty(), Is.SameAs(b.Number));
        });

        await TypeNumberAsync(window, (PropertyEditor)displayed, "73");

        Assert.Multiple(() =>
        {
            Assert.That(b.Number.Value, Is.EqualTo(73f));
            Assert.That(a.Number.Value, Is.EqualTo(10f), "The source keeps its stored value.");
            Assert.That(a.Number.Evaluate(new EvaluationContext(MediaTime.Zero)), Is.EqualTo(73f));
            Assert.That(editor.HistoryManager.UndoCount, Is.EqualTo(before + 1));
        });
        Control thirdRow = await ScrollToEditorAsync(view, a.OtherNumber);
        var third = (PropertyEditorViewModel)thirdRow.DataContext!;
        Assert.Multiple(() =>
        {
            Assert.That(third.Header, Is.EqualTo("OtherNumber"), "The row keeps its own name.");
            Assert.That(((NumberSliderEditor<float>)thirdRow).Value, Is.EqualTo(73f));
        });

        editor.HistoryManager.Undo();
        HeadlessTestHelpers.Settle();
        Assert.That(b.Number.Value, Is.EqualTo(10f));
    }

    [AvaloniaTest]
    public async Task Typing_in_a_linked_text_row_edits_the_target()
    {
        using RowHost host = await RowHost.OpenAsync();
        var (window, editor, _, a, b, _, _, view) = host;
        await LinkAsync(view, a.Text, b.Text);
        int before = editor.HistoryManager.UndoCount;

        var displayed = (PropertyEditor)await ScrollToEditorAsync(view, a.Text);
        await TypeTextAsync(window, displayed, "linked text");

        Assert.Multiple(() =>
        {
            Assert.That(b.Text.Value, Is.EqualTo("linked text"));
            Assert.That(a.Text.Value, Is.EqualTo("text"));
            Assert.That(a.Text.Expression?.ExpressionString, Is.EqualTo(PropertyPaths.GetPropertyCode(b, b.Text)));
            Assert.That(editor.HistoryManager.UndoCount, Is.EqualTo(before + 1));
        });

        editor.HistoryManager.Undo();
        HeadlessTestHelpers.Settle();
        Assert.That(b.Text.Value, Is.EqualTo("text"));
    }

    [AvaloniaTest]
    public async Task Picking_a_color_in_a_linked_color_row_edits_the_target()
    {
        using RowHost host = await RowHost.OpenAsync();
        var (_, editor, _, a, b, _, _, view) = host;
        await LinkAsync(view, a.Color, b.Color);
        int before = editor.HistoryManager.UndoCount;

        Control displayed = await ScrollToEditorAsync(view, a.Color);
        ColorEditor colorEditor = displayed.GetVisualDescendants().OfType<ColorEditor>().Single();
        AColor old = colorEditor.Value;
        AColor next = AColor.FromArgb(255, 12, 34, 56);
        colorEditor.Value = next;
        colorEditor.RaiseEvent(new PropertyEditorValueChangedEventArgs<AColor>(
            next, old, PropertyEditor.ValueChangedEvent));
        colorEditor.RaiseEvent(new PropertyEditorValueChangedEventArgs<AColor>(
            next, old, PropertyEditor.ValueConfirmedEvent));
        HeadlessTestHelpers.Settle();

        Assert.Multiple(() =>
        {
            Assert.That(b.Color.Value.ToAvaColor(), Is.EqualTo(next));
            Assert.That(a.Color.Value, Is.EqualTo(Beutl.Media.Colors.White));
            Assert.That(editor.HistoryManager.UndoCount, Is.EqualTo(before + 1));
        });

        editor.HistoryManager.Undo();
        HeadlessTestHelpers.Settle();
        Assert.That(b.Color.Value.ToAvaColor(), Is.EqualTo(Avalonia.Media.Colors.White));
    }

    [AvaloniaTest]
    public async Task Picking_a_file_in_a_linked_image_row_edits_the_target()
    {
        using RowHost host = await RowHost.OpenAsync();
        var (_, editor, _, a, b, _, _, view) = host;
        await LinkAsync(view, a.Image, b.Image);
        int before = editor.HistoryManager.UndoCount;

        Control displayed = await ScrollToEditorAsync(view, a.Image);
        var linked = (PropertyEditorViewModel)displayed.DataContext!;
        Assert.That(linked.LinkedFrom, Is.Not.Null);
        StorageFileEditor fileEditor = displayed.GetVisualDescendants().OfType<StorageFileEditor>().Single();
        FileInfo? old = fileEditor.Value;
        fileEditor.Value = new FileInfo(host.ImagePath);
        fileEditor.RaiseEvent(new PropertyEditorValueChangedEventArgs<FileInfo?>(
            fileEditor.Value, old, PropertyEditor.ValueConfirmedEvent));
        HeadlessTestHelpers.Settle();

        Assert.Multiple(() =>
        {
            Assert.That(b.Image.Value?.Uri.LocalPath, Is.EqualTo(host.ImagePath));
            Assert.That(a.Image.Value, Is.Null);
            Assert.That(a.Image.Expression?.ExpressionString, Is.EqualTo(PropertyPaths.GetPropertyCode(b, b.Image)));
            Assert.That(editor.HistoryManager.UndoCount, Is.EqualTo(before + 1));
        });

        editor.HistoryManager.Undo();
        HeadlessTestHelpers.Settle();
        Assert.That(b.Image.Value, Is.Null);
    }

    [AvaloniaTest]
    public async Task A_linked_row_with_target_keyframes_edits_the_keyframe_and_its_button_adds_and_removes_one()
    {
        using RowHost host = await RowHost.OpenAsync();
        var (window, editor, _, a, b, _, _, view) = host;
        var animation = new KeyFrameAnimation<float>();
        animation.KeyFrames.Add(new KeyFrame<float>
        {
            KeyTime = { Value = MediaTime.Zero },
            Value = { Value = 10 },
            Easing = { Value = new LinearEasing() },
        });
        animation.KeyFrames.Add(new KeyFrame<float>
        {
            KeyTime = { Value = MediaTime.FromSeconds(1) },
            Value = { Value = 30 },
            Easing = { Value = new LinearEasing() },
        });
        b.Number.SetKeyFrameAnimation(animation);
        editor.HistoryManager.Commit("test setup");
        HeadlessTestHelpers.Settle();
        await LinkAsync(view, a.Number, b.Number);
        IEditorClock clock = editor.GetRequiredService<IEditorClock>();
        clock.Seek(MediaTime.Zero);
        HeadlessTestHelpers.Settle();

        Control displayed = await ScrollToEditorAsync(view, a.Number);
        var linked = (PropertyEditorViewModel)displayed.DataContext!;
        Assert.That(linked.EditingKeyFrame.Value, Is.InstanceOf<KeyFrame<float>>());
        int before = editor.HistoryManager.UndoCount;
        await TypeNumberAsync(window, (PropertyEditor)displayed, "55");
        Assert.Multiple(() =>
        {
            Assert.That(((KeyFrame<float>)animation.KeyFrames[0]).Value.Value, Is.EqualTo(55f));
            Assert.That(b.Number.Value, Is.EqualTo(10f), "The stored value stays below the keyframes.");
            Assert.That(editor.HistoryManager.UndoCount, Is.EqualTo(before + 1));
        });
        editor.HistoryManager.Undo();
        HeadlessTestHelpers.Settle();
        Assert.That(((KeyFrame<float>)animation.KeyFrames[0]).Value.Value, Is.EqualTo(10f));

        clock.Seek(MediaTime.FromSeconds(0.5));
        HeadlessTestHelpers.Settle();
        PropertyEditorMenu menu = MenuOf(displayed);
        Button button = ButtonOf(menu);
        FluentIcon symbol = menu.GetVisualDescendants().OfType<FluentIcon>()
            .Single(candidate => candidate.Name == "symbolIcon");
        FluentIcon badge = menu.GetVisualDescendants().OfType<FluentIcon>()
            .Single(candidate => candidate.Name == "expressionBadge");
        Assert.Multiple(() =>
        {
            Assert.That(symbol.Icon, Is.EqualTo(Icon.Diamond), "The keyframes keep the diamond.");
            Assert.That(badge.IsVisible, Is.True);
            Assert.That(badge.Icon, Is.EqualTo(Icon.Link));
        });
        HeadlessTestHelpers.Click(button);
        HeadlessTestHelpers.Settle();
        Assert.Multiple(() =>
        {
            Assert.That(animation.KeyFrames, Has.Count.EqualTo(3));
            Assert.That(animation.KeyFrames.OfType<KeyFrame<float>>().Select(frame => frame.KeyTime.Value),
                Does.Contain(MediaTime.FromSeconds(0.5)));
            Assert.That(ExpressionEditors(window), Is.Empty);
        });
        HeadlessTestHelpers.Click(button);
        HeadlessTestHelpers.Settle();
        Assert.That(animation.KeyFrames, Has.Count.EqualTo(2));
        Assert.That(animation.KeyFrames.OfType<KeyFrame<float>>().Select(frame => frame.KeyTime.Value),
            Does.Not.Contain(MediaTime.FromSeconds(0.5)));
    }

    [AvaloniaTest]
    public async Task A_locked_target_makes_the_row_read_only_and_the_link_still_removes()
    {
        using CrossElementHost host = await CrossElementHost.OpenAsync();
        var (_, editor, _, source, targetElement, _, _, view) = host;
        await LinkAcrossAsync(host);
        Control displayed = await ScrollToEditorAsync(view, source.Opacity);
        var linked = (PropertyEditorViewModel)displayed.DataContext!;
        Assert.That(linked.LinkedFrom, Is.Not.Null);

        targetElement.IsLocked.Value = true;
        HeadlessTestHelpers.Settle();
        Assert.Multiple(() =>
        {
            Assert.That(((PropertyEditor)displayed).IsReadOnly, Is.True);
            Assert.That(linked.CanEdit.Value, Is.False);
            Assert.That(linked.LinkedFrom!.IsElementEditable, Is.True);
        });

        PropertyEditorMenu menu = MenuOf(displayed);
        Button button = ButtonOf(menu);
        HeadlessTestHelpers.Click(button);
        HeadlessTestHelpers.Render(2);
        var flyout = (FAMenuFlyout)button.ContextFlyout!;
        FAMenuFlyoutItem remove = flyout.Items.OfType<FAMenuFlyoutItem>()
            .Single(item => item.Name == "removeExpressionItem");
        Assert.Multiple(() =>
        {
            Assert.That(flyout.IsOpen, Is.True);
            Assert.That(remove.IsVisible, Is.True);
            Assert.That(remove.IsEnabled, Is.True, "The link to a locked element can still be removed.");
        });
        remove.RaiseEvent(new RoutedEventArgs(FAMenuFlyoutItem.ClickEvent));
        flyout.Hide();
        HeadlessTestHelpers.Settle();

        Control own = await ScrollToEditorAsync(view, source.Opacity);
        Assert.Multiple(() =>
        {
            Assert.That(source.Opacity.Expression, Is.Null);
            Assert.That(((PropertyEditorViewModel)own.DataContext!).LinkedFrom, Is.Null);
            Assert.That(linked.IsDisposed, Is.True);
        });
    }

    [AvaloniaTest]
    public async Task A_locked_source_makes_the_row_read_only_and_its_expression_items_disabled()
    {
        using CrossElementHost host = await CrossElementHost.OpenAsync();
        var (_, _, sourceElement, source, _, _, _, view) = host;
        await LinkAcrossAsync(host);
        Control displayed = await ScrollToEditorAsync(view, source.Opacity);
        var linked = (PropertyEditorViewModel)displayed.DataContext!;

        sourceElement.IsLocked.Value = true;
        HeadlessTestHelpers.Settle();
        Assert.Multiple(() =>
        {
            Assert.That(((PropertyEditor)displayed).IsReadOnly, Is.True);
            Assert.That(linked.CanEdit.Value, Is.False);
            Assert.That(linked.LinkedFrom!.IsElementEditable, Is.False);
        });

        PropertyEditorMenu menu = MenuOf(displayed);
        Button button = ButtonOf(menu);
        HeadlessTestHelpers.Click(button);
        HeadlessTestHelpers.Render(2);
        var flyout = (FAMenuFlyout)button.ContextFlyout!;
        FAMenuFlyoutItem edit = flyout.Items.OfType<FAMenuFlyoutItem>()
            .Single(item => item.Name == "editExpressionItem");
        FAMenuFlyoutItem remove = flyout.Items.OfType<FAMenuFlyoutItem>()
            .Single(item => item.Name == "removeExpressionItem");
        FAMenuFlyoutItem link = flyout.Items.OfType<FAMenuFlyoutItem>()
            .Single(item => item.Name == "linkToAnotherPropertyItem");
        Assert.Multiple(() =>
        {
            Assert.That(edit.IsEnabled, Is.False);
            Assert.That(remove.IsEnabled, Is.False);
            Assert.That(link.IsEnabled, Is.False);
            Assert.That(source.Opacity.Expression, Is.Not.Null);
        });
        flyout.Hide();
    }

    [AvaloniaTest]
    public async Task A_locked_source_takes_no_edit_of_the_targets_separated_components()
    {
        using CrossElementHost host = await CrossElementHost.OpenAsync();
        var (_, editor, sourceElement, source, _, target, _, view) = host;
        ComponentAnimations.Separate(target.TransformOrigin);
        source.TransformOrigin.Expression = new ReferenceExpression<Beutl.Graphics.RelativePoint>(
            target.Id.Value, nameof(target.TransformOrigin));
        editor.HistoryManager.Commit("test setup");
        HeadlessTestHelpers.Settle();
        await ScrollToEditorAsync(view, source.TransformOrigin);
        bool[] ComponentsTakeEdits() => [.. RowWrapperOf(view, source.TransformOrigin)
            .GetVisualDescendants().OfType<PropertyEditor>()
            .Where(row => row.IsEffectivelyVisible)
            .Select(row => row.IsEffectivelyEnabled)];
        Assert.That(ComponentsTakeEdits(), Has.Length.GreaterThan(1).And.All.True);

        sourceElement.IsLocked.Value = true;
        HeadlessTestHelpers.Settle();
        Assert.That(ComponentsTakeEdits(), Has.Length.GreaterThan(1).And.All.False);
    }

    [AvaloniaTest]
    public async Task Removing_the_target_element_shows_the_own_editor_read_only_and_undo_brings_the_linked_editor_back()
    {
        using CrossElementHost host = await CrossElementHost.OpenAsync();
        var (_, editor, _, source, targetElement, target, _, view) = host;
        await LinkAcrossAsync(host);
        Control displayed = await ScrollToEditorAsync(view, source.Opacity);
        var linked = (PropertyEditorViewModel)displayed.DataContext!;
        Assert.That(linked.LinkedFrom, Is.Not.Null);
        int before = editor.HistoryManager.UndoCount;

        editor.Scene.Children.Remove(targetElement);
        editor.HistoryManager.Commit("remove target");
        HeadlessTestHelpers.Settle();

        Control own = await ScrollToEditorAsync(view, source.Opacity);
        var ownModel = (PropertyEditorViewModel)own.DataContext!;
        Assert.Multiple(() =>
        {
            Assert.That(editor.HistoryManager.UndoCount, Is.EqualTo(before + 1));
            Assert.That(ownModel.LinkedFrom, Is.Null);
            Assert.That(ownModel.PropertyAdapter.GetEngineProperty(), Is.SameAs(source.Opacity));
            Assert.That(ownModel.CanEdit.Value, Is.False);
            Assert.That(((PropertyEditor)own).IsReadOnly, Is.True);
            Assert.That(linked.IsDisposed, Is.True);
            Assert.That(ToolTip.GetTip(MenuOf(own)) as string, Does.Contain(MessageStrings.LinkedPropertyNotInScene));
        });
        ((PropertyEditorViewModel<float>)ownModel).SetValue(source.Opacity.Value, 99f);
        Assert.That(source.Opacity.Value, Is.EqualTo(100f), "The row's own editor takes no edit while its link ends nowhere.");

        editor.HistoryManager.Undo();
        HeadlessTestHelpers.Settle();
        Control again = await ScrollToEditorAsync(view, source.Opacity);
        var againModel = (PropertyEditorViewModel)again.DataContext!;
        Assert.Multiple(() =>
        {
            Assert.That(editor.Scene.Children, Does.Contain(targetElement));
            Assert.That(againModel.LinkedFrom, Is.Not.Null);
            Assert.That(againModel.PropertyAdapter.GetEngineProperty(), Is.SameAs(target.Opacity));
            Assert.That(againModel.IsDisposed, Is.False);
        });
    }

    [AvaloniaTest]
    public async Task A_chain_edits_the_end_of_the_links()
    {
        using RowHost host = await RowHost.OpenAsync();
        var (window, editor, _, a, b, c, _, view) = host;
        await LinkAsync(view, b.Number, c.Number);
        await LinkAsync(view, a.Number, b.Number);

        Control displayed = await ScrollToEditorAsync(view, a.Number);
        var linked = (PropertyEditorViewModel)displayed.DataContext!;
        Assert.Multiple(() =>
        {
            Assert.That(linked.LinkedFrom?.PropertyAdapter.GetEngineProperty(), Is.SameAs(a.Number));
            Assert.That(linked.PropertyAdapter.GetEngineProperty(), Is.SameAs(c.Number));
            Assert.That(a.Number.Expression?.ExpressionString,
                Is.EqualTo(PropertyPaths.GetPropertyCode(b, b.Number)));
            Assert.That(b.Number.Expression?.ExpressionString,
                Is.EqualTo(PropertyPaths.GetPropertyCode(c, c.Number)));
        });

        int before = editor.HistoryManager.UndoCount;
        await TypeNumberAsync(window, (PropertyEditor)displayed, "77");
        Assert.Multiple(() =>
        {
            Assert.That(c.Number.Value, Is.EqualTo(77f));
            Assert.That(b.Number.Value, Is.EqualTo(10f));
            Assert.That(a.Number.Value, Is.EqualTo(10f));
            Assert.That(editor.HistoryManager.UndoCount, Is.EqualTo(before + 1));
        });

        editor.HistoryManager.Undo();
        HeadlessTestHelpers.Settle();
        Assert.That(c.Number.Value, Is.EqualTo(10f));
    }

    [AvaloniaTest]
    public async Task An_expression_more_than_a_link_keeps_the_own_editor_and_edits_below_it()
    {
        using RowHost host = await RowHost.OpenAsync();
        var (window, editor, _, a, b, _, _, view) = host;
        a.Number.Expression = new StringExpression<float>(
            $"GetProperty<float>(\"{{{b.Id.Value}}}.Number\") * 2");
        HeadlessTestHelpers.Settle();

        Control displayed = await ScrollToEditorAsync(view, a.Number);
        var model = (PropertyEditorViewModel)displayed.DataContext!;
        Assert.Multiple(() =>
        {
            Assert.That(model.LinkedFrom, Is.Null);
            Assert.That(model.PropertyAdapter.GetEngineProperty(), Is.SameAs(a.Number));
            Assert.That(model.CanEdit.Value, Is.True);
        });
        int before = editor.HistoryManager.UndoCount;
        await TypeNumberAsync(window, (PropertyEditor)displayed, "60");
        Assert.Multiple(() =>
        {
            Assert.That(a.Number.Value, Is.EqualTo(60f));
            Assert.That(b.Number.Value, Is.EqualTo(10f));
            Assert.That(a.Number.Evaluate(new EvaluationContext(MediaTime.Zero)), Is.EqualTo(20f));
            Assert.That(editor.HistoryManager.UndoCount, Is.EqualTo(before + 1));
        });
    }

    [AvaloniaTest]
