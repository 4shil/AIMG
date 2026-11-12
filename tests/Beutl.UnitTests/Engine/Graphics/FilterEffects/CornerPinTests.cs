using Beutl.Animation;
using Beutl.Animation.Easings;
using Beutl.Composition;
using Beutl.Engine;
using Beutl.Graphics;
using Beutl.Graphics.Effects;
using Beutl.Graphics.Rendering;
using Beutl.Graphics.Rendering.Requests;
using Beutl.Graphics.Shapes;
using Beutl.Media;
using Beutl.Serialization;
using Beutl.UnitTests.Engine.Graphics.Rendering;
using Beutl.UnitTests.Engine.Graphics.Rendering.Golden;
using Beutl.UnitTests.TestInfrastructure;
using SkiaSharp;

namespace Beutl.UnitTests.Engine.Graphics.FilterEffects;

[TestFixture]
public sealed class CornerPinTests
{
    private static readonly Rect s_input = new(10, 20, 100, 80);
    private static readonly Rgba s_red = new(1, 0, 0, 1);
    private static readonly Rgba s_green = new(0, 1, 0, 1);
    private static readonly Rgba s_blue = new(0, 0, 1, 1);
    private static readonly Rgba s_yellow = new(1, 1, 0, 1);

    private static IEnumerable<TestCaseData> Quadrilaterals()
    {
        yield return Quad("Identity", [new(10, 20), new(110, 20), new(110, 100), new(10, 100)], new(60, 60));
        yield return Quad("Translation", [new(-4, 28), new(96, 28), new(96, 108), new(-4, 108)], new(46, 68));
        yield return Quad("Scale", [new(10, 20), new(210, 20), new(210, 60), new(10, 60)], new(110, 40));
        yield return Quad("Perspective", [new(35, 20), new(85, 20), new(110, 100), new(10, 100)], new(60, 140f / 3));
        yield return Quad("HorizontalFlip", [new(110, 20), new(10, 20), new(10, 100), new(110, 100)], new(60, 60));
        yield return Quad("VerticalFlip", [new(10, 100), new(110, 100), new(110, 20), new(10, 20)], new(60, 60));

        static TestCaseData Quad(string name, Point[] corners, Point center) => new TestCaseData(corners, center).SetArgDisplayNames(name);
    }

    [TestCaseSource(nameof(Quadrilaterals))]
    public void HomographyMapsAnOffsetInputToTheQuad(Point[] corners, Point center)
    {
        Assert.That(CornerPin.TryCreateHomography(s_input, corners[0], corners[1], corners[2], corners[3], out Matrix matrix), Is.True);
        Point[] inputCorners = [s_input.TopLeft, s_input.TopRight, s_input.BottomRight, s_input.BottomLeft];
        using (Assert.EnterMultipleScope())
        {
            for (int i = 0; i < inputCorners.Length; i++)
                AssertPoint(matrix.Transform(inputCorners[i]), corners[i]);
            AssertPoint(matrix.Transform(s_input.Center), center);
        }
    }

    [Test]
    public void TheCornersAreListedAsTheyLieInThePicture()
    {
        var effect = new CornerPin();
        Assert.That(effect.GetDisplayProperties().Where(property => property is IExpressionProperty<RelativePoint>),
            Is.EqualTo(new IProperty[] { effect.TopLeft, effect.TopRight, effect.BottomLeft, effect.BottomRight }));
    }

    [Test]
    public void HomographyRejectsAStoredDivisorThatRoundsToZero()
    {
        var input = new Rect(8192, 0, 2, 16);
        Assert.That(CornerPin.TryCreateHomography(input, new Point(128, 0), new Point(0.015625f, 0),
            new Point(0.015625f, 0.015625f), new Point(128, 128), out _), Is.False);
    }

    private static IEnumerable<TestCaseData> InvalidQuads()
    {
        yield return Quad("Concave", [new(0.6f, 0.7f), new(1, 0), new(1, 1), new(0, 1)]);
        yield return Quad("Bowtie", [new(0, 0), new(1, 1), new(1, 0), new(0, 1)]);
        yield return Quad("Collinear", [new(0, 0.5f), new(1, 0.5f), new(0.75f, 0.5f), new(0.25f, 0.5f)]);
        yield return Quad("ThreeCollinear", [new(0.5f, 0.5f), new(1, 0), new(1, 1), new(0, 1)]);
        yield return Quad("NearlyCollinearTopLeft", [new(0.5f - 1e-6f, 0.5f - 1e-6f), new(1, 0), new(1, 1), new(0, 1)]);
        yield return Quad("NearlyCollinearBottomRight", [new(0, 0), new(1, 0), new(0.5f + 1e-6f, 0.5f + 1e-6f), new(0, 1)]);
        yield return Quad("Duplicate", [new(0, 0), new(0, 0), new(1, 1), new(0, 1)]);
        yield return Quad("NaN", [new(float.NaN, 0), new(1, 0), new(1, 1), new(0, 1)]);
        yield return Quad("Infinity", [new(0, 0), new(1, float.PositiveInfinity), new(1, 1), new(0, 1)]);

        static TestCaseData Quad(string name, Point[] points) => new TestCaseData(points).SetArgDisplayNames(name);
    }

    [TestCaseSource(nameof(InvalidQuads))]
    public void InvalidQuadHasNoBoundsOrTargets(Point[] corners)
    {
        CornerPin effect = Create(corners[0], corners[1], corners[2], corners[3]);
        using FilterEffectContext context = Record(effect, s_input);
        using var targets = new EffectTargets { CreateSource(s_input) };
        Execute(context, targets, intent: RenderIntent.Delivery);
        Assert.That(context.Bounds, Is.EqualTo(Rect.Empty));
        Assert.That(targets, Is.Empty);
    }

    [Test]
    public void BoundsStaySymbolicOrEmptyUntilThereIsInput()
    {
        var effect = Trapezoid();
        using FilterEffectContext symbolic = Record(effect, Rect.Invalid);
        using FilterEffectContext empty = Record(effect, new Rect(10, 20, 100, 0));
        Assert.That(symbolic.Bounds.IsInvalid, Is.True);
        Assert.That(empty.Bounds, Is.EqualTo(Rect.Empty));
    }

    [TestCase(false)]
    [TestCase(true)]
    public void IdentityReusesTheOriginalTarget(bool absolute)
    {
        var bounds = new Rect(-6.25f, 10.75f, 60, 40);
        var effect = new CornerPin();
        if (absolute)
        {
            effect.TopLeft.Value = Absolute(0, 0);
            effect.TopRight.Value = Absolute(60, 0);
            effect.BottomRight.Value = Absolute(60, 40);
            effect.BottomLeft.Value = Absolute(0, 40);
        }

        EffectTarget target = CreateSource(bounds, scale: 2, apron: 4);
        using var targets = new EffectTargets { target };
        using FilterEffectContext context = Record(effect, bounds);
        Execute(context, targets);
        Assert.That(context.Bounds, Is.EqualTo(bounds));
        Assert.That(targets.Single(), Is.SameAs(target));
        if (!absolute)
            Assert.That(context.CountItems(), Is.Zero);
    }

    [Test]
    public void TrapezoidSamplesInPerspectiveAndAntialiasesTheOutline()
    {
        using EffectTargets targets = Render(Trapezoid(), s_input);
        EffectTarget output = targets.Single();
        using Bitmap bitmap = output.RenderTarget!.Snapshot();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(output.Bounds, Is.EqualTo(s_input));
            Assert.That(Pixel(bitmap, output, 45, 35), Is.EqualTo(s_red));
            Assert.That(Pixel(bitmap, output, 75, 35), Is.EqualTo(s_green));
            // Perspective puts the horizontal quadrant boundary at y = 46.67, before the affine midpoint at y = 60.
            Assert.That(Pixel(bitmap, output, 45, 53), Is.EqualTo(s_blue));
            Assert.That(Pixel(bitmap, output, 75, 53), Is.EqualTo(s_yellow));
            Assert.That(Pixel(bitmap, output, 14, 35).Alpha, Is.Zero);
            Assert.That(Enumerable.Range(25, 12).Select(x => Pixel(bitmap, output, x, 35).Alpha),
                Has.Some.InRange(0.05f, 0.95f));
        }
    }

    [TestCase(false)]
    [TestCase(true)]
    public void FlipsKeepAllQuadrants(bool vertical)
    {
        CornerPin effect = vertical
            ? Create(new(0, 1), new(1, 1), new(1, 0), new(0, 0))
            : Create(new(1, 0), new(0, 0), new(0, 1), new(1, 1));
        using EffectTargets targets = Render(effect, s_input);
        EffectTarget output = targets.Single();
        using Bitmap bitmap = output.RenderTarget!.Snapshot();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(output.Bounds, Is.EqualTo(s_input));
            Assert.That(Pixel(bitmap, output, 25, 30), Is.EqualTo(vertical ? s_blue : s_green));
            Assert.That(Pixel(bitmap, output, 95, 30), Is.EqualTo(vertical ? s_yellow : s_red));
            Assert.That(Pixel(bitmap, output, 25, 90), Is.EqualTo(vertical ? s_red : s_yellow));
            Assert.That(Pixel(bitmap, output, 95, 90), Is.EqualTo(vertical ? s_green : s_blue));
        }
    }

    [TestCase(1f)]
    [TestCase(1.5f)]
    [TestCase(2f)]
    public void FractionalOutputCoversTheTightBoundsAtEachScale(float workingScale)
    {
        var input = new Rect(10.25f, 20.25f, 40, 32);
        var effect = new CornerPin
        {
            TopLeft = { Value = Absolute(5, -4) },
            TopRight = { Value = Absolute(45.5f, -4) },
            BottomRight = { Value = Absolute(45.5f, 28.5f) },
            BottomLeft = { Value = Absolute(5, 28.5f) },
        };
        var expected = new Rect(15.25f, 16.25f, 40.5f, 32.5f);
        using FilterEffectContext context = Record(effect, input);
        using EffectTargets targets = Render(effect, input, sourceScale: 2, workingScale: workingScale, apron: 6);
        EffectTarget output = targets.Single();
        using Bitmap bitmap = output.RenderTarget!.Snapshot();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(context.Bounds, Is.EqualTo(expected));
            Assert.That(output.Bounds, Is.EqualTo(expected));
            Assert.That(output.Placement.DeviceBounds, Is.EqualTo(PixelRect.FromRect(expected, workingScale)));
            Assert.That(Pixel(bitmap, output, 17, 18), Is.EqualTo(s_red));
            Assert.That(Pixel(bitmap, output, 54, 18), Is.EqualTo(s_green));
            Assert.That(Pixel(bitmap, output, 17, 47), Is.EqualTo(s_blue));
            Assert.That(Pixel(bitmap, output, 54, 47), Is.EqualTo(s_yellow));
            Assert.That(ImageMetrics.ReadPixel(bitmap, bitmap.Width - 1, bitmap.Height - 1).Alpha, Is.GreaterThan(0.05f));
        }
    }

    [Test]
    public void ForcedFlushKeepsFractionalCornerPinEdgePixels()
    {
        var input = new Rect(0, 0, 50, 32);
        var expected = new Rect(0.75f, 0.75f, 50, 32);
        using FilterEffectContext context = Record(CreateAbsolute(expected), input);
        using var targets = new EffectTargets { CreateSource(input) };
        using var builder = new SKImageFilterBuilder();
        using var executor = new FilterEffectExecutor(targets, builder, RenderIntent.Delivery, RenderRequestPurpose.Auxiliary,
            drawableBrushMaterializer: null);
        executor.Apply(context);

        EffectTarget warped = targets.Single();
        Rect rasterBounds = warped.Placement.RasterBounds;
        using Bitmap before = warped.RenderTarget!.Snapshot();
        Assert.That(ImageMetrics.ReadPixel(before, 50, 15).Alpha, Is.GreaterThan(0.5f));

        for (int i = 0; i < 2; i++)
        {
            executor.Flush();
            EffectTarget rebuilt = targets.Single();
            Assert.That(rebuilt.Bounds, Is.EqualTo(expected));
            Assert.That(rebuilt.Placement.DeviceBounds, Is.EqualTo(PixelRect.FromRect(expected, 1)));
            Assert.That(rebuilt.Placement.RasterBounds, Is.EqualTo(rasterBounds));
            using Bitmap after = rebuilt.RenderTarget!.Snapshot();
            Assert.That(after.GetPixelSpan<ushort>().ToArray(), Is.EqualTo(before.GetPixelSpan<ushort>().ToArray()));
        }
    }

    [Test]
    public void CenteredClippingReadsTheWarpFromItsLogicalOrigin()
    {
        var input = new Rect(0, 0, 50, 32);
        CornerPin translate = CreateAbsolute(new Rect(0.75f, 0.75f, 50, 32));
        var clip = new Clipping
        {
            AutoCenter = { Value = true },
            Right = { Value = 8 },
            Bottom = { Value = 6 },
        };
        var group = new FilterEffectGroup { Children = { translate, clip } };
        using EffectTargets targets = Render(group, input);
        EffectTarget output = targets.Single();
        using Bitmap bitmap = output.RenderTarget!.Snapshot();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(output.Bounds, Is.EqualTo(new Rect(4.75f, 3.75f, 42, 26)));
            // The first pixel in the right or bottom half should favor that half's color.
            Assert.That(ImageMetrics.ReadPixel(bitmap, 25, 8).Green, Is.GreaterThan(0.5f));
            Assert.That(ImageMetrics.ReadPixel(bitmap, 10, 16).Blue, Is.GreaterThan(0.5f));
        }
    }

    [Test]
    public void MagnificationKeepsEdgesSharpAndDoesNotSampleTheSourceApron()
    {
        var input = new Rect(10, 20, 32, 24);
        CornerPin effect = Create(new(0, 0), new(4, 0), new(4, 4), new(0, 4));
        using EffectTargets targets = Render(effect, input, apron: 6);
        EffectTarget output = targets.Single();
        using Bitmap bitmap = output.RenderTarget!.Snapshot();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(Pixel(bitmap, output, 10, 20), Is.EqualTo(s_red));
            Assert.That(Pixel(bitmap, output, 137, 20), Is.EqualTo(s_green));
            Assert.That(Pixel(bitmap, output, 10, 115), Is.EqualTo(s_blue));
            Assert.That(Pixel(bitmap, output, 137, 115), Is.EqualTo(s_yellow));
            Assert.That(Pixel(bitmap, output, 71, 30), Is.EqualTo(s_red));
            Assert.That(Pixel(bitmap, output, 76, 30), Is.EqualTo(s_green));
            Assert.That(Pixel(bitmap, output, 73, 30).Green, Is.InRange(0.2f, 0.8f));
        }
    }

    [TestCase(false)]
    [TestCase(true)]
    public void MinifyingInPerspectiveFiltersHighFrequencyDetail(bool gpu)
    {
        if (gpu)
        {
            TestGpu.RequireAnyDevice();
            RenderThread.Dispatcher.Invoke(() => AssertMinification(gpu: true));
        }
        else
        {
            AssertMinification(gpu: false);
        }
    }

    [Test]
    public void StrongMinificationStillDrawsAValidQuad()
    {
        var input = new Rect(0, 0, 3840, 2160);
        var expected = new Rect(0, 0, 4, 2);
        CornerPin effect = CreateAbsolute(expected);
        using FilterEffectContext context = Record(effect, input);
        using var targets = new EffectTargets { CreateSource(input) };
        Execute(context, targets);

        Assert.That(context.Bounds, Is.EqualTo(expected));
        EffectTarget output = targets.Single();
        using Bitmap bitmap = output.RenderTarget!.Snapshot();
        Assert.That(output.Bounds, Is.EqualTo(expected));
        Assert.That(ImageMetrics.ReadPixel(bitmap, 1, 1).Alpha, Is.EqualTo(1f));
    }

    private static void AssertMinification(bool gpu)
    {
        var input = new Rect(0, 0, 128, 128);
        var effect = new CornerPin
        {
            TopLeft = { Value = Absolute(8, 5) },
            TopRight = { Value = Absolute(24, 6) },
            BottomRight = { Value = Absolute(29, 31) },
            BottomLeft = { Value = Absolute(2, 32) },
        };
        using var targets = new EffectTargets
        {
            CreateSource(input, draw: (canvas, area) =>
            {
                canvas.Clear(SKColors.Black);
                using var paint = new SKPaint { Color = SKColors.White };
                for (int y = 0; y < area.Height; y++)
                    for (int x = y % 2; x < area.Width; x += 2)
                        canvas.DrawRect(x, y, 1, 1, paint);
            }, gpu: gpu),
        };
        using FilterEffectContext context = Record(effect, input);
        Execute(context, targets);
        EffectTarget output = targets.Single();
        using Bitmap bitmap = output.RenderTarget!.Snapshot();
        float[] levels = (from y in Enumerable.Range(12, 12)
                          from x in Enumerable.Range(11, 10)
                          select Pixel(bitmap, output, x, y).Red).ToArray();
        Assert.That(levels, Has.All.InRange(0.35f, 0.65f));
    }

    [Test]
    public void SplitTilesUseTheSamePerspectiveAsTheHandles()
    {
        var input = new Rect(0, 0, 100, 80);
        var effect = Trapezoid();
        var group = new FilterEffectGroup { Children = { new SplitEffect(), effect } };
        using EffectTargets targets = Render(group, input);
        Assert.That(targets, Has.Count.EqualTo(4));

        IReadOnlyList<EditingHandle> handles = effect.GetEditingHandles(new(MediaTime.Zero) { FallbackBounds = input });
        using Bitmap bitmap = CompositeTiles(targets, new PixelSize(100, 80));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(handles.Select(x => x.Position), Is.EqualTo(new Point[] { new(25, 0), new(75, 0), new(100, 80), new(0, 80) }));
            Assert.That(ImageMetrics.ReadPixel(bitmap, 35, 15), Is.EqualTo(s_red));
            Assert.That(ImageMetrics.ReadPixel(bitmap, 65, 15), Is.EqualTo(s_green));
            Assert.That(ImageMetrics.ReadPixel(bitmap, 35, 33), Is.EqualTo(s_blue));
            Assert.That(ImageMetrics.ReadPixel(bitmap, 65, 33), Is.EqualTo(s_yellow));
            Assert.That(ImageMetrics.ReadPixel(bitmap, 10, 15).Alpha, Is.Zero);
            Assert.That(Enumerable.Range(25, 5).Select(y => ImageMetrics.ReadPixel(bitmap, 49, y).Alpha),
                Has.All.GreaterThan(0.98f));
        }
    }

    [Test]
    public void SeveralTilesMeetingAlongAnEdgeKeepItOpaque()
    {
        var input = new Rect(0, 0, 100, 80);
        using var targets = new EffectTargets
        {
            CreateSource(new Rect(0, 0, 50, 44)),
            CreateSource(new Rect(50, 0, 50, 44)),
            CreateSource(new Rect(0, 44, 100, 36)),
        };
        using FilterEffectContext context = Record(Trapezoid(), input);
        Execute(context, targets);
        using Bitmap bitmap = CompositeTiles(targets, new PixelSize(100, 80));
        // The seam projects to y = 30.34. The single bottom tile owns the centers of the pixels in row 30.
        Assert.That(Enumerable.Range(32, 36).Select(x => ImageMetrics.ReadPixel(bitmap, x, 30).Alpha),
            Has.All.GreaterThan(0.98f));
    }

    [Test]
    public void ChainedWarpsUseTheLogicalTileBoundsAtFractionalOffsets()
    {
        var input = new Rect(0, 0, 100, 80);
        CornerPin translate = CreateAbsolute(new Rect(0.25f, 0.25f, 100, 80));
        CornerPin scale = Create(new(0, 0), new(2, 0), new(2, 2), new(0, 2));
        var group = new FilterEffectGroup { Children = { new SplitEffect(), translate, scale } };
        var expected = new Rect(0.25f, 0.25f, 200, 160);
        using FilterEffectContext context = Record(group, input);
        using var targets = new EffectTargets { CreateSource(input) };
        Execute(context, targets);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(context.Bounds, Is.EqualTo(expected));
            Assert.That(targets, Has.Count.EqualTo(4));
            Assert.That(targets.CalculateBounds(), Is.EqualTo(expected));
            foreach (EffectTarget tile in targets)
            {
                Assert.That(tile.Placement.DeviceBounds, Is.EqualTo(PixelRect.FromRect(tile.Bounds, 1)));
            }
        }
    }

    [Test]
    public void TilesShareOnePixelGridWhenOnlyOneTileExceedsTheBudget()
    {
        var input = new Rect(0, 0, 96, 32);
        CornerPin translate = CreateAbsolute(new Rect(0.75f, 0, 96, 32));
        using FilterEffectContext context = Record(translate, input);
        using var targets = new EffectTargets
        {
