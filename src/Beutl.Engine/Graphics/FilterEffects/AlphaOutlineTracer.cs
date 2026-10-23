using System.Buffers;
using System.Numerics;
using Beutl.Collections.Pooled;
using Beutl.Media;

namespace Beutl.Graphics.Effects;

/// <summary>
/// Traces the outlines of the content in a bitmap's alpha at sub-pixel precision.
/// </summary>
/// <remarks>
/// <para>
/// An outline runs where the edge pixels are half covered. Marching squares over the alpha places each crossing by
/// linear interpolation between pixel centres, so a curve or a slanted side comes out as a smooth line rather than in
/// whole-pixel steps. An edge pixel's alpha is measured against the highest alpha next to it, so a semi-transparent
/// shape is outlined at its own edge, and a pixel that does not touch the background is inside whatever its alpha,
/// so a shape is never cut along its own semi-transparent parts. Alpha below about 3 % is background, and an island
/// or hole smaller than a square pixel is left out.
/// </para>
/// <para>
/// Half coverage also cuts a sharp corner back, which a mitered pen would draw as a bevel, so where two straight
/// sides meet across such a cut, the corner is put back where they meet. Each outline is then simplified to within a
/// tenth of a pixel.
/// </para>
/// <para>
/// This is the outline to draw: to stroke, fill or extrude the content's visible edge, as <see cref="StrokeEffect"/>
/// and <see cref="FlatShadow"/> do. <see cref="ContourTracer"/> instead follows the pixels whose alpha is above zero
/// in whole-pixel steps, with the hierarchy of holes, for telling which pixels belong to which part.
/// </para>
/// </remarks>
public static class AlphaOutlineTracer
{
    // An alpha below this is background: about 3 %, so the faintest fringe of a blur or a stray dithered pixel does
    // not outline anything. A pixel is never measured against less than twice this, which keeps an 8-bit fringe
    // from being stretched into noise.
    internal const int BackgroundAlpha = 8;

    // The crossing level on the 0-255 scale of the normalized alpha.
    private const float Level = 127.5f;

    // How far the simplified outline may stray from the traced one, in pixels.
    private const float Tolerance = 0.1f;

    // Corners are found on a coarser simplification, which keeps an anti-aliased side one segment even where the
    // crossings wobble: interpolation puts them up to a tenth of a pixel either side of a side drawn with smooth
    // coverage, and further where the source was drawn with four coverage samples.
    private const float CornerTolerance = 0.25f;

    // A corner is where two sides at least this long meet, turning by between the two angles. A curve gentle enough
    // to simplify into sides that long, with a radius of eight pixels or more, turns less than the smaller angle
    // between them.
    private const float CornerSideLength = 4f;
    private static readonly float s_cornerMinTurnCos = MathF.Cos(40f * MathF.PI / 180f);
    private static readonly float s_cornerMaxTurnCos = MathF.Cos(165f * MathF.PI / 180f);

    // Half coverage cuts a sharp corner back to where it is narrower than about half a pixel: some 0.3 px at a
    // right angle and further as it sharpens, in proportion to one over the tangent of half the inside angle, more
    // again with four coverage samples. A corner is put back when the outline comes within this cut over that
    // tangent of where the sides meet, which a corner rounded with a radius over about two and a half pixels at a
    // right angle, or one and a half at a star's point, does not; and when everything the outline does between the
    // sides keeps to one of them or stays within the reach of a corner of this radius.
    private const float CornerCut = 1f;
    private const float CornerRadius = 1.5f;
    private const float CornerMaxReach = 8f;
    private const float CornerOvershoot = 0.25f;

    // How far a point may stray from a side's fitted line and still keep to it: the crossings' wobble after
    // averaging, with four-sample coverage, and the fit's own error. The cut above is what tells a rounded corner.
    private const float CornerSideTolerance = 0.4f;

    // An island or hole smaller than this, in square pixels, is a single stray pixel: outlining it would draw a
    // ring the size of the pen.
    private const float MinArea = 1f;

    private const int Top = 0;
    private const int Right = 1;
    private const int Bottom = 2;
    private const int Left = 3;

    // The sides a contour enters a cell through, by case: bit 8 is the top-left corner inside, 4 top-right,
    // 2 bottom-right and 1 bottom-left. Two entries means two pieces.
    private static readonly int[][] s_entries =
    [
        [], [Left], [Bottom], [Left], [Right], [Left, Right], [Bottom], [Left],
        [Top], [Top], [Top, Bottom], [Top], [Right], [Right], [Bottom], [],
    ];

    /// <summary>Traces the outlines of the content in a bitmap's alpha.</summary>
    /// <param name="bitmap">
    /// The bitmap to trace. A color type other than <see cref="BitmapColorType.Alpha8"/> is converted to it first.
    /// </param>
    /// <returns>
    /// One closed polygon per outline, its last point joining its first, in the bitmap's pixel space, where (0, 0) is
    /// the top-left corner of the first pixel. Outer outlines run clockwise on screen and holes counter-clockwise, so
    /// filling them with the non-zero rule fills the content. Empty when the bitmap has no content.
    /// </returns>
    /// <exception cref="ArgumentNullException"><paramref name="bitmap"/> is <see langword="null"/>.</exception>
    public static IReadOnlyList<Point[]> Trace(Bitmap bitmap)
    {
        ArgumentNullException.ThrowIfNull(bitmap);
        if (bitmap.ColorType == BitmapColorType.Alpha8)
            return TraceAlpha8(bitmap);

        using Bitmap alpha = bitmap.Convert(BitmapColorType.Alpha8);
        return TraceAlpha8(alpha);
    }

    private static List<Point[]> TraceAlpha8(Bitmap bitmap)
    {
        var result = new List<Point[]>();
        int width = bitmap.Width;
        int height = bitmap.Height;
        if (width <= 0 || height <= 0)
            return result;

        // One sample per pixel centre, with a ring of background around the bitmap so every contour closes.
        int columns = width + 2;
        int rows = height + 2;
        int horizontalEdges = (columns - 1) * rows;
        int edgeCount = horizontalEdges + columns * (rows - 1);
        int visitedWords = (edgeCount + 63) / 64;
        byte[] levels = ArrayPool<byte>.Shared.Rent(columns * rows);
        ulong[] visited = ArrayPool<ulong>.Shared.Rent(visitedWords);
        ContourBuffers? buffers = null;
        try
        {
            FillLevels(bitmap, levels, columns, rows);
            Array.Clear(visited, 0, visitedWords);
            var field = new Field(levels, columns, horizontalEdges, visited);
            var points = new List<Vector2>();
            for (int j = 0; j < rows - 1; j++)
            {
                ReadOnlySpan<byte> top = levels.AsSpan(j * columns, columns);
                ReadOnlySpan<byte> bottom = levels.AsSpan((j + 1) * columns, columns);
                int i = 0;
                while (i < columns - 1)
                {
                    // Skip the cells up to the first sample, in either row, that leaves a run of background or of
                    // solid content.
                    byte value = top[i];
                    if (value is 0 or 255 && bottom[i] == value)
                    {
                        int next = Math.Min(Differs(top, i + 1, value), Differs(bottom, i + 1, value)) - 1;
                        if (next > i)
                        {
                            i = next;
                            continue;
                        }
                    }

                    int shape = field.Case(i, j);
                    if (shape is not (0 or 15))
                    {
                        foreach (int entry in s_entries[shape])
                        {
                            if (field.IsVisited(field.Edge(i, j, entry)))
                                continue;

                            points.Clear();
                            field.Follow(i, j, entry, points);
                            if (Finish(points, buffers ??= new ContourBuffers()) is { } polygon)
                                result.Add(polygon);
                        }
                    }

                    i++;
                }
            }
        }
        finally
        {
            buffers?.Dispose();
            ArrayPool<byte>.Shared.Return(levels);
            ArrayPool<ulong>.Shared.Return(visited);
        }

        return result;
    }

    // The index of the first sample from start on that is not the value, or the row's length.
    private static int Differs(ReadOnlySpan<byte> samples, int start, byte value)
    {
        int index = samples.Slice(start).IndexOfAnyExcept(value);
        return index < 0 ? samples.Length : start + index;
    }

    // Fills the samples with the alpha normalized against its neighbourhood, 0 to 255: the background ring and
    // transparent pixels are 0, opaque pixels and pixels clear of the background are 255.
    private static void FillLevels(Bitmap bitmap, byte[] levels, int columns, int rows)
    {
        int width = columns - 2;
        int height = rows - 2;
        levels.AsSpan(0, columns).Clear();
        levels.AsSpan((rows - 1) * columns, columns).Clear();
        ReadOnlySpan<byte> above = default;
        ReadOnlySpan<byte> row = bitmap.GetRow(0);
        for (int y = 0; y < height; y++)
        {
            ReadOnlySpan<byte> below = y < height - 1 ? bitmap.GetRow(y + 1) : default;
            Span<byte> samples = levels.AsSpan((y + 1) * columns, columns);
            samples[0] = 0;
            samples[columns - 1] = 0;
            row.CopyTo(samples.Slice(1));
            // Only a partly covered pixel needs its neighbourhood.
            int x = 0;
            while (row.Slice(x).IndexOfAnyExcept((byte)0, (byte)255) is >= 0 and var offset)
            {
                x += offset;
                samples[x + 1] = EdgeLevel(row[x], x, width, above, row, below);
                x++;
            }

            above = row;
            row = below;
        }

        // The row spans borrow the bitmap's native pixel storage.
        GC.KeepAlive(bitmap);
    }

    private static byte EdgeLevel(
        int alpha, int x, int width, ReadOnlySpan<byte> above, ReadOnlySpan<byte> row, ReadOnlySpan<byte> below)
    {
        int min = 255;
        int max = 0;
        // Whatever lies outside the bitmap is background.
        if (above.IsEmpty || below.IsEmpty || x == 0 || x == width - 1)
            min = 0;

        int from = Math.Max(x - 1, 0);
        int to = Math.Min(x + 1, width - 1);
        for (int k = from; k <= to; k++)
        {
            if (!above.IsEmpty)
                Include(above[k], ref min, ref max);
            Include(row[k], ref min, ref max);
            if (!below.IsEmpty)
                Include(below[k], ref min, ref max);
        }

        if (alpha >= BackgroundAlpha && min >= BackgroundAlpha)
            return 255;

        return (byte)MathF.Round(alpha * 255f / Math.Max(max, 2 * BackgroundAlpha));

        static void Include(int value, ref int min, ref int max)
        {
            if (value < min) min = value;
            if (value > max) max = value;
        }
    }

    private static Point[]? Finish(List<Vector2> points, ContourBuffers buffers)
    {
        if (points.Count < 3 || MathF.Abs(SignedArea(points)) < MinArea)
            return null;

        Smooth(points);
        RestoreCorners(points, buffers);
        PooledList<int> kept = Simplify(points, Tolerance, buffers.Anchors.Span, buffers);
        if (kept.Count < 3)
            return null;

        var polygon = new Point[kept.Count];
        for (int k = 0; k < kept.Count; k++)
            polygon[k] = new Point(points[kept[k]].X, points[kept[k]].Y);

        return polygon;
    }

    // The area, positive for a contour that runs clockwise on screen. It is measured from the contour's first point
    // and summed in double: products of coordinates thousands of pixels from the origin outgrow a float's precision
    // and would round a small contour's area away.
    private static float SignedArea(List<Vector2> points)
    {
        Vector2 origin = points[0];
        double sum = 0;
        Vector2 previous = points[^1] - origin;
        foreach (Vector2 point in points)
        {
            Vector2 current = point - origin;
            sum += (double)previous.X * current.Y - (double)current.X * previous.Y;
            previous = current;
        }

        return (float)(sum / 2);
    }

    // Averages each point with its neighbours, weighted 1, 2, 1: cancels the alternating error of crossings on
    // the two grid directions while moving a curve by a few hundredths of a pixel.
    private static void Smooth(List<Vector2> points)
    {
        int count = points.Count;
        Vector2 first = points[0];
        Vector2 previous = points[count - 1];
        for (int k = 0; k < count; k++)
        {
            Vector2 current = points[k];
            Vector2 next = k + 1 < count ? points[k + 1] : first;
            points[k] = (previous + 2 * current + next) / 4;
            previous = current;
        }
    }

    // Douglas-Peucker on a closed contour, returning the indices it keeps in order. It runs between the anchors,
    // or else between the leftmost point and the point farthest from it, which any simplification keeps.
    private static PooledList<int> Simplify(
        List<Vector2> points, float tolerance, scoped ReadOnlySpan<int> splits, ContourBuffers buffers)
    {
        int count = points.Count;
        Span<int> endpoints = stackalloc int[2];
        if (splits.IsEmpty)
        {
            int first = 0;
            for (int k = 1; k < count; k++)
            {
                if (points[k].X < points[first].X
                    || (points[k].X == points[first].X && points[k].Y < points[first].Y))
                {
                    first = k;
                }
            }

            int second = first;
            float farthest = -1;
            for (int k = 0; k < count; k++)
            {
                float distance = Vector2.DistanceSquared(points[k], points[first]);
                if (distance > farthest)
                {
                    farthest = distance;
                    second = k;
                }
            }

            endpoints[0] = Math.Min(first, second);
            endpoints[1] = Math.Max(first, second);
            splits = endpoints[..(first == second ? 1 : 2)];
        }

        Span<PointMark> marks = buffers.ResetMarks(count);
        var pending = buffers.Pending;
        for (int k = 0; k < splits.Length; k++)
        {
            marks[splits[k]] = PointMark.Keep;
            // Indices past the end wrap around, so each stretch is an increasing range.
            int end = k + 1 < splits.Length ? splits[k + 1] : splits[0] + count;
            pending.Push((splits[k], end));
        }

        float limit = tolerance * tolerance;
        while (pending.Count > 0)
        {
            (int start, int end) = pending.Pop();
            if (end - start < 2)
                continue;

            Vector2 a = points[start % count];
            Vector2 b = points[end % count];
            float worst = limit;
            int split = -1;
            for (int k = start + 1; k < end; k++)
            {
                float distance = SegmentDistanceSquared(points[k % count], a, b);
                if (distance > worst)
                {
                    worst = distance;
                    split = k;
                }
            }

            if (split < 0)
                continue;

            marks[split % count] = PointMark.Keep;
            pending.Push((start, split));
            pending.Push((split, end));
        }

        var result = buffers.Kept;
        result.Clear();
        for (int k = 0; k < count; k++)
        {
            int index = (splits[0] + k) % count;
            if (marks[index] == PointMark.Keep)
                result.Add(index);
        }

        return result;
    }
