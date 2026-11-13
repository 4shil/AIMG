using Beutl.Composition;
using Beutl.Graphics;
using Beutl.Graphics.Effects;
using Beutl.Graphics.Shapes;
using Beutl.Graphics.Transformation;
using Beutl.Media;
using Beutl.UnitTests.Engine.Graphics.Backend;
using static Beutl.UnitTests.Engine.Graphics.Rendering.Golden.GoldenImageHarness;

namespace Beutl.UnitTests.Engine.Graphics.Rendering.Golden;

// Every Custom effect with an absolute-length parameter must scale it by w, keeping logical appearance
// across supersample scales. SSIM(1:1, 2x-delivered) > 0.95 = scale-correct.
[NonParallelizable]
[TestFixture]
public class EffectScaleParityTests
{
    private static readonly PixelSize Frame = new(200, 200);
    private const double EffectNonVacuityTolerance = 0.02;

    public static IEnumerable<TestCaseData> Effects()
    {
        yield return new TestCaseData("InnerShadow", (Func<FilterEffect>)(() =>
        {
            var e = new InnerShadow();
            e.Position.Value = new Point(6, 6);
            e.Sigma.Value = new Size(6, 6);
            e.Color.Value = Colors.Black;
            return e;
        }));
        yield return new TestCaseData("ColorShift", (Func<FilterEffect>)(() =>
        {
            var e = new ColorShift();
            e.RedOffset.Value = new PixelPoint(18, 6);
            e.BlueOffset.Value = new PixelPoint(-18, -6);
            return e;
        }));
        yield return new TestCaseData("LensChromaticAberration",
            (Func<FilterEffect>)(() => MakeLensChromaticAberration(repeatEdgePixels: false)));
        yield return new TestCaseData("LensChromaticAberration-RepeatEdgePixels",
            (Func<FilterEffect>)(() => MakeLensChromaticAberration(repeatEdgePixels: true)));
        yield return new TestCaseData("SplitEffect", (Func<FilterEffect>)(() =>
        {
            var e = new SplitEffect();
            e.HorizontalDivisions.Value = 3;
            e.VerticalDivisions.Value = 3;
            e.HorizontalSpacing.Value = 12;
            e.VerticalSpacing.Value = 12;
            return e;
        }));
        yield return new TestCaseData("FlatShadow", (Func<FilterEffect>)(() =>
        {
            var e = new FlatShadow();
            e.Angle.Value = 0;
            e.Length.Value = 40;
            e.Brush.Value = Brushes.Red;
            return e;
        }));
        yield return new TestCaseData("Clipping", (Func<FilterEffect>)(() =>
        {
            var e = new Clipping();
            e.Left.Value = 24;
            e.Top.Value = 24;
            e.Right.Value = 24;
            e.Bottom.Value = 24;
            return e;
        }));
        yield return new TestCaseData("Clipping-AutoCenter", (Func<FilterEffect>)(() =>
        {
            var e = new Clipping();
            e.Left.Value = 20;
            e.Top.Value = 20;
            e.Right.Value = 20;
            e.Bottom.Value = 20;
            e.AutoCenter.Value = true;
            return e;
        }));
        foreach (float width in new[] { 0f, 36.5f, -36.5f })
        {
            yield return new TestCaseData($"DiagonalClipping-Width{width}",
                (Func<FilterEffect>)(() => MakeDiagonalClipping(width)));
        }
        foreach (PolarCoordinatesDirection direction in Enum.GetValues<PolarCoordinatesDirection>())
        {
            yield return new TestCaseData($"PolarCoordinates-{direction}",
                (Func<FilterEffect>)(() => MakePolarCoordinates(direction)));
            yield return new TestCaseData($"PolarCoordinates-{direction}-AbsoluteCenter",
                (Func<FilterEffect>)(() => MakePolarCoordinatesAbsoluteCenter(direction)));
        }
        yield return new TestCaseData("Vignette-Darken", (Func<FilterEffect>)(() => MakeVignette(100f, -70f)));
        yield return new TestCaseData("Vignette-Lighten", (Func<FilterEffect>)(() => MakeVignette(-100f, 100f)));
        yield return new TestCaseData("StrokeEffect", (Func<FilterEffect>)(() =>
        {
            var pen = new Pen();
            pen.Thickness.Value = 14;
            pen.Brush.Value = Brushes.Red;
            var e = new StrokeEffect();
            e.Pen.Value = pen;
            return e;
        }));
        yield return new TestCaseData("PathFollow", (Func<FilterEffect>)(() =>
        {
            var e = new PathFollowEffect();
            e.Geometry.Value = PathGeometry.Parse("M0,0 L70,50");
            e.Progress.Value = 100;
            return e;
        }));
        yield return new TestCaseData("StrokeEffect-Offset", (Func<FilterEffect>)(() =>
        {
            // Non-zero offset is the scale-sensitive case the plain StrokeEffect case omits.
            var pen = new Pen();
            pen.Thickness.Value = 14;
            pen.Brush.Value = Brushes.Red;
            var e = new StrokeEffect();
            e.Pen.Value = pen;
            e.Offset.Value = new Point(20, 12);
            return e;
        }));
        yield return new TestCaseData("StrokeEffect-BelowContent", (Func<FilterEffect>)(() =>
        {
            // The stroke-below-content draw-ordering branch at supersample.
            var pen = new Pen();
            pen.Thickness.Value = 14;
            pen.Brush.Value = Brushes.Red;
            pen.StrokeOrder.Value = StrokeOrder.BelowFill;
            var e = new StrokeEffect();
            e.Pen.Value = pen;
            e.Offset.Value = new Point(16, 16);
            return e;
        }));
        yield return new TestCaseData("TransformEffect", (Func<FilterEffect>)(() =>
        {
            // Rotate + non-uniform scale: buffer must be placed at working density.
            var group = new TransformGroup();
            var rot = new RotationTransform();
            rot.Rotation.Value = 45f;
            var scale = new ScaleTransform();
            scale.ScaleX.Value = 120f;
            scale.ScaleY.Value = 100f;
            group.Children.Add(rot);
            group.Children.Add(scale);
            var e = new TransformEffect();
            e.Transform.Value = group;
            return e;
        }));
        yield return new TestCaseData("TransformEffect-Filter", (Func<FilterEffect>)(() =>
        {
            // ApplyToTarget == false routes through the Skia matrix ImageFilter (non-buffer branch).
            var group = new TransformGroup();
            var rot = new RotationTransform();
            rot.Rotation.Value = 45f;
            var scale = new ScaleTransform();
            scale.ScaleX.Value = 120f;
            scale.ScaleY.Value = 100f;
            group.Children.Add(rot);
            group.Children.Add(scale);
            var e = new TransformEffect();
            e.Transform.Value = group;
            e.ApplyToTarget.Value = false;
            return e;
        }));
        yield return new TestCaseData("PartsSplit", (Func<FilterEffect>)(() =>
            // Contour readback: the per-target shrink makes every split contour visibly load-bearing.
            MakePartsSplitEffect()));
        yield return new TestCaseData("LayerEffect-AfterSplit", (Func<FilterEffect>)(() =>
        {
            // Split into 9 parts so LayerEffect flattens multiple targets at the working density.
            var split = new SplitEffect();
            split.HorizontalDivisions.Value = 3;
            split.VerticalDivisions.Value = 3;
            split.HorizontalSpacing.Value = 10;
            split.VerticalSpacing.Value = 10;
            var group = new FilterEffectGroup();
            group.Children.Add(split);
            group.Children.Add(new LayerEffect());
            return group;
        }));
        yield return new TestCaseData("SKSLScript-Border", (Func<FilterEffect>)(MakeSkslBorderEffect));
        yield return new TestCaseData("FlatShadow-AbsoluteGradient", (Func<FilterEffect>)(() =>
        {
            // Absolute-unit gradient endpoints must stay in logical px.
            var grad = new LinearGradientBrush();
            grad.StartPoint.Value = new RelativePoint(0, 0, RelativeUnit.Absolute);
            grad.EndPoint.Value = new RelativePoint(160, 0, RelativeUnit.Absolute);
            grad.GradientStops.Add(new GradientStop(Colors.Red, 0));
            grad.GradientStops.Add(new GradientStop(Colors.Blue, 1));
            var e = new FlatShadow();
            e.Angle.Value = 0;
            e.Length.Value = 40;
            e.Brush.Value = grad;
            return e;
        }));
        yield return new TestCaseData("FlatShadow-PerlinNoise", (Func<FilterEffect>)(() =>
        {
            // Perlin shadow brush: noise must be in logical space, not device space.
            var noise = new PerlinNoiseBrush();
            noise.BaseFrequencyX.Value = 2f;
            noise.BaseFrequencyY.Value = 2f;
            noise.Octaves.Value = 2;
            noise.Seed.Value = 1f;
            var e = new FlatShadow();
            e.Angle.Value = 35;
            e.Length.Value = 80;
            e.Brush.Value = noise;
            e.ShadowOnly.Value = true;
            return e;
        }));
        yield return new TestCaseData("Mosaic-AbsoluteOrigin", (Func<FilterEffect>)(() =>
        {
            // Absolute-unit Origin must scale by w.
            var e = new MosaicEffect();
            e.TileSize.Value = new Size(16, 16);
            e.Origin.Value = new RelativePoint(50, 30, RelativeUnit.Absolute);
            return e;
        }));
        foreach (TestCaseData testCase in DisplacementMapEffects())
            yield return testCase;
    }

    public static IEnumerable<TestCaseData> DisplacementMapEffects()
    {
        yield return new TestCaseData(
            "DisplacementMap-DrawableMap",
            (Func<FilterEffect>)MakeDrawableDisplacementMapEffect);
    }

    private static FilterEffect MakeDrawableDisplacementMapEffect()
    {
        // Non-gradient (DrawableBrush) displacement map: exercises the tile-brush density path.
        var stripes = new LinearGradientBrush();
        stripes.StartPoint.Value = new RelativePoint(0, 0, RelativeUnit.Absolute);
        stripes.EndPoint.Value = new RelativePoint(24, 0, RelativeUnit.Absolute);
        stripes.SpreadMethod.Value = GradientSpreadMethod.Repeat;
        stripes.GradientStops.Add(new GradientStop(Colors.White, 0));
        stripes.GradientStops.Add(new GradientStop(Colors.White, 0.5f));
        stripes.GradientStops.Add(new GradientStop(Colors.Black, 0.5f));
        stripes.GradientStops.Add(new GradientStop(Colors.Black, 1));
        var mapContent = new RectShape();
        mapContent.AlignmentX.Value = AlignmentX.Center;
        mapContent.AlignmentY.Value = AlignmentY.Center;
        mapContent.Width.Value = 200;
        mapContent.Height.Value = 200;
        mapContent.Fill.Value = stripes;
        var map = new DrawableBrush();
        map.Drawable.Value = mapContent;
        map.Stretch.Value = Stretch.Fill;
        var transform = new DisplacementMapTranslateTransform();
        transform.X.Value = 16;
        transform.Y.Value = 0;
        var effect = new DisplacementMapEffect();
        effect.DisplacementMap.Value = map;
        effect.Transform.Value = transform;
        effect.Channel.Value = DisplacementMapChannel.Luminance;
        return effect;
    }

    private static FilterEffect MakeNoDisplacementMapEffect()
    {
        var effect = new DisplacementMapEffect();
        effect.DisplacementMap.Value = null;
        return effect;
    }

    [TestCaseSource(nameof(DisplacementMapEffects))]
    public void DisplacementMapEffect_ChangesIdentityOutput(string name, Func<FilterEffect> makeEffect)
    {
        VulkanTestEnvironment.EnsureAvailable();
        VulkanTestEnvironment.InvokeOnRenderThread(() =>
        {
            // A translate displacement over a flat fill is invisible under clamp sampling, so the source
            // carries its own stripes; only a materialized map can move them.
            using Drawable.Resource mappedResource = RotatedRect(makeEffect, MakeStripes(20));
            using Bitmap mapped = GoldenImageHarness.RenderAtScale(
                mappedResource,
                Frame,
                1f);
            using Drawable.Resource identityResource = RotatedRect(MakeNoDisplacementMapEffect, MakeStripes(20));
            using Bitmap identity = GoldenImageHarness.RenderAtScale(
                identityResource,
                Frame,
                1f);

            Assert.That(
                ImageMetrics.FirstNonFinite(("mapped", mapped), ("identity", identity)),
                Is.Null,
                $"{name}: the drawable-map vacuity comparison requires finite renders");
            double mae = ImageMetrics.MeanAbsoluteError(mapped, identity);
            double ssim = ImageMetrics.Ssim(mapped, identity);
            TestContext.WriteLine($"[{name}] mapped vs identity MAE={mae:F4} SSIM={ssim:F4}");
            Assert.That(
                mae,
                Is.GreaterThan(0.001),
                $"{name}: the drawable displacement map did not change the identity render; "
                + "transparent map materialization would make the scale-parity case vacuous");
        });
    }

    // Border whose thickness is a fixed logical width (10 px): iScale and iResolution are both load-bearing.
    private const string SkslBorderScript =
        """
        uniform shader src;
        uniform float2 iResolution;
        uniform float iScale;

        half4 main(float2 fragCoord) {
            half4 c = src.eval(fragCoord);
            float border = 10.0 * iScale;
            if (fragCoord.x < border || fragCoord.y < border ||
                fragCoord.x >= iResolution.x - border || fragCoord.y >= iResolution.y - border) {
                return half4(1.0, 0.0, 0.0, 1.0);
            }
            return c;
        }
        """;

    private static FilterEffect MakeSkslBorderEffect()
    {
        var e = new SKSLScriptEffect();
        e.Script.Value = SkslBorderScript;
        return e;
    }

    private static LinearGradientBrush MakeStripes(float period)
    {
        var stripes = new LinearGradientBrush();
        stripes.StartPoint.Value = new RelativePoint(0, 0, RelativeUnit.Absolute);
        stripes.EndPoint.Value = new RelativePoint(period, 0, RelativeUnit.Absolute);
        stripes.SpreadMethod.Value = GradientSpreadMethod.Repeat;
        stripes.GradientStops.Add(new GradientStop(Colors.White, 0));
        stripes.GradientStops.Add(new GradientStop(Colors.White, 0.5f));
        stripes.GradientStops.Add(new GradientStop(Colors.Gray, 0.5f));
        stripes.GradientStops.Add(new GradientStop(Colors.Gray, 1));
        return stripes;
    }

    private static LinearGradientBrush MakeAlphaStripes(float period)
    {
        var stripes = new LinearGradientBrush();
        stripes.StartPoint.Value = new RelativePoint(0, 0, RelativeUnit.Absolute);
        stripes.EndPoint.Value = new RelativePoint(period, 0, RelativeUnit.Absolute);
        stripes.SpreadMethod.Value = GradientSpreadMethod.Repeat;
        stripes.GradientStops.Add(new GradientStop(Colors.White, 0));
        stripes.GradientStops.Add(new GradientStop(Colors.White, 0.45f));
        stripes.GradientStops.Add(new GradientStop(Colors.Transparent, 0.45f));
        stripes.GradientStops.Add(new GradientStop(Colors.Transparent, 1));
        return stripes;
    }

    private static FilterEffect MakePartsSplitEffect()
    {
        var group = new FilterEffectGroup();
        group.Children.Add(new PartsSplitEffect());
        group.Children.Add(MakePartsSplitDifferentiator());
        return group;
    }

    private static TransformEffect MakePartsSplitDifferentiator()
    {
        var scale = new ScaleTransform();
        scale.ScaleX.Value = 85;
        scale.ScaleY.Value = 85;
        var effect = new TransformEffect();
        effect.Transform.Value = scale;
        return effect;
    }

    [TestCaseSource(nameof(Effects))]
    public void Effect_Supersampled_KeepsLogicalAppearance(string name, Func<FilterEffect> makeEffect)
        => AssertSupersampleParity(name, 2f, makeEffect);

    private static void AssertSupersampleParity(string name, float scale, Func<FilterEffect> makeEffect)
    {
        VulkanTestEnvironment.EnsureAvailable();
        // Non-finite pixels (SwiftShader blur artifact vs real scale defect) are distinguished by
        // determinism: same location on every attempt = real defect (FAIL); moving = artifact (INCONCLUSIVE).
        // Reference and scaled renders are scanned separately so a broken reference does not mask a scaled defect.
        const int maxAttempts = 3;
        var attempts = new List<(string? Ref, string? Scaled)>();
        VulkanTestEnvironment.InvokeOnRenderThread(() =>
        {
            for (int attempt = 1; ; attempt++)
            {
                using Drawable.Resource r1Resource = MakeForCase(name, makeEffect);
                using Bitmap r1 = GoldenImageHarness.RenderAtScale(r1Resource, Frame, 1f);
                using Drawable.Resource hiResource = MakeForCase(name, makeEffect);
                using Bitmap hi = GoldenImageHarness.RenderAtScale(hiResource, Frame, scale);
                using Bitmap delivered = GoldenImageHarness.MitchellResampleTo(hi, Frame);
                using Drawable.Resource controlResource = MakeForCase(name, ControlForCase(name));
                using Bitmap control = GoldenImageHarness.RenderAtScale(
                    controlResource,
                    Frame,
                    1f);

                string? refNonFinite = ImageMetrics.FirstNonFinite(("1:1", r1));
                string? scaledNonFinite = ImageMetrics.FirstNonFinite(
                    ($"{scale}x", hi),
                    ($"{scale}x-delivered", delivered));
                Assert.That(
                    ImageMetrics.FirstNonFinite(("effect-free-control", control)),
                    Is.Null,
                    $"{name}: the effect-free non-vacuity control must be finite");
