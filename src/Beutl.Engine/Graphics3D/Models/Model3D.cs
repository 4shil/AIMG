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
