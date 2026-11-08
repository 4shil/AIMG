using System.Globalization;
using System.Reactive.Linq;
using System.Reactive.Subjects;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Headless.NUnit;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media.Imaging;
using Avalonia.Styling;
using Avalonia.VisualTree;
using Beutl.Animation;
using Beutl.Controls.PropertyEditors;
using Beutl.Editor;
using Beutl.Editor.Components.ElementPropertyTab.ViewModels;
using Beutl.Editor.Components.ElementPropertyTab.Views;
using Beutl.Editor.Components.PropertyEditors.ViewModels;
using Beutl.Editor.Components.PropertyEditors.Views;
using Beutl.Editor.Services;
using Beutl.Engine;
using Beutl.Graphics;
using Beutl.Graphics.Effects;
using Beutl.Graphics.Shapes;
using Beutl.Graphics.Transformation;
using Beutl.Language;
using Beutl.Media;
using Beutl.Media.Decoding;
using Beutl.Media.Source;
using Beutl.Models;
using Beutl.ProjectSystem;
using Beutl.Testing.Headless;
using Beutl.ViewModels;
using Beutl.Views;
using FluentAvalonia.UI.Controls;
using Microsoft.Extensions.DependencyInjection;
using static Beutl.HeadlessUITests.PropertyEditorTestHost;
using AvaPoint = Avalonia.Point;
using Point = Beutl.Graphics.Point;
using TextBlock = Avalonia.Controls.TextBlock;

namespace Beutl.HeadlessUITests;

[TestFixture]
[NonParallelizable]
public sealed class PuppetEditingTests
{
    [AvaloniaTest]
    public void The_selected_pin_hits_in_front_of_a_marker_it_covers()
    {
        var first = new PuppetPin { Position = { Value = new Point(0.5f, 0.5f) } };
        var second = new PuppetPin { Position = { Value = new Point(0.53f, 0.5f) } };
        var puppet = new Puppet { Pins = { first, second } };
        var overlay = new TransformHandlesOverlay();
        var viewport = PlayerViewportTransform.Create(new Avalonia.Size(200, 200), new Beutl.Media.PixelSize(200, 200))!;
        overlay.Update(new RectShape(), null, new Beutl.Graphics.Rect(0, 0, 200, 200), Beutl.Graphics.Matrix.Identity, default, viewport);
        overlay.UpdateEditingHandles(puppet, MediaTime.Zero, Beutl.Graphics.Matrix.Identity);
        overlay.SetSelectedPuppetPin(first.Id.Value.ToString());

        Assert.That(overlay.HitTestEditingHandle(new AvaPoint(106, 100))?.Handle.Id, Is.EqualTo(first.Id.Value.ToString()));
        Assert.That(overlay.HitTestEditingHandle(new AvaPoint(113, 100))?.Handle.Id, Is.EqualTo(second.Id.Value.ToString()));
    }

    [AvaloniaTest]
    public async Task PreviewAddsAndDragsIndependentPinsAtTheRemappedTime()
    {
        TestGpu.RequireAnyDevice();
        (_, Scene scene, EditViewModel editor) = await TestShell.OpenNewSceneAsync("puppet-pins", frameRate: 24);
        var effect = new Puppet();
        var initialPosition = new Point(0.35f, 0.45f);
        effect.Pins.Add(new PuppetPin { Position = { Value = initialPosition }, RestPosition = { Value = initialPosition } });
        const float width = 320;
        const float height = 210;
        const float rotationDegrees = 17;
        var shape = new RectShape { Width = { Value = width }, Height = { Value = height } };
        var effects = (FilterEffectGroup)shape.FilterEffect.Value!;
        effects.Children.Add(effect);
        var downstream = new TransformEffect { Transform = { Value = new TranslateTransform(220, 0) } };
        effects.Children.Add(downstream);
        ((TransformGroup)shape.Transform.Value!).Children.Add(new RotationTransform(rotationDegrees));
        await TestShell.AddElementAsync(editor, () => shape, MediaTime.Zero, MediaTime.FromSeconds(4));
        Element element = scene.Children.Single();
        var remapped = MediaTime.FromFrames(25, new Rational(48)); // Source frame 12.5 at 24 fps.
        var timeController = new DrawableTimeController { OffsetPosition = { Value = remapped } };
        element.AddObject(timeController);
        editor.HistoryManager.Commit("Add test time controller");
        editor.GetRequiredService<IEditorSelection>().Select(element);

        using var inspector = new ElementPropertyTabViewModel(editor) { ShowsAllProperties = { Value = true } };
        inspector.Element.Value = element;
        var player = new PlayerView { DataContext = editor.Player };
        Grid.SetColumn(player, 1);
        var window = new Window
        {
            Width = 1180,
            Height = 630,
            Content = new Grid
            {
                ColumnDefinitions = new ColumnDefinitions("280,*"),
                Children = { new ElementPropertyTabView { DataContext = inspector }, player }
            }
        };
        window.Show();
        try
        {
            HeadlessTestHelpers.Render();
            editor.Player.IsMoveMode.Value = true;
            editor.GetRequiredService<IEditorClock>().Seek(MediaTime.Zero);
            await Render();
            FilterEffectEditorViewModel group = inspector.Items
                .SelectMany(item => Flatten(item.Properties, includeGroups: false))
                .OfType<FilterEffectEditorViewModel>()
                .Single(item => ReferenceEquals(item.Value.Value, shape.FilterEffect.Value));
            group.IsExpanded.Value = true;
            PuppetPinsEditor? pinsEditor = null;
            await HeadlessTestHelpers.WaitUntilAsync(() =>
            {
                HeadlessTestHelpers.Render(2);
                FilterEffectListItemEditor? row = window.GetVisualDescendants().OfType<FilterEffectListItemEditor>()
                    .FirstOrDefault(item => item.DataContext is FilterEffectEditorViewModel vm && ReferenceEquals(vm.Value.Value, effect));
                if (row?.DataContext is not FilterEffectEditorViewModel effectEditor) return false;

                effectEditor.IsExpanded.Value = true;
                pinsEditor = row.GetVisualDescendants().OfType<PuppetPinsEditor>().FirstOrDefault();
                return pinsEditor is not null;
            });
            PuppetPinsEditor listControl = pinsEditor!;
            listControl.BringIntoView();
            await HeadlessTestHelpers.WaitUntilAsync(() =>
            {
                HeadlessTestHelpers.Render(2);
                return Rows() is [{ IsEffectivelyVisible: true }];
            }, message: "Existing pins should be visible as soon as the effect is opened.");
            TextBlock header = listControl.FindControl<TextBlock>("headerLabel")!;
            Button add = listControl.GetVisualDescendants().OfType<Button>()
                .Single(button => AutomationProperties.GetName(button) == GraphicsStrings.Puppet_AddPin);
            Button remove = listControl.GetVisualDescendants().OfType<Button>()
                .Single(button => AutomationProperties.GetName(button) == GraphicsStrings.Puppet_RemovePin);
            var effectRow = listControl.FindAncestorOfType<FilterEffectListItemEditor>()!;
            var effectHeader = (Grid)effectRow.FindControl<Button>("selectEffectButton")!.Parent!;
            var visibility = effectHeader.Children.OfType<ToggleButton>().Single(button => Grid.GetColumn(button) == 3);
            var deleteEffect = effectHeader.Children.OfType<Button>().Single(button => Grid.GetColumn(button) == 4);
            AvaPoint addCenter = HeadlessTestHelpers.Center(add, window);
            AvaPoint removeCenter = HeadlessTestHelpers.Center(remove, window);
            AvaPoint rightEdge = remove.TranslatePoint(new AvaPoint(remove.Bounds.Width, 0), listControl)!.Value;
            Assert.Multiple(() =>
            {
                Assert.That(header.Text, Is.EqualTo(GraphicsStrings.Puppet_Pins));
                Assert.That(listControl.GetVisualDescendants().OfType<ToggleButton>().Any(button => button.Name == "expandToggle"), Is.False);
                Assert.That(remove.IsEffectivelyVisible, Is.True);
                Assert.That(remove.IsEnabled, Is.False);
                Assert.That(addCenter.X, Is.EqualTo(HeadlessTestHelpers.Center(visibility, window).X).Within(0.5));
                Assert.That(removeCenter.X, Is.EqualTo(HeadlessTestHelpers.Center(deleteEffect, window).X).Within(0.5));
                Assert.That(removeCenter.Y, Is.EqualTo(addCenter.Y).Within(0.5));
                Assert.That(rightEdge.X, Is.EqualTo(listControl.Bounds.Width - 8).Within(0.5));
            });
            HeadlessTestHelpers.Click(header);
            Assert.That(Rows().Single().IsEffectivelyVisible, Is.True);
            effect.Pins.RemoveAt(0);
            editor.HistoryManager.Commit("Remove initial test pin");
            Border placementHint = player.FindControl<Border>("puppetPlacementHint")!;
            TextBlock placementMessage = player.FindControl<TextBlock>("puppetPlacementMessage")!;
            editor.Player.FrameMatrix.Value = new Beutl.Graphics.Matrix(1.12f, 0, 0, 1.12f, -36, -25);
            await Render();

            int beforeAdd = editor.HistoryManager.UndoCount;
            var firstPinPoint = new Point(70, 100);

            // The fixture's rectangle rotates about its center, placed at the center of the scene.
            var (sin, cos) = Math.SinCos(rotationDegrees * Math.PI / 180);
            double localX = firstPinPoint.X - width / 2;
            double localY = firstPinPoint.Y - height / 2;
            var firstPinFrame = new AvaPoint(
                scene.FrameSize.Value.Width / 2d + localX * cos - localY * sin,
                scene.FrameSize.Value.Height / 2d + localX * sin + localY * cos);
            double scale = player.image.Bounds.Width / scene.FrameSize.Value.Width;
            var firstPinImage = new AvaPoint(firstPinFrame.X * scale, firstPinFrame.Y * scale);
            AvaPoint firstPinClick = player.image.TranslatePoint(firstPinImage, window)!.Value;
            using (var displayed = await ReadPreviewFrame())
                Assert.That(AlphaAtFrame(displayed.Value, firstPinFrame), Is.Zero,
                    "the downstream transform moves the picture away from the Puppet stage's pin position");

            await StartAdding(add);
            using (var displayed = await ReadPreviewFrame())
            {
                Assert.Multiple(() =>
                {
                    Assert.That(AlphaAtFrame(displayed.Value, firstPinFrame), Is.GreaterThan(200),
                        "the displayed placement frame uses the same stage as the pin picker");
                    Assert.That(downstream.IsEnabled.Value, Is.True);
                });
            }
            Assert.That(player.transformHandlesOverlay.HitTest(player.transformHandlesOverlay.PivotImage),
                Is.EqualTo(TransformHandlesOverlay.HandleKind.None));
            Capture("puppet-placement.png");
            ClickLocal(new Point(-20, 95));
            Assert.That(effect.Pins, Is.Empty);
            Assert.That(editor.Player.PointPick.Value, Is.Not.Null);
            ClickAt(firstPinClick);
            await WaitForSelectedRow(1, 0);
            Point firstPosition = effect.Pins[0].Position.Value;
            Assert.Multiple(() =>
            {
                Assert.That(firstPosition.X, Is.EqualTo(firstPinPoint.X / width).Within(0.001));
                Assert.That(firstPosition.Y, Is.EqualTo(firstPinPoint.Y / height).Within(0.001));
                Assert.That(firstPosition, Is.EqualTo(effect.Pins[0].RestPosition.Value));
            });
            Assert.That(editor.HistoryManager.UndoCount, Is.EqualTo(beforeAdd + 1));

            await WaitForPlacement();
            PreviewPointPick? beforeUndo = editor.Player.PointPick.Value;
            editor.HistoryManager.Undo();
            Assert.That(effect.Pins, Is.Empty);
            Assert.That(element.Objects.OfType<DrawableTimeController>().Single(), Is.SameAs(timeController));
            await HeadlessTestHelpers.WaitUntilAsync(() => editor.Player.PointPick.Value is { } pick
                && !ReferenceEquals(pick, beforeUndo));
            ClickAt(firstPinClick);
            await WaitForSelectedRow(1, 0);
            Assert.That(editor.Player.PuppetPlacementEffect.Value, Is.SameAs(effect),
                "Undo refreshes the frame while keeping placement active");

            // The same placement session accepts the next pin.
            await WaitForPlacement();
            ClickLocal(new Point(251, 112));
            await WaitForSelectedRow(2, 1);
            PuppetPin fixedPin = effect.Pins[0];
            PuppetPin moving = effect.Pins[1];
            var coordinates = Rows()[1];
            Assert.Multiple(() =>
            {
                Assert.That(AutomationProperties.GetName(add), Is.EqualTo(GraphicsStrings.Puppet_FinishPlacement));
                Assert.That(placementHint.IsVisible, Is.True);
                Assert.That(editor.Player.SelectedPuppetPin.Value, Is.SameAs(moving));
                Assert.That(Rows().Select(row => GripNumber(row).Text), Is.EqualTo(new[] { "1", "2" }));
                Assert.That(Rows().Select(row => row.EditorStyle), Is.All.EqualTo(PropertyEditorStyle.ListItem));
                Assert.That(Rows().SelectMany(row => row.GetVisualDescendants().OfType<Button>())
                    .Any(button => button.Name == "PART_DeleteButton" && button.IsEffectivelyVisible), Is.False);
                Assert.That(coordinates.CornerRadius.TopLeft, Is.GreaterThan(0));
                Assert.That(GripNumber(coordinates).FontWeight, Is.EqualTo(Avalonia.Media.FontWeight.SemiBold));
                Assert.That(remove.IsEnabled, Is.True);
                Assert.That(NavigationButton(coordinates, "PART_LeftButton").IsEffectivelyVisible, Is.False);
                Assert.That(NavigationButton(coordinates, "PART_RightButton").IsEffectivelyVisible, Is.False);
                Assert.That(coordinates.MenuContent, Is.InstanceOf<PropertyEditorMenu>());
                Assert.That(coordinates.ReorderHandle, Is.Not.Null);
                Assert.That(coordinates.NumberFormat, Is.EqualTo("0.####"));
                Assert.That(coordinates.LargeChange, Is.EqualTo(0.01f));
                Assert.That(coordinates.SmallChange, Is.EqualTo(0.001f));
            });
            var xField = coordinates.GetVisualDescendants().OfType<TextBox>()
                .Single(box => box.Name == "PART_InnerFirstTextBox");
            var yField = coordinates.GetVisualDescendants().OfType<TextBox>()
                .Single(box => box.Name == "PART_InnerSecondTextBox");
            Assert.That(xField.TranslatePoint(default, coordinates)!.Value.Y,
                Is.EqualTo(yField.TranslatePoint(default, coordinates)!.Value.Y).Within(0.5));

            window.KeyPress(Key.Escape, RawInputModifiers.None, PhysicalKey.Escape, null);
            await HeadlessTestHelpers.WaitUntilAsync(() => PlacementEnded(add));
            Assert.That(effect.Pins, Has.Count.EqualTo(2));
            using (var displayed = await ReadPreviewFrame())
                Assert.That(AlphaAtFrame(displayed.Value, firstPinFrame), Is.GreaterThan(200),
                    "the preview stays at the Puppet stage while existing pins can be dragged");
            Assert.That(player.transformHandlesOverlay.HitTestEditingHandle(firstPinImage)?.Handle.Id,
                Is.EqualTo(fixedPin.Id.Value.ToString()), "the marker sits on the same independently positioned click point");

            TextBlock firstNumber = GripNumber(Rows()[0]);
            Assert.That(firstNumber.IsVisible, Is.True);
            HeadlessTestHelpers.Click(firstNumber);
            await HeadlessTestHelpers.WaitUntilAsync(() => ReferenceEquals(editor.Player.SelectedPuppetPin.Value, fixedPin));
            Assert.That(RowIsSelected(0), Is.True);
            Point fixedPosition = fixedPin.Position.Value;
            var fixedX = Rows()[0].GetVisualDescendants().OfType<TextBox>()
                .Single(box => box.Name == "PART_InnerFirstTextBox");
            int beforeCoordinateEdit = editor.HistoryManager.UndoCount;
            fixedX.Focus();
            fixedX.SelectAll();
            window.KeyTextInput(0.25f.ToString(CultureInfo.CurrentCulture));
            window.KeyPress(Key.Tab, RawInputModifiers.None, PhysicalKey.Tab, null);
            await HeadlessTestHelpers.WaitUntilAsync(() => editor.HistoryManager.UndoCount == beforeCoordinateEdit + 1,
                message: "Editing a coordinate commits one history entry when leaving the field.");
            Assert.That(fixedPin.Position.Value.X, Is.EqualTo(0.25f));
            editor.HistoryManager.Undo();
            Assert.That(fixedPin.Position.Value, Is.EqualTo(fixedPosition));
            await HeadlessTestHelpers.WaitUntilAsync(() => Rows().FirstOrDefault()?.FirstValue == fixedPosition.X);
            Point original = moving.Position.Value;
            var animation = new KeyFrameAnimation<Point>
            {
                KeyFrames =
                {
                    new KeyFrame<Point> { Value = { Value = original } },
                    new KeyFrame<Point> { KeyTime = { Value = MediaTime.FromSeconds(1) }, Value = { Value = original } }
                }
            };
            moving.Position.SetKeyFrameAnimation(animation);
            editor.HistoryManager.Commit("Animate test pin");
            await Render();

            IEditorClock clock = editor.GetRequiredService<IEditorClock>();
            Button previousKey = NavigationButton(Rows()[1], "PART_LeftButton");
            Button nextKey = NavigationButton(Rows()[1], "PART_RightButton");
            Assert.Multiple(() =>
            {
                Assert.That(previousKey.IsEffectivelyVisible, Is.True);
                Assert.That(nextKey.IsEffectivelyVisible, Is.True);
                Assert.That(previousKey.IsEnabled, Is.False);
