using System.Runtime.CompilerServices;
using System.Text;
using Beutl.Configuration;
using Beutl.Controls;
using Beutl.Graphics.Backend;
using Beutl.Media;
using Beutl.UnitTests.Engine.Graphics;
using Beutl.UnitTests.Engine.Graphics.Backend;
using SkiaSharp;
using BitmapInterpolationMode = Avalonia.Media.Imaging.BitmapInterpolationMode;
using BtlBitmap = Beutl.Media.Bitmap;

namespace Beutl.UnitTests.Controls;

[TestFixture]
[NonParallelizable]
public sealed class PreviewFrameRendererTests
{
    private const int Count = 100;

    // The mean difference per 8-bit channel measured on an AMD Radeon: 0.29 at 768 x 433 and 0.38 at 961 x 541.
    private const double OddMeanLimit = 0.5;

    private static readonly UIToneMappingOperator[] s_operators =
    [
        UIToneMappingOperator.Reinhard, UIToneMappingOperator.ACES, UIToneMappingOperator.Hable,
        UIToneMappingOperator.FitToDisplay,
    ];

    [Test]
    public void A_tone_mapped_preview_leaves_no_uniform_data_to_the_finalizer()
    {
        using SKImage image = CreateLinearWhite();
        using var counter = new FinalizedSkDataCounter();
        counter.Drain();

        SKColor drawn = DrawToneMapped(image, Count);
        long finalized = counter.Drain();
        FinalizedSkDataCounter.LeaveCopiesToTheFinalizer(Count);
        long left = counter.Drain();

        Assert.Multiple(() =>
        {
            // Reinhard takes linear 1.0 to 0.5, which is sRGB 188, so the tone mapper drew it.
            Assert.That(drawn.Red, Is.EqualTo(188).Within(2), $"drew {drawn}");
            Assert.That(left, Is.GreaterThanOrEqualTo(Count * 9 / 10), "The counter missed the copies SkiaSharp leaves.");
            Assert.That(finalized, Is.LessThan(Count / 10));
        });
    }

    // b-editor/beutl#6287: Skia builds the mipmaps of a frame in main memory on the CPU, so a GPU canvas has to draw
    // from an upload of it. Without one, the only texture of the frame is the mipmapped one.
    [Test]
    public void The_gpu_builds_the_mipmaps_of_a_new_frame_from_an_upload_of_it()
    {
        IGraphicsContext context = VulkanTestEnvironment.EnsureAvailable();

        VulkanTestEnvironment.InvokeOnRenderThread(() =>
        {
            GRContext skia = context.SkiaContext;
            // A size no other test draws.
            using BtlBitmap frame = CreatePatternFrame(1027, 515);
            using SKSurface surface = CreateGpuSurface(skia, 256, 128);
            skia.PurgeUnlockedResources(scratchResourcesOnly: false);

            Draw(surface.Canvas, frame, SKRect.Create(1027, 515), SKRect.Create(256, 128),
                UIToneMappingOperator.Reinhard);
            // While the draw is pending. After it, textures outside the budget are only kept when the budget has room.
            using var textures = new TextureSizes();
            skia.DumpMemoryStatistics(textures);
            skia.Flush(submit: true, synchronous: true);

            Assert.That(textures.Bytes, Does.Contain((ulong)(1027 * 515 * 8)), "No upload of the half-float frame.");
        });
    }

    // Every mip level these sizes sample halves even sides (640 x 360 halves evenly three times), so the mipmaps the
    // GPU builds are those Skia builds on the CPU, up to rounding.
    [TestCase(UIToneMappingOperator.Reinhard)]
    [TestCase(UIToneMappingOperator.ACES)]
    [TestCase(UIToneMappingOperator.Hable)]
    [TestCase(UIToneMappingOperator.FitToDisplay)]
    public void A_tone_mapped_frame_on_the_gpu_looks_as_drawn_from_main_memory(UIToneMappingOperator tone)
    {
        IGraphicsContext context = VulkanTestEnvironment.EnsureAvailable();

        VulkanTestEnvironment.InvokeOnRenderThread(() =>
        {
            using BtlBitmap frame = CreatePatternFrame(640, 360);
            SKRect source = SKRect.Create(640, 360);
            var report = new StringBuilder();
            int largest = 0;
            foreach (float scale in new[] { 0.2f, 0.4f, 0.67f, 1f, 1.5f })
            {
                int width = (int)MathF.Round(640 * scale);
                int height = (int)MathF.Round(360 * scale);
                foreach (float exposure in new[] { 0f, 1f })
                {
                    (int max, double mean) = Difference(
                        context.SkiaContext, frame, source, SKRect.Create(width, height), width, height, tone, exposure);
                    largest = Math.Max(largest, max);
                    report.AppendLine($"scale {scale}, exposure {exposure}: largest {max}, mean {mean:F4}");
                }
            }

            Assert.That(largest, Is.LessThanOrEqualTo(2), report.ToString());
        });
    }

    // The GPU halves an odd side with its linear filter and Skia on the CPU with a three-tap one, so a frame with an odd
    // side is not the same pixel for pixel. It has to stay close on average and in place. 768 x 433 is what the preview
    // renders for a 1280 x 720 scene fitted at 60%.
    [TestCase(768, 433)]
    [TestCase(961, 541)]
    public void A_frame_with_odd_sides_stays_close_and_in_place_on_the_gpu(int width, int height)
    {
        IGraphicsContext context = VulkanTestEnvironment.EnsureAvailable();

        VulkanTestEnvironment.InvokeOnRenderThread(() =>
        {
            GRContext skia = context.SkiaContext;
            using BtlBitmap scene = CreateSceneFrame(width, height);
            var block = new SKRect(0.1f * width, 0.1f * height, 0.9f * width, 0.9f * height);
            using BtlBitmap blocked = CreateFrame(width, height, (x, y) =>
                block.Contains(x + 0.5f, y + 0.5f) ? (1f, 1f, 1f, 1f) : (0f, 0f, 0f, 1f));
            var report = new StringBuilder();
            double worstMean = 0;
            double furthest = 0;
            foreach (float scale in new[] { 0.2f, 0.4f, 0.5f, 0.67f })
            {
                int w = (int)MathF.Round(width * scale);
                int h = (int)MathF.Round(height * scale);
                SKRect source = SKRect.Create(width, height);
                SKRect dest = SKRect.Create(w, h);
                foreach (UIToneMappingOperator tone in s_operators)
                {
                    (_, double mean) = Difference(skia, scene, source, dest, w, h, tone, 0f);
                    worstMean = Math.Max(worstMean, mean);
                }

                var placed = new SKRect(block.Left * scale, block.Top * scale, block.Right * scale, block.Bottom * scale);
                double[] before = Edges(Render(skia, w, h, canvas =>
                    DrawFromMainMemory(canvas, blocked, source, dest, UIToneMappingOperator.Reinhard)), w, placed);
                double[] after = Edges(Render(skia, w, h, canvas =>
                    Draw(canvas, blocked, source, dest, UIToneMappingOperator.Reinhard)), w, placed);
                double moved = before.Zip(after, (a, b) => Math.Abs(a - b)).Max();
                furthest = Math.Max(furthest, moved);
                report.AppendLine($"scale {scale}: left, right, top, bottom at "
                    + $"{string.Join(", ", before.Select(v => $"{v:F2}"))} from main memory and "
                    + $"{string.Join(", ", after.Select(v => $"{v:F2}"))} on the GPU");
            }

            report.AppendLine($"worst mean difference {worstMean:F3}, furthest edge {furthest:F3} px");
            Assert.Multiple(() =>
            {
                Assert.That(worstMean, Is.LessThanOrEqualTo(OddMeanLimit), report.ToString());
                Assert.That(furthest, Is.LessThanOrEqualTo(0.5), report.ToString());
            });
        });
    }

    [Test]
    public void The_drawing_keeps_the_frame_of_the_call_when_its_pixels_change_before_the_flush()
    {
        IGraphicsContext context = VulkanTestEnvironment.EnsureAvailable();

        VulkanTestEnvironment.InvokeOnRenderThread(() =>
        {
            GRContext skia = context.SkiaContext;
            using BtlBitmap frame = CreateFrame(256, 256, (_, _) => (4f, 0f, 0f, 1f));
            using SKSurface surface = CreateGpuSurface(skia, 64, 64);
            surface.Canvas.Clear(SKColors.Black);
            Draw(surface.Canvas, frame, SKRect.Create(256, 256), SKRect.Create(64, 64), UIToneMappingOperator.Reinhard);

            Fill(frame, (_, _) => (0f, 0f, 4f, 1f));
            skia.Flush(submit: true, synchronous: true);

            SKColor drawn = PixelAt(ReadPixels(surface, 64, 64), 64, 32, 32);
            Assert.Multiple(() =>
            {
                // Reinhard takes 4 to 0.8, which is sRGB 231.
                Assert.That(drawn.Red, Is.EqualTo(231).Within(2), $"drew {drawn}");
                Assert.That(drawn.Blue, Is.LessThan(2), $"drew {drawn}");
            });
        });
    }

    [Test]
    public void A_part_of_the_frame_drawn_away_from_the_origin_looks_as_drawn_from_main_memory()
    {
        IGraphicsContext context = VulkanTestEnvironment.EnsureAvailable();

        VulkanTestEnvironment.InvokeOnRenderThread(() =>
        {
            using BtlBitmap frame = CreatePatternFrame(640, 360);
            var source = new SKRect(160, 90, 480, 270);
            var dest = new SKRect(20, 12, 180, 102);
            var report = new StringBuilder();
            int largest = 0;
            // Without tone mapping, MediumQuality samples the mipmaps through Skia's image drawing.
            foreach ((UIToneMappingOperator tone, BitmapInterpolationMode interpolation) in s_operators
                .Select(tone => (tone, BitmapInterpolationMode.HighQuality))
                .Append((UIToneMappingOperator.None, BitmapInterpolationMode.MediumQuality)))
            {
                (int max, double mean) = Difference(
                    context.SkiaContext, frame, source, dest, 200, 120, tone, 0f, interpolation);
                largest = Math.Max(largest, max);
                report.AppendLine($"{tone}, {interpolation}: largest {max}, mean {mean:F4}");
            }

            Assert.That(largest, Is.LessThanOrEqualTo(2), report.ToString());
        });
    }

    [TestCase(1, 1)]
    [TestCase(1919, 1079)]
    public void A_frame_of_an_odd_size_is_drawn_on_the_gpu(int width, int height)
    {
        IGraphicsContext context = VulkanTestEnvironment.EnsureAvailable();

        VulkanTestEnvironment.InvokeOnRenderThread(() =>
        {
            using BtlBitmap frame = CreateFrame(width, height, (_, _) => (1f, 1f, 1f, 1f));
            byte[] pixels = Render(context.SkiaContext, 64, 36, canvas => Draw(
                canvas, frame, SKRect.Create(width, height), SKRect.Create(64, 36), UIToneMappingOperator.Reinhard));

            Assert.That(PixelAt(pixels, 64, 32, 18).Red, Is.EqualTo(188).Within(2));
        });
    }

    // No texture holds a frame this wide, so there is nothing to upload it to.
    [Test]
    public void A_frame_wider_than_the_gpus_textures_does_not_throw()
    {
        IGraphicsContext context = VulkanTestEnvironment.EnsureAvailable();

        VulkanTestEnvironment.InvokeOnRenderThread(() =>
        {
            GRContext skia = context.SkiaContext;
            int width = skia.MaxTextureSize + 8;
            using BtlBitmap frame = CreateFrame(width, 4, (_, _) => (1f, 1f, 1f, 1f));

            Assert.That(() => Render(skia, 100, 20, canvas => Draw(
                canvas, frame, SKRect.Create(width, 4), SKRect.Create(100, 20), UIToneMappingOperator.Reinhard)),
                Throws.Nothing);
        });
    }

    // A canvas without a GPU context, as the phone preview's and the HDR overlay's recording, keeps the frame.
    [Test]
    public void A_canvas_in_main_memory_draws_the_frame_as_before()
    {
        using BtlBitmap frame = CreatePatternFrame(321, 181);
        SKRect source = SKRect.Create(321, 181);
        SKRect dest = SKRect.Create(128, 72);
        using SKSurface surface = SKSurface.Create(
            new SKImageInfo(128, 72, SKColorType.Rgba8888, SKAlphaType.Premul));

        byte[] Raster(Action<SKCanvas> draw)
        {
            surface.Canvas.Clear(SKColors.Black);
            draw(surface.Canvas);
            return ReadPixels(surface, 128, 72);
        }

        byte[] nothing = Raster(_ => { });
        Assert.Multiple(() =>
        {
            foreach (UIToneMappingOperator tone in s_operators)
            {
                byte[] drawn = Raster(canvas => Draw(canvas, frame, source, dest, tone));
                byte[] recorded = Raster(canvas => DrawFromMainMemory(canvas, frame, source, dest, tone));
                Assert.That(drawn, Is.Not.EqualTo(nothing), $"{tone} drew nothing");
                Assert.That(drawn, Is.EqualTo(recorded), $"{tone}");
            }

            // Without tone mapping the frame goes to Skia's own image drawing, mipmaps built on the CPU included.
            byte[] untoned = Raster(canvas => PreviewFrameRenderer.Draw(canvas, frame, source, dest,
                BitmapInterpolationMode.MediumQuality, UIToneMappingOperator.None, 0f));
            byte[] byHand = Raster(canvas =>
            {
                using SKImage image = frame.CreateImageWithoutCopy()!;
                using var filter = SKColorFilter.CreateLinearToSrgbGamma();
                using SKPaint paint = BitmapView.CreatePreviewPaint(filter);
                canvas.DrawImage(image, source, dest, new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.Linear), paint);
            });
            Assert.That(untoned, Is.EqualTo(byHand), "without tone mapping");
        });
    }

    // The textures of a frame are outside the budget, so all textures in the cache count, not only budgeted bytes.
    [Test]
    public void Drawing_new_frames_keeps_the_gpu_cache_within_its_budget()
    {
        IGraphicsContext context = VulkanTestEnvironment.EnsureAvailable();

        VulkanTestEnvironment.InvokeOnRenderThread(() =>
        {
            GRContext skia = context.SkiaContext;
            skia.PurgeUnlockedResources(scratchResourcesOnly: false);
            using BtlBitmap frame = CreatePatternFrame(1280, 720);
            using SKSurface surface = CreateGpuSurface(skia, 320, 180);
