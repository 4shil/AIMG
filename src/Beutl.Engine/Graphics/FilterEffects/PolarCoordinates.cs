using System.ComponentModel.DataAnnotations;
using System.Numerics;
using Beutl.Engine;
using Beutl.Graphics.Rendering;
using Beutl.Graphics.Shaders;
using Beutl.Language;
using SkiaSharp;

namespace Beutl.Graphics.Effects;

[Display(Name = nameof(GraphicsStrings.PolarCoordinates), ResourceType = typeof(GraphicsStrings))]
public sealed partial class PolarCoordinates : FilterEffect
{
    // Whole-source stages sample src with nearest filtering, which leaves stair-stepped color boundaries
    // after a warp, so the shaders filter bilinearly in the source's own texel grid (see MosaicEffect).
    // Samples are clamped to texel centers inside the logical bounds: a partial request can rasterize
    // padding, and the source raster can extend past fractional logical bounds.
    private const string SharedSource =
        """
        uniform shader src;
        uniform float2 inputOrigin;
        uniform float2 inputSize;
        uniform float2 outputOrigin;
        uniform float2 outputSize;
        uniform float2 center;
        uniform float2 radii;
        uniform float4 angular;
        uniform float4 options;
        uniform float amount;
        uniform float2 sourceRatio;
        uniform float2 sourceOffset;

        half4 sampleLinear(float2 p) {
            // In texel index space, where texel k's center is at k; only centers inside the logical input bounds are tapped.
            float2 first = ceil(inputOrigin * sourceRatio + sourceOffset - 0.5);
            float2 last = max(first, floor((inputOrigin + inputSize) * sourceRatio + sourceOffset - 0.5));
            float2 t = clamp(p * sourceRatio + sourceOffset - 0.5, first, last);
            float2 b0 = floor(t);
            half2 f = half2(t - b0);
            float2 b1 = min(b0 + 1.0, last);
            float2 c0 = (b0 + 0.5 - sourceOffset) / sourceRatio;
            float2 c1 = (b1 + 0.5 - sourceOffset) / sourceRatio;
            half4 top = mix(src.eval(c0), src.eval(float2(c1.x, c0.y)), f.x);
            half4 bottom = mix(src.eval(float2(c0.x, c1.y)), src.eval(c1), f.x);
            return mix(top, bottom, f.y);
        }

        float pingPong(float x) {
            float p = mod(x, 2.0);
            return p <= 1.0 ? p : 2.0 - p;
        }

        float applyEdge(float x, float mode) {
            if (mode > 2.5) {
                return pingPong(x);
            }
            if (mode > 1.5) {
                return fract(x);
            }
            if (mode > 0.5) {
                return clamp(x, 0.0, 1.0);
            }
            return x;
        }

        float applyRepeat(float u, float repeatCount, bool mirrorMode) {
            float scaled = u * repeatCount;
            if (mirrorMode) {
                return pingPong(scaled);
            }
            if (u >= 1.0 && repeatCount >= 1.0) {
                float f = fract(scaled);
                return f == 0.0 ? 1.0 : f;
            }
            return fract(scaled);
        }

        """;

    private static readonly SkslSource s_rectangularToPolar = SkslSource.WholeSource(
        SharedSource +
        """
        half4 evalPolarTap(
            float2 coord,
            float baseRawTurns,
            float jitter,
            float vMapped,
            float innerR,
            bool isFullCircle,
            bool degenerateRadius,
            bool invertRadius,
            float sweepTurns,
            float repeatCount,
            bool mirrorMode,
            float edgeMode) {
            float t = fract(baseRawTurns + jitter);

            float uArc;
            if (isFullCircle) {
                uArc = t;
            } else if (sweepTurns < 1e-6) {
                uArc = edgeMode < 0.5 ? 2.0 : 0.0;
            } else {
                float mid = sweepTurns * 0.5;
                float tRel = fract(t - mid + 0.5) - 0.5 + mid;
                uArc = tRel / sweepTurns;
            }

            float uMapped;
            if (edgeMode < 0.5) {
                uMapped = applyRepeat(clamp(uArc, 0.0, 1.0), repeatCount, mirrorMode);
            } else {
                float uBounded = isFullCircle ? uArc : applyEdge(uArc, edgeMode);
                uMapped = applyRepeat(uBounded, repeatCount, mirrorMode);
            }

            float2 sample = mix(coord, inputOrigin + inputSize * float2(uMapped, vMapped), amount);

            float coverage = 1.0;
            if (edgeMode < 0.5) {
                float covX = 1.0;
                if (!isFullCircle) {
                    float arcSampleX = mix(coord.x, inputOrigin.x + inputSize.x * uArc, amount);
                    float covMinX = clamp((arcSampleX - inputOrigin.x) * sourceRatio.x + 0.5, 0.0, 1.0);
                    float covMaxX = clamp((inputOrigin.x + inputSize.x - arcSampleX) * sourceRatio.x + 0.5, 0.0, 1.0);
                    covX = min(covX, min(covMinX, covMaxX));
                }
                if (amount < 1.0) {
                    // When outputBounds extends past inputBounds and amount < 1, sample.x can leave inputBounds.
                    // Offset by +1.0 so seams at sample.x == inputOrigin.x / inputOrigin.x + inputSize.x stay opaque.
                    float covMinX = clamp((sample.x - inputOrigin.x) * sourceRatio.x + 1.0, 0.0, 1.0);
                    float covMaxX = clamp((inputOrigin.x + inputSize.x - sample.x) * sourceRatio.x + 1.0, 0.0, 1.0);
                    covX = min(covX, min(covMinX, covMaxX));
                }
                coverage *= covX;

                // Keep the collapsed pole opaque when innerR == 0 maps onto a source edge,
                // while still fading samples that fall outside the source when amount < 1.
                bool minAtOrigin = !degenerateRadius && invertRadius && innerR <= 0.0;
                bool maxAtOrigin = !degenerateRadius && !invertRadius && innerR <= 0.0;
                float minYOffset = minAtOrigin ? 1.0 : 0.5;
                float maxYOffset = maxAtOrigin ? 1.0 : 0.5;
                coverage *= clamp((sample.y - inputOrigin.y) * sourceRatio.y + minYOffset, 0.0, 1.0);
                coverage *= clamp((inputOrigin.y + inputSize.y - sample.y) * sourceRatio.y + maxYOffset, 0.0, 1.0);

                if (amount < 1.0) {
                    // Constrain intermediate blends to the union of the input rect and polar shape so
                    // out-of-range polar radii cannot cancel with out-of-input coordinates to create
                    // unbounded ghost regions clipped harshly by outputBounds.
                    float covInputX = min(
                        clamp((coord.x - inputOrigin.x) * sourceRatio.x + 0.5, 0.0, 1.0),
                        clamp((inputOrigin.x + inputSize.x - coord.x) * sourceRatio.x + 0.5, 0.0, 1.0));
                    float covInputY = min(
                        clamp((coord.y - inputOrigin.y) * sourceRatio.y + 0.5, 0.0, 1.0),
                        clamp((inputOrigin.y + inputSize.y - coord.y) * sourceRatio.y + 0.5, 0.0, 1.0));
                    float covInput = covInputX * covInputY;

                    float covPolar = clamp((vMapped * inputSize.y) * sourceRatio.y + minYOffset, 0.0, 1.0)
                        * clamp(((1.0 - vMapped) * inputSize.y) * sourceRatio.y + maxYOffset, 0.0, 1.0);
                    if (!isFullCircle) {
                        float polarCovMinX = clamp((uArc * inputSize.x) * sourceRatio.x + 0.5, 0.0, 1.0);
                        float polarCovMaxX = clamp(((1.0 - uArc) * inputSize.x) * sourceRatio.x + 0.5, 0.0, 1.0);
                        covPolar *= min(polarCovMinX, polarCovMaxX);
                    }
                    coverage = min(coverage, max(covInput, covPolar));
                }
            } else if (amount < 1.0) {
                float2 norm = (sample - inputOrigin) / inputSize;
                sample = inputOrigin + inputSize * float2(applyEdge(norm.x, edgeMode), applyEdge(norm.y, edgeMode));
            }

            return sampleLinear(sample) * half(coverage);
        }

        half4 main(float2 coord) {
            float2 outLocal = coord - outputOrigin;
            if (any(lessThan(outLocal, float2(0.0))) || any(greaterThanEqual(outLocal, outputSize))) {
                return half4(0.0);
            }

            float innerR = radii.x;
            float outerR = radii.y;
            float angleTurns = angular.x;
            float swirlTurns = angular.y;
            float sweepTurns = angular.z;
            float repeatCount = angular.w;
            bool invertRadius = options.x > 0.5;
            bool reverseAngle = options.y > 0.5;
            bool mirrorMode = options.z > 0.5;
            float edgeMode = options.w;

            float2 q = coord - center;
            float radius = length(q);
            float angle = radius == 0.0 ? 0.0 : atan(q.x, -q.y);

            float band = outerR - innerR;
            bool degenerateRadius = abs(band) < 1e-6;
            float vLinear;
            if (degenerateRadius) {
                vLinear = edgeMode < 0.5 ? 2.0 : (radius < innerR ? 0.0 : 1.0);
            } else {
                vLinear = (radius - innerR) / band;
            }

            // Default (invertRadius == false) places the top edge (v = 0) on the outside and bottom (v = 1) on the inside.
            float v = (degenerateRadius && edgeMode < 0.5)
                ? 2.0
                : (invertRadius ? vLinear : 1.0 - vLinear);

            float swirlOffset = degenerateRadius ? 0.0 : swirlTurns * (vLinear - 1.0);
            float baseRawTurns = angle / 6.28318530718 - angleTurns - swirlOffset;
            if (reverseAngle) {
                baseRawTurns = -baseRawTurns;
            }

            bool isFullCircle = sweepTurns >= 1.0 - 1e-6;
            float vMapped = edgeMode < 0.5 ? v : applyEdge(v, edgeMode);

            // Estimate how many source texels span one output pixel along the arc so compressed
            // inner regions and thin text stay smooth instead of aliasing.
            // Smoothly fade in angular multisampling over the upper Amount range so animating
            // Amount through 100% converges continuously without snapping at the endpoint.
            float texelCircumference = 6.28318530718 * max(radius, 1.0);
            float effectiveSweep = max(sweepTurns, 1e-4);
            float footprintTurns = 1.0 / texelCircumference;
            float footprintTexels = footprintTurns * (inputSize.x * sourceRatio.x) * (repeatCount / effectiveSweep);
            float filterWeight = smoothstep(0.75, 1.0, amount);
            int tapCount = (filterWeight > 0.0 && footprintTexels > 1.25 && !degenerateRadius)
                ? int(clamp(ceil(footprintTexels), 2.0, 5.0))
                : 1;

            if (tapCount == 1) {
                return evalPolarTap(
                    coord, baseRawTurns, 0.0, vMapped, innerR,
                    isFullCircle, degenerateRadius, invertRadius,
                    sweepTurns, repeatCount, mirrorMode, edgeMode);
            }

            half4 accum = half4(0.0);
            for (int i = 0; i < 5; i++) {
                if (i >= tapCount) {
                    break;
                }
                float jitter = (((float(i) + 0.5) / float(tapCount)) - 0.5) * footprintTurns;
                accum += evalPolarTap(
                    coord, baseRawTurns, jitter, vMapped, innerR,
                    isFullCircle, degenerateRadius, invertRadius,
                    sweepTurns, repeatCount, mirrorMode, edgeMode);
            }

            half4 filtered = accum / half(tapCount);
            if (filterWeight >= 1.0) {
                return filtered;
            }

            half4 single = evalPolarTap(
                coord, baseRawTurns, 0.0, vMapped, innerR,
                isFullCircle, degenerateRadius, invertRadius,
                sweepTurns, repeatCount, mirrorMode, edgeMode);
            return mix(single, filtered, half(filterWeight));
        }
        """);

    private static readonly SkslSource s_polarToRectangular = SkslSource.WholeSource(
        SharedSource +
        """
        half4 main(float2 coord) {
            float2 outLocal = coord - outputOrigin;
            if (any(lessThan(outLocal, float2(0.0))) || any(greaterThanEqual(outLocal, outputSize))) {
                return half4(0.0);
            }

            float innerR = radii.x;
            float outerR = radii.y;
            float angleTurns = angular.x;
            float swirlTurns = angular.y;
            float sweepTurns = angular.z;
            float repeatCount = angular.w;
            bool invertRadius = options.x > 0.5;
            bool reverseAngle = options.y > 0.5;
            bool mirrorMode = options.z > 0.5;
            float edgeMode = options.w;

            float2 uv = outLocal / outputSize;
            float u = applyRepeat(uv.x, repeatCount, mirrorMode);
            float vLinear = invertRadius ? uv.y : 1.0 - uv.y;
            float r = mix(innerR, outerR, vLinear);
            float arcTurns = u * sweepTurns;
            float angle = (angleTurns + swirlTurns * (vLinear - 1.0) + (reverseAngle ? -arcTurns : arcTurns)) * 6.28318530718;
            float2 mapped = center + r * float2(sin(angle), -cos(angle));
            float2 sample = mix(coord, mapped, amount);

            if (edgeMode < 0.5) {
                // Fade each edge over one source texel when the mapped sample falls past the source bounds.
                float2 covMin = clamp((sample - inputOrigin) * sourceRatio + 0.5, 0.0, 1.0);
                float2 covMax = clamp((inputOrigin + inputSize - sample) * sourceRatio + 0.5, 0.0, 1.0);
                float2 cov = min(covMin, covMax);
                return sampleLinear(sample) * half(cov.x * cov.y);
            }

            float2 norm = (sample - inputOrigin) / inputSize;
            float2 wrapped = float2(applyEdge(norm.x, edgeMode), applyEdge(norm.y, edgeMode));
            return sampleLinear(inputOrigin + inputSize * wrapped);
        }
        """);

    public PolarCoordinates() => ScanProperties<PolarCoordinates>();

    [Display(Name = nameof(GraphicsStrings.PolarCoordinates_Direction), ResourceType = typeof(GraphicsStrings))]
    public IExpressionProperty<PolarCoordinatesDirection> Direction { get; } =
        Property.CreateExpression(PolarCoordinatesDirection.RectangularToPolar);

    [Display(Name = nameof(GraphicsStrings.PolarCoordinates_Amount), ResourceType = typeof(GraphicsStrings))]
    [Range(0, 100)]
    [Unit(PropertyUnit.Percent)]
    public IExpressionProperty<float> Amount { get; } = Property.CreateAnimatable(100f);

    [Display(Name = nameof(GraphicsStrings.PolarCoordinates_InnerRadius), ResourceType = typeof(GraphicsStrings))]
    [Range(0, float.MaxValue)]
    public IExpressionProperty<float> InnerRadius { get; } = Property.CreateAnimatable(0f);

    [Display(Name = nameof(GraphicsStrings.Scale), ResourceType = typeof(GraphicsStrings))]
    [Range(0, float.MaxValue)]
    [Unit(PropertyUnit.Percent)]
    public IExpressionProperty<float> Scale { get; } = Property.CreateAnimatable(100f);

    [Display(Name = nameof(GraphicsStrings.Angle), ResourceType = typeof(GraphicsStrings))]
    [Unit(PropertyUnit.Degrees)]
    public IExpressionProperty<float> Angle { get; } = Property.CreateAnimatable(0f);

    [Display(Name = nameof(GraphicsStrings.PolarCoordinates_Swirl), ResourceType = typeof(GraphicsStrings))]
    [Unit(PropertyUnit.Degrees)]
    public IExpressionProperty<float> Swirl { get; } = Property.CreateAnimatable(0f);

    [Display(Name = nameof(GraphicsStrings.PolarCoordinates_SweepAngle), ResourceType = typeof(GraphicsStrings))]
    [Range(0, 360)]
    [Unit(PropertyUnit.Degrees)]
    public IExpressionProperty<float> SweepAngle { get; } = Property.CreateAnimatable(360f);

    [Display(Name = nameof(GraphicsStrings.Center), ResourceType = typeof(GraphicsStrings))]
    public IExpressionProperty<RelativePoint> Center { get; } = Property.CreateAnimatable(RelativePoint.Center);

    [Display(Name = nameof(GraphicsStrings.PolarCoordinates_InvertRadius), ResourceType = typeof(GraphicsStrings))]
    public IExpressionProperty<bool> InvertRadius { get; } = Property.CreateAnimatable(false);

    [Display(Name = nameof(GraphicsStrings.PolarCoordinates_ReverseAngle), ResourceType = typeof(GraphicsStrings))]
    public IExpressionProperty<bool> ReverseAngle { get; } = Property.CreateAnimatable(false);

    [Display(Name = nameof(GraphicsStrings.PolarCoordinates_Repeat), ResourceType = typeof(GraphicsStrings))]
    [Range(0.01, float.MaxValue), NumberStep(0.1, 0.01)]
    public IExpressionProperty<float> Repeat { get; } = Property.CreateAnimatable(1f);

    [Display(Name = nameof(GraphicsStrings.PolarCoordinates_Mirror), ResourceType = typeof(GraphicsStrings))]
    public IExpressionProperty<bool> Mirror { get; } = Property.CreateAnimatable(false);

    [Display(Name = nameof(GraphicsStrings.PolarCoordinates_EdgeMode), ResourceType = typeof(GraphicsStrings))]
    public IExpressionProperty<PolarCoordinatesEdgeMode> EdgeMode { get; } =
        Property.CreateExpression(PolarCoordinatesEdgeMode.Transparent);

    [Display(Name = nameof(GraphicsStrings.PolarCoordinates_ClipToBounds), ResourceType = typeof(GraphicsStrings))]
    public IExpressionProperty<bool> ClipToBounds { get; } = Property.CreateAnimatable(false);

    private static Vector2 ResolveLocalCenter(RelativePoint center, Size size)
    {
        Point resolved = center.ToPixels(size);
        if (!float.IsFinite(resolved.X) || !float.IsFinite(resolved.Y))
            return new Vector2(size.Width * 0.5f, size.Height * 0.5f);

        return new Vector2(resolved.X, resolved.Y);
    }

    private static Vector2 ResolveRadii(
        PolarCoordinatesDirection direction, Size inputSize, float innerRadiusPx, float scale)
    {
