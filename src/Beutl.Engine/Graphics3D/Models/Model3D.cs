using System.Collections.Immutable;
using System.ComponentModel.DataAnnotations;
using System.Numerics;
using Beutl.Editor;
using Beutl.Engine;
using Beutl.Graphics3D.Materials;
using Beutl.Graphics3D.Meshes;
using Beutl.Graphics3D.Textures;
using Beutl.Language;
using Beutl.Media.Source;
using Beutl.Serialization;

namespace Beutl.Graphics3D.Models;

/// <summary>
/// A 3D object that renders a model loaded from a file.
/// </summary>
[Display(Name = nameof(GraphicsStrings.Model3D), ResourceType = typeof(GraphicsStrings))]
public sealed partial class Model3D : Group3D
{
    private bool _deserializing;
    private bool _initialImportPending = true;
    private bool _scaleIsAutomatic = true;
    private bool _settingScale;

    public Model3D()
    {
        ScanProperties<Model3D>();
        // Model files are usually authored in meters; show one meter as 100 px.
        Scale.Value = new System.Numerics.Vector3(100);
        Source.ValueChanged += (_, _) =>
        {
            bool applyFileUnits = _initialImportPending;
            _initialImportPending = false;
            SourceChanged(useFileUnits: applyFileUnits);
        };
        if (Scale is AnimatableProperty<Vector3> scaleProperty)
        {
            scaleProperty.ValueAssigned += (_, _) =>
            {
                if (!_settingScale)
                {
                    _scaleIsAutomatic = false;
                }
            };
        }
    }

    /// <summary>
    /// Gets the model source to load.
    /// </summary>
    [Display(Name = nameof(GraphicsStrings.Source), ResourceType = typeof(GraphicsStrings))]
    public IExpressionProperty<ModelSource?> Source { get; } = Property.CreateExpression<ModelSource?>(null);

    public override void Deserialize(ICoreSerializationContext context)
    {
        _deserializing = true;
        try
        {
            base.Deserialize(context);
        }
        finally
        {
            _deserializing = false;
        }
    }

    internal void SourceChanged() => SourceChanged(useFileUnits: false);

    internal void SourceChanged(bool useFileUnits)
    {
        // History restores the recorded children along with Source. Regenerating
        // them here would replay the collection edits twice and lose their IDs.
        if (_deserializing || HistoryReplay.IsActive)
            return;

        Children.Clear();
        if (Source.Value is not { HasUri: true } source)
            return;
        // One centimeter is one pixel. Scale the whole import, including animated positions
        // and the world transform used to place cameras and lights. Relinks keep the saved scale.
        if (useFileUnits)
        {
            _initialImportPending = false;
            ApplyInitialFileUnits();
        }
        if (source.RootNode is { } root)
            AddNodeObjects(source, root);
        else
            SynchronizeSourceGeometry();
    }

    // Applies the scale of the first source, or the default 100 px for models authored in meters,
    // without clearing supplied children. Only an untouched automatic scale changes.
    internal void ApplyInitialFileUnits()
    {
        if (!_scaleIsAutomatic)
        {
            return;
        }

        _settingScale = true;
        try
        {
            Scale.Value = new Vector3(Source.Value?.FbxCentimetersPerUnit ?? 100);
        }
        finally
        {
            _settingScale = false;
        }
    }

    internal void SynchronizeSourceGeometry()
    {
        if (Source.Value is not { } source) return;
        var groups = new List<Group3D>();
        var meshEntries = new List<(MeshObject3D Child, Group3D Owner)>();
        CollectDescendants(this, groups, meshEntries);
        (MeshObject3D Child, Group3D Owner)[] imported = [.. meshEntries.Where(entry => Origin(entry.Child) >= 0)];
        MeshObject3D?[] matches = MatchMeshes(source, [.. imported.Select(entry => entry.Child)]);
        foreach (var (child, owner) in imported)
        {
            if (!matches.Contains(child))
                owner.Children.Remove(child);
        }

        for (int i = 0; i < matches.Length; i++)
        {
            MeshObject3D child = matches[i] ?? new MeshObject3D();
            if (child.Mesh.Value is not ModelMesh mesh)
            {
                mesh = new ModelMesh();
                child.Mesh.Value = mesh;
            }
            MeshData data = mesh.IsLocal ? source.GetLocalMeshData(i) : source.GetMeshData(i);
            mesh.Vertices.Value = mesh.IsLocal
                ? data.Vertices
                : KeepLaidDown(source, mesh.Vertices.Value, data.Vertices);
            mesh.Indices.Value = data.Indices;
            mesh.SourceChildId = child.Id.Value;
            mesh.SourceMeshIndex = i;
            mesh.SourceNode = source.GetMeshNode(i);
            // A new child is filled in before it is added, so history records only the addition.
            if (matches[i] == null)
            {
                ApplyName(child, MeshName(source, i));
                if (data.MaterialIndex >= 0 && data.MaterialIndex < source.MaterialCount)
                    child.Material.Value = CreateMaterial(source.GetMaterialData(data.MaterialIndex));
                Children.Add(child);
            }
        }
    }

    // Older versions laid FBX and 3DS files with Z as the up axis down. Their parts stay so, because the user may have
    // turned the model back up.
    private static ImmutableArray<Vertex3D> KeepLaidDown(
        ModelSource source, ImmutableArray<Vertex3D> saved, ImmutableArray<Vertex3D> vertices)
    {
        if (saved.Length != vertices.Length || !source.HasUri
            || Path.GetExtension(source.Uri.LocalPath).ToLowerInvariant() is not (".fbx" or ".3ds"))
            return vertices;

        ImmutableArray<Vertex3D> laidDown =
        [
            .. vertices.Select(vertex => new Vertex3D(
                LayDown(vertex.Position),
                LayDown(vertex.Normal),
                vertex.TexCoord,
                new Vector4(LayDown(vertex.Tangent.AsVector3()), vertex.Tangent.W))),
        ];
        return saved.Zip(laidDown).All(pair => Vector3.Distance(pair.First.Position, pair.Second.Position)
                <= 1e-4f * MathF.Max(1f, pair.Second.Position.Length()))
            ? laidDown
            : vertices;

        static Vector3 LayDown(Vector3 value) => new(value.X, value.Z, -value.Y);
    }

    // The index of the file's mesh that the child shows, or -1 when it was not imported.
    private static int Origin(MeshObject3D child)
        => child.Mesh.Value is ModelMesh mesh && mesh.SourceChildId == child.Id.Value ? mesh.SourceMeshIndex : -1;

    // The child for each mesh of the file, or null where there is none.
    private MeshObject3D?[] MatchMeshes(ModelSource source, MeshObject3D[] imported)
    {
        var matches = new MeshObject3D?[source.MeshCount];
        if (imported.Length == 0)
        {
            // Legacy scenes have no provenance. Position matching is best-effort;
            // keep unmarked surplus children rather than deleting possible user edits.
            MeshObject3D[] direct = [.. Children.OfType<MeshObject3D>()];
            for (int i = 0; i < Math.Min(direct.Length, matches.Length); i++)
                matches[i] = direct[i];
            return matches;
        }

        var indices = Enumerable.Range(0, source.MeshCount).ToDictionary(source.GetMeshNode);
        var unmatched = new List<MeshObject3D>();
        foreach (MeshObject3D child in imported)
        {
            if (SourceNode(child) is { } node && indices.TryGetValue(node, out int index) && matches[index] == null)
                matches[index] = child;
            else
                unmatched.Add(child);
        }

        // Without a single node in common, only the order is left to go by, as for children saved without their node.
        bool byOrder = unmatched.Count == imported.Length;
        foreach (MeshObject3D child in unmatched)
        {
            int index = Origin(child);
            if (!byOrder && SourceNode(child) != null)
            {
                // A node with another name is the same one when it kept its shape. Another shape would not fit into
                // the place of this child.
                index = Enumerable.Range(0, matches.Length).Prepend(index)
                    .FirstOrDefault(i => i < matches.Length && matches[i] == null && HasShape(child, source, i), matches.Length);
            }

            if (index < matches.Length)
                matches[index] ??= child;
        }

        return matches;

        static string? SourceNode(MeshObject3D child) => ((ModelMesh)child.Mesh.Value!).SourceNode;

        static bool HasShape(MeshObject3D child, ModelSource source, int index)
        {
            var mesh = (ModelMesh)child.Mesh.Value!;
            MeshData data = source.GetLocalMeshData(index);
            if (data.Vertices.Length != mesh.Vertices.Value.Length) return false;
            if (!mesh.IsLocal) data = source.GetMeshData(index);
            return data.Vertices.Select(vertex => vertex.Position)
                .SequenceEqual(mesh.Vertices.Value.Select(vertex => vertex.Position));
        }
    }

    internal Action CaptureGeometryRollback()
    {
        var groups = new List<Group3D>();
        var meshEntries = new List<(MeshObject3D Child, Group3D Owner)>();
        CollectDescendants(this, groups, meshEntries);
        var groupStates = groups.Select(group => (Group: group, Children: group.Children.ToArray())).ToArray();
        var meshes = meshEntries.Select(entry => entry.Child).Select(child =>
            (Child: child, Mesh: child.Mesh.Value,
                Vertices: (child.Mesh.Value as ModelMesh)?.Vertices.Value,
                Indices: (child.Mesh.Value as ModelMesh)?.Indices.Value,
                Origin: (child.Mesh.Value as ModelMesh)?.SourceChildId,
                Index: (child.Mesh.Value as ModelMesh)?.SourceMeshIndex,
                Node: (child.Mesh.Value as ModelMesh)?.SourceNode,
                Local: (child.Mesh.Value as ModelMesh)?.IsLocal ?? false)).ToArray();
        return () =>
        {
            foreach (var (group, children) in groupStates)
            {
                group.Children.Clear();
                foreach (var child in children) group.Children.Add(child);
            }
            foreach (var state in meshes)
            {
                state.Child.Mesh.Value = state.Mesh;
                if (state.Mesh is ModelMesh mesh)
                {
                    mesh.Vertices.Value = state.Vertices!.Value;
                    mesh.Indices.Value = state.Indices!.Value;
                    mesh.SourceChildId = state.Origin!.Value;
                    mesh.SourceMeshIndex = state.Index!.Value;
                    mesh.SourceNode = state.Node;
                    mesh.IsLocal = state.Local;
                }
            }
        };
    }

    private static void CollectDescendants(
        Group3D group, List<Group3D> groups, List<(MeshObject3D Child, Group3D Owner)> meshes)
    {
        groups.Add(group);
        foreach (Object3D child in group.Children)
        {
            if (child is MeshObject3D mesh)
                meshes.Add((mesh, group));
            else if (child is Group3D childGroup and not Model3D)
                CollectDescendants(childGroup, groups, meshes);
        }
    }

    private void AddNodeObjects(ModelSource source, ModelNode root)
    {
        // Each is complete before it is added, so history records only the additions.
        foreach (ModelNodePlan plan in CreateNodePlans(source, root))
            Children.Add(CreateNodeObject(source, plan));
    }

    /// <param name="MeshIndex">The mesh that the object shows, or -1 for a group.</param>
    private sealed record ModelNodePlan(ModelNode Node, int MeshIndex, ImmutableArray<ModelNodePlan> Children);

    private static ImmutableArray<ModelNodePlan> CreateNodePlans(ModelSource source, ModelNode root)
    {
        if (CreateNodePlan(source, root) is not { } result)
            return [];

        // The model itself already groups what the file has at its top.
        return result.MeshIndex < 0 && HasNoEffect(result.Node) && GroupName(source, result.Node) == null
            ? result.Children
            : [result];
    }

    // The object of a node with everything below it, or null when there is no mesh.
    private static ModelNodePlan? CreateNodePlan(ModelSource source, ModelNode node)
    {
        var childPlans = new List<ModelNodePlan>();
        foreach (ModelNode childNode in node.Children)
        {
            if (CreateNodePlan(source, childNode) is { } childPlan)
                childPlans.Add(childPlan);
        }
        if (node.MeshIndices.Length == 0 && childPlans.Count == 0)
            return null;
