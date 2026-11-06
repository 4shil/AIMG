using System.Numerics;
using System.Runtime.InteropServices;
using Beutl.Composition;
using Beutl.Graphics;
using Beutl.Graphics.Backend;
using Beutl.Graphics.Rendering;
using Beutl.Graphics.Rendering.Cache;
using Beutl.Graphics.Shapes;
using Beutl.Graphics3D;
using Beutl.Graphics3D.Camera;
using Beutl.Graphics3D.Materials;
using Beutl.Graphics3D.Primitives;
using Beutl.Graphics3D.Skyboxes;
using Beutl.Graphics3D.Textures;
using Beutl.Media;
using Beutl.Media.Source;
using SkiaSharp;

namespace Beutl.Graphics3DTests;

[TestFixture]
[NonParallelizable]
public sealed class EnvironmentLightingTests
{
    private const int Size = 65;
    private const float CameraDistance = 350f;

    [Test]
    public void OffByDefault_MatchesExplicitOffAndDoesNotCapture()
    {
        GpuTestEnvironment.EnsureAvailable();
        GpuTestEnvironment.InvokeOnRenderThread(() =>
        {
            using var defaultScene = new TestScene(SolidSky(Colors.Blue));
            Frame defaultFrame = defaultScene.Render();
            using var defaultSkybox = new TestScene(SolidSky(Colors.Blue));
            defaultSkybox.Scene.Skybox.Value!.LightsScene.Value = false;
            Frame explicitOffFrame = defaultSkybox.Render();

            Assert.That(defaultScene.CaptureCount, Is.EqualTo(0));
            Assert.That(defaultSkybox.CaptureCount, Is.EqualTo(0));
            Assert.That(explicitOffFrame.Color, Is.EqualTo(defaultFrame.Color));
        });
    }

    [Test]
    public void SixWorldDirections_ReflectTheSkyboxInTheExpectedFaces()
    {
        GpuTestEnvironment.EnsureAvailable();
        WithImage(96, 48, (x, y) => y < 12 ? SKColors.Red
            : y >= 36 ? SKColors.Blue
            : x < 12 || x >= 84 ? SKColors.Magenta
            : x < 36 ? SKColors.Lime : x < 60 ? SKColors.Cyan : SKColors.Yellow, image =>
        {
            GpuTestEnvironment.InvokeOnRenderThread(() =>
            {
                var skybox = new EquirectangularSkybox
                {
                    Texture = { Value = image },
                    LightsScene = { Value = true },
                    ShowBackground = { Value = false },
                };
                using var scene = new TestScene(skybox);
                var sphere = new Sphere3D
                {
                    Radius = { Value = 100f },
                    Material = { Value = Metal(Colors.White, 0.04f) },
                };
                scene.Scene.Objects.Add(sphere);

                (Vector3 Direction, Color Expected)[] directions =
                [
                    (Vector3.UnitX, Colors.Cyan),
                    (-Vector3.UnitX, Colors.Magenta),
                    (Vector3.UnitY, Colors.Blue),
                    (-Vector3.UnitY, Colors.Red),
                    (Vector3.UnitZ, Colors.Lime),
                    (-Vector3.UnitZ, Colors.Yellow),
                ];
                foreach ((Vector3 direction, Color expected) in directions)
                {
                    Look(scene.Camera, direction);
                    Vector4 actual = scene.Render().Center;
                    Vector4 expectedLinear = expected.ToLinear();
                    Assert.That(Vector3.Distance(new Vector3(actual.X, actual.Y, actual.Z),
                        new Vector3(expectedLinear.X, expectedLinear.Y, expectedLinear.Z)),
                        Is.LessThan(0.06f),
                        $"{direction}: expected {expected}, got {actual}");
                }
            });
        });
    }

    private const int OffCenterImageWidth = 96;
    private const int OffCenterImageHeight = 48;
    private const int OffCenterColumns = 8;
    private const int OffCenterRows = 4;

    private static SKColor BlockColor(int column, int row)
    {
        int index = row * OffCenterColumns + column;
        byte[] levels = [30, 110, 190, 255];
        byte red = levels[index & 3];
        byte green = levels[(index >> 2) & 3];
        byte blue = (index & 16) == 0 ? (byte)30 : (byte)255;
        return new SKColor(red, green, blue);
    }

    [Test]
    public void OffCenterReflections_FollowTheFaceDirectionMapping()
    {
        GpuTestEnvironment.EnsureAvailable();
        WithImage(OffCenterImageWidth, OffCenterImageHeight,
            (x, y) => BlockColor(x * OffCenterColumns / OffCenterImageWidth,
                y * OffCenterRows / OffCenterImageHeight), image =>
        {
            GpuTestEnvironment.InvokeOnRenderThread(() =>
            {
                var skybox = new EquirectangularSkybox
                {
                    Texture = { Value = image },
                    LightsScene = { Value = true },
                    ShowBackground = { Value = false },
                };
                using var scene = new TestScene(skybox);
                scene.Scene.Objects.Add(new Sphere3D
                {
                    Radius = { Value = 100f },
                    Material = { Value = Metal(Colors.White, 0.04f) },
                });

                var coveredFaces = new HashSet<int>();
                for (int row = 0; row < OffCenterRows; row++)
                {
                    for (int column = 0; column < OffCenterColumns; column++)
                    {
                        // Aim at each color block center so filtering stays inside one block.
                        float u = (column + 0.5f) / OffCenterColumns;
                        float v = (row + 0.5f) / OffCenterRows;
                        float longitude = (u - 0.5f) * MathF.PI * 2f;
                        float theta = v * MathF.PI;
                        float sinTheta = MathF.Sin(theta);
                        Vector3 environment = new(
                            MathF.Cos(longitude) * sinTheta,
                            MathF.Cos(theta),
                            MathF.Sin(longitude) * sinTheta);
                        Vector3 world = Vector3.Normalize(new Vector3(environment.X, -environment.Y, -environment.Z));

                        float ax = MathF.Abs(world.X);
                        float ay = MathF.Abs(world.Y);
                        float az = MathF.Abs(world.Z);
                        int face = ax >= ay && ax >= az ? (world.X > 0 ? 0 : 1)
                            : ay >= az ? (world.Y > 0 ? 2 : 3)
                            : (world.Z > 0 ? 4 : 5);
                        coveredFaces.Add(face);

                        SKColor block = BlockColor(column, row);
                        Vector4 expected = Color.FromRgb(block.Red, block.Green, block.Blue).ToLinear();

                        Look(scene.Camera, world);
                        Vector4 actual = scene.Render().Center;
                        Assert.That(Vector3.Distance(new Vector3(actual.X, actual.Y, actual.Z),
                            new Vector3(expected.X, expected.Y, expected.Z)),
                            Is.LessThan(0.05f),
                            $"block ({column}, {row}) face {face} world {world}: expected {expected}, got {actual}");
                    }
                }

                Assert.That(coveredFaces, Is.EquivalentTo(new[] { 0, 1, 2, 3, 4, 5 }));
            });
        });
    }

    // Reflections pass through the face matrices twice, once for the capture and once for the filtered maps, so a wrong
    // matrix can cancel out there. Diffuse light mixes all faces and does not.
    [Test]
    public void DiffuseLight_MatchesAnIntegralOverTheEnvironment()
    {
        GpuTestEnvironment.EnsureAvailable();
        WithImage(OffCenterImageWidth, OffCenterImageHeight,
            (x, y) => DiffuseBlockColor(x * OffCenterColumns / OffCenterImageWidth,
                y * OffCenterRows / OffCenterImageHeight), image =>
        {
            GpuTestEnvironment.InvokeOnRenderThread(() =>
            {
                var skybox = new EquirectangularSkybox
                {
                    Texture = { Value = image },
                    LightsScene = { Value = true },
                    ShowBackground = { Value = false },
                };
                using var scene = new TestScene(skybox);
                scene.Scene.Objects.Add(new Sphere3D
                {
                    Radius = { Value = 100f },
                    Material = { Value = Dielectric(Colors.White, 1f) },
                });

                // Every axis leads once, so that each cube face is also read away from its center. The lengths differ
                // because SwiftShader picks a wrong face exactly at a cube corner.
                foreach (Vector3 scale in (Vector3[])[new(1f, 0.8f, 0.6f), new(0.6f, 1f, 0.8f), new(0.8f, 0.6f, 1f)])
                {
                    for (int corner = 0; corner < 8; corner++)
                    {
                        Vector3 normal = Vector3.Normalize(scale * new Vector3(
                            (corner & 1) == 0 ? 1 : -1, (corner & 2) == 0 ? 1 : -1, (corner & 4) == 0 ? 1 : -1));
                        Look(scene.Camera, normal);
                        Vector4 actual = scene.Render().Center;
                        // 4% is reflected instead of scattered.
                        Vector3 expected = IntegrateDiffuse(normal) * 0.96f;
                        Assert.That(Vector3.Distance(new Vector3(actual.X, actual.Y, actual.Z), expected),
                            Is.LessThan(0.01f), $"normal {normal}: expected {expected}, got {actual}");
                    }
                }
            });
        });

        // Three separate bright patches, none of them symmetric to another.
        static SKColor DiffuseBlockColor(int column, int row) => (column, row) switch
        {
            (1, 1) => SKColors.Red,
            (4, 2) => SKColors.Lime,
            (6, 1) or (7, 3) => SKColors.Blue,
            _ => SKColors.Black,
        };

        static Vector3 IntegrateDiffuse(Vector3 normal)
        {
            const int Width = 256;
            const int Height = 128;
            Vector3 sum = Vector3.Zero;
            float weightSum = 0f;
            for (int y = 0; y < Height; y++)
            {
                float theta = (y + 0.5f) / Height * MathF.PI;
                for (int x = 0; x < Width; x++)
                {
                    float longitude = ((x + 0.5f) / Width - 0.5f) * 2f * MathF.PI;
                    // Environment space is Y-up with +Z toward the viewer; the world is Y-down with +Z away.
                    var world = new Vector3(
                        MathF.Cos(longitude) * MathF.Sin(theta),
                        -MathF.Cos(theta),
                        -MathF.Sin(longitude) * MathF.Sin(theta));
                    float weight = MathF.Max(Vector3.Dot(normal, world), 0f) * MathF.Sin(theta);
                    SKColor color = DiffuseBlockColor(x * OffCenterColumns / Width, y * OffCenterRows / Height);
                    sum += new Vector3(color.Red, color.Green, color.Blue) / 255f * weight;
                    weightSum += weight;
                }
            }

            return sum / weightSum;
        }
    }

    [Test]
    public void ConstantWhiteEnvironment_LightsWhiteSurfacesCloseToWhite()
    {
        GpuTestEnvironment.EnsureAvailable();
        GpuTestEnvironment.InvokeOnRenderThread(() =>
        {
            ProceduralSkybox skybox = SolidSky(Colors.White);
            skybox.LightsScene.Value = true;
            using var scene = new TestScene(skybox);
            Look(scene.Camera, -Vector3.UnitZ);

            // A white metal returns all the light at every roughness.
            foreach (float roughness in (float[])[0f, 0.3f, 0.5f, 0.7f, 1f])
            {
                scene.Scene.Objects.Clear();
                scene.Scene.Objects.Add(new Sphere3D
                {
                    Radius = { Value = 100f },
                    Material = { Value = Metal(Colors.White, roughness) },
                });
                Vector4 metal = scene.Render().Center;
                Assert.That(Vector4.Distance(metal, Vector4.One), Is.LessThan(0.05f), $"metal roughness {roughness}: {metal}");
            }

            scene.Scene.Objects.Clear();
            scene.Scene.Objects.Add(new Sphere3D
            {
                Radius = { Value = 100f },
                Material = { Value = Dielectric(Colors.White, 1f) },
            });
            Vector4 dielectric = scene.Render().Center;
            Assert.That(dielectric.X, Is.InRange(0.9f, 1.05f), "dielectric red");
            Assert.That(dielectric.Y, Is.InRange(0.9f, 1.05f), "dielectric green");
            Assert.That(dielectric.Z, Is.InRange(0.9f, 1.05f), "dielectric blue");
        });
    }

    [Test]
    public void RoughnessBlursTheReflectionAcrossTheHorizon()
    {
        GpuTestEnvironment.EnsureAvailable();
        WithImage(32, 16, (_, y) => y < 8 ? SKColors.Red : SKColors.Blue, image =>
        {
            GpuTestEnvironment.InvokeOnRenderThread(() =>
            {
                var skybox = new EquirectangularSkybox
                {
                    Texture = { Value = image },
                    LightsScene = { Value = true },
                    ShowBackground = { Value = false },
                };
                using var scene = new TestScene(skybox, width: 128, height: 128);
                var sphere = new Sphere3D
                {
                    Radius = { Value = 100f },
                    Material = { Value = Metal(Colors.White, 0.1f) },
                };
                scene.Scene.Objects.Add(sphere);
                Look(scene.Camera, -Vector3.UnitZ);

                int sharpMixed = CountMixedPixels(scene.Render());
                sphere.Material.Value = Metal(Colors.White, 0.8f);
                int blurredMixed = CountMixedPixels(scene.Render());

                Assert.That(sharpMixed, Is.GreaterThan(0));
                Assert.That(blurredMixed, Is.GreaterThan(sharpMixed * 2),
                    $"Transition should be wider at roughness 0.8 ({blurredMixed}) than 0.1 ({sharpMixed}).");

                static int CountMixedPixels(Frame frame)
                {
                    int mixed = 0;
                    for (int y = 0; y < frame.Size.Height; y++)
                    {
                        Vector4 pixel = frame.Pixel(frame.Size.Width / 2, y);
                        if (MathF.Min(pixel.X, pixel.Z) > 0.03f && MathF.Max(pixel.X, pixel.Z) > 0.1f)
                            mixed++;
                    }

                    return mixed;
                }
            });
        });
    }

    [Test]
    public void ShowBackgroundOff_LeavesBackgroundTransparentWhileLightingTheObject()
    {
        GpuTestEnvironment.EnsureAvailable();
        GpuTestEnvironment.InvokeOnRenderThread(() =>
        {
            ProceduralSkybox skybox = SolidSky(Colors.White);
            skybox.ShowBackground.Value = false;
            skybox.LightsScene.Value = true;
            using var scene = new TestScene(skybox);
            scene.Scene.BackgroundColor.Value = Colors.Transparent;
            scene.Scene.Objects.Add(new Sphere3D
            {
                Radius = { Value = 100f },
                Material = { Value = Dielectric(Colors.White, 1f) },
            });
            Look(scene.Camera, -Vector3.UnitZ);

            Frame frame = scene.Render();
            Vector4 background = frame.Pixel(2, 2);
            Assert.That(background.W, Is.LessThan(0.01f), "background alpha");
            Assert.That(background.X, Is.LessThan(0.01f), "background red");
            Assert.That(background.Y, Is.LessThan(0.01f), "background green");
            Assert.That(background.Z, Is.LessThan(0.01f), "background blue");

            Vector4 center = frame.Center;
            Assert.That(center.X, Is.GreaterThan(0.5f), "object red");
            Assert.That(center.Y, Is.GreaterThan(0.5f), "object green");
            Assert.That(center.Z, Is.GreaterThan(0.5f), "object blue");
        });
    }

    [Test]
    public void LightingIntensity_DoublesTheEnvironmentLightButNotTheBackground()
