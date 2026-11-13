using System.Numerics;
using System.Text.Json;
using System.Text.Json.Nodes;
using Beutl.Animation;
using Beutl.Composition;
using Beutl.Editor.Components.Scene3DTab.ViewModels;
using Beutl.Graphics3D;
using Beutl.Graphics3D.Camera;
using Beutl.Graphics3D.Lighting;
using Beutl.Graphics3D.Models;
using Beutl.Media;
using Beutl.UnitTests.TestInfrastructure;

namespace Beutl.UnitTests.Engine.Graphics3D;

[TestFixture]
public sealed class ModelSceneItemsTests
{
    private string _root = null!;

    [SetUp]
    public void SetUp() => _root = Directory.CreateTempSubdirectory("model-scene-items-").FullName;

    [TearDown]
    public void TearDown() => Directory.Delete(_root, recursive: true);

    [Test]
    public void Gltf_perspective_camera_on_a_nested_rotated_node_is_placed_and_scaled_by_the_model()
    {
        string path = WriteGltf(
            "perspective.gltf",
            [
                Node("Rig", children: [1], translation: [1, 2, 3], rotation: QuaternionY(90)),
                Node("CamNode", camera: 0, translation: [0, 0, 4]),
                Node("MeshNode", mesh: 0),
            ],
            [0, 2],
            cameras: [PerspectiveCamera(39.6, 16.0 / 9.0, 0.5, 50.0)],
            positions: [0, 0, 0, 1, 0, 0, 0, 1, 0]);
        var source = new ModelSource();
        source.ReadFrom(new Uri(path));
        Assert.That(source.Cameras, Has.Count.EqualTo(1));

        Camera3D camera = ModelSceneItems.CreateCamera(source, 0, Matrix4x4.CreateScale(2f));

        Assert.That(camera, Is.TypeOf<PerspectiveCamera>());
        var perspective = (PerspectiveCamera)camera;
        Assert.That(perspective.FieldOfView.Value, Is.EqualTo(39.6f).Within(0.01f));
        AssertVector(camera.Position.Value, new Vector3(10, -4, -6));
        AssertVector(Direction(camera), new Vector3(-1, 0, 0));
        AssertVector(camera.Up.Value, new Vector3(0, -1, 0));
        Assert.That(camera.NearPlane.Value, Is.EqualTo(1f).Within(1e-4f));
        Assert.That(camera.FarPlane.Value, Is.EqualTo(100f).Within(1e-3f));
        AssertVector(camera.Target.Value, new Vector3(1, -4, -6));
        Assert.That(camera.Name.Value, Is.EqualTo("CamNode"));
    }

    [TestCase(0f)]
    [TestCase(-1e-5f)]
    public void Camera_at_the_center_of_the_model_still_has_a_direction(float offset)
    {
        string path = WriteGltf(
            "center.gltf",
            [Node("CamNode", camera: 0, translation: [10, 0, 0]), Node("MeshNode", mesh: 0)],
            [0, 1],
            cameras: [PerspectiveCamera(60, 1, 0.1, 100)],
            positions: [9, -1, -1 + offset, 11, 1, -1 + offset, 9, 1, 1 + offset]);
        var source = new ModelSource();
        source.ReadFrom(new Uri(path));

        Camera3D camera = ModelSceneItems.CreateCamera(source, 0, Matrix4x4.CreateScale(100f));

        AssertVector(camera.Position.Value, new Vector3(1000, 0, 0));
        AssertVector(Direction(camera), new Vector3(0, 0, 1));
        Assert.That(Vector3.Distance(camera.Target.Value, camera.Position.Value), Is.GreaterThan(1f));
    }

    [Test]
    public void Gltf_camera_without_aspect_or_far_plane_uses_one_aspect_and_the_tool_far_plane()
    {
        string path = WriteGltf(
            "no-aspect.gltf",
            [
                Node("CamNode", camera: 0, translation: [1, 2, 3]),
                Node("MeshNode", mesh: 0),
            ],
            [0, 1],
            cameras: [PerspectiveCamera(39.6, znear: 0.5)],
            positions: [0, 0, 0, 1, 0, 0, 0, 1, 0]);
        var source = new ModelSource();
        source.ReadFrom(new Uri(path));

        Camera3D camera = ModelSceneItems.CreateCamera(source, 0, Matrix4x4.Identity);

        Assert.That(camera, Is.TypeOf<PerspectiveCamera>());
        Assert.That(((PerspectiveCamera)camera).FieldOfView.Value, Is.EqualTo(39.6f).Within(0.01f));
        AssertVector(camera.Position.Value, new Vector3(1, -2, -3));
        AssertVector(Direction(camera), new Vector3(0, 0, 1));
        AssertVector(camera.Up.Value, new Vector3(0, -1, 0));
        Assert.That(camera.NearPlane.Value, Is.EqualTo(0.5f).Within(1e-4f));
        Assert.That(camera.FarPlane.Value, Is.EqualTo(100f).Within(1e-3f));
        AssertVector(camera.Target.Value, new Vector3(1, -2, 0));
    }

    [Test]
    public void Camera_of_a_tiny_model_keeps_its_planes_apart()
    {
        string path = WriteGltf(
            "tiny.gltf",
            [Node("CamNode", camera: 0)],
            [0],
            cameras: [PerspectiveCamera(60, 1, 0.1, 0.5)]);
        var source = new ModelSource();
        source.ReadFrom(new Uri(path));

        Camera3D camera = ModelSceneItems.CreateCamera(source, 0, Matrix4x4.CreateScale(0.001f));

        Assert.That(camera.FarPlane.Value, Is.GreaterThan(camera.NearPlane.Value));
    }

    [Test]
    public void Gltf_orthographic_camera_doubles_xmag_and_scales_the_width()
    {
        string path = WriteGltf(
            "orthographic.gltf",
            [Node("OrthoNode", camera: 0), Node("MeshNode", mesh: 0)],
            [0, 1],
            cameras: [OrthographicCamera(4, 2, 0.1, 100)],
            positions: [0, 0, 0, 1, 0, 0, 0, 1, 0]);
        var source = new ModelSource();
        source.ReadFrom(new Uri(path));

        Camera3D camera = ModelSceneItems.CreateCamera(source, 0, Matrix4x4.CreateScale(2f));

        Assert.That(camera, Is.TypeOf<OrthographicCamera>());
        Assert.That(((OrthographicCamera)camera).Width.Value, Is.EqualTo(16f).Within(1e-4f));
        Assert.That(camera.NearPlane.Value, Is.EqualTo(0.2f).Within(1e-4f));
        Assert.That(camera.FarPlane.Value, Is.EqualTo(200f).Within(1e-3f));
    }

    [Test]
    public void Camera_and_light_below_mirrored_and_tiny_scale_nodes_keep_their_place_and_sizes()
    {
        string path = WriteGltf(
            "mirror-small.gltf",
            [
                Node("MirrorParent", children: [1], translation: [10, 20, 30], scale: [-1, 1, 1]),
                Node("MirrorNode", camera: 0, light: 0, translation: [1, 0, 0], rotation: QuaternionY(90)),
                Node("SmallParent", children: [3], scale: [0.01, 0.01, 0.01]),
                Node("SmallNode", camera: 1, light: 1, translation: [100, 0, 0]),
            ],
            [0, 2],
            cameras:
            [
                PerspectiveCamera(60, 1, 0.5, 50),
                PerspectiveCamera(60, 1, 0.5, 50),
            ],
            lights:
            [
                SpotLight([1, 1, 1], 10, 0.2, 0.4, range: 12),
                SpotLight([1, 1, 1], 10, 0.2, 0.4, range: 12),
            ]);
        var source = new ModelSource();
        source.ReadFrom(new Uri(path));
        Assert.That(source.Cameras, Has.Count.EqualTo(2));
        Assert.That(source.Lights, Has.Count.EqualTo(2));

        Camera3D mirroredCamera = ModelSceneItems.CreateCamera(source, 0, Matrix4x4.Identity);
        AssertVector(mirroredCamera.Position.Value, new Vector3(9, -20, -30));
        AssertVector(Direction(mirroredCamera), new Vector3(1, 0, 0));
        AssertVector(mirroredCamera.Up.Value, new Vector3(0, -1, 0));
        Assert.That(mirroredCamera.NearPlane.Value, Is.EqualTo(0.5f).Within(1e-4f));
        Assert.That(mirroredCamera.FarPlane.Value, Is.EqualTo(50f).Within(1e-3f));

        Camera3D smallCamera = ModelSceneItems.CreateCamera(source, 1, Matrix4x4.Identity);
        AssertVector(smallCamera.Position.Value, new Vector3(1, 0, 0));
        AssertVector(Direction(smallCamera), new Vector3(0, 0, 1));
        AssertVector(smallCamera.Up.Value, new Vector3(0, -1, 0));
        Assert.That(smallCamera.NearPlane.Value, Is.EqualTo(0.5f).Within(1e-4f));
        Assert.That(smallCamera.FarPlane.Value, Is.EqualTo(50f).Within(1e-3f));

        IReadOnlyList<Light3D> placedLights = ModelSceneItems.CreateLights(source, Matrix4x4.Identity);
        Assert.That(placedLights, Has.Count.EqualTo(2));
        var mirroredSpot = placedLights.OfType<SpotLight3D>()
            .Single(light => Vector3.Distance(light.Position.Value, new Vector3(9, -20, -30)) < 1e-3f);
        AssertVector(mirroredSpot.Position.Value, new Vector3(9, -20, -30));
        AssertVector(mirroredSpot.Direction.Value, new Vector3(1, 0, 0));
        Assert.That(mirroredSpot.Range.Value, Is.EqualTo(12f).Within(1e-3f));

        var smallSpot = placedLights.OfType<SpotLight3D>()
            .Single(light => Vector3.Distance(light.Position.Value, new Vector3(1, 0, 0)) < 1e-3f);
        AssertVector(smallSpot.Position.Value, new Vector3(1, 0, 0));
        AssertVector(smallSpot.Direction.Value, new Vector3(0, 0, 1));
        Assert.That(smallSpot.Range.Value, Is.EqualTo(12f).Within(1e-3f));
    }

    [Test]
    public void Fbx_camera_below_a_mirrored_node_is_mirrored_with_the_node()
    {
        string path = WriteFbxMirroredCamera("mirrored-camera.fbx");
        var source = new ModelSource();
        source.ReadFrom(new Uri(path));

        Camera3D camera = ModelSceneItems.CreateCamera(source, 0, Matrix4x4.Identity);

        Assert.That(camera, Is.TypeOf<PerspectiveCamera>());
        AssertVector(camera.Position.Value, new Vector3(9, -20, -30));
        AssertVector(Direction(camera), new Vector3(-1, 0, 0));
        AssertVector(camera.Up.Value, new Vector3(0, -1, 0));
    }

    [Test]
    public void Fbx_camera_doubles_the_half_field_of_view_and_follows_its_node()
    {
        string path = WriteFbxCamera("camera.fbx", translation: "1,2,3", rotation: "0,90,0");
        var source = new ModelSource();
        source.ReadFrom(new Uri(path));

        Camera3D camera = ModelSceneItems.CreateCamera(source, 0, Matrix4x4.Identity);

        Assert.That(camera, Is.TypeOf<PerspectiveCamera>());
        Assert.That(((PerspectiveCamera)camera).FieldOfView.Value, Is.EqualTo(23.14f).Within(0.01f));
        AssertVector(camera.Position.Value, new Vector3(1, -2, -3));
        AssertVector(Direction(camera), new Vector3(0, 0, 1));
        AssertVector(camera.Up.Value, new Vector3(0, -1, 0));
        AssertVector(camera.Target.Value, new Vector3(1, -2, 0));
        Assert.That(camera.NearPlane.Value, Is.EqualTo(0.5f).Within(1e-4f));
        Assert.That(camera.FarPlane.Value, Is.EqualTo(50f).Within(1e-3f));
    }

    [Test]
    public void Z_up_collada_camera_is_placed_in_beutl_space_and_keeps_the_default_field_of_view()
    {
        string path = WriteZUpColladaCamera("zup.dae");
        var source = new ModelSource();
        source.ReadFrom(new Uri(path));

        Camera3D camera = ModelSceneItems.CreateCamera(source, 0, Matrix4x4.Identity);

        Assert.That(camera, Is.TypeOf<PerspectiveCamera>());
        Assert.That(((PerspectiveCamera)camera).FieldOfView.Value, Is.EqualTo(60f).Within(1e-4f));
        AssertVector(camera.Position.Value, new Vector3(11, -33, 22));
        AssertVector(Direction(camera), new Vector3(0, 1, 0));
        AssertVector(camera.Up.Value, new Vector3(0, 0, 1));
        AssertVector(camera.Target.Value, new Vector3(11, 0, 22));
        Assert.That(camera.NearPlane.Value, Is.EqualTo(0.5f).Within(1e-4f));
        Assert.That(camera.FarPlane.Value, Is.EqualTo(50f).Within(1e-3f));
    }

    [Test]
    public void Animated_model_inside_a_group_places_the_camera_at_both_times()
    {
        string path = WriteGltf(
            "animated.gltf",
            [
                Node("CamNode", camera: 0, translation: [0, 0, 10]),
                Node("MeshNode", mesh: 0, translation: [0, 0, -2]),
            ],
            [0, 1],
            cameras: [PerspectiveCamera(60, 1, 0.1, 100)],
            positions: [0, 0, 0, 1, 0, 0, 0, 1, 0]);
        var source = new ModelSource();
        source.ReadFrom(new Uri(path));
        var group = new Group3D
        {
            Position = { Value = new Vector3(10, 20, 30) },
            Scale = { Value = new Vector3(2, 2, 2) },
        };
        var model = new Model3D
        {
            Rotation = { Value = new Vector3(0, 0, 90) },
            Scale = { Value = new Vector3(100, 100, 100) },
        };
        model.Position.SetKeyFrameAnimation(
            TestAnimations.Linear(Vector3.Zero, new Vector3(1, 0, 0), MediaTime.FromSeconds(2)));
        using var groupRow = new Scene3DItemViewModel(group, Scene3DItemKind.Object, false);
        using var modelRow = new Scene3DItemViewModel(model, Scene3DItemKind.Object, false) { Parent = groupRow };

        AssertCameraAtTime(MediaTime.Zero, new Vector3(10, 20, -1970), new Vector3(10, 20, 430));
        AssertCameraAtTime(MediaTime.FromSeconds(2), new Vector3(12, 20, -1970), new Vector3(12, 20, 430));

        void AssertCameraAtTime(MediaTime time, Vector3 expectedPosition, Vector3 expectedTarget)
        {
            Matrix4x4 world = Scene3DTabViewModel.EvaluateModelWorldMatrix(modelRow, new CompositionContext(time));
            Camera3D camera = ModelSceneItems.CreateCamera(source, 0, world);
            Assert.That(camera, Is.TypeOf<PerspectiveCamera>());
            Assert.That(((PerspectiveCamera)camera).FieldOfView.Value, Is.EqualTo(60f).Within(1e-4f));
            AssertVector(camera.Position.Value, expectedPosition, 1e-2f);
            AssertVector(Direction(camera), new Vector3(0, 0, 1), 1e-4f);
            AssertVector(camera.Up.Value, new Vector3(1, 0, 0), 1e-4f);
            AssertVector(camera.Target.Value, expectedTarget, 1e-2f);
            Assert.That(camera.NearPlane.Value, Is.EqualTo(20f).Within(1e-2f));
            Assert.That(camera.FarPlane.Value, Is.EqualTo(20000f).Within(0.1f));
        }
    }

    [Test]
    public void Picture_test_projects_model_vertices_like_the_gltf_camera_numbers()
    {
        Vector3[] gltfVertices =
        [
            new(0.5f, -0.7f, -1.0f),
            new(2.2f, 0.3f, -2.0f),
            new(-1.5f, 1.4f, -3.0f),
        ];
        Vector3 gltfCameraPosition = new(1, 2, 5);
        Vector3 gltfLook = new(0, 0, -1);
        Vector3 gltfUp = new(0, 1, 0);
        const float verticalFov = 39.6f;
        const float aspect = 16f / 9f;
        const float near = 0.5f;
        const float far = 100f;
        string path = WriteGltf(
            "picture.gltf",
            [Node("CamNode", camera: 0, translation: [1, 2, 5]), Node("MeshNode", mesh: 0)],
            [0, 1],
            cameras: [PerspectiveCamera(verticalFov, aspect, near, far)],
            positions:
            [
                gltfVertices[0].X, gltfVertices[0].Y, gltfVertices[0].Z,
                gltfVertices[1].X, gltfVertices[1].Y, gltfVertices[1].Z,
                gltfVertices[2].X, gltfVertices[2].Y, gltfVertices[2].Z,
            ]);
        var source = new ModelSource();
        source.ReadFrom(new Uri(path));
        Camera3D camera = ModelSceneItems.CreateCamera(source, 0, Matrix4x4.Identity);
        using var resource = (Camera3D.Resource)camera.ToResource(CompositionContext.Default);
        Matrix4x4 actualViewProjection =
            camera.GetViewMatrix(resource) * camera.GetProjectionMatrix(resource, aspect);
        Matrix4x4 expectedView = Matrix4x4.CreateLookAt(
            gltfCameraPosition, gltfCameraPosition + gltfLook, gltfUp);
        Matrix4x4 expectedProjection =
            Matrix4x4.CreatePerspectiveFieldOfView(verticalFov * MathF.PI / 180f, aspect, near, far);
        Matrix4x4 expectedViewProjection = expectedView * expectedProjection;

        MeshData mesh = source.GetMeshData(0);
        Assert.That(mesh.Vertices, Has.Length.EqualTo(gltfVertices.Length));
        for (int i = 0; i < gltfVertices.Length; i++)
        {
            Vector3 beutlVertex = mesh.Vertices[i].Position;
            Vector3 expectedBeutlVertex = new(gltfVertices[i].X, -gltfVertices[i].Y, -gltfVertices[i].Z);
            AssertVector(beutlVertex, expectedBeutlVertex, 1e-5f);
            Vector2 actualScreen = Project(actualViewProjection, beutlVertex);
            Vector2 expectedScreen = Project(expectedViewProjection, gltfVertices[i]);
            Assert.That(Vector2.Distance(actualScreen, expectedScreen), Is.LessThan(1e-3f),
                $"vertex {i}: actual {actualScreen} != expected {expectedScreen}");
        }

        static Vector2 Project(Matrix4x4 viewProjection, Vector3 point)
        {
            Vector4 clip = Vector4.Transform(new Vector4(point, 1f), viewProjection);
            return new Vector2(
                (clip.X / clip.W) * 0.5f + 0.5f,
                0.5f - (clip.Y / clip.W) * 0.5f);
        }
    }

    [Test]
    public void Directional_and_point_lights_keep_their_ratio_and_gltf_attenuation_falls_as_distance_squared()
    {
        string path = WriteGltf(
            "light-ratio.gltf",
            [
                Node("DirNode", light: 0),
                Node("PointNode", light: 1, translation: [2, 0, 0]),
            ],
            [0, 1],
            lights:
            [
                Light("directional", [1, 1, 1], 683),
                Light("point", [1, 1, 1], 54.35),
            ]);
        var source = new ModelSource();
        source.ReadFrom(new Uri(path));
        Assert.That(source.Lights, Has.Count.EqualTo(2));

        IReadOnlyList<Light3D> lights = ModelSceneItems.CreateLights(source, Matrix4x4.Identity);
        var directional = lights.OfType<DirectionalLight3D>().Single();
        var point = lights.OfType<PointLight3D>().Single();
        Assert.That(lights[0], Is.SameAs(directional));
        Assert.That(directional.Intensity.Value, Is.EqualTo(1f).Within(1e-5f));
        Assert.That(point.Intensity.Value, Is.EqualTo(0.01989385f).Within(1e-6f));
        Assert.That(point.Intensity.Value / directional.Intensity.Value,
            Is.EqualTo(0.01989385f).Within(1e-6f));

        float D = 2f;
        float atD = 1f / (point.ConstantAttenuation.Value
            + point.LinearAttenuation.Value * D
            + point.QuadraticAttenuation.Value * D * D);
        float atTwoD = 1f / (point.ConstantAttenuation.Value
            + point.LinearAttenuation.Value * (2f * D)
            + point.QuadraticAttenuation.Value * (2f * D) * (2f * D));
        Assert.That(atD, Is.EqualTo(1f).Within(1e-5f));
        Assert.That(atTwoD, Is.EqualTo(0.25f).Within(1e-5f));
    }

    [Test]
    public void Light_color_is_normalized_and_converted_from_linear_to_srgb()
    {
        string path = WriteGltf(
            "light-color.gltf",
            [Node("PointNode", light: 0)],
            [0],
            lights: [Light("point", [1, 0.5, 0.25], 1)]);
        var source = new ModelSource();
        source.ReadFrom(new Uri(path));
        IReadOnlyList<Light3D> lights = ModelSceneItems.CreateLights(source, Matrix4x4.Identity);
        Light3D light = lights.Single();
        Assert.Multiple(() =>
        {
            Assert.That(light.Color.Value.A, Is.EqualTo(255));
            Assert.That(light.Color.Value.R, Is.EqualTo(255));
            Assert.That(light.Color.Value.G, Is.EqualTo(188));
            Assert.That(light.Color.Value.B, Is.EqualTo(137));
            Assert.That(light.Intensity.Value, Is.EqualTo(1f).Within(1e-5f));
        });
    }

    [Test]
    public void Spot_angles_are_half_angles_in_degrees_with_the_outer_angle_clamped()
    {
        string gltfPath = WriteGltf(
            "spot-gltf.gltf",
            [Node("SpotNode", light: 0)],
            [0],
            lights: [SpotLight([1, 1, 1], 1, 0.2, 0.4)]);
        var gltfSource = new ModelSource();
        gltfSource.ReadFrom(new Uri(gltfPath));
        ModelLight gltfLight = gltfSource.Lights.Single();
        Assert.Multiple(() =>
        {
            Assert.That(gltfLight.InnerConeAngle, Is.EqualTo(11.459156f).Within(1e-3f));
            Assert.That(gltfLight.OuterConeAngle, Is.EqualTo(22.918312f).Within(1e-3f));
        });
        var gltfSpot = (SpotLight3D)ModelSceneItems.CreateLights(gltfSource, Matrix4x4.Identity).Single();
        Assert.Multiple(() =>
        {
            Assert.That(gltfSpot.InnerConeAngle.Value, Is.EqualTo(11.459156f).Within(1e-3f));
            Assert.That(gltfSpot.OuterConeAngle.Value, Is.EqualTo(22.918312f).Within(1e-3f));
        });

        string fbxPath = WriteFbxSpot("spot.fbx", 20, 60, translation: "1,2,3");
        var fbxSource = new ModelSource();
        fbxSource.ReadFrom(new Uri(fbxPath));
        var fbxSpot = (SpotLight3D)ModelSceneItems.CreateLights(fbxSource, Matrix4x4.Identity).Single();
        Assert.Multiple(() =>
        {
            Assert.That(fbxSpot.InnerConeAngle.Value, Is.EqualTo(10f).Within(1e-3f));
            Assert.That(fbxSpot.OuterConeAngle.Value, Is.EqualTo(30f).Within(1e-3f));
            AssertVector(fbxSpot.Position.Value, new Vector3(1, -2, -3));
            AssertVector(fbxSpot.Direction.Value, new Vector3(0, 1, 0));
        });

        string clampedPath = WriteFbxSpot("spot-clamped.fbx", 20, 200, translation: "0,0,0");
        var clampedSource = new ModelSource();
        clampedSource.ReadFrom(new Uri(clampedPath));
        var clampedSpot = (SpotLight3D)ModelSceneItems.CreateLights(clampedSource, Matrix4x4.Identity).Single();
        Assert.Multiple(() =>
        {
            Assert.That(clampedSpot.InnerConeAngle.Value, Is.EqualTo(10f).Within(1e-3f));
            Assert.That(clampedSpot.OuterConeAngle.Value, Is.EqualTo(90f).Within(1e-3f));
        });
    }

    [Test]
    public void Light_range_is_scaled_and_point_lights_without_a_range_use_the_scene_fallback()
    {
        string rangedPath = WriteGltf(
            "ranged.gltf",
            [Node("PointNode", light: 0, translation: [0, 2, 0])],
            [0],
            lights: [Light("point", [1, 1, 1], 1, range: 12.5)]);
        var rangedSource = new ModelSource();
        rangedSource.ReadFrom(new Uri(rangedPath));
        Assert.That(rangedSource.Lights.Single().Range, Is.EqualTo(12.5f).Within(1e-4f));
        var rangedLight = (PointLight3D)ModelSceneItems.CreateLights(
            rangedSource, Matrix4x4.CreateScale(2f)).Single();
        Assert.Multiple(() =>
        {
            Assert.That(rangedLight.Range.Value, Is.EqualTo(25f).Within(1e-3f));
            Assert.That(rangedLight.QuadraticAttenuation.Value, Is.EqualTo(0.0625f).Within(1e-4f));
            AssertVector(rangedLight.Position.Value, new Vector3(0, -4, 0));
        });

        string noRangePath = WriteGltf(
            "no-range.gltf",
            [Node("PointNode", light: 0, translation: [0, 2, 0])],
            [0],
            lights: [Light("point", [1, 1, 1], 1)]);
        var noRangeSource = new ModelSource();
        noRangeSource.ReadFrom(new Uri(noRangePath));
        Assert.That(noRangeSource.Lights.Single().Range, Is.Null);
        var noRangeLight = (PointLight3D)ModelSceneItems.CreateLights(noRangeSource, Matrix4x4.Identity).Single();
        Assert.That(noRangeLight.Range.Value, Is.EqualTo(5000f).Within(1e-3f));

        string bigPath = WriteGltf(
            "big-no-range.gltf",
            [Node("PointNode", light: 0), Node("MeshNode", mesh: 0)],
            [0, 1],
            lights: [Light("point", [1, 1, 1], 1)],
            positions: [-1, -1, -1, 1, 1, -1, 1, -1, 1]);
        var bigSource = new ModelSource();
        bigSource.ReadFrom(new Uri(bigPath));
        var bigLight = (PointLight3D)ModelSceneItems.CreateLights(
            bigSource, Matrix4x4.CreateScale(3000f)).Single();
        Assert.That(bigLight.Range.Value, Is.EqualTo(10392.305f).Within(0.1f));
    }

    [Test]
    public void All_zero_lights_have_zero_intensity_and_do_not_become_nan()
    {
        string path = WriteGltf(
            "zero-lights.gltf",
            [Node("First", light: 0), Node("Second", light: 1)],
            [0, 1],
            lights:
            [
                Light("point", [0, 0, 0], 1),
                Light("directional", [0, 0, 0], 1),
            ]);
        var source = new ModelSource();
        source.ReadFrom(new Uri(path));
        IReadOnlyList<Light3D> lights = ModelSceneItems.CreateLights(source, Matrix4x4.Identity);
        Assert.That(lights, Has.Count.EqualTo(2));
        Assert.Multiple(() =>
        {
            foreach (Light3D light in lights)
            {
                Assert.That(light.Intensity.Value, Is.EqualTo(0f));
                Assert.That(float.IsFinite(light.Intensity.Value), Is.True);
                Assert.That(light.Color.Value.R, Is.EqualTo(0));
                Assert.That(light.Color.Value.G, Is.EqualTo(0));
                Assert.That(light.Color.Value.B, Is.EqualTo(0));
            }
        });
    }

    [Test]
    public void A_light_inside_the_model_uses_the_model_radius_for_its_attenuation()
    {
        string path = WriteGltf(
            "inside.gltf",
            [Node("PointNode", light: 0, translation: [0, 1, 0]), Node("MeshNode", mesh: 0)],
            [0, 1],
            lights: [Light("point", [1, 1, 1], 1)],
            positions: [-1, 0, -1, 1, 0, -1, -1, 2, 1]);
        var source = new ModelSource();
        source.ReadFrom(new Uri(path));
        var light = (PointLight3D)ModelSceneItems.CreateLights(source, Matrix4x4.Identity).Single();
        float d = MathF.Sqrt(3f);
