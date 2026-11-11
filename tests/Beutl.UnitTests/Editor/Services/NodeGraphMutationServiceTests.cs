using System.Diagnostics.CodeAnalysis;
using System.Text.Json.Nodes;
using Beutl.Animation;
using Beutl.Editor;
using Beutl.Editor.Services;
using Beutl.Media;
using Beutl.NodeGraph;
using Beutl.NodeGraph.Nodes;
using Beutl.NodeGraph.Nodes.Group;
using Beutl.NodeGraph.Nodes.Shaders;
using Beutl.NodeGraph.Nodes.Utilities;
using Beutl.ProjectSystem;
using Beutl.Serialization;
using Beutl.UnitTests.TestInfrastructure;

namespace Beutl.UnitTests.Editor.Services;

[TestFixture]
public class NodeGraphMutationServiceTests
{
    private HistoryHarness _harness = null!;
    private GraphGroup _graph = null!;
    private HistoryManager _history = null!;
    private NodeGraphMutationService _service = null!;

    [SetUp]
    public void Setup()
    {
        _graph = new GraphGroup();
        _harness = new HistoryHarness(_graph);
        _history = _harness.History;
        _service = new NodeGraphMutationService(_history);
    }

    [TearDown]
    public void TearDown()
    {
        _harness.Dispose();
    }

    [Test]
    public void Constructor_NullHistoryManager_Throws()
    {
        Assert.Throws<ArgumentNullException>(() => new NodeGraphMutationService(null!));
    }

    [Test]
    public void AddNode_FirstGroupInput_Added()
    {
        int beforeUndo = _history.UndoCount;
        int beforeNodes = _graph.Nodes.Count;

        bool added = _service.AddNode(_graph, new GroupInput(), x: 100, y: 50);

        Assert.Multiple(() =>
        {
            Assert.That(added, Is.True);
            Assert.That(_graph.Nodes.Count, Is.EqualTo(beforeNodes + 1));
            Assert.That(_history.UndoCount, Is.EqualTo(beforeUndo + 1));
        });
    }

    [Test]
    public void AddNode_DuplicateGroupInput_Rejected_NoCommit()
    {
        _service.AddNode(_graph, new GroupInput(), 0, 0);
        int beforeUndo = _history.UndoCount;
        int beforeNodes = _graph.Nodes.Count;

        // GraphGroup allows only one GroupInput: the second add must reject (guard centralized here).
        bool added = _service.AddNode(_graph, new GroupInput(), 50, 50);

        Assert.Multiple(() =>
        {
            Assert.That(added, Is.False);
            Assert.That(_graph.Nodes.Count, Is.EqualTo(beforeNodes));
            Assert.That(_history.UndoCount, Is.EqualTo(beforeUndo));
        });
    }

    [Test]
    public void AddNode_DuplicateGroupOutput_Rejected()
    {
        _service.AddNode(_graph, new GroupOutput(), 0, 0);

        bool added = _service.AddNode(_graph, new GroupOutput(), 0, 0);

        Assert.That(added, Is.False);
    }

    // What the add-node menu does not offer in a group cannot be put there by another route either.
    [TestCase(typeof(OutputNode))]
    [TestCase(typeof(FilterEffectInputNode))]
    [TestCase(typeof(ShaderLoopInfoNode))]
    public void AddNode_ANodeThatDoesNotBelongInAGroup_Rejected(Type type)
    {
        int beforeUndo = _history.UndoCount;

        bool added = _service.AddNode(_graph, (GraphNode)Activator.CreateInstance(type)!, 0, 0);

        Assert.Multiple(() =>
        {
            Assert.That(added, Is.False);
            Assert.That(_graph.Nodes, Is.Empty);
            Assert.That(_history.UndoCount, Is.EqualTo(beforeUndo));
        });
    }

    [Test]
    public void AddNodeAndConnect_AddsAndConnectsInOneUndoStep()
    {
        // The output node belongs to a top-level graph.
        var graph = new GraphModel();
        using var harness = new HistoryHarness(graph);
        var service = new NodeGraphMutationService(harness.History);
        var source = new FilterEffectInputNode();
        graph.Nodes.Add(source);
        harness.History.Commit("Seed");
        int beforeUndo = harness.History.UndoCount;
        var output = new OutputNode();

        bool added = service.AddNodeAndConnect(graph, output, 120, 80, source.Output, output.InputPort);

        Assert.Multiple(() =>
        {
            Assert.That(added, Is.True);
            Assert.That(output.Position.Value, Is.EqualTo((120d, 80d)));
            Assert.That(graph.Nodes, Does.Contain(output));
            Assert.That(graph.AllConnections, Has.Count.EqualTo(1));
            Assert.That(harness.History.UndoCount, Is.EqualTo(beforeUndo + 1));
        });

        harness.History.Undo();
        Assert.That(graph.Nodes, Does.Not.Contain(output));
        Assert.That(graph.AllConnections, Is.Empty);
    }

    [Test]
    public void AddNodeAndConnect_MaterializesDynamicPortInOneUndoStep()
    {
        var output = new OutputNode();
        _graph.Nodes.Add(output);
        _history.Commit("Seed");
        int beforeUndo = _history.UndoCount;
        var input = new GroupInput();

        bool added = _service.AddNodeAndConnect(_graph, input, 120, 80, output.InputPort, null);

        Assert.Multiple(() =>
        {
            Assert.That(added, Is.True);
            Assert.That(input.Items, Has.Count.EqualTo(1));
            Assert.That(_graph.AllConnections, Has.Count.EqualTo(1));
            Assert.That(_history.UndoCount, Is.EqualTo(beforeUndo + 1));
        });

        _history.Undo();
        Assert.That(_graph.Nodes, Does.Not.Contain(input));
        Assert.That(_graph.AllConnections, Is.Empty);
    }

    [Test]
    public void AddNodeAndConnect_FromExistingDynamicOutput_ConnectsNewGroupOutputInOneUndoStep()
    {
        var sink = new OutputNode();
        var groupInput = new GroupInput();
        _graph.Nodes.Add(sink);
        _graph.Nodes.Add(groupInput);
        Assert.That(groupInput.AddNodePort(sink.InputPort, out _), Is.True);
        _history.Commit("Seed");
        int beforeUndo = _history.UndoCount;
        var sourcePort = (IOutputPort)groupInput.Items.Single();
        var groupOutput = new GroupOutput();

        bool added = _service.AddNodeAndConnect(_graph, groupOutput, 120, 80, sourcePort, null);

        Assert.Multiple(() =>
        {
            Assert.That(added, Is.True);
            Assert.That(groupOutput.Items, Has.Count.EqualTo(1));
            Assert.That(_graph.AllConnections, Has.Count.EqualTo(2));
            Assert.That(_history.UndoCount, Is.EqualTo(beforeUndo + 1));
        });

        _history.Undo();
        Assert.That(_graph.Nodes, Does.Not.Contain(groupOutput));
        Assert.That(_graph.AllConnections, Has.Count.EqualTo(1));
    }

    [Test]
    public void AddNodeAndConnect_RejectedConnectionRollsBackNode()
    {
        // The output node belongs to a top-level graph.
        var graph = new GraphModel();
        using var harness = new HistoryHarness(graph);
        var service = new NodeGraphMutationService(harness.History);
        var source = new FilterEffectInputNode();
        graph.Nodes.Add(source);
        harness.History.Commit("Seed");
        int beforeUndo = harness.History.UndoCount;

        bool added = service.AddNodeAndConnect(graph, new OutputNode(), 120, 80, source.Output, null);

        Assert.Multiple(() =>
        {
            Assert.That(added, Is.False);
            Assert.That(graph.Nodes, Has.Count.EqualTo(1));
            Assert.That(graph.AllConnections, Is.Empty);
            Assert.That(harness.History.UndoCount, Is.EqualTo(beforeUndo));
        });
    }

    [Test]
    public void TryConnect_OccupiedSingleInput_DoesNotAddPartialConnection()
    {
        var first = new FilterEffectInputNode();
        var second = new FilterEffectInputNode();
        var target = new OutputNode();
        _graph.Nodes.Add(first);
        _graph.Nodes.Add(second);
        _graph.Nodes.Add(target);
        _history.Commit("Seed");
        Assert.That(_service.TryConnect(_graph, first, first.Output, target, target.InputPort),
            Is.EqualTo(NodeConnectOutcome.Connected));
        int beforeUndo = _history.UndoCount;

        NodeConnectOutcome outcome = _service.TryConnect(_graph, second, second.Output, target, target.InputPort);

        Assert.Multiple(() =>
        {
            Assert.That(outcome, Is.EqualTo(NodeConnectOutcome.None));
            Assert.That(_graph.AllConnections, Has.Count.EqualTo(1));
            Assert.That(second.Output.Connections, Is.Empty);
            Assert.That(_history.UndoCount, Is.EqualTo(beforeUndo));
        });
    }

    [Test]
    public void CheckConnect_ResolvesPortsAndReportsTheCurrentInputState()
    {
        var source = new SwitchNode();
        var target = new GeometryShapeNode();
        var dynamicNode = new GroupInput();
        var brush = new SolidColorBrush();
        target.Fill.Property!.SetValue(brush);
        _graph.Nodes.AddRange([source, target, dynamicNode]);
        IInputPort nested = target.NestedInputPorts.Single(port => ReferenceEquals(port.Property!.GetEngineProperty(), brush.Opacity));
        Connection fillConnection = _graph.Connect(target.Fill, source.Output);

        NodeConnectionRejection rejection = NodeGraphMutationService.CheckConnect(_graph, nested, source.Output,
            out IInputPort? input, out IOutputPort? output);

        Assert.Multiple(() =>
        {
            Assert.That(rejection, Is.EqualTo(NodeConnectionRejection.InputLocked));
            Assert.That(input, Is.SameAs(nested));
            Assert.That(output, Is.SameAs(source.Output));
            Assert.That(NodeGraphMutationService.CheckAddPort(_graph, dynamicNode, nested, grownOnOutputSide: true),
                Is.EqualTo(NodeConnectionRejection.InputLocked));
        });

        _graph.Disconnect(fillConnection);
        Assert.That(NodeGraphMutationService.CheckConnect(_graph, nested, source.Output, out _, out _),
            Is.EqualTo(NodeConnectionRejection.None));

        _graph.Connect(nested, source.Output);
        Assert.That(NodeGraphMutationService.CheckConnect(_graph, nested, source.Output, out _, out _),
            Is.EqualTo(NodeConnectionRejection.InputOccupied));
    }

    [Test]
    public void TryConnect_SameNode_IsRefused()
    {
        var node = new SwitchNode();
        _graph.Nodes.Add(node);
        _history.Commit("Seed");
        int beforeUndo = _history.UndoCount;

        Assert.Multiple(() =>
        {
            Assert.That(_service.CanConnect(_graph, node, node.Output, node, node.True), Is.False);
            Assert.That(_service.TryConnect(_graph, node, node.Output, node, node.True),
                Is.EqualTo(NodeConnectOutcome.None));
            Assert.That(_graph.AllConnections, Is.Empty);
            Assert.That(_history.UndoCount, Is.EqualTo(beforeUndo));
        });
    }

    [Test]
    public void TryConnect_ThatClosesACycle_IsRefused()
    {
        var first = new SwitchNode();
        var second = new SwitchNode();
        var third = new SwitchNode();
        _graph.Nodes.AddRange([first, second, third]);
        _graph.Connect(second.True, first.Output);
        _graph.Connect(third.True, second.Output);
        _history.Commit("Seed");
        int beforeUndo = _history.UndoCount;

        Assert.Multiple(() =>
        {
            Assert.That(_service.CanConnect(_graph, first, first.True, third, third.Output), Is.False);
            Assert.That(_service.TryConnect(_graph, third, third.Output, first, first.True),
                Is.EqualTo(NodeConnectOutcome.None));
            Assert.That(_graph.AllConnections, Has.Count.EqualTo(2));
            Assert.That(_history.UndoCount, Is.EqualTo(beforeUndo));
        });
    }

    [Test]
    public void TryConnect_AnOutputTheInputCannotConvert_IsRefused()
    {
        var source = new TypedPortsNode();
        var target = new TypedPortsNode();
        _graph.Nodes.AddRange([source, target]);
        _history.Commit("Seed");
        int beforeUndo = _history.UndoCount;

        Assert.Multiple(() =>
        {
            Assert.That(NodeGraphMutationService.CheckConnect(_graph, source.ColorOutput, target.FloatInput, out _, out _),
                Is.EqualTo(NodeConnectionRejection.IncompatibleType));
            Assert.That(_service.CanConnect(_graph, source, source.ColorOutput, target, target.FloatInput), Is.False);
            Assert.That(_service.CanConnect(_graph, target, target.FloatInput, source, source.ColorOutput), Is.False, "Either way round");
            Assert.That(_service.TryConnect(_graph, source, source.ColorOutput, target, target.FloatInput),
                Is.EqualTo(NodeConnectOutcome.None));
            Assert.That(_graph.AllConnections, Is.Empty);
            Assert.That(_history.UndoCount, Is.EqualTo(beforeUndo));
        });
    }

    [Test]
    public void TryConnect_AnOutputTheInputMayConvert_IsAccepted()
    {
        var source = new TypedPortsNode();
        var target = new TypedPortsNode();
        _graph.Nodes.AddRange([source, target]);

        Assert.Multiple(() =>
        {
            // A string becomes a point when it parses, which only evaluation can tell.
            Assert.That(_service.TryConnect(_graph, source, source.StringOutput, target, target.PointInput),
                Is.EqualTo(NodeConnectOutcome.Connected));
            Assert.That(_service.TryConnect(_graph, source, source.FloatOutput, target, target.FloatInput),
                Is.EqualTo(NodeConnectOutcome.Connected));
            Assert.That(_service.CanConnect(_graph, source, source.ObjectOutput, target, target.ColorInput), Is.True,
                "An object output gives its type only at evaluation.");
            Assert.That(_graph.AllConnections, Has.Count.EqualTo(2));
        });
    }

    [Test]
    public void RewireListSlot_ToAnOutputTheListCannotCollect_KeepsTheConnection()
    {
        var source = new TypedPortsNode();
        var target = new TypedPortsNode();
        _graph.Nodes.AddRange([source, target]);
        Assert.That(_service.TryConnect(_graph, source, source.FloatOutput, target, target.FloatList),
            Is.EqualTo(NodeConnectOutcome.Connected));
        Connection connection = _graph.AllConnections.Single();
        int beforeUndo = _history.UndoCount;

        bool rewired = _service.RewireListSlot(_graph, connection, source, source.ColorOutput);

        Assert.Multiple(() =>
        {
            Assert.That(rewired, Is.False);
            Assert.That(_graph.AllConnections, Is.EqualTo(new[] { connection }));
            Assert.That(connection.Output.Value.Value, Is.SameAs(source.FloatOutput));
            Assert.That(target.FloatList.Connections.Select(c => c.Value), Is.EqualTo(new[] { connection }));
            Assert.That(_history.UndoCount, Is.EqualTo(beforeUndo));
        });
    }

    [Test]
    public void CanConnect_WithAnUndecidedPort_AnswersWhatTryConnectDoes()
    {
        var input = new GroupInput();
        var output = new GroupOutput();
        var first = new SwitchNode();
        var occupied = new SwitchNode();
        _graph.Nodes.AddRange([input, output, first, occupied]);
        _graph.Connect(occupied.True, first.Output);
        _history.Commit("Seed");
        int beforeUndo = _history.UndoCount;

        Assert.Multiple(() =>
        {
            Assert.That(_service.CanConnect(_graph, input, null, first, first.True), Is.True, "A new output for an input");
            Assert.That(_service.CanConnect(_graph, first, first.True, input, null), Is.True, "Either way round");
            Assert.That(_service.CanConnect(_graph, output, null, first, first.Output), Is.True, "A new input for an output");
            Assert.That(_service.CanConnect(_graph, input, null, first, first.Output), Is.False, "A new output for an output");
            Assert.That(_service.CanConnect(_graph, output, null, first, first.True), Is.False, "A new input for an input");
            Assert.That(_service.CanConnect(_graph, input, null, occupied, occupied.True), Is.False, "An occupied input");
            Assert.That(_service.CanConnect(_graph, input, null, output, null), Is.False, "Two undecided ports");
            Assert.That(_service.CanConnect(_graph, first, null, occupied, occupied.False), Is.False, "A node that adds no port");
            Assert.That(_service.CanConnect(_graph, first, first.Output, occupied, occupied.False), Is.True, "Two existing ports");
            Assert.That(_service.CanConnect(_graph, occupied, occupied.Output, first, first.True), Is.False, "A cycle");
            Assert.That(_history.UndoCount, Is.EqualTo(beforeUndo), "Asking changes nothing.");
            Assert.That(input.Items, Is.Empty);
            Assert.That(output.Items, Is.Empty);
            Assert.That(_service.TryConnect(_graph, input, null, first, first.True), Is.EqualTo(NodeConnectOutcome.PortAdded));
        });
    }

    [TestCase(false)]
    [TestCase(true)]
    public void TryConnect_RejectsWrongSideOrMissingTypeBeforeCallingTheDynamicNode(bool typeless)
    {
        var node = new RecordingGroupInput();
        var other = new SwitchNode();
        var typelessInput = new TypelessInput();
        other.Items.Add(typelessInput);
        _graph.Nodes.AddRange([node, other]);
        INodePort mate = typeless ? typelessInput : other.Output;

        NodeConnectionRejection rejection = NodeGraphMutationService.CheckAddPort(_graph, node, mate, grownOnOutputSide: typeless);
        bool canConnect = _service.CanConnect(_graph, node, null, other, mate);
        NodeConnectOutcome outcome = _service.TryConnect(_graph, node, null, other, mate);

        Assert.Multiple(() =>
        {
            Assert.That(rejection, Is.EqualTo(typeless ? NodeConnectionRejection.NoPortType : NodeConnectionRejection.WrongSide));
            Assert.That(canConnect, Is.False);
            Assert.That(outcome, Is.EqualTo(NodeConnectOutcome.None));
            Assert.That(node.AddPortCalls, Is.Zero);
            Assert.That(_graph.AllConnections, Is.Empty);
        });
    }

    [Test]
    public void TryConnect_ANewPortThatClosesACycle_IsRefused()
    {
        var layer = new LayerInputNode();
        var brush = new SolidColorBrush();
        var brushOutput = new LayerInputNode.LayerInputPort<Brush>();
        brushOutput.SetupProperty("Brush");
        brushOutput.Property!.SetValue(brush);
        layer.Items.Add(brushOutput);
        var source = new SwitchNode();
        _graph.Nodes.AddRange([layer, source]);
        // The brush's properties are inputs of the layer node, which then consumes the switch.
        _graph.Connect(layer.NestedInputPorts.Single(p => ReferenceEquals(p.Property!.GetEngineProperty(), brush.Color)), source.Output);
        INodePort opacity = layer.NestedInputPorts.Single(p => ReferenceEquals(p.Property!.GetEngineProperty(), brush.Opacity));
        _history.Commit("Seed");
        int beforeUndo = _history.UndoCount;

        Assert.Multiple(() =>
        {
            Assert.That(_service.CanConnect(_graph, layer, null, source, source.True), Is.False);
            Assert.That(_service.TryConnect(_graph, layer, null, source, source.True), Is.EqualTo(NodeConnectOutcome.None));
            Assert.That(_service.CanConnect(_graph, layer, null, layer, opacity), Is.False, "Its own input");
            Assert.That(_service.TryConnect(_graph, layer, null, layer, opacity), Is.EqualTo(NodeConnectOutcome.None));
            Assert.That(layer.Items, Has.Count.EqualTo(1));
            Assert.That(_graph.AllConnections, Has.Count.EqualTo(1));
            Assert.That(_history.UndoCount, Is.EqualTo(beforeUndo));
        });
    }

    [Test]
    public void TryConnect_BranchesThatMeetAgain_AreNotACycle()
    {
        var source = new SwitchNode();
        var left = new SwitchNode();
        var right = new SwitchNode();
        var sink = new SwitchNode();
        _graph.Nodes.AddRange([source, left, right, sink]);
        _graph.Connect(left.True, source.Output);
        _graph.Connect(right.True, source.Output);
        _graph.Connect(sink.True, left.Output);
        _history.Commit("Seed");

        Assert.That(_service.TryConnect(_graph, right, right.Output, sink, sink.False),
            Is.EqualTo(NodeConnectOutcome.Connected));
