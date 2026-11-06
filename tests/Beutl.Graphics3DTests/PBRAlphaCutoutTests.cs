using System.Numerics;
using System.Runtime.InteropServices;
using Beutl.Composition;
using Beutl.Graphics.Backend;
using Beutl.Graphics3D;
using Beutl.Graphics3D.Camera;
using Beutl.Graphics3D.Lighting;
using Beutl.Graphics3D.Materials;
using Beutl.Graphics3D.Meshes;
using Beutl.Graphics3D.Models;
using Beutl.Graphics3D.Primitives;
using Beutl.Graphics3D.Textures;
using Beutl.Media;
using Beutl.Media.Source;
using SkiaSharp;

namespace Beutl.Graphics3DTests;

[TestFixture]
[NonParallelizable]
public sealed class PBRAlphaCutoutTests
{
    private const int Size = 128;
    private const float CameraDistance = 4.8284271f;

    private IGraphicsContext _context = null!;
    private DirectoryInfo _directory = null!;

    [OneTimeSetUp]
    public void OneTimeSetUp()
    {
        _context = GpuTestEnvironment.EnsureAvailable();
        _directory = Directory.CreateTempSubdirectory("beutl-pbr-cutout-");
    }

    [OneTimeTearDown]
    public void OneTimeTearDown()
    {
        _directory.Delete(true);
    }

    [TestCase(1)]
    [TestCase(4)]
    public void Holes_show_the_object_behind_and_kept_texels_show_the_lit_color(int sampleCount)
    {
        ImageTextureSource map = CreateMap("half.png", 2, 1, [(255, 255, 255, 0), (255, 255, 255, 255)]);
        (byte[] pixels, int samples) = RenderHolesScene(map, cutoff: 0.5f, sampleCount);
        Assert.That(samples, Is.EqualTo(sampleCount));

        Vector4 left = ReadPixel(pixels, Size, 48, 64);
        Vector4 right = ReadPixel(pixels, Size, 80, 64);
        TestContext.Out.WriteLine($"Samples {sampleCount}: left {left}, right {right}");
        Assert.Multiple(() =>
        {
            Assert.That(left.X, Is.GreaterThan(0.9f), "The transparent half shows the red object behind it.");
            Assert.That(left.Y, Is.LessThan(0.1f));
            Assert.That(right.X, Is.GreaterThan(0.9f), "The kept half shows the lit white surface.");
            Assert.That(right.Y, Is.GreaterThan(0.9f));
            Assert.That(right.Z, Is.GreaterThan(0.9f));
        });
    }

    [Test]
    public void Msaa_diagonal_alpha_edge_has_partial_pixels_and_no_dark_fringe()
    {
        ImageTextureSource map = CreateMap("edge.png", 256, 256, (x, y) =>
        {
            byte alpha = (byte)MathF.Round(Math.Clamp((x - y) / 8f + 0.5f, 0f, 1f) * 255);
            return ((byte)255, (byte)255, (byte)255, alpha);
        });
        (byte[] pixels, int samples) = RenderDiagonalEdge(map, sampleCount: 4);
        Assert.That(samples, Is.EqualTo(4));

        ReadOnlySpan<Half> values = MemoryMarshal.Cast<byte, Half>(pixels);
        var partialValues = new SortedSet<float>();
        int edgeRows = 0;
        int rowsWithPartial = 0;
        for (int y = 35; y <= 92; y++)
        {
            edgeRows++;
            bool rowHasPartial = false;
            for (int x = y - 2; x <= y + 2; x++)
            {
                float red = ReadColor(values, Size, x, y).X;
                if (red > 0.1f && red < 0.9f)
                {
                    rowHasPartial = true;
                    partialValues.Add(MathF.Round(red, 3));
                }
            }
            if (rowHasPartial) rowsWithPartial++;
        }

        int dark = 0;
        Vector4 darkest = Vector4.One;
        for (int y = 34; y <= 93; y++)
        {
            for (int x = 34; x <= 93; x++)
            {
                Vector4 color = ReadColor(values, Size, x, y);
                // Both the lit surface and the white background have full green.
                if (color.Y < 0.98f)
                {
                    dark++;
                    if (color.Y < darkest.Y) darkest = color;
                }
            }
        }

        TestContext.Out.WriteLine(
            $"Edge: partial rows {rowsWithPartial}/{edgeRows}, values {string.Join(", ", partialValues.Take(8))}, dark {dark}, darkest {darkest}");
        Assert.Multiple(() =>
        {
            Assert.That(partialValues, Has.Count.GreaterThan(0), "Expected partial edge pixels.");
            Assert.That(rowsWithPartial, Is.GreaterThanOrEqualTo(edgeRows / 2));
            Assert.That(dark, Is.Zero, "No pixel is darker than both the surface and the background beside it.");
        });
    }

    // Without a map the color's own alpha decides for the whole surface. A kept surface shows its full color.
    [TestCase(100, 0f)]
    [TestCase(200, 1f)]
    public void Without_a_map_the_alpha_of_the_color_keeps_or_drops_the_surface(int alpha, float green)
    {
        var material = new PBRMaterial
        {
            Albedo = { Value = new Color((byte)alpha, 255, 255, 255) },
            AlphaCutoff = { Value = 0.5f },
        };
        (byte[] pixels, _) = RenderInFrontOfRed(material, sampleCount: 4);

        Vector4 center = ReadPixel(pixels, Size, 64, 64);
        Assert.Multiple(() =>
        {
            Assert.That(center.X, Is.EqualTo(1f).Within(0.02f));
            Assert.That(center.Y, Is.EqualTo(green).Within(0.02f));
        });
    }

    [Test]
    public void Repeating_map_cuts_every_repetition()
    {
        // Texel (0, 0) is transparent; the other three texels of each 2x2 tile are opaque.
        ImageTextureSource map = CreateMap("tile.png", 2, 2, [
            (255, 255, 255, 0), (255, 255, 255, 255),
            (255, 255, 255, 255), (255, 255, 255, 255),
        ]);
        var material = new PBRMaterial
        {
            AlbedoMap = { Value = map },
            AlphaCutoff = { Value = 0.5f },
        };
        ModelMesh mesh = CreateFacingCameraQuad(3f, 3f, uvMax: 3f);
        var quad = new MeshObject3D { Mesh = { Value = mesh }, Material = { Value = material } };
        byte[] pixels = RenderObjects([quad], [], new Vector3(0, 0, -CameraDistance), Vector3.Zero, -Vector3.UnitY,
            Colors.Red, Colors.White, 1f, sampleCount: 1);

        ReadOnlySpan<Half> values = MemoryMarshal.Cast<byte, Half>(pixels);
        int holes = 0;
        int kept = 0;
        for (int tileY = 0; tileY < 3; tileY++)
        {
            for (int tileX = 0; tileX < 3; tileX++)
            {
                int tileHoles = 0;
                int tileKept = 0;
                for (int qy = 0; qy < 2; qy++)
                {
                    for (int qx = 0; qx < 2; qx++)
                    {
                        int sampleX = 16 + (int)MathF.Round((tileX + 0.25f + qx * 0.5f) * 32f);
                        int sampleY = 16 + (int)MathF.Round((tileY + 0.25f + qy * 0.5f) * 32f);
                        Vector4 color = ReadColor(values, Size, sampleX, sampleY);
                        if (color.X > 0.9f && color.Y < 0.1f && color.Z < 0.1f)
                        {
                            tileHoles++;
                            holes++;
                        }
                        else if (color.X > 0.9f && color.Y > 0.9f && color.Z > 0.9f)
                        {
                            tileKept++;
                            kept++;
                        }
                    }
                }

                Assert.That(tileHoles, Is.EqualTo(1), $"Tile ({tileX}, {tileY}) has one transparent texel.");
                Assert.That(tileKept, Is.EqualTo(3), $"Tile ({tileX}, {tileY}) has three opaque texels.");
            }
        }

        TestContext.Out.WriteLine($"Repeating map: holes {holes}, kept {kept}");
        Assert.Multiple(() =>
        {
            Assert.That(holes, Is.EqualTo(9));
            Assert.That(kept, Is.EqualTo(27));
        });
    }

    [Test]
    public void Cutoff_zero_with_a_transparent_map_renders_like_the_same_colors_with_opaque_alpha()
    {
        ImageTextureSource transparent = CreateMap("transparent-colors.png", 2, 1, [
            (255, 0, 0, 0), (0, 255, 0, 0),
        ]);
        ImageTextureSource opaque = CreateMap("opaque-colors.png", 2, 1, [
            (255, 0, 0, 255), (0, 255, 0, 255),
        ]);
        byte[] before = RenderMapPlane(transparent);
        byte[] after = RenderMapPlane(opaque);

        Assert.That(after, Is.EqualTo(before));
    }

    [Test]
    public void Double_sided_draws_a_plane_from_behind_lit_by_a_light_on_the_viewer_side()
    {
        byte[] front = RenderLitPlane(doubleSided: false, front: true);
        byte[] backOff = RenderLitPlane(doubleSided: false, front: false);
        byte[] backOn = RenderLitPlane(doubleSided: true, front: false);

        Vector4 frontCenter = ReadPixel(front, Size, 64, 64);
        Vector4 offCenter = ReadPixel(backOff, Size, 64, 64);
        Vector4 onCenter = ReadPixel(backOn, Size, 64, 64);
        TestContext.Out.WriteLine($"Front {frontCenter}, back off {offCenter}, back on {onCenter}");
        Assert.Multiple(() =>
        {
            Assert.That(onCenter.X, Is.GreaterThan(0.9f), "A double-sided plane seen from behind is drawn and lit.");
            Assert.That(onCenter.Y, Is.GreaterThan(0.9f));
            Assert.That(onCenter.Z, Is.GreaterThan(0.9f));
            Assert.That(frontCenter.Y, Is.EqualTo(onCenter.Y).Within(0.02f), "Front and back have the same brightness.");
            Assert.That(offCenter.Z, Is.GreaterThan(0.9f), "A one-sided plane is culled from behind.");
            Assert.That(offCenter.X, Is.LessThan(0.1f));
            Assert.That(offCenter.Y, Is.LessThan(0.1f));
        });
    }

    // A mirroring scale reverses the winding, so what the rasterizer calls a front face is the back of the surface.
    [TestCase(true)]
    [TestCase(false)]
    public void Double_sided_lights_a_mirrored_plane_as_the_plain_one(bool front)
    {
        Vector4 plain = ReadPixel(RenderLitPlane(doubleSided: true, front), Size, 64, 64);
        Vector4 mirrored = ReadPixel(RenderLitPlane(doubleSided: true, front, mirrored: true), Size, 64, 64);

        Assert.Multiple(() =>
        {
            Assert.That(plain.Y, Is.GreaterThan(0.9f));
            Assert.That(mirrored.Y, Is.EqualTo(plain.Y).Within(0.02f));
        });
    }

    [TestCase("Directional")]
    [TestCase("Spot")]
    [TestCase("Point")]
    public void Cutout_caster_with_a_repeating_map_casts_a_smaller_shadow(string lightType)
    {
        ImageTextureSource opaque = CreateMap("white.png", 2, 1, [
            (255, 255, 255, 255), (255, 255, 255, 255),
        ]);
        ImageTextureSource half = CreateMap("repeating.png", 2, 1, [
            (255, 255, 255, 0), (255, 255, 255, 255),
        ]);
        int whole = RenderShadowCount(lightType, opaque);
        int cutout = RenderShadowCount(lightType, half);
        TestContext.Out.WriteLine($"{lightType}: whole {whole}, cutout {cutout}");
        Assert.Multiple(() =>
        {
            Assert.That(whole, Is.GreaterThan(500), "An opaque caster casts its whole shadow.");
            Assert.That(cutout, Is.GreaterThan(whole / 5), "The cut-out caster still casts part of its shadow.");
            Assert.That(cutout, Is.LessThan(whole * 7 / 10), "The repeating transparent texels cut the shadow.");
        });
    }

    [Test]
    public void Switching_one_material_resource_between_variants_renders_like_fresh_materials()
    {
        ImageTextureSource map = CreateMap("switch.png", 2, 1, [
            (255, 255, 255, 0), (255, 255, 255, 255),
        ]);
        (float Cutoff, bool DoubleSided)[] frames =
        [
            (0f, false), (0.5f, false), (0.5f, true), (0f, true),
            (0f, false), (0.5f, false), (0.5f, true), (0.5f, false),
        ];

        byte[][] rendered = GpuTestEnvironment.InvokeOnRenderThread(() =>
        {
            using var renderer = new Renderer3D(_context);
            renderer.Initialize(Size, Size);
            var composition = new CompositionContext(MediaTime.Zero);
            using var cameraResource = CreateCamera(composition, front: true);
            var far = new Plane3D
            {
                Width = { Value = 2f },
                Height = { Value = 2f },
                Rotation = { Value = new Vector3(90, 0, 0) },
                Position = { Value = new Vector3(0, 0, 1) },
                Material = { Value = new PBRMaterial { Albedo = { Value = Colors.Red } } },
            };
            using var farResource = (Object3D.Resource)far.ToResource(composition);

            var material = new PBRMaterial { AlbedoMap = { Value = map } };
            using var materialResource = (PBRMaterial.Resource)material.ToResource(composition);
            using var nearResource = (Object3D.Resource)new Plane3D
            {
                Width = { Value = 2f },
                Height = { Value = 2f },
                Rotation = { Value = new Vector3(90, 0, 0) },
            }.ToResource(composition);
            nearResource.Material = materialResource;

            var results = new List<byte[]>();
            foreach ((float cutoff, bool doubleSided) in frames)
            {
                material.AlphaCutoff.Value = cutoff;
                material.DoubleSided.Value = doubleSided;
                bool changed = false;
                materialResource.Reconcile(material, composition, ref changed);
                renderer.Render(composition, cameraResource, [nearResource, farResource], [], Colors.Black, Colors.White, 1f);
                byte[] actual = renderer.DownloadPixels();

                var freshMaterial = new PBRMaterial
                {
                    AlbedoMap = { Value = map },
                    AlphaCutoff = { Value = cutoff },
                    DoubleSided = { Value = doubleSided },
                };
                var freshNear = new Plane3D
                {
                    Width = { Value = 2f },
                    Height = { Value = 2f },
                    Rotation = { Value = new Vector3(90, 0, 0) },
                    Material = { Value = freshMaterial },
                };
                using var freshResource = (Object3D.Resource)freshNear.ToResource(composition);
                renderer.Render(composition, cameraResource, [freshResource, farResource], [], Colors.Black, Colors.White, 1f);
                byte[] expected = renderer.DownloadPixels();
                Assert.That(actual, Is.EqualTo(expected),
                    $"Frame cutoff={cutoff}, doubleSided={doubleSided} must match a fresh material.");
                results.Add(actual);
            }
            return results.ToArray();
        });

