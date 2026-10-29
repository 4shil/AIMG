using System.Diagnostics;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using Beutl.Collections;
using Beutl.Composition;
using Beutl.Extensibility;
using Beutl.Graphics.Rendering;
using Beutl.Logging;
using Beutl.NodeGraph.Nodes;
using Microsoft.Extensions.Logging;

namespace Beutl.NodeGraph.Composition;

public sealed class GraphSnapshot : IDisposable
{
    private GraphNode.Resource[] _resources = [];
    private GraphCompositionContext[] _contexts = [];
    private ConnectionSnapshot[] _connections = [];
    // The statuses of _connections that evaluation found, and those last posted to the document thread.
    private EvaluatedConnectionStatus[] _statuses = [];
    private EvaluatedConnectionStatus[] _postedStatuses = [];
    private readonly Dictionary<(int, int), List<int>> _outputConnectionMap = new();
    private readonly Dictionary<(int, int), List<int>> _inputConnectionMap = new();
    private readonly HashSet<(int, int)> _connectedInputs = [];
    private readonly Dictionary<(int, int), OutputPicture> _outputPictures = new();
    // Counts changes: one made while a build runs, from another thread, is then built the next time.
    private int _changes = 1;
    private int _builtChanges;
    private int _resourceCount;
    private int _initializedResourceCount;
    private int _lifecycleInProgress;

    // The app posts the Connection.Status writes to the UI thread, which owns the document (#2873).
    internal static Action<Action>? PostToDocumentThread { get; set; }

    public void MarkDirty() => Interlocked.Increment(ref _changes);

    public void Build(GraphModel model, CompositionContext context)
    {
        if (Interlocked.CompareExchange(ref _lifecycleInProgress, 1, 0) != 0)
            throw new InvalidOperationException("A graph snapshot lifecycle operation is already in progress.");
        try
        {
            BuildCore(model, context);
        }
        finally
        {
            Interlocked.Exchange(ref _lifecycleInProgress, 0);
        }
    }

    private void BuildCore(GraphModel model, CompositionContext context)
    {
        foreach (GraphNode node in model.Nodes)
            _ = node.NestedInputPorts;
        int changes = Volatile.Read(ref _changes);
        if (changes == _builtChanges) return;

        Uninitialize();

        // Rejected edges retain their connections, but must not leave an old expression value
        // overriding the property's local value or animation. Restore valid expressions before
        // creating resources so recovered connections can supply their values again.
        foreach (GraphNode node in model.Nodes)
        {
            foreach (IInputPort input in node.GetConnectedInputs())
            {
                if (input is IConnectionExpressionController expression)
                    expression.UpdateExpression(node.CanConnectInput(input));
            }
        }

        int nodeCount = model.Nodes.Count;
        if (nodeCount == 0)
        {
            _builtChanges = changes;
            return;
        }

        var (inDegree, adjacency) = BuildAdjacencyAndInDegree(model.Nodes);

        var sorted = TopologicalSort(inDegree, adjacency);

        if (sorted.Count != nodeCount)
        {
            Log.CreateLogger<GraphSnapshot>().LogWarning("Node graph contains a cycle; {Count} blocked nodes were skipped.", nodeCount - sorted.Count);
        }

        try
        {
            var nodeToResourceIndex = BuildResourcesAndContexts(sorted, context);

            var connectionList = BuildConnectionSnapshots(model.AllConnections, nodeToResourceIndex);

            BuildInputConnectionMap(connectionList);

            InitializeResources();

            _builtChanges = changes;
        }
        catch (Exception ex)
        {
            Uninitialize(ExceptionDispatchInfo.Capture(ex));
            throw;
        }
    }

    private (Dictionary<GraphNode, int> inDegree, Dictionary<GraphNode, List<GraphNode>> adjacency) BuildAdjacencyAndInDegree(
        ICoreList<GraphNode> nodes)
    {
        int nodeCount = nodes.Count;
        var inDegree = new Dictionary<GraphNode, int>(nodeCount);
        var adjacency = new Dictionary<GraphNode, List<GraphNode>>(nodeCount);

        foreach (GraphNode node in nodes)
        {
            inDegree[node] = 0;
            adjacency[node] = [];
        }

        foreach (GraphNode node in nodes)
        {
            foreach (INodeMember item in node.EnumerateMembers())
            {
                // Retained invalid inputs must not create dependencies that block valid nodes.
                if (item is IInputPort input && !node.CanConnectInput(input)) continue;
                if (item is IListInputPort listInputPort)
                {
                    foreach (var connection in listInputPort.Connections)
                    {
                        AddEdge(
                            connection.Value?.Output.Value.Value?.FindHierarchicalParent<GraphNode>(),
                            node);
                    }
                }
                else if (item is IInputPort inputNodePort
                         && inputNodePort.Connection.Value.Value?.Output.Value.Value is { } outputNodePort)
                {
                    AddEdge(outputNodePort.FindHierarchicalParent<GraphNode>(), node);
                }
            }
        }

        return (inDegree, adjacency);

        void AddEdge(GraphNode? upstream, GraphNode downstream)
        {
            if (upstream != null && inDegree.ContainsKey(upstream))
            {
                adjacency[upstream].Add(downstream);
                inDegree[downstream]++;
            }
        }
    }

    private static List<GraphNode> TopologicalSort(
        Dictionary<GraphNode, int> inDegree,
        Dictionary<GraphNode, List<GraphNode>> adjacency)
    {
        var queue = new Queue<GraphNode>();
        var sorted = new List<GraphNode>(inDegree.Count);

        foreach (var (node, degree) in inDegree)
        {
            if (degree == 0)
                queue.Enqueue(node);
        }

        while (queue.Count > 0)
        {
            GraphNode current = queue.Dequeue();
            sorted.Add(current);

            foreach (GraphNode downstream in adjacency[current])
            {
                if (--inDegree[downstream] == 0)
                    queue.Enqueue(downstream);
            }
        }

        return sorted;
    }

    private Dictionary<GraphNode, int> BuildResourcesAndContexts(List<GraphNode> sorted, CompositionContext context)
    {
        var nodeToResourceIndex = new Dictionary<GraphNode, int>(sorted.Count);
        _resources = new GraphNode.Resource[sorted.Count];
        _contexts = new GraphCompositionContext[sorted.Count];

        for (int i = 0; i < sorted.Count; i++)
        {
            GraphNode node = sorted[i];
            nodeToResourceIndex[node] = i;

            INodeMember[] members = node.EnumerateMembers().ToArray();
            var itemIndexMap = new Dictionary<INodeMember, int>(members.Length);
            var itemValues = new IItemValue[members.Length];
            int itemValueCount = 0;
            GraphNode.Resource resource;
            try
            {
                for (int j = 0; j < members.Length; j++)
                {
                    INodeMember item = members[j];
                    itemIndexMap[item] = j;
                    itemValues[j] = item.CreateItemValue();
                    itemValueCount++;
                }

                resource = node.ToResource(context);
            }
            catch
            {
                ExceptionDispatchInfo? cleanupFailure = null;
                DisposeItemValues(itemValues, itemValueCount, ref cleanupFailure);
                throw;
            }

            resource.SlotIndex = i;
            resource.ItemValues = itemValues;
            resource.Members = members;
            resource.ItemIndexMap = itemIndexMap;
            _resources[i] = resource;
            _resourceCount++;

            _contexts[i] = new GraphCompositionContext(context.Time) { Resource = resource, Snapshot = this };
            _contexts[i].Inherit(context);
        }

        return nodeToResourceIndex;
    }

    private List<ConnectionSnapshot> BuildConnectionSnapshots(
        IEnumerable<Connection> allConnections,
        Dictionary<GraphNode, int> nodeToResourceIndex)
    {
        var connectionList = new List<ConnectionSnapshot>();
        List<(Connection, EvaluatedConnectionStatus)>? rejected = null;

        foreach (Connection connection in allConnections)
        {
            if (connection.Output.Value.Value is not { } outputSock
                || connection.Input.Value.Value is not { } inputSock)
                continue;

            GraphNode? outputNode = outputSock.FindHierarchicalParent<GraphNode>();
            GraphNode? inputNode = inputSock.FindHierarchicalParent<GraphNode>();

            if (outputNode == null || inputNode == null
                                   || !nodeToResourceIndex.TryGetValue(outputNode, out int outputResourceIdx)
                                   || !nodeToResourceIndex.TryGetValue(inputNode, out int inputResourceIdx))
            {
                (rejected ??= []).Add((connection, new(ConnectionStatus.Error)));
                continue;
            }

            if (inputSock is IInputPort input && !inputNode.CanConnectInput(input))
            {
                (rejected ??= []).Add((connection, new(ConnectionStatus.Error)));
                continue;
            }

            var outputResource = _resources[outputResourceIdx];
            var inputResource = _resources[inputResourceIdx];

            if (!outputResource.ItemIndexMap.TryGetValue((INodeMember)outputSock, out int outputItemIdx)
                || !inputResource.ItemIndexMap.TryGetValue((INodeMember)inputSock, out int inputItemIdx))
                continue;

            int connIdx = connectionList.Count;
            connectionList.Add(new ConnectionSnapshot
            {
                OutputSlotIndex = outputResourceIdx,
                OutputItemIndex = outputItemIdx,
                InputSlotIndex = inputResourceIdx,
                InputItemIndex = inputItemIdx,
                OriginalConnection = connection
            });

            var key = (outputResourceIdx, outputItemIdx);
            if (!_outputConnectionMap.TryGetValue(key, out var connIndices))
            {
                connIndices = [];
                _outputConnectionMap[key] = connIndices;
            }

            connIndices.Add(connIdx);

            _connectedInputs.Add((inputResourceIdx, inputItemIdx));
        }

        _connections = connectionList.ToArray();
        _statuses = new EvaluatedConnectionStatus[_connections.Length];
        _postedStatuses = new EvaluatedConnectionStatus[_connections.Length];
        if (rejected != null)
            PostStatuses(rejected);
        return connectionList;
    }

    private void BuildInputConnectionMap(List<ConnectionSnapshot> connectionList)
    {
        var connectionToIndex = new Dictionary<Connection, int>();
        for (int i = 0; i < connectionList.Count; i++)
        {
            connectionToIndex[connectionList[i].OriginalConnection] = i;
        }

        for (int resourceIdx = 0; resourceIdx < _resources.Length; resourceIdx++)
        {
            GraphNode node = _resources[resourceIdx].RequireOriginal();
            for (int itemIdx = 0; itemIdx < _resources[resourceIdx].Members.Length; itemIdx++)
            {
                var item = _resources[resourceIdx].Members[itemIdx];
                if (item is IListInputPort listNodePort)
                {
                    var key = (resourceIdx, itemIdx);
                    var orderedIndices = new List<int>();

                    foreach (var connRef in listNodePort.Connections)
                    {
                        if (connRef.Value != null
                            && connectionToIndex.TryGetValue(connRef.Value, out int connIdx))
                        {
                            orderedIndices.Add(connIdx);
                        }
                    }

                    if (orderedIndices.Count > 0)
                    {
                        _inputConnectionMap[key] = orderedIndices;
                    }
                }
            }
        }
    }

    private void InitializeResources()
    {
        for (int i = 0; i < _resources.Length; i++)
        {
            _resources[i].BindNodePortValues();
            // Initialize may subscribe before throwing, so its matching cleanup is still needed.
            _initializedResourceCount = i + 1;
            _resources[i].Initialize(_contexts[i]);
        }
    }

    public void Evaluate(CompositionContext context)
    {
        foreach (var ctx in _contexts)
        {
