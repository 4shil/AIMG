using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.NUnit;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using Beutl.Animation.Easings;
using Beutl.Configuration;
using Beutl.Controls.PropertyEditors;
using Beutl.Editor.Components;
using Beutl.Editor.Components.Helpers;
using Beutl.Editor.Components.ObjectPropertyTab.ViewModels;
using Beutl.Editor.Components.PropertyEditors.ViewModels;
using Beutl.Editor.Components.TimelineTab.ViewModels;
using Beutl.Editor.Components.TimelineTab.Views;
using Beutl.Editor.Components.TransitionTab.ViewModels;
using Beutl.Editor.Components.TransitionTab.Views;
using Beutl.Editor.PropertyEditors;
using Beutl.Editor.Services;
using Beutl.Extensibility;
using Beutl.Graphics.Transitions;
using Beutl.Language;
using Beutl.ProjectSystem;
using Beutl.Services;
using Beutl.Testing.Headless;
using Beutl.ViewModels;
using FluentAvalonia.UI.Controls;
using GradientSpreadMethod = Beutl.Media.GradientSpreadMethod;
using RectShape = Beutl.Graphics.Shapes.RectShape;

namespace Beutl.HeadlessUITests;

[TestFixture]
public class ElementTransitionTimelineTests
{
    // The menu has one item per edge, which adds the default transition when the edge has none and opens
    // it in the transition tool, where its type and properties are edited.
    [AvaloniaTest]
    public async Task TheContextMenu_OpensTheTransitionAtEitherEdge()
    {
        Window? window = null;
        TimelineTabView? view = null;
        try
        {
            (EditViewModel editor, ElementViewModel outgoing, ElementViewModel incoming) = await OpenCut();
            (view, window) = Show(incoming);
            ElementView element = FindElementView(view, incoming);
            int undoCount = editor.HistoryManager.UndoCount;

            var flyout = (FAMenuFlyout)element.FindControl<Border>("border")!.ContextFlyout!;
            flyout.ShowAt(element);
            HeadlessTestHelpers.Render(3);
            FAMenuFlyoutItem[] items = element.FindControl<FAMenuFlyoutSubItem>("transitionMenu")!
                .Items.OfType<FAMenuFlyoutItem>().ToArray();
            string[] texts = [.. items.Select(item => item.Text ?? string.Empty)];
            items[0].RaiseEvent(new RoutedEventArgs(FAMenuFlyoutItem.ClickEvent));
            flyout.Hide();
            HeadlessTestHelpers.Settle(3);
            int undoAfterAdding = editor.HistoryManager.UndoCount;
            outgoing.OpenTransition(ElementEdge.End);
            HeadlessTestHelpers.Settle(3);

            Assert.Multiple(() =>
            {
                Assert.That(texts, Is.EqualTo(new[] { Strings.EnterTransition, Strings.ExitTransition }));
                Assert.That(incoming.Model.EnterTransition.Value, Is.TypeOf<CrossDissolveTransition>());
                Assert.That(outgoing.Model.ExitTransition.Value, Is.TypeOf<CrossDissolveTransition>(),
                    "a new boundary transition is centred on the cut");
                Assert.That(undoAfterAdding, Is.EqualTo(undoCount + 1));
                Assert.That(editor.HistoryManager.UndoCount, Is.EqualTo(undoAfterAdding), "opening it again adds nothing");
                Assert.That(TransitionTabOf(editor).Transition.Value, Is.SameAs(incoming.Model.EnterTransition.Value),
                    "from the outgoing side too, the side that decides how the boundary blends opens");
                Assert.That(editor.FindToolTab<ObjectPropertyTabViewModel>(), Is.Null, "the property tab is not used");
            });
        }
        finally
        {
            TimelineTestHost.Close(view, window);
        }
    }

    // Picking a type in the transition tool changes both sides of the boundary as one edit, and none
    // removes the transition from both.
    [AvaloniaTest]
    public async Task TheTypeEditor_ChangesAndRemovesTheTransitionOnBothSides()
    {
        Window? window = null;
        TimelineTabView? view = null;
        try
        {
            (EditViewModel editor, ElementViewModel outgoing, ElementViewModel incoming) = await OpenCut();
            (view, window) = Show(incoming);
            incoming.OpenTransition(ElementEdge.Start);
            HeadlessTestHelpers.Settle(3);
            TransitionTabViewModel transitionEditor = TransitionTabOf(editor);
            int undoCount = editor.HistoryManager.UndoCount;

            transitionEditor.ChangeType(typeof(WipeTransition));
            HeadlessTestHelpers.Settle(3);
            string? typeName = transitionEditor.TypeName.Value;
            bool showsDirection = transitionEditor.Properties.Value?.Properties
                .OfType<PropertyEditorViewModel>()
                .Any(item => item.Header == GraphicsStrings.WipeTransition_LinearDirection) == true;
            Type? exitAfterChange = outgoing.Model.ExitTransition.Value?.GetType();
            int undoAfterChange = editor.HistoryManager.UndoCount;
            transitionEditor.ChangeType(null);
            HeadlessTestHelpers.Settle(3);

            Assert.Multiple(() =>
            {
                Assert.That(typeName, Is.EqualTo(TypeDisplayHelpers.GetLocalizedName(typeof(WipeTransition))));
                Assert.That(showsDirection, Is.True, "a wipe shows its direction beneath the type");
                Assert.That(exitAfterChange, Is.EqualTo(typeof(WipeTransition)));
                Assert.That(undoAfterChange, Is.EqualTo(undoCount + 1));
                Assert.That(incoming.Model.EnterTransition.Value, Is.Null);
                Assert.That(outgoing.Model.ExitTransition.Value, Is.Null);
                Assert.That(transitionEditor.TypeName.Value, Is.Null);
            });
        }
        finally
        {
            TimelineTestHost.Close(view, window);
        }
    }

    [AvaloniaTest]
    [TestCase("ja", 320)]
    [TestCase("en", 480)]
    public async Task AddedTypes_AreAvailableAndEditableInTheTransitionTool(string language, int width)
    {
        CultureInfo previousCulture = CultureInfo.CurrentUICulture;
        CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo(language);
        Window? window = null;
        TransitionTabView? view = null;
        try
        {
            (EditViewModel editor, ElementViewModel outgoing, ElementViewModel incoming) = await OpenCut();
            incoming.OpenTransition(ElementEdge.Start);
            TransitionTabViewModel model = TransitionTabOf(editor);
            view = new TransitionTabView { DataContext = model };
            window = new Window { Content = view, Width = width, Height = 420 };
            window.Show();
            (Type Type, string[] Properties)[] choices =
            [
                (typeof(BlindsTransition), [$"{GraphicsStrings.Angle} (°)", GraphicsStrings.BlindsTransition_Count]),
                (typeof(CheckerboardTransition), [GraphicsStrings.CheckerboardTransition_Columns, GraphicsStrings.CheckerboardTransition_Rows]),
                (typeof(WipeTransition), [GraphicsStrings.WipeTransition_Shape, GraphicsStrings.WipeTransition_LinearDirection, GraphicsStrings.WipeTransition_Clockwise]),
                (typeof(IrisTransition), [GraphicsStrings.Direction]),
                (typeof(ZoomTransition), [GraphicsStrings.Direction, GraphicsStrings.TileBrush_TileMode]),
                (typeof(ZoomBlurTransition), [GraphicsStrings.ClipTransition_Strength, GraphicsStrings.Direction, GraphicsStrings.TileBrush_TileMode]),
                (typeof(WhipPanTransition), [GraphicsStrings.ClipTransition_Strength, GraphicsStrings.Direction]),
                (typeof(GlitchTransition), [GraphicsStrings.ClipTransition_Strength]),
                (typeof(LightLeakTransition), [GraphicsStrings.ClipTransition_Strength]),
            ];
            foreach ((Type type, string[] properties) in choices)
            {
                Assert.That(TestShell.Library.FindItem(type), Is.Not.Null, "available in the type picker");
                Type? previousType = model.Transition.Value?.GetType();
                model.ChangeType(type);
                HeadlessTestHelpers.Render(3);
                Assert.That(model.TypeName.Value, Is.EqualTo(TypeDisplayHelpers.GetLocalizedName(type)));
                Assert.That(outgoing.Model.ExitTransition.Value, Is.TypeOf(type), "both sides change together");
                string[] headers = model.Properties.Value!.Properties.OfType<PropertyEditorViewModel>()
                    .Select(property => property.Header).ToArray();
                Assert.That(headers, Is.SupersetOf(properties));
                var picker = view.FindControl<Beutl.Controls.PropertyEditors.DropDownPickerEditor>("typeEditor")!;
                Assert.That(picker.Bounds.Width, Is.GreaterThan(0));
                Assert.That(picker.Bounds.Right, Is.LessThanOrEqualTo(view.Bounds.Width + 1));
                HeadlessCapture.SaveIfRequested(view, nameof(ElementTransitionTimelineTests), $"{type.Name}-{language}-{width}");

                // Edit through the same property contexts used by the controls, including undo and redo.
                switch (model.Transition.Value)
                {
                    case WipeTransition wipe:
                        var shapeEditor = model.Properties.Value.Properties.OfType<EnumEditorViewModel<WipeTransitionShape>>().Single();
                        foreach (WipeTransitionShape shape in new[] { WipeTransitionShape.Box, WipeTransitionShape.Diamond, WipeTransitionShape.Clock })
                            CheckSetting(shapeEditor, () => wipe.Shape.Value, shape);
                        break;
                    case BlindsTransition blinds:
                        var angleEditor = model.Properties.Value.Properties.OfType<NumberEditorViewModel<float>>().Single();
                        CheckSetting(angleEditor, () => blinds.Angle.Value, -37.5f);
                        break;
                    case IrisTransition iris:
                        var irisEditor = model.Properties.Value.Properties.OfType<EnumEditorViewModel<IrisTransitionDirection>>().Single();
                        CheckSetting(irisEditor, () => iris.Direction.Value, IrisTransitionDirection.Out);
                        break;
                    case ZoomTransition zoom:
                        CheckSetting(model.Properties.Value.Properties.OfType<EnumEditorViewModel<ZoomTransitionDirection>>().Single(),
                            () => zoom.Direction.Value, ZoomTransitionDirection.Out);
                        foreach (GradientSpreadMethod tileMode in new[] { GradientSpreadMethod.Pad, GradientSpreadMethod.Reflect, GradientSpreadMethod.Repeat })
                            CheckSetting(model.Properties.Value.Properties.OfType<EnumEditorViewModel<GradientSpreadMethod>>().Single(),
                                () => zoom.TileMode.Value, tileMode);
                        break;
                    case ZoomBlurTransition zoomBlur:
                        CheckSetting(model.Properties.Value.Properties.OfType<EnumEditorViewModel<ZoomTransitionDirection>>().Single(),
                            () => zoomBlur.Direction.Value, ZoomTransitionDirection.Out);
                        foreach (GradientSpreadMethod tileMode in new[] { GradientSpreadMethod.Pad, GradientSpreadMethod.Reflect, GradientSpreadMethod.Repeat })
                            CheckSetting(model.Properties.Value.Properties.OfType<EnumEditorViewModel<GradientSpreadMethod>>().Single(),
                                () => zoomBlur.TileMode.Value, tileMode);
                        break;
                }

                Assert.That(editor.HistoryManager.Undo(), Is.True);
                HeadlessTestHelpers.Settle(3);
                Assert.That(model.Transition.Value?.GetType(), Is.EqualTo(previousType));
                Assert.That(editor.HistoryManager.Redo(), Is.True);
                HeadlessTestHelpers.Settle(3);
                Assert.That(incoming.Model.EnterTransition.Value, Is.TypeOf(type));

                void CheckSetting<T>(PropertyEditorViewModel<T> property, Func<T> read, T value)
                {
                    T original = read();
                    property.SetValue(original, value);
                    HeadlessTestHelpers.Render(3);
                    Assert.That(read(), Is.EqualTo(value));
                    HeadlessCapture.SaveIfRequested(view, nameof(ElementTransitionTimelineTests), $"{type.Name}-{value}-{language}-{width}");
                    Assert.That(editor.HistoryManager.Undo(), Is.True);
                    HeadlessTestHelpers.Settle(3);
                    Assert.That(read(), Is.EqualTo(original));
                    Assert.That(editor.HistoryManager.Redo(), Is.True);
                    HeadlessTestHelpers.Settle(3);
                    Assert.That(read(), Is.EqualTo(value));
                    Assert.That(editor.HistoryManager.Undo(), Is.True);
                    HeadlessTestHelpers.Settle(3);
                }
            }
        }
        finally
        {
            if (view != null) view.DataContext = null;
            window?.Close();
            CultureInfo.CurrentUICulture = previousCulture;
        }
    }

    [AvaloniaTest]
    [TestCase(typeof(WipeTransition))]
    [TestCase(typeof(SplitTransition))]
    [TestCase(typeof(UnregisteredPickerTransition))]
    public async Task TheTypePicker_SelectsTheCurrentTransitionWhenReopened(Type initialType)
    {
        (EditViewModel editor, ElementViewModel outgoing, ElementViewModel incoming) = await OpenCut();
        incoming.ApplyTransition(ElementEdge.Start, initialType);
        outgoing.OpenTransition(ElementEdge.End);
        HeadlessTestHelpers.Settle();
        var view = new TransitionTabView { DataContext = TransitionTabOf(editor) };
        var window = new Window { Content = view, Width = 400, Height = 600 };

        try
        {
            window.Show();
            HeadlessTestHelpers.Render(3);
            LibraryItemPickerFlyoutPresenter picker = await OpenTypePicker(view, window);
            // Transitions have thumbnails, so the picker shows them as tiles or as a list, whichever was last chosen.
            ListBox list = picker.GetVisualDescendants().OfType<ListBox>()
                .Single(control => control.Name is "PART_ListBox" or "PART_TileListBox" && control.IsEffectivelyVisible);
            Assert.That(list.SelectedItem, Is.SameAs(picker.SelectedItem));
            Assert.That((picker.SelectedItem?.UserData as SingleTypeLibraryItem)?.ImplementationType, Is.EqualTo(initialType));
            Assert.That((list.ContainerFromItem(list.SelectedItem!) as ListBoxItem)?.IsSelected, Is.True);
            HeadlessCapture.SaveIfRequested(picker, nameof(ElementTransitionTimelineTests), $"transition-picker-{initialType.Name}");

            list.SelectedItem = picker.Items!.Single(item => item.UserData is SingleTypeLibraryItem single
                && single.ImplementationType == typeof(FadeTransition));
            picker.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Enter });
            HeadlessTestHelpers.Settle();
            Assert.That(incoming.Model.EnterTransition.Value, Is.TypeOf<FadeTransition>());
            Assert.That(outgoing.Model.ExitTransition.Value, Is.TypeOf<FadeTransition>());
            int undoCount = editor.HistoryManager.UndoCount;

            picker = await OpenTypePicker(view, window);
            Assert.That((picker.SelectedItem?.UserData as SingleTypeLibraryItem)?.ImplementationType, Is.EqualTo(typeof(FadeTransition)));
            picker.SelectedItem = picker.Items!.Single(item => item.UserData is SingleTypeLibraryItem single
                && single.ImplementationType == typeof(WipeTransition));
            picker.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Escape });
            HeadlessTestHelpers.Settle();
            Assert.That(incoming.Model.EnterTransition.Value, Is.TypeOf<FadeTransition>());
            Assert.That(editor.HistoryManager.UndoCount, Is.EqualTo(undoCount));

            // The drop-down button that opened the picker closes it again.
            await OpenTypePicker(view, window);
            view.FindControl<DropDownPickerEditor>("typeEditor")!
                .RaiseEvent(new RoutedEventArgs(DropDownPickerEditor.DropDownClickEvent));
            HeadlessTestHelpers.Render();
            Assert.That(window.GetVisualDescendants().OfType<LibraryItemPickerFlyoutPresenter>(), Is.Empty);
        }
        finally
        {
            view.DataContext = null;
            window.Close();
        }
    }

    [AvaloniaTest]
    public async Task TheTypePicker_FiltersTransitionsByCategory()
    {
        (EditViewModel editor, _, ElementViewModel incoming) = await OpenCut();
        incoming.OpenTransition(ElementEdge.Start);
        HeadlessTestHelpers.Settle();
        var view = new TransitionTabView { DataContext = TransitionTabOf(editor) };
        var window = new Window { Content = view, Width = 480, Height = 640 };

        try
        {
            window.Show();
            HeadlessTestHelpers.Render(3);
            LibraryItemPickerFlyoutPresenter picker = await OpenTypePicker(view, window);
            var categoryPicker = picker.GetVisualDescendants().OfType<ComboBox>().Single(control => control.Name == "CategoryPicker");
            var root = TestShell.Library.Items.OfType<GroupLibraryItem>().Single(group => group.Id == KnownLibraryGroupIds.ClipTransition);
            GroupLibraryItem[] groups = root.Items.OfType<GroupLibraryItem>().ToArray();
            string[] titles = [Strings.AllEffectCategories, .. groups.Select(group => group.DisplayName)];
            Assert.Multiple(() =>
            {
                Assert.That(categoryPicker.IsEffectivelyVisible, Is.True);
                Assert.That(categoryPicker.Items, Is.EqualTo(titles));
                Assert.That(categoryPicker.SelectedItem, Is.EqualTo(Strings.AllEffectCategories));
            });

            if (HeadlessCapture.IsRequested)
            {
                categoryPicker.IsDropDownOpen = true;
                HeadlessTestHelpers.Render(3);
                HeadlessCapture.SaveIfRequested(view, nameof(ElementTransitionTimelineTests), "transition-picker-categories");
                categoryPicker.IsDropDownOpen = false;
            }

            var wipes = groups.Single(group => group.Id == KnownLibraryGroupIds.ClipTransitionWipes);
            categoryPicker.SetCurrentValue(ComboBox.SelectedItemProperty, wipes.DisplayName);
            Type[] wipeTypes = [typeof(WipeTransition), typeof(IrisTransition), typeof(SplitTransition), typeof(BlindsTransition), typeof(CheckerboardTransition)];
            await HeadlessTestHelpers.WaitUntilAsync(() => picker.Items?.Count == wipeTypes.Length);
            Assert.That(picker.Items!.Select(item => ((SingleTypeLibraryItem)item.UserData).ImplementationType),
                Is.EquivalentTo(wipeTypes));
        }
        finally
        {
            view.DataContext = null;
            window.Close();
        }
    }

    [AvaloniaTest]
    public async Task ThePartsDrawOneRampAcrossTheCut_AndTheHandleDragsOneSide()
    {
        bool originalSnap = TestShell.Configuration.EditorConfig.IsTimelineSnapEnabled.Value;
        TestShell.Configuration.EditorConfig.IsTimelineSnapEnabled.Value = false;
        Window? window = null;
        TimelineTabView? view = null;
        try
        {
            (EditViewModel editor, ElementViewModel outgoing, ElementViewModel incoming) = await OpenCut();
            (view, window) = Show(incoming);
            incoming.ApplyTransition(ElementEdge.Start, typeof(CrossDissolveTransition));
            HeadlessTestHelpers.Settle(3);
            HeadlessTestHelpers.Render(5);
            float scale = incoming.Timeline.Options.Value.Scale;
            Panel exitPart = FindElementView(view, outgoing).FindControl<Panel>("exitTransitionPart")!;
            Panel enterPart = FindElementView(view, incoming).FindControl<Panel>("enterTransitionPart")!;
            double quarter = MediaTime.FromSeconds(0.25).TimeToPixel(scale);

            Assert.Multiple(() =>
            {
                Assert.That(exitPart.IsVisible, Is.True);
                Assert.That(enterPart.IsVisible, Is.True);
                Assert.That(exitPart.Bounds.Width, Is.EqualTo(quarter).Within(0.5));
                Assert.That(enterPart.Bounds.Width, Is.EqualTo(quarter).Within(0.5));
                Assert.That(outgoing.ExitTransitionPart.Value.EndFraction, Is.EqualTo(0.5).Within(1e-6));
                Assert.That(incoming.EnterTransitionPart.Value.StartFraction, Is.EqualTo(0.5).Within(1e-6));
                Assert.That(incoming.EnterTransitionPart.Value.EndFraction, Is.EqualTo(1).Within(1e-6));
            });

            int undoCount = editor.HistoryManager.UndoCount;
            Border handle = FindElementView(view, incoming).FindControl<Border>("enterTransitionHandle")!;
            Point press = handle.TranslatePoint(new Point(handle.Bounds.Width / 2, handle.Bounds.Height / 2), window)!.Value;
            Point release = press + new Vector(quarter, 0);
            TimelineTestHost.WaitForHitTest(window, handle, press);
            window.MouseMove(press);
            window.MouseDown(press, MouseButton.Left);
            window.MouseMove(release, RawInputModifiers.LeftMouseButton);
            HeadlessTestHelpers.Settle(2);
