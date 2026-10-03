using System.Collections.Immutable;
using System.Numerics;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Beutl.Engine;
using Beutl.Graphics3D.Gizmo;
using Beutl.Graphics3D.Meshes;
using Beutl.IO;
using Beutl.Logging;
using Beutl.Media;
using Beutl.Serialization;
using Beutl.Utilities;
using Microsoft.Extensions.Logging;
using Silk.NET.Assimp;

namespace Beutl.Graphics3D.Models;

/// <summary>
/// Represents mesh data loaded from a 3D model file.
/// </summary>
internal readonly record struct MeshData(
    ImmutableArray<Vertex3D> Vertices,
    ImmutableArray<uint> Indices,
    int MaterialIndex,
    string? Name
);

/// <summary>
/// Represents material data loaded from a 3D model file.
/// </summary>
/// <param name="BlendOpacity">The opacity of a see-through material, or null for one that is not blended.</param>
internal readonly record struct MaterialData(
    Color Albedo,
    Color Emissive,
    float Metallic,
    float Roughness,
    string? AlbedoMapPath,
    string? NormalMapPath,
    string? MetallicRoughnessMapPath,
    string? EmissiveMapPath,
    string? AOMapPath,
    float AlphaCutoff,
    bool DoubleSided,
    float? BlendOpacity
);

/// <summary>
/// A node of an imported model, in Beutl's space.
/// </summary>
/// <param name="Name">The name the file gives the node, if any.</param>
/// <param name="Rotation">Euler angles in degrees, as <see cref="Object3D.Rotation"/>.</param>
internal sealed record ModelNode(
    string? Name,
    Vector3 Position,
    Vector3 Rotation,
    Vector3 Scale,
    ImmutableArray<int> MeshIndices,
    ImmutableArray<ModelNode> Children)
{
    /// <summary>
    /// What each animation of the file does to the node, or null where it does not move. Empty without a mesh below.
    /// </summary>
    internal ImmutableArray<ModelNodeAnimation?> Animations { get; init; } = [];
}

/// <param name="Time">The time in seconds.</param>
internal readonly record struct ModelAnimationKey(double Time, Vector3 Value);

/// <summary>
/// The key frames of a node as its object takes them, empty for a property that stays at rest.
/// </summary>
internal sealed record ModelNodeAnimation(
    ImmutableArray<ModelAnimationKey> Position,
    ImmutableArray<ModelAnimationKey> Rotation,
    ImmutableArray<ModelAnimationKey> Scale)
{
    internal bool IsEmpty => Position.IsEmpty && Rotation.IsEmpty && Scale.IsEmpty;
}

/// <summary>
/// A source that loads 3D model files using Assimp.
/// </summary>
[JsonConverter(typeof(ModelSourceJsonConverter))]
[SuppressResourceClassGeneration]
public partial class ModelSource : EngineObject, IFileSource
{
    private const string FbxPivotName = "_$AssimpFbx$";
    private static readonly ILogger s_logger = Log.CreateLogger<ModelSource>();
    private Uri? _uri;
    private string? _basePath;
    private static readonly Matrix4x4 s_fromYUp = Matrix4x4.CreateScale(1, -1, -1);
    private static readonly Matrix4x4 s_mirror = Matrix4x4.CreateScale(-1, 1, 1);
    // The vertices in the space of their node, with the matrix that takes them to the model's space.
    private readonly List<(MeshData Local, Matrix4x4 Matrix, string Node)> _meshes = [];
    private readonly List<MaterialData> _materialDataList = [];
    private Matrix4x4 _toYUp = Matrix4x4.Identity;
    private readonly HashSet<string> _dependencies = new(StringComparer.Ordinal);
    private readonly Dictionary<nint, string> _embeddedTextures = [];
    // Several maps and materials can name one file, so a load logs each missing file once.
    private readonly HashSet<string> _missingTextures = new(StringComparer.Ordinal);

    internal IReadOnlyCollection<string> Dependencies => _dependencies;
    internal IReadOnlyCollection<string> MissingTextures => _missingTextures;

    // Null when a position, a rotation and a scale cannot express the nodes of the file.
    internal ModelNode? RootNode { get; private set; }
    internal bool HasNodeTree => RootNode != null;
    // Null when the file has no animations, and null for one without a name.
    internal IReadOnlyList<string?>? AnimationNames { get; private set; }

    public new Uri Uri
    {
        get => _uri ?? throw new InvalidOperationException("URI is not set.");
        protected set
        {
            if (_uri == value) return;
            _uri = value;
            OnPropertyChanged(new System.ComponentModel.PropertyChangedEventArgs(nameof(Uri)));
        }
    }

    public bool HasUri => _uri != null;

    internal float? FbxCentimetersPerUnit { get; private set; }

    /// <summary>
    /// Gets the number of meshes loaded from the model file.
    /// </summary>
    public int MeshCount => _meshes.Count;

    /// <summary>
    /// Gets the number of materials loaded from the model file.
    /// </summary>
    public int MaterialCount => _materialDataList.Count;

    /// <summary>
    /// Gets the mesh data at the specified index with the transforms of its nodes applied.
    /// </summary>
    internal MeshData GetMeshData(int index) => BakeMesh(_meshes[index].Local, _meshes[index].Matrix);

    /// <summary>
    /// Gets the mesh data at the specified index in the space of its node.
    /// </summary>
    internal MeshData GetLocalMeshData(int index) => _meshes[index].Local;

    /// <summary>
    /// Gets the names of the nodes that lead to the mesh at the specified index, different for every mesh.
    /// </summary>
    internal string GetMeshNode(int index) => _meshes[index].Node;

    internal static string? CleanMeshName(string? name, string? path)
        => IsGeneratedName(name, path, isRoot: false) ? null : name;

    /// <summary>
    /// Gets the material data at the specified index.
    /// </summary>
    internal MaterialData GetMaterialData(int index) => _materialDataList[index];

    /// <summary>
    /// Reads a 3D model from the specified URI using Assimp.
    /// </summary>
    public void ReadFrom(Uri uri)
    {
        Uri = uri;
        _meshes.Clear();
        RootNode = null;
        FbxCentimetersPerUnit = null;
        AnimationNames = null;
        _cameras.Clear();
        _lights.Clear();
        _materialDataList.Clear();
        _dependencies.Clear();
        _embeddedTextures.Clear();
        _missingTextures.Clear();

        string path = uri.LocalPath;
        if (!System.IO.File.Exists(path))
            throw new FileNotFoundException($"Model file not found: {path}");

        _basePath = System.IO.Path.GetDirectoryName(path);
        LoadWithAssimp(path);
        RaiseEdited();
    }

    internal void RelinkFrom(ModelSource loaded)
    {
        Uri = loaded.Uri;
        _basePath = loaded._basePath;
        _toYUp = loaded._toYUp;
        _meshes.Clear();
        _meshes.AddRange(loaded._meshes);
        RootNode = loaded.RootNode;
        FbxCentimetersPerUnit = loaded.FbxCentimetersPerUnit;
        AnimationNames = loaded.AnimationNames;
        _cameras.Clear();
        _cameras.AddRange(loaded._cameras);
        _lights.Clear();
        _lights.AddRange(loaded._lights);
        _materialDataList.Clear();
        _materialDataList.AddRange(loaded._materialDataList);
        _dependencies.Clear();
        _dependencies.UnionWith(loaded._dependencies);
        _missingTextures.Clear();
        _missingTextures.UnionWith(loaded._missingTextures);
        _embeddedTextures.Clear();
        foreach (var pair in loaded._embeddedTextures) _embeddedTextures.Add(pair.Key, pair.Value);
        RaiseEdited();
    }

    internal ModelSource CaptureState()
    {
        var snapshot = new ModelSource();
        snapshot.RelinkFrom(this);
        return snapshot;
    }

    private unsafe void LoadWithAssimp(string path)
    {
        using var assimp = Assimp.GetApi();
        using var fileSystem = new ModelImportFileIO(_basePath!);
        FileIO fileIO = fileSystem.FileIO;
        var properties = assimp.CreatePropertyStore();
        if (properties == null)
            throw new OutOfMemoryException("Could not allocate Assimp import properties.");

        Scene* scene = null;
        try
        {
            scene = assimp.ImportFileExWithProperties(
                path,
                (uint)(PostProcessSteps.Triangulate |
                       PostProcessSteps.GenerateNormals |
                       PostProcessSteps.CalculateTangentSpace |
                       PostProcessSteps.JoinIdenticalVertices |
                       PostProcessSteps.FlipWindingOrder |
                       PostProcessSteps.FlipUVs),
                &fileIO,
                properties);

            if (scene == null ||
                (scene->MFlags & (uint)SceneFlags.Incomplete) != 0 ||
