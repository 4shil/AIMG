using System.Text.Json.Nodes;
using Beutl.Engine.Expressions;
using Beutl.Graphics;
using Beutl.Graphics.Effects;
using Beutl.Graphics.Rendering;
using Beutl.Graphics.Shapes;
using Beutl.Graphics.Transformation;
using Beutl.Graphics.Transitions;
using Beutl.Media;
using Beutl.Media.Pixel;
using Beutl.ProjectSystem;
using Beutl.Serialization;
using Beutl.UnitTests.Engine.Graphics.Backend;
using Beutl.UnitTests.TestInfrastructure;

namespace Beutl.UnitTests.Graphics;

[TestFixture]
[NonParallelizable]
public partial class TransitionRenderTests
{
    private const int Width = 64;
    private const int Height = 32;

    private static readonly Color s_red = Color.FromArgb(255, 255, 0, 0);
    private static readonly Color s_blue = Color.FromArgb(255, 0, 0, 255);

    // Two opaque clips summed with weights that add up to one stay opaque: nothing beneath the layer may
    // show through the middle of a cross dissolve.
    [Test]
    public void CrossDissolve_KeepsTwoOpaqueClipsOpaque()
    {
        Bgra8888 pixel = RenderCenter(new CrossDissolveTransition(), progress: 0.5);

        Assert.Multiple(() =>
        {
            Assert.That(pixel.A, Is.EqualTo(255));
            Assert.That(pixel.R, Is.InRange(100, 230));
            Assert.That(pixel.B, Is.InRange(100, 230));
            Assert.That(pixel.G, Is.LessThan(8));
        });
    }

    [TestCase(0.1, true)]
    [TestCase(0.9, false)]
    public void CrossDissolve_LeansTowardTheNearerClip(double progress, bool redWins)
    {
        Bgra8888 pixel = RenderCenter(new CrossDissolveTransition(), progress);

        Assert.That(pixel.R > pixel.B, Is.EqualTo(redWins));
    }

    [Test]
    public void Fade_PassesThroughTransparentAtTheMidpoint()
    {
        var fade = new FadeTransition();

        Bgra8888 middle = RenderCenter(fade, progress: 0.5);
        Bgra8888 early = RenderCenter(fade, progress: 0.25);
        Bgra8888 late = RenderCenter(fade, progress: 0.75);

        Assert.Multiple(() =>
        {
            Assert.That(middle.A, Is.LessThan(4));
            Assert.That(early.A, Is.InRange(100, 160));
            Assert.That(early.R, Is.GreaterThan(240), "the first half fades the outgoing clip");
            Assert.That(late.A, Is.InRange(100, 160));
            Assert.That(late.B, Is.GreaterThan(240), "the second half fades the incoming clip");
        });
    }

    [Test]
    public void AnEnterWithNothingBefore_FadesTheElementIn()
    {
        using Bitmap bitmap = Render(new CrossDissolveTransition(), progress: 0.5, withOutgoing: false);
        Bgra8888 pixel = bitmap.GetRow<Bgra8888>(Height / 2)[Width / 2];

        Assert.Multiple(() =>
        {
            Assert.That(pixel.A, Is.InRange(100, 160));
            Assert.That(pixel.B, Is.GreaterThan(240), "unpremultiplied, the faded clip keeps its own colour");
            Assert.That(pixel.R, Is.LessThan(8));
        });
    }

    // Halfway through, the incoming clip fills the half of the frame it enters from and the outgoing clip
    // the half it leaves through, with nothing showing through the seam.
    [Test]
    public void ADirectionalTransition_BringsTheIncomingClipInFromBehind(
        [Values(typeof(WipeTransition), typeof(PushTransition), typeof(SlideTransition))] Type type,
        [Values] ClipTransitionDirection direction)
    {
        ClipTransition transition = CreateDirectional(type, direction);
        using Bitmap bitmap = Render(transition, progress: 0.5);
        (int X, int Y) behind = direction switch
        {
            ClipTransitionDirection.LeftToRight => (4, Height / 2),
            ClipTransitionDirection.RightToLeft => (Width - 5, Height / 2),
            ClipTransitionDirection.TopToBottom => (Width / 2, 3),
            _ => (Width / 2, Height - 4),
        };
        (int X, int Y) ahead = (Width - 1 - behind.X, Height - 1 - behind.Y);
        Bgra8888 behindPixel = bitmap.GetRow<Bgra8888>(behind.Y)[behind.X];
        Bgra8888 aheadPixel = bitmap.GetRow<Bgra8888>(ahead.Y)[ahead.X];

        Assert.Multiple(() =>
        {
            Assert.That(IsBlue(behindPixel), Is.True, $"behind the edge {behindPixel}");
            Assert.That(IsRed(aheadPixel), Is.True, $"ahead of the edge {aheadPixel}");
            Assert.That(bitmap.GetRow<Bgra8888>(Height / 2)[Width / 2].A, Is.EqualTo(255), "the edge must not let the background through");
        });
    }

    [TestCase(0xFF00FF00u)]
    [TestCase(0xFFFFFFFFu)]
    public void Dip_ReachesItsColourAtTheMidpoint(uint argb)
    {
        Color color = Color.FromUInt32(argb);
        var dip = new DipToColorTransition { Color = { Value = color } };

        Bgra8888 middle = RenderCenter(dip, progress: 0.5);
        Bgra8888 early = RenderCenter(dip, progress: 0.2);
        Bgra8888 late = RenderCenter(dip, progress: 0.8);

        Assert.Multiple(() =>
        {
            Assert.That((middle.R, middle.G, middle.B, middle.A), Is.EqualTo((color.R, color.G, color.B, color.A)));
            Assert.That(early.A, Is.EqualTo(255));
            Assert.That(early.R, Is.GreaterThan(early.B), "the first half fades the outgoing clip");
            Assert.That(late.A, Is.EqualTo(255));
            Assert.That(late.B, Is.GreaterThan(late.R), "the second half fades the incoming clip in");
        });
    }

    [Test]
    public void SavedDipToWhiteTransition_MigratesToDipToColorAndRendersWhite()
    {
        using var directory = new TemporaryDirectory();
        Directory.CreateDirectory(directory.Path);
        var uri = new Uri(Path.Combine(directory.Path, "incoming.belm"));
        (Scene scene, _) = CreateScene(new DipToColorTransition(), withOutgoing: true);
        CoreSerializer.StoreToUri(scene.Children[1], uri);
        JsonObject savedElement = JsonNode.Parse(File.ReadAllText(uri.LocalPath))!.AsObject();
        JsonObject savedTransition = savedElement[nameof(Element.EnterTransition)]!.AsObject();
        savedTransition["$type"] = "[Beutl.Engine]Beutl.Graphics.Transitions:DipToWhiteTransition";
        savedTransition.Remove(nameof(DipToColorTransition.Color));
        File.WriteAllText(uri.LocalPath, CoreSerializer.ConvertToJsonString(savedElement));

        Element restored = CoreSerializer.RestoreFromUri<Element>(uri);
        Assert.That(restored.EnterTransition.Value, Is.TypeOf<DipToColorTransition>());
        var migrated = (DipToColorTransition)restored.EnterTransition.Value!;
        Assert.That(migrated.Color.Value, Is.EqualTo(Colors.White));
        scene.Children[1] = restored;

        VulkanTestEnvironment.EnsureAvailable();
        using Bitmap bitmap = VulkanTestEnvironment.InvokeOnRenderThread(() => RenderScene(scene, progress: 0.5));
        Bgra8888 pixel = bitmap.GetRow<Bgra8888>(Height / 2)[Width / 2];
        Assert.That((pixel.R, pixel.G, pixel.B, pixel.A), Is.EqualTo((255, 255, 255, 255)));
    }

    [TestCase(null)]
    [TestCase("Colors.White")]
    public void SavedDipToColorWithDefaultValue_StillLoadsBlack(string? expression)
    {
        var dip = new DipToColorTransition();
        if (expression != null)
        {
            dip.Color.Expression = Expression.Create<Color>(expression);
        }

        JsonObject saved = CoreSerializer.SerializeToJsonObject(dip);
        Assert.That(saved.ContainsKey(nameof(DipToColorTransition.Color)), Is.True);

        var restored = (DipToColorTransition)CoreSerializer.DeserializeFromJsonObject(saved, typeof(DipToColorTransition));
        Assert.Multiple(() =>
        {
            Assert.That(restored.Color.Value, Is.EqualTo(Colors.Black));
            Assert.That(restored.Color.Expression?.ExpressionString, Is.EqualTo(expression));
        });
    }

    // An adjustment element draws the picture beneath it through its effects. Fading it in must blend the
    // adjusted picture with the plain one, not drop the adjustment or the picture beneath.
    [Test]
    public void AnAdjustmentElement_FadesItsEffectIn()
    {
        VulkanTestEnvironment.EnsureAvailable();
        Bgra8888 Render(double progress) => VulkanTestEnvironment.InvokeOnRenderThread(() =>
        {
            var scene = new Scene(Width, Height, string.Empty);
            var background = new Element { Start = { Value = MediaTime.Zero }, Length = { Value = MediaTime.FromSeconds(3) }, ZIndex = { Value = 0 } };
            background.Objects.Add(CreateRect(s_red));
            scene.Children.Add(background);

            var backdrop = new SourceBackdrop { Clear = { Value = true } };
            backdrop.FilterEffect.Value = new Invert();
            var adjustment = new Element { Start = { Value = MediaTime.FromSeconds(1) }, Length = { Value = MediaTime.FromSeconds(2) }, ZIndex = { Value = 1 } };
            adjustment.Objects.Add(backdrop);
            adjustment.EnterTransition.Value = new CrossDissolveTransition { Duration = { Value = MediaTime.FromSeconds(1) } };
            scene.Children.Add(adjustment);

            using var renderer = new SceneRenderer(scene, TestFonts.RenderServices, RenderIntent.Delivery);
            renderer.Render(renderer.Compositor.EvaluateGraphics(TimeAt(progress)));
            using Bitmap snapshot = renderer.Snapshot();
            using Bitmap srgb = snapshot.Convert(BitmapColorType.Bgra8888, BitmapAlphaType.Unpremul, BitmapColorSpace.Srgb);
            return srgb.GetRow<Bgra8888>(Height / 2)[Width / 2];
        });

        Bgra8888 middle = Render(0.5);
        Bgra8888 done = Render(1);

        Assert.Multiple(() =>
        {
            Assert.That(new int[] { done.R, done.G, done.B }, Is.EqualTo(new[] { 0, 255, 255 }).Within(1), "past the transition the picture is fully inverted");
            Assert.That(middle.A, Is.EqualTo(255));
            Assert.That(middle.R, Is.InRange(100, 230), "half the plain picture");
            Assert.That(middle.G, Is.InRange(100, 230), "half the inverted picture");
        });
    }

    // The adjustment clip processes the red layer beneath the boundary, so halfway through it shows cyan at half
    // weight over no red at all. Processing the blue it is blending with as well would bring red back.
    [Test]
    public void AnAdjustmentElement_ProcessesTheLayersBeneathAndNotTheOutgoingClip()
    {
        VulkanTestEnvironment.EnsureAvailable();
        Bgra8888 Render(double progress) => VulkanTestEnvironment.InvokeOnRenderThread(() =>
        {
            var scene = new Scene(Width, Height, string.Empty);
            var background = new Element { Start = { Value = MediaTime.Zero }, Length = { Value = MediaTime.FromSeconds(4) } };
            background.Objects.Add(CreateRect(s_red));
            scene.Children.Add(background);

            var outgoing = new Element
            {
                Start = { Value = MediaTime.Zero },
                Length = { Value = MediaTime.FromSeconds(1) },
                ZIndex = { Value = 1 }
            };
            outgoing.Objects.Add(CreateRect(s_blue));
            scene.Children.Add(outgoing);

            var backdrop = new SourceBackdrop { Clear = { Value = true } };
            backdrop.FilterEffect.Value = new Invert();
            var adjustment = new Element
            {
                Start = { Value = MediaTime.FromSeconds(1) },
                Length = { Value = MediaTime.FromSeconds(2) },
                ZIndex = { Value = 1 }
            };
            adjustment.Objects.Add(backdrop);
            adjustment.EnterTransition.Value = new CrossDissolveTransition { Duration = { Value = MediaTime.FromSeconds(1) } };
            scene.Children.Add(adjustment);

            using var renderer = new SceneRenderer(scene, TestFonts.RenderServices, RenderIntent.Delivery);
            renderer.Render(renderer.Compositor.EvaluateGraphics(TimeAt(progress)));
            using Bitmap snapshot = renderer.Snapshot();
            using Bitmap srgb = snapshot.Convert(BitmapColorType.Bgra8888, BitmapAlphaType.Unpremul, BitmapColorSpace.Srgb);
            return srgb.GetRow<Bgra8888>(Height / 2)[Width / 2];
        });

        Bgra8888 middle = Render(0.5);
        Bgra8888 done = Render(1);

        Assert.Multiple(() =>
        {
            Assert.That(new int[] { done.R, done.G, done.B }, Is.EqualTo(new[] { 0, 255, 255 }).Within(1), "past the transition the red is inverted");
            Assert.That(middle.R, Is.LessThan(8), "neither side has any red");
            Assert.That(middle.G, Is.InRange(170, 205), "half the cyan, in linear light");
            Assert.That(middle.B, Is.GreaterThan(250), "both sides are full blue");
        });
    }

    // Red until the cut and blue from it, with the transition from 1.5 to 2.5 seconds: a quarter of the way
    // through, the outgoing side inverts the red it takes and the incoming side the blue it holds from the
    // cut, so a quarter of yellow joins three quarters of cyan.
    [Test]
    public void ACrossDissolveBetweenBackdrops_BlendsTheShotEachSideTakes()
    {
        Bgra8888 pixel = RenderBackdropSceneChange(() => new CrossDissolveTransition(), 1.75);

        Assert.Multiple(() =>
        {
            Assert.That(pixel.A, Is.EqualTo(255));
            Assert.That(pixel.G, Is.GreaterThan(250));
            Assert.That(pixel.R, Is.InRange(100, 170), "a quarter of the yellow the incoming side holds");
            Assert.That(pixel.B, Is.InRange(200, 240), "three quarters of the cyan the outgoing side takes");
        });
    }

    // A fade between backdrops passes through nothing: the layers beneath them are drawn only through the
    // transition, so nothing shows at the midpoint.
    [TestCase(1.75, 128, true)]
    [TestCase(2.0, 0, false)]
    [TestCase(2.25, 128, false)]
    public void AFadeBetweenBackdrops_PassesThroughNothing(double seconds, int alpha, bool outgoing)
    {
        Bgra8888 pixel = RenderBackdropSceneChange(() => new FadeTransition(), seconds);

        Assert.Multiple(() =>
        {
            Assert.That(pixel.A, Is.InRange(Math.Max(alpha - 28, 0), alpha + 28));
            if (alpha > 0)
            {
                Assert.That(pixel.G, Is.GreaterThan(240));
                Assert.That(outgoing ? pixel.B : pixel.R, Is.GreaterThan(240), "the inverted shot of the side that shows");
                Assert.That(outgoing ? pixel.R : pixel.B, Is.LessThan(16));
            }
        });
    }

    // Over one shot that runs on across the cut, both sides take the same picture, so the dissolve looks as
    // it did before backdrops took the layers beneath them.
    [Test]
    public void ACrossDissolveBetweenBackdropsOverOneShot_KeepsThePicture()
    {
        Bgra8888 pixel = RenderBackdropSceneChange(() => new CrossDissolveTransition(), 2.0, continuous: true);

        Assert.That((pixel.A, pixel.R < 16, pixel.G > 240, pixel.B > 240), Is.EqualTo((255, true, true, true)));
    }

    [Test]
    public void HitTest_InsideASceneChangeSelectsTheIncomingBackdrop()
    {
        VulkanTestEnvironment.EnsureAvailable();
        VulkanTestEnvironment.InvokeOnRenderThread(() =>
        {
            (Scene scene, SourceBackdrop incoming) = CreateBackdropSceneChange(() => new CrossDissolveTransition(), continuous: false);
            using var renderer = new SceneRenderer(scene, TestFonts.RenderServices, RenderIntent.Preview);
            var frame = renderer.Compositor.EvaluateGraphics(MediaTime.FromSeconds(1.75));
            renderer.Render(frame);

            Assert.That(renderer.HitTest(frame, new Point(Width / 2f, Height / 2f)), Is.SameAs(incoming));
        });
    }

    [Test]
    public void HitTest_InsideATransitionSelectsTheIncomingClip()
    {
        VulkanTestEnvironment.EnsureAvailable();
        VulkanTestEnvironment.InvokeOnRenderThread(() =>
        {
            (Scene scene, RectShape incoming) = CreateScene(new CrossDissolveTransition(), withOutgoing: true);
            using var renderer = new SceneRenderer(scene, TestFonts.RenderServices, RenderIntent.Preview);
            var frame = renderer.Compositor.EvaluateGraphics(TimeAt(0.5));
            renderer.Render(frame);

            Drawable? hit = renderer.HitTest(frame, new Point(Width / 2f, Height / 2f));

            Assert.That(hit, Is.SameAs(incoming));
        });
    }

    // The outgoing clip covers only the left half of the frame, so where it shows says whether it moved.
    [Test]
    public void Push_MovesTheOutgoingClipOutAheadOfTheIncomingOne()
    {
        using Bitmap bitmap = Render(new PushTransition(), progress: 0.5, outgoing: CreateLeftHalf(s_red));

        Assert.Multiple(() =>
        {
            Assert.That(IsBlue(Pixel(bitmap, 4, Height / 2)), Is.True, "the incoming clip fills the left half");
            Assert.That(IsRed(Pixel(bitmap, (Width * 3) / 4, Height / 2)), Is.True, "the outgoing clip has moved into the right half");
        });
    }

    [Test]
    public void Slide_MovesOnlyTheIncomingClip()
    {
        using Bitmap bitmap = Render(new SlideTransition(), progress: 0.5, outgoing: CreateLeftHalf(s_red));

        Assert.Multiple(() =>
        {
            Assert.That(IsBlue(Pixel(bitmap, 4, Height / 2)), Is.True, "the incoming clip covers the left half");
            Assert.That(Pixel(bitmap, (Width * 3) / 4, Height / 2).A, Is.LessThan(4), "the outgoing clip stays in the left half");
        });
    }

    // A small square in the middle of the outgoing clip grows as the clip zooms in.
    [Test]
    public void Zoom_MagnifiesTheOutgoingClipAboutTheCentre()
    {
        static RectShape Square()
        {
            RectShape square = CreateRect(s_red);
            square.Width.Value = 16;
            square.Height.Value = 16;
            return square;
        }

        using Bitmap zoomed = Render(new ZoomTransition(), progress: 0.5, outgoing: Square());
        using Bitmap dissolved = Render(new CrossDissolveTransition(), progress: 0.5, outgoing: Square());

        Assert.Multiple(() =>
        {
            Assert.That(Pixel(zoomed, (Width / 2) - 10, Height / 2).R, Is.GreaterThan(100), "the square reaches past its own edge");
            Assert.That(Pixel(dissolved, (Width / 2) - 10, Height / 2).R, Is.LessThan(8), "without the zoom it does not");
            Assert.That(Pixel(zoomed, Width / 2, Height / 2).A, Is.EqualTo(255));
        });
    }

    [Test]
    public void Iris_OpensOrClosesAroundTheCentre([Values] IrisTransitionDirection direction, [Values] bool withOutgoing)
    {
        using Bitmap bitmap = Render(new IrisTransition { Direction = { Value = direction } }, progress: 0.5, withOutgoing: withOutgoing);
        bool opening = direction == IrisTransitionDirection.In;
        Bgra8888 inside = Pixel(bitmap, Width / 2, Height / 2);
        Bgra8888 outside = Pixel(bitmap, 1, 1);

        Assert.Multiple(() =>
        {
            Assert.That(IsBlue(opening ? inside : outside), Is.True, "the revealed side");
            Assert.That(IsBlue(Pixel(bitmap, (Width / 2) + 10, Height / 2)), Is.EqualTo(opening), "inside the circle");
            Assert.That(IsBlue(Pixel(bitmap, (Width / 2) + 25, Height / 2)), Is.EqualTo(!opening), "outside the circle");
            Bgra8888 covered = opening ? outside : inside;
            Assert.That(withOutgoing ? IsRed(covered) : covered.A == 0, Is.True, "the outgoing side or empty background");
        });
    }

    [Test]
    public void Iris_PreservesBothEndpoints([Values] IrisTransitionDirection direction)
    {
        var transition = new IrisTransition { Direction = { Value = direction } };
        using Bitmap first = Render(transition, progress: 0);
        using Bitmap last = Render(transition, progress: 1);
        Assert.That(ReadPixels(first).All(IsRed), Is.True);
        Assert.That(ReadPixels(last).All(IsBlue), Is.True, "including corners");
    }

