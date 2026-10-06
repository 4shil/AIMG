using System.Diagnostics.CodeAnalysis;
using System.Numerics;
using Beutl.Graphics3D.Lighting;
using Beutl.Graphics3D.Meshes;
using Silk.NET.Assimp;
using AssimpCamera = Silk.NET.Assimp.Camera;
using AssimpLight = Silk.NET.Assimp.Light;

namespace Beutl.Graphics3D.Models;

internal sealed record ModelCamera(
    string? Name,
    Vector3 Position,
    Vector3 Direction,
    Vector3 Up,
    float? FieldOfView,
    float? OrthographicWidth,
    float Near,
    float Far);

internal sealed record ModelLight(
    string? Name,
    LightType Type,
    Vector3 Position,
    Vector3 Direction,
    Vector3 Color,
    Vector3 Attenuation,
    float InnerConeAngle,
    float OuterConeAngle,
    float? Range);

public partial class ModelSource
{
    private readonly List<ModelCamera> _cameras = [];
    private readonly List<ModelLight> _lights = [];

    internal IReadOnlyList<ModelCamera> Cameras => _cameras;
    internal IReadOnlyList<ModelLight> Lights => _lights;

    /// <summary>
    /// Gets the bounds of every mesh in the space of the model.
    /// </summary>
    internal IEnumerable<(Vector3 Min, Vector3 Max)> GetMeshBounds()
    {
        foreach (var (local, matrix, _) in _meshes)
        {
            if (local.Vertices.IsEmpty) continue;

            var min = new Vector3(float.PositiveInfinity);
            var max = new Vector3(float.NegativeInfinity);
            foreach (Vertex3D vertex in local.Vertices)
            {
                Vector3 position = Vector3.Transform(vertex.Position, matrix);
                min = Vector3.Min(min, position);
                max = Vector3.Max(max, position);
            }

            yield return (min, max);
        }
    }

    private sealed unsafe class ModelSceneItemReader
    {
        private readonly Scene* _scene;
        private readonly bool _isGltf;
        private readonly bool _isFbx;
        private readonly bool _hasUnitScaleFactor;
        private readonly Dictionary<string, int> _camerasByName = new(StringComparer.Ordinal);
        private readonly Dictionary<string, int> _lightsByName = new(StringComparer.Ordinal);
        private readonly Dictionary<ulong, int> _lightsByGltfIndex = [];

        // FBX gives centimeters per file unit. Assimp versions differ in the stored numeric type.
        [ExcludeFromCodeCoverage(Justification = "Assimp stores the unit metadata as one numeric type; the fallback type depends on its version.")]
        public float? FbxCentimetersPerUnit
        {
            get
            {
                if (!_isFbx || !_hasUnitScaleFactor) return null;
                float value;
                if (TryGetMetadata(_scene->MMetaData, "UnitScaleFactor", MetadataType.Float, out MetadataEntry entry))
                    value = *(float*)entry.MData;
                else if (TryGetMetadata(_scene->MMetaData, "UnitScaleFactor", MetadataType.Double, out entry))
                    value = (float)*(double*)entry.MData;
                else
                    return null;
                return float.IsFinite(value) && value > 0 ? value : null;
            }
        }

        // Assimp puts a default UnitScaleFactor into scene metadata even when the file does not declare one,
        // so presence has to be told from the file itself. Both ASCII and binary FBX keep the property name as text.
        private static bool FileDeclaresUnitScaleFactor(string path)
        {
            ReadOnlySpan<byte> wanted = "UnitScaleFactor"u8;
            try
            {
                using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
                byte[] buffer = new byte[64 * 1024 + wanted.Length];
                int carried = 0;
                while (true)
                {
                    int read = stream.Read(buffer, carried, buffer.Length - carried);
                    if (read == 0) return false;
                    int total = carried + read;
                    if (buffer.AsSpan(0, total).IndexOf(wanted) >= 0) return true;
                    carried = Math.Min(wanted.Length - 1, total);
                    buffer.AsSpan(total - carried, carried).CopyTo(buffer);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return false;
            }
        }

        public ModelSceneItemReader(Scene* scene, string path, bool isGltf)
        {
            _scene = scene;
            _isGltf = isGltf;
            _isFbx = Path.GetExtension(path).Equals(".fbx", StringComparison.OrdinalIgnoreCase);
            _hasUnitScaleFactor = _isFbx && FileDeclaresUnitScaleFactor(path);
            for (uint i = 0; i < scene->MNumCameras; i++)
            {
                string name = scene->MCameras[i]->MName.AsString;
                if (!string.IsNullOrEmpty(name)) _camerasByName[name] = (int)i;
            }

            for (uint i = 0; i < scene->MNumLights; i++)
            {
                string name = scene->MLights[i]->MName.AsString;
                if (!string.IsNullOrEmpty(name)) _lightsByName[name] = (int)i;
            }

            if (isGltf) NumberGltfLights(scene->MRootNode);
        }

        // Assimp keeps only the lights that nodes use, in the order it first meets them: children before their parent.
        private void NumberGltfLights(Node* node)
        {
            for (uint i = 0; i < node->MNumChildren; i++)
                NumberGltfLights(node->MChildren[i]);
            if (TryGetGltfLightIndex(node, out ulong index))
                _lightsByGltfIndex.TryAdd(index, _lightsByGltfIndex.Count);
        }

        public void ReadNodeItems(
            Node* node, string nodeName, string? name, Matrix4x4 matrix,
            List<ModelCamera> cameras, List<ModelLight> lights)
        {
            if (_camerasByName.TryGetValue(nodeName, out int cameraIndex))
                cameras.Add(ReadCamera(_scene->MCameras[cameraIndex], name, matrix));

            // Assimp names a light after the last node that uses it, so the name misses the others.
            if (!(TryGetGltfLightIndex(node, out ulong gltfIndex)
                    ? _lightsByGltfIndex.TryGetValue(gltfIndex, out int lightIndex)
                    : _lightsByName.TryGetValue(nodeName, out lightIndex))
                || lightIndex >= _scene->MNumLights)
                return;
            if (ReadLight(_scene->MLights[lightIndex], node, name, matrix) is { } light)
                lights.Add(light);
        }

        private ModelCamera ReadCamera(AssimpCamera* camera, string? name, Matrix4x4 matrix)
        {
            Vector3 position = Vector3.Transform(CoordinateSystem3D.FromYUp(camera->MPosition), matrix);
            Vector3 direction = Vector3.Normalize(
                Vector3.TransformNormal(CoordinateSystem3D.FromYUp(camera->MLookAt), matrix));
            Vector3 up = Vector3.Normalize(Vector3.TransformNormal(CoordinateSystem3D.FromYUp(camera->MUp), matrix));

            float? fieldOfView = null;
            float horizontal = camera->MHorizontalFOV;
            if (_isFbx) horizontal *= 2f;
            float aspect = camera->MAspect == 0f ? 1f : camera->MAspect;
            float vertical = 2f * MathF.Atan(MathF.Tan(horizontal * 0.5f) / aspect) * (180f / MathF.PI);
            if (float.IsFinite(vertical) && vertical is >= 1f and <= 179f)
                fieldOfView = vertical;

