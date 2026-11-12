using System.Diagnostics;
using System.Numerics;
using Beutl.Animation;
using Beutl.Composition;
using Beutl.Graphics;
using Beutl.Graphics.Effects;
using Beutl.Graphics.Rendering;
using Beutl.Media;
using Beutl.Serialization;
using Beutl.UnitTests.Engine.Graphics.Backend;
using Beutl.UnitTests.TestInfrastructure;
using SkiaSharp;

namespace Beutl.UnitTests.Engine.Graphics.FilterEffects;

[TestFixture]
public sealed class PuppetTests
{
    [Test]
    public void MeshCoversTheBandWhenItsScanlineMeetsAVertexInAnotherStrip()
    {
        // The left contour turns at y=36, halfway through the band between y=24 and y=48.
        Point[][] contours = [[new(0, 0), new(120, 0), new(120, 96), new(0, 96), new(3, 36)]];
        var mesh = PuppetMesh.Create(contours, new Size(120, 96), new PixelSize(120, 96), [], out _)!;

        Assert.That(mesh.TryMapToRest(mesh.Rest, new Vector2(60, 36), out _), Is.True);
    }

    [TestCase(80, 10f, 10f)]
    [TestCase(37, 3f, 3f)]
    [TestCase(37, 2.5f, 4.5f)]
    public void PlacementAtTheEdgeBindsToTheRestMesh(int width, float topLeft, float bottomLeft)
    {
        const int height = 64;
        const int y = 16;
        float edgeX = topLeft + (bottomLeft - topLeft) * y / height;
        Point[][] outlines = [[new(topLeft, 0), new(width, 0), new(width, height), new(bottomLeft, height)]];
        var size = new Size(width, height);
        var raster = new PixelSize(width, height);
        var mesh = PuppetMesh.Create(outlines, size, raster, [], out _)!;
        var placement = new Puppet.PinPlacement(new Rect(size), mesh, mesh.Rest);

        var pin = placement.CreatePin(new Point(MathF.BitDecrement(edgeX), y));
        Assert.That(pin, Is.Not.Null);
        Point rest = pin!.RestPosition.Value;
        Assert.That(rest.X, Is.EqualTo(edgeX / size.Width).Within(1e-7));
        Assert.That(rest.Y, Is.EqualTo(y / size.Height).Within(1e-7));
        Assert.That(pin.Position.Value, Is.EqualTo(rest));
        var outside = new Point((edgeX - 1) / width, y / (float)height);
        var rebuilt = PuppetMesh.Create(outlines, size, raster, [rest, outside], out _)!;
        int vertex = rebuilt.PinVertices[0];
        Assert.That(vertex, Is.GreaterThanOrEqualTo(0));
        Assert.That(rebuilt.Rest[vertex].X, Is.EqualTo(edgeX).Within(1e-5));
        Assert.That(rebuilt.PinVertices[1], Is.EqualTo(-1));
    }

    [Test]
    public void MeshSharesStripEdgesAndPinsAroundAConcaveOutlineWithAHole()
    {
        // The sharp bend on the left is outside the next strip, which still fills to its seam.
        Point[] outline =
        [
            new(0, 0), new(120, 0), new(120, 48), new(90, 48), new(90, 96),
            new(2, 96), new(2, 19), new(18, 14)
        ];
        Point[] hole = [new(61, 12), new(79, 28), new(79, 65), new(56, 73)];
        Point[][] contours = [outline, hole];
        var size = new Size(120, 96);
        // The first pin is exactly on a strip seam. The last pin is inside the hole.
        Point[] anchors = [new(0.4f, 0.0625f), new(0.6f, 0.875f), new(0.5f, 0.5f)];
        PuppetMesh? mesh = PuppetMesh.Create(contours, size, new PixelSize(120, 96), anchors, out bool exceeded);

        Assert.That(exceeded, Is.False);
        Assert.That(mesh, Is.Not.Null);
        Assert.That(mesh!.PinVertices[0], Is.GreaterThanOrEqualTo(0));
        Assert.That(mesh.PinVertices[1], Is.GreaterThanOrEqualTo(0));
        Assert.That(mesh.PinVertices[2], Is.EqualTo(-1));
        Assert.That(mesh.Rest[mesh.PinVertices[0]], Is.EqualTo(PuppetMesh.ToLocal(size, anchors[0])));
        Assert.That(mesh.Rest[mesh.PinVertices[1]], Is.EqualTo(PuppetMesh.ToLocal(size, anchors[1])));

        double doubleArea = 0;
        var edgeCounts = new Dictionary<(int A, int B), int>();
        for (int i = 0; i < mesh.Indices.Length; i += 3)
        {
            int a = mesh.Indices[i], b = mesh.Indices[i + 1], c = mesh.Indices[i + 2];
            doubleArea += CrossProduct(mesh.Rest[b] - mesh.Rest[a], mesh.Rest[c] - mesh.Rest[a]);
            CountEdge(a, b);
            CountEdge(b, c);
            CountEdge(c, a);
        }

        Assert.That(doubleArea, Is.EqualTo(ContourDoubleArea(outline) - ContourDoubleArea(hole)).Within(0.05));
        Assert.That(edgeCounts.Values, Has.All.InRange(1, 2));
        foreach (var (edge, count) in edgeCounts)
        {
            if (count == 1)
            {
                Vector2 midpoint = (mesh.Rest[edge.A] + mesh.Rest[edge.B]) * 0.5f;
                Assert.That(contours.Any(contour => OnContour(contour, midpoint)), Is.True,
                    $"A shared edge was split on only one side at {midpoint}.");
            }
        }

        void CountEdge(int a, int b)
        {
            var key = (Math.Min(a, b), Math.Max(a, b));
            edgeCounts[key] = edgeCounts.GetValueOrDefault(key) + 1;
        }

        static double ContourDoubleArea(Point[] contour)
        {
            double area = 0;
            for (int i = 0; i < contour.Length; i++)
                area += CrossProduct(ToVector(contour[i]), ToVector(contour[(i + 1) % contour.Length]));
            return Math.Abs(area);
        }

        static bool OnContour(Point[] contour, Vector2 point)
        {
            for (int i = 0; i < contour.Length; i++)
            {
                Vector2 start = ToVector(contour[i]);
                Vector2 direction = ToVector(contour[(i + 1) % contour.Length]) - start;
                Vector2 offset = point - start;
                if (Math.Abs(CrossProduct(direction, offset)) <= 0.005
                    && Vector2.Dot(offset, direction) >= 0
                    && Vector2.Dot(offset, direction) <= direction.LengthSquared())
                    return true;
            }
            return false;
        }

        static Vector2 ToVector(Point point) => new(point.X, point.Y);
        static double CrossProduct(Vector2 a, Vector2 b) => (double)a.X * b.Y - (double)a.Y * b.X;
    }

    [Test]
    public void HolesAndNestedIslandsHitTestAndDeformIndependently()
    {
        var size = new Size(180, 120);
        using RenderTarget input = CpuRenderTargets.Create(180, 120);
        SKCanvas canvas = input.Value.Canvas;
        canvas.Clear(SKColors.Transparent);
        Fill(canvas, new SKRect(8, 8, 119, 111), SKColors.Red);
        using (var clear = new SKPaint { BlendMode = SKBlendMode.Clear })
            canvas.DrawRect(new SKRect(35, 40, 80, 85), clear);
        Fill(canvas, new SKRect(48, 53, 63, 68), new SKColor(30, 210, 255, 128));
        Fill(canvas, new SKRect(144, 35, 171, 75), SKColors.Blue);
        using var target = new EffectTarget(input, new Rect(size));
        Point[] anchors = [new(0.09f, 0.22f), new(0.55f, 0.79f)];
        var (mesh, deformer) = new PuppetMeshCache().GetOrCreate(target, anchors)!.Value;
        Point[] destinations = [anchors[0], new(0.68f, 0.83f)];
        Vector2[] warped = deformer.Deform(size, destinations);

        Assert.Multiple(() =>
        {
            Assert.That(mesh.TryMapToRest(mesh.Rest, new Vector2(40, 45), out _), Is.False, "hole");
            Assert.That(mesh.TryMapToRest(mesh.Rest, new Vector2(52, 58), out _), Is.True, "island in hole");
            Assert.That(mesh.TryMapToRest(mesh.Rest, new Vector2(155, 50), out _), Is.True, "separate island");
            Assert.That(warped[mesh.PinVertices[0]], Is.EqualTo(PuppetMesh.ToLocal(size, destinations[0])));
            Assert.That(warped[mesh.PinVertices[1]], Is.EqualTo(PuppetMesh.ToLocal(size, destinations[1])));
            Assert.That(Enumerable.Range(0, mesh.Rest.Length).Count(index => warped[index] != mesh.Rest[index]), Is.GreaterThan(2));
            foreach (int index in Enumerable.Range(0, mesh.Rest.Length))
            {
                Vector2 rest = mesh.Rest[index];
                if (rest.X >= 140 || (rest.X is >= 47 and <= 64 && rest.Y is >= 52 and <= 69))
                    Assert.That(warped[index], Is.EqualTo(rest));
            }
            Assert.That(deformer.Deform(size, anchors), Is.SameAs(mesh.Rest));
            Assert.That(deformer.Deform(size, destinations), Is.EqualTo(warped));
        });
    }

    [TestCase(false)]
    [TestCase(true)]
    public void TranslatingTracedEllipseKeepsItsOpaqueInterior(bool vulkan)
    {
        if (vulkan)
        {
            VulkanTestEnvironment.EnsureAvailable();
            VulkanTestEnvironment.InvokeOnRenderThread(() =>
                Verify((width, height) => RenderTarget.Create(width, height)!));
        }
        else
        {
            Verify(CpuRenderTargets.Create);
        }

        static void Verify(Func<int, int, RenderTarget> createTarget)
        {
            var bounds = new Rect(20.25f, -7.75f, 320, 240);
            var footprint = PixelRect.FromRect(bounds, 1);
            using RenderTarget backing = createTarget(footprint.Width, footprint.Height);
            var oval = new SKRect(6, 6, footprint.Width - 6, footprint.Height - 6);
            SKCanvas canvas = backing.Value.Canvas;
            canvas.Clear(SKColors.Transparent);
            using (var paint = new SKPaint { Color = SKColors.OrangeRed, IsAntialias = true })
                canvas.DrawOval(oval, paint);

            var shift = new Point(0.021f, 0.047f);
            var effect = new Puppet();
            foreach (Point rest in (Point[])[new(0.22f, 0.26f), new(0.42f, 0.5f), new(0.72f, 0.4f), new(0.27f, 0.72f)])
                effect.Pins.Add(Pin(rest, rest + shift));

            var source = new EffectTarget(backing, bounds, EffectiveScale.At(1), footprint);
            Rect raster = source.Placement.RasterBounds;
            using var targets = new EffectTargets { source };
            using var resource = effect.ToResource(CompositionContext.Default);
            using var context = new FilterEffectContext(bounds);
            context.ApplyTransactional(resource);
            using var builder = new SKImageFilterBuilder();
            using var executor = new FilterEffectExecutor(targets, builder, RenderIntent.Preview, RenderRequestPurpose.Frame,
                drawableBrushMaterializer: null, workingScale: 1, maxWorkingScale: 1);
            executor.Apply(context);
            executor.Flush(false);

            EffectTarget output = targets.Single();
            using Bitmap alpha = output.RenderTarget!.SnapshotAlpha();
            var center = new Point(raster.X + oval.MidX + shift.X * bounds.Width,
                raster.Y + oval.MidY + shift.Y * bounds.Height);
            Rect outputRaster = output.Placement.RasterBounds;
            int tested = 0;
            int missing = 0;
            for (int y = 0; y < alpha.Height; y++)
            {
                float dy = (outputRaster.Y + y + 0.5f - center.Y) / (oval.Height * 0.5f);
                Span<byte> row = alpha.GetRow(y);
                for (int x = 0; x < alpha.Width; x++)
                {
                    float dx = (outputRaster.X + x + 0.5f - center.X) / (oval.Width * 0.5f);
                    if (dx * dx + dy * dy >= 0.8f) continue;

                    tested++;
                    if (row[x] < 250) missing++;
                }
            }

            Assert.Multiple(() =>
            {
                Assert.That(tested, Is.GreaterThan(40_000));
                Assert.That(missing, Is.Zero);
            });
        }
    }

    [Test]
    public void CollapsingTheMeshToALineClearsItsInput()
    {
        var bounds = new Rect(0, 0, 8, 8);
        using RenderTarget input = CpuRenderTargets.Create(8, 8);
        input.Value.Canvas.Clear(SKColors.White);
        var target = new EffectTarget(input, bounds);
        using var targets = new EffectTargets { target };
        var cache = new PuppetMeshCache();
        PuppetMesh mesh = cache.GetOrCreate(target, [])!.Value.Mesh;
        var effect = new Puppet();
        foreach (Vector2 vertex in mesh.Rest)
        {
            Point rest = PuppetMesh.Normalize(bounds.Size, vertex);
            effect.Pins.Add(Pin(rest, new Point(rest.X, 0.5f)));
        }
        Point[] anchors = effect.Pins.Select(pin => pin.RestPosition.Value).ToArray();
        Point[] positions = effect.Pins.Select(pin => pin.Position.Value).ToArray();
        var prepared = cache.GetOrCreate(target, anchors)!.Value;
        Assert.That(prepared.Deformer.Deform(bounds.Size, positions).Select(vertex => vertex.Y), Is.All.EqualTo(4f),
            "the test mesh collapses to its pin line");

        using var resource = effect.ToResource(CompositionContext.Default);
        using var context = new FilterEffectContext(bounds);
        context.ApplyTransactional(resource);
        using var builder = new SKImageFilterBuilder();
        using var executor = new FilterEffectExecutor(targets, builder, RenderIntent.Preview, RenderRequestPurpose.Frame,
            drawableBrushMaterializer: null, workingScale: 1, maxWorkingScale: 1);
        executor.Apply(context);
        executor.Flush(false);

        Assert.That(targets, Is.Empty);
    }

    [TestCase(false, 4096, 256, 100, 255)]
    [TestCase(true, 4096, 256, 100, 255)]
    [TestCase(false, 1920, 1080, 7, 64)]
    [TestCase(true, 1920, 1080, 7, 64)]
    public void DownsamplingTheMaskPreservesAThinUnpinnedIsland(bool vulkan, int width, int height, int lineX, int lineAlpha)
    {
        if (vulkan)
        {
            VulkanTestEnvironment.EnsureAvailable();
            VulkanTestEnvironment.InvokeOnRenderThread(() => Verify((width, height) => RenderTarget.Create(width, height)!));
        }
        else
        {
            Verify(CpuRenderTargets.Create);
        }

        void Verify(Func<int, int, RenderTarget> createTarget)
        {
            var bounds = new Rect(0, 0, width, height);
            using RenderTarget input = createTarget(width, height);
            var canvas = input.Value.Canvas;
            canvas.Clear(SKColors.Transparent);
            Fill(canvas, new SKRect(lineX, height / 8, lineX + 1, height * 7 / 8), SKColors.White.WithAlpha((byte)lineAlpha));
            Fill(canvas, new SKRect(width * 0.3f, height * 0.15f, width * 0.5f, height * 0.8f), SKColors.White);
            var effect = new Puppet { Pins = { Pin(new Point(0.4f, 0.5f), new Point(0.5f, 0.5f)) } };
            using var targets = new EffectTargets { new EffectTarget(input, bounds) };
            using var resource = effect.ToResource(CompositionContext.Default);
            using var context = new FilterEffectContext(bounds);
            context.ApplyTransactional(resource);
            using var builder = new SKImageFilterBuilder();
            using var executor = new FilterEffectExecutor(targets, builder, RenderIntent.Preview, RenderRequestPurpose.Frame,
                drawableBrushMaterializer: null, workingScale: 1, maxWorkingScale: 1);
            executor.Apply(context);
