using Beutl.Animation;
using Beutl.Composition;
using Beutl.Editor.Services;
using Beutl.Editor.Services.LibraryThumbnails;
using Beutl.Engine;
using Beutl.Graphics;
using Beutl.Graphics.Effects;
using Beutl.Graphics.Rendering;
using Beutl.Graphics.Shapes;
using Beutl.Graphics.Transformation;
using Beutl.Graphics.Transitions;
using Beutl.Media;
using Beutl.Media.Pixel;
using Beutl.Media.Source;
using Beutl.ProjectSystem;
using Beutl.Services;
using Beutl.UnitTests.TestInfrastructure;

namespace Beutl.UnitTests.Editor;

[TestFixture]
public class LibraryThumbnailTests
{
    private LibraryService _library = null!;
    private string _directory = null!;

    [SetUp]
    public void SetUp()
    {
        _directory = Path.Combine(Path.GetTempPath(), $"library-thumbnail-tests-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_directory);
        _library = new LibraryService();
        LibraryRegistrar.RegisterAll(_library);
    }

    [TearDown]
    public void TearDown()
    {
        _library.Dispose();
        Directory.Delete(_directory, recursive: true);
    }

    // Every effect and transition the library lists draws, so no tile of the galleries stays empty.
    [Test]
    public async Task Every_builtin_effect_and_transition_draws_its_still_on_the_samples()
    {
        TestGpu.RequireAnyDevice();
        var failed = new List<string>();
        foreach (Type type in LibraryTypes())
        {
            using LibraryThumbnailSheet? still = await LibraryThumbnailRenderer.RenderAsync(TestFonts.RenderServices, type, null, stillOnly: true);
            if (still == null)
                failed.Add(type.Name);
            else
                Assert.That((still.Bitmap.Width, still.Bitmap.Height), Is.EqualTo((320, 180)), type.Name);
        }

        Assert.That(failed, Is.Empty);
    }

    [Test]
    public async Task A_configured_effect_draws_with_its_factory_and_a_broken_factory_falls_back()
    {
        TestGpu.RequireAnyDevice();
        int calls = 0;
        using LibraryThumbnailSheet? still = await LibraryThumbnailRenderer.RenderAsync(
            TestFonts.RenderServices,
            typeof(Blur),
            null,
            stillOnly: true,
            createInstance: () =>
            {
                calls++;
                return new Blur { Sigma = { Value = new Size(16, 16) } };
            });
        int configuredOnlyCalls = 0;
        using LibraryThumbnailSheet? configuredOnly = await LibraryThumbnailRenderer.RenderAsync(
            TestFonts.RenderServices,
            typeof(ConfiguredOnlyThumbnailEffect),
            null,
            stillOnly: true,
            createInstance: () =>
            {
                configuredOnlyCalls++;
                return new ConfiguredOnlyThumbnailEffect(3);
            });
        LibraryThumbnailSheet? failed = await LibraryThumbnailRenderer.RenderAsync(
            TestFonts.RenderServices,
            typeof(Blur),
            null,
            stillOnly: true,
            createInstance: () => throw new InvalidOperationException("Broken configured item."));

        Assert.Multiple(() =>
        {
            Assert.That(still, Is.Not.Null);
            Assert.That(calls, Is.EqualTo(1));
            Assert.That(configuredOnly, Is.Not.Null,
                "A configured item can use a type without a public parameterless constructor.");
            Assert.That(configuredOnlyCalls, Is.EqualTo(1));
            Assert.That(failed, Is.Null, "A factory that cannot create the instance leaves the item without a thumbnail.");
        });
    }

    [Test]
    public void Configured_thumbnails_need_a_thumbnailable_type()
    {
        Assert.Multiple(() =>
        {
            Assert.That(LibraryThumbnailRenderer.CanRender(typeof(Blur), hasInstanceFactory: true), Is.True);
            Assert.That(LibraryThumbnailRenderer.CanRender(typeof(ConfiguredOnlyThumbnailEffect)), Is.False);
            Assert.That(LibraryThumbnailRenderer.CanRender(
                typeof(ConfiguredOnlyThumbnailEffect), hasInstanceFactory: true), Is.True);
            Assert.That(LibraryThumbnailRenderer.CanRender(typeof(FilterEffect), hasInstanceFactory: true), Is.False);
            Assert.That(LibraryThumbnailRenderer.CanRender(typeof(Beutl.Audio.Effects.DelayEffect), hasInstanceFactory: true), Is.False);
            Assert.That(LibraryThumbnailRenderer.CanRender(typeof(RectShape), hasInstanceFactory: true), Is.False);
        });
    }

    // Every sample picture is in the assembly and decodes: a photograph or a clip covers the whole 1920 x 1080 frame at
    // two thirds of its size, and a cut-out fits in it, clear at its corners.
    [Test]
    public void Every_sample_picture_opens()
    {
        var pictures = Enum.GetValues<LibraryThumbnailSample>()
            .Select(sample => (Name: sample.ToString(), Source: LibraryThumbnailSamples.GetSource(sample),
                IsCutOut: sample is LibraryThumbnailSample.Object or LibraryThumbnailSample.Text))
            .Append(("Outgoing clip", LibraryThumbnailSamples.GetClipSource(incoming: false), false))
            .Append(("Incoming clip", LibraryThumbnailSamples.GetClipSource(incoming: true), false));

        Assert.Multiple(() =>
        {
            foreach ((string name, ImageSource source, bool isCutOut) in pictures)
            {
                using ImageSource.Resource resource = source.ToResource(new CompositionContext(MediaTime.Zero));
                Assert.That(resource.IsOffline, Is.False, name);
                Bitmap bitmap = resource.Bitmap!;
                if (isCutOut)
                {
                    Assert.That(bitmap.Width, Is.LessThanOrEqualTo(1280), name);
                    Assert.That(bitmap.Height, Is.LessThanOrEqualTo(720), name);
                    Assert.That(Read(bitmap, 0, 0).A, Is.LessThan(16), $"{name} is clear around what it shows.");
                }
                else
                {
                    Assert.That((bitmap.Width, bitmap.Height), Is.EqualTo((1280, 720)), name);
                }
            }
        });
    }

    // A recipe picks the sample its effect shows best on. A chroma key removes its sample's green screen, none of it
    // at first and all of it by the still.
    [Test]
    public async Task A_recipe_picks_the_sample_its_effect_is_shown_on()
    {
        TestGpu.RequireAnyDevice();
        LibraryThumbnailRecipes.Register<LibraryThumbnailTestEffect>(LibraryThumbnailSample.GreenScreen, (_, _) => { });
        try
        {
            using LibraryThumbnailSheet plain = (await LibraryThumbnailRenderer.RenderAsync(TestFonts.RenderServices,
                typeof(LibraryThumbnailTestEffect), null, stillOnly: true))!;
            using LibraryThumbnailSheet keyed = (await LibraryThumbnailRenderer.RenderAsync(TestFonts.RenderServices,
                typeof(ChromaKey), null, stillOnly: false))!;
            using Bitmap first = keyed.Bitmap.ExtractSubset(keyed.Layout.GetFrameRect(0));
            using Bitmap still = keyed.Bitmap.ExtractSubset(keyed.Layout.GetFrameRect(keyed.Layout.StillIndex));

            Assert.Multiple(() =>
            {
                Assert.That(CountScreenGreen(plain.Bitmap), Is.EqualTo(CornerSize * CornerSize),
                    "The green screen shows in the corner.");
                Assert.That(CountScreenGreen(first), Is.EqualTo(CornerSize * CornerSize), "The key removes none of it at first.");
                Assert.That(CountScreenGreen(still), Is.Zero, "By the still the key has removed all of it.");
                Assert.That(LibraryThumbnailRecipes.Find(typeof(Blur))!.Sample, Is.EqualTo(LibraryThumbnailSample.Landscape),
                    "A recipe registered without a sample is shown on the landscape.");
            });
        }
        finally
        {
            LibraryThumbnailRecipes.Unregister<LibraryThumbnailTestEffect>();
        }
    }

    // A recipe moves the effect from nothing at the start to the most at the frame shown at rest.
    [Test]
    public async Task A_recipe_moves_the_effect_between_the_first_frame_and_the_still()
    {
        TestGpu.RequireAnyDevice();
        using LibraryThumbnailSheet sheet = (await LibraryThumbnailRenderer.RenderAsync(TestFonts.RenderServices, typeof(Invert)))!;
        using Bitmap first = sheet.Bitmap.ExtractSubset(sheet.Layout.GetFrameRect(0));
        using Bitmap still = sheet.Bitmap.ExtractSubset(sheet.Layout.GetFrameRect(sheet.Layout.StillIndex));

        Assert.That(Difference(first, still), Is.GreaterThan(40), "The still inverts what the first frame leaves alone.");
    }

    // The library shows effects on the frame the preview has drawn, taken as it is rather than drawn again.
    [Test]
    public async Task An_effect_draws_on_the_previews_frame()
    {
        TestGpu.RequireAnyDevice();
        using LibraryThumbnailSubject? subject = await LibraryThumbnailSubject.FromFrameAsync(
            Ref<Bitmap>.Create(CreateFrame(960, 540, Colors.Red)), new PixelSize(1920, 1080));
        using LibraryThumbnailSheet still = (await LibraryThumbnailRenderer.RenderAsync(TestFonts.RenderServices, typeof(Invert), subject, stillOnly: true))!;
        Bgra8888 center = Read(still.Bitmap, 160, 90);

        Assert.Multiple(() =>
        {
            Assert.That(subject!.EffectPicture!.Size, Is.EqualTo(new Size(1920, 1080)), "The frame covers the project's frame.");
            Assert.That(subject.EffectArea, Is.EqualTo(new Size(1920, 1080)), "Nothing is left around it.");
            Assert.That(center.R, Is.LessThan(60), "The red frame is inverted to cyan.");
            Assert.That(center.G, Is.GreaterThan(200));
            Assert.That(center.B, Is.GreaterThan(200));
        });
    }

    // A temporal effect draws its input again at other times, so its independent sessions must open the picture too.
    [TestCase(typeof(MotionBlur))]
    [TestCase(typeof(Echo))]
    [TestCase(typeof(SteppedMotion))]
    public async Task A_temporal_effect_draws_the_picture_it_samples_again(Type effectType)
    {
        TestGpu.RequireAnyDevice();
        using LibraryThumbnailSubject? subject = await LibraryThumbnailSubject.FromFrameAsync(
            Ref<Bitmap>.Create(CreateFrame(64, 36, Colors.Blue)), new PixelSize(1920, 1080));
        using LibraryThumbnailSheet still = (await LibraryThumbnailRenderer.RenderAsync(TestFonts.RenderServices, effectType, subject, stillOnly: true))!;
        Bgra8888 center = Read(still.Bitmap, 160, 90);

        Assert.Multiple(() =>
        {
            Assert.That(center.B, Is.GreaterThan(200), "The blue frame, moving.");
            Assert.That(center.R, Is.LessThan(60), "Not the dark and red placeholder.");
        });
    }

    // A transition goes out and comes back in, so its loop has no jump: with one side, the preview's frame leaves for
    // nothing and comes back.
    [Test]
    public async Task A_transition_goes_out_and_back_in()
    {
        TestGpu.RequireAnyDevice();
        using LibraryThumbnailSubject? subject = await LibraryThumbnailSubject.FromFrameAsync(
            Ref<Bitmap>.Create(CreateFrame(64, 36, Colors.Red)), new PixelSize(1920, 1080));
        using LibraryThumbnailSheet sheet = (await LibraryThumbnailRenderer.RenderAsync(TestFonts.RenderServices, typeof(FadeTransition), subject, stillOnly: false))!;
        int hold = (int)Math.Round(LibraryThumbnailRenderer.TransitionHold.ToSeconds() * 24);
        int length = (int)Math.Round(LibraryThumbnailRenderer.TransitionLength.ToSeconds() * 24);

        Bgra8888 Center(int index)
        {
            using Bitmap frame = sheet.Bitmap.ExtractSubset(sheet.Layout.GetFrameRect(index));
            return Read(frame, 160, 90);
        }

        Assert.Multiple(() =>
        {
            Assert.That(Center(0).R, Is.GreaterThan(200), "The frame shows first.");
            Assert.That(Center(hold + length + (hold / 2)).R, Is.LessThan(100), "It has gone out to nothing.");
            Assert.That(Center(sheet.Layout.FrameCount - 1).R, Is.GreaterThan(200), "It is back in as the loop ends.");
        });
    }

    // A side alone goes out the way it comes in, played backwards. A slide moves the incoming side over a still
    // outgoing one, so going out to nothing it would leave the frame whole until it vanished.
    [Test]
    public async Task A_side_alone_goes_out_the_way_it_comes_in()
    {
        TestGpu.RequireAnyDevice();
        using LibraryThumbnailSubject? subject = await LibraryThumbnailSubject.FromFrameAsync(
            Ref<Bitmap>.Create(CreateFrame(64, 36, Colors.Red)), new PixelSize(1920, 1080));
        using LibraryThumbnailSheet sheet = (await LibraryThumbnailRenderer.RenderAsync(TestFonts.RenderServices, typeof(SlideTransition), subject, stillOnly: false))!;
        int hold = (int)Math.Round(LibraryThumbnailRenderer.TransitionHold.ToSeconds() * 24);
        int length = (int)Math.Round(LibraryThumbnailRenderer.TransitionLength.ToSeconds() * 24);

        int Covered(int index)
        {
            using Bitmap frame = sheet.Bitmap.ExtractSubset(sheet.Layout.GetFrameRect(index));
            int covered = 0;
            for (int y = 0; y < frame.Height; y++)
            {
                covered += CountRed(frame, y);
            }

            return covered;
        }

        const int Whole = 320 * 180;
        Assert.Multiple(() =>
        {
            Assert.That(Covered(0), Is.GreaterThan(Whole * 0.95), "The frame shows whole first.");
            Assert.That(Covered(hold + (length / 2)), Is.InRange(Whole / 4, Whole * 3 / 4), "Half way out, half of it has left.");
        });
    }

    // An effect picker shows effects on the object it adds to, cropped to what it draws, at the size it has in the
    // project, with room around it in the thumbnail.
    [TestCase(1920, 1080)]
    [TestCase(3840, 2160)]
    [TestCase(7680, 4320)]
    public async Task An_element_is_captured_alone_at_its_size_in_the_project(int width, int height)
    {
        TestGpu.RequireAnyDevice();
        Scene scene = CreateScene(width, height);
        AddElement(scene, CreateRect(width, height, Colors.Blue), 0, 4, 0);
        Element small = AddElement(scene, CreateRect(400, 200, Colors.Red), 0, 4, 1);

        using LibraryThumbnailSubject? subject = await LibraryThumbnailSubject.CaptureElementAsync(TestFonts.RenderServices, small, MediaTime.FromSeconds(1));
        LibraryThumbnailSubject.Picture picture = subject!.EffectPicture!;
        Bitmap captured = picture.Image;
        Bgra8888 center = Read(captured, captured.Width / 2, captured.Height / 2);
        Bgra8888 corner = Read(captured, 1, 1);

        // The room on every side is 12% of the longer side: 48 units around 400 x 200.
        Assert.Multiple(() =>
        {
            Assert.That(picture.Size.Width, Is.EqualTo(400).Within(2));
            Assert.That(picture.Size.Height, Is.EqualTo(200).Within(2));
            Assert.That(picture.Pixels.Width, Is.EqualTo(400).Within(2), "A small object is captured at the project's own density.");
            Assert.That(subject.EffectArea.Width, Is.EqualTo(496).Within(3));
            Assert.That(subject.EffectArea.Height, Is.EqualTo(296).Within(3));
            Assert.That(center.R, Is.GreaterThan(200), "The element itself, without the layer beneath.");
            Assert.That(corner.R, Is.GreaterThan(200), "Nothing is kept around what it draws.");
        });
    }

    [TestCase(1f)]
    [TestCase(0.75f)]
    public async Task A_region_render_matches_the_frame_at_a_fractional_edge(float scale)
    {
        TestGpu.RequireAnyDevice();
        Scene scene = CreateScene();
        RectShape shape = CreateRect(400, 200, Colors.Red);
        shape.AlignmentX.Value = AlignmentX.Right;
        shape.AlignmentY.Value = AlignmentY.Bottom;
        shape.Transform.Value = new TranslateTransform(40.5f, -15.25f);
        shape.FilterEffect.Value = new DropShadow
        {
            Position = { Value = new Point(-35, 45) },
            Sigma = { Value = new Size(6, 6) },
            Color = { Value = Colors.Blue },
        };
        AddElement(scene, shape, 0, 4, 0);

        await RenderThread.Dispatcher.InvokeAsync(() =>
        {
            using var renderer = LibraryThumbnailRenderer.CreateRenderer(scene, TestFonts.RenderServices, scale);
            CompositionFrame frame = renderer.Compositor.EvaluateGraphics(MediaTime.FromSeconds(1));
            var targets = new RecordingTargetFactory();
            using RenderNodeRasterization raster = LibraryThumbnailSubject.RasterizeObject(frame, scale, targets);
            using Bitmap region = ToBgra(raster.Bitmap!);
            var bounds = new PixelRect(
                (int)MathF.Round(raster.Bounds.X * scale), (int)MathF.Round(raster.Bounds.Y * scale), region.Width, region.Height);
            Assert.That(bounds.Right, Is.EqualTo(renderer.DeviceSize.Width));
            Assert.That(targets.Sizes, Does.Contain(bounds.Size));
            Assert.That(targets.Sizes, Has.All.Matches<PixelSize>(size => size.Width <= 512 && size.Height <= 512));

            renderer.Render(frame);
            using Bitmap snapshot = renderer.Snapshot();
            using Bitmap reference = ToBgra(snapshot);
            using Bitmap expectedRegion = reference.ExtractSubset(bounds);
            Assert.That(Difference(region, expectedRegion), Is.LessThanOrEqualTo(0.1));

            // Include alpha and verify the entire frame so clipping the shadow cannot pass the cropped comparison.
            int largestAlphaDifference = 0;
            for (int y = 0; y < reference.Height; y++)
            {
                ReadOnlySpan<Bgra8888> row = reference.GetRow<Bgra8888>(y);
                ReadOnlySpan<Bgra8888> cropped = y >= bounds.Y && y < bounds.Bottom ? region.GetRow<Bgra8888>(y - bounds.Y) : [];
                for (int x = 0; x < row.Length; x++)
                {
                    byte alpha = !cropped.IsEmpty && x >= bounds.X && x < bounds.Right ? cropped[x - bounds.X].A : (byte)0;
                    largestAlphaDifference = Math.Max(largestAlphaDifference, Math.Abs(row[x].A - alpha));
                }
            }

            Assert.That(largestAlphaDifference, Is.LessThanOrEqualTo(2));
        });
