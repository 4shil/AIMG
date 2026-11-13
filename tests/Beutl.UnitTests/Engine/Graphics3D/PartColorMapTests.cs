using System.Numerics;

using Beutl.Composition;
using Beutl.Graphics;
using Beutl.Graphics.Backend;
using Beutl.Graphics.Rendering;
using Beutl.Graphics.Rendering.Cache;
using Beutl.Graphics.Rendering.Requests;
using Beutl.Graphics.Shapes;
using Beutl.Graphics3D;
using Beutl.Graphics3D.Camera;
using Beutl.Graphics3D.Lighting;
using Beutl.Graphics3D.Materials;
using Beutl.Graphics3D.Meshes;
using Beutl.Graphics3D.Models;
using Beutl.Graphics3D.Textures;
using Beutl.Media;
using Beutl.Media.Source;
using SkiaSharp;

namespace Beutl.UnitTests.Engine.Graphics3D;

// A part of an object can supply the color map of its material, as an extruded shape shows the 2D rendering of its
// drawables on its faces. The map belongs to the part and not to the material, which other parts may share. Its
// alpha is coverage, it is sampled clamped, and it takes the place of the material's own map and of the holes that
// map would cut.
[TestFixture]
public class PartColorMapTests
{
    // Under the default camera these frames show the z = 0 plane at ten units per pixel.
    private const int FrameWidth = 384;
    private const int FrameHeight = 108;

    // A quad of 300 x 60 pixels in the middle of the frame.
    private const float QuadWidth = 3000;
    private const float QuadHeight = 600;

    // The band map's texels are ten pixels wide on the quad.
    private const int BandMapWidth = 30;

    private static readonly Color s_background = new(255, 0, 255, 0);

    private static readonly string[] s_materials = ["PBR", "Basic", "Transparent", "Unlit"];

    private static readonly string[] s_materialsAndAlphaModes =
        [.. s_materials, "UnlitOpaque", "UnlitMask", "UnlitBlend"];

    private DirectoryInfo _directory = null!;

    [OneTimeSetUp]
    public void CreateMapDirectory()
    {
        _directory = Directory.CreateTempSubdirectory("beutl-part-map-");
    }

    [OneTimeTearDown]
    public void DeleteMapDirectory()
    {
        _directory.Delete(true);
    }

    // A recorded map holds its colors multiplied by their coverage. The maps of these tests are image files, which
    // render without a scene recording, so their textures must hold the same.
    [Test]
    public void TheTestMaps_ReachTheirTexturePremultiplied()
    {
        using var map = (ImageTextureSource.Resource)BandMap().ToResource(CompositionContext.Default);

        using Bitmap upload = ImageTextureSource.Resource.CreateUploadBitmap(map.Source!.Bitmap!, TextureContentKind.Color);

        float[] halfCoverage = [.. upload.GetRow<Half>(0).Slice(BandMapWidth / 2 * 4, 4).ToArray().Select(static value => (float)value)];
        TestContext.Out.WriteLine($"The texel of red at half coverage is ({string.Join(", ", halfCoverage)}).");
        Assert.That(upload.ColorType, Is.EqualTo(BitmapColorType.RgbaF16));
        Assert.That(halfCoverage, Is.EqualTo(new[] { 128 / 255f, 0f, 0f, 128 / 255f }).Within(0.002f));
    }

    // A map of three bands: opaque red, red at half coverage and nothing. Read as coverage, the first two show the
    // same red, and the third shows the material's own color.
    [TestCaseSource(nameof(s_materialsAndAlphaModes))]
    public void APartsMap_ShowsItsColorWhereItCovers_AndTheMaterialsColorWhereItIsEmpty(string kind)
    {
        IGraphicsContext graphics = Object3DPartTests.RequireRenderer();

        using Bitmap mapped = RenderQuad(graphics, CreateMaterial(kind, Colors.White), partMap: BandMap(), Lights());
        using Bitmap red = RenderQuad(graphics, CreateMaterial(kind, Colors.Red), partMap: null, Lights());
        using Bitmap plain = RenderQuad(graphics, CreateMaterial(kind, Colors.White), partMap: null, Lights());

        TestContext.Out.WriteLine(
            $"{kind}: the bands show {DescribeBands(mapped)}; a red material {DescribeBands(red)}; a plain one {DescribeBands(plain)}.");
        using (Assert.EnterMultipleScope())
        {
            AssertDrawn(red, Band(0), "a red material");
            AssertDrawn(plain, Band(2), "a plain material");
            AssertDiffers(red, plain, Band(1), "A red material and a plain one");
            AssertMatches(mapped, red, Band(0), "The opaque band against a red material");
            AssertMatches(mapped, red, Band(1), "The band at half coverage against a red material");
            AssertMatches(mapped, plain, Band(2), "The empty band against the material without a map");
        }
    }

    [TestCase("PBR")]
    [TestCase("Basic")]
    public void TheMaterialsOwnMap_ShowsTheColorWithoutAttenuatingItByAlpha(string kind)
    {
        IGraphicsContext graphics = Object3DPartTests.RequireRenderer();

        // Under white ambient light alone the frame shows the albedo as it is.
        using Bitmap frame = RenderQuad(
            graphics, CreateMaterial(kind, Colors.White, ownMap: BandMap()), partMap: null, lights: [], ambientIntensity: 1);

        TestContext.Out.WriteLine($"{kind}: the bands of the material's own map show {DescribeBands(frame)}.");
        using (Assert.EnterMultipleScope())
        {
            Object3DPartTests.AssertColorAt(frame, Center(Band(0)), (255, 0, 0), "the opaque band");
            Object3DPartTests.AssertColorAt(frame, Center(Band(1)), (255, 0, 0), "the band at half coverage");
            Object3DPartTests.AssertColorAt(frame, Center(Band(2)), (0, 0, 0), "the empty band");
        }
    }

    [TestCase("PBR")]
    [TestCase("Basic")]
    public void PremultipliedMap_ShowsItsColorOnAnOpaqueMaterial(string kind)
    {
        IGraphicsContext graphics = Object3DPartTests.RequireRenderer();
        string path = Path.Combine(_directory.FullName, "half-red.svg");
        File.WriteAllText(path, """
            <svg xmlns="http://www.w3.org/2000/svg" width="30" height="10">
              <rect width="20" height="10" fill="red" fill-opacity="0.5"/>
            </svg>
            """);
        var image = new ImageSource();
        image.ReadFrom(new Uri(path));
        var map = new ImageTextureSource { Source = { Value = image } };
        using Bitmap frame = RenderQuad(
            graphics, CreateMaterial(kind, Colors.White, map), partMap: null, lights: [], ambientIntensity: 1);

        using (Assert.EnterMultipleScope())
        {
            Object3DPartTests.AssertColorAt(frame, Center(Band(1)), (255, 0, 0), "a premultiplied SVG texel");
            Object3DPartTests.AssertColorAt(frame, Center(Band(2)), (0, 0, 0), "an empty SVG texel");
        }
    }

    [TestCase("PBR")]
    [TestCase("Basic")]
    public void PremultipliedMap_PreservesColorBelowEightBitAlphaFloor(string kind)
    {
        IGraphicsContext graphics = Object3DPartTests.RequireRenderer();
        string path = Path.Combine(_directory.FullName, "faint-edge.svg");
        File.WriteAllText(path, """
            <svg xmlns="http://www.w3.org/2000/svg" width="3" height="3">
              <rect width="1" height="1" fill="red" fill-opacity="0.5"/>
            </svg>
            """);
        var image = new ImageSource();
        image.ReadFrom(new Uri(path));
        var map = new ImageTextureSource { Source = { Value = image } };
        using Bitmap frame = RenderQuad(
            graphics, CreateMaterial(kind, Colors.White, map), partMap: null, lights: [], ambientIntensity: 1);

        // Quad spans x=[42..342), y=[24..84). Pixel (186, 53) samples UV ~(0.482, 0.492), where linear
        // filtering between the half-opacity red texel at (0,0) and empty neighbors yields alpha ~0.0007 (< 1/255).
        // Pixel (192, 54) is the center of the empty (1,1) texel.
        using (Assert.EnterMultipleScope())
        {
            Object3DPartTests.AssertColorAt(frame, (186, 53), (255, 0, 0), "a linearly filtered low-alpha SVG edge");
            Object3DPartTests.AssertColorAt(frame, (192, 54), (0, 0, 0), "an empty SVG texel");
        }
    }

    // A yellow map on a magenta material shows red, the product of the two.
    [TestCaseSource(nameof(s_materials))]
    public void TheMaterialsColor_MultipliesThePartsMap(string kind)
    {
        IGraphicsContext graphics = Object3DPartTests.RequireRenderer();

        using Bitmap mapped = RenderQuad(
            graphics, CreateMaterial(kind, Colors.Magenta), partMap: SolidMap(new SKColor(255, 255, 0)), Lights());
        using Bitmap red = RenderQuad(graphics, CreateMaterial(kind, Colors.Red), partMap: null, Lights());

        using (Assert.EnterMultipleScope())
        {
            AssertDrawn(red, WholeFrame, "a red material");
            AssertMatches(mapped, red, WholeFrame, "A yellow map on a magenta material against a red material");
        }
    }

    // Both parts draw with one material resource, as the faces and the walls of an extruded shape do without a side
    // material. Only the part that supplies the map shows it.
    [TestCaseSource(nameof(s_materials))]
    public void AMapSuppliedForOnePart_LeavesTheOtherPartOfTheSameMaterialPlain(string kind)
    {
        IGraphicsContext graphics = Object3DPartTests.RequireRenderer();
        TwoPartTestObject3D sharing = Object3DPartTests.SideBySide(CreateMaterial(kind, Colors.White), null);
        sharing.FirstColorMap.Value = SolidMap(SKColors.Red);
        using (var resource = (TwoPartTestObject3D.Resource)sharing.ToResource(CompositionContext.Default))
            Assert.That(resource.GetPartMaterial(1), Is.SameAs(resource.GetPartMaterial(0)));

        using Bitmap mapped = RenderParts(graphics, sharing);
        using Bitmap expected = RenderParts(
            graphics, Object3DPartTests.SideBySide(CreateMaterial(kind, Colors.Red), CreateMaterial(kind, Colors.White)));

        using (Assert.EnterMultipleScope())
        {
            AssertPartsDrawn(expected);
            AssertMatches(mapped, expected, WholeFrame, "A map on the first part against a red part beside a plain one");
        }
    }

    [TestCaseSource(nameof(s_materials))]
    public void APartsMap_TakesThePlaceOfTheMaterialsOwnMap(string kind)
    {
        IGraphicsContext graphics = Object3DPartTests.RequireRenderer();
        TwoPartTestObject3D sharing = Object3DPartTests.SideBySide(
            CreateMaterial(kind, Colors.White, ownMap: SolidMap(SKColors.Blue)), null);
        sharing.FirstColorMap.Value = SolidMap(SKColors.Red);

        using Bitmap mapped = RenderParts(graphics, sharing);
        using Bitmap expected = RenderParts(
            graphics, Object3DPartTests.SideBySide(CreateMaterial(kind, Colors.Red), CreateMaterial(kind, Colors.Blue)));

        using (Assert.EnterMultipleScope())
        {
            AssertPartsDrawn(expected);
            AssertMatches(mapped, expected, WholeFrame, "A red map on the first part against a red part beside a blue one");
        }
    }

    // A part's map that has no texture to give leaves the part with the plain color of its material, not with the
    // material's own map.
    [TestCaseSource(nameof(s_materials))]
    public void APartsMapWithoutATexture_ShowsThePlainColorOfTheMaterial(string kind)
    {
        IGraphicsContext graphics = Object3DPartTests.RequireRenderer();
        TwoPartTestObject3D sharing = Object3DPartTests.SideBySide(
            CreateMaterial(kind, Colors.White, ownMap: SolidMap(SKColors.Blue)), null);
        sharing.FirstColorMap.Value = new ImageTextureSource();

        using Bitmap mapped = RenderParts(graphics, sharing);
        using Bitmap expected = RenderParts(
            graphics, Object3DPartTests.SideBySide(CreateMaterial(kind, Colors.White), CreateMaterial(kind, Colors.Blue)));

        using (Assert.EnterMultipleScope())
        {
            AssertPartsDrawn(expected);
            AssertMatches(mapped, expected, WholeFrame, "An empty map on the first part against a plain part beside a blue one");
        }
    }

    // Two texels, red and blue, across 300 pixels. A repeating sampler would blend each edge half and half with the
    // texel at the far edge.
    [TestCaseSource(nameof(s_materials))]
    public void APartsMap_IsSampledClampedToItsEdges(string kind)
    {
        IGraphicsContext graphics = Object3DPartTests.RequireRenderer();
        ImageTextureSource map = Map(2, 1, static x => x == 0 ? SKColors.Red : SKColors.Blue);

        // No light, so no highlight adds a color of its own.
        using Bitmap frame = RenderQuad(graphics, CreateMaterial(kind, Colors.White), map, lights: []);

        Span<byte> row = frame.GetRow(FrameHeight / 2);
        int left = 0;
        while (left < FrameWidth && !IsDrawn(row, left))
            left++;
        int right = FrameWidth - 1;
        while (right >= 0 && !IsDrawn(row, right))
            right--;

        Assert.That(right - left, Is.GreaterThan(250), "The quad must cover the row.");
        using (Assert.EnterMultipleScope())
        {
            for (int i = 0; i < 4; i++)
            {
                (byte B, byte G, byte R) atRedEdge = (row[(left + i) * 4], row[(left + i) * 4 + 1], row[(left + i) * 4 + 2]);
                (byte B, byte G, byte R) atBlueEdge = (row[(right - i) * 4], row[(right - i) * 4 + 1], row[(right - i) * 4 + 2]);
                Assert.That(atRedEdge.B, Is.LessThanOrEqualTo(2), $"Pixel {left + i} at the red edge is (B, G, R) {atRedEdge}.");
                Assert.That(atRedEdge.R, Is.GreaterThan(16), $"Pixel {left + i} at the red edge is (B, G, R) {atRedEdge}.");
                Assert.That(atBlueEdge.R, Is.LessThanOrEqualTo(2), $"Pixel {right - i} at the blue edge is (B, G, R) {atBlueEdge}.");
                Assert.That(atBlueEdge.B, Is.GreaterThan(16), $"Pixel {right - i} at the blue edge is (B, G, R) {atBlueEdge}.");
            }
        }
    }

    [Test]
    public void Recording_PreparesAMapOnlyAPartSupplies()
    {
        var texture = new DrawableTextureSource
        {
            Drawable = { Value = new RectShape { Width = { Value = 5 }, Height = { Value = 3 }, Fill = { Value = Brushes.Red } } },
            TextureWidth = { Value = 11 },
            TextureHeight = { Value = 7 },
        };
        TwoPartTestObject3D obj = Object3DPartTests.SideBySide(new BasicMaterial(), new BasicMaterial());
        obj.FirstColorMap.Value = texture;
        var scene = new Scene3D { RenderWidth = { Value = 32 }, RenderHeight = { Value = 24 } };
        using var resource = (Scene3D.Resource)scene.ToResource(CompositionContext.Default);
        resource.Objects.Add((Object3D.Resource)obj.ToResource(CompositionContext.Default));
        using var node = new Scene3DRenderNode(resource);
        using var request = new RenderRequest(new RenderRequestOptions(
            RenderIntent.Preview,
            RenderRequestPurpose.Frame,
            targetDomain: new Rect(0, 0, 32, 24),
            cachePolicy: RenderCacheOptions.Disabled));

        RecordedRenderGraph graph = new RenderRequestRecorder(request).Record(node);

        Assert.That(
            graph.NestedRequests.Select(static nested => nested.Request.Options.TargetDomain),
            Is.EqualTo(new Rect?[] { new Rect(0, 0, 11, 7) }));
    }

