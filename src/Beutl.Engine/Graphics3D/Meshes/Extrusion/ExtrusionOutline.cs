using System.Diagnostics;
using System.Numerics;
using System.Runtime.InteropServices;
using Beutl.Graphics;
using SkiaSharp;

namespace Beutl.Graphics3D.Meshes;

/// <summary>
/// A closed ring of an <see cref="ExtrusionOutline"/>: the <see cref="Count"/> points of
/// <see cref="ExtrusionOutline.Points"/> from <see cref="Start"/>, the last one joined back to the first.
/// </summary>
/// <param name="Start">The index of the ring's first point.</param>
/// <param name="Count">The number of points in the ring.</param>
/// <param name="IsHole">Whether the ring bounds a hole in the area of the outer ring before it.</param>
internal readonly record struct ExtrusionRing(int Start, int Count, bool IsHole);

/// <summary>
/// An edge from one point of an outline to another, as the tables of edges hold it.
/// </summary>
/// <remarks>
/// The two numbers are not packed into a <see cref="long"/>, whose hash code is one half exclusive-or the other.
/// The edges of a ring join points numbered next to each other, so the thousands of edges a long ring has would
/// share about a dozen hash codes.
/// </remarks>
/// <param name="From">The number of the point the edge starts at.</param>
/// <param name="To">The number of the point the edge ends at.</param>
internal readonly record struct ExtrusionEdge(int From, int To)
{
    /// <summary>
    /// Gets the same edge run the other way.
    /// </summary>
    public ExtrusionEdge Reversed => new(To, From);
}

/// <summary>
/// The area a path fills, as closed polyline rings and triangles that cover the area, in the path's
/// coordinates.
/// </summary>
/// <remarks>
/// <para>
/// Every ring runs with the filled area on its left as seen on the canvas (+Y down): outer rings run
/// counter-clockwise and holes clockwise, so the shoelace sum of x_i * y_(i+1) - x_(i+1) * y_i is negative for
/// an outer ring and positive for a hole. Every triangle runs counter-clockwise, like an outer ring.
/// </para>
/// <para>
/// Rings cross neither each other nor themselves, but they may touch at a point. Each outer ring is
/// triangulated together with its holes and uses only their points, and the triangulation is conforming:
/// every ring edge is the edge of exactly one triangle and no point lies inside a triangle edge, so walls
/// built on the ring edges close the solid without T-junctions.
/// </para>
/// </remarks>
internal sealed class ExtrusionOutline
{
    /// <summary>
    /// The largest distance, in path units, between a curve and the polyline that replaces it when no other is
    /// given.
    /// </summary>
    public const float DefaultTolerance = 0.1f;

    // A curve is halved at most this many times, which bounds the work for one that cannot meet the tolerance.
    private const int MaxSubdivisionDepth = 16;

    // A ring whose area is below this fraction of its squared extent is a sliver of rounding, not a shape.
    private const double NegligibleAreaRatio = 1e-9;

    // Points closer than this fraction of the largest coordinate to a ring or an edge count as touching it:
    // a union can place a point where two rings touch a few float steps off the other ring's edge.
    private const double TouchTolerance = 1e-6;

    private ExtrusionOutline(Vector2[] points, ExtrusionRing[] rings, int[] triangles, Rect bounds)
    {
        Points = points;
        Rings = rings;
        Triangles = triangles;
        Bounds = bounds;
    }

    /// <summary>
    /// Gets the points of all rings, ring after ring. The band of a bevel can have points after them that lie
    /// inside it, on no ring. The array is shared; do not modify it.
    /// </summary>
    public Vector2[] Points { get; }

    /// <summary>
    /// Gets the rings, each outer ring followed by its holes. The array is shared; do not modify it.
    /// </summary>
    public ExtrusionRing[] Rings { get; }

    /// <summary>
    /// Gets the triangles as triplets of indices into <see cref="Points"/>. The array is shared; do not modify
    /// it.
    /// </summary>
    public int[] Triangles { get; }

    /// <summary>
    /// Gets the bounds of <see cref="Points"/>.
    /// </summary>
    public Rect Bounds { get; }

    /// <summary>
    /// Creates this outline with other triangles, which may use points inside it that belong to no ring.
    /// </summary>
    /// <param name="points">The points of the rings as they are, followed by the points inside.</param>
    /// <param name="triangles">The triangles on <paramref name="points"/>. They cover the same area.</param>
    internal ExtrusionOutline WithPointsInside(Vector2[] points, int[] triangles)
    {
        return new ExtrusionOutline(points, Rings, triangles, Bounds);
    }

    /// <summary>
    /// Creates the outline of the area <paramref name="path"/> fills.
    /// </summary>
    /// <param name="path">The path. Open contours are closed, as filling does, and an inverse fill type is read as its
    /// plain counterpart, since the area outside a path has no outline.</param>
    /// <param name="tolerance">The largest distance between a curve and the polyline that replaces it.</param>
    /// <returns>The outline, or null when the path fills nothing.</returns>
    public static ExtrusionOutline? Create(SKPath path, float tolerance = DefaultTolerance)
    {
        ArgumentNullException.ThrowIfNull(path);
        return Create([path], tolerance);
    }

    /// <summary>
    /// Creates the outline of the area <paramref name="paths"/> fill together, each by its own rule.
    /// </summary>
    /// <param name="paths">The paths, read as <see cref="Create(SKPath, float)"/> reads one.</param>
    /// <param name="tolerance">The largest distance between a curve and the polyline that replaces it.</param>
    /// <returns>The outline, or null when the paths fill nothing.</returns>
    public static ExtrusionOutline? Create(IReadOnlyList<SKPath> paths, float tolerance = DefaultTolerance)
    {
        ArgumentNullException.ThrowIfNull(paths);
        if (!(tolerance > 0) || !float.IsFinite(tolerance))
            throw new ArgumentOutOfRangeException(nameof(tolerance), tolerance, "The tolerance must be positive and finite.");

        // Triangulating paths that may still cross would give overlapping or missing faces.
        return PathUnion.Unite(paths, tolerance) is { } rings ? Build(rings) : null;
    }

    /// <summary>
    /// Creates the outline of the area <paramref name="path"/> fills, whose contours cross neither each other nor
    /// themselves, as those a path operation returns do not.
    /// </summary>
    internal static ExtrusionOutline? CreateFromResolved(SKPath path)
    {
        return Build(Flatten(path, DefaultTolerance));
    }

    /// <summary>
    /// Replaces every contour of <paramref name="path"/> with a polyline that starts at the contour's start and
    /// ends at its end, whose points lie on the path, and from which no point of the path lies farther than
    /// <paramref name="tolerance"/>. Every polyline is closed implicitly and has no consecutive duplicate points.
    /// </summary>
    /// <remarks>Skia keeps no path with a point that is not finite, so every point here is finite.</remarks>
    internal static List<Vector2[]> Flatten(SKPath path, float tolerance)
    {
        var contours = new List<Vector2[]>();
        var current = new List<Vector2>();
        using SKPath.RawIterator iterator = path.CreateRawIterator();
        Span<SKPoint> points = stackalloc SKPoint[4];
        SKPathVerb verb;
        while ((verb = iterator.Next(points)) != SKPathVerb.Done)
        {
            switch (verb)
            {
                case SKPathVerb.Move:
                    EndContour(current, contours);
                    Append(current, Point(points[0]));
                    break;
                case SKPathVerb.Line:
                    Append(current, Point(points[1]));
                    break;
                case SKPathVerb.Quad:
                    AppendConic(current, Point(points[0]), Point(points[1]), Point(points[2]), 1, tolerance, 0);
                    break;
                case SKPathVerb.Conic:
                    AppendConic(current, Point(points[0]), Point(points[1]), Point(points[2]),
                        iterator.ConicWeight(), tolerance, 0);
                    break;
                case SKPathVerb.Cubic:
                    AppendCubic(current, Point(points[0]), Point(points[1]), Point(points[2]), Point(points[3]),
                        tolerance, 0);
                    break;
                case SKPathVerb.Close:
                    EndContour(current, contours);
                    break;
            }
        }

        EndContour(current, contours);
        return contours;

        static DPoint Point(SKPoint point) => new(point.X, point.Y);
    }

    // Halves the conic until each piece lies within the tolerance of its chord. A point of the piece is
    // A * P0 + B * P2 + G * P1 with weights that sum to 1, so it differs from the point
    // (A + G / 2) * P0 + (B + G / 2) * P2 of the chord by G * (P1 - (P0 + P2) / 2), and G peaks at w / (1 + w).
    // A quadratic is the conic with w = 1.
    private static void AppendConic(List<Vector2> output, DPoint p0, DPoint p1, DPoint p2, double w, double tolerance, int depth)
    {
        double distance = w / (1 + w) * (p1 - (p0 + p2) * 0.5).Length;
        if (depth >= MaxSubdivisionDepth || distance <= tolerance)
        {
            Append(output, p2);
            return;
        }

        // The halves at t = 1/2 are conics again, with weight sqrt((1 + w) / 2), as in SkConic::chop.
        double scale = 1 / (1 + w);
        DPoint left = (p0 + p1 * w) * scale;
        DPoint right = (p1 * w + p2) * scale;
        DPoint middle = (left + right) * 0.5;
        double weight = Math.Sqrt(0.5 + w * 0.5);
        AppendConic(output, p0, left, middle, weight, tolerance, depth + 1);
        AppendConic(output, middle, right, p2, weight, tolerance, depth + 1);
    }

    // Halves the cubic until each piece lies within the tolerance of its chord. B(t) - L(t), with L(t) the point
    // (1 - t) * P0 + t * P3 of the chord, is t * (1 - t) * ((1 - t) * U + t * V) for U = 3 * P1 - 2 * P0 - P3 and
    // V = 3 * P2 - P0 - 2 * P3, so no point of the piece is farther than max(|U|, |V|) / 4 from the chord.
    private static void AppendCubic(List<Vector2> output, DPoint p0, DPoint p1, DPoint p2, DPoint p3, double tolerance, int depth)
    {
        DPoint u = p1 * 3 - p0 * 2 - p3;
        DPoint v = p2 * 3 - p0 - p3 * 2;
        if (depth >= MaxSubdivisionDepth
            || Math.Max(u.LengthSquared, v.LengthSquared) <= 16 * tolerance * tolerance)
        {
            Append(output, p3);
            return;
        }

        DPoint p01 = (p0 + p1) * 0.5;
        DPoint p12 = (p1 + p2) * 0.5;
        DPoint p23 = (p2 + p3) * 0.5;
        DPoint p012 = (p01 + p12) * 0.5;
        DPoint p123 = (p12 + p23) * 0.5;
        DPoint middle = (p012 + p123) * 0.5;
        AppendCubic(output, p0, p01, p012, middle, tolerance, depth + 1);
        AppendCubic(output, middle, p123, p23, p3, tolerance, depth + 1);
    }

    private static void Append(List<Vector2> output, DPoint point)
    {
        Append(output, new Vector2((float)point.X, (float)point.Y));
    }

    private static void Append(List<Vector2> output, Vector2 point)
    {
        if (output.Count == 0 || output[^1] != point)
            output.Add(point);
    }

    private static void EndContour(List<Vector2> current, List<Vector2[]> contours)
    {
        if (current.Count > 1 && current[^1] == current[0])
            current.RemoveAt(current.Count - 1);
        if (current.Count > 0)
            contours.Add([.. current]);
        current.Clear();
    }

    internal static void AppendContour(SKPathBuilder builder, ReadOnlySpan<Vector2> points, bool closed = true)
    {
        builder.MoveTo(points[0].X, points[0].Y);
        for (int i = 1; i < points.Length; i++)
            builder.LineTo(points[i].X, points[i].Y);
        if (closed)
            builder.Close();
    }

    /// <summary>
    /// Adds the contours of <paramref name="resolved"/> to <paramref name="builder"/>, each turned so that the
    /// filled area is on its left.
    /// </summary>
    /// <remarks>
    /// Under the winding rule the contours then fill what <paramref name="resolved"/> fills, and paths added one
    /// after another fill all that any of them does: every one winds the same way around its area.
    /// </remarks>
    /// <param name="builder">The builder of a path filled by the winding rule.</param>
    /// <param name="resolved">A path of lines whose contours cross neither each other nor themselves.</param>
    internal static void AppendTurned(SKPathBuilder builder, SKPath resolved)
    {
        List<Ring> rings = CreateRings(Flatten(resolved, DefaultTolerance), out double touchDistance);
        Classify(rings, touchDistance);
        foreach (Ring ring in rings)
            AppendContour(builder, CollectionsMarshal.AsSpan(ring.Points));
    }

    private static ExtrusionOutline? Build(List<Vector2[]> contours)
    {
        List<Ring> rings = CreateRings(contours, out double touchDistance);
        return rings.Count == 0 ? null : Build(rings, touchDistance, bandRings: null);
    }

    // The contours that enclose an area, without the points that are in line with their neighbours.
    private static List<Ring> CreateRings(List<Vector2[]> contours, out double touchDistance)
    {
        var rings = new List<Ring>(contours.Count);
        double scale = 1;
        foreach (Vector2[] contour in contours)
        {
            List<Vector2> ringPoints = RemoveCollinearPoints(contour);
            if (ringPoints.Count < 3)
                continue;

            var ring = new Ring(ringPoints);
            if (Math.Abs(ring.Area) <= NegligibleAreaRatio * ring.Extent * ring.Extent)
                continue;

            rings.Add(ring);
            scale = Math.Max(scale, ring.MaxAbsoluteCoordinate);
        }

        touchDistance = scale * TouchTolerance;
        return rings;
    }

    /// <summary>
    /// Creates the outline of the band between two outlines: the area of <paramref name="outer"/> that
    /// <paramref name="inner"/>, which lies inside it, leaves.
    /// </summary>
    /// <remarks>
    /// The band's rings are the rings of both outlines, point for point, and its triangles use only those points.
    /// A mesh on the band therefore meets the walls on <paramref name="outer"/> and the faces of
    /// <paramref name="inner"/> edge to edge. Each triangle has a point of both outlines wherever the points allow
    /// one, so the band spans from one outline to the other and not along either.
    /// </remarks>
    /// <param name="outer">The outline the band is cut from.</param>
    /// <param name="inner">An outline inside <paramref name="outer"/> that touches none of its rings.</param>
    /// <param name="innerRings">For each ring of the band, whether it is a ring of <paramref name="inner"/>.</param>
    /// <returns>
    /// The band, or null when <paramref name="inner"/> does not lie inside <paramref name="outer"/> clear of its
    /// rings, or the band cannot be triangulated on the points of the two.
    /// </returns>
    internal static ExtrusionOutline? CreateBand(ExtrusionOutline outer, ExtrusionOutline inner, out bool[] innerRings)
    {
        ArgumentNullException.ThrowIfNull(outer);
        ArgumentNullException.ThrowIfNull(inner);
        innerRings = [];

        // A point of both would be one point of the band, which could not tell the outlines apart there.
        var outerPoints = new HashSet<Vector2>(outer.Points);
        foreach (Vector2 point in inner.Points)
        {
            if (outerPoints.Contains(point))
                return null;
        }

        // The rings go in as they are: a point dropped here would be missing where the band meets the walls.
        var rings = new List<Ring>(outer.Rings.Length + inner.Rings.Length);
        double scale = 1;
        foreach ((ExtrusionOutline outline, bool isInner) in new[] { (outer, false), (inner, true) })
        {
            foreach (ExtrusionRing ring in outline.Rings)
            {
                var bandRing = new Ring([.. outline.Points.AsSpan(ring.Start, ring.Count)])
                {
                    IsInner = isInner,
                    // The band lies inside the outer outline and outside the inner one.
                    IsHoleOfBand = ring.IsHole != isInner,
                };
                rings.Add(bandRing);
                scale = Math.Max(scale, bandRing.MaxAbsoluteCoordinate);
            }
        }

        var flags = new List<bool>(rings.Count);
        ExtrusionOutline? band = Build(rings, scale * TouchTolerance, flags);
        if (band != null)
            innerRings = [.. flags];
        return band;
    }

    // Triangulates the rings. With bandRings they are the rings of a band, which must come out as they went in and
    // nested as the band nests them: bandRings then receives, for each ring of the result, whether it is a ring of
    // the inner outline, and anything else gives null.
    private static ExtrusionOutline? Build(List<Ring> rings, double touchDistance, List<bool>? bandRings)
    {
        Classify(rings, touchDistance);
        if (bandRings != null)
        {
            foreach (Ring ring in rings)
            {
                if (ring.IsHole != ring.IsHoleOfBand)
                    return null;
            }
        }

        var points = new List<Vector2>();
        var outlineRings = new List<ExtrusionRing>();
        var triangles = new List<int>();
        foreach (Ring ring in rings)
        {
            if (ring.IsHole)
                continue;

            var polygon = new Polygon(ring, touchDistance);
            polygon.Triangulate();
            if (bandRings == null)
            {
                polygon.AppendTo(points, outlineRings, triangles);
                continue;
            }

            // Turning edges keeps a triangulation closed by its rings, and relies on it being so.
            if (!polygon.IsClosedByItsRings())
                return null;

            polygon.SpanSides();
            int first = outlineRings.Count;
            polygon.AppendTo(points, outlineRings, triangles);
            if (outlineRings.Count != first + 1 + ring.Holes.Count)
                return null;

            for (int i = 0; i <= ring.Holes.Count; i++)
            {
                Ring source = i == 0 ? ring : ring.Holes[i - 1];
                // A ring that gained a point touches another, which the walls and the faces on it would not know.
                if (outlineRings[first + i].Count != source.Points.Count)
                    return null;

                bandRings.Add(source.IsInner);
            }
        }

        if (triangles.Count == 0)
            return null;

        float minX = float.PositiveInfinity, minY = float.PositiveInfinity;
        float maxX = float.NegativeInfinity, maxY = float.NegativeInfinity;
        foreach (Vector2 point in points)
        {
            minX = Math.Min(minX, point.X);
            minY = Math.Min(minY, point.Y);
            maxX = Math.Max(maxX, point.X);
            maxY = Math.Max(maxY, point.Y);
        }

        return new ExtrusionOutline(
            [.. points], [.. outlineRings], [.. triangles], new Rect(minX, minY, maxX - minX, maxY - minY));
    }

    // Drops the points earcut's FilterPoints would drop before clipping: repeats of the next point and points in
    // line with both neighbours, by the same expression, so a ring keeps only the points earcut keeps.
    private static List<Vector2> RemoveCollinearPoints(Vector2[] contour)
    {
        var result = new List<Vector2>(contour.Length);
        foreach (Vector2 point in contour)
        {
            while (result.Count >= 2 && Area(result[^2], result[^1], point) == 0)
                result.RemoveAt(result.Count - 1);
            if (result.Count == 0 || result[^1] != point)
                result.Add(point);
        }

        bool removed = true;
        while (removed && result.Count >= 3)
        {
            removed = false;
            if (result[^1] == result[0] || Area(result[^2], result[^1], result[0]) == 0)
            {
                result.RemoveAt(result.Count - 1);
                removed = true;
            }
            else if (Area(result[^1], result[0], result[1]) == 0)
            {
                result.RemoveAt(0);
                removed = true;
            }
        }

        return result;
    }

    // Earcut's area: zero when the three points are in line.
    internal static double Area(Vector2 p, Vector2 q, Vector2 r)
    {
        return ((double)q.Y - p.Y) * ((double)r.X - q.X) - ((double)q.X - p.X) * ((double)r.Y - q.Y);
    }

    // Twice the signed area of the triangle: positive when it runs clockwise on the canvas.
    private static double Cross(Vector2 a, Vector2 b, Vector2 c)
    {
        return ((double)b.X - a.X) * ((double)c.Y - a.Y) - ((double)b.Y - a.Y) * ((double)c.X - a.X);
    }

    // Sets each ring's nesting depth and the nearest ring around it, and turns the rings so that the filled
    // area is on their left. The rings do not cross, so the ones around a ring are nested in each other.
    private static void Classify(List<Ring> rings, double touchDistance)
    {
        // The rings around a ring are larger, so they come before it.
        rings.Sort(static (a, b) => Math.Abs(b.Area).CompareTo(Math.Abs(a.Area)));
        for (int i = 0; i < rings.Count; i++)
        {
            Ring ring = rings[i];
            for (int j = 0; j < i; j++)
            {
                Ring other = rings[j];
                if (Math.Abs(other.Area) > Math.Abs(ring.Area)
                    && other.BoundsContain(ring)
                    && Contains(other, ring, touchDistance))
                {
                    ring.Depth++;
                    // The later a ring around it comes, the smaller and nearer it is.
                    ring.Parent = other;
                }
            }

            if (ring.IsHole)
            {
                Debug.Assert(ring.Parent is { IsHole: false });
                ring.Parent!.Holes.Add(ring);
            }

            // Outer rings run counter-clockwise on the canvas, where the shoelace sum is negative.
            if (ring.IsHole == ring.Area < 0)
                ring.Reverse();
        }
    }

    // Whether the ring lies inside the container. They do not cross, so any point of the ring off the
    // container's boundary decides; a point where they touch decides nothing and is skipped.
    private static bool Contains(Ring container, Ring ring, double touchDistance)
    {
        List<Vector2> points = ring.Points;
        foreach (Vector2 point in points)
        {
            if (container.Locate(new DPoint(point.X, point.Y), touchDistance) is { } inside)
                return inside;
        }

        // Every point touches the container, as a hole whose corners touch each side of a square does, so the
        // middle of an edge decides.
        for (int i = 0; i < points.Count; i++)
        {
            Vector2 a = points[i];
            Vector2 b = points[(i + 1) % points.Count];
            if (container.Locate(new DPoint(((double)a.X + b.X) / 2, ((double)a.Y + b.Y) / 2), touchDistance) is { } inside)
                return inside;
        }

        return false;
    }

