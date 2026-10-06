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
                scene->MRootNode == null)
            {
                var error = assimp.GetErrorStringS();
                if (fileSystem.MissingPaths.Count > 0)
                    throw new InvalidOperationException($"Failed to load model: {error}",
                        new FileNotFoundException("A required model file is missing.", fileSystem.MissingPaths.First()));
                throw new InvalidOperationException($"Failed to load model: {error}");
            }

            // Process materials first
            _toYUp = GetRotationToYUp(path);
            string extension = System.IO.Path.GetExtension(path);
            bool isGltf = extension.Equals(".gltf", StringComparison.OrdinalIgnoreCase)
                || extension.Equals(".glb", StringComparison.OrdinalIgnoreCase);
            ProcessMaterials(assimp, scene, isGltf);

            var sceneItems = new ModelSceneItemReader(scene, path, isGltf);
            FbxCentimetersPerUnit = sceneItems.FbxCentimetersPerUnit;
            bool expressible = true;
            NodeSourceInfo root = ReadNode(scene->MRootNode, scene, sceneItems, path, parentPath: null, parentMirrored: false,
                Matrix4x4.Identity, Matrix4x4.Identity, ref expressible);
            AnimationNames = ReadAnimationNames(scene);
            RootNode = expressible ? ReadNodeAnimations(assimp, scene, root) : null;
            NumberMeshNodes();
            _dependencies.UnionWith(fileSystem.Paths);
        }
        finally
        {
            if (scene != null)
                assimp.ReleaseImport(scene);
            assimp.ReleasePropertyStore(properties);
        }
    }

    // Assimp turns the up axis of every format to +Y but Blender's.
    private static Matrix4x4 GetRotationToYUp(string path)
        => Path.GetExtension(path).Equals(".blend", StringComparison.OrdinalIgnoreCase)
            ? Matrix4x4.CreateRotationX(-MathF.PI / 2)
            : Matrix4x4.Identity;

    private unsafe void ProcessMaterials(Assimp assimp, Scene* scene, bool isGltf)
    {
        for (uint i = 0; i < scene->MNumMaterials; i++)
        {
            var material = scene->MMaterials[i];
            ProcessMaterial(assimp, scene, material, isGltf);
        }
    }

    private unsafe void ProcessMaterial(Assimp assimp, Scene* scene, Material* material, bool isGltf)
    {
        Vector4 diffuseColor = new(1, 1, 1, 1);
        assimp.GetMaterialColor(material, Assimp.MatkeyColorDiffuse, 0, 0, ref diffuseColor);

        Vector4 emissiveColor = new(0, 0, 0, 1);
        assimp.GetMaterialColor(material, Assimp.MatkeyColorEmissive, 0, 0, ref emissiveColor);

        float shininess = 0f;
        uint max = 1;
        assimp.GetMaterialFloatArray(material, Assimp.MatkeyShininess, 0, 0, ref shininess, ref max);
        // Convert shininess to roughness: roughness = 1 - sqrt(shininess / 256)
        float roughness = shininess > 0 ? 1f - MathF.Sqrt(MathF.Min(shininess, 256f) / 256f) : 0.5f;

        float opacity = 1f;
        max = 1;
        assimp.GetMaterialFloatArray(material, Assimp.MatkeyOpacity, 0, 0, ref opacity, ref max);

        float metallic = 0f;
        max = 1;
        if (assimp.GetMaterialFloatArray(material, Assimp.MatkeyMetallicFactor, 0, 0, ref metallic, ref max) != Return.Success)
        {
            // Fall back to reflectivity as a proxy for metallic
            assimp.GetMaterialFloatArray(material, Assimp.MatkeyReflectivity, 0, 0, ref metallic, ref max);
        }

        float pbrRoughness = roughness;
        max = 1;
        if (assimp.GetMaterialFloatArray(material, Assimp.MatkeyRoughnessFactor, 0, 0, ref pbrRoughness, ref max) == Return.Success)
        {
            roughness = pbrRoughness;
        }

        string? albedoMapPath = GetTexturePath(assimp, scene, material, TextureType.Diffuse, TextureType.BaseColor);
        string? normalMapPath = GetTexturePath(assimp, scene, material, TextureType.Normals, TextureType.Height);
        string? metallicRoughnessMapPath = GetTexturePath(assimp, scene, material, TextureType.Unknown, TextureType.Metalness);
        string? emissiveMapPath = GetTexturePath(assimp, scene, material, TextureType.Emissive, TextureType.EmissionColor);
        string? aoMapPath = GetTexturePath(assimp, scene, material, TextureType.AmbientOcclusion, TextureType.Lightmap);

        int twoSided = 0;
        max = 1;
        assimp.GetMaterialIntegerArray(material, Assimp.MatkeyTwosided, 0, 0, ref twoSided, ref max);

        // Other formats have no mode, and some exporters write opacity 0 for opaque materials.
        float alpha = isGltf ? diffuseColor.W : opacity;
        string alphaMode = isGltf ? GetGltfAlphaMode(assimp, material) : opacity is > 0f and < 1f ? "BLEND" : "OPAQUE";
        bool isTransparent = alphaMode == "BLEND" && alpha < 1f;
        float alphaCutoff = 0f;
        if (alphaMode == "MASK")
        {
            alphaCutoff = 0.5f;
            max = 1;
            assimp.GetMaterialFloatArray(material, "$mat.gltf.alphaCutoff", 0, 0, ref alphaCutoff, ref max);
        }
        else if (alphaMode == "BLEND" && !isTransparent)
        {
            // The alpha is in the map, if there is any: exporters write BLEND for opaque parts too. A cut-out keeps
            // the lighting and the depth that blending would lose.
            alphaCutoff = 0.5f;
        }

        _materialDataList.Add(new MaterialData(
            Color.FromArgb(
                // Rounded up, so that an alpha that just reaches the cutoff still does in 8 bits.
                alphaMode == "MASK" ? (byte)MathF.Ceiling(Math.Clamp(alpha, 0f, 1f) * 255) : (byte)255,
                (byte)(diffuseColor.X * 255),
                (byte)(diffuseColor.Y * 255),
                (byte)(diffuseColor.Z * 255)),
            Color.FromArgb(
                255,
                (byte)(emissiveColor.X * 255),
                (byte)(emissiveColor.Y * 255),
                (byte)(emissiveColor.Z * 255)),
            metallic,
            roughness,
            albedoMapPath,
            normalMapPath,
            metallicRoughnessMapPath,
            emissiveMapPath,
            aoMapPath,
            alphaCutoff,
            twoSided != 0,
            isTransparent ? alpha : null));
    }

    private static unsafe string GetGltfAlphaMode(Assimp assimp, Material* material)
    {
        AssimpString mode = default;
        return assimp.GetMaterialString(material, "$mat.gltf.alphaMode", 0, 0, ref mode) == Return.Success
            ? mode.AsString
            : "OPAQUE";
    }

    /// <summary>
    /// Gets the texture path for <paramref name="type"/>, or for <paramref name="fallback"/> when the material has
    /// none of the first type.
    /// </summary>
    private unsafe string? GetTexturePath(
        Assimp assimp, Scene* scene, Material* material, TextureType type, TextureType fallback)
    {
        return GetTexturePath(assimp, scene, material, type) ?? GetTexturePath(assimp, scene, material, fallback);
    }

    private unsafe string? GetTexturePath(Assimp assimp, Scene* scene, Material* material, TextureType type)
    {
        uint textureCount = assimp.GetMaterialTextureCount(material, type);
        if (textureCount == 0)
            return null;

        AssimpString pathStr = default;
        var result = assimp.GetMaterialTexture(
            material, type, 0, ref pathStr,
            null, null, null, null, null, null);

        if (result != Return.Success || pathStr.Length == 0)
            return null;

        // Embedded textures use keys such as "*0", not filesystem paths. Keep the
        // encoded image in a data URI so it survives scene release, save and export.
        Texture* embedded = FindEmbeddedTexture(scene, pathStr.AsString);
        if (embedded != null)
        {
            if (!_embeddedTextures.TryGetValue((nint)embedded, out string? dataUri))
            {
                dataUri = EncodeEmbeddedTexture(embedded);
                _embeddedTextures.Add((nint)embedded, dataUri);
            }
            return dataUri;
        }

        string texturePath = pathStr.AsString.Replace('\\', Path.DirectorySeparatorChar);

        if (!Path.IsPathRooted(texturePath) && _basePath != null)
        {
            texturePath = Path.Combine(_basePath, texturePath);
        }

        if (!System.IO.File.Exists(texturePath))
        {
            if (_missingTextures.Add(texturePath))
                s_logger.LogWarning("Texture {Texture} of model {Model} was not found.", texturePath, Uri.LocalPath);
            return null;
        }

        texturePath = Path.GetFullPath(texturePath);
        _dependencies.Add(texturePath);
        return texturePath;
    }

    internal static unsafe string EncodeEmbeddedTexture(Texture* texture)
    {
        if (texture->MHeight == 0)
        {
            byte[] encoded = new ReadOnlySpan<byte>(texture->PcData, checked((int)texture->MWidth)).ToArray();
            return UriHelper.CreateBase64DataUri("application/octet-stream", encoded).AbsoluteUri;
        }

        // aiTexel stores BGRA bytes; encode raw embedded images once for persistence.
        int width = checked((int)texture->MWidth);
        int height = checked((int)texture->MHeight);
        using var bitmap = new Bitmap(width, height);
        for (int y = 0; y < height; y++)
            new ReadOnlySpan<byte>(texture->PcData + checked(y * width), checked(width * 4)).CopyTo(bitmap.GetRow(y));
        using var stream = new MemoryStream();
        if (!bitmap.Save(stream, Graphics.EncodedImageFormat.Png))
            throw new InvalidOperationException("Failed to encode an embedded model texture.");
        return UriHelper.CreateBase64DataUri("image/png", stream.ToArray()).AbsoluteUri;
    }

    private static unsafe Texture* FindEmbeddedTexture(Scene* scene, string key)
    {
        // Mirror Assimp's scene lookup. Some bundled builds do not export its C helper.
        if (key.StartsWith('*') && uint.TryParse(key.AsSpan(1), out uint index))
            return index < scene->MNumTextures ? scene->MTextures[index] : null;

        string name = Path.GetFileName(key.Replace('\\', '/'));
        for (uint i = 0; i < scene->MNumTextures; i++)
        {
            Texture* texture = scene->MTextures[i];
            if (Path.GetFileName(texture->MFilename.AsString.Replace('\\', '/')) == name)
                return texture;
        }
        return null;
    }

    // Several meshes can have the same node, and several nodes the same name or none.
    private void NumberMeshNodes()
    {
        var counts = new Dictionary<string, int>(StringComparer.Ordinal);
        for (int i = 0; i < _meshes.Count; i++)
        {
            string node = _meshes[i].Node;
