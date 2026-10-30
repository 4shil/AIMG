using System.Collections.Specialized;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using Beutl.Editor;
using Beutl.Graphics.Rendering;
using Beutl.Graphics.Shaders;
using Beutl.Language;
using Beutl.NodeGraph.Composition;
using Beutl.NodeGraph.Nodes.Group;
using Beutl.Serialization;

namespace Beutl.NodeGraph.Nodes.Shaders;

/// <summary>Which iteration of a loop is being evaluated.</summary>
/// <param name="Time">Seconds on the node's own clock, like <see cref="Utilities.TimeNode"/>.</param>
internal readonly record struct ShaderLoopStep(int Index, int Count, double Time, double Delta);

/// <summary>A group that runs repeatedly: each state output feeds the state input of the same position.</summary>
/// <remarks>Evaluating the group only builds wire values, so the loop needs no recording of its own. What
/// its outputs carry is recorded when something asks for them, through one value per iteration.</remarks>
public abstract partial class ShaderLoopNode : GroupNode, IShaderPictureOwner
{
    private ShaderErrorReports? _errors;

    private protected ShaderLoopNode()
    {
        var input = new ShaderLoopInput();
        var output = new ShaderLoopOutput();
        var info = new ShaderLoopInfoNode();
        var state = new GroupInput.GroupInputPort<ShaderGraphValue<ShaderImage>>
        {
            Name = { Value = "Image" },
            Display = { Value = ShaderPortDisplays.Get("Image") }
        };
        var next = new GroupOutput.GroupOutputPort<ShaderGraphValue<ShaderImage>>
        {
            Name = { Value = "Image" },
            Display = { Value = ShaderPortDisplays.Get("Image") }
        };
        input.Items.Add(state);
        output.Items.Add(next);
        Group.Value.Nodes.Add(input);
        Group.Value.Nodes.Add(output);
        Group.Value.Nodes.Add(info);
        input.Position.Value = (20, 20);
        info.Position.Value = (20, 200);
        output.Position.Value = (360, 20);
        MirrorBoundaryPorts();
    }

    public NodeMonitor<string?> Error { get; private protected set; } = null!;

    private ShaderErrorReports Errors => _errors ??= new ShaderErrorReports(Error);

    void IShaderPictureOwner.ReportPictureFailure(object picture, string? message) => Errors.ReportPicture(picture, message);

    void IShaderPictureOwner.WithdrawPictureFailure(object picture) => Errors.WithdrawPicture(picture);

    public override void Deserialize(ICoreSerializationContext context)
    {
        // What the constructor mirrored belongs to the group the save is about to replace.
        int mirrored = Items.Count - FixedPortCount;
        if (mirrored > 0) Items.RemoveRange(0, mirrored);
        base.Deserialize(context);
    }

    /// <summary>Whether a node inside holds pictures, which stay the same render node from one evaluation to the next.</summary>
    /// <remarks>One set of such nodes would be every iteration's picture at once, and the next iteration would take
    /// the last one's picture as its own input, so these iterations each need their own.</remarks>
    private static bool HoldsPictures(GraphGroup group)
        => group.EnumerateGraphs()
            .SelectMany(graph => graph.Nodes)
            .SelectMany(node => node.EnumerateMembers())
            .Any(member => member.AssociatedType is { } type && typeof(RenderNode).IsAssignableFrom(type));

    /// <summary>The states whose next value can lead back to the last one without passing a picture.</summary>
    /// <remarks>Recording such a state records the one before it, and so on back through every iteration, unless the
    /// loop records them in order first. A way back through a picture stops there: the picture records its own
    /// graph. The search follows wires into and out of groups inside; a loop inside could hide either, so reaching
    /// one counts as a way back.</remarks>
    private static bool[] ChainedStates(GraphGroup group, int count)
    {
        var sources = new Dictionary<IInputPort, List<IOutputPort>>(ReferenceEqualityComparer.Instance);
        foreach (Connection connection in group.EnumerateGraphs().SelectMany(graph => graph.AllConnections))
        {
            if (connection.Input.Value.Value is not IInputPort input || connection.Output.Value.Value is not IOutputPort output)
                continue;
            if (!sources.TryGetValue(input, out List<IOutputPort>? list))
                sources.Add(input, list = []);
            list.Add(output);
        }

        var chained = new bool[count];
        if (group.Output.Value is not { } loopOutput) return chained;
        for (int i = 0; i < count && i < loopOutput.Items.Count; i++)
        {
            if (loopOutput.Items[i] is not IInputPort start) continue;
            var visited = new HashSet<IInputPort>(ReferenceEqualityComparer.Instance);
            var pending = new Stack<IInputPort>();
            pending.Push(start);
            while (!chained[i] && pending.TryPop(out IInputPort? port))
            {
                if (!visited.Add(port)) continue;
                if (port.AssociatedType is { } type && typeof(RenderNode).IsAssignableFrom(type)) continue;
                if (!sources.TryGetValue(port, out List<IOutputPort>? outputs)) continue;
                foreach (IOutputPort output in outputs)
                {
                    // A picture's producer is a picture too, whatever its other inputs read.
                    if (output.AssociatedType is { } produced && typeof(RenderNode).IsAssignableFrom(produced)) continue;
                    GraphNode? node = output.FindHierarchicalParent<GraphNode>();
                    if (node is ShaderLoopInput || node is ShaderLoopNode)
                    {
                        chained[i] = true;
                        break;
                    }

                    if (node is GroupNode inner)
                    {
                        // Out of a group: on from what reaches its way out inside.
                        int index = inner.Items.IndexOf(output);
                        if (inner.Group.Value.Output.Value is { } boundary && index >= 0 && index < boundary.Items.Count
                            && boundary.Items[index] is IInputPort inside)
                            pending.Push(inside);
                        continue;
                    }

                    if (node is GroupInput groupInput)
                    {
                        // Into a group: on from what reaches the group's own input outside.
                        if (groupInput.FindHierarchicalParent<GraphGroup>()?.HierarchicalParent is GroupNode owner)
                        {
                            int index = groupInput.Items.IndexOf(output) + (owner.Group.Value.Output.Value?.Items.Count ?? 0);
                            if (index >= 0 && index < owner.Items.Count && owner.Items[index] is IInputPort outside)
                                pending.Push(outside);
                        }

                        continue;
                    }

                    if (node == null) continue;
                    foreach (IInputPort next in node.EnumerateMembers().OfType<IInputPort>())
                        pending.Push(next);
                }
            }
        }

        return chained;
    }

    public partial class Resource
    {
        // Far past what a frame can render; the check exists so a mistyped time reports instead of hanging.
        private const int MaximumSteps = 100_000;

        // The graphs of the iterations after the first, which uses the group's own, when the body holds pictures.
        private readonly List<GraphSnapshot> _stepSnapshots = [];
        private bool _stepTopologyChanged;

        public override void Initialize(GraphCompositionContext context)
        {
            base.Initialize(context);
            RequireOriginal().Group.Value.TopologyChanged += OnStepTopologyChanged;
        }

        public override void Uninitialize()
        {
            RequireOriginal().Group.Value.TopologyChanged -= OnStepTopologyChanged;
            TrimStepSnapshots(0);
            base.Uninitialize();
        }

        // An edit raises this on the document thread while a render may be growing or trimming the list, so only the
        // render thread, which owns the list, marks the snapshots.
        private void OnStepTopologyChanged(object? sender, EventArgs e) => Volatile.Write(ref _stepTopologyChanged, true);

        private GraphSnapshot StepSnapshot(GraphSnapshot first, int index, GraphGroup group, GraphCompositionContext context)
        {
            if (index == 0) return first;
            if (Interlocked.Exchange(ref _stepTopologyChanged, false))
            {
                foreach (GraphSnapshot built in _stepSnapshots)
                    built.MarkDirty();
            }

            while (_stepSnapshots.Count < index)
                _stepSnapshots.Add(new GraphSnapshot());
            GraphSnapshot snapshot = _stepSnapshots[index - 1];
            snapshot.Build(group, context);
            return snapshot;
        }

        private void TrimStepSnapshots(int count)
        {
            for (int i = _stepSnapshots.Count - 1; i >= count; i--)
            {
                GraphSnapshot snapshot = _stepSnapshots[i];
                _stepSnapshots.RemoveAt(i);
                snapshot.Dispose();
            }
        }

        /// <summary>The iterations to evaluate, or null with a message for a request that cannot run.</summary>
        private protected abstract ShaderLoopStep[]? GetSteps(GraphCompositionContext context, out string? error);

        private protected static string TooManySteps(long count)
            => string.Format(NodeGraphStrings.ShaderError_TooManySteps, count, MaximumSteps);

        private protected static bool IsTooMany(long count) => count > MaximumSteps;

        public override void Update(GraphCompositionContext context)
        {
            ShaderLoopNode node = RequireOriginal();
            if (InnerSnapshot is not { } snapshot) return;

            GraphGroup group = node.Group.Value;
            snapshot.Build(group, context);
            GroupInput? inputNode = group.Input.Value;
            GroupOutput? outputNode = group.Output.Value;
            int inputCount = Math.Min(inputNode?.Items.Count ?? 0, MirroredInputValues.Length);
            int outputCount = MirroredOutputCount;

            var states = new IItemValue[inputCount];
            for (int i = 0; i < inputCount; i++)
            {
                states[i] = inputNode!.Items[i].CreateItemValue();
                states[i].PropagateFrom(MirroredInputValues[i]);
            }

            ShaderLoopStep[]? steps = GetSteps(context, out string? error);
            node.Errors.ReportOwn(error);
            bool ownGraphs = HoldsPictures(group);
            // Sharing one graph, a state's next value is recorded only through the wires, so all are recorded in order.
            bool[] chained = ownGraphs ? ChainedStates(group, Math.Min(inputCount, outputCount)) : [];
            TrimStepSnapshots(ownGraphs && steps != null ? Math.Max(steps.Length - 1, 0) : 0);
            try
            {
                var ordered = new List<IShaderGraphValue>();
                if (steps is { Length: > 0 })
                {
                    var stepContext = new GraphCompositionContext(context.Time)
                    {
                        Resource = this,
                        Snapshot = context.Snapshot,
                        Outer = context.Outer
                    };
                    stepContext.Inherit(context);
                    // A pass can run at a time of its own, so the one on screen is pinned before it moves.
                    stepContext.DisplayTime = context.DisplayedTime;
                    GraphSnapshot current = snapshot;
                    int outputSlot = -1;
                    for (int index = 0; index < steps.Length; index++)
                    {
                        ShaderLoopStep step = steps[index];
                        if (index == 0 || ownGraphs)
                        {
                            current = ownGraphs ? StepSnapshot(snapshot, index, group, context) : snapshot;
                            outputSlot = current.FindSlotIndex(outputNode);
                            var inputResource = current.GetResource(current.FindSlotIndex(inputNode)) as GroupInput.Resource;
                            inputResource?.OuterInputValues = states;
                        }

                        stepContext.Time = StepTime(node, context, step);
                        stepContext.LoopStep = step;
