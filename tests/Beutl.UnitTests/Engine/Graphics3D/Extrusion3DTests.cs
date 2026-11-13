using System.Numerics;
using System.Runtime.InteropServices;
using System.Text.Json.Nodes;
using Beutl.Animation;
using Beutl.Composition;
using Beutl.Engine;
using Beutl.Graphics;
using Beutl.Graphics.Backend;
using Beutl.Graphics.Effects;
using Beutl.Graphics.Rendering;
using Beutl.Graphics.Rendering.Cache;
using Beutl.Graphics.Rendering.Requests;
using Beutl.Graphics.Shapes;
using Beutl.Graphics.Transformation;
using Beutl.Graphics3D;
using Beutl.Graphics3D.Camera;
using Beutl.Graphics3D.Lighting;
using Beutl.Graphics3D.Materials;
using Beutl.Graphics3D.Meshes;
using Beutl.Graphics3D.Models;
using Beutl.Graphics3D.Nodes;
using Beutl.Graphics3D.Textures;
using Beutl.Media;
using Beutl.Media.Source;
using Beutl.Media.TextFormatting;
using Beutl.ProjectSystem;
using Beutl.Serialization;
using Beutl.UnitTests.Engine.Graphics.Backend;
using Beutl.UnitTests.TestInfrastructure;
using Moq;
using SkiaSharp;

namespace Beutl.UnitTests.Engine.Graphics3D;

[TestFixture]
public class Extrusion3DTests
{
    private static readonly Size s_canvas = new(1920, 1080);

    [OneTimeSetUp]
    public void RegisterFonts() => _ = TypefaceProvider.Typeface();

    private static CompositionContext CreateContext() => new(MediaTime.Zero) { Fonts = TestFonts.Manager };

    private static RectShape CreateRect(float x, float y)
    {
        var rect = new RectShape();
        rect.Width.Value = 400;
        rect.Height.Value = 250;
        rect.Fill.Value = Brushes.Red;
        rect.Transform.Value = new TranslateTransform(x, y);
        return rect;
    }

    private static TextBlock CreateText(string text, float x = 0, float y = 0) => new()
    {
        Text = { Value = text },
        FontFamily = { Value = new FontFamily("Noto Sans JP") },
        Size = { Value = 160 },
        Transform = { Value = new TranslateTransform(x, y) },
    };

    private static Extrusion3D.Resource LayOut(Extrusion3D extrusion, Size canvas)
    {
        var resource = (Extrusion3D.Resource)extrusion.ToResource(CreateContext());
        resource.UpdateLayout(canvas, density: 1);
        return resource;
    }

    private static Extrusion3D.Resource LayOut(params Drawable[] children)
    {
        var extrusion = new Extrusion3D();
        foreach (Drawable child in children)
            extrusion.Children.Add(child);
        return LayOut(extrusion, s_canvas);
    }

    private static void Reconcile(Extrusion3D extrusion, Extrusion3D.Resource resource)
    {
        bool versionBumped = false;
        resource.Reconcile(extrusion, CreateContext(), ref versionBumped);
    }

    [Test]
    public void TakesTheDrawablesBeforeItInTheFlow_AndReachesTheSceneAsAnObject()
    {
        string basePath = Path.Combine(Path.GetTempPath(), $"beutl_extrusion3d_{Guid.NewGuid():N}");
        Directory.CreateDirectory(basePath);
        try
        {
            var scene = new Scene(1920, 1080, string.Empty) { Uri = new Uri(Path.Combine(basePath, "test.scene")) };
            var element = new Element
            {
                Length = { Value = MediaTime.FromSeconds(1) },
                Uri = new Uri(Path.Combine(basePath, "element.layer"))
            };
            var rect = CreateRect(0, 0);
            var extrusion = new Extrusion3D();
            var scene3D = new Scene3D();
            element.AddObject(rect);
            element.AddObject(extrusion);
            element.AddObject(scene3D);
            scene.Children.Add(element);
            using var compositor = new SceneCompositor(scene, TestFonts.RenderServices);

            CompositionFrame frame = compositor.EvaluateGraphics(MediaTime.Zero);

            // Element.AddObject puts a portal in front of each flow operator; it draws nothing.
            Assert.That(
                frame.Objects.Select(o => o.GetOriginal()).Where(o => o is not PortalObject),
                Is.EqualTo(new EngineObject?[] { scene3D }));
            var sceneResource = frame.Objects.OfType<Scene3D.Resource>().Single();
            Object3D.Resource objectResource = sceneResource.Objects.Single();
            Assert.That(objectResource, Is.InstanceOf<Extrusion3D.Resource>());
            var extrusionResource = (Extrusion3D.Resource)objectResource;
            Assert.That(extrusionResource.Children.Select(c => c.GetOriginal()), Is.EqualTo(new[] { rect }));
        }
        finally
        {
            Directory.Delete(basePath, recursive: true);
        }
    }

    [Test]
    public void Defaults_ToAPbrMaterialThatCastsAndReceivesShadows_AndASolid40Deep()
    {
        var extrusion = new Extrusion3D();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(extrusion.Material.Value, Is.InstanceOf<PBRMaterial>());
            Assert.That(extrusion.SideMaterial.Value, Is.Null);
            Assert.That(extrusion.CastShadows.Value, Is.True);
            Assert.That(extrusion.ReceiveShadows.Value, Is.True);
            Assert.That(extrusion.Depth.Value, Is.EqualTo(40));
        }
    }

    // The front face lies where the drawables sit on a 2D canvas the size of the scene, at z = 0, and the solid
    // extends away from the viewer, so Position (0, 0, 0) shows it where 2D would.
    [Test]
    public void Layout_PutsTheFrontFaceWhereTheDrawablesSitInTwoDimensions_AndTheBackFaceAtDepth()
    {
        using Extrusion3D.Resource resource = LayOut(CreateRect(400, 150));

        // The rect covers (1160, 565, 400, 250) on the canvas, (200, 25) to (600, 275) around its center.
        (Vector3 frontMin, Vector3 frontMax) = WorldBounds(resource, ExtrusionMeshBuilder.FrontZ);
        (Vector3 backMin, Vector3 backMax) = WorldBounds(resource, ExtrusionMeshBuilder.BackZ);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(resource.ContentOffset, Is.EqualTo(new Vector3(400, 150, 20)));
            AssertVector(frontMin, new Vector3(200, 25, 0), "the front face's least corner");
            AssertVector(frontMax, new Vector3(600, 275, 0), "the front face's greatest corner");
            AssertVector(backMin, new Vector3(200, 25, 40), "the back face's least corner");
            AssertVector(backMax, new Vector3(600, 275, 40), "the back face's greatest corner");
        }
    }

    // The faces cover what the glyphs fill, where the text is drawn on the canvas, line by line.
    [Test]
    public void TextFaces_CoverTheGlyphsFill_WhereTheTextSitsOnTheCanvas()
    {
        TextBlock text = CreateText("Beutl\n押し出し", -300, 120);
        using Extrusion3D.Resource resource = LayOut(text);
        var block = (TextBlock.Resource)resource.Children.Single();

        double expectedArea = 0;
        foreach (Span<FormattedText> line in block.GetTextElements().Lines)
        {
            foreach (FormattedText item in line)
                expectedArea += CoverageArea(item.GetFillPath());
        }

        Rect painted = MeasureOnCanvas(block, s_canvas);
        double area = FrontArea(resource.GetPartMesh(0)!);
        (Vector3 min, Vector3 max) = WorldBounds(resource, ExtrusionMeshBuilder.FrontZ);
        TestContext.Out.WriteLine($"area {area} against {expectedArea}; painted {painted}; front {min} to {max}");
        using (Assert.EnterMultipleScope())
        {
            Assert.That(expectedArea, Is.GreaterThan(10000), "The text must fill something to compare.");
            Assert.That(area, Is.EqualTo(expectedArea).Within(0.2).Percent);
            AssertVector(min, new Vector3(painted.Left - 960, painted.Top - 540, 0), "the front face's least corner", 0.25f);
            AssertVector(max, new Vector3(painted.Right - 960, painted.Bottom - 540, 0), "the front face's greatest corner", 0.25f);
        }
    }

    [Test]
    public void AStrokeWithoutAFill_ExtrudesTheStroke()
    {
        RectShape rect = CreateRect(0, 0);
        rect.Fill.Value = null;
        rect.Pen.Value = new Pen { Thickness = { Value = 20 } };

        using Extrusion3D.Resource resource = LayOut(rect);

        // A centred stroke 20 wide around 400 x 250: 420 x 270 outside, 380 x 230 inside.
        Assert.That(FrontArea(resource.GetPartMesh(0)!), Is.EqualTo(420 * 270 - 380 * 230).Within(1));
    }

    [Test]
    public void AFillAndAStroke_ExtrudeTheirUnion()
    {
        RectShape rect = CreateRect(0, 0);
        rect.Pen.Value = new Pen { Thickness = { Value = 20 } };

        using Extrusion3D.Resource resource = LayOut(rect);

        Assert.That(FrontArea(resource.GetPartMesh(0)!), Is.EqualTo(420 * 270).Within(1));
    }

    // Both contours run the same way, so only the even-odd rule leaves the inner square open. Beside another shape
    // the path reaches the union of what is painted; alone it goes to the outline as it is.
    [TestCase(false)]
    [TestCase(true)]
    public void AnEvenOddPath_KeepsItsHoles(bool besideAnotherShape)
    {
        var geometry = PathGeometry.Parse("M0,0 L300,0 L300,300 L0,300 Z M100,100 L200,100 L200,200 L100,200 Z");
        geometry.FillType.Value = PathFillType.EvenOdd;
        var shape = new GeometryShape { Data = { Value = geometry }, Fill = { Value = Brushes.White } };
        Drawable[] children = besideAnotherShape ? [shape, CreateRect(-700, 0)] : [shape];

        using Extrusion3D.Resource resource = LayOut(children);

        double expected = 300 * 300 - 100 * 100 + (besideAnotherShape ? 400 * 250 : 0);
        Assert.That(FrontArea(resource.GetPartMesh(0)!), Is.EqualTo(expected).Within(1));
    }

    // Text of 72, where a second line 100 further down lies clear of the first one's bounds.
    private static TextBlock CreateLine(string text, float y = 0)
    {
        TextBlock line = CreateText(text, 0, y);
        line.Size.Value = 72;
        return line;
    }

    // "夏" has contours inside a hole, and holes in those. Each line is one path, whether the lines are two
    // drawables or one, and a union that turns contours around to give its paths one winding fills such holes.
    [TestCase(false)]
    [TestCase(true)]
    public void GlyphsWithHolesOnTwoLines_KeepTheirRingsHolesAndArea(bool inOneTextBlock)
    {
        using Extrusion3D.Resource first = LayOut(CreateLine("夏"));
        using Extrusion3D.Resource second = LayOut(CreateLine("可"));
        using Extrusion3D.Resource both = inOneTextBlock
            ? LayOut(CreateLine("夏\n可"))
            : LayOut(CreateLine("夏"), CreateLine("可", 100));

        ExtrusionOutline[] alone = [first.Outline!, second.Outline!];
        ExtrusionOutline together = both.Outline!;
        TestContext.Out.WriteLine(
            $"alone: {string.Join(" and ", alone.Select(Describe))}; together: {Describe(together)}");
        using (Assert.EnterMultipleScope())
        {
            Assert.That(alone.Select(CountHoles), Is.All.Positive, "Each glyph must have a hole to keep.");
            Assert.That(together.Rings, Has.Length.EqualTo(alone.Sum(outline => outline.Rings.Length)));
            Assert.That(CountHoles(together), Is.EqualTo(alone.Sum(CountHoles)));
            Assert.That(OutlineArea(together), Is.EqualTo(alone.Sum(OutlineArea)).Within(0.01).Percent);
        }

        static string Describe(ExtrusionOutline outline)
            => $"{outline.Rings.Length} rings, {CountHoles(outline)} holes, area {OutlineArea(outline):F1}";
    }

    // Drawables that each paint one path, in arrangements that tell the ways to unite paths apart.
    private static IEnumerable<TestCaseData> DrawablesToUnite()
    {
        // Paths with holes whose bounds are apart.
        yield return Case("TwoLinesOfGlyphs", () =>
            [CreateLine("永遠の春夏秋冬風景画"), CreateLine("東京特許許可局鳥歌朝", 100)]);

        // The copy's contours run the other way, so appended to the text under the winding rule they would cancel
        // it where the two overlap.
        yield return Case("TextUnderItsMirroredCopy", () =>
        {
            TextBlock mirrored = CreateText("F夏");
            mirrored.Transform.Value = new ScaleTransform(-100, 100);
            return [CreateText("F夏"), mirrored];
        });

        // The two paths of text with a pen. The stroke covers the fill's edge everywhere.
        yield return Case("TheFillOfTextAndTheStrokeOfItsPen", () =>
        {
            TextBlock stroke = CreateLine("夏可");
            stroke.Fill.Value = null;
            stroke.Pen.Value = CreateTextPen();
            return [CreateLine("夏可"), stroke];
        });

        // Both squares of the frame run the same way, so only its own rule leaves the inner one open, and the rect
        // crosses that hole.
        yield return Case("AnEvenOddFrameUnderAWindingRect", () =>
        {
            var geometry = PathGeometry.Parse("M0,0 L300,0 L300,300 L0,300 Z M100,100 L200,100 L200,200 L100,200 Z");
            geometry.FillType.Value = PathFillType.EvenOdd;
            var frame = new GeometryShape { Data = { Value = geometry }, Fill = { Value = Brushes.White } };
            var rect = new RectShape
            {
                Width = { Value = 120 },
                Height = { Value = 400 },
                Fill = { Value = Brushes.White },
                Transform = { Value = new TranslateTransform(100, 0) },
            };
            return [frame, rect];
        });

        // A convex path over one that is not, which reaches past it on both sides. The two run opposite ways, so
        // under one winding rule the rect would cut the text where it should cover it.
        yield return Case("TextUnderARect", () => [CreateText("夏可B8"), CreateRect(0, 0)]);

        // A stroke that ends exactly at the letters' edge, so the two paths share it point for point.
        foreach (StrokeAlignment alignment in new[] { StrokeAlignment.Outside, StrokeAlignment.Inside })
        {
            yield return Case($"TextAndItsStroke{alignment}AsAnotherDrawable", () =>
            {
                TextBlock stroke = CreateTextWithPen(alignment, StrokeOrder.AboveFill, split: false);
                stroke.Fill.Value = null;
                return [CreateLine(PenText), stroke];
            });
        }

        yield return Case("TheSameTextThreeTimes", () => [CreateLine("夏可B8"), CreateLine("夏可B8"), CreateLine("夏可B8")]);

        // Edge to edge, where the edges are whole numbers and where they are not.
        yield return Case("RectsEdgeToEdge", () =>
            [.. Enumerable.Range(0, 30).Select(i => (Drawable)new RectShape
            {
                Width = { Value = 33.3f },
                Height = { Value = 20 },
                Fill = { Value = Brushes.White },
                Transform = { Value = new TranslateTransform((i % 6) * 33.3f, (i / 6) * 20) },
            })]);

        yield return Case("EllipsesInARowThatOverlapTheirNeighbours", () =>
            [.. Enumerable.Range(0, 48).Select(i => (Drawable)new EllipseShape
            {
                Width = { Value = 50 },
                Height = { Value = 44 },
                Fill = { Value = Brushes.White },
                Transform = { Value = new TranslateTransform((i - 23.5f) * 34, (i % 3) * 12) },
            })]);

        yield return Case("GlyphsInARowThatOverlapTheirNeighbours", () =>
            [.. "永遠の春夏秋冬風景画東京特許許可局鳥歌朝".Select((glyph, i) =>
            {
                TextBlock text = CreateLine(glyph.ToString());
                text.Transform.Value = new TranslateTransform((i - 9.5f) * 50, (i % 2) * 20);
                return (Drawable)text;
            })]);

        static TestCaseData Case(string name, Func<Drawable[]> create)
            => new TestCaseData(create).SetArgDisplayNames(name);
    }

    private static Pen CreateTextPen() => new() { Thickness = { Value = 2 }, Brush = { Value = Brushes.White } };

    // The outline is held against what the paths paint one by one, which no union has a part in.
    [TestCaseSource(nameof(DrawablesToUnite))]
    public void TheUnion_PaintsWhatItsPathsPaint_EachByItsOwnFillRule(Func<Drawable[]> create)
    {
        CompositionContext context = CreateContext();
        Drawable.Resource[] drawables = [.. create().Select(drawable => drawable.ToResource(context))];
        SKPath[] paths = [.. drawables.Select(PaintedPath)];
        try
        {
            using PaintedPaths painted = PaintedArea.CollectPaths(drawables, s_canvas);
            using var onePathEach = new PaintedPaths([.. paths.Select(path => new SKPath(path))]);
            Assert.That(painted.Matches(onePathEach), Is.True, "The drawables together paint the path of each.");

            ExtrusionOutline? outline = ExtrusionOutline.Create(painted.Paths);

            Assert.That(outline, Is.Not.Null);
            using SKPath united = CreatePath(outline!);
            (int different, int covered) = ComparePainted(paths, united);
            TestContext.Out.WriteLine($"{paths.Length} paths, {covered} pixels painted, {different} painted differently");
            using (Assert.EnterMultipleScope())
            {
                Assert.That(covered, Is.GreaterThan(10_000), "The paths must paint something to compare.");
                Assert.That(different, Is.Zero);
            }
        }
        finally
        {
            foreach (SKPath path in paths)
                path.Dispose();
            foreach (Drawable.Resource drawable in drawables)
                drawable.Dispose();
        }
    }

    // A pen makes two paths of one text, its fill and its stroke, so text with a pen is united even on one line.
    [Test]
    public void TextWithAPen_KeepsTheLettersHoles_NarrowedByTheStroke()
    {
        TextBlock withPen = CreateLine("夏可");
        withPen.Pen.Value = CreateTextPen();

        using Extrusion3D.Resource plain = LayOut(CreateLine("夏可"));
        using Extrusion3D.Resource stroked = LayOut(withPen);

        ExtrusionOutline fill = plain.Outline!;
        ExtrusionOutline both = stroked.Outline!;
        TestContext.Out.WriteLine(
            $"fill: {CountHoles(fill)} holes of {HoleArea(fill):F1}, area {OutlineArea(fill):F1}; "
            + $"with the pen: {CountHoles(both)} holes of {HoleArea(both):F1}, area {OutlineArea(both):F1}");
        using (Assert.EnterMultipleScope())
        {
            Assert.That(CountHoles(fill), Is.Positive, "The glyphs must have holes to keep.");
            Assert.That(CountHoles(both), Is.EqualTo(CountHoles(fill)));
            Assert.That(HoleArea(both), Is.Positive.And.LessThan(HoleArea(fill)));
            Assert.That(OutlineArea(both), Is.GreaterThan(OutlineArea(fill)));
        }
    }

    // Skia's path operations get this text wrong with a pen along its edge.
    private const string PenText = "書道龍拡張夏可";

    private static TextBlock CreateTextWithPen(StrokeAlignment alignment, StrokeOrder order, bool split)
    {
        TextBlock text = CreateLine(PenText);
        text.SplitByCharacters.Value = split;
        text.Pen.Value = new Pen
        {
            Thickness = { Value = 8 },
            Brush = { Value = Brushes.White },
            StrokeAlignment = { Value = alignment },
            StrokeOrder = { Value = order },
        };
        return text;
    }

    // Such a stroke ends exactly at the letters' edge, along which path operations leave out areas or fail. With strokes
    // below the fill the two are painted by nodes of their own, and with split characters so is every letter.
    [Test]
    public void TextWithAPenAlongTheLettersEdge_CoversItsFillAndItsStroke(
        [Values(StrokeAlignment.Outside, StrokeAlignment.Inside)] StrokeAlignment alignment,
        [Values] StrokeOrder order,
        [Values] bool split)
    {
        CompositionContext context = CreateContext();
        // The pen outside the letters paints, together with the fill, what a centered one of twice its thickness does.
        TextBlock band = CreateTextWithPen(StrokeAlignment.Center, StrokeOrder.AboveFill, split: false);
        band.Fill.Value = null;
        band.Pen.Value!.Thickness.Value *= 2;
        using Drawable.Resource fillResource = CreateLine(PenText).ToResource(context);
        using Drawable.Resource bandResource = band.ToResource(context);
        using SKPath fillPath = PaintedPath(fillResource);
        using SKPath bandPath = PaintedPath(bandResource);
        SKPath[] expected = alignment == StrokeAlignment.Outside ? [fillPath, bandPath] : [fillPath];

        using Extrusion3D.Resource extrusion = LayOut(CreateTextWithPen(alignment, order, split));

        Assert.That(extrusion.Outline, Is.Not.Null);
        using SKPath outline = CreatePath(extrusion.Outline!);
        (int different, int covered) = ComparePainted(expected, outline);
        TestContext.Out.WriteLine($"{covered} pixels painted, {different} painted differently");
        Assert.That(different, Is.Zero);
    }

    // The stroke is collected once, not for each of the passes that paint the text, and not at all inside the letters.
    [Test]
    public void TextWithAPenAlongTheLettersEdge_GivesTheFillAndTheBandAlongIt(
        [Values(StrokeAlignment.Outside, StrokeAlignment.Inside)] StrokeAlignment alignment,
        [Values] StrokeOrder order)
    {
        CompositionContext context = CreateContext();
        TextBlock band = CreateTextWithPen(StrokeAlignment.Center, StrokeOrder.AboveFill, split: false);
        band.Fill.Value = null;
        band.Pen.Value!.Thickness.Value *= 2;
        using Drawable.Resource fillResource = CreateLine(PenText).ToResource(context);
        using Drawable.Resource bandResource = band.ToResource(context);
        using Drawable.Resource text = CreateTextWithPen(alignment, order, split: false).ToResource(context);

        using PaintedPaths painted = PaintedArea.CollectPaths([text], s_canvas);

        SKPath fillPath = PaintedPath(fillResource);
        SKPath bandPath = PaintedPath(bandResource);
        // The pass below the fill comes first.
        using var expected = new PaintedPaths((alignment, order) switch
        {
            (StrokeAlignment.Inside, _) => [fillPath],
            (_, StrokeOrder.BelowFill) => [bandPath, fillPath],
            _ => [fillPath, bandPath],
        });
        Assert.That(painted.Matches(expected), Is.True);
    }

    // Without a painted fill the stroke is all there is, so it stays as it is drawn: a ring that ends at the edge.
    [TestCase(StrokeAlignment.Outside, 420 * 270 - 400 * 250)]
    [TestCase(StrokeAlignment.Inside, 400 * 250 - 380 * 230)]
    public void AStrokeAlone_EndsAtTheEdgeOfTheFillItDoesNotHave(StrokeAlignment alignment, float expected)
    {
        RectShape rect = CreateRect(0, 0);
        rect.Fill.Value = null;
        rect.Pen.Value = new Pen
        {
            Thickness = { Value = 10 },
            Brush = { Value = Brushes.White },
            StrokeAlignment = { Value = alignment },
        };

        using Extrusion3D.Resource extrusion = LayOut(rect);

        Assert.That(OutlineArea(extrusion.Outline!), Is.EqualTo(expected).Within(0.1));
    }

    // An offset pushes the stroke off the fill, so the gap between the two stays open.
    [Test]
    public void AStrokeOutsideWithAnOffset_KeepsTheGapToTheFill()
    {
        RectShape rect = CreateRect(0, 0);
        rect.Pen.Value = new Pen
        {
            Thickness = { Value = 10 },
            Offset = { Value = 20 },
            Brush = { Value = Brushes.White },
            StrokeAlignment = { Value = StrokeAlignment.Outside },
        };

        using Extrusion3D.Resource extrusion = LayOut(rect);

        // The fill, and the ring from 20 to 30 outside its edge.
        Assert.That(OutlineArea(extrusion.Outline!), Is.EqualTo(400 * 250 + 460 * 310 - 440 * 290).Within(0.1));
    }

    private static SKPath CreatePath(ExtrusionOutline outline)
    {
        using var builder = new SKPathBuilder { FillType = SKPathFillType.EvenOdd };
        foreach (ExtrusionRing ring in outline.Rings)
            ExtrusionOutline.AppendContour(builder, outline.Points.AsSpan(ring.Start, ring.Count));
        return builder.Detach();
    }

    // A shadow far off the rect changes what is drawn but not the outline, which is taken before filter effects.
    [Test]
    public void AFilterEffect_LeavesTheOutlineAsItIs()
    {
        RectShape shadowed = CreateRect(100, 50);
        shadowed.FilterEffect.Value = new DropShadow
        {
            Position = { Value = new Point(300, 300) },
            Sigma = { Value = new Size(10, 10) },
        };

        using Extrusion3D.Resource plain = LayOut(CreateRect(100, 50));
        using Extrusion3D.Resource withEffect = LayOut(shadowed);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(withEffect.GetPartMesh(0)!.GetVertices().ToArray(),
                Is.EqualTo(plain.GetPartMesh(0)!.GetVertices().ToArray()));
            Assert.That(withEffect.ContentOffset, Is.EqualTo(plain.ContentOffset));
        }
    }

    [TestCase(false)]
    [TestCase(true)]
    public void AnImageOrADisabledDrawable_BuildsNothing(bool image)
    {
        string path = Path.Combine(Path.GetTempPath(), $"beutl_extrusion3d_{Guid.NewGuid():N}.png");
        try
        {
            Drawable drawable = image
                ? new SourceImage { Source = { Value = TestImages.WriteImage(path, size: 64) } }
                : CreateRect(0, 0);
            drawable.IsEnabled.Value = image;

            using Extrusion3D.Resource resource = LayOut(drawable);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(resource.GetMesh(), Is.Null);
                Assert.That(resource.GetPartMesh(0), Is.Null);
                Assert.That(resource.GetPartMesh(1), Is.Null);
            }
        }
        finally
        {
            File.Delete(path);
        }
    }

    // An opaque disc of this radius in the middle of a transparent square image of this size.
    private const int DiscImageSize = 200;
    private const float DiscRadius = 80;

    private static ImageSource WriteDiscImage(string path)
    {
        using var bitmap = new SKBitmap(new SKImageInfo(DiscImageSize, DiscImageSize, SKColorType.Rgba8888, SKAlphaType.Premul));
        using (var canvas = new SKCanvas(bitmap))
        using (var paint = new SKPaint { IsAntialias = true, Color = SKColors.OrangeRed })
        {
            canvas.Clear(SKColors.Transparent);
            canvas.DrawCircle(DiscImageSize / 2f, DiscImageSize / 2f, DiscRadius, paint);
        }

        using (FileStream stream = File.Create(path))
            Assert.That(bitmap.Encode(stream, SKEncodedImageFormat.Png, 100), Is.True);

        var source = new ImageSource();
        source.ReadFrom(new Uri(path));
        return source;
    }

    private static string CreateImagePath() => Path.Combine(Path.GetTempPath(), $"beutl_extrusion3d_{Guid.NewGuid():N}.png");

    private static Extrusion3D CreateTracing(params Drawable[] children)
    {
        var extrusion = new Extrusion3D { OutlineSource = { Value = ExtrusionOutlineSource.Pixels } };
        foreach (Drawable child in children)
            extrusion.Children.Add(child);
        return extrusion;
    }

    // Traced from the pixels, an image is extruded where it is opaque, where it sits on the canvas.
    [Test]
    public void TracingThePixels_ExtrudesWhereAnImageIsOpaque()
    {
        string path = CreateImagePath();
        try
        {
            var image = new SourceImage { Source = { Value = WriteDiscImage(path) } };
            using Extrusion3D.Resource resource = LayOut(CreateTracing(image), s_canvas);

            ExtrusionOutline outline = resource.Outline!;
            using SKPath area = CreatePath(outline);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(outline.Rings, Has.Length.EqualTo(1));
                Assert.That(CoverageArea(area), Is.EqualTo(MathF.PI * DiscRadius * DiscRadius).Within(1).Percent);
                // The image is centered on the canvas.
                Assert.That(outline.Bounds.Center.X, Is.EqualTo(960).Within(0.2));
                Assert.That(outline.Bounds.Center.Y, Is.EqualTo(540).Within(0.2));
                Assert.That(outline.Bounds.Width, Is.EqualTo(DiscRadius * 2).Within(0.5));
                Assert.That(resource.GetPartMesh(0), Is.Not.Null);
                Assert.That(resource.GetPartMesh(1), Is.Not.Null);
            }
        }
        finally
        {
            File.Delete(path);
        }
    }

    // Traced from the pixels, a filter effect shapes the solid: a shadow off the rect is extruded beside it.
    [Test]
    public void TracingThePixels_ExtrudesWhatAFilterEffectDraws()
    {
        RectShape shadowed = CreateRect(100, 50);
        shadowed.FilterEffect.Value = new DropShadow { Position = { Value = new Point(300, 300) } };

        using Extrusion3D.Resource resource = LayOut(CreateTracing(shadowed), s_canvas);

        ExtrusionOutline outline = resource.Outline!;
        using SKPath area = CreatePath(outline);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(outline.Rings, Has.Length.EqualTo(2), "The rect and its shadow, apart.");
            Assert.That(CoverageArea(area), Is.EqualTo(2 * 400 * 250).Within(0.5).Percent);
        }
    }

    // Traced from the pixels, what is drawn past the canvas's edges is extruded too, as the outlines of shapes are: a rect
    // past the right edge, and one wholly off the canvas.
    [TestCase(900f)]
    [TestCase(3000f)]
    public void TracingThePixels_ExtrudesWhatLiesPastTheCanvas(float x)
    {
        using Extrusion3D.Resource resource = LayOut(CreateTracing(CreateRect(x, 0)), s_canvas);

        Rect bounds = resource.Outline!.Bounds;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(bounds.X, Is.EqualTo(960 - 200 + x).Within(0.2));
            Assert.That(bounds.Y, Is.EqualTo(540 - 125).Within(0.2));
            Assert.That(bounds.Width, Is.EqualTo(400).Within(0.2));
            Assert.That(bounds.Height, Is.EqualTo(250).Within(0.2));
        }
    }

    // A render longer than the GPU attaches is traced scaled down, whole, rather than refused.
    [Test]
    public void TracingThePixels_ScalesDownARenderPastItsLimit()
    {
        Object3DPartTests.RequireRenderer();
        RectShape wide = CreateRect(0, 0);
        wide.Width.Value = 20_000;
        wide.Height.Value = 400;

        Rect bounds = VulkanTestEnvironment.InvokeOnRenderThread(() =>
        {
            using Extrusion3D.Resource resource = LayOut(CreateTracing(wide), s_canvas);
            return resource.Outline!.Bounds;
        });

        // At 8192 pixels for 20,000 units, a pixel is about 2.4 units.
        using (Assert.EnterMultipleScope())
        {
            Assert.That(bounds.X, Is.EqualTo(960 - 10_000).Within(2.5));
            Assert.That(bounds.Width, Is.EqualTo(20_000).Within(2.5));
            Assert.That(bounds.Height, Is.EqualTo(400).Within(2.5));
        }
    }

    // The render covers the bounds in whole pixels rounded outward, which must stay within the trace's limit wherever the
    // bounds start: a GPU that attaches 8192 pixels refuses 8193 (from review).
    [TestCase(-9040f, 20_000f)]
    [TestCase(-9040.3f, 20_000f)]
    [TestCase(0.7f, 8192.6f)]
    [TestCase(-123.45f, 30_000f)]
    public void TheTracedRender_StaysWithinTheLimit_WhereverItsBoundsStart(float x, float width)
    {
        var bounds = new Rect(x, 0.3f, width, 400);

        float scale = TracedArea.GetTraceScale(bounds);

        Assert.That(PixelRect.FromRect(bounds, scale).Width, Is.LessThanOrEqualTo(TracedArea.MaxTraceSize));
    }

    // A device that attaches less than the trace's limit, as Vulkan allows down to 4096, traces within its own (from
    // review): bounds that fit 8192 pixels at one per unit are scaled down to fit 4096.
    [TestCase(-123.45f, 6000f)]
    [TestCase(0.3f, 4095.8f)]
    public void TheTracedRender_StaysWithinASmallerDevicesLimit(float x, float width)
    {
        var bounds = new Rect(x, 0.3f, width, 400);

        float scale = TracedArea.GetTraceScale(bounds, maxSize: 4096);

        Assert.That(PixelRect.FromRect(bounds, scale).Width, Is.LessThanOrEqualTo(4096));
    }

    // A backdrop reads the whole target, which needs a domain: the drawables are then traced within the canvas, as before.
    [Test]
    public void TracingThePixels_WithABackdrop_TracesWithinTheCanvas()
    {
        using Extrusion3D.Resource resource = LayOut(CreateTracing(new SourceBackdrop(), CreateRect(900, 0)), s_canvas);

        Rect bounds = resource.Outline!.Bounds;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(bounds.X, Is.EqualTo(960 - 200 + 900).Within(0.2));
            Assert.That(bounds.Right, Is.EqualTo(1920).Within(0.2));
        }
    }

    // An effect animated over time draws something else at another time, and the solid follows it: the shadow lies under
    // the rect at first and off it a second later.
    [Test]
    public void TracingThePixels_FollowsAnEffectAnimatedOverTime()
    {
        var position = new KeyFrameAnimation<Point> { UseGlobalClock = { Value = true } };
        position.KeyFrames.Add(new KeyFrame<Point> { KeyTime = { Value = MediaTime.Zero }, Value = { Value = new Point(0, 0) } });
        position.KeyFrames.Add(new KeyFrame<Point> { KeyTime = { Value = MediaTime.FromSeconds(1) }, Value = { Value = new Point(300, 300) } });
        var shadow = new DropShadow();
        shadow.Position.SetKeyFrameAnimation(position);
        RectShape shadowed = CreateRect(100, 50);
        shadowed.FilterEffect.Value = shadow;
        Extrusion3D extrusion = CreateTracing(shadowed);

        using Extrusion3D.Resource resource = LayOut(extrusion, s_canvas);
        ExtrusionOutline atFirst = resource.Outline!;
        bool versionBumped = false;
        resource.Reconcile(extrusion, new CompositionContext(MediaTime.FromSeconds(1)) { Fonts = TestFonts.Manager }, ref versionBumped);
        resource.UpdateLayout(s_canvas, density: 1);
        ExtrusionOutline later = resource.Outline!;

        using SKPath first = CreatePath(atFirst);
        using SKPath second = CreatePath(later);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(atFirst.Rings, Has.Length.EqualTo(1));
            Assert.That(CoverageArea(first), Is.EqualTo(400 * 250).Within(0.5).Percent);
            Assert.That(later.Rings, Has.Length.EqualTo(2));
            Assert.That(CoverageArea(second), Is.EqualTo(2 * 400 * 250).Within(0.5).Percent);
        }
    }

    // The drawables are traced at one pixel per canvas unit whatever the scene's density, so a reduced preview builds
    // the solid an export does.
    [Test]
    public void TracingThePixels_BuildsTheSameSolidAtAnyDensity()
    {
        string path = CreateImagePath();
        try
        {
            Extrusion3D extrusion = CreateTracing(new SourceImage { Source = { Value = WriteDiscImage(path) } });
            using var atHalf = (Extrusion3D.Resource)extrusion.ToResource(CreateContext());
            atHalf.UpdateLayout(s_canvas, HalfDensity);
            using var atTwice = (Extrusion3D.Resource)extrusion.ToResource(CreateContext());
            atTwice.UpdateLayout(s_canvas, 2);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(MeshState.Of(atHalf, 0).Vertices, Is.Not.Empty);
                Assert.That(MeshState.Of(atHalf, 0).Vertices, Is.EqualTo(MeshState.Of(atTwice, 0).Vertices));
                Assert.That(MeshState.Of(atHalf, 1).Vertices, Is.EqualTo(MeshState.Of(atTwice, 1).Vertices));
            }
        }
        finally
        {
            File.Delete(path);
        }
    }

    // The bevel and the paint change the meshes but not what the drawables draw, so the drawables are not rendered and
    // read back again for them.
    [Test]
    public void ChangingOnlyTheBevel_DoesNotTraceThePixelsAgain()
    {
        var probe = new DrawCountingRect();
        Extrusion3D extrusion = CreateTracing(probe);
        extrusion.BevelSize.Value = 4;
        using Extrusion3D.Resource resource = LayOut(extrusion, s_canvas);
        int traced = probe.Draws;
        int facesVersion = MeshState.Of(resource, 0).Version;

        extrusion.BevelDepth.Value = 8;
        extrusion.BevelProfile.Value = ExtrusionBevelProfile.Round;
        extrusion.ShowPaintOnFaces.Value = true;
        Reconcile(extrusion, resource);
        resource.UpdateLayout(s_canvas, density: 1);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(traced, Is.GreaterThan(0));
            Assert.That(resource.BevelOutlines, Is.Not.Null);
            Assert.That(probe.Draws, Is.EqualTo(traced));
            Assert.That(MeshState.Of(resource, 0).Version, Is.Not.EqualTo(facesVersion), "The faces are built again.");
        }
    }

    [Test]
    public void SwitchingTheOutlineSource_BuildsTheOutlineAgain()
    {
        string path = CreateImagePath();
        try
        {
            var extrusion = new Extrusion3D();
            extrusion.Children.Add(new SourceImage { Source = { Value = WriteDiscImage(path) } });
            using Extrusion3D.Resource resource = LayOut(extrusion, s_canvas);
            Assert.That(resource.GetMesh(), Is.Null, "An image has no outline of shapes.");

            extrusion.OutlineSource.Value = ExtrusionOutlineSource.Pixels;
            Reconcile(extrusion, resource);
            resource.UpdateLayout(s_canvas, density: 1);
            Assert.That(resource.GetMesh(), Is.Not.Null);

            extrusion.OutlineSource.Value = ExtrusionOutlineSource.Shapes;
            Reconcile(extrusion, resource);
            resource.UpdateLayout(s_canvas, density: 1);
            Assert.That(resource.GetMesh(), Is.Null);
        }
        finally
        {
            File.Delete(path);
        }
    }

    // A scene lays the extrusion out as it records on the render thread, where the drawables are rendered on the GPU and
    // read back to be traced, inside the scene's own render.
    [Test]
    public void TracingThePixels_WorksInsideASceneRender()
    {
        Object3DPartTests.RequireRenderer();
        string path = CreateImagePath();
        try
        {
            byte[] frame = VulkanTestEnvironment.InvokeOnRenderThread(() =>
            {
                Extrusion3D extrusion = CreateTracing(new SourceImage { Source = { Value = WriteDiscImage(path) } });
                using var scene = (Scene3D.Resource)CreateScene(s_canvas, extrusion).ToResource(CreateContext());
                return RenderScene(scene);
            });

            int width = (int)s_canvas.Width;
            byte Alpha(int x, int y) => frame[(((y * width) + x) * 4) + 3];
            using (Assert.EnterMultipleScope())
            {
                Assert.That(Alpha(960, 540), Is.EqualTo(255), "The disc's front face is in the middle.");
                Assert.That(Alpha(960 + (int)DiscRadius + 20, 540), Is.Zero, "Nothing lies beside the disc.");
            }
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Test]
    public void WithoutDrawables_DrawsNothing()
    {
        using Extrusion3D.Resource resource = LayOut();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(resource.PartCount, Is.EqualTo(2));
            Assert.That(resource.GetMesh(), Is.Null);
            Assert.That(resource.GetPartMesh(0), Is.Null);
            Assert.That(resource.GetPartMesh(1), Is.Null);
        }
    }

    [Test]
    public void ChangingTheDepth_KeepsTheMesh_AndMovesOnlyTheWorldMatrix()
    {
        var extrusion = new Extrusion3D();
        extrusion.Children.Add(CreateText("Beutl"));
        using Extrusion3D.Resource resource = LayOut(extrusion, s_canvas);
        MeshState faces = MeshState.Of(resource, 0);
        MeshState walls = MeshState.Of(resource, 1);
        Matrix4x4 before = resource.GetWorldMatrix();

        extrusion.Depth.Value = 100;
        Reconcile(extrusion, resource);
        resource.UpdateLayout(s_canvas, density: 1);

        (Vector3 backMin, _) = WorldBounds(resource, ExtrusionMeshBuilder.BackZ);
        (Vector3 frontMin, _) = WorldBounds(resource, ExtrusionMeshBuilder.FrontZ);
        using (Assert.EnterMultipleScope())
        {
            faces.AssertUnchanged(resource, 0);
            walls.AssertUnchanged(resource, 1);
            Assert.That(resource.GetWorldMatrix(), Is.Not.EqualTo(before));
            Assert.That(frontMin.Z, Is.EqualTo(0).Within(1e-3f));
            Assert.That(backMin.Z, Is.EqualTo(100).Within(1e-3f));
        }
    }

    // A drawable aligned to an edge of the canvas moves when the scene's size does, so the solid is built again.
    [Test]
    public void ChangingTheSceneSize_LaysTheDrawablesOutAgain()
    {
        RectShape rect = CreateRect(0, 0);
        rect.AlignmentX.Value = AlignmentX.Left;
        var extrusion = new Extrusion3D();
        extrusion.Children.Add(rect);
        using Extrusion3D.Resource resource = LayOut(extrusion, s_canvas);
        int built = resource.GetPartMesh(0)!.Version;
        // The rect covers x 0 to 400, so its center is 200 from the left edge of a canvas 1920 wide.
        AssertVector(resource.ContentOffset, new Vector3(200 - 960, 0, 20), "the offset on the first canvas");

        resource.UpdateLayout(new Size(640, 360), density: 1);

        Assert.That(resource.GetPartMesh(0)!.Version, Is.Not.EqualTo(built));
        AssertVector(resource.ContentOffset, new Vector3(200 - 320, 0, 20), "the offset on the smaller canvas");
    }

    // A drawable at the top-left corner paints the same paths on a canvas of any size, so the meshes stay and only
    // the offset from the canvas's center follows.
    [Test]
    public void ChangingTheSceneSize_KeepsTheMeshOfADrawableAtTheTopLeftCorner()
    {
        RectShape rect = CreateRect(0, 0);
        rect.AlignmentX.Value = AlignmentX.Left;
        rect.AlignmentY.Value = AlignmentY.Top;
        var extrusion = new Extrusion3D();
        extrusion.Children.Add(rect);
        using Extrusion3D.Resource resource = LayOut(extrusion, s_canvas);
        MeshState faces = MeshState.Of(resource, 0);
        MeshState walls = MeshState.Of(resource, 1);
        // The rect covers (0, 0) to (400, 250), so its center is (200, 125) from the corner of either canvas.
        AssertVector(resource.ContentOffset, new Vector3(200 - 960, 125 - 540, 20), "the offset on the first canvas");

        resource.UpdateLayout(new Size(640, 360), density: 1);

        using (Assert.EnterMultipleScope())
        {
            faces.AssertUnchanged(resource, 0);
            walls.AssertUnchanged(resource, 1);
            AssertVector(resource.ContentOffset, new Vector3(200 - 320, 125 - 180, 20), "the offset on the smaller canvas");
        }
    }

    // A fill paints the same paths in any color, so the meshes stay when its color changes, as an animated color
    // does on every frame, and when another brush takes its place.
    [TestCase(false)]
    [TestCase(true)]
    public void ChangingOnlyTheFill_KeepsTheMeshes(bool text)
    {
        TextBlock block = CreateText("Beutl");
        RectShape rect = CreateRect(100, 50);
        IExpressionProperty<Brush?> fill = text ? block.Fill : rect.Fill;
        var brush = new SolidColorBrush(Colors.Red);
        fill.Value = brush;
        var extrusion = new Extrusion3D();
        extrusion.Children.Add(text ? block : rect);
        using Extrusion3D.Resource resource = LayOut(extrusion, s_canvas);
        MeshState faces = MeshState.Of(resource, 0);
        MeshState walls = MeshState.Of(resource, 1);
        int laidOut = resource.Version;

        brush.Color.Value = Colors.Blue;
        Reconcile(extrusion, resource);
        resource.UpdateLayout(s_canvas, density: 1);

        int recolored = resource.Version;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(recolored, Is.Not.EqualTo(laidOut), "The new color must reach the resource.");
            faces.AssertUnchanged(resource, 0);
            walls.AssertUnchanged(resource, 1);
        }

        fill.Value = new SolidColorBrush(Colors.Green);
        Reconcile(extrusion, resource);
        resource.UpdateLayout(s_canvas, density: 1);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(resource.Version, Is.Not.EqualTo(recolored), "The new brush must reach the resource.");
            faces.AssertUnchanged(resource, 0);
            walls.AssertUnchanged(resource, 1);
        }
    }

    public enum OutlineChange
    {
        Width,
        StrokeAdded,
        StrokeThickness,
        Translation,
        FillRule,
        ConicWeight,
    }

    // Each change moves the paths the drawable paints. The fill rule and the conic weight do so without moving a
    // point or the bounds.
    [TestCase(OutlineChange.Width)]
    [TestCase(OutlineChange.StrokeAdded)]
    [TestCase(OutlineChange.StrokeThickness)]
    [TestCase(OutlineChange.Translation)]
    [TestCase(OutlineChange.FillRule)]
    [TestCase(OutlineChange.ConicWeight)]
    public void ChangingTheOutline_RebuildsTheMeshes(OutlineChange change)
    {
        RectShape rect = CreateRect(100, 50);
        var pen = new Pen { Thickness = { Value = 20 } };
        Drawable drawable = rect;
        Action apply;
        switch (change)
        {
            case OutlineChange.Width:
                apply = () => rect.Width.Value = 500;
                break;
            case OutlineChange.StrokeAdded:
                apply = () => rect.Pen.Value = pen;
                break;
            case OutlineChange.StrokeThickness:
                rect.Pen.Value = pen;
                apply = () => pen.Thickness.Value = 30;
                break;
            case OutlineChange.Translation:
                apply = () => ((TranslateTransform)rect.Transform.Value!).X.Value = 110;
                break;
            case OutlineChange.FillRule:
                // Both squares run the same way, so the winding rule fills the inner one that even-odd leaves open.
                var squares = PathGeometry.Parse("M0,0 L300,0 L300,300 L0,300 Z M100,100 L200,100 L200,200 L100,200 Z");
                squares.FillType.Value = PathFillType.EvenOdd;
                drawable = new GeometryShape { Data = { Value = squares }, Fill = { Value = Brushes.White } };
                apply = () => squares.FillType.Value = PathFillType.Winding;
                break;
            default:
                var conic = new ConicSegment(new Point(300, 0), new Point(300, 300), 0.5f);
                var figure = new PathFigure { StartPoint = { Value = new Point(0, 0) }, IsClosed = { Value = true } };
                figure.Segments.Add(conic);
                var bulge = new PathGeometry();
                bulge.Figures.Add(figure);
                drawable = new GeometryShape { Data = { Value = bulge }, Fill = { Value = Brushes.White } };
                apply = () => conic.Weight.Value = 2;
                break;
        }

        var extrusion = new Extrusion3D();
        extrusion.Children.Add(drawable);
        using Extrusion3D.Resource resource = LayOut(extrusion, s_canvas);
        MeshState faces = MeshState.Of(resource, 0);
        MeshState walls = MeshState.Of(resource, 1);

        apply();
        Reconcile(extrusion, resource);
        resource.UpdateLayout(s_canvas, density: 1);

        // What a first layout of the changed drawable builds.
        using Extrusion3D.Resource fresh = LayOut(extrusion, s_canvas);
        using (Assert.EnterMultipleScope())
        {
            faces.AssertRebuilt(resource, 0);
            walls.AssertRebuilt(resource, 1);
            Assert.That(MeshState.Of(resource, 0).Vertices, Is.Not.EqualTo(faces.Vertices), "The faces must differ.");
            Assert.That(MeshState.Of(resource, 0).Vertices, Is.EqualTo(MeshState.Of(fresh, 0).Vertices));
            Assert.That(MeshState.Of(resource, 1).Vertices, Is.EqualTo(MeshState.Of(fresh, 1).Vertices));
            Assert.That(resource.ContentOffset, Is.EqualTo(fresh.ContentOffset));
        }
    }

    // An ellipse in the rect's place has the rect's bounds, so only the paths themselves tell the two apart.
    [Test]
    public void AnEllipseInPlaceOfARectWithItsBounds_RebuildsTheMeshes()
    {
        var extrusion = new Extrusion3D();
        extrusion.Children.Add(CreateRect(100, 50));
        using Extrusion3D.Resource resource = LayOut(extrusion, s_canvas);
        MeshState faces = MeshState.Of(resource, 0);
        MeshState walls = MeshState.Of(resource, 1);
        (Vector3 rectMin, Vector3 rectMax) = WorldBounds(resource, ExtrusionMeshBuilder.FrontZ);
        Assert.That(FrontArea(resource.GetPartMesh(0)!), Is.EqualTo(400 * 250).Within(1));

        extrusion.Children.Clear();
        extrusion.Children.Add(new EllipseShape
        {
            Width = { Value = 400 },
            Height = { Value = 250 },
            Fill = { Value = Brushes.Red },
            Transform = { Value = new TranslateTransform(100, 50) },
        });
        Reconcile(extrusion, resource);
        resource.UpdateLayout(s_canvas, density: 1);

        (Vector3 min, Vector3 max) = WorldBounds(resource, ExtrusionMeshBuilder.FrontZ);
        using (Assert.EnterMultipleScope())
        {
            AssertVector(min, rectMin, "the ellipse's least corner", 0.01f);
            AssertVector(max, rectMax, "the ellipse's greatest corner", 0.01f);
            faces.AssertRebuilt(resource, 0);
            walls.AssertRebuilt(resource, 1);
            Assert.That(FrontArea(resource.GetPartMesh(0)!), Is.EqualTo(Math.PI * 200 * 125).Within(0.5).Percent);
        }
    }

    // Nothing painted is a state of its own: the solid goes with its only drawable and comes back with an equal one.
    [Test]
    public void RemovingTheOnlyDrawable_EmptiesTheSolid_AndAnEqualOneBuildsItAgain()
    {
        var extrusion = new Extrusion3D();
        extrusion.Children.Add(CreateRect(100, 50));
        using Extrusion3D.Resource resource = LayOut(extrusion, s_canvas);
        Vertex3D[] faces = MeshState.Of(resource, 0).Vertices;
        Vertex3D[] walls = MeshState.Of(resource, 1).Vertices;
        Vector3 offset = resource.ContentOffset;

        extrusion.Children.Clear();
        Reconcile(extrusion, resource);
        resource.UpdateLayout(s_canvas, density: 1);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(resource.GetMesh(), Is.Null);
            Assert.That(resource.GetPartMesh(0), Is.Null);
            Assert.That(resource.GetPartMesh(1), Is.Null);
            Assert.That(resource.ContentOffset, Is.EqualTo(Vector3.Zero));
        }

        extrusion.Children.Add(CreateRect(100, 50));
        Reconcile(extrusion, resource);
        resource.UpdateLayout(s_canvas, density: 1);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(faces, Is.Not.Empty);
            Assert.That(resource.GetPartMesh(0)?.GetVertices().ToArray(), Is.EqualTo(faces));
            Assert.That(resource.GetPartMesh(1)?.GetVertices().ToArray(), Is.EqualTo(walls));
            Assert.That(resource.ContentOffset, Is.EqualTo(offset));
        }
    }

    // Frames that change nothing the outline comes from reuse the mesh; editing the text rebuilds it.
    [Test]
    public void FramesThroughTheFlow_RebuildOnlyWhenTheTextChanges()
    {
        string basePath = Path.Combine(Path.GetTempPath(), $"beutl_extrusion3d_{Guid.NewGuid():N}");
        Directory.CreateDirectory(basePath);
        try
        {
            var scene = new Scene(1920, 1080, string.Empty) { Uri = new Uri(Path.Combine(basePath, "test.scene")) };
            var element = new Element
            {
                Length = { Value = MediaTime.FromSeconds(2) },
                Uri = new Uri(Path.Combine(basePath, "element.layer"))
            };
            TextBlock text = CreateText("Beutl");
            element.AddObject(text);
            element.AddObject(new Extrusion3D());
            element.AddObject(new Scene3D());
            scene.Children.Add(element);
            using var compositor = new SceneCompositor(scene, TestFonts.RenderServices);

            Extrusion3D.Resource first = Evaluate(MediaTime.Zero);
            MeshState faces = MeshState.Of(first, 0);
            MeshState walls = MeshState.Of(first, 1);

            Extrusion3D.Resource second = Evaluate(MediaTime.FromSeconds(1));
            Assert.That(second, Is.SameAs(first), "The frames must share the resource for the mesh to carry over.");
            faces.AssertUnchanged(second, 0);
            walls.AssertUnchanged(second, 1);

            // The fill's color reaches the extrusion but is no part of the outline.
            int version = second.Version;
            text.Fill.Value = new SolidColorBrush(Colors.Red);
            Extrusion3D.Resource recolored = Evaluate(MediaTime.FromSeconds(1));
            Assert.That(recolored.Version, Is.Not.EqualTo(version), "The new color must reach the extrusion.");
            faces.AssertUnchanged(recolored, 0);
            walls.AssertUnchanged(recolored, 1);

            text.Text.Value = "Beutl 3D";
            Extrusion3D.Resource third = Evaluate(MediaTime.FromSeconds(1));
            using (Assert.EnterMultipleScope())
            {
                Assert.That(third.GetPartMesh(0), Is.SameAs(faces.Part), "A rebuild keeps the mesh resources.");
                Assert.That(MeshState.Of(third, 0).Vertices, Is.Not.SameAs(faces.Vertices));
                Assert.That(MeshState.Of(third, 1).Vertices, Is.Not.SameAs(walls.Vertices));
                Assert.That(third.GetPartMesh(0)!.Version, Is.Not.EqualTo(faces.Version));
            }

            Extrusion3D.Resource Evaluate(MediaTime time)
            {
                CompositionFrame frame = compositor.EvaluateGraphics(time);
                var extrusion = (Extrusion3D.Resource)frame.Objects.OfType<Scene3D.Resource>().Single().Objects.Single();
                extrusion.UpdateLayout(s_canvas, density: 1);
                return extrusion;
            }
        }
        finally
        {
            Directory.Delete(basePath, recursive: true);
        }
    }

    // Only shadow passes read a part's vertices before it is drawn, so a part that neither casts nor receives shadows
    // goes to the device without anything reading it first. A rebuild must still replace what is there.
    [Test]
    public void ARebuiltMesh_ReplacesWhatTheDeviceHolds_ThoughNothingReadItFirst()
    {
        TextBlock text = CreateText("Beutl");
        var extrusion = new Extrusion3D();
        extrusion.Children.Add(text);
        using Extrusion3D.Resource resource = LayOut(extrusion, s_canvas);
        IGraphicsContext device = CreateBufferingContext();
        Mesh.Resource faces = resource.GetPartMesh(0)!;
        MeshBufferUploadHelper.Ensure(device, faces);
        int uploaded = faces.UploadedIndexCount;

        text.Text.Value = "Beutl 3D";
        Reconcile(extrusion, resource);
        resource.UpdateLayout(s_canvas, density: 1);
        MeshBufferUploadHelper.Ensure(device, faces);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(faces.UploadedIndexCount, Is.Not.EqualTo(uploaded));
            Assert.That(faces.UploadedIndexCount, Is.EqualTo(faces.IndexCount));
        }
    }

    [Test]
    public void TheWalls_UseTheMaterial_UntilASideMaterialIsSet()
    {
        var extrusion = new Extrusion3D();
        extrusion.Children.Add(CreateRect(0, 0));
        using Extrusion3D.Resource resource = LayOut(extrusion, s_canvas);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(resource.GetPartMesh(0), Is.SameAs(resource.GetMesh()));
            Assert.That(resource.GetPartMesh(1), Is.Not.Null.And.Not.SameAs(resource.GetMesh()));
            Assert.That(resource.GetPartMaterial(0), Is.SameAs(resource.Material));
            Assert.That(resource.GetPartMaterial(1), Is.SameAs(resource.Material));
        }

        extrusion.SideMaterial.Value = new UnlitMaterial();
        Reconcile(extrusion, resource);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(resource.GetPartMaterial(0), Is.SameAs(resource.Material));
            Assert.That(resource.GetPartMaterial(1), Is.InstanceOf<UnlitMaterial.Resource>());
            Assert.That(resource.GetPartMaterial(1), Is.SameAs(resource.SideMaterial));
        }
    }

    // The scene lays every object out as it records, so an extrusion has its meshes by the time it is drawn.
    [Test]
    public void RecordingTheScene_LaysTheExtrusionOut()
    {
        var extrusion = new Extrusion3D();
        extrusion.Children.Add(CreateRect(0, 0));
        var scene = new Scene3D { RenderWidth = { Value = 640 }, RenderHeight = { Value = 360 } };
        using var resource = (Scene3D.Resource)scene.ToResource(CreateContext());
        var extrusionResource = (Extrusion3D.Resource)extrusion.ToResource(CreateContext());
        resource.Objects.Add(extrusionResource);
        Assert.That(extrusionResource.GetMesh(), Is.Null, "Nothing is laid out before the scene records.");
        using var node = new Scene3DRenderNode(resource);
        using var request = new RenderRequest(new RenderRequestOptions(
            RenderIntent.Preview,
            RenderRequestPurpose.Frame,
            targetDomain: new Rect(0, 0, 640, 360),
            cachePolicy: RenderCacheOptions.Disabled));

        _ = new RenderRequestRecorder(request).Record(node);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(extrusionResource.GetPartMesh(0), Is.Not.Null);
            Assert.That(extrusionResource.GetPartMesh(1), Is.Not.Null);
            // The rect sits at the center of a 640 x 360 canvas.
            Assert.That(extrusionResource.ContentOffset, Is.EqualTo(new Vector3(0, 0, 20)));
        }
    }

    // Append composes after the transforms above it and Set replaces them, as ImmediateCanvas.PushTransform does.
    [Test]
    public void TheArea_ComposesTransformsAsTheCanvasDoes()
    {
        using var root = new ContainerRenderNode();
        var translate = new TransformRenderNode(Matrix.CreateTranslation(100, 0), TransformOperator.Prepend);
        var appended = new TransformRenderNode(Matrix.CreateScale(2, 2), TransformOperator.Append);
        appended.AddChild(new RectangleRenderNode(new Rect(0, 0, 10, 10), Brushes.Resource.White, null));
        var set = new TransformRenderNode(Matrix.CreateTranslation(500, 500), TransformOperator.Set);
        set.AddChild(new RectangleRenderNode(new Rect(0, 0, 10, 10), Brushes.Resource.White, null));
        translate.AddChild(appended);
        translate.AddChild(set);
        root.AddChild(translate);

        using PaintedPaths painted = PaintedArea.CollectPaths(root);
        using SKPath area = CreatePath(ExtrusionOutline.Create(painted.Paths)!);

        using (Assert.EnterMultipleScope())
        {
            // Translated, then doubled: (200, 0) to (220, 20). Doubled first would cover (100, 0) to (120, 20).
            Assert.That(area.Contains(210, 10), Is.True);
            Assert.That(area.Contains(110, 5), Is.False);
            // Set: (500, 500) to (510, 510), not offset by the translation above it.
            Assert.That(area.Contains(505, 505), Is.True);
            Assert.That(area.Contains(605, 505), Is.False);
        }
    }

    // Rectangles and ellipses are filled and stroked as the canvas draws them: the stroke through PenHelper.
    [Test]
    public void TheArea_FillsAndStrokesRectanglesAndEllipses()
    {
        using var pen = (Pen.Resource)new Pen { Thickness = { Value = 20 } }.ToResource(CompositionContext.Default);
        using var root = new ContainerRenderNode();
        root.AddChild(new RectangleRenderNode(new Rect(0, 0, 400, 250), null, pen));
        root.AddChild(new EllipseRenderNode(new Rect(1000, 0, 200, 100), Brushes.Resource.White, null));
        root.AddChild(new EllipseRenderNode(new Rect(0, 1000, 100, 100), null, null));

        using PaintedPaths painted = PaintedArea.CollectPaths(root);
        ExtrusionOutline outline = ExtrusionOutline.Create(painted.Paths)!;

        // The stroked rect's ring and the filled ellipse; the ellipse with neither paints nothing.
        double expected = 420 * 270 - 380 * 230 + Math.PI * 100 * 50;
        Assert.That(OutlineArea(outline), Is.EqualTo(expected).Within(0.5).Percent);
        Assert.That(outline.Bounds.Bottom, Is.LessThan(1000));
    }

    // A track matte's matte only masks the content beside it, so its shapes add nothing.
    [Test]
    public void TheArea_LeavesOutATrackMattesMatte()
    {
        CompositionContext context = CreateContext();
        using Drawable.Resource content = CreateRect(0, 0).ToResource(context);
        using Drawable.Resource matte = new EllipseShape { Width = { Value = 1600 }, Height = { Value = 900 } }.ToResource(context);
        var matteContent = new TrackMatteContent();
        matteContent.Update([matte]);
        using var root = new ContainerRenderNode();
        var domain = new Rect(s_canvas);
        using (var graphics = new GraphicsContext2D(root, s_canvas))
        {
            using (graphics.PushNode(
                       domain,
                       static d => new TrackMatteRenderNode(MatteMode.Alpha, d),
                       static (node, d) => node.Update(MatteMode.Alpha, d)))
            {
                graphics.DrawDrawable(content);
                graphics.DrawNode(
                    matteContent,
                    static matte => new TrackMatteSourceRenderNode(matte, s_canvas, 1),
                    static (node, matte) => node.Update(matte, s_canvas, 1));
            }
        }

        using PaintedPaths painted = PaintedArea.CollectPaths(root);
        using SKPath area = CreatePath(ExtrusionOutline.Create(painted.Paths)!);

        Assert.That(area.TightBounds, Is.EqualTo(new SKRect(760, 415, 1160, 665)));
    }

    // Under the default camera the walls of content off the view's center show beside the front face, but the
    // front face itself shows exactly where the text is drawn in 2D.
    [Test]
    public void TheFrontFace_ShowsWhereTheTextIsDrawnInTwoDimensions()
    {
        IGraphicsContext graphics = VulkanTestEnvironment.EnsureAvailable();
        if (!graphics.Supports3DRendering)
            Assert.Ignore("3D rendering is unavailable.");

        // A 1080-high frame shows the z = 0 plane at one unit per pixel, so the frame and a 2D render of the
        // canvas share their pixels.
        var canvas = new Size(640, 1080);
        const int width = 640;
        const int height = 1080;
        TextBlock CreateBlock()
        {
            TextBlock block = CreateText("Beutl", -120, -300);
            block.FontWeight.Value = FontWeight.Bold;
            return block;
        }

        (byte[] coverage, byte[] frame) = VulkanTestEnvironment.InvokeOnRenderThread(() =>
        {
            CompositionContext context = CreateContext();
            byte[] painted = RenderCoverage(CreateBlock(), canvas, context);

            var extrusion = new Extrusion3D
            {
                Material = { Value = new UnlitMaterial { Color = { Value = Colors.Red } } },
                SideMaterial = { Value = new UnlitMaterial { Color = { Value = Colors.Blue } } },
            };
            extrusion.Children.Add(CreateBlock());
            using var camera = (Camera3D.Resource)new PerspectiveCamera().ToResource(context);
            using var resource = (Extrusion3D.Resource)extrusion.ToResource(context);
            resource.UpdateLayout(canvas, density: 1);
            using var renderer = new Renderer3D(graphics);
            renderer.Initialize(width, height);
            renderer.Render(context, camera, [resource], [], Colors.Black, Colors.White, 1);

            using SKSurface surface = renderer.CreateSkiaSurface()!;
            using SKImage image = surface.Snapshot();
            // SKBitmap.FromImage would read into 8 bits without the surface's linear color space.
            var pixels = new SKBitmap(image.Info);
            Assert.That(image.ReadPixels(pixels.Info, pixels.GetPixels(), pixels.RowBytes, 0, 0), Is.True);
            using var bitmap = new Bitmap(pixels);
            using Bitmap converted = bitmap.Convert(BitmapColorType.Bgra8888, BitmapAlphaType.Premul, BitmapColorSpace.LinearSrgb);
            return (painted, converted.GetPixelSpan().ToArray());
        });

        int faces = 0;
        int walls = 0;
        int mismatches = 0;
        for (int y = 0; y < height; y++)
        {
            for (int x = 0; x < width; x++)
            {
                int i = ((y * width) + x) * 4;
                bool face = frame[i + 2] > 128 && frame[i] < 64;
                bool wall = frame[i] > 128 && frame[i + 2] < 64;
                faces += face ? 1 : 0;
                walls += wall ? 1 : 0;
                bool inside = coverage[(y * width) + x] >= 128;
                if (face != inside && !NearTheEdge(x, y))
                    mismatches++;
            }
        }

        TestContext.Out.WriteLine($"faces {faces}, walls {walls}, mismatches {mismatches}");
        using (Assert.EnterMultipleScope())
        {
            Assert.That(faces, Is.GreaterThan(5000), "The front face must show.");
            Assert.That(walls, Is.GreaterThan(500), "The walls of text off the view's center must show beside it.");
            Assert.That(mismatches, Is.Zero, "Beyond 1 px of the text's edge, the front face shows where 2D draws.");
        }

        // Whether a pixel within 1 px of this one lies on the other side of the 2D edge.
        bool NearTheEdge(int x, int y)
        {
            bool inside = coverage[(y * width) + x] >= 128;
            for (int dy = -1; dy <= 1; dy++)
            {
                for (int dx = -1; dx <= 1; dx++)
                {
                    int nx = x + dx;
                    int ny = y + dy;
                    if (nx >= 0 && ny >= 0 && nx < width && ny < height && coverage[(ny * width) + nx] >= 128 != inside)
                        return true;
                }
            }

            return false;
        }
    }

    // A frame 1080 high shows the z = 0 plane at one unit per pixel under the default camera, so the front face of an
    // unmoved solid and a 2D render of the canvas share their pixels.
    private static readonly Size s_paintCanvas = new(640, 1080);

    // A gradient under a stroke of another color, and bold text over both. The stroke's inner edge and the glyphs'
    // edges are hard edges inside the outline, and none of them lies on a whole canvas unit.
    private static Drawable[] CreatePaintedDrawables()
    {
        var gradient = new LinearGradientBrush();
        gradient.GradientStops.Add(new GradientStop(Colors.Red, 0));
        gradient.GradientStops.Add(new GradientStop(Colors.Yellow, 1));
        var rect = new RectShape
        {
            Width = { Value = 420 },
            Height = { Value = 300 },
            Fill = { Value = gradient },
            Pen = { Value = new Pen { Brush = { Value = new SolidColorBrush(Colors.Blue) }, Thickness = { Value = 24 } } },
            Transform = { Value = new TranslateTransform(20.4f, -150.3f) },
        };
        TextBlock text = CreateText("Beu", 20.4f, -150.3f);
        text.Size.Value = 110;
        text.FontWeight.Value = FontWeight.Bold;
        text.Fill.Value = new SolidColorBrush(Colors.Green);
        return [rect, text];
    }

    // With the paint shown through a white unlit material, every pixel of the front face shows what 2D draws there,
    // at full density and at the half density of a reduced preview, where a texture that started on an odd canvas
    // unit would sit half a pixel off.
    [TestCase(1f, 100_000)]
    [TestCase(HalfDensity, 25_000)]
    public void ThePaint_ShowsOnTheFrontFaceWhatTwoDimensionsDrawThere(float density, int enough)
    {
        Object3DPartTests.RequireRenderer();

        (byte[] frame, byte[] twoDimensional) = VulkanTestEnvironment.InvokeOnRenderThread(() =>
        {
            CompositionContext context = CreateContext();
            Extrusion3D extrusion = CreatePaintedExtrusion(new UnlitMaterial(), CreatePaintedDrawables());
            using var scene = (Scene3D.Resource)CreateScene(s_paintCanvas, extrusion).ToResource(context);
            return (
                RenderScene(scene, density),
                RenderDrawables(CreatePaintedDrawables(), s_paintCanvas, context, density));
        });

        FrameDifference difference = CompareInside(frame, twoDimensional, s_paintCanvas, density);
        TestContext.Out.WriteLine(difference);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(difference.Compared, Is.GreaterThan(enough), "The drawables must cover enough of the frame to compare.");
            Assert.That(difference.Largest, Is.LessThanOrEqualTo(2), difference.ToString());
        }
    }

    [Test]
    public void ThePaint_IsOffByDefault_AndTheFacesAreThenMappedForAMaterialsTexture()
    {
        var extrusion = new Extrusion3D();
        extrusion.Children.Add(CreateRect(100.4f, 50.3f));
        using Extrusion3D.Resource resource = LayOut(extrusion, s_canvas);

        Vertex3D[] faces = MeshState.Of(resource, 0).Vertices;
        int count = faces.Length / 2;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(extrusion.ShowPaintOnFaces.Value, Is.False);
            Assert.That(extrusion.ShowPaintOnSides.Value, Is.False);
            Assert.That(resource.GetPartColorMap(0), Is.Null);
            Assert.That(resource.GetPartColorMap(1), Is.Null);
            Assert.That(faces, Is.EqualTo(ExtrusionMeshBuilder.BuildFaces(OutlineOf(resource, s_canvas)).Vertices));
            // U runs the other way on the back face, so a material's texture reads unmirrored from behind.
            for (int i = 0; i < count; i++)
            {
                Assert.That(faces[count + i].TexCoord.X, Is.EqualTo(1 - faces[i].TexCoord.X).Within(1e-5f), $"vertex {i}: U");
                Assert.That(faces[count + i].TexCoord.Y, Is.EqualTo(faces[i].TexCoord.Y), $"vertex {i}: V");
            }
        }
    }

    // The faces are mapped for the paint or for a material's texture, so the option builds them again, and nothing
    // else about when they are built changes.
    [Test]
    public void TurningThePaintOnOrOff_BuildsTheFacesForThatState_AndTheSameStateKeepsThem()
    {
        var brush = new SolidColorBrush(Colors.Red);
        RectShape rect = CreateRect(100.4f, 50.3f);
        rect.Fill.Value = brush;
        var extrusion = new Extrusion3D();
        extrusion.Children.Add(rect);
        using Extrusion3D.Resource resource = LayOut(extrusion, s_canvas);
        ExtrusionOutline outline = OutlineOf(resource, s_canvas);
        Vertex3D[] forAMaterial = ExtrusionMeshBuilder.BuildFaces(outline).Vertices;
        // The rect covers (860.4, 465.3) to (1260.4, 715.3), which grows to multiples of four units.
        Vertex3D[] forThePaint = ExtrusionMeshBuilder.BuildFaces(outline, new Rect(860, 464, 404, 252)).Vertices;
        MeshState off = MeshState.Of(resource, 0);
        Vertex3D[] walls = MeshState.Of(resource, 1).Vertices;
        Assert.That(forThePaint, Is.Not.EqualTo(forAMaterial), "The two states must map the faces differently.");

        extrusion.ShowPaintOnFaces.Value = true;
        Reconcile(extrusion, resource);
        resource.UpdateLayout(s_canvas, density: 1);

        MeshState on = MeshState.Of(resource, 0);
        using (Assert.EnterMultipleScope())
        {
            off.AssertRebuilt(resource, 0);
            Assert.That(on.Vertices, Is.EqualTo(forThePaint));
            Assert.That(on.Indices, Is.EqualTo(off.Indices));
            Assert.That(MeshState.Of(resource, 1).Vertices, Is.EqualTo(walls), "The walls do not depend on the option.");
            Assert.That(resource.GetPartColorMap(0), Is.Not.Null);
