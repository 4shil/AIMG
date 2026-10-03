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
