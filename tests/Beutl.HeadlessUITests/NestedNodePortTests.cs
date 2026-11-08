using System.Collections.Specialized;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.PanAndZoom;
using Avalonia.Headless;
using Avalonia.Headless.NUnit;
using Avalonia.Input;
using Avalonia.Styling;
using Avalonia.VisualTree;
using Beutl.Animation;
using Beutl.Composition;
using Beutl.Controls.PropertyEditors;
using Beutl.Editor.Components.NodeGraphTab.ViewModels;
using Beutl.Editor.Components.NodeGraphTab.Views;
using Beutl.Editor.Components.PropertyEditors.ViewModels;
using Beutl.Editor.Components.PropertyEditors.Views;
using Beutl.Editor.PropertyEditors;
using Beutl.Engine;
using Beutl.Engine.Expressions;
using Beutl.Extensibility;
using Beutl.Graphics.Transformation;
using Beutl.Media;
using Beutl.NodeGraph;
using Beutl.NodeGraph.Composition;
using Beutl.NodeGraph.Nodes;
using Beutl.NodeGraph.Nodes.Group;
using Beutl.PropertyAdapters;
using Beutl.Serialization;
using Beutl.Testing.Headless;
using Beutl.ViewModels;
using FluentAvalonia.UI.Controls;
using PointRow = Beutl.Editor.Components.PropertyEditors.ViewModels.CombinedEditorViewModel<float, Beutl.Graphics.Point, (float, float)>;

namespace Beutl.HeadlessUITests;

[TestFixture]
public class NestedNodePortTests
{
    [AvaloniaTest]
    [TestCase(false)]
    [TestCase(true)]
    public async Task SharedPropertiesRefreshPortAvailabilityAcrossNodes(bool grouped)
    {
        (_, _, EditViewModel editor) = await TestShell.OpenNewSceneAsync("nested-ports");
        var graph = new GraphModel();
        var group = new GroupNode { Position = { Value = (30, 750) } };
        if (grouped) graph.Nodes.Add(group);
        GraphModel secondGraph = grouped ? group.Group.Value : graph;
        var first = new GeometryShapeNode { Position = { Value = (30, 140) } };
        var second = new GeometryShapeNode { Position = { Value = (grouped ? 30 : 340, 140) } };
        var brush = new SolidColorBrush();
        first.Fill.Property!.SetValue(brush);
        second.Fill.Property!.SetValue(brush);
        graph.Nodes.Add(first);
        secondGraph.Nodes.Add(second);
        IOutputPort AddSource(GraphModel target)
        {
            var source = new LayerInputNode { Position = { Value = (30, 0) } };
            var port = new LayerInputNode.LayerInputPort<Color>();
            port.SetupProperty("Color");
            port.Property!.SetValue(Colors.Red);
            source.Items.Add(port);
            target.Nodes.Add(source);
            return port;
        }
        var output = AddSource(graph);
        var secondOutput = grouped ? AddSource(secondGraph) : output;
        using var vm = new NodeGraphViewModel(graph, editor);
        using var innerVm = grouped ? new NodeGraphViewModel(secondGraph, editor) : null;
        var firstVm = vm.Nodes.Single(n => n.GraphNode == first);
        var secondVm = (innerVm ?? vm).Nodes.Single(n => n.GraphNode == second);
        var firstMember = firstVm.NestedItems.Single(p => ReferenceEquals(p.Model!.Property!.GetEngineProperty(), brush.Color));
        var secondMember = secondVm.NestedItems.Single(p => ReferenceEquals(p.Model!.Property!.GetEngineProperty(), brush.Color));
        var view = new NodeGraphView { DataContext = vm };
        var innerView = grouped ? new NodeGraphView { DataContext = innerVm } : null;
        var content = new Grid { ColumnDefinitions = new ColumnDefinitions(grouped ? "*,*" : "*") };
        content.Children.Add(view);
        if (innerView != null)
        {
            Grid.SetColumn(innerView, 1);
            content.Children.Add(innerView);
        }
        var window = new Window
        {
            Content = content,
            Width = 640,
            Height = 650,
            RequestedThemeVariant = ThemeVariant.Dark
        };
        try
        {
            window.Show();
            ((BrushEditorViewModel)firstVm.Items.Single(p => p.Model == first.Fill).PropertyEditorContext!).IsExpanded.Value = true;
            ((BrushEditorViewModel)secondVm.Items.Single(p => p.Model == second.Fill).PropertyEditorContext!).IsExpanded.Value = true;
            await FinishTransition();
            var secondPoint = (innerView ?? view).GetVisualDescendants().OfType<NodePortPoint>()
                .Single(p => ReferenceEquals(p.DataContext, secondMember));
            Assert.That(secondPoint.IsEnabled, Is.True);

            var connection = graph.Connect(firstMember.Model!, output);
            HeadlessTestHelpers.Render(3);
            Assert.That(secondMember.CanConnect.Value, Is.False);
            Assert.That(secondPoint.IsEnabled, Is.False);
            Assert.That(firstMember.CanConnect.Value, Is.True);

            if (grouped)
            {
                graph.Nodes.Remove(group);
                HeadlessTestHelpers.Render(3);
                Assert.That(secondPoint.IsEnabled, Is.True);
                graph.Nodes.Add(group);
                HeadlessTestHelpers.Render(3);
                Assert.That(secondPoint.IsEnabled, Is.False);
            }

            first.Fill.Property!.SetValue(new SolidColorBrush());
            HeadlessTestHelpers.Render(3);
            Assert.That(secondPoint.IsEnabled, Is.True);
            first.Fill.Property.SetValue(brush);
            HeadlessTestHelpers.Render(3);
            Assert.That(secondPoint.IsEnabled, Is.False);
            graph.Disconnect(connection);
            HeadlessTestHelpers.Render(3);
            Assert.That(secondPoint.IsEnabled, Is.True);

            secondGraph.Connect(secondMember.Model!, secondOutput);
            HeadlessTestHelpers.Render(3);
            Assert.That(firstMember.CanConnect.Value, Is.False);
            Assert.That(secondMember.CanConnect.Value, Is.True);
        }
        finally
        {
            if (innerView != null) innerView.DataContext = null;
            view.DataContext = null;
            window.Close();
        }
    }

    [AvaloniaTest]
    [TestCase(false, false)]
    [TestCase(false, true)]
    [TestCase(true, false)]
    [TestCase(true, true)]
    public async Task InvalidConnectedPortsAllowDisconnectionButCannotStartNewConnections(bool expression, bool contextMenu)
    {
        (_, _, EditViewModel editor) = await TestShell.OpenNewSceneAsync("nested-ports");
        var graph = new GraphModel();
        var node = new GeometryShapeNode { Position = { Value = (70, 140) } };
        var pen = new Pen();
        var brush = new SolidColorBrush();
        pen.Brush.Value = brush;
        node.Pen.Property!.SetValue(pen);
        graph.Nodes.Add(node);
        var source = new LayerInputNode { Position = { Value = (10, 0) } };
        var output = new LayerInputNode.LayerInputPort<float>();
        output.SetupProperty("Opacity");
        var otherOutput = new LayerInputNode.LayerInputPort<float>();
        otherOutput.SetupProperty("Other opacity");
        source.Items.Add(output);
        source.Items.Add(otherOutput);
        graph.Nodes.Add(source);
        var input = node.NestedInputPorts.Single(p => ReferenceEquals(p.Property!.GetEngineProperty(), brush.Opacity));
        var connection = graph.Connect(input, output);
        using var vm = new NodeGraphViewModel(graph, editor);
        var view = new NodeGraphView { DataContext = vm };
        var window = new Window
        {
            Content = view,
            Width = 320,
            Height = 900,
            RequestedThemeVariant = contextMenu ? ThemeVariant.Light : ThemeVariant.Dark
        };
        try
        {
            window.Show();
            var nodeVm = vm.Nodes.Single(n => n.GraphNode == node);
            var penVm = (PenEditorViewModel)nodeVm.Items.Single(p => p.Model == node.Pen).PropertyEditorContext!;
            penVm.IsExpanded.Value = true;
            penVm.MajorProperties.OfType<BrushEditorViewModel>().Single().IsExpanded.Value = true;
            await FinishTransition();
            var row = FindPortView(view, brush.Opacity);
            var member = (InputPortViewModel)row.DataContext!;
            var point = FindPortPoint(view, row);
            Assert.That(point.IsEnabled, Is.True);

            var root = (NodePropertyAdapter<Pen?>)node.Pen.Property;
            if (expression)
                pen.Brush.Expression = Expression.CreateReference<Brush>(Guid.NewGuid());
            else
                root.Animation = new KeyFrameAnimation<Pen?>();
            using (var snapshot = new GraphSnapshot())
                snapshot.Build(graph, new CompositionContext(MediaTime.Zero) { Fonts = TestShell.FontManager });
            HeadlessTestHelpers.Render(3);
            Assert.That(connection.Status.Value, Is.EqualTo(ConnectionStatus.Error));
            Assert.That(member.CanConnect.Value, Is.False);
            Assert.That(point.IsEnabled, Is.True, "An invalid existing connection must remain disconnectable.");
            Point position = point.TranslatePoint(new Point(5, 5), window)!.Value;
            Assert.That(window.InputHitTest(position), Is.SameAs(point));

            window.MouseMove(position);
            window.MouseDown(position, MouseButton.Left);
            Assert.That(view.GetVisualDescendants().OfType<ConnectionLine>().Count(), Is.EqualTo(1),
                "An invalid input must not start a temporary connection line.");
            window.MouseUp(position, MouseButton.Left);

            var otherPoint = view.GetVisualDescendants().OfType<NodePortPoint>()
                .Single(p => p.DataContext is NodePortViewModel m && m.Model == otherOutput);
            Point from = otherPoint.TranslatePoint(new Point(5, 5), window)!.Value;
            Assert.That(window.InputHitTest(from), Is.SameAs(otherPoint));
            window.MouseMove(from);
            window.MouseDown(from, MouseButton.Left);
            Assert.That(view.GetVisualDescendants().OfType<ConnectionLine>().Count(), Is.EqualTo(2));
            window.MouseMove(position, RawInputModifiers.LeftMouseButton);
            window.MouseUp(position, MouseButton.Left);
            Assert.That(graph.AllConnections, Is.EqualTo(new[] { connection }),
                "Dropping another output on an invalid input must preserve its existing connection.");
            Assert.That(view.GetVisualDescendants().OfType<ConnectionLine>().Count(), Is.EqualTo(1));

            if (contextMenu)
            {
                window.MouseDown(position, MouseButton.Right);
                window.MouseUp(position, MouseButton.Right);
                HeadlessTestHelpers.Render(3);
                FAMenuFlyout menu = (FAMenuFlyout)point.ContextFlyout!;
                Assert.That(menu.IsOpen, Is.True);
                FAMenuFlyoutItem disconnect = menu.Items.OfType<FAMenuFlyoutItem>().Single();
                HeadlessTestHelpers.Click(disconnect, move: true);
                menu.Hide();
            }
            else
            {
                for (int i = 0; i < 2; i++)
                {
                    window.MouseDown(position, MouseButton.Left);
                    window.MouseUp(position, MouseButton.Left);
                }
            }
            HeadlessTestHelpers.Render(3);
            Assert.That(graph.AllConnections, Is.Empty);
            Assert.That(member.IsConnected.Value, Is.False);
            Assert.That(point.IsEnabled, Is.False, "The now-unconnected invalid input must reject new connections.");
            pen.Brush.Expression = null;
            root.Animation = null;
            HeadlessTestHelpers.Render(3);
            Assert.That(point.IsEnabled, Is.True);
        }
        finally
        {
            view.DataContext = null;
            window.Close();
        }
    }

    [AvaloniaTest]
    public async Task AliasedBrushEditorsUseTheirOwnRootAndPropertyPaths()
    {
        (_, _, EditViewModel editor) = await TestShell.OpenNewSceneAsync("nested-ports");
        var graph = new GraphModel();
        var node = new GeometryShapeNode { Position = { Value = (70, 140) } };
        var shared = new SolidColorBrush();
        var pen = new Pen();
        pen.Brush.Value = shared;
        node.Fill.Property!.SetValue(shared);
        node.Pen.Property!.SetValue(pen);
        graph.Nodes.Add(node);
        var source = new LayerInputNode();
        var brushOutput = new LayerInputNode.LayerInputPort<Brush?>();
        brushOutput.SetupProperty("Brush");
        brushOutput.Property!.SetValue(new SolidColorBrush(Colors.Blue));
        var colorOutput = new LayerInputNode.LayerInputPort<Color>();
        colorOutput.SetupProperty("Color");
        colorOutput.Property!.SetValue(Colors.Red);
        source.Items.Add(brushOutput);
        source.Items.Add(colorOutput);
        graph.Nodes.Add(source);
        using var vm = new NodeGraphViewModel(graph, editor);
        var nodeVm = vm.Nodes.Single(n => n.GraphNode == node);
        var fillVm = (BrushEditorViewModel)nodeVm.Items.Single(p => p.Model == node.Fill).PropertyEditorContext!;
        var penVm = (PenEditorViewModel)nodeVm.Items.Single(p => p.Model == node.Pen).PropertyEditorContext!;
        var view = new NodeGraphView { DataContext = vm };
        var window = new Window
        {
            Content = view,
            Width = 640,
            Height = 900,
            RequestedThemeVariant = ThemeVariant.Dark
        };
        try
        {
            window.Show();
            fillVm.IsExpanded.Value = true;
            penVm.IsExpanded.Value = true;
            var penBrushVm = penVm.MajorProperties.OfType<BrushEditorViewModel>().Single();
            penBrushVm.IsExpanded.Value = true;
            await FinishTransition();
            NodePortView Row(BrushEditorViewModel brush)
            {
                var context = brush.ChildContext.Value!.Properties.OfType<PropertyEditorViewModel>()
                    .Single(p => ReferenceEquals(p.PropertyAdapter.GetEngineProperty(), shared.Color));
                return view.GetVisualDescendants().OfType<NodePortView>()
                    .Single(row => ReferenceEquals(row.ProvidedEditor?.DataContext, context));
            }
            var fillRow = Row(fillVm);
            var penRow = Row(penBrushVm);
            var fillPort = (INestedInputPort)((InputPortViewModel)fillRow.DataContext!).Model!;
            var penPort = (INestedInputPort)((InputPortViewModel)penRow.DataContext!).Model!;
            Assert.That(fillPort.RootMember.Id, Is.EqualTo(node.Fill.Id.Value));
            Assert.That(fillPort.PropertyPath, Is.EqualTo(new[] { "p:Color" }));
            Assert.That(penPort.RootMember.Id, Is.EqualTo(node.Pen.Id.Value));
            Assert.That(penPort.PropertyPath, Is.EqualTo(new[] { "p:Brush", "p:Color" }));
            Assert.That(penRow.DataContext, Is.Not.SameAs(fillRow.DataContext));

            var parentConnection = graph.Connect(node.Fill, brushOutput);
            HeadlessTestHelpers.Render(3);
            Assert.That(((InputPortViewModel)fillRow.DataContext!).CanConnect.Value, Is.False);
            Assert.That(((InputPortViewModel)penRow.DataContext!).CanConnect.Value, Is.True);
            var colorConnection = graph.Connect(penPort, colorOutput);
            HeadlessTestHelpers.Render(3);
            var link = vm.AllConnections.Single(c => c.Connection == colorConnection);
            Assert.That(link.InputPortVM.Value, Is.SameAs(penRow.DataContext));
            Assert.That(link.InputPortPosition.Value, Is.EqualTo(penRow.GetPortPosition()!.Value + nodeVm.Position.Value));

            graph.Disconnect(colorConnection);
            graph.Disconnect(parentConnection);
            await FinishTransition();
            Assert.That(Row(fillVm).DataContext, Is.SameAs(fillRow.DataContext));
            Assert.That(Row(penBrushVm).DataContext, Is.SameAs(penRow.DataContext));
        }
        finally
        {
            view.DataContext = null;
            window.Close();
        }
    }

    [AvaloniaTest]
    public async Task AliasedEditorsWithinOneRootTrackPropertyPathsAndListItemIdentity()
    {
        (_, _, EditViewModel editor) = await TestShell.OpenNewSceneAsync("nested-ports");
        var shared = new SolidColorBrush();
        var first = new AliasedBrushPair();
        var second = new AliasedBrushPair();
        first.Primary.Value = first.Secondary.Value = shared;
        second.Primary.Value = second.Secondary.Value = shared;
        var node = new FactoryNode<AliasedBrushList>();
        node.Object.Value.Items.AddRange([first, second]);
        var graph = new GraphModel();
        graph.Nodes.Add(node);
        using var vm = new NodeGraphViewModel(graph, editor);
        var nodeVm = vm.Nodes.Single();
        var list = (ListEditorViewModel<AliasedBrushPair?>)nodeVm.Items
            .Single(p => p.Model!.Name.Value == "Items").PropertyEditorContext!;
        Guid rootId = node.Items.Single(p => p.Name.Value == "Items").Id.Value;
        var view = new NodeGraphView { DataContext = vm };
        var window = new Window { Content = view, Width = 640, Height = 1000 };
        try
        {
            window.Show();
            list.IsExpanded.Value = true;
            await FinishTransition();
            async Task<INestedInputPort[]> ReadPorts()
            {
                var expected = new List<(PropertyEditorViewModel Color, string[] Path)>();
                foreach (var item in list.Items)
                {
                    var obj = (ICoreObjectEditorViewModel)item.Context!;
                    obj.IsExpanded.Value = true;
                    var pair = (AliasedBrushPair)obj.Value.Value!;
                    foreach (var brush in obj.Properties.Value!.Properties.OfType<BrushEditorViewModel>())
                    {
                        brush.IsExpanded.Value = true;
                        var color = brush.ChildContext.Value!.Properties.OfType<PropertyEditorViewModel>()
                            .Single(p => ReferenceEquals(p.PropertyAdapter.GetEngineProperty(), shared.Color));
                        expected.Add((color, ["i:" + pair.Id.Value, "p:" + brush.PropertyAdapter.GetEngineProperty()!.Name, "p:Color"]));
                    }
                }
                await FinishTransition();
                var result = new List<INestedInputPort>();
                foreach (var (context, path) in expected)
                {
                    var row = view.GetVisualDescendants().OfType<NodePortView>()
                        .Single(row => ReferenceEquals(row.ProvidedEditor?.DataContext, context));
                    var port = (INestedInputPort)((InputPortViewModel)row.DataContext!).Model!;
                    Assert.That(port.RootMember.Id, Is.EqualTo(rootId));
                    Assert.That(port.PropertyPath, Is.EqualTo(path));
                    result.Add(port);
                }
                Assert.That(result, Has.Count.EqualTo(4));
                Assert.That(result.Select(p => p.Id.Value), Is.Unique);
                return result.ToArray();
            }
            var initial = await ReadPorts();
            node.Object.Value.Items.Move(0, 1);
            Assert.That(await ReadPorts(), Is.EquivalentTo(initial));

            var replacement = new AliasedBrushPair();
            replacement.Primary.Value = replacement.Secondary.Value = shared;
            node.Object.Value.Items[1] = replacement;
            var replaced = await ReadPorts();
            Assert.That(replaced.Count(p => initial.Contains(p)), Is.EqualTo(2));
            Assert.That(replaced.Any(p => p.PropertyPath.Contains("i:" + first.Id.Value)), Is.False);
        }
        finally
        {
            view.DataContext = null;
            window.Close();
        }
    }

    [AvaloniaTest]
    public async Task PropertiesThatShareARowInThePanelKeepARowAndAPortEachInANode()
    {
        (_, _, EditViewModel editor) = await TestShell.OpenNewSceneAsync("nested-ports");
        var translate = new TranslateTransform(1, 2);
        var node = new FactoryNode<TransformGroup>();
        node.Object.Value.Children.Add(translate);
        var graph = new GraphModel();
        graph.Nodes.Add(node);
        using var vm = new NodeGraphViewModel(graph, editor);
        var list = (ListEditorViewModel<Transform?>)vm.Nodes.Single().Items
            .Single(p => p.Model!.Name.Value == "Children").PropertyEditorContext!;
        Guid rootId = node.Items.Single(p => p.Name.Value == "Children").Id.Value;
        var view = new NodeGraphView { DataContext = vm };
        var window = new Window { Content = view, Width = 640, Height = 1000 };
        try
        {
            window.Show();
            list.IsExpanded.Value = true;
            await FinishTransition();
            var item = (TransformEditorViewModel)list.Items.Single().Context!;
            item.IsExpanded.Value = true;
            await FinishTransition();

            Assert.That(item.Properties.Value!.Properties.Single(), Is.TypeOf<PointRow>());
            Assert.That(view.GetVisualDescendants().OfType<Vector2Editor<float>>().Count(e => e.IsEffectivelyVisible), Is.Zero);
            foreach (IProperty property in new IProperty[] { translate.X, translate.Y })
            {
                NodePortView row = view.GetVisualDescendants().OfType<NodePortView>()
                    .Single(row => row.ProvidedEditor?.DataContext is PropertyEditorViewModel context
                                   && ReferenceEquals(context.PropertyAdapter.GetEngineProperty(), property));
                Assert.That(row.IsEffectivelyVisible, Is.True);
                var port = (INestedInputPort)((InputPortViewModel)row.DataContext!).Model!;
                Assert.That(port.RootMember.Id, Is.EqualTo(rootId));
                Assert.That(port.PropertyPath, Is.EqualTo(new[] { "i:" + translate.Id.Value, "p:" + property.Name }));
            }
        }
        finally
        {
            view.DataContext = null;
            window.Close();
        }
    }

    [AvaloniaTest]
    public void BulkPortUpdatesPreserveExistingViewModelsAndPublishOneCollectionChange()
    {
        var graph = new GraphModel();
        var node = new FactoryNode<TransformGroup>();
        node.Object.Value.Children.Add(new TranslateTransform());
        graph.Nodes.Add(node);
        using var vm = new NodeGraphViewModel(graph, NodeGraphTestContext.Create().Object);
        GraphNodeViewModel nodeVm = vm.Nodes.Single();
        var originalItems = nodeVm.NestedItems.ToArray();
        int collectionChanges = 0;
        NotifyCollectionChangedAction? action = null;
        nodeVm.NestedItems.CollectionChanged += (_, e) =>
        {
            collectionChanges++;
            action = e.Action;
        };
        var transforms = Enumerable.Range(0, 800).Select(i => (Transform)new TranslateTransform(i, 0)).ToArray();

        node.Object.Value.Children.AddRange(transforms);

        Assert.That(nodeVm.NestedItems, Has.Count.EqualTo(1602));
        Assert.That(nodeVm.NestedItems.Take(2), Is.EqualTo(originalItems));
        Assert.That(nodeVm.NestedItems.Select(p => p.Model), Is.Unique);
        Assert.That(collectionChanges, Is.EqualTo(1));
        Assert.That(action, Is.EqualTo(NotifyCollectionChangedAction.Add));

        node.Object.Value.Children.RemoveRange(1, 800);

        Assert.That(nodeVm.NestedItems, Is.EqualTo(originalItems));
        Assert.That(collectionChanges, Is.EqualTo(2));
        Assert.That(action, Is.EqualTo(NotifyCollectionChangedAction.Remove));
    }

    [AvaloniaTest]
    public async Task ExpandedBrushReplacementReusesPortsAfterFallbackRecovery()
    {
        (_, _, EditViewModel editor) = await TestShell.OpenNewSceneAsync("nested-ports");
        var graph = new GraphModel();
        var node = new FactoryNode<Pen>();
        var brush = new SolidColorBrush();
        node.Object.Value.Brush.Value = brush;
        graph.Nodes.Add(node);
        var source = new LayerInputNode { Position = { Value = (300, 0) } };
        var output = new LayerInputNode.LayerInputPort<Color>();
        output.SetupProperty("Color");
        output.Property!.SetValue(Colors.Red);
        source.Items.Add(output);
        graph.Nodes.Add(source);
        var port = node.NestedInputPorts.Single(p => ReferenceEquals(p.Property!.GetEngineProperty(), brush.Color));
        graph.Connect(port, output);
        using var vm = new NodeGraphViewModel(graph, editor);
        GraphNodeViewModel nodeVm = vm.Nodes.Single(n => n.GraphNode == node);
        InputPortViewModel portVm = nodeVm.NestedItems.Single(p => p.Model == port);
        var brushVm = nodeVm.Items.Select(p => p.PropertyEditorContext).OfType<BrushEditorViewModel>().Single();
        var view = new NodeGraphView { DataContext = vm };
        var window = new Window { Content = view, Width = 640, Height = 900 };
        try
        {
            window.Show();
            brushVm.IsExpanded.Value = true;
            await FinishTransition();
            Assert.That(FindPortView(view, brush.Color).DataContext, Is.SameAs(portVm));

            node.Object.Value.Brush.Value = new FallbackBrush { Json = CoreSerializer.SerializeToJsonObject(brush) };
            await FinishTransition();
            Assert.That(nodeVm.NestedItems, Does.Contain(portVm));
            Assert.That(portVm.CanConnect.Value, Is.False);
            Assert.That(vm.AllConnections.Single().InputPortVM.Value, Is.SameAs(portVm));

            for (int i = 0; i < 2; i++)
            {
                var replacement = new SolidColorBrush();
                node.Object.Value.Brush.Value = replacement;
                brushVm.IsExpanded.Value = true;
                await FinishTransition();
                NodePortView row = FindPortView(view, replacement.Color);
                Assert.That(row.IsEffectivelyVisible, Is.True);
                Assert.That(row.DataContext, Is.SameAs(portVm));
                Assert.That(portVm.CanConnect.Value, Is.True);
                Assert.That(vm.AllConnections.Single().InputPortVM.Value, Is.SameAs(portVm));
            }
            AssertPortsOnNodeEdge(view.GetVisualDescendants().OfType<GraphNodeView>()
                .Single(n => n.DataContext == nodeVm));
        }
        finally
        {
            view.DataContext = null;
            window.Close();
        }
    }

    [AvaloniaTest]
    public async Task RootTextEditorsKeepTheBaselineHorizontalInsets()
    {
        (_, _, EditViewModel editor) = await TestShell.OpenNewSceneAsync("nested-ports");
        var graph = new GraphModel();
        var node = new TextNode { Position = { Value = (16, 8) } };
        node.Object.Value.Size.Value = 232;
        node.Object.Value.Spacing.Value = 0;
        node.Object.Value.Text.Value = "Text";
        graph.Nodes.Add(node);
        using var vm = new NodeGraphViewModel(graph, editor);
        var view = new NodeGraphView { DataContext = vm, Width = 320 };
        GraphNodeViewModel nodeVm = vm.Nodes.Single();
        var baselineRows = new StackPanel { VerticalAlignment = Avalonia.Layout.VerticalAlignment.Top };
        var baselines = new Dictionary<string, (Border Frame, PropertyEditor Editor)>();
        foreach (string name in new[] { "FontFamily", "Size", "Spacing", "Text" })
        {
            var context = nodeVm.Items.Single(item => item.Model!.Name.Value == name).PropertyEditorContext!;
            Assert.That(PropertyEditorHost.TryCreateControl(context, PropertyEditorSurface.Node, out Control? control), Is.True);
            var baselineEditor = (PropertyEditor)control!;
            baselineEditor.EditorStyle = PropertyEditorStyle.Compact;
            baselineEditor.DataContext = context;
            // The baseline: a root row of a 215px node with a 1px border and 10px socket columns, at the
            // editor theme's own minimum width (no nested overrides).
            var row = new Grid { ColumnDefinitions = new ColumnDefinitions("10,*,10") };
            Grid.SetColumn(baselineEditor, 1);
            row.Children.Add(baselineEditor);
            var frame = new Border { Width = 215, BorderThickness = new Thickness(1), Child = row };
            baselineRows.Children.Add(frame);
            baselines.Add(name, (frame, baselineEditor));
        }
        var content = new Grid { ColumnDefinitions = new ColumnDefinitions("320,*") };
        content.Children.Add(view);
        Grid.SetColumn(baselineRows, 1);
        content.Children.Add(baselineRows);
        var window = new Window
        {
            Content = content,
            Width = 640,
            Height = 900,
            RequestedThemeVariant = ThemeVariant.Dark
        };
        try
        {
            window.Show();
            await FinishTransition();
            GraphNodeView nodeView = view.GetVisualDescendants().OfType<GraphNodeView>().Single();
            foreach (var (name, baseline) in baselines)
            {
                NodePortView row = nodeView.GetVisualDescendants().OfType<NodePortView>()
                    .Single(row => row.DataContext is NodeMemberViewModel member && member.Model!.Name.Value == name);
                PropertyEditor actualEditor = row.GetVisualDescendants().OfType<PropertyEditor>().Single();
                Assert.That(baseline.Editor.MinWidth, Is.EqualTo(200));
                Assert.That(actualEditor.MinWidth, Is.EqualTo(baseline.Editor.MinWidth), name);
                foreach (string part in new[] { "PART_HeaderTextBlock", name == "FontFamily" ? "PART_InnerButton" : "PART_InnerTextBox" })
                {
                    Control actual = actualEditor.GetVisualDescendants().OfType<Control>().Single(c => c.Name == part);
                    Control expected = baseline.Editor.GetVisualDescendants().OfType<Control>().Single(c => c.Name == part);
                    double actualLeft = actual.TranslatePoint(default, nodeView)!.Value.X;
                    double expectedLeft = expected.TranslatePoint(default, baseline.Frame)!.Value.X;
