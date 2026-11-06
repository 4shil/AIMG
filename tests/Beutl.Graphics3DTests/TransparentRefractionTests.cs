using System.Numerics;
using System.Runtime.InteropServices;
using System.Text.Json.Nodes;
using Beutl.Composition;
using Beutl.Graphics;
using Beutl.Graphics.Backend;
using Beutl.Graphics.Shapes;
using Beutl.Graphics.Transformation;
using Beutl.Graphics3D;
using Beutl.Graphics3D.Camera;
using Beutl.Graphics3D.Gizmo;
using Beutl.Graphics3D.Lighting;
using Beutl.Graphics3D.Materials;
using Beutl.Graphics3D.Primitives;
using Beutl.Graphics3D.Skyboxes;
using Beutl.Graphics3D.Textures;
using Beutl.Media;
using Beutl.Media.Source;
using Beutl.Serialization;
using SkiaSharp;

namespace Beutl.Graphics3DTests;

[TestFixture]
[NonParallelizable]
public sealed class TransparentRefractionTests
{
    private const int Size = 129;
    private const int Center = Size / 2;
    private const float CameraDistance = 4.8284271f;
    private static readonly Color s_background = Color.FromRgb(40, 120, 200);

    private IGraphicsContext _context = null!;
    private DirectoryInfo _directory = null!;

    [OneTimeSetUp]
    public void OneTimeSetUp()
    {
        _context = GpuTestEnvironment.EnsureAvailable();
        _directory = Directory.CreateTempSubdirectory("beutl-transparent-refraction-");
    }

    [OneTimeTearDown]
    public void OneTimeTearDown()
    {
        _directory.Delete(true);
    }

    [TestCase(false, 1)]
    [TestCase(true, 4)]
    public void Thickness_zero_and_ior_one_match_default_without_capture(bool skybox, int samples)
    {
        Color background = s_background;
        var camera = CreateCamera();
        var card = CreateCard(CreateRampMap("identity-ramp.png"), width: 8f, height: 8f, z: 3f);
        var lights = new List<Light3D>();
        ProceduralSkybox? sky = null;
        if (skybox)
        {
            sky = new ProceduralSkybox
            {
                SkyColor = { Value = Color.FromRgb(60, 120, 200) },
                HorizonColor = { Value = Color.FromRgb(180, 200, 230) },
                GroundColor = { Value = Color.FromRgb(90, 90, 100) },
                SunIntensity = { Value = 0.5f },
            };
        }

        var defaultPane = CreatePane(new TransparentMaterial
        {
            Color = { Value = Colors.White },
            Opacity = { Value = 0.5f },
            IndexOfRefraction = { Value = 1.5f },
            Roughness = { Value = 0.1f },
        }, rotation: new Vector3(60, 0, 0));
        var zeroThicknessPane = CreatePane(new TransparentMaterial
        {
            Color = { Value = Colors.White },
            Opacity = { Value = 0.5f },
            IndexOfRefraction = { Value = 1.5f },
            Roughness = { Value = 0.1f },
            Thickness = { Value = 0f },
        }, rotation: new Vector3(60, 0, 0));
        var iorOnePane = CreatePane(new TransparentMaterial
        {
            Color = { Value = Colors.White },
            Opacity = { Value = 0.5f },
            IndexOfRefraction = { Value = 1f },
            Roughness = { Value = 0.1f },
            Thickness = { Value = 5f },
        }, rotation: new Vector3(60, 0, 0));
        var iorOneBaselinePane = CreatePane(new TransparentMaterial
        {
            Color = { Value = Colors.White },
            Opacity = { Value = 0.5f },
            IndexOfRefraction = { Value = 1f },
            Roughness = { Value = 0.1f },
        }, rotation: new Vector3(60, 0, 0));

        Rendered expected = Render(camera, [card, defaultPane], lights, background, sampleCount: samples, skybox: sky);
        Rendered zero = Render(camera, [card, zeroThicknessPane], lights, background, sampleCount: samples, skybox: sky);
        Rendered iorOneBaseline = Render(camera, [card, iorOneBaselinePane], lights, background, sampleCount: samples, skybox: sky);
        Rendered iorOne = Render(camera, [card, iorOnePane], lights, background, sampleCount: samples, skybox: sky);

        TestContext.Out.WriteLine(
            $"skybox={skybox}, samples={samples}: expected samples {expected.SampleCount}, captures "
            + $"{expected.CaptureCount}/{zero.CaptureCount}/{iorOne.CaptureCount}");
        Assert.Multiple(() =>
        {
            if (samples == 4)
                Assert.That(expected.SampleCount, Is.EqualTo(4));
            Assert.That(expected.CaptureCount, Is.EqualTo(0));
            Assert.That(zero.CaptureCount, Is.EqualTo(0));
            Assert.That(iorOne.CaptureCount, Is.EqualTo(0));
            Assert.That(zero.Pixels, Is.EqualTo(expected.Pixels));
            Assert.That(iorOne.Pixels, Is.EqualTo(iorOneBaseline.Pixels));
        });
    }

    [TestCase(false, false)]
    [TestCase(false, true)]
    [TestCase(true, false)]
    [TestCase(true, true)]
    public void Refraction_offsets_match_the_projected_exit(bool orthographic, bool aroundY)
    {
        Camera3D camera = orthographic ? CreateOrthographicCamera() : CreateCamera();
        ImageTextureSource ramp = CreateRampMap("offset-ramp.png");
        var card = CreateCard(ramp, width: 8f, height: 8f, z: 3f);
        Vector3 rotation = aroundY ? new Vector3(90, 30, 0) : new Vector3(60, 0, 0);
        const float thickness = 1.2f;
        const float ior = 1.5f;
        var material = new TransparentMaterial
        {
            Color = { Value = Colors.White },
            Opacity = { Value = 0f },
            IndexOfRefraction = { Value = ior },
            Roughness = { Value = 0f },
            Thickness = { Value = thickness },
        };
        Plane3D pane = CreatePane(material, rotation: rotation);
        Matrix4x4 world = PlaneWorld(pane);

        Rendered reference = Render(camera, [card], [], s_background);
        Rendered actual = Render(camera, [card, pane], [], s_background);

        (Matrix4x4 view, Matrix4x4 projection) = CameraMatrices(camera);
        Vector2 uv0 = FramePixelUv(Center, Center);
        Vector3 normal = Vector3.Normalize(Vector3.TransformNormal(new Vector3(0, -1, 0), world));
        Vector3 cameraPosition = camera.Position.Value;
        Refraction refraction = ComputeRefraction(
            Vector3.Zero, normal, cameraPosition, view, projection, thickness, ior, 1f, uv0);
        Vector4 behind = SampleBilinear(reference.Pixels, reference.Width, reference.Height, refraction.Uv1);
        Vector4 expected = CompositeSurfaceOnly(
            material, normal, Vector3.Zero, cameraPosition, behind, material.Opacity.Value);
        Vector4 pixel = actual.ReadFramePixel(Center, Center);

        Vector2 flipped = uv0 + new Vector2(
            aroundY ? -(refraction.Uv1.X - uv0.X) : refraction.Uv1.X - uv0.X,
            aroundY ? refraction.Uv1.Y - uv0.Y : -(refraction.Uv1.Y - uv0.Y));
        Vector4 wrong = SampleBilinear(reference.Pixels, reference.Width, reference.Height, flipped);
        Vector4 unrefracted = SampleBilinear(reference.Pixels, reference.Width, reference.Height, uv0);
        TestContext.Out.WriteLine(
            $"ortho={orthographic}, aroundY={aroundY}: uv0 {uv0}, uv1 {refraction.Uv1}, "
            + $"pixel {pixel}, expected {expected}, wrong-sign {wrong}, unrefracted {unrefracted}");
        Assert.Multiple(() =>
        {
            Assert.That(actual.CaptureCount, Is.EqualTo(1));
            Assert.That(Vector4.Distance(pixel, expected), Is.LessThan(0.01f),
                "The refracted sample matches the ramp at the projected exit position.");
            Assert.That(Vector4.Distance(pixel, unrefracted), Is.GreaterThan(0.02f),
                "The pane must move the sample away from the unrefracted pixel.");
            Assert.That(Vector4.Distance(expected, wrong), Is.GreaterThan(0.03f),
                "Flipping one axis of the offset must land on a different part of the ramp.");
        });
    }

    [Test]
    public void Pane_facing_camera_shows_the_center_without_offset()
    {
        var camera = CreateCamera();
        ImageTextureSource ramp = CreateRampMap("facing-ramp.png");
        var card = CreateCard(ramp, width: 8f, height: 8f, z: 3f);
        const float thickness = 2f;
        const float ior = 1.5f;
        var material = new TransparentMaterial
        {
            Color = { Value = Colors.White },
            Opacity = { Value = 0f },
            IndexOfRefraction = { Value = ior },
            Roughness = { Value = 0f },
            Thickness = { Value = thickness },
        };
        Plane3D pane = CreatePane(material);
        Matrix4x4 world = PlaneWorld(pane);

        Rendered reference = Render(camera, [card], [], s_background);
        Rendered actual = Render(camera, [card, pane], [], s_background);

        (Matrix4x4 view, Matrix4x4 projection) = CameraMatrices(camera);
        Vector2 uv0 = FramePixelUv(Center, Center);
        Vector3 normal = Vector3.Normalize(Vector3.TransformNormal(new Vector3(0, -1, 0), world));
        Vector3 cameraPosition = camera.Position.Value;
        Refraction refraction = ComputeRefraction(
            Vector3.Zero, normal, cameraPosition, view, projection, thickness, ior, 1f, uv0);
        Vector4 behind = SampleBilinear(reference.Pixels, reference.Width, reference.Height, uv0);
        Vector4 expected = CompositeSurfaceOnly(
            material, normal, Vector3.Zero, cameraPosition, behind, material.Opacity.Value);
        Vector4 pixel = actual.ReadFramePixel(Center, Center);

        TestContext.Out.WriteLine(
            $"Facing pane: uv0 {uv0}, uv1 {refraction.Uv1}, pixel {pixel}, expected {expected}");
        Assert.Multiple(() =>
        {
            Assert.That(Vector2.Distance(refraction.Uv1, uv0), Is.LessThan(1e-5f),
                "Exit on the view axis projects to the same pixel.");
            Assert.That(Vector4.Distance(pixel, expected), Is.LessThan(0.015f));
        });
    }

    [TestCase(24, 0)]
    [TestCase(-20, 26)]
    public void Pane_facing_an_orthographic_camera_shifts_nothing_away_from_the_center(int right, int up)
    {
        OrthographicCamera camera = CreateOrthographicCamera();
        var card = CreateCard(CreateRampMap("orthographic-ramp.png"), width: 8f, height: 8f, z: 3f);
        var material = new TransparentMaterial
        {
            Opacity = { Value = 0f },
            Roughness = { Value = 0f },
            Thickness = { Value = 2f },
        };
        Plane3D pane = CreatePane(material);

        Rendered reference = Render(camera, [card], [], s_background);
        Rendered actual = Render(camera, [card, pane], [], s_background);

        (Matrix4x4 view, Matrix4x4 projection) = CameraMatrices(camera);
        int x = Center + right;
        int y = Center + up;
        Vector3 position = WorldPointOnRayAtZ(view, projection, FramePixelUv(x, y), 0f);
        Vector3 normal = Vector3.Normalize(Vector3.TransformNormal(new Vector3(0, -1, 0), PlaneWorld(pane)));
        Vector4 expected = CompositeSurfaceOnly(
            material, normal, position, camera.Position.Value, reference.ReadFramePixel(x, y), 0f);
        Vector4 pixel = actual.ReadFramePixel(x, y);
        TestContext.Out.WriteLine($"({right}, {up}): pixel {pixel}, expected {expected}");
        Assert.That(Vector4.Distance(pixel, expected), Is.LessThan(0.005f));
    }

    [Test]
    public void Higher_ior_and_thickness_move_the_sample_farther_and_scale_doubles_thickness()
    {
        var camera = CreateCamera();
        ImageTextureSource ramp = CreateRampMap("size-ramp.png");
        var card = CreateCard(ramp, width: 8f, height: 8f, z: 3f);
        Vector3 rotation = new(60, 0, 0);
        Rendered reference = Render(camera, [card], [], s_background);
        (Matrix4x4 view, Matrix4x4 projection) = CameraMatrices(camera);
        Vector2 uv0 = FramePixelUv(Center, Center);
        Vector3 cameraPosition = camera.Position.Value;

        (Vector2 Uv1, Vector4 Pixel, Vector4 Expected) Measure(
            float thickness, float ior, float scale, int? sampleOverride = null)
        {
            var material = new TransparentMaterial
            {
                Color = { Value = Colors.White },
                Opacity = { Value = 0f },
                IndexOfRefraction = { Value = ior },
                Roughness = { Value = 0f },
                Thickness = { Value = thickness },
            };
            Plane3D pane = CreatePane(material, rotation: rotation, scale: new Vector3(scale));
            Matrix4x4 world = PlaneWorld(pane);
            Rendered rendered = Render(camera, [card, pane], [], s_background);
            Vector3 normal = Vector3.Normalize(Vector3.TransformNormal(new Vector3(0, -1, 0), world));
            Refraction refraction = ComputeRefraction(
                Vector3.Zero, normal, cameraPosition, view, projection, thickness, ior, scale, uv0);
            Vector4 behind = SampleBilinear(reference.Pixels, reference.Width, reference.Height, refraction.Uv1);
            Vector4 expected = CompositeSurfaceOnly(
                material, normal, Vector3.Zero, cameraPosition, behind, material.Opacity.Value);
            return (refraction.Uv1, rendered.ReadFramePixel(Center, Center), expected);
        }

        var thin = Measure(0.4f, 1.5f, 1f);
        var thick = Measure(0.8f, 1.5f, 1f);
        var lowIor = Measure(0.8f, 1.2f, 1f);
        var scaled = Measure(0.4f, 1.5f, 2f);
        float thinOffset = Vector2.Distance(thin.Uv1, uv0);
        float thickOffset = Vector2.Distance(thick.Uv1, uv0);
        float lowIorOffset = Vector2.Distance(lowIor.Uv1, uv0);
        float scaledOffset = Vector2.Distance(scaled.Uv1, uv0);
        TestContext.Out.WriteLine(
            $"Offsets: thin {thinOffset}, thick {thickOffset}, low ior {lowIorOffset}, scaled {scaledOffset}");
        Assert.Multiple(() =>
        {
            Assert.That(thickOffset, Is.GreaterThan(thinOffset * 1.5f), "Larger thickness moves farther.");
            Assert.That(thickOffset, Is.GreaterThan(lowIorOffset * 1.2f), "Higher IOR moves farther.");
            Assert.That(scaledOffset, Is.EqualTo(thickOffset).Within(1e-4f),
                "Scaling a model by 2 doubles the thickness.");
            Assert.That(Vector4.Distance(thin.Pixel, thin.Expected), Is.LessThan(0.02f));
            Assert.That(Vector4.Distance(thick.Pixel, thick.Expected), Is.LessThan(0.02f));
            Assert.That(Vector4.Distance(lowIor.Pixel, lowIor.Expected), Is.LessThan(0.02f));
            Assert.That(Vector4.Distance(scaled.Pixel, scaled.Expected), Is.LessThan(0.02f));
        });
    }

    [Test]
    public void Glass_sphere_swaps_the_left_and_right_of_a_picture_near_its_rim()
    {
        var camera = CreateCamera();
        ImageTextureSource picture = CreateMap(
            "red-blue-picture.png", 128, 1,
            (x, _) => x < 64 ? ((byte)255, (byte)0, (byte)0, (byte)255) : ((byte)0, (byte)0, (byte)255, (byte)255));
        var card = CreateCard(picture, width: 8f, height: 8f, z: 3f);
        const float radius = 1f;
        const float thickness = 4f;
        const float ior = 1.5f;
        var material = new TransparentMaterial
        {
            Color = { Value = Colors.White },
            Opacity = { Value = 0f },
            IndexOfRefraction = { Value = ior },
            Roughness = { Value = 0f },
            Thickness = { Value = thickness },
        };
        var sphere = new Sphere3D
        {
            Radius = { Value = radius },
            Segments = { Value = 48 },
            Rings = { Value = 24 },
            Material = { Value = material },
        };
        Rendered reference = Render(camera, [card], [], s_background);
        Rendered actual = Render(camera, [card, sphere], [], s_background);
        (Matrix4x4 view, Matrix4x4 projection) = CameraMatrices(camera);
        const int offset = 26;
        TestContext.Out.WriteLine("Sphere refraction near the rim");
        Assert.Multiple(() =>
        {
            foreach (int direction in new[] { -1, 1 })
            {
                int frameX = Center + (direction * offset);
                int frameY = Center;
                Vector2 uv0 = new((frameX + 0.5f) / Size, (frameY + 0.5f) / Size);
                (Vector3 position, Vector3 normal) = IntersectSphereFront(
                    camera, view, projection, Vector3.Zero, radius, uv0);
                Refraction refraction = ComputeRefraction(
                    position, normal, camera.Position.Value, view, projection, thickness, ior, 1f, uv0);
                Vector4 behind = SampleBilinear(
                    reference.Pixels, reference.Width, reference.Height, refraction.Uv1);
                Vector4 expected = CompositeSurfaceOnly(
                    material, normal, position, camera.Position.Value, behind, material.Opacity.Value);
                Vector4 pixel = actual.ReadFramePixel(frameX, frameY);
                Vector4 direct = SampleBilinear(reference.Pixels, reference.Width, reference.Height, uv0);
                bool directRed = direct.X > direct.Z;
                bool expectedRed = expected.X > expected.Z;
                TestContext.Out.WriteLine(
                    $"  direction {direction}: uv0 {uv0}, uv1 {refraction.Uv1}, direct {direct}, expected {expected}, "
                    + $"pixel {pixel}");
                Assert.That(Vector4.Distance(pixel, expected), Is.LessThan(0.02f),
                    "The glass sphere shows the picture at the refracted position.");
                Assert.That(directRed, Is.Not.EqualTo(expectedRed),
                    "Near the rim the picture's sides must appear swapped.");
            }

            int outsideX = Center + 42;
            Vector4 outside = actual.ReadFramePixel(outsideX, Center);
            Vector4 plainOutside = reference.ReadFramePixel(outsideX, Center);
            Assert.That(Vector4.Distance(outside, plainOutside), Is.LessThan(0.01f),
                "Outside the sphere the picture is unrefracted.");
        });
    }

    [Test]
    public void Opacity_color_alpha_and_hole_in_the_color_map_match_the_formula()
    {
        var camera = CreateCamera();
        Color background = Color.FromArgb(128, 40, 120, 200);
        Color ambientColor = Colors.White;
        const float ambientIntensity = 0.2f;
        foreach ((float opacity, byte colorAlpha) in new[]
        {
            (0f, (byte)255), (0.5f, (byte)255), (1f, (byte)255), (0.6f, (byte)128),
        })
        {
            var material = new TransparentMaterial
            {
                Color = { Value = Color.FromArgb(colorAlpha, 255, 255, 255) },
                Opacity = { Value = opacity },
                IndexOfRefraction = { Value = 1.5f },
                Roughness = { Value = 0f },
                Thickness = { Value = 2f },
            };
            Plane3D pane = CreatePane(material);
            Rendered actual = Render(
                camera, [pane], [], background, ambientColor, ambientIntensity);
            Vector4 pixel = actual.ReadFramePixel(Center, Center);
            Vector4 expected = TransparentMaterialTests.ExpectedOverBackground(
                material, background, opacity, ambientColor, ambientIntensity);
            TestContext.Out.WriteLine(
                $"opacity {opacity}, color alpha {colorAlpha}: pixel {pixel}, expected {expected}");
            Assert.Multiple(() =>
            {
                Assert.That(actual.CaptureCount, Is.EqualTo(1));
                Assert.That(Vector4.Distance(pixel, expected), Is.LessThan(0.015f));
            });
        }

        var holeMaterial = new TransparentMaterial
        {
            Color = { Value = Colors.White },
            Opacity = { Value = 0.5f },
            IndexOfRefraction = { Value = 1.5f },
            Roughness = { Value = 0f },
            Thickness = { Value = 1.2f },
            ColorMap = { Value = CreateMap("hole.png", 1, 1, (_, _) => ((byte)255, (byte)255, (byte)255, (byte)0)) },
        };
        Plane3D holePane = CreatePane(holeMaterial, rotation: new Vector3(60, 0, 0));
        var rampCard = CreateCard(CreateRampMap("hole-ramp.png"), width: 8f, height: 8f, z: 3f);
        Rendered plain = Render(camera, [rampCard], [], s_background);
        Rendered hole = Render(camera, [rampCard, holePane], [], s_background);
        TestContext.Out.WriteLine("Hole in the color map");
        Assert.Multiple(() =>
        {
            Assert.That(hole.CaptureCount, Is.EqualTo(1));
            Assert.That(hole.Pixels, Is.EqualTo(plain.Pixels));
        });
    }

    [Test]
    public void Half_transparent_color_mixes_unrefracted_and_refracted_background()
    {
        var camera = CreateCamera();
        var card = CreateCard(CreateRampMap("half-color-ramp.png"), width: 8f, height: 8f, z: 3f);
        var material = new TransparentMaterial
        {
            Color = { Value = Color.FromArgb(128, 255, 255, 255) },
            Opacity = { Value = 0.3f },
            IndexOfRefraction = { Value = 1.5f },
            Roughness = { Value = 0f },
            Thickness = { Value = 1.2f },
        };
        Plane3D pane = CreatePane(material, rotation: new Vector3(60, 0, 0));
        Matrix4x4 world = PlaneWorld(pane);
        Rendered reference = Render(camera, [card], [], s_background);
        Rendered actual = Render(camera, [card, pane], [], s_background);
        (Matrix4x4 view, Matrix4x4 projection) = CameraMatrices(camera);
        Vector2 uv0 = FramePixelUv(Center, Center);
        Vector3 normal = Vector3.Normalize(Vector3.TransformNormal(new Vector3(0, -1, 0), world));
        Refraction refraction = ComputeRefraction(
            Vector3.Zero, normal, camera.Position.Value, view, projection, 1.2f, 1.5f, 1f, uv0);
        Vector4 unrefracted = SampleBilinear(reference.Pixels, reference.Width, reference.Height, uv0);
        Vector4 refracted = SampleBilinear(reference.Pixels, reference.Width, reference.Height, refraction.Uv1);
        Vector4 baseColor = material.Color.Value.ToLinearPremultiplied();
        Vector4 behind = Vector4.Lerp(unrefracted, refracted, baseColor.W);
        Vector4 expected = CompositeSurfaceOnly(
            material, normal, Vector3.Zero, camera.Position.Value, behind, material.Opacity.Value);
        Vector4 pixel = actual.ReadFramePixel(Center, Center);
        TestContext.Out.WriteLine($"Half color: pixel {pixel}, expected {expected}");
        Assert.Multiple(() =>
        {
            Assert.That(Vector4.Distance(pixel, expected), Is.LessThan(0.02f));
            Assert.That(Vector4.Distance(unrefracted, refracted), Is.GreaterThan(0.01f));
        });
    }

    [Test]
    public void Far_refracting_glass_seen_through_near_glass_is_captured_again()
    {
        var camera = CreateCamera();
        var card = CreateCard(CreateRampMap("far-near-ramp.png"), width: 8f, height: 8f, z: 3.5f);
        var farMaterial = new TransparentMaterial
        {
            Color = { Value = Colors.Red },
            Opacity = { Value = 0.5f },
            IndexOfRefraction = { Value = 1.5f },
            Roughness = { Value = 0f },
            Thickness = { Value = 2f },
        };
        var farPane = CreatePane(farMaterial);
        farPane.Position.Value = new Vector3(0, 0, 1.5f);
        var nearMaterial = new TransparentMaterial
        {
            Color = { Value = Colors.White },
            Opacity = { Value = 0f },
            IndexOfRefraction = { Value = 1.5f },
            Roughness = { Value = 0f },
            Thickness = { Value = 1.2f },
        };
        Plane3D nearPane = CreatePane(nearMaterial, rotation: new Vector3(60, 0, 0));
        Matrix4x4 nearWorld = PlaneWorld(nearPane);
        Rendered farReference = Render(camera, [card, farPane], [], s_background);
        Rendered withoutFar = Render(camera, [card], [], s_background);
        Rendered actual = Render(camera, [card, farPane, nearPane], [], s_background);
        (Matrix4x4 view, Matrix4x4 projection) = CameraMatrices(camera);
        Vector2 uv0 = FramePixelUv(Center, Center);
        Vector3 nearNormal = Vector3.Normalize(Vector3.TransformNormal(new Vector3(0, -1, 0), nearWorld));
        Refraction refraction = ComputeRefraction(
            Vector3.Zero, nearNormal, camera.Position.Value, view, projection, 1.2f, 1.5f, 1f, uv0);
        Vector4 behindWithFar = SampleBilinear(
            farReference.Pixels, farReference.Width, farReference.Height, refraction.Uv1);
        Vector4 behindWithoutFar = SampleBilinear(
            withoutFar.Pixels, withoutFar.Width, withoutFar.Height, refraction.Uv1);
        Vector4 expected = CompositeSurfaceOnly(
            nearMaterial, nearNormal, Vector3.Zero, camera.Position.Value, behindWithFar,
            nearMaterial.Opacity.Value);
        Vector4 pixel = actual.ReadFramePixel(Center, Center);
        TestContext.Out.WriteLine(
            $"Far/near glass: capture count {actual.CaptureCount}, pixel {pixel}, expected {expected}, "
            + $"without far {behindWithoutFar}");
        Assert.Multiple(() =>
        {
            Assert.That(actual.CaptureCount, Is.EqualTo(2));
            Assert.That(Vector4.Distance(pixel, expected), Is.LessThan(0.02f),
                "Near glass refracts the captured far glass.");
            Assert.That(Vector4.Distance(behindWithFar, behindWithoutFar), Is.GreaterThan(0.03f),
                "The far glass must change what is seen through the near glass.");
        });
    }

    [Test]
    public void Capture_counts_follow_refracting_objects_and_multi_part_models()
    {
        var camera = CreateCamera();
        TransparentMaterial Glass() => new()
        {
            Color = { Value = Colors.White },
            Opacity = { Value = 0.5f },
            IndexOfRefraction = { Value = 1.5f },
            Roughness = { Value = 0f },
            Thickness = { Value = 1f },
        };

        var three = new List<Object3D>
        {
            CreatePane(Glass(), position: new Vector3(-0.9f, 0, 0)),
            CreatePane(Glass(), position: new Vector3(0, 0, 1f)),
            CreatePane(Glass(), position: new Vector3(0.9f, 0, 0)),
        };
        Rendered threeRendered = Render(camera, three, [], s_background);
        Assert.Multiple(() =>
        {
            Assert.That(threeRendered.EntryCount, Is.EqualTo(3));
            Assert.That(threeRendered.CaptureCount, Is.EqualTo(3), "Three refracting objects capture three times.");
        });

        var extrusion = new Extrusion3D
        {
            Depth = { Value = 10f },
            Material = { Value = Glass() },
        };
        extrusion.Children.Add(new RectShape
        {
            Width = { Value = 70f },
            Height = { Value = 70f },
            Fill = { Value = Brushes.Red },
            Transform = { Value = new TranslateTransform(29.5f, 29.5f) },
        });
        Rendered extrusionRendered = Render(camera, [extrusion], [], s_background);
        Assert.Multiple(() =>
        {
            Assert.That(extrusionRendered.EntryCount, Is.EqualTo(2), "The model draws two glass parts.");
            Assert.That(extrusionRendered.CaptureCount, Is.EqualTo(1), "All parts of one model share one capture.");
        });

        TransparentMaterial roughSides = Glass();
        roughSides.Roughness.Value = 0.8f;
        extrusion.SideMaterial.Value = roughSides;
        Rendered roughSidesRendered = Render(camera, [extrusion], [], s_background);
        Assert.Multiple(() =>
        {
            Assert.That(roughSidesRendered.EntryCount, Is.EqualTo(2));
            Assert.That(roughSidesRendered.CaptureCount, Is.EqualTo(1),
                "A rough part after a smooth one blurs the same capture, which does not show the smooth part.");
        });

        var nonRefractingMaterial = new TransparentMaterial
        {
            Color = { Value = Colors.White },
            Opacity = { Value = 0.5f },
            IndexOfRefraction = { Value = 1.5f },
            Roughness = { Value = 0.1f },
            Thickness = { Value = 0f },
        };
        Rendered nonRefracting = Render(camera, [CreatePane(nonRefractingMaterial)], [], s_background);
        Assert.That(nonRefracting.CaptureCount, Is.EqualTo(0), "A material without thickness does not capture.");
    }

    [Test]
    public void Unlit_card_behind_glass_is_refracted()
    {
        var camera = CreateCamera();
        var card = CreateCard(CreateRampMap("card-refract-ramp.png"), width: 8f, height: 8f, z: 3f);
        var material = new TransparentMaterial
        {
            Color = { Value = Colors.White },
            Opacity = { Value = 0f },
            IndexOfRefraction = { Value = 1.5f },
            Roughness = { Value = 0f },
            Thickness = { Value = 1.2f },
        };
        Plane3D pane = CreatePane(material, rotation: new Vector3(90, 30, 0));
        Matrix4x4 world = PlaneWorld(pane);
        Rendered reference = Render(camera, [card], [], s_background);
        Rendered actual = Render(camera, [card, pane], [], s_background);
        (Matrix4x4 view, Matrix4x4 projection) = CameraMatrices(camera);
        Vector2 uv0 = FramePixelUv(Center, Center);
        Vector3 normal = Vector3.Normalize(Vector3.TransformNormal(new Vector3(0, -1, 0), world));
        Refraction refraction = ComputeRefraction(
            Vector3.Zero, normal, camera.Position.Value, view, projection, 1.2f, 1.5f, 1f, uv0);
        Vector4 behind = SampleBilinear(reference.Pixels, reference.Width, reference.Height, refraction.Uv1);
        Vector4 expected = CompositeSurfaceOnly(
            material, normal, Vector3.Zero, camera.Position.Value, behind, material.Opacity.Value);
        Vector4 pixel = actual.ReadFramePixel(Center, Center);
        Vector4 unrefracted = SampleBilinear(reference.Pixels, reference.Width, reference.Height, uv0);
        TestContext.Out.WriteLine($"Card through glass: pixel {pixel}, expected {expected}, plain {unrefracted}");
        Assert.Multiple(() =>
        {
            Assert.That(actual.CaptureCount, Is.EqualTo(1));
            Assert.That(Vector4.Distance(pixel, expected), Is.LessThan(0.02f));
            Assert.That(Vector4.Distance(pixel, unrefracted), Is.GreaterThan(0.02f));
        });
    }

    [Test]
    public void Opaque_object_in_front_of_the_glass_does_not_bleed_into_it()
    {
        var camera = CreateCamera();
        Color background = Color.FromRgb(30, 160, 70);
        Color ambientColor = Colors.White;
        const float ambientIntensity = 1f;
        const float thickness = 2f;
        var glassMaterial = new TransparentMaterial
        {
            Color = { Value = Colors.White },
            Opacity = { Value = 0f },
            IndexOfRefraction = { Value = 1.5f },
            Roughness = { Value = 0f },
            Thickness = { Value = thickness },
        };
        Plane3D pane = CreatePane(glassMaterial, rotation: new Vector3(60, 0, 0));
        Matrix4x4 world = PlaneWorld(pane);
        (Matrix4x4 view, Matrix4x4 projection) = CameraMatrices(camera);
        Vector2 uv0 = FramePixelUv(Center, Center);
        Vector3 normal = Vector3.Normalize(Vector3.TransformNormal(new Vector3(0, -1, 0), world));
        Refraction refraction = ComputeRefraction(
            Vector3.Zero, normal, camera.Position.Value, view, projection, thickness, 1.5f, 1f, uv0);
        Vector3 spherePosition = WorldPointOnRayAtZ(
            view, projection, refraction.Uv1, -1f);
        var occluder = new Sphere3D
        {
            Radius = { Value = 0.08f },
            Position = { Value = spherePosition },
            Material =
            {
                Value = new PBRMaterial
                {
                    Albedo = { Value = Colors.Red },
                    Roughness = { Value = 0.8f },
                },
            },
        };
        Rendered reference = Render(
            camera, [occluder], [], background, ambientColor, ambientIntensity);
        Rendered actual = Render(
            camera, [occluder, pane], [], background, ambientColor, ambientIntensity);
        Vector4 behind = SampleBilinear(reference.Pixels, reference.Width, reference.Height, uv0);
        Vector4 expected = CompositeSurfaceOnly(
            glassMaterial, normal, Vector3.Zero, camera.Position.Value, behind,
            glassMaterial.Opacity.Value, ambientColor, ambientIntensity);
        Vector4 pixel = actual.ReadFramePixel(Center, Center);
        Vector4 occluderColor = SampleBilinear(
            reference.Pixels, reference.Width, reference.Height, refraction.Uv1);
        TestContext.Out.WriteLine(
            $"Occluder at {spherePosition}: pixel {pixel}, expected {expected}, occluder color {occluderColor}");
        Assert.Multiple(() =>
        {
            Assert.That(actual.CaptureCount, Is.EqualTo(1));
            Assert.That(Vector4.Distance(pixel, expected), Is.LessThan(0.02f),
                "Near opaque objects fall back to the unrefracted background.");
            Assert.That(Vector4.Distance(behind, occluderColor), Is.GreaterThan(0.1f),
                "The refracted position must look at the opaque object.");
        });
    }

    [TestCase(129)]
    [TestCase(258)]
    public void Roughness_blurs_an_edge_through_the_glass_and_scales_with_the_image(int size)
    {
        var camera = CreateCamera();
        ImageTextureSource edgeMap = CreateMap(
            $"edge-{size}.png", 128, 1,
            (x, _) => x < 64 ? ((byte)255, (byte)0, (byte)0, (byte)255) : ((byte)0, (byte)0, (byte)255, (byte)255));
        var card = CreateCard(edgeMap, width: 8f, height: 8f, z: 3f);
        float MeasureWidth(float roughness)
        {
            var material = new TransparentMaterial
            {
                Color = { Value = Colors.White },
                Opacity = { Value = 0f },
                IndexOfRefraction = { Value = 1.5f },
                Roughness = { Value = roughness },
                Thickness = { Value = 10f },
            };
            Rendered rendered = Render(
                camera, [card, CreatePane(material)], [], s_background, width: size, height: size);
            int xStart = (int)(size * 0.28f);
            int xEnd = (int)(size * 0.72f);
            int yStart = (int)(size * 0.35f);
            int yEnd = (int)(size * 0.65f);
            int mixedTotal = 0;
            int rows = 0;
            for (int y = yStart; y < yEnd; y++)
            {
                int mixed = 0;
                for (int x = xStart; x < xEnd; x++)
                {
                    Vector4 pixel = rendered.ReadFramePixel(x, y);
                    if (pixel.X > 0.02f && pixel.Z > 0.02f)
                        mixed++;
                }
                mixedTotal += mixed;
                rows++;
            }
            return mixedTotal / (float)rows / size;
