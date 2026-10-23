using Beutl.Logging;
using Beutl.Media;
using Microsoft.Extensions.Logging;

namespace Beutl.Graphics.Effects;

public sealed partial class MeshWarp
{
    private static readonly ILogger s_logger = Log.CreateLogger(nameof(MeshWarp));

    private static bool HasArea(Rect bounds) => EffectEditingFrames.HasArea(bounds);

    private static Point MapPoint(Rect bounds, Point normalized)
        => new(bounds.X + (double)normalized.X * bounds.Width, bounds.Y + (double)normalized.Y * bounds.Height);

    private static float Normalize(float value, float start, float length) => (float)(((double)value - start) / length);

    private static Rect TransformBounds((Tessellation Mesh, EffectEditingFrames.Pending? Capture) data, Rect bounds)
    {
        if (bounds.IsInvalid) return bounds;
        if (!HasArea(bounds)) return Rect.Empty;

        var output = new Rect(MapPoint(bounds, data.Mesh.Minimum), MapPoint(bounds, data.Mesh.Maximum));
        return HasArea(output) ? output : Rect.Empty;
    }

    private static void Apply((Tessellation Mesh, EffectEditingFrames.Pending? Capture) data, CustomFilterEffectContext context)
    {
        Rect sharedBounds = context.Targets.CalculateCompleteBounds();
        EffectEditingFrames.CaptureRendered(data.Capture, context, sharedBounds);

        bool sharedSpace = context.Targets.Count > 1 && HasArea(sharedBounds);
        (float[] Xs, float[] Ys)? sharedGrid = sharedSpace
            ? data.Mesh.CreateSharedSamples(context.Targets, sharedBounds)
            : null;
        Rect[]? tiles = sharedSpace
            ? context.Targets.Where(target => target.IsMaterialized).Select(target => target.Bounds).ToArray()
            : null;
        for (int i = 0; i < context.Targets.Count; i++)
        {
            EffectTarget target = context.Targets[i];
            if (!target.IsMaterialized) continue;

            Tessellation? tileMesh = data.Mesh;
            Rect warpBounds = target.Bounds;
            TriangleWarpRenderer.Sides edges = tiles is null
                ? TriangleWarpRenderer.Sides.All
                : FindContentEdges(target.Bounds, tiles, sharedBounds);
            if (sharedSpace)
            {
                float subLeft = Normalize(target.Bounds.X, sharedBounds.X, sharedBounds.Width);
                float subTop = Normalize(target.Bounds.Y, sharedBounds.Y, sharedBounds.Height);
                float subRight = Normalize(target.Bounds.Right, sharedBounds.X, sharedBounds.Width);
                float subBottom = Normalize(target.Bounds.Bottom, sharedBounds.Y, sharedBounds.Height);
                var subRect = new Rect(subLeft, subTop, subRight - subLeft, subBottom - subTop);
                tileMesh = sharedGrid is { } samples
                    ? data.Mesh.CreateSubMesh(subRect, samples.Xs, samples.Ys)
                    : data.Mesh.CreateGlobalSubMesh(subRect);
                warpBounds = sharedBounds;
            }

            if (tileMesh is null)
            {
                context.Targets.RemoveAt(i--);
                continue;
            }

            Rect bounds = new(MapPoint(warpBounds, tileMesh.Minimum), MapPoint(warpBounds, tileMesh.Maximum));
            if (sharedSpace && float.IsFinite(context.WorkingScale) && context.WorkingScale > 0)
            {
                // Snap split tiles onto a common working-pixel grid so shared triangle edges share identical pixel centers.
                float scale = context.WorkingScale;
                float x0 = MathF.Floor(bounds.X * scale) / scale;
                float y0 = MathF.Floor(bounds.Y * scale) / scale;
                float x1 = MathF.Ceiling(bounds.Right * scale) / scale;
                float y1 = MathF.Ceiling(bounds.Bottom * scale) / scale;
                Rect snapped = new(x0, y0, x1 - x0, y1 - y0);
                if (HasArea(snapped))
                    bounds = snapped;
            }

            if (!HasArea(bounds))
            {
                context.Targets.RemoveAt(i--);
                continue;
            }

            // The renderer clips these local bounds after mapping them into the composition's target domain.
            EffectTarget output = context.CreateTarget(bounds, target);
            try
            {
                if (!output.IsEmpty && TriangleWarpRenderer.Draw(
                        warpBounds, tileMesh.Rest, tileMesh.Warped, tileMesh.Indices, tileMesh.GetOutline(edges),
                        context, target, output, s_logger))
                    context.Targets[i] = output;
            }
            finally
            {
                if (output.Owner is null)
                    output.Dispose();
            }
        }
    }

    // A side of a target that another target meets is a seam inside the shared warp, not an edge of its content.
    private static TriangleWarpRenderer.Sides FindContentEdges(Rect bounds, Rect[] tiles, Rect sharedBounds)
    {
        float toleranceX = Tessellation.SampleMergeEpsilon * sharedBounds.Width;
        float toleranceY = Tessellation.SampleMergeEpsilon * sharedBounds.Height;
        TriangleWarpRenderer.Sides edges = TriangleWarpRenderer.Sides.All;
        foreach (Rect tile in tiles)
        {
            bool sharesRows = tile.Top < bounds.Bottom - toleranceY && bounds.Top < tile.Bottom - toleranceY;
            bool sharesColumns = tile.Left < bounds.Right - toleranceX && bounds.Left < tile.Right - toleranceX;
            if (sharesRows && MathF.Abs(tile.Right - bounds.Left) <= toleranceX)
                edges &= ~TriangleWarpRenderer.Sides.Left;
            if (sharesRows && MathF.Abs(tile.Left - bounds.Right) <= toleranceX)
                edges &= ~TriangleWarpRenderer.Sides.Right;
            if (sharesColumns && MathF.Abs(tile.Bottom - bounds.Top) <= toleranceY)
                edges &= ~TriangleWarpRenderer.Sides.Top;
            if (sharesColumns && MathF.Abs(tile.Top - bounds.Bottom) <= toleranceY)
                edges &= ~TriangleWarpRenderer.Sides.Bottom;
        }

        return edges;
    }

    private sealed class Tessellation(
        MeshWarpGrid grid,
        float strength,
        MeshWarpInterpolation interpolation,
        int rows,
        int columns)
    {
        internal const float SampleMergeEpsilon = 1e-6f;
        private readonly int _rows = rows;
        private readonly int _columns = columns;

        public Point[] Rest { get; } = new Point[(rows + 1) * (columns + 1)];
        public Point[] Warped { get; } = new Point[(rows + 1) * (columns + 1)];
        public ushort[] Indices { get; } = new ushort[rows * columns * 6];
        public Point Minimum { get; private set; }
        public Point Maximum { get; private set; }

        // The edges along the given sides of the lattice, each with the third corner of the triangle it belongs to.
        // Each cell is two triangles in row-major order, the first holding its top and left edges.
        public TriangleWarpRenderer.OutlineEdge[] GetOutline(TriangleWarpRenderer.Sides sides)
        {
            int stride = _columns + 1;
            var outline = new List<TriangleWarpRenderer.OutlineEdge>(2 * (_rows + _columns));
            if (sides.HasFlag(TriangleWarpRenderer.Sides.Top))
            {
                for (int column = 0; column < _columns; column++)
                    outline.Add(new(column, column + 1, column + stride, Triangle(0, column, second: false)));
            }

            if (sides.HasFlag(TriangleWarpRenderer.Sides.Right))
            {
                for (int row = 0; row < _rows; row++)
                {
                    int vertex = row * stride + _columns - 1;
                    outline.Add(new(vertex + 1, vertex + stride + 1, vertex + stride,
                        Triangle(row, _columns - 1, second: true)));
                }
            }

            if (sides.HasFlag(TriangleWarpRenderer.Sides.Bottom))
            {
                for (int column = 0; column < _columns; column++)
                {
                    int vertex = (_rows - 1) * stride + column;
                    outline.Add(new(vertex + stride + 1, vertex + stride, vertex + 1,
                        Triangle(_rows - 1, column, second: true)));
                }
            }

            if (sides.HasFlag(TriangleWarpRenderer.Sides.Left))
            {
                for (int row = 0; row < _rows; row++)
                {
                    int vertex = row * stride;
                    outline.Add(new(vertex + stride, vertex, vertex + 1, Triangle(row, 0, second: false)));
                }
            }

            return outline.ToArray();

            int Triangle(int row, int column, bool second) => (row * _columns + column) * 2 + (second ? 1 : 0);
        }

        public (float[] Xs, float[] Ys)? CreateSharedSamples(EffectTargets targets, Rect sharedBounds)
        {
            var boundaryXs = new List<float>(targets.Count * 2);
            var boundaryYs = new List<float>(targets.Count * 2);
            for (int i = 0; i < targets.Count; i++)
            {
                EffectTarget target = targets[i];
                if (!target.IsMaterialized) continue;

                boundaryXs.Add(Normalize(target.Bounds.X, sharedBounds.X, sharedBounds.Width));
                boundaryXs.Add(Normalize(target.Bounds.Right, sharedBounds.X, sharedBounds.Width));
                boundaryYs.Add(Normalize(target.Bounds.Y, sharedBounds.Y, sharedBounds.Height));
                boundaryYs.Add(Normalize(target.Bounds.Bottom, sharedBounds.Y, sharedBounds.Height));
            }

            float[] uniqueBoundaryXs = SortAndDeduplicate(boundaryXs);
            float[] uniqueBoundaryYs = SortAndDeduplicate(boundaryYs);

            int extraRows = uniqueBoundaryYs.Length + 1;
            int extraColumns = uniqueBoundaryXs.Length + 1;
            int subdivisions = FitSubdivisions(grid, extraRows, extraColumns);

            // If even the coarsest shared lattice exceeds the ushort vertex limit (e.g. many PartsSplitEffect contours),
            // let each tile tessellate against the global grid lines plus its own bounds instead of dropping targets.
            if (!FitsIndices(grid, subdivisions, extraRows, extraColumns))
            {
                return null;
            }

