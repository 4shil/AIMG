using Beutl.Graphics.Rendering;
using Beutl.Graphics.Shaders;
using Beutl.Logging;
using Beutl.Media;
using Microsoft.Extensions.Logging;
using SkiaSharp;

namespace Beutl.Graphics.Effects;

public sealed partial class CornerPin
{
    private static readonly ILogger s_logger = Log.CreateLogger(nameof(CornerPin));
    private static readonly SKSamplingOptions s_sampling = new(SKFilterMode.Linear, SKMipmapMode.Linear);

    private static Point ResolveCorner(Rect bounds, RelativePoint corner)
        => bounds.Position + corner.ToPixels(bounds.Size);

    private static Corners<Point> ResolveCorners(Rect bounds, Corners<RelativePoint> corners)
        => new(ResolveCorner(bounds, corners.TopLeft), ResolveCorner(bounds, corners.TopRight),
            ResolveCorner(bounds, corners.BottomRight), ResolveCorner(bounds, corners.BottomLeft));

    private static bool IsIdentity(Rect bounds, Corners<Point> corners)
        => corners == new Corners<Point>(bounds.TopLeft, bounds.TopRight, bounds.BottomRight, bounds.BottomLeft);

    internal static bool TryCreateHomography(Rect bounds, Point topLeft, Point topRight, Point bottomRight,
        Point bottomLeft, out Matrix matrix)
    {
        matrix = default;
        if (!EffectEditingFrames.HasArea(bounds)
            || !MeshWarpGrid.IsFinite(topLeft) || !MeshWarpGrid.IsFinite(topRight)
            || !MeshWarpGrid.IsFinite(bottomRight) || !MeshWarpGrid.IsFinite(bottomLeft))
            return false;

        double d1x = (double)topRight.X - bottomRight.X;
        double d1y = (double)topRight.Y - bottomRight.Y;
        double d2x = (double)bottomLeft.X - bottomRight.X;
        double d2y = (double)bottomLeft.Y - bottomRight.Y;
        double sumX = (double)topLeft.X - topRight.X - d2x;
        double sumY = (double)topLeft.Y - topRight.Y - d2y;
        double determinant = d1x * d2y - d1y * d2x;
        double edgeScale = Math.Max(Math.Abs(d1x), Math.Abs(d1y)) * Math.Max(Math.Abs(d2x), Math.Abs(d2y));
        if (Math.Abs(determinant) <= 1e-12 * edgeScale) return false;

        double g = (sumX * d2y - sumY * d2x) / determinant;
        double h = (d1x * sumY - d1y * sumX) / determinant;
        double topRightWeight = 1 + g;
        double bottomRightWeight = 1 + g + h;
        double bottomLeftWeight = 1 + h;
        // A positive divisor throughout the input keeps the quad strictly convex in either winding.
        // Comparing against the largest corner weight keeps the degeneracy cutoff symmetric across all four corners.
        double minWeight = Math.Min(Math.Min(1, topRightWeight), Math.Min(bottomRightWeight, bottomLeftWeight));
        double maxWeight = Math.Max(Math.Max(1, topRightWeight), Math.Max(bottomRightWeight, bottomLeftWeight));
        if (minWeight <= 1e-4 * maxWeight) return false;

        // Compose the input-to-unit-square transform in double before storing Beutl's row-vector matrix.
        double xx = (topRightWeight * topRight.X - topLeft.X) / bounds.Width;
        double xy = (topRightWeight * topRight.Y - topLeft.Y) / bounds.Width;
        double xw = g / bounds.Width;
        double yx = (bottomLeftWeight * bottomLeft.X - topLeft.X) / bounds.Height;
        double yy = (bottomLeftWeight * bottomLeft.Y - topLeft.Y) / bounds.Height;
        double yw = h / bounds.Height;
        double tx = topLeft.X - bounds.X * xx - bounds.Y * yx;
        double ty = topLeft.Y - bounds.X * xy - bounds.Y * yy;
        double tw = 1 - bounds.X * xw - bounds.Y * yw;
        // The divisor has an arbitrary common scale. Keep all tile corners in front of the bounds near plane
        // without letting large corner weights lose precision in float32.
        double scale = minWeight < Rect.DefaultNearPlane || maxWeight > 1e4 ? 1 / minWeight : 1;
        matrix = new Matrix(
            (float)(xx * scale), (float)(xy * scale), (float)(xw * scale),
            (float)(yx * scale), (float)(yy * scale), (float)(yw * scale),
            (float)(tx * scale), (float)(ty * scale), (float)(tw * scale));
        if (!matrix.IsFinite()) return false;

        // The large translation in an offset input can cancel a positive divisor after rounding.
        ReadOnlySpan<Point> inputCorners = [bounds.TopLeft, bounds.TopRight, bounds.BottomRight, bounds.BottomLeft];
        foreach (Point corner in inputCorners)
        {
            float divisor = matrix.GetTransformDivisor(corner);
            if (!float.IsFinite(divisor) || divisor <= 0) return false;
        }

        // The quad has already passed the degeneracy checks. Check that rounding to float preserved the
        // matrix's rank without imposing an absolute determinant cutoff on a valid minification.
        double matrixDeterminant = matrix.M11 * ((double)matrix.M22 * matrix.M33 - (double)matrix.M23 * matrix.M32)
            - matrix.M12 * ((double)matrix.M21 * matrix.M33 - (double)matrix.M23 * matrix.M31)
            + matrix.M13 * ((double)matrix.M21 * matrix.M32 - (double)matrix.M22 * matrix.M31);
        return matrixDeterminant != 0;
    }

    private static bool TryCreateHomography(Rect bounds, Corners<Point> corners, out Matrix matrix)
        => TryCreateHomography(bounds, corners.TopLeft, corners.TopRight, corners.BottomRight, corners.BottomLeft, out matrix);

    private static Rect BoundsOf(Corners<Point> corners)
    {
        (Point tl, Point tr, Point br, Point bl) = corners;
        return new Rect(
            new Point(MathF.Min(MathF.Min(tl.X, tr.X), MathF.Min(br.X, bl.X)),
                MathF.Min(MathF.Min(tl.Y, tr.Y), MathF.Min(br.Y, bl.Y))),
            new Point(MathF.Max(MathF.Max(tl.X, tr.X), MathF.Max(br.X, bl.X)),
                MathF.Max(MathF.Max(tl.Y, tr.Y), MathF.Max(br.Y, bl.Y))));
    }

    private static Rect TransformBounds((Corners<RelativePoint> Corners, EffectEditingFrames.Pending? Capture) data, Rect bounds)
    {
        if (bounds.IsInvalid) return bounds;
        if (!EffectEditingFrames.HasArea(bounds)) return Rect.Empty;

        Corners<Point> corners = ResolveCorners(bounds, data.Corners);
        if (IsIdentity(bounds, corners)) return bounds;
        if (!TryCreateHomography(bounds, corners, out _)) return Rect.Empty;

        Rect warped = BoundsOf(corners);
        return EffectEditingFrames.HasArea(warped) ? warped : Rect.Empty;
    }

    private static void Apply((Corners<RelativePoint> Corners, EffectEditingFrames.Pending? Capture) data, CustomFilterEffectContext context)
    {
        Rect sharedBounds = context.Targets.CalculateCompleteBounds();
        EffectEditingFrames.CaptureRendered(data.Capture, context, sharedBounds);

        if (!EffectEditingFrames.HasArea(sharedBounds))
        {
            context.Targets.Clear();
            return;
        }

        Corners<Point> corners = ResolveCorners(sharedBounds, data.Corners);
        if (IsIdentity(sharedBounds, corners)) return;
        if (!TryCreateHomography(sharedBounds, corners, out Matrix homography))
        {
            context.Targets.Clear();
            return;
        }

        Rect quadBounds = BoundsOf(corners);
        if (!EffectEditingFrames.HasArea(quadBounds))
        {
            context.Targets.Clear();
            return;
        }

        bool sharedSpace = context.Targets.Count > 1;
        (Rect[] ByTop, Rect[] ByLeft)? tiles = null;
        if (sharedSpace)
        {
            Rect[] byTop = context.Targets.Where(t => t.IsMaterialized).Select(t => t.Bounds).OrderBy(t => t.Top).ToArray();
            tiles = (byTop, byTop.OrderBy(t => t.Left).ToArray());
        }
        var outputBounds = new Rect[context.Targets.Count];
        for (int i = 0; i < outputBounds.Length; i++)
        {
            EffectTarget target = context.Targets[i];
            if (!target.IsMaterialized || !EffectEditingFrames.HasArea(target.Bounds)) continue;

            Rect projected = sharedSpace
                ? target.Bounds.TransformToDeliveredAABB(homography, context.TargetDomain)
                : quadBounds;
            if (EffectEditingFrames.HasArea(projected))
                outputBounds[i] = projected;
        }

        float scale = sharedSpace ? ResolveTileScale(context, outputBounds) : context.WorkingScale;
        using var replacements = new EffectTargets();
        for (int i = 0; i < outputBounds.Length; i++)
        {
            Rect projected = outputBounds[i];
            if (projected.IsEmpty) continue;

            EffectTarget target = context.Targets[i];
            // Allocate on the device grid while keeping the projected bounds for subsequent effects.
            EffectTarget output = context.CreateTarget(projected, target, deviceAlignedScale: scale);
            replacements.Add(output);
            if (output.IsEmpty || !Draw(context, target, output, homography, sharedBounds, tiles))
                return;
        }

        // A failed replacement above kept the original group; replacing in place keeps the clipped text marks.
        for (int i = outputBounds.Length - 1; i >= 0; i--)
        {
            if (outputBounds[i].IsEmpty)
                context.Targets.RemoveAt(i);
            else
                context.Targets[i] = replacements.DetachAt(replacements.Count - 1);
        }
    }

    private static float ResolveTileScale(CustomFilterEffectContext context, Rect[] outputBounds)
    {
        BufferDimensionBudget budget = context.Budget;
        Vector offset = context.DeviceGridOffset;
        float scale = context.WorkingScale;
        float previous;
        do
        {
            previous = scale;
            foreach (Rect bounds in outputBounds)
            {
                if (!bounds.IsEmpty)
                    scale = budget.ClampWorkingScaleToExactFootprint(bounds.Translate(offset), scale);
            }
        }
        // A reduced density changes pixel phase. Recheck earlier tiles on that same grid.
        while (scale < previous);
        return scale;
    }

    private static void DrawTile(SKCanvas canvas, SKPaint paint, Rect bounds, Rect shared,
        (Rect[] ByTop, Rect[] ByLeft)? tiles, Matrix homography, float density)
    {
        if (tiles is not { } ordered)
        {
            canvas.DrawRect(bounds.ToSKRect(), paint);
            return;
        }

