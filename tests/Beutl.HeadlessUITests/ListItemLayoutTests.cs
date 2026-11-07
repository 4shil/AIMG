using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Headless.NUnit;
using Avalonia.Input;
using Avalonia.VisualTree;
using Beutl.Api.Services;
using Beutl.Collections;
using Beutl.Controls;
using Beutl.Controls.PropertyEditors;
using Beutl.Editor;
using Beutl.Editor.Components.PropertyEditors.Services;
using Beutl.Editor.Components.PropertyEditors.ViewModels;
using Beutl.Editor.Components.PropertyEditors.Views;
using Beutl.Editor.Services;
using Beutl.Engine;
using Beutl.Extensibility;
using Beutl.Graphics.Effects;
using Beutl.Graphics.Shapes;
using Beutl.Graphics.Transformation;
using Beutl.Language;
using Beutl.Media;
using Beutl.NodeGraph;
using Beutl.NodeGraph.Nodes;
using Beutl.PropertyAdapters;
using Beutl.Testing.Headless;
using FluentAvalonia.UI.Controls;
using static Beutl.HeadlessUITests.PropertyEditorTestHost;
using PointRow = Beutl.Editor.Components.PropertyEditors.ViewModels.CombinedEditorViewModel<float, Beutl.Graphics.Point, (float, float)>;
using TextBlock = Avalonia.Controls.TextBlock;

namespace Beutl.HeadlessUITests;

[TestFixture]
public sealed class ListItemLayoutTests
{
    // From the item's left edge.
    private const double GripCenter = 20;
    private const double NameStart = 40;

    [AvaloniaTest]
    public async Task An_items_rows_start_under_its_name_and_its_line_runs_under_its_grip()
    {
        var blur = new Blur();
        var group = new FilterEffectGroup { Children = { blur } };
        using var history = new HistoryScope(group);
        using var list = CreateList(new EnginePropertyAdapter<ICoreList<FilterEffect>>(group.Children, group), history);
        var window = new Window { Content = new ListEditor { DataContext = list }, Width = 480, Height = 600 };
        try
        {
            window.Show();
            await Settle();
            AssertLinesUp(await Expand(window, blur), window, itemLeft: 0);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaTest]
    public async Task An_items_line_meets_its_grip_and_the_grip_of_the_next_item_alike()
    {
        var first = new Blur();
        var second = new Blur();
        var group = new FilterEffectGroup { Children = { first, second } };
        using var history = new HistoryScope(group);
        using var list = CreateList(new EnginePropertyAdapter<ICoreList<FilterEffect>>(group.Children, group), history);
        var window = new Window { Content = new ListEditor { DataContext = list }, Width = 480, Height = 600 };
        try
        {
            window.Show();
            await Settle();
            FilterEffectListItemEditor item = await Expand(window, first);
            FilterEffectListItemEditor next = window.GetVisualDescendants().OfType<FilterEffectListItemEditor>()
                .Single(i => i != item);

            TreeLineDecorator line = Line(item);
            Assert.That(line.Bounds.Height, Is.GreaterThan(0));
            Assert.That(Top(line, window), Is.EqualTo(Top(Grip(item), window) + Grip(item).Bounds.Height));
            Assert.That(Top(line, window) + line.Bounds.Height, Is.EqualTo(Top(Grip(next), window)));
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaTest]
    public async Task An_item_of_a_nested_group_starts_its_grip_under_the_name_of_the_group()
    {
        var blur = new Blur();
        var inner = new FilterEffectGroup { Children = { blur } };
        var group = new FilterEffectGroup { Children = { inner } };
        using var history = new HistoryScope(group);
        using var list = CreateList(new EnginePropertyAdapter<ICoreList<FilterEffect>>(group.Children, group), history);
        var window = new Window { Content = new ListEditor { DataContext = list }, Width = 480, Height = 600 };
        try
        {
            window.Show();
            await Settle();
            FilterEffectListItemEditor outerItem = await Expand(window, inner);
            FilterEffectListItemEditor innerItem = await Expand(window, blur);

            Assert.That(Left(Grip(innerItem), window), Is.EqualTo(Left(Title(outerItem), window)));
            AssertLinesUp(innerItem, window, itemLeft: NameStart - 8);
            Assert.That(Left(Line(outerItem), window) + LineInset, Is.EqualTo(GripCenter));
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaTest]
    public async Task A_presenter_item_keeps_the_grip_and_the_delete_button_of_the_other_items()
    {
        var group = new FilterEffectGroup { Children = { new Blur(), new FilterEffectPresenter() } };
        using var history = new HistoryScope(group);
        using var list = CreateList(new EnginePropertyAdapter<ICoreList<FilterEffect>>(group.Children, group), history);
        var window = new Window { Content = new ListEditor { DataContext = list }, Width = 480, Height = 600 };
        try
        {
            window.Show();
            await Settle();
            FilterEffectListItemEditor[] items = window.GetVisualDescendants().OfType<FilterEffectListItemEditor>().ToArray();
            FilterEffectListItemEditor effect = items.Single(i => i.ReorderHandle is ToggleButton);
            FilterEffectListItemEditor presenter = items.Single(i => i != effect);
            ReferenceEditor reference = presenter.GetVisualDescendants().OfType<ReferenceEditor>().Single();

            Assert.That(Center(reference.ReorderHandle!, window), Is.EqualTo(GripCenter));
            Assert.That(Right(DeleteButton(presenter), window), Is.EqualTo(Right(DeleteButton(effect), window)));
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaTest]
    public void The_host_of_an_editor_without_a_list_item_style_lines_up_with_the_other_items()
    {
        var child = new Border { Height = 40 };
        var host = new ListItemEditorHost();
        host.SetChild(child);
        var window = new Window { Content = host, Width = 480, Height = 600 };
        try
        {
            window.Show();
            HeadlessTestHelpers.Render(3);

            Assert.That(Center(host.ReorderHandle!, window), Is.EqualTo(GripCenter));
            Assert.That(Left(host.GetVisualDescendants().OfType<TextBlock>().First(), window), Is.EqualTo(NameStart));
            Assert.That(Left(child, window), Is.EqualTo(NameStart - 8));
            Assert.That(Left(host.GetVisualDescendants().OfType<TreeLineDecorator>().Single(), window) + LineInset, Is.EqualTo(GripCenter));
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaTest]
    [TestCase(true)]
    [TestCase(false)]
    public async Task Only_an_effect_that_is_not_a_group_has_a_line_beside_its_content(bool isGroup)
    {
        var shape = new RectShape { FilterEffect = { Value = isGroup ? new FilterEffectGroup { Children = { new Blur() } } : new Blur() } };
        using var history = new HistoryScope(shape);
        using var viewModel = new FilterEffectEditorViewModel(new EnginePropertyAdapter<FilterEffect?>(shape.FilterEffect, shape));
        viewModel.Accept(Services(history));
        viewModel.IsExpanded.Value = true;
        var window = new Window { Content = new FilterEffectEditor { DataContext = viewModel }, Width = 480, Height = 600 };
        try
        {
            window.Show();
            await Settle();

            TreeLineDecorator line = window.GetVisualDescendants().OfType<EffectEditorContent>().Single()
                .GetVisualDescendants().OfType<TreeLineDecorator>().First();
            Assert.That(line.IsVisible, Is.EqualTo(!isGroup));
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaTest]
    public async Task The_figures_of_a_geometry_are_not_beside_the_line_of_its_own_properties()
    {
        var geometry = new PathGeometry();
        geometry.Figures.Add(new PathFigure());
        var shape = new GeometryShape { Data = { Value = geometry } };
        using var history = new HistoryScope(shape);
        using var viewModel = new GeometryEditorViewModel(new EnginePropertyAdapter<Geometry?>(shape.Data, shape));
        viewModel.Accept(Services(history));
        viewModel.IsExpanded.Value = true;
        var window = new Window { Content = new GeometryEditor { DataContext = viewModel }, Width = 480, Height = 600 };
        try
        {
            window.Show();
            await Settle();

            PathFigureListItemEditor figure = window.GetVisualDescendants().OfType<PathFigureListItemEditor>().Single();
            Assert.That(figure.GetVisualAncestors().OfType<TreeLineDecorator>(), Is.Empty);
            Assert.That(Center(Grip((ToggleButton)figure.ReorderHandle!), window), Is.EqualTo(GripCenter));
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaTest]
    [TestCase(640)]
    [TestCase(300)]
    public async Task An_open_transform_shows_its_first_property_in_place_of_its_name(int width)
    {
        var move = new TranslateTransform();
        var scale = new ScaleTransform();
        var group = new TransformGroup { Children = { move, scale } };
        using var history = new HistoryScope(group);
        using var list = CreateList(new EnginePropertyAdapter<ICoreList<Transform>>(group.Children, group), history);
        var window = new Window { Content = new ListEditor { DataContext = list }, Width = width, Height = 600 };
        try
        {
            window.Show();
            await Settle();

            foreach (Transform transform in new Transform[] { move, scale })
            {
                TransformListItemEditor item = Item(window, transform);
                ContentPresenter grip = Grip((ToggleButton)item.ReorderHandle!);
                TextBlock label = Labels(item).First();
                Assert.That(item.FindControl<ToggleButton>("reorderHandle")!.IsEffectivelyVisible, Is.False);
                Assert.That(Center(grip, window), Is.EqualTo(GripCenter));
                Assert.That(Left(label, window), Is.EqualTo(NameStart));
                // A row that stacks its label over its value has the icon beside the label, cut off by nothing above: the
                // rows move down for the icon instead.
                Assert.That(Middle(grip, window), Is.EqualTo(Middle(label, window)).Within(1));
                Assert.That(Top(grip, window), Is.GreaterThanOrEqualTo(Top(item, window)));
                Assert.That(AutomationProperties.GetName((ToggleButton)item.ReorderHandle!),
                    Is.EqualTo(((TransformEditorViewModel)item.DataContext!).TransformName.Value).And.Not.Empty);
            }
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaTest]
    public async Task A_transforms_line_runs_from_under_its_icon_to_its_last_row_and_a_single_row_has_none()
    {
        var move = new TranslateTransform();
        var scale = new ScaleTransform();
        var group = new TransformGroup { Children = { move, scale } };
        using var history = new HistoryScope(group);
        using var list = CreateList(new EnginePropertyAdapter<ICoreList<Transform>>(group.Children, group), history);
        var window = new Window { Content = new ListEditor { DataContext = list }, Width = 640, Height = 600 };
        try
        {
            window.Show();
            await Settle();

            Assert.That(Line(Item(window, move)).Bounds.Height, Is.Zero);

            TransformListItemEditor item = Item(window, scale);
            TreeLineDecorator line = Line(item);
            ContentPresenter grip = Grip((ToggleButton)item.ReorderHandle!);
            Panel content = item.FindControl<Panel>("content")!;
            Assert.That(Left(line, window) + LineInset, Is.EqualTo(GripCenter));
            Assert.That(Top(line, window), Is.EqualTo(Top(grip, window) + grip.Bounds.Height));
            Assert.That(Top(line, window) + line.Bounds.Height, Is.EqualTo(Top(content, window) + content.Bounds.Height));
            Assert.That(line.LineBrush, Is.Not.Null);
        }
        finally
        {
            window.Close();
        }
    }

    // Apart, the X and the Y of a pair take a row each in one item of the rows.
    [AvaloniaTest]
    public async Task A_transforms_line_runs_to_the_second_row_of_a_pair_shown_apart()
    {
        var move = new TranslateTransform();
        var group = new TransformGroup { Children = { move } };
        using var history = new HistoryScope(group);
        using var list = CreateList(new EnginePropertyAdapter<ICoreList<Transform>>(group.Children, group), history);
        var window = new Window { Content = new ListEditor { DataContext = list }, Width = 640, Height = 600 };
        try
        {
            window.Show();
            await Settle();
            TransformListItemEditor item = Item(window, move);
            PointRow pair = ((TransformEditorViewModel)item.DataContext!).Properties.Value!
                .Properties.OfType<PointRow>().Single();
            pair.SeparateComponents();
            await Settle();

            TextBlock[] labels = Labels(item).ToArray();
            Assert.That(labels.Select(l => l.Text), Is.EqualTo(new[] { "X", "Y" }));
            ContentPresenter grip = Grip((ToggleButton)item.ReorderHandle!);
            TreeLineDecorator line = Line(item);
            Panel content = item.FindControl<Panel>("content")!;
            Assert.That(Middle(grip, window), Is.EqualTo(Middle(labels[0], window)).Within(2));
            Assert.That(Top(line, window), Is.EqualTo(Top(grip, window) + grip.Bounds.Height));
            Assert.That(Top(line, window) + line.Bounds.Height, Is.EqualTo(Top(content, window) + content.Bounds.Height));

            pair.UnseparateComponents();
            await Settle();
            Assert.That(Line(item).Bounds.Height, Is.Zero);
        }
        finally
        {
            window.Close();
        }
    }

    // Too narrow for the boxes of a pair beside its label, the row stacks them under it.
    [AvaloniaTest]
    public async Task A_transforms_line_runs_beside_the_value_its_only_row_stacks_under_its_label()
    {
        var move = new TranslateTransform();
        var group = new TransformGroup { Children = { move } };
        using var history = new HistoryScope(group);
        using var list = CreateList(new EnginePropertyAdapter<ICoreList<Transform>>(group.Children, group), history);
        var window = new Window { Content = new ListEditor { DataContext = list }, Width = 300, Height = 600 };
        try
        {
            window.Show();
            await Settle();
            TransformListItemEditor item = Item(window, move);
            TextBlock label = Labels(item).Single();
            Border box = item.GetVisualDescendants().OfType<Border>()
                .First(b => b.Name == "PART_BackgroundBorder" && b.IsEffectivelyVisible);
            Assert.That(Top(box, window), Is.GreaterThanOrEqualTo(Top(label, window) + label.Bounds.Height));

            ContentPresenter grip = Grip((ToggleButton)item.ReorderHandle!);
            TreeLineDecorator line = Line(item);
            Panel content = item.FindControl<Panel>("content")!;
            Assert.That(Middle(grip, window), Is.EqualTo(Middle(label, window)).Within(1));
            Assert.That(Top(line, window), Is.EqualTo(Top(grip, window) + grip.Bounds.Height));
            Assert.That(Top(line, window) + line.Bounds.Height, Is.EqualTo(Top(content, window) + content.Bounds.Height));
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaTest]
    public async Task Clicking_the_icon_of_a_transform_closes_it_to_a_row_with_its_name_and_back()
    {
        var scale = new ScaleTransform();
        var group = new TransformGroup { Children = { scale } };
        using var history = new HistoryScope(group);
        using var list = CreateList(new EnginePropertyAdapter<ICoreList<Transform>>(group.Children, group), history);
        var window = new Window { Content = new ListEditor { DataContext = list }, Width = 640, Height = 600 };
        try
        {
            window.Show();
            await Settle();
            TransformListItemEditor item = Item(window, scale);
            var icon = (ToggleButton)item.ReorderHandle!;
            ToggleButton nameRow = item.FindControl<ToggleButton>("reorderHandle")!;
            Panel content = item.FindControl<Panel>("content")!;
