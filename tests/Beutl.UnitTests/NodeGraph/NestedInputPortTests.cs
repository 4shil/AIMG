using System.Collections.Specialized;
using System.Reactive.Linq;
using Beutl.Animation;
using Beutl.Composition;
using Beutl.Editor;
using Beutl.Editor.Operations;
using Beutl.Editor.Services;
using Beutl.Engine;
using Beutl.Engine.Expressions;
using Beutl.Graphics.Transformation;
using Beutl.Media;
using Beutl.NodeGraph;
using Beutl.NodeGraph.Nodes;
using Beutl.NodeGraph.Nodes.Group;
using Beutl.Serialization;
using Beutl.UnitTests.TestInfrastructure;
using static Beutl.UnitTests.NodeGraph.NodeGraphTestHelpers;

namespace Beutl.UnitTests.NodeGraph;

[TestFixture]
public class NestedInputPortTests
{
    [TestCase(false)]
    [TestCase(true)]
    public void PublishingSuppressionStillSynchronizesObjectAndListPorts(bool list)
    {
        var graph = new GraphModel();
        GraphNode node;
        IExpressionProperty property;
        Action add;
        Action remove;
        if (list)
        {
            var group = new FactoryNode<TransformGroup>();
            var item = new TranslateTransform();
            node = group;
            property = item.X;
            add = () => group.Object.Value.Children.Add(item);
            remove = () => group.Object.Value.Children.Remove(item);
        }
        else
        {
            var factory = new FactoryNode<Pen>();
            factory.Object.Value.Brush.Value = null;
            var brush = new SolidColorBrush();
            node = factory;
            property = brush.Opacity;
            add = () => factory.Object.Value.Brush.Value = brush;
            remove = () => factory.Object.Value.Brush.Value = null;
        }
        graph.Nodes.Add(node);
        var source = Source(graph, 42f);
        using var history = new HistoryHarness(graph);
        INestedInputPort port;
        using (PublishingSuppression.Enter())
        {
            add();
            port = Find(node, property);
            graph.Connect(port, source);
        }
        Assert.That(history.History.HasPendingOperations, Is.False);
        Evaluate(graph);
        Assert.That(((IExpressionProperty<float>)property).Evaluate(CompositionContext.Default), Is.EqualTo(42f));

        using (PublishingSuppression.Enter()) remove();

        Assert.That(node.NestedInputPorts, Does.Not.Contain(port));
        Assert.That(graph.AllConnections, Is.Empty);
        Assert.That(property.Expression, Is.Null);
    }

    [Test]
    public void NestedValuesAreEvaluatedWithoutCreatingAnEditor()
    {
        var graph = new GraphModel();
        var node = new GeometryShapeNode();
        var brush = new SolidColorBrush();
        var pen = new Pen();
        pen.Brush.Value = brush;
        node.Pen.Property!.SetValue(pen);
        graph.Nodes.Add(node);
        int roots = node.Items.Count;
        graph.Connect(Find(node, pen.Thickness), Source(graph, 17f));
        graph.Connect(Find(node, brush.Color), Source(graph, Colors.Red));

        Evaluate(graph);

        Assert.Multiple(() =>
        {
            Assert.That(pen.Thickness.Evaluate(CompositionContext.Default), Is.EqualTo(17f));
            Assert.That(brush.Color.Evaluate(CompositionContext.Default), Is.EqualTo(Colors.Red));
            Assert.That(node.Items.Count, Is.EqualTo(roots));
            Assert.That(graph.AllConnections.Select(c => c.Status.Value), Is.All.EqualTo(ConnectionStatus.Success));
        });
    }

    [TestCase(true)]
    [TestCase(false)]
    public void ParentAndDescendantConnectionsAreExclusive(bool parentFirst)
    {
        var graph = new GraphModel();
        var node = new GeometryShapeNode();
        var pen = new Pen();
        node.Pen.Property!.SetValue(pen);
        graph.Nodes.Add(node);
        var child = Find(node, pen.Thickness);
        var parentSource = Source(graph, new Pen());
        var childSource = Source(graph, 12f);
        IInputPort first = parentFirst ? node.Pen : child;
        IInputPort second = parentFirst ? child : node.Pen;
        var firstConnection = graph.Connect(first, parentFirst ? parentSource : childSource);

        Assert.That(node.CanConnectInput(second), Is.False);
        Assert.Throws<InvalidOperationException>(() => graph.Connect(second, parentFirst ? childSource : parentSource));
        Assert.That(graph.AllConnections, Is.EqualTo(new[] { firstConnection }));
        Assert.That(second.Connection.Value.IsNull, Is.True);
        graph.Disconnect(firstConnection);
        Assert.That(node.CanConnectInput(second), Is.True);
    }

    [Test]
    public void MutationServiceRejectsConflictingConnectionWithoutRecordingAnOperation()
    {
        var graph = new GraphModel();
        var node = new GeometryShapeNode();
        var pen = new Pen();
        node.Pen.Property!.SetValue(pen);
        graph.Nodes.Add(node);
        var source = Source(graph, 12f);
        graph.Connect(Find(node, pen.Thickness), source);
        var parentSource = Source(graph, new Pen());
        using var history = new HistoryHarness(graph);
        var service = new NodeGraphMutationService(history.History);

        var outcome = service.TryConnect(graph, node, node.Pen,
            parentSource.FindRequiredHierarchicalParent<GraphNode>(), parentSource);

        Assert.That(outcome, Is.EqualTo(NodeConnectOutcome.None));
        Assert.That(history.History.HasPendingOperations, Is.False);
    }

    [TestCase(false)]
    [TestCase(true)]
    public void EditingExpressionAfterDisconnect_UndoRestoresTheActualPreviousExpression(bool nested)
    {
        var graph = new GraphModel();
        SolidColorBrush brush;
        GraphNode node;
        IInputPort input;
        if (nested)
        {
            var pen = new FactoryNode<Pen>();
            brush = new SolidColorBrush();
            pen.Object.Value.Brush.Value = brush;
            node = pen;
            input = Find(node, brush.Opacity);
        }
        else
        {
            var factory = new FactoryNode<SolidColorBrush>();
            brush = factory.Object.Value;
            node = factory;
            input = (IInputPort)node.Items.Single(p => p.Name.Value == nameof(Brush.Opacity));
        }
        var originalExpression = Expression.Create<float>("75");
        brush.Opacity.Expression = originalExpression;
        graph.Nodes.Add(node);
        var output = Source(graph, 25f);
        using var history = new HistoryHarness(graph);

        var connection = graph.Connect(input, output);
        history.History.Commit("Connect");
        graph.Disconnect(connection);
        history.History.Commit("Disconnect");
        Assert.That(brush.Opacity.Expression, Is.SameAs(originalExpression), "Disconnecting gives the replaced expression back.");

        var editedExpression = Expression.Create<float>("30");
        brush.Opacity.Expression = editedExpression;
        history.History.Commit("Edit expression");
        Assert.That(history.History.UndoCount, Is.EqualTo(3));

        Assert.That(history.History.Undo(), Is.True);
        Assert.That(brush.Opacity.Expression, Is.SameAs(originalExpression), "Undo must restore the state after disconnection.");
        Assert.That(graph.AllConnections, Is.Empty);
        Assert.That(history.History.HasPendingOperations, Is.False);

        Assert.That(history.History.Redo(), Is.True);
        Assert.That(brush.Opacity.Expression, Is.SameAs(editedExpression));
        Assert.That(history.History.UndoCount, Is.EqualTo(3));
        Assert.That(history.History.HasPendingOperations, Is.False);
    }

    [Test]
    public void ReplacingObjectRebindsMatchingPropertiesAndReleasesOldObject()
    {
        var graph = new GraphModel();
        var node = new FactoryNode<Pen>();
        var oldBrush = new SolidColorBrush();
        node.Object.Value.Brush.Value = oldBrush;
        graph.Nodes.Add(node);
        INestedInputPort port = Find(node, oldBrush.Color);
        var connection = graph.Connect(port, Source(graph, Colors.Red));
        var replacement = new SolidColorBrush();

        node.Object.Value.Brush.Value = replacement;
        Evaluate(graph);

        Assert.Multiple(() =>
        {
            Assert.That(Find(node, replacement.Color), Is.SameAs(port));
            Assert.That(port.Connection.Value.Value, Is.SameAs(connection));
            Assert.That(replacement.Color.Evaluate(CompositionContext.Default), Is.EqualTo(Colors.Red));
            Assert.That(oldBrush.Color.Expression, Is.Null);
        });
    }

    [TestCase(false)]
    [TestCase(true)]
    public void ReplacementAndNullChangesRestorePortsAndValuesOnUndo(bool setNull)
    {
        var graph = new GraphModel();
        var node = new FactoryNode<Pen>();
        var original = new SolidColorBrush();
        node.Object.Value.Brush.Value = original;
        graph.Nodes.Add(node);
        var port = Find(node, original.Color);
        var connection = graph.Connect(port, Source(graph, Colors.Red));
        using var history = new HistoryHarness(graph);
        var replacement = setNull ? null : new SolidColorBrush();

        node.Object.Value.Brush.Value = replacement;
        history.History.Commit("Replace brush");
        Assert.That(history.History.UndoCount, Is.EqualTo(1));
        Assert.That(original.Color.Expression, Is.Null);
        if (setNull) Assert.That(graph.AllConnections, Is.Empty);
        else Assert.That(Find(node, replacement!.Color), Is.SameAs(port));

        history.History.Undo();
        Evaluate(graph);
        Assert.That(node.Object.Value.Brush.Value, Is.SameAs(original));
        Assert.That(Find(node, original.Color), Is.SameAs(port));
        Assert.That(graph.AllConnections.Single(), Is.SameAs(connection));
        Assert.That(original.Color.Evaluate(CompositionContext.Default), Is.EqualTo(Colors.Red));

        history.History.Redo();
        Evaluate(graph);
        Assert.That(node.Object.Value.Brush.Value, Is.SameAs(replacement));
        Assert.That(original.Color.Expression, Is.Null);
        if (setNull) Assert.That(graph.AllConnections, Is.Empty);
        else Assert.That(replacement!.Color.Evaluate(CompositionContext.Default), Is.EqualTo(Colors.Red));
    }

    [Test]
    public void NestedObjectInputConflictsOnlyWithItsDescendants()
    {
        var graph = new GraphModel();
        var node = new GeometryShapeNode();
        var pen = new Pen();
        var brush = new SolidColorBrush();
        pen.Brush.Value = brush;
        node.Pen.Property!.SetValue(pen);
        graph.Nodes.Add(node);
        graph.Connect(Find(node, brush.Color), Source(graph, Colors.Red));

        Assert.That(node.CanConnectInput(Find(node, pen.Brush)), Is.False);
        Assert.That(node.CanConnectInput(Find(node, pen.Thickness)), Is.True);
        Assert.That(node.CanConnectInput(Find(node, brush.Opacity)), Is.True);
    }

    [TestCase(false)]
    [TestCase(true)]
    public void AliasedPropertiesRejectASecondConnectionAndKeepTheFirst(bool penFirst)
    {
        var graph = new GraphModel();
        var node = new GeometryShapeNode();
        var brush = new SolidColorBrush();
        var pen = new Pen();
        pen.Brush.Value = brush;
        node.Fill.Property!.SetValue(brush);
        node.Pen.Property!.SetValue(pen);
        graph.Nodes.Add(node);
        var fillColor = node.NestedInputPorts.Single(p => p.RootMember.Id == node.Fill.Id.Value
            && ReferenceEquals(p.Property!.GetEngineProperty(), brush.Color));
        var penColor = node.NestedInputPorts.Single(p => p.RootMember.Id == node.Pen.Id.Value
            && ReferenceEquals(p.Property!.GetEngineProperty(), brush.Color));
        var first = penFirst ? penColor : fillColor;
        var second = penFirst ? fillColor : penColor;
        var red = Source(graph, Colors.Red);
        var blue = Source(graph, Colors.Blue);
        var connection = graph.Connect(first, red);

        Assert.That(node.CanConnectInput(second), Is.False);
        Assert.Throws<InvalidOperationException>(() => graph.Connect(second, blue));
        Evaluate(graph);
        Assert.That(graph.AllConnections.Single(), Is.SameAs(connection));
        Assert.That(brush.Color.Evaluate(CompositionContext.Default), Is.EqualTo(Colors.Red));
        Assert.That(connection.Status.Value, Is.EqualTo(ConnectionStatus.Success));

        graph.Disconnect(connection);
        Assert.That(node.CanConnectInput(second), Is.True);
        graph.Connect(second, blue);
        Evaluate(graph);
        Assert.That(brush.Color.Evaluate(CompositionContext.Default), Is.EqualTo(Colors.Blue));
    }

    [TestCase(false, "flat")]
    [TestCase(true, "flat")]
    [TestCase(false, "nested")]
    [TestCase(true, "nested")]
    [TestCase(false, "siblings")]
    [TestCase(true, "siblings")]
    public void AliasedPropertiesOnDifferentNodesRejectASecondConnection(bool reverse, string layout)
    {
        var graph = new GraphModel();
        GraphModel AddGroup(GraphModel parent)
        {
            var group = new GroupNode();
            parent.Nodes.Add(group);
            return group.Group.Value;
        }
        GraphModel firstGraph = layout == "siblings" ? AddGroup(graph) : graph;
        GraphModel secondGraph = layout == "flat" ? graph : AddGroup(AddGroup(graph));
        var first = new GeometryShapeNode();
        var second = new GeometryShapeNode();
        var brush = new SolidColorBrush();
        first.Fill.Property!.SetValue(brush);
        second.Fill.Property!.SetValue(brush);
        firstGraph.Nodes.Add(first);
        secondGraph.Nodes.Add(second);
        if (reverse)
        {
            (first, second) = (second, first);
            (firstGraph, secondGraph) = (secondGraph, firstGraph);
        }
        var firstPort = Find(first, brush.Color);
        var secondPort = Find(second, brush.Color);
        var red = Source(firstGraph, Colors.Red);
        var blue = Source(secondGraph, Colors.Blue);
        Assert.That(second.CanConnectInput(secondPort), Is.True);
        var connection = firstGraph.Connect(firstPort, red);

        Assert.That(second.CanConnectInput(secondPort), Is.False);
        Assert.Throws<InvalidOperationException>(() => secondGraph.Connect(secondPort, blue));
        Assert.That(second.CanConnectInput(Find(second, brush.Opacity)), Is.True);
        Evaluate(graph);
        Assert.That(firstGraph.AllConnections.Single(), Is.SameAs(connection));
        Assert.That(connection.Status.Value, Is.EqualTo(ConnectionStatus.Success));
        Assert.That(brush.Color.Evaluate(CompositionContext.Default), Is.EqualTo(Colors.Red));

        firstGraph.Disconnect(connection);
        Assert.That(second.CanConnectInput(secondPort), Is.True);
        secondGraph.Connect(secondPort, blue);
        Evaluate(graph);
        Assert.That(first.CanConnectInput(firstPort), Is.False);
        Assert.That(brush.Color.Evaluate(CompositionContext.Default), Is.EqualTo(Colors.Blue));
    }

    [TestCase(false)]
    [TestCase(true)]
    public void GroupAliasesRecoverAfterDisconnectingEitherWriter(bool disconnectOuter)
    {
        var graph = new GraphModel();
        var group = new GroupNode();
        var outer = new GeometryShapeNode();
        var inner = new GeometryShapeNode();
        var shared = new SolidColorBrush();
        var separate = new SolidColorBrush();
        outer.Fill.Property!.SetValue(shared);
        inner.Fill.Property!.SetValue(separate);
        graph.Nodes.AddRange([outer, group]);
        group.Group.Value.Nodes.Add(inner);
        var outerPort = Find(outer, shared.Color);
        var innerPort = Find(inner, separate.Color);
        var outerConnection = graph.Connect(outerPort, Source(graph, Colors.Red));
        var innerConnection = group.Group.Value.Connect(innerPort, Source(group.Group.Value, Colors.Blue));
        Evaluate(graph);

        inner.Fill.Property.SetValue(shared);
        Assert.That(outer.CanConnectInput(outerPort), Is.False);
        Assert.That(inner.CanConnectInput(innerPort), Is.False);
        if (disconnectOuter) graph.Disconnect(outerConnection);
        else group.Group.Value.Disconnect(innerConnection);
        Evaluate(graph);

        Assert.That((disconnectOuter ? innerConnection : outerConnection).Status.Value, Is.EqualTo(ConnectionStatus.Success));
        Assert.That(shared.Color.Evaluate(CompositionContext.Default), Is.EqualTo(disconnectOuter ? Colors.Blue : Colors.Red));
    }

    [TestCase(false)]
    [TestCase(true)]
    public void RebindingConnectedPathsToTheSamePropertyCanRecoverWithoutLosingConnections(bool differentNodes)
    {
        var graph = new GraphModel();
        var node = new GeometryShapeNode();
        var fillBrush = new SolidColorBrush();
        var penBrush = new SolidColorBrush();
        var pen = new Pen();
        pen.Brush.Value = penBrush;
        node.Fill.Property!.SetValue(fillBrush);
        node.Pen.Property!.SetValue(pen);
        graph.Nodes.Add(node);
        var otherNode = new GeometryShapeNode();
        if (differentNodes)
        {
            otherNode.Fill.Property!.SetValue(penBrush);
            graph.Nodes.Add(otherNode);
        }
        graph.Connect(Find(node, fillBrush.Color), Source(graph, Colors.Red));
        var penConnection = graph.Connect(Find(differentNodes ? otherNode : node, penBrush.Color), Source(graph, Colors.Blue));
        Evaluate(graph);
        using var history = new HistoryHarness(graph);

        if (differentNodes) otherNode.Fill.Property!.SetValue(fillBrush);
        else pen.Brush.Value = fillBrush;
        history.History.Commit("Share brush");
        Evaluate(graph);

        Assert.That(graph.AllConnections, Has.Count.EqualTo(2));
        Assert.That(graph.AllConnections.Select(c => c.Status.Value), Is.All.EqualTo(ConnectionStatus.Error));

        Assert.That(history.History.Undo(), Is.True);
        Evaluate(graph);
        Assert.That(graph.AllConnections.Select(c => c.Status.Value), Is.All.EqualTo(ConnectionStatus.Success));
        Assert.That(fillBrush.Color.Evaluate(CompositionContext.Default), Is.EqualTo(Colors.Red));
        Assert.That(penBrush.Color.Evaluate(CompositionContext.Default), Is.EqualTo(Colors.Blue));

        Assert.That(history.History.Redo(), Is.True);
        Evaluate(graph);
        Assert.That(graph.AllConnections.Select(c => c.Status.Value), Is.All.EqualTo(ConnectionStatus.Error));
        graph.Disconnect(penConnection);
        Evaluate(graph);
        Assert.That(graph.AllConnections.Single().Status.Value, Is.EqualTo(ConnectionStatus.Success));
        Assert.That(fillBrush.Color.Evaluate(CompositionContext.Default), Is.EqualTo(Colors.Red));
    }

    [Test]
    public void InsertingListItemWithSamePropertyNamesDoesNotChangeExistingBindings()
    {
        var graph = new GraphModel();
        var node = new FactoryNode<TransformGroup>();
        var original = new TranslateTransform();
        node.Object.Value.Children.Add(original);
        graph.Nodes.Add(node);
        var port = Find(node, original.X);
        graph.Connect(port, Source(graph, 42f));

        var inserted = new TranslateTransform();
        node.Object.Value.Children.Insert(0, inserted);
        Evaluate(graph);

        Assert.That(Find(node, original.X), Is.SameAs(port));
        Assert.That(Find(node, inserted.X).Id.Value, Is.Not.EqualTo(port.Id.Value));
        Assert.That(original.X.Evaluate(CompositionContext.Default), Is.EqualTo(42f));
        Assert.That(inserted.X.Evaluate(CompositionContext.Default), Is.Zero);
    }

    [Test]
    public void NumericListsAndStructureComponentsAreNotExpandedIntoPorts()
    {
        var node = new GeometryShapeNode();
        var pen = new Pen();
        pen.DashArray.Value = [1f, 2f];
        node.Pen.Property!.SetValue(pen);

        Assert.That(node.NestedInputPorts.Any(p => p.PropertyPath.Any(s => s.StartsWith("i:"))), Is.False);
