using System.Numerics;
using Beutl.Graphics3D.Camera;
using Beutl.Graphics3D.Lighting;
using Beutl.Media;

namespace Beutl.Graphics3D.Models;

internal static class ModelSceneItems
{
    public static Camera3D CreateCamera(ModelSource source, int index, Matrix4x4 world)
    {
        ModelCamera camera = source.Cameras[index];
        float scale = ScaleOf(world);
        (Vector3 center, float radius) = GetModelSphere([.. source.GetMeshBounds()], world);
        Vector3 position = Vector3.Transform(camera.Position, world);
        Vector3 direction = NormalizeOrKeep(Vector3.TransformNormal(camera.Direction, world));
        Vector3 up = NormalizeOrKeep(Vector3.TransformNormal(camera.Up, world));
        float distance = Vector3.Dot(center - position, direction);
        // A target closer than a unit could round to the position, which leaves no direction to look in.
        if (!(distance >= 1f)) distance = Camera3D.DefaultDistance;

        Camera3D result;
        if (camera.OrthographicWidth is { } width)
        {
            result = new OrthographicCamera { Width = { Value = width * scale } };
        }
        else
        {
            var perspective = new PerspectiveCamera();
            if (camera.FieldOfView is { } fieldOfView) perspective.FieldOfView.Value = fieldOfView;
            result = perspective;
        }

        if (!string.IsNullOrWhiteSpace(camera.Name)) result.Name.Value = camera.Name;
        result.Position.Value = position;
        result.Up.Value = up;
        result.Target.Value = position + direction * distance;
        float near = MathF.Max(camera.Near * scale, 0.001f);
        float far = MathF.Max(camera.Far * scale, Vector3.Distance(position, center) + radius);
        if (camera.Far > camera.Near && far > near)
        {
            result.NearPlane.Value = near;
            result.FarPlane.Value = far;
        }

        return result;
    }

    public static IReadOnlyList<Light3D> CreateLights(ModelSource source, Matrix4x4 world)
    {
        if (source.Lights.Count == 0) return [];

        float scale = ScaleOf(world);
        (Vector3 Min, Vector3 Max)[] bounds = [.. source.GetMeshBounds()];
        (Vector3 center, float radius) = GetModelSphere(bounds, world);
        (Vector3, float)[] meshes = [.. bounds.Select(mesh => GetSphere(mesh.Min, mesh.Max, world))];
        var items = new List<(float Brightness, Light3D Light)>(source.Lights.Count);
        foreach (ModelLight modelLight in source.Lights)
        {
            Vector3 position = Vector3.Transform(modelLight.Position, world);
            float distance = GetReferenceDistance(position, meshes, center);
            if (distance == 0f) distance = 1f;
            float d = distance / scale;

            float constant = modelLight.Attenuation.X;
            float linear = modelLight.Attenuation.Y;
            float quadratic = modelLight.Attenuation.Z;
