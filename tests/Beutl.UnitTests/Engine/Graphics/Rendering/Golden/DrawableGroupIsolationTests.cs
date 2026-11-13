using Beutl.Composition;
using Beutl.Graphics;
using Beutl.Graphics.Effects;
using Beutl.Graphics.Rendering;
using Beutl.Graphics.Rendering.Requests;
using Beutl.Graphics.Shapes;
using Beutl.Graphics.Transformation;
using Beutl.Media;
using Beutl.UnitTests.Engine.Graphics.Backend;

namespace Beutl.UnitTests.Engine.Graphics.Rendering.Golden;

[NonParallelizable]
[TestFixture]
public sealed class DrawableGroupIsolationTests
{
    private static readonly PixelSize s_frame = new(400, 400);

    [Test]
    public void NestedHalfOpacityGroups_ApplyEachFactorOnce()
    {
        VulkanTestEnvironment.EnsureAvailable();
        VulkanTestEnvironment.InvokeOnRenderThread(() =>
        {
            var inner = new DrawableGroup();
            inner.Opacity.Value = 50;
            inner.Children.Add(CreateRectangle(400, 240, Brushes.White));
            using Drawable.Resource outer = CreateGroup(50, null, inner);
            using Bitmap bitmap = RenderScene(outer);
            Assert.That(ImageMetrics.ReadPixel(bitmap, 200, 200).Alpha, Is.EqualTo(0.25f).Within(0.003f));
        });
    }

    [Test]
    public void OverlappingChildren_GroupOpacityAppliesOnceToComposite()
    {
        VulkanTestEnvironment.EnsureAvailable();
        VulkanTestEnvironment.InvokeOnRenderThread(() =>
        {
            using Drawable.Resource group = CreateGroup(
                opacity: 50,
                effect: null,
                CreateRectangle(240, 240, Brushes.White, alignmentX: AlignmentX.Left),
                CreateRectangle(240, 240, Brushes.White, alignmentX: AlignmentX.Right));
            using Drawable.Resource control = CreateRectangle(
                    400,
                    240,
                    Brushes.White,
                    opacity: 50)
                .ToResource(CompositionContext.Default);
            using Bitmap actual = RenderScene(out RenderExecutionStatistics statistics, group);
            using Bitmap expected = RenderScene(control);

            GoldenImageHarness.AssertByteIdentical(
                expected,
                actual,
                "overlapping children at group opacity 50%",
                requireVisibleContent: true);
            Rgba left = ImageMetrics.ReadPixel(actual, 40, 200);
            Rgba overlap = ImageMetrics.ReadPixel(actual, 200, 200);
            Rgba right = ImageMetrics.ReadPixel(actual, 360, 200);
            Assert.Multiple(() =>
            {
                Assert.That(left.Alpha, Is.EqualTo(0.5f).Within(0.003f));
                Assert.That(left.Red, Is.EqualTo(left.Alpha).Within(0.003f));
                Assert.That(overlap.Alpha, Is.EqualTo(0.5f).Within(0.003f));
                Assert.That(overlap.Red, Is.EqualTo(overlap.Alpha).Within(0.003f));
                Assert.That(right.Alpha, Is.EqualTo(0.5f).Within(0.003f));
                Assert.That(right.Red, Is.EqualTo(right.Alpha).Within(0.003f));
                Assert.That(
                    statistics.ShaderRunExecutions,
                    Is.Zero,
                    "The fixture must exercise compatibility opacity through ImmediateCanvas.PushOpacity.");
            });
            TestContext.WriteLine(
                $"Group opacity path: shader runs {statistics.ShaderRunExecutions}, "
                + $"fused shader runs {statistics.FusedShaderRunExecutions}.");
        });
    }

    [Test]
    public void IdentityEffect_DoesNotChangeGroupOpacityComposition()
    {
        VulkanTestEnvironment.EnsureAvailable();
        VulkanTestEnvironment.InvokeOnRenderThread(() =>
        {
            var identity = new Brightness();
            identity.Amount.Value = 100;
            using Drawable.Resource plain = CreateGroup(
                opacity: 50,
                effect: null,
                CreateRectangle(240, 240, Brushes.White, alignmentX: AlignmentX.Left),
                CreateRectangle(240, 240, Brushes.White, alignmentX: AlignmentX.Right));
            using Drawable.Resource filtered = CreateGroup(
                opacity: 50,
                identity,
                CreateRectangle(240, 240, Brushes.White, alignmentX: AlignmentX.Left),
                CreateRectangle(240, 240, Brushes.White, alignmentX: AlignmentX.Right));
            using Bitmap expected = RenderScene(plain);
            using Bitmap actual = RenderScene(filtered);

            // Both paths carry the group opacity in float precision, so the identity effect reproduces the
            // composition exactly.
            GoldenImageHarness.AssertByteIdentical(
                expected,
                actual,
                "identity effect on an overlapping group",
                requireVisibleContent: true);
            Assert.That(
                ImageMetrics.ReadPixel(actual, 200, 200).Alpha,
                Is.EqualTo(0.5f).Within(0.003f),
                "the group opacity must be applied exactly once.");
        });
    }

    [Test]
    public void SplitEffectOnGroup_MatchesSplitEffectOnEachChild()
    {
        VulkanTestEnvironment.EnsureAvailable();
        VulkanTestEnvironment.InvokeOnRenderThread(() =>
        {
            using Drawable.Resource groupFiltered = CreateGroup(
                opacity: 100,
                CreateSplitEffect(),
                CreateRectangle(240, 240, Brushes.OrangeRed, alignmentX: AlignmentX.Left),
                CreateRectangle(240, 240, Brushes.SteelBlue, alignmentX: AlignmentX.Right));

            RectShape left = CreateRectangle(
                240,
                240,
                Brushes.OrangeRed,
                alignmentX: AlignmentX.Left);
            left.FilterEffect.Value = CreateSplitEffect();
            RectShape right = CreateRectangle(
                240,
                240,
                Brushes.SteelBlue,
                alignmentX: AlignmentX.Right);
            right.FilterEffect.Value = CreateSplitEffect();
            using Drawable.Resource childrenFiltered = CreateGroup(
                opacity: 100,
                effect: null,
                left,
                right);

            using Bitmap actual = RenderScene(groupFiltered);
            using Bitmap expected = RenderScene(childrenFiltered);

            GoldenImageHarness.AssertByteIdentical(
                expected,
                actual,
                "a group SplitEffect and an equivalent SplitEffect on each child",
                requireVisibleContent: true);
        });
    }

    [Test]
    public void BlurOnGroupWithHairlineChild_ProducesOnlyFiniteChannels()
    {
        VulkanTestEnvironment.EnsureAvailable();
        VulkanTestEnvironment.InvokeOnRenderThread(() =>
        {
            var blur = new Blur();
            blur.Sigma.Value = new Size(6, 6);
            using Drawable.Resource group = CreateGroup(
                opacity: 100,
                blur,
                CreateRectangle(200, 1, Brushes.Magenta),
                CreateRectangle(40, 40, Brushes.SteelBlue));

            using Bitmap actual = RenderScene(0.5f, group);

            Assert.Multiple(() =>
            {
                Assert.That(
                    ImageMetrics.FirstNonFinite(("blurred group hairline", actual)),
                    Is.Null,
                    "A per-child filter layer must not sample outside the hairline child it replays.");
                Assert.That(
                    ImageMetrics.HasFiniteVisibleContent(actual),
                    Is.True,
                    "The fixture must render visible content.");
            });
        });
    }

    [Test]
    public void EffectChainOnGroupWithOffFrameChild_ProducesOnlyFiniteChannels()
    {
        VulkanTestEnvironment.EnsureAvailable();
        VulkanTestEnvironment.InvokeOnRenderThread(() =>
        {
            RectShape offFrame = CreateRectangle(160, 120, Brushes.OrangeRed);
            offFrame.Transform.Value = new TranslateTransform(-180, -120);

            var blur = new Blur();
            blur.Sigma.Value = new Size(10, 10);
            var shadow = new DropShadow();
            shadow.Position.Value = new Point(10, 10);
            shadow.Sigma.Value = new Size(20, 20);
            shadow.Color.Value = Colors.Black;
            var chain = new FilterEffectGroup();
            chain.Children.Add(blur);
            chain.Children.Add(shadow);

            using Drawable.Resource group = CreateGroup(
                opacity: 100,
                chain,
                CreateRectangle(120, 80, Brushes.SteelBlue),
                offFrame);

            using Bitmap actual = RenderScene(0.5f, group);

            Assert.Multiple(() =>
            {
                Assert.That(
                    ImageMetrics.FirstNonFinite(("filtered group with off-frame child", actual)),
                    Is.Null,
                    "Each effect layer must stay within the off-frame child content it replays.");
                Assert.That(
                    ImageMetrics.HasFiniteVisibleContent(actual),
                    Is.True,
                    "The fixture must render visible content.");
            });
        });
    }

    [TestCase(100f)]
    [TestCase(99f)]
    public void MultiplyChild_CompositesAgainstIsolatedGroupContent(float opacity)
    {
        VulkanTestEnvironment.EnsureAvailable();
        VulkanTestEnvironment.InvokeOnRenderThread(() =>
        {
            using Drawable.Resource backdrop = CreateRectangle(400, 400, Brushes.Cyan)
                .ToResource(CompositionContext.Default);
            using Drawable.Resource multiplyGroup = CreateGroup(
                opacity,
                effect: null,
                CreateRectangle(240, 240, Brushes.Magenta, blendMode: BlendMode.Multiply));
            using Drawable.Resource sourceOverBackdrop = CreateRectangle(400, 400, Brushes.Cyan)
                .ToResource(CompositionContext.Default);
            using Drawable.Resource sourceOverGroup = CreateGroup(
                opacity,
                effect: null,
                CreateRectangle(240, 240, Brushes.Magenta));
            using Bitmap actual = RenderScene(backdrop, multiplyGroup);
            using Bitmap expected = RenderScene(sourceOverBackdrop, sourceOverGroup);

            GoldenImageHarness.AssertByteIdentical(
                expected,
                actual,
                $"Multiply child against an isolated group at opacity {opacity}%",
                requireVisibleContent: true);
            Assert.That(
                ImageMetrics.ReadPixel(actual, 20, 20),
                Is.EqualTo(ImageMetrics.ReadPixel(expected, 20, 20)),
                "Pixels outside the group content must remain backdrop-only.");
        });
    }

    [Test]
    public void HalfAlphaDstIn_MasksTheGroupComposite()
    {
        VulkanTestEnvironment.EnsureAvailable();
        VulkanTestEnvironment.InvokeOnRenderThread(() =>
        {
            var halfWhite = new SolidColorBrush(new Color(128, 255, 255, 255));
            using Drawable.Resource group = CreateGroup(
                opacity: 100,
                effect: null,
                CreateRectangle(240, 240, Brushes.White),
                CreateRectangle(240, 240, halfWhite, blendMode: BlendMode.DstIn));
            using Bitmap actual = RenderScene(group);

            Rgba center = ImageMetrics.ReadPixel(actual, 200, 200);
            Assert.Multiple(() =>
            {
                Assert.That(center.Alpha, Is.EqualTo(128f / 255f).Within(0.002f));
                Assert.That(center.Red, Is.EqualTo(center.Alpha).Within(0.002f));
                Assert.That(ImageMetrics.ReadPixel(actual, 20, 20).Alpha, Is.Zero);
            });
        });
    }

    [Test]
    public void HalfOpacityGradientDstIn_MasksTheGroupCompositeAtHalfStrength()
    {
        VulkanTestEnvironment.EnsureAvailable();
        VulkanTestEnvironment.InvokeOnRenderThread(() =>
        {
            var gradient = new LinearGradientBrush();
            gradient.Opacity.Value = 50;
            gradient.GradientStops.Add(new GradientStop(Colors.White, 0));
            gradient.GradientStops.Add(new GradientStop(Colors.White, 1));
            using Drawable.Resource group = CreateGroup(
                opacity: 100,
                effect: null,
                CreateRectangle(240, 240, Brushes.White),
                CreateRectangle(240, 240, gradient, blendMode: BlendMode.DstIn));
            using Bitmap actual = RenderScene(group);

            Rgba center = ImageMetrics.ReadPixel(actual, 200, 200);
            Assert.Multiple(() =>
            {
                Assert.That(center.Alpha, Is.EqualTo(0.5f).Within(0.003f));
                Assert.That(center.Red, Is.EqualTo(center.Alpha).Within(0.003f));
            });
        });
    }

    [TestCase(BlendMode.DstIn, 0f, 120f)]
    [TestCase(BlendMode.DstIn, 120f, 0f)]
    [TestCase(BlendMode.DstOut, 0f, 120f)]
    [TestCase(BlendMode.DstOut, 120f, 0f)]
    public void FractionalZeroAreaDestructiveRectangle_HasNoEffect(
        BlendMode blendMode,
        float width,
        float height)
    {
        VulkanTestEnvironment.EnsureAvailable();
        VulkanTestEnvironment.InvokeOnRenderThread(() =>
        {
            var geometry = new RectGeometry
            {
                Width = { Value = width },
                Height = { Value = height },
            };
            using Geometry.Resource geometryResource = geometry.ToResource(CompositionContext.Default);
            var nonEmptyGeometry = new RectGeometry
            {
                Width = { Value = 4 },
                Height = { Value = 4 },
            };
            using Geometry.Resource nonEmptyGeometryResource =
                nonEmptyGeometry.ToResource(CompositionContext.Default);

            Bitmap Render(bool includeZeroAreaRectangle)
            {
                using RenderTarget target = RenderTarget.Create(32, 32)
                                            ?? throw new InvalidOperationException(
                                                "RenderTarget.Create returned null.");
                using var canvas = new ImmediateCanvas(target, RenderIntent.Preview);
                canvas.Clear(Colors.White);
                using PushedState blend = blendMode == BlendMode.DstOut
                    ? canvas.PushDirectBlendMode(blendMode)
                    : canvas.PushBlendMode(blendMode);

                if (blendMode == BlendMode.DstIn)
                {
                    using (canvas.PushTransform(Matrix.CreateTranslation(2, 2)))
                    {
                        canvas.DrawGeometry(
                            nonEmptyGeometryResource,
                            Brushes.Resource.White,
                            pen: null);
                    }
                }

                if (includeZeroAreaRectangle)
                {
                    using (canvas.PushTransform(Matrix.CreateTranslation(16.5f, 8.5f)))
                    {
                        canvas.DrawGeometry(geometryResource, Brushes.Resource.White, pen: null);
                    }
                }

                return target.Snapshot();
            }

            using Bitmap expected = Render(includeZeroAreaRectangle: false);
            using Bitmap actual = Render(includeZeroAreaRectangle: true);

            GoldenImageHarness.AssertByteIdentical(
                expected,
                actual,
                $"fractional {width}x{height} {blendMode} rectangle",
                requireVisibleContent: true);
        });
    }

    [Test]
    public void WindowDstIn_RemovesGroupContentOutsideTheWindow()
    {
        VulkanTestEnvironment.EnsureAvailable();
        VulkanTestEnvironment.InvokeOnRenderThread(() =>
        {
            using Drawable.Resource group = CreateGroup(
                opacity: 100,
                effect: null,
                CreateRectangle(320, 320, Brushes.White),
                CreateRectangle(160, 160, Brushes.White, blendMode: BlendMode.DstIn));
            using Bitmap isolated = RenderScene(group);

            using Drawable.Resource backdrop = CreateRectangle(400, 400, Brushes.Blue)
                .ToResource(CompositionContext.Default);
            using Drawable.Resource groupOverBackdrop = CreateGroup(
                opacity: 100,
                effect: null,
                CreateRectangle(320, 320, Brushes.White),
                CreateRectangle(160, 160, Brushes.White, blendMode: BlendMode.DstIn));
            using Bitmap composited = RenderScene(backdrop, groupOverBackdrop);

            Assert.Multiple(() =>
            {
                Assert.That(ImageMetrics.ReadPixel(isolated, 200, 200).Alpha, Is.EqualTo(1).Within(0.001f));
                Assert.That(
                    ImageMetrics.ReadPixel(isolated, 80, 200).Alpha,
                    Is.Zero,
                    "Content outside the DstIn window must be removed across the group scope.");
                Assert.That(
                    ImageMetrics.ReadPixel(composited, 20, 20),
                    Is.EqualTo(ImageMetrics.ReadPixel(composited, 80, 200)),
                    "Removing group content must reveal, not modify, the outer backdrop.");
            });
        });
    }

    [Test]
    public void FractionalDstInCorners_IdentityEffectPreservesTwoDimensionalCoverage()
    {
        VulkanTestEnvironment.EnsureAvailable();
        VulkanTestEnvironment.InvokeOnRenderThread(() =>
        {
            using Drawable.Resource plain = CreateTranslatedMaskGroup(effect: null);
            var identity = new Brightness();
            identity.Amount.Value = 100;
            using Drawable.Resource filtered = CreateTranslatedMaskGroup(identity);

            using Bitmap expected = RenderScene(plain);
            using Bitmap actual = RenderScene(filtered);

            Assert.Multiple(() =>
            {
                GoldenImageHarness.AssertByteIdentical(
                    expected,
                    actual,
                    "fractionally translated DstIn mask with an identity group effect",
                    requireVisibleContent: true);
                Assert.That(
                    ImageMetrics.ReadPixel(expected, 150, 150).Alpha,
                    Is.EqualTo(0.75f * 0.75f).Within(0.003f),
                    "A corner pixel must contain the product of the horizontal and vertical mask coverage.");
                Assert.That(
                    ImageMetrics.ReadPixel(actual, 150, 150).Alpha,
                    Is.EqualTo(0.75f * 0.75f).Within(0.003f),
                    "The effect path must preserve two-dimensional mask coverage.");
            });
        });
    }

    [Test]
    public void FractionalDstOutEdges_IdentityEffectDoesNotChangeCoverage()
    {
        VulkanTestEnvironment.EnsureAvailable();
        VulkanTestEnvironment.InvokeOnRenderThread(() =>
        {
            using Drawable.Resource plain = CreateTranslatedDstOutGroup(effect: null);
            var identity = new Brightness();
            identity.Amount.Value = 100;
            using Drawable.Resource filtered = CreateTranslatedDstOutGroup(identity);

            using Bitmap expected = RenderScene(plain);
            using Bitmap actual = RenderScene(filtered);

            Assert.Multiple(() =>
            {
                GoldenImageHarness.AssertByteIdentical(
                    expected,
                    actual,
                    "fractionally translated DstOut mask with and without an identity group effect",
                    requireVisibleContent: true);
