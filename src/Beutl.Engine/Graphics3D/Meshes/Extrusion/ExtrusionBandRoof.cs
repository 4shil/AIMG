using System.Numerics;

namespace Beutl.Graphics3D.Meshes;

/// <summary>
/// The band of a bevel where the bevels of an outline's edges meet before they reach their full size: the band
/// with the points of an <see cref="ExtrusionRoof"/> inside it, and a height for each of its points.
/// </summary>
/// <remarks>
/// <para>
/// A band has points on the outline, at height zero, and on the inner outline, at the bevel's size. That is all a
/// bevel needs where the inner outline runs along the outline. Where a part of the outline is narrower than twice
/// the size there is no inner outline, and the bevels of its two sides meet in a ridge below the full size. The
/// ridge's points come from the roof, and so do the creases between the bevels of neighbouring edges, which
/// become edges of the band's triangles.
/// </para>
/// <para>
/// Only the inside of the band changes: a point goes into a triangle or onto an edge between two triangles, and an
/// edge between two triangles is turned. The rings and the edges along them stay, so the band still meets the
/// walls and the flat face point for point, whatever the roof gives.
/// </para>
/// </remarks>
internal sealed class ExtrusionBandRoof
{
    // A triangle whose slope is off a bevel's by more than this share is no slope of a bevel: it lies along the
    // outline where the band should cross to the inner outline, it has no inner outline to cross to, or it crosses
    // to a part of the inner outline that belongs to other edges.
    private const double SlopeTolerance = 0.1;

    // The share of the roof's scale within which two points are one.
    private const double Tolerance = 2e-3;

    private ExtrusionBandRoof(ExtrusionOutline band, float[] heights, (Vector2[] Slopes, int[] Groups) corners)
    {
        Band = band;
        Heights = heights;
        Slopes = corners.Slopes;
        CornerSlopes = corners.Groups;
    }

    /// <summary>Gets the band: the rings it had, and after their points the ones inside it.</summary>
    public ExtrusionOutline Band { get; }

    /// <summary>Gets the height of each point of <see cref="Band"/>: how far inside the outline the bevel reaches
    /// it, from zero on the outline to the size on the inner outline.</summary>
    public float[] Heights { get; }

    /// <summary>
    /// Gets the slopes at the points inside the band: how the height rises per unit of distance, for the triangles
    /// around a point that rise the same way.
    /// </summary>
    public Vector2[] Slopes { get; }

    /// <summary>
    /// Gets, for each corner of each triangle of <see cref="Band"/>, the one of <see cref="Slopes"/> it takes, or
    /// -1 for a corner at a point of a ring.
    /// </summary>
    public int[] CornerSlopes { get; }

    /// <summary>
    /// Gives the parts of <paramref name="band"/> that need them the points of their roof.
    /// </summary>
    /// <param name="band">The band of a bevel.</param>
    /// <param name="ringsAreInner">For each ring of the band, whether it is a ring of the inner outline.</param>
    /// <param name="size">The bevel's size.</param>
    /// <returns>The band with its roof, or null when every part of the band slopes as a bevel does already, or
    /// no roof can be made.</returns>
    public static ExtrusionBandRoof? Create(ExtrusionOutline band, bool[] ringsAreInner, float size)
    {
        ArgumentNullException.ThrowIfNull(band);
        ArgumentNullException.ThrowIfNull(ringsAreInner);
        if (!(size > 0) || !float.IsFinite(size))
            return null;

        bool[]? selected = SelectRings(band, ringsAreInner, size);
        if (selected == null)
            return null;

        ExtrusionRoof? roof = ExtrusionRoof.Create(band, selected, size);
        // A part exactly twice the size wide has no node, and its bevels still meet: at the full size.
        if (roof == null || (roof.Nodes.Count == 0 && roof.Tops.Count == 0))
            return null;

        var heights = new List<float>(band.Points.Length + roof.Nodes.Count);
        for (int r = 0; r < band.Rings.Length; r++)
        {
            for (int i = 0; i < band.Rings[r].Count; i++)
                heights.Add(ringsAreInner[r] ? size : 0);
        }

        var mesh = new Mesh(band, heights, roof.Scale * Tolerance);
        mesh.Embed(roof, size);
        // Nothing of the roof found a place: the band is what it was.
        if (mesh.Points.Count == band.Points.Length)
            return null;

        mesh.JoinTouchingPoints();
        float[] allHeights = [.. heights];
        return new ExtrusionBandRoof(
            band.WithPointsInside([.. mesh.Points], [.. mesh.Triangles]),
            allHeights,
            mesh.CreateCornerSlopes(band.Points.Length, allHeights));
    }

    /// <summary>
    /// How the height rises across a triangle, per unit of distance on the canvas, or null for a triangle without
    /// area.
    /// </summary>
    public static (double X, double Y)? Rise(Vector2 a, Vector2 b, Vector2 c, double ha, double hb, double hc)
    {
        double ux = (double)b.X - a.X, uy = (double)b.Y - a.Y;
        double vx = (double)c.X - a.X, vy = (double)c.Y - a.Y;
        double determinant = (ux * vy) - (uy * vx);
        // Against the triangle's own size: the square of its longest side.
        double scale = Math.Max((ux * ux) + (uy * uy), (vx * vx) + (vy * vy));
        if (!(Math.Abs(determinant) > scale * 1e-9))
            return null;

        double p = hb - ha, q = hc - ha;
        return (((p * vy) - (q * uy)) / determinant, ((q * ux) - (p * vx)) / determinant);
    }

    // The outline's rings of the parts of the band that have a triangle which is no slope of a bevel. A part is an
    // outer ring of the outline with its holes and the inner outline's rings between them, which the triangles
    // join.
    private static bool[]? SelectRings(ExtrusionOutline band, bool[] ringsAreInner, float size)
    {
        Vector2[] points = band.Points;
        int[] triangles = band.Triangles;
        ExtrusionRing[] rings = band.Rings;
        var ringOf = new int[points.Length];
        for (int r = 0; r < rings.Length; r++)
            Array.Fill(ringOf, r, rings[r].Start, rings[r].Count);

        var parent = new int[rings.Length];
        for (int r = 0; r < parent.Length; r++)
            parent[r] = r;

        var outer = new bool[rings.Length];
        for (int r = 0; r < outer.Length; r++)
            outer[r] = !ringsAreInner[r];

        var flawed = new bool[rings.Length];
        bool any = false;
        // Against how deep the outline goes where the size is far beyond that, or a size large enough would pass
        // over every triangle of a small part.
        double scale = ExtrusionRoof.ScaleOf(band, outer, size);
        double negligible = scale * scale * 1e-4;
        for (int t = 0; t < triangles.Length; t += 3)
        {
            int a = triangles[t], b = triangles[t + 1], c = triangles[t + 2];
            int ra = Find(parent, ringOf[a]), rb = Find(parent, ringOf[b]), rc = Find(parent, ringOf[c]);
            if (ra != rb)
                parent[rb] = ra;
            rc = Find(parent, rc);
            if (rc != ra)
                parent[rc] = ra;

            double area = Math.Abs((((double)points[b].X - points[a].X) * ((double)points[c].Y - points[a].Y))
                - (((double)points[b].Y - points[a].Y) * ((double)points[c].X - points[a].X)));
            if (area < negligible)
                continue;

            (double X, double Y)? rise = Rise(
                points[a], points[b], points[c],
                ringsAreInner[ringOf[a]] ? size : 0, ringsAreInner[ringOf[b]] ? size : 0, ringsAreInner[ringOf[c]] ? size : 0);
            if (rise is not { } slope || Math.Abs(Math.Sqrt((slope.X * slope.X) + (slope.Y * slope.Y)) - 1) > SlopeTolerance)
            {
                flawed[ringOf[a]] = true;
                any = true;
            }
        }

        if (!any)
            return null;

        var flawedParts = new bool[rings.Length];
        for (int r = 0; r < rings.Length; r++)
        {
            if (flawed[r])
                flawedParts[Find(parent, r)] = true;
        }

        var selected = new bool[rings.Length];
        for (int r = 0; r < rings.Length; r++)
            selected[r] = !ringsAreInner[r] && flawedParts[Find(parent, r)];
        return selected;
    }

    private static int Find(int[] parent, int index)
    {
        while (parent[index] != index)
        {
            parent[index] = parent[parent[index]];
            index = parent[index];
        }

        return index;
    }

    // Mixed, so that the pairs of nearby numbers a band is made of do not share a few hash codes.
    private static long Key(int from, int to) => unchecked((((long)from << 32) | (uint)to) * -7046029254386353131L);

    internal static long Undirected(int a, int b) => a < b ? Key(a, b) : Key(b, a);

    // The band's triangles with their neighbours, which points go into and whose edges turn.
    private sealed class Mesh
    {
        private readonly List<float> _heights;
        private readonly double _near;

        // The corners of each triangle, three by three: counter-clockwise on the canvas, as the outline keeps
        // them.
        private readonly List<int> _corners;

        // The triangle across the edge that starts at each corner, or -1 where a ring runs along it.
        private readonly List<int> _neighbours;

        // A triangle at each point, or -1.
        private readonly List<int> _triangleAt;

        // The creases that are edges already, which no later crease may turn.
        private readonly HashSet<long> _creases = [];

        // Where rings touch, the next of the points at that place, in a circle: see PartTouchingPoints.
        private readonly Dictionary<int, int> _touching = [];

        // The point of the band each of those points stands in for.
        private readonly Dictionary<int, int> _joined = [];

        // The points by the cell of a grid they lie in: the first of a cell, and the next after each point.
        private readonly Dictionary<long, int> _firstInCell = [];
        private readonly List<int> _nextInCell;
        private readonly double _cellSize;

        private readonly List<int> _fan = [];
        private readonly List<(int Left, int Right)> _crossed = [];
        private readonly Queue<(int Left, int Right)> _toTurn = new();

        public Mesh(ExtrusionOutline band, List<float> heights, double near)
        {
            _heights = heights;
            _near = near;
            _cellSize = near * 4;
            Points = [.. band.Points];
            _corners = [.. band.Triangles];
            _neighbours = new List<int>(_corners.Count);
            _triangleAt = new List<int>(Points.Count);
            _nextInCell = new List<int>(Points.Count);
            for (int i = 0; i < Points.Count; i++)
            {
                _triangleAt.Add(-1);
                _nextInCell.Add(-1);
            }

            var edges = new Dictionary<long, int>(_corners.Count);
            for (int i = 0; i < _corners.Count; i++)
            {
                int t = i / 3;
                edges.TryAdd(Key(_corners[i], _corners[(t * 3) + ((i + 1) % 3)]), t);
                _triangleAt[_corners[i]] = t;
            }

            for (int i = 0; i < _corners.Count; i++)
            {
                int t = i / 3;
                _neighbours.Add(edges.TryGetValue(Key(_corners[(t * 3) + ((i + 1) % 3)], _corners[i]), out int other) ? other : -1);
            }

            PartTouchingPoints();

            // Only points with a triangle: nothing leads to the others.
            for (int i = 0; i < Points.Count; i++)
            {
                if (_triangleAt[i] >= 0)
                    AddToGrid(i);
            }
        }

        public List<Vector2> Points { get; }

        public List<int> Triangles => _corners;

        // Puts the roof's nodes into the triangles and makes its arcs edges. An arc that cannot become one is left
        // out, which leaves the band what it was along that arc.
        public void Embed(ExtrusionRoof roof, float size)
        {
            var nodes = new int[roof.Nodes.Count];
            var tops = new int[roof.Tops.Count];
            Array.Fill(nodes, int.MinValue);
            Array.Fill(tops, int.MinValue);

            // An arc starts where an earlier one ended, so one pass places nearly every node. The arcs that start at
            // a node no arc had led to yet come again after it.
            List<ExtrusionRoof.Arc>? waiting = null;
            foreach (ExtrusionRoof.Arc arc in roof.Arcs)
            {
                if (!Embed(arc, roof, nodes, tops, size))
                    (waiting ??= []).Add(arc);
            }

            if (waiting != null)
            {
                foreach (ExtrusionRoof.Arc arc in waiting)
                    Embed(arc, roof, nodes, tops, size);
            }
        }

        // False while the arc starts at a node that has no place yet.
        private bool Embed(ExtrusionRoof.Arc arc, ExtrusionRoof roof, int[] nodes, int[] tops, float size)
        {
            int from = Resolve(arc.From, -1, roof, nodes, tops, size);
            if (from < 0)
                return from != int.MinValue;

            if (arc.To.Kind != ExtrusionRoof.EndKind.OutlinePoint)
            {
                from = Toward(
                    from,
                    arc.To.Kind == ExtrusionRoof.EndKind.Node ? roof.Nodes[arc.To.Index].Position : roof.Tops[arc.To.Index]);
            }

            int to = Resolve(arc.To, from, roof, nodes, tops, size);
            if (to >= 0 && to != from)
                MakeEdge(from, Toward(to, Points[from]), 0);
            return true;
        }

        // Where rings touch, the area comes to one point from several sides, which meet only there. The band has the
        // triangles of all of them on the first ring's point, and from the triangles of one side no way leads to those
        // of another. So each side gets a point to itself: those of the other rings at that place, which have no
        // triangles.
        private void PartTouchingPoints()
        {
            List<int>? unused = null;
            var started = new bool[Points.Count];
            for (int i = 0; i < _corners.Count; i++)
            {
                // Each side has one triangle with a ring's edge that starts at the point.
                int point = _corners[i];
                if (_neighbours[i] >= 0)
                    continue;

                if (!started[point])
                {
                    started[point] = true;
                    _triangleAt[point] = i / 3;
                    continue;
                }

                unused ??= [.. Enumerable.Range(0, Points.Count).Where(other => _triangleAt[other] < 0)];
                int found = unused.FindIndex(other => Distance(Points[other], Points[point]) <= _near);
                if (found < 0)
                    continue;

                int own = unused[found];
                unused.RemoveAt(found);
                for (int t = i / 3; t >= 0;)
                {
                    int k = IndexOf(t, point);
                    if (k < 0)
                        break;

                    _corners[(t * 3) + k] = own;
                    t = _neighbours[(t * 3) + ((k + 2) % 3)];
                }

                _triangleAt[own] = i / 3;
                _joined.Add(own, point);
                _touching[own] = _touching.GetValueOrDefault(point, point);
                _touching[point] = own;
            }
        }

        // Gives the triangles on every side of a place where rings touch the same point again, as they came.
        public void JoinTouchingPoints()
        {
            if (_joined.Count == 0)
                return;

            for (int i = 0; i < _corners.Count; i++)
            {
                if (_joined.TryGetValue(_corners[i], out int point))
                    _corners[i] = point;
            }
        }

        // Of the points at a place where rings touch, the one on the side the position lies on.
        private int Toward(int point, Vector2 position)
        {
            if (!_touching.ContainsKey(point))
                return point;

            int candidate = point;
            do
            {
                if (Walk(candidate, position, -1, null, out _) >= 0)
                    return candidate;

                candidate = _touching[candidate];
            }
            while (candidate != point);

            return point;
        }

        // The slopes at the corners that lie at points after the rings'.
        public (Vector2[] Slopes, int[] Groups) CreateCornerSlopes(int ringPoints, float[] heights)
        {
            var groups = new int[_corners.Count];
            Array.Fill(groups, -1);
            var slopes = new List<Vector2>();
            var rises = new List<(double X, double Y, double Length)>();
            for (int point = ringPoints; point < Points.Count; point++)
            {
                if (!CollectFan(point))
                    continue;

                rises.Clear();
                foreach (int t in _fan)
                {
                    int a = _corners[t * 3], b = _corners[(t * 3) + 1], c = _corners[(t * 3) + 2];
                    (double X, double Y)? rise = Rise(Points[a], Points[b], Points[c], heights[a], heights[b], heights[c]);
                    double length = rise is { } r ? Math.Sqrt((r.X * r.X) + (r.Y * r.Y)) : 0;
                    rises.Add(length > 1e-9 ? (rise!.Value.X / length, rise.Value.Y / length, length) : (0, 0, 0));
                }

                int first = slopes.Count;
                for (int i = 0; i < _fan.Count; i++)
                {
                    (double x, double y, double length) = rises[i];
                    var slope = default(Vector2);
                    if (length > 0)
                    {
                        // The same triangles in the same order give the same floats, which is how the corners
                        // that share a slope are told below.
                        double sumX = 0, sumY = 0, sumLength = 0;
                        int count = 0;
                        foreach ((double ox, double oy, double other) in rises)
                        {
                            if (other > 0 && (x * ox) + (y * oy) > ExtrusionVector.SmoothTurnCosine)
                            {
                                sumX += ox;
                                sumY += oy;
                                sumLength += other;
                                count++;
                            }
                        }

                        double scale = sumLength / count / Math.Sqrt((sumX * sumX) + (sumY * sumY));
                        slope = new Vector2((float)(sumX * scale), (float)(sumY * scale));
                    }

                    int group = first;
                    while (group < slopes.Count && slopes[group] != slope)
                        group++;
                    if (group == slopes.Count)
                        slopes.Add(slope);

                    groups[(_fan[i] * 3) + IndexOf(_fan[i], point)] = group;
                }
            }

            return ([.. slopes], groups);
        }

        // The point an end of an arc is at, -1 when it has no place in the band, or int.MinValue while a node
        // waits for an arc that leads to it.
        private int Resolve(ExtrusionRoof.End end, int from, ExtrusionRoof roof, int[] nodes, int[] tops, float size)
        {
            switch (end.Kind)
            {
                case ExtrusionRoof.EndKind.OutlinePoint:
                    return _triangleAt[end.Index] >= 0 ? end.Index : Find(Points[end.Index]);
                case ExtrusionRoof.EndKind.Node:
                    if (nodes[end.Index] == int.MinValue && from >= 0)
                    {
                        ExtrusionRoof.Node node = roof.Nodes[end.Index];
                        nodes[end.Index] = double.IsNaN(node.Height) ? -1 : Place(node.Position, (float)node.Height, from);
                    }

                    return nodes[end.Index];
